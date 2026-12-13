// -*- coding: utf-8 -*-
using KTools_App.Diagnostics;
using KTools_App.Services.Contracts;

using SharpCompress.Compressors.Xz;
using SharpCompress.Readers;

namespace KTools_App.Core;

/// <summary>
/// Распаковывает скачанный архив зависимости в целевую папку, отбрасывая записи,
/// которые вышли бы за её пределы (Zip Slip, issue #83).
/// </summary>
internal sealed class DependencyArchiveExtractor
{
    private const string SourceName = nameof(DependencyArchiveExtractor);

    private readonly ILogService _logService;

    /// <summary>
    /// Инициализирует распаковщик журналом приложения.
    /// </summary>
    /// <param name="logService">Сервис журналирования.</param>
    /// <exception cref="ArgumentNullException">Инициируется, если сервис журнала равен null.</exception>
    public DependencyArchiveExtractor(ILogService logService)
    {
        _logService = logService ?? throw new ArgumentNullException(nameof(logService));
    }

    /// <summary>
    /// Асинхронно распаковывает архив зависимости с защитой от выхода за папку назначения.
    /// </summary>
    /// <param name="dep">Информация о зависимости.</param>
    /// <param name="archivePath">Абсолютный путь к исходному архиву на диске.</param>
    /// <param name="destinationDir">Абсолютный путь к целевой директории распаковки.</param>
    /// <param name="cancellationToken">Токен отмены для прерывания процесса распаковки по требованию пользователя.</param>
    /// <exception cref="ArgumentNullException">Инициируется, если один из входных путей равен null.</exception>
    /// <exception cref="OperationCanceledException">Инициируется, если процесс был отменен через token.</exception>
    public async Task ExtractAsync(DependencyInfo dep, string archivePath, string destinationDir, CancellationToken cancellationToken)
    {
        if (archivePath == null)
        {
            throw new ArgumentNullException(nameof(archivePath), "Путь к архиву не может быть пустым (null).");
        }

        if (destinationDir == null)
        {
            throw new ArgumentNullException(nameof(destinationDir), "Путь к целевой папке не может быть пустым (null).");
        }

        _logService.Write(
            "dependency.archive.extract_started",
            LogLevel.Debug,
            LogStatus.Running,
            "Начата асинхронная распаковка архива зависимости",
            source: SourceName,
            properties: LogProps
                .Create("FileName", LogProps.FileName(archivePath))
                .With("WorkingDirLabel", LogProps.FileName(destinationDir)));

        await Task.Run(async () =>
        {
            cancellationToken.ThrowIfCancellationRequested();

            bool isZip = archivePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);
            int extractedEntries = 0;
            int skippedEntries = 0;

            // Канонический путь назначения: все извлекаемые файлы обязаны оставаться внутри него.
            string destinationFull = Path.GetFullPath(destinationDir);
            string destinationPrefix = destinationFull.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;

            using var fileStream = File.OpenRead(archivePath);
            using var xzStream = isZip ? null : new XZStream(fileStream);
            using var reader = ReaderFactory.OpenReader(xzStream ?? (Stream)fileStream);

            while (reader.MoveToNextEntry())
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (!reader.Entry.IsDirectory)
                {
                    string? entryKey = reader.Entry.Key;
                    if (string.IsNullOrEmpty(entryKey)) continue;

                    // Отбрасываем абсолютные пути до срезки верхней папки.
                    if (IsUnsafeEntryKey(entryKey))
                    {
                        skippedEntries++;
                        LogSkippedEntry(archivePath, entryKey);
                        continue;
                    }

                    if (dep.StripTopLevelFolder)
                    {
                        int slashIndex = entryKey.IndexOf('/');
                        if (slashIndex == -1) slashIndex = entryKey.IndexOf('\\');
                        if (slashIndex != -1 && slashIndex < entryKey.Length - 1)
                        {
                            entryKey = entryKey.Substring(slashIndex + 1);
                        }

                        if (string.IsNullOrEmpty(entryKey)) continue;

                        // Срезка могла оголить абсолютный путь или выход наверх — проверяем повторно.
                        if (IsUnsafeEntryKey(entryKey))
                        {
                            skippedEntries++;
                            LogSkippedEntry(archivePath, entryKey);
                            continue;
                        }
                    }

                    // Отбрасываем записи с выходом наверх: ни один сегмент не должен быть "..".
                    if (ContainsParentSegment(entryKey))
                    {
                        skippedEntries++;
                        LogSkippedEntry(archivePath, entryKey);
                        continue;
                    }

                    // Канонизация итогового пути и проверка префикса назначения.
                    string targetPath;
                    try
                    {
                        targetPath = Path.GetFullPath(Path.Combine(destinationFull, entryKey));
                    }
                    catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException || ex is PathTooLongException)
                    {
                        skippedEntries++;
                        LogSkippedEntry(archivePath, entryKey);
                        continue;
                    }

                    if (!targetPath.StartsWith(destinationPrefix, StringComparison.OrdinalIgnoreCase))
                    {
                        skippedEntries++;
                        LogSkippedEntry(archivePath, entryKey);
                        continue;
                    }

                    extractedEntries++;
                    string? dir = Path.GetDirectoryName(targetPath);
                    if (dir != null && !Directory.Exists(dir))
                    {
                        Directory.CreateDirectory(dir);
                    }

                    using var entryStream = reader.OpenEntryStream();
                    using var targetFileStream = new FileStream(targetPath, FileMode.Create, FileAccess.Write, FileShare.None, 8192, true);
                    await entryStream.CopyToAsync(targetFileStream, cancellationToken);
                }
            }

            _logService.Write(
                "dependency.archive.extract_completed",
                LogLevel.Debug,
                LogStatus.Succeeded,
                $"Архив зависимости распакован, извлечено элементов: {extractedEntries}",
                source: SourceName,
                properties: LogProps
                    .Create("FileName", LogProps.FileName(archivePath))
                    .With("Count", extractedEntries)
                    .With("Skipped", skippedEntries));
        }, cancellationToken);
    }

    /// <summary>
    /// Определяет, является ли имя записи архива заведомо опасным: абсолютный путь
    /// или путь с ведущим разделителем каталога.
    /// </summary>
    private static bool IsUnsafeEntryKey(string entryKey)
    {
        return entryKey.Length == 0
            || Path.IsPathRooted(entryKey)
            || entryKey[0] == '/'
            || entryKey[0] == '\\';
    }

    /// <summary>
    /// Проверяет, содержит ли имя записи сегмент выхода наверх ("..").
    /// </summary>
    private static bool ContainsParentSegment(string entryKey)
    {
        string[] segments = entryKey.Split(new[] { '/', '\\' }, StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
        {
            return true;
        }

        foreach (string segment in segments)
        {
            if (segment == "..")
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Фиксирует в журнале пропуск опасной записи архива, выходящей за пределы папки назначения.
    /// </summary>
    private void LogSkippedEntry(string archivePath, string entryKey)
    {
        _logService.Write(
            "dependency.archive.entry_skipped",
            LogLevel.Warning,
            LogStatus.Skipped,
            "Пропущена опасная запись архива: путь выходит за пределы папки назначения",
            source: SourceName,
            properties: LogProps
                .Create("FileName", LogProps.FileName(archivePath))
                .With("Value", LogProps.FileName(entryKey))
                .With("ErrorCode", "PATH_TRAVERSAL_BLOCKED"));
    }
}
