// -*- coding: utf-8 -*-
using System.Text.RegularExpressions;

using KTools_App.Core;
using KTools_App.Diagnostics;
using KTools_App.Infrastructure;
using KTools_App.Models;
using KTools_App.Services.Contracts;

using ExecutionContext = KTools_App.Models.ExecutionContext;

namespace KTools_App.Scripts;

/// <summary>
/// Скрипт массового извлечения выбранных дорожек и встроенных шрифтов из медиафайлов.
/// Реализует One-Pass извлечение через FFmpeg для высокой скорости работы.
/// Все комментарии и логирование выполнены исключительно на русском языке.
/// </summary>
public sealed class TrackExtractorScript : AbstractScript
{
    private const string SourceName = nameof(TrackExtractorScript);

    private readonly IMediaProbeService _mediaProbeService;
    private readonly IFFmpegRunner _ffmpegRunner;

    public TrackExtractorScript(ILogService logService, ISettingsManager settingsManager, IPathManager pathManager, IMediaProbeService mediaProbeService, IFFmpegRunner ffmpegRunner)
        : base(logService, settingsManager, pathManager)
    {
        _mediaProbeService = mediaProbeService ?? throw new ArgumentNullException(nameof(mediaProbeService));
        _ffmpegRunner = ffmpegRunner ?? throw new ArgumentNullException(nameof(ffmpegRunner));
    }

    private static readonly Regex SanitizeRegex = new(@"[<>:""/\\|?*]", RegexOptions.Compiled);

    public override string Name => AppConstants.ScriptMetadata.TrackExtrName;
    public override string Description => AppConstants.ScriptMetadata.TrackExtrDesc;
    public override string Category => AppConstants.ScriptCategory.Containers;
    public override string IconName => AppConstants.ScriptIcons.TrackExtractor;
    public override string[] FileExtensions => AppConstants.AllContainers.ToArray();
    public override string[] RequiredDependencies => new[] { "mkvtoolnix", "ffmpeg" };
    public override bool UseCustomWidget => true;

    /// <summary>
    /// Разборка независима по файлам: один вызов FFmpeg на файл, состояние только локальное.
    /// Лимит параллельности задаётся настройками разборки контейнера (#52).
    /// </summary>
    public override bool SupportsParallel => true;

    /// <inheritdoc/>
    public override bool UsesDemuxParallelLimit => true;

    /// <summary>
    /// Занятые выходные пути текущего батча (все файлы очереди). Общий для всех
    /// параллельных вызовов: защищает от коллизий одноимённых выходов разных файлов.
    /// Очищается в <see cref="PrepareBatch"/>.
    /// </summary>
    private readonly HashSet<string> _batchReservedOutPaths = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Блокировка резервирования выходных путей между параллельными файлами.</summary>
    private readonly object _reservationLock = new();

    /// <inheritdoc/>
    public override void PrepareBatch(IEnumerable<string>? inputFiles = null)
    {
        base.PrepareBatch(inputFiles);
        lock (_reservationLock)
        {
            _batchReservedOutPaths.Clear();
        }
    }

    public override List<SettingField> SettingsSchema => new()
    {
        new SettingField(
            "name_format",
            "Шаблон имени файла",
            SettingType.Text,
            "{original}",
            "Именование",
            comment: "Шаблон имени для извлеченных файлов. Доступные теги: {original} - имя файла, {lang} - язык, {id} - ID дорожки, {title} - заголовок, {codec} - кодек."
        ),
        new SettingField(
            "create_subfolders",
            "Создавать отдельную подпапку для каждого файла",
            SettingType.Checkbox,
            false,
            "Папки"
        )
    };

    /// <summary>
    /// Асинхронно обрабатывает один файл: собирает аргументы FFmpeg, выполняет One-Pass извлечение дорожек
    /// и последовательно извлекает встроенные шрифты.
    /// </summary>
    public override async Task<ExecutionResult> ExecuteSingleAsync(
        string filePath,
        Dictionary<string, object> settings,
        string? outputPath,
        ScriptProgressCallback progressCallback,
        int fileIndex,
        int totalCount,
        ExecutionContext context,
        CancellationToken cancellationToken = default)
    {
        if (IsCancellationRequested(cancellationToken))
        {
            return ExecutionResult.Cancelled(
                context,
                new[] { "Обработка отменена до запуска элемента." },
                errorCode: "cancelled-before-start",
                cleanupState: CleanupState.NotStarted);
        }
        var results = new List<string>();

        _logService.Write("script.track_extractor.started", LogLevel.Debug, LogStatus.Running, $"Начато извлечение дорожек файла '{LogProps.FileName(filePath)}'", source: Name, properties: LogProps.Create("InputName", LogProps.FileName(filePath)));

        // 1. Выбор пользователя: дорожки и вложения (шрифты) для этого файла
        var (selectionSkip, selectedTrackIds, selectedAttachmentIds, hasTracks, hasAttachments) = ResolveFileSelection(
            settings, filePath, results, progressCallback, fileIndex, totalCount, context);
        if (selectionSkip is not null)
        {
            return selectionSkip;
        }

        // 2. Структура метаданных исходного файла
        (MediaStructure? structure, ExecutionResult? probeFailure) = await ProbeStructureAsync(
            filePath, fileIndex, totalCount, progressCallback, results, context, cancellationToken);

        if (structure is null)
        {
            // Сбой зондирования всегда приходит вместе с null вместо структуры.
            return probeFailure!;
        }

        // 3. Выходная директория: расчёт пути и создание папки
        var (baseDir, nameFormat, overwrite, dirFailure) = PrepareExtractionOutput(
            settings, filePath, outputPath, results, context);
        if (dirFailure is not null)
        {
            return dirFailure;
        }

        // 4. Аргументы One-Pass извлечения дорожек
        var (ffmpegArgs, filesToExtract, trackMetaByPath, skippedValid, skippedMessages, duplicateWarnings) = PlanTrackExtraction(
            filePath, baseDir, settings, fileIndex, nameFormat, structure, selectedTrackIds, hasTracks, overwrite);

        // 5. План извлечения шрифтов: заглушки удаляются, валидные пропускаются
        var (fontsToExtract, fontMetaByPath, fontByPlannedPath) = PlanFontExtraction(
            filePath, baseDir, structure, selectedAttachmentIds, hasAttachments, overwrite, skippedValid, skippedMessages, duplicateWarnings);

        // 6. Если извлекать нечего — повторная обработка не требуется
        int expectedCount = filesToExtract.Count + fontsToExtract.Count;
        ExecutionResult? alreadyProcessed = BuildAlreadyProcessedResult(
            expectedCount, skippedValid, skippedMessages, results, progressCallback, fileIndex, totalCount, context);

        if (alreadyProcessed is not null)
        {
            return alreadyProcessed;
        }

        var extractResults = new List<string>();
        var validTracks = new List<string>();
        var validFonts = new List<string>();

        // 7. Снепшот состояния артефактов дорожек до запуска FFmpeg для проверки свежести
        // 8. Запуск FFmpeg для One-Pass извлечения дорожек
        ExecutionResult? trackFailure = await RunTrackExtractionAsync(
            filePath, ffmpegArgs, structure, filesToExtract, overwrite, trackMetaByPath,
            duplicateWarnings, results, validTracks, extractResults, progressCallback,
            fileIndex, totalCount, context, cancellationToken);
        if (trackFailure is not null)
        {
            return trackFailure;
        }

        // 9. Последовательное извлечение отобранных шрифтов с проверкой артефакта
        await ExtractFontsIfPlannedAsync(
            filePath, structure, fontsToExtract, fontByPlannedPath, overwrite, hasAttachments,
            selectedAttachmentIds, fileIndex, totalCount, progressCallback, validFonts, extractResults);

        if (IsCancelled)
        {
            return BuildCancelledAfterFontsResult(filePath, validTracks, validFonts, results, context);
        }

        // 10. Итоговые сообщения строятся только по проверенным артефактам
        return FinalizeExtraction(
            filePath, expectedCount, filesToExtract, fontsToExtract, validTracks, validFonts,
            trackMetaByPath, fontMetaByPath, extractResults, skippedMessages, duplicateWarnings,
            results, progressCallback, fileIndex, totalCount, context);
    }

    /// <summary>
    /// Читает выбор пользователя для файла и возвращает пропуск, если не выбрано ни дорожек, ни шрифтов.
    /// </summary>
    private (
        ExecutionResult? SkipResult,
        List<int>? TrackIds,
        List<int>? AttachmentIds,
        bool HasTracks,
        bool HasAttachments) ResolveFileSelection(
        Dictionary<string, object> settings,
        string filePath,
        List<string> results,
        ScriptProgressCallback progressCallback,
        int fileIndex,
        int totalCount,
        ExecutionContext context)
    {
        (List<int>? selectedTrackIds, List<int>? selectedAttachmentIds) = ReadSelection(settings, filePath);
        bool hasTracks = selectedTrackIds != null && selectedTrackIds.Count > 0;
        bool hasAttachments = selectedAttachmentIds != null && selectedAttachmentIds.Count > 0;

        if (!hasTracks && !hasAttachments)
        {
            return (BuildNoSelectionResult(filePath, results, progressCallback, fileIndex, totalCount, context), selectedTrackIds, selectedAttachmentIds, hasTracks, hasAttachments);
        }

        return (null, selectedTrackIds, selectedAttachmentIds, hasTracks, hasAttachments);
    }

    /// <summary>
    /// Вычисляет и создаёт выходную директорию, а также читает параметры именования и перезаписи.
    /// </summary>
    private (string BaseDir, string NameFormat, bool Overwrite, ExecutionResult? Failure) PrepareExtractionOutput(
        Dictionary<string, object> settings,
        string filePath,
        string? outputPath,
        List<string> results,
        ExecutionContext context)
    {
        string baseDir = ResolveOutputDirectory(settings, filePath, outputPath);
        ExecutionResult? dirFailure = EnsureOutputDirectory(baseDir, results, context);
        if (dirFailure is not null)
        {
            return (baseDir, string.Empty, false, dirFailure);
        }

        string nameFormat = GetSettingValue(
            settings,
            "name_format",
            "{original}_{lang}_{id}");

        bool overwrite = _settingsManager.GetSetting(
            "General",
            "OverwriteExisting",
            false);

        return (baseDir, nameFormat, overwrite, null);
    }

    /// <summary>
    /// Строит аргументы One-Pass извлечения дорожек и накапливает списки пропусков и предупреждений.
    /// </summary>
    private (
        List<string> FfmpegArgs,
        List<string> FilesToExtract,
        Dictionary<string, (int TrackId, string FileName)> TrackMetaByPath,
        List<string> SkippedValid,
        List<string> SkippedMessages,
        List<string> DuplicateWarnings) PlanTrackExtraction(
        string filePath,
        string baseDir,
        Dictionary<string, object> settings,
        int fileIndex,
        string nameFormat,
        MediaStructure structure,
        List<int>? selectedTrackIds,
        bool hasTracks,
        bool overwrite)
    {
        var filesToExtract = new List<string>();
        var trackMetaByPath = new Dictionary<string, (int TrackId, string FileName)>(StringComparer.OrdinalIgnoreCase);
        var skippedValid = new List<string>();
        var skippedMessages = new List<string>();
        var ffmpegArgs = new List<string>();
        var duplicateWarnings = new List<string>();

        if (hasTracks && selectedTrackIds != null)
        {
            AddTrackArguments(
                filePath,
                baseDir,
                settings,
                fileIndex,
                nameFormat,
                structure,
                selectedTrackIds,
                overwrite,
                ffmpegArgs,
                filesToExtract,
                trackMetaByPath,
                skippedValid,
                skippedMessages,
                duplicateWarnings);
        }

        return (ffmpegArgs, filesToExtract, trackMetaByPath, skippedValid, skippedMessages, duplicateWarnings);
    }

    /// <summary>
    /// Планирует извлечение шрифтов: коллизии разводятся, заглушки удаляются, валидные пропускаются.
    /// </summary>
    private (
        List<string> FontsToExtract,
        Dictionary<string, string> FontMetaByPath,
        Dictionary<string, MediaAttachment> FontByPlannedPath) PlanFontExtraction(
        string filePath,
        string baseDir,
        MediaStructure structure,
        List<int>? selectedAttachmentIds,
        bool hasAttachments,
        bool overwrite,
        List<string> skippedValid,
        List<string> skippedMessages,
        List<string> duplicateWarnings)
    {
        var fontsToExtract = new List<string>();
        var fontMetaByPath = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var fontByPlannedPath = new Dictionary<string, MediaAttachment>(StringComparer.OrdinalIgnoreCase);

        PlanFonts(
            filePath,
            baseDir,
            structure,
            selectedAttachmentIds,
            hasAttachments,
            overwrite,
            fontsToExtract,
            fontMetaByPath,
            fontByPlannedPath,
            skippedValid,
            skippedMessages,
            duplicateWarnings);

        return (fontsToExtract, fontMetaByPath, fontByPlannedPath);
    }

    /// <summary>
    /// Снимает снепшоты артефактов дорожек, запускает One-Pass извлечение FFmpeg и проверяет результат.
    /// </summary>
    private async Task<ExecutionResult?> RunTrackExtractionAsync(
        string filePath,
        List<string> ffmpegArgs,
        MediaStructure structure,
        List<string> filesToExtract,
        bool overwrite,
        Dictionary<string, (int TrackId, string FileName)> trackMetaByPath,
        List<string> duplicateWarnings,
        List<string> results,
        List<string> validTracks,
        List<string> extractResults,
        ScriptProgressCallback progressCallback,
        int fileIndex,
        int totalCount,
        ExecutionContext context,
        CancellationToken cancellationToken)
    {
        Dictionary<string, (long Length, DateTime MtimeUtc)> trackSnapshots = CaptureTrackSnapshots(filesToExtract);

        if (ffmpegArgs.Count > 0)
        {
            _logService.Write("script.track_extractor.ffmpeg_started", LogLevel.Debug, LogStatus.Running, $"Запущен FFmpeg для извлечения дорожек одним проходом из '{LogProps.FileName(filePath)}'", source: Name, properties: LogProps.Create("Tool", "ffmpeg").With("InputName", LogProps.FileName(filePath)));

            double duration = structure.Duration;

            using var cts = CreateLinkedCancellationSource(cancellationToken);

            Action<ProgressInfo> onProgress = BuildTracksProgressHandler(cts, fileIndex, totalCount, progressCallback);

            ProcessResult tracksRun = await _ffmpegRunner.RunAsync(
                inputPath: filePath,
                outputPath: null, // Передаем null, так как все выходы со своими флагами уже находятся в ffmpegArgs
                extraArgs: ffmpegArgs,
                overwrite: overwrite,
                totalDuration: duration,
                onProgress: onProgress,
                cancellationToken: cts.Token
            );

            if (IsCancelled || tracksRun.IsCancelled)
            {
                return BuildTracksCancelledResult(filePath, filesToExtract, results, context);
            }

            if (!tracksRun.IsSuccess)
            {
                return BuildExtractionFailedResult(filePath, filesToExtract, tracksRun, duplicateWarnings, results, context);
            }

            CollectValidTracks(filesToExtract, trackSnapshots, overwrite, trackMetaByPath, validTracks, extractResults);
        }

        return null;
    }

    /// <summary>
    /// Извлекает отобранные шрифты, если они запланированы и выбраны пользователем.
    /// </summary>
    private async Task ExtractFontsIfPlannedAsync(
        string filePath,
        MediaStructure structure,
        List<string> fontsToExtract,
        Dictionary<string, MediaAttachment> fontByPlannedPath,
        bool overwrite,
        bool hasAttachments,
        List<int>? selectedAttachmentIds,
        int fileIndex,
        int totalCount,
        ScriptProgressCallback progressCallback,
        List<string> validFonts,
        List<string> extractResults)
    {
        if (fontsToExtract.Count > 0 && hasAttachments && selectedAttachmentIds != null)
        {
            await ExtractFontsAsync(
                filePath,
                structure,
                fontsToExtract,
                fontByPlannedPath,
                overwrite,
                fileIndex,
                totalCount,
                progressCallback,
                validFonts,
                extractResults);
        }
    }

    /// <summary>
    /// Формирует итоговый результат извлечения по проверенным артефактам и перехватывает непойманные исключения.
    /// </summary>
    private ExecutionResult FinalizeExtraction(
        string filePath,
        int expectedCount,
        List<string> filesToExtract,
        List<string> fontsToExtract,
        List<string> validTracks,
        List<string> validFonts,
        Dictionary<string, (int TrackId, string FileName)> trackMetaByPath,
        Dictionary<string, string> fontMetaByPath,
        List<string> extractResults,
        List<string> skippedMessages,
        List<string> duplicateWarnings,
        List<string> results,
        ScriptProgressCallback progressCallback,
        int fileIndex,
        int totalCount,
        ExecutionContext context)
    {
        try
        {
            AppendExtractedMessages(validTracks, validFonts, trackMetaByPath, fontMetaByPath, extractResults);

            results.AddRange(skippedMessages);
            results.AddRange(duplicateWarnings);
            results.AddRange(extractResults);

            var allValid = validTracks.Concat(validFonts).Where(IsValidArtifact).ToList();

            return BuildFinalExtractionResult(
                filePath,
                expectedCount,
                filesToExtract,
                fontsToExtract,
                allValid,
                results,
                progressCallback,
                fileIndex,
                totalCount,
                context);
        }
        catch (Exception ex)
        {
            return BuildExtractionExceptionResult(ex, filePath, validTracks, validFonts, results, context);
        }
    }

    /// <summary>
    /// Читает выбор пользователя для конкретного файла: ID дорожек и ID вложений-шрифтов.
    /// </summary>
    private (List<int>? TrackIds, List<int>? AttachmentIds) ReadSelection(
        Dictionary<string, object> settings,
        string filePath)
    {
        var tracksPerFile = GetSettingValue<Dictionary<string, List<int>>?>(settings, "selected_tracks_per_file", null);
        var attachmentsPerFile = GetSettingValue<Dictionary<string, List<int>>?>(settings, "selected_attachments_per_file", null);

        List<int>? selectedTrackIds = null;
        tracksPerFile?.TryGetValue(filePath, out selectedTrackIds);

        List<int>? selectedAttachmentIds = null;
        attachmentsPerFile?.TryGetValue(filePath, out selectedAttachmentIds);

        return (selectedTrackIds, selectedAttachmentIds);
    }

    /// <summary>
    /// Формирует пропуск файла, когда не выбрано ни дорожек, ни шрифтов.
    /// </summary>
    private ExecutionResult BuildNoSelectionResult(
        string filePath,
        List<string> results,
        ScriptProgressCallback progressCallback,
        int fileIndex,
        int totalCount,
        ExecutionContext context)
    {
        string skipMsg = $"⏭ Пропущен (нет выбранных дорожек или шрифтов): {Path.GetFileName(filePath)}";
        _logService.Write("script.track_extractor.skipped", LogLevel.Info, LogStatus.Skipped, skipMsg, source: Name, properties: LogProps.Create("InputName", LogProps.FileName(filePath)));
        progressCallback(fileIndex, totalCount, "Пропущен (нет выбора)", 100.0);
        results.Add(skipMsg);
        return ExecutionResult.Skipped(
            context,
            results,
            errorCode: "no-selection");
    }

    /// <summary>
    /// Зондирует структуру исходного файла и возвращает сбой, если анализ не удался.
    /// </summary>
    private async Task<(MediaStructure? Structure, ExecutionResult? Failure)> ProbeStructureAsync(
        string filePath,
        int fileIndex,
        int totalCount,
        ScriptProgressCallback progressCallback,
        List<string> results,
        ExecutionContext context,
        CancellationToken cancellationToken)
    {
        var structure = await _mediaProbeService.ProbeAsync(filePath, cancellationToken);
        if (structure == null)
        {
            string err = $"❌ Ошибка анализа метаданных файла: {Path.GetFileName(filePath)}";
            _logService.Write("script.track_extractor.failed", LogLevel.Error, LogStatus.Failed, err, source: Name, properties: LogProps.Create("ErrorCode", "TRACK_EXTRACTION_FAILED").With("InputName", LogProps.FileName(filePath)).With("Retryable", true));
            progressCallback(fileIndex, totalCount, "Ошибка анализа", 0.0);
            results.Add(err);
            return (null, ExecutionResult.Failed(
                context,
                results,
                errorCode: "probe-empty",
                retryable: true));
        }

        return (structure, null);
    }

    /// <summary>
    /// Вычисляет выходную директорию с учётом автоподпапки и настройки подпапок.
    /// </summary>
    private string ResolveOutputDirectory(
        Dictionary<string, object> settings,
        string filePath,
        string? outputPath)
    {
        string baseDir = string.IsNullOrEmpty(outputPath)
            ? Path.GetDirectoryName(filePath) ?? AppContext.BaseDirectory
            : outputPath;

        string inputDir = Path.GetDirectoryName(filePath) ?? "";
        if (_settingsManager.UseAutoSubfolder && (string.IsNullOrEmpty(outputPath) || baseDir.Equals(inputDir, StringComparison.OrdinalIgnoreCase)))
        {
            string subfolderName = _settingsManager.DefaultOutputSubfolder;
            if (string.IsNullOrWhiteSpace(subfolderName))
            {
                subfolderName = "KTools_Result";
            }
            baseDir = Path.Combine(inputDir, subfolderName);
        }

        bool createSubfolders = GetSettingValue(settings, "create_subfolders", false);
        if (createSubfolders)
        {
            string subfolder = Path.GetFileNameWithoutExtension(filePath);
            baseDir = Path.Combine(baseDir, subfolder);
        }

        return baseDir;
    }

    /// <summary>
    /// Создаёт выходную директорию и возвращает сбой, если папку создать не удалось.
    /// </summary>
    private ExecutionResult? EnsureOutputDirectory(
        string baseDir,
        List<string> results,
        ExecutionContext context)
    {
        try
        {
            if (!Directory.Exists(baseDir))
            {
                Directory.CreateDirectory(baseDir);
                _logService.Write("script.track_extractor.output_dir_created", LogLevel.Debug, LogStatus.Succeeded, "Создана папка для результатов извлечения", source: Name, properties: LogProps.Create("FileName", LogProps.FileName(baseDir)));
            }
        }
        catch (Exception ex)
        {
            _logService.Write("script.track_extractor.output_dir_failed", LogLevel.Error, LogStatus.Failed, "Папка для результатов извлечения не создана", ex, Name, properties: LogProps.Create("ErrorCode", "OUTPUT_DIR_FAILED").With("FileName", LogProps.FileName(baseDir)));
            results.Add("Ошибка создания папки");
            return ExecutionResult.FromException(
                context,
                ex,
                results,
                errorCode: "output-directory-failed",
                cleanupState: CleanupState.NotStarted);
        }

        return null;
    }

    /// <summary>
    /// Строит аргументы One-Pass извлечения дорожек и отбрасывает уже готовые файлы.
    /// </summary>
    private void AddTrackArguments(
        string filePath,
        string baseDir,
        Dictionary<string, object> settings,
        int fileIndex,
        string nameFormat,
        MediaStructure structure,
        List<int> selectedTrackIds,
        bool overwrite,
        List<string> ffmpegArgs,
        List<string> filesToExtract,
        Dictionary<string, (int TrackId, string FileName)> trackMetaByPath,
        List<string> skippedValid,
        List<string> skippedMessages,
        List<string> duplicateWarnings)
    {
        var activeTracks = structure.Tracks
            .Where(t =>
                selectedTrackIds != null &&
                selectedTrackIds.Contains(t.TrackId))
            .ToList();

        var langCounts = activeTracks
            .Where(t =>
                !string.IsNullOrEmpty(t.Language) &&
                t.Language != "und")
            .GroupBy(t => t.Language)
            .ToDictionary(g => g.Key, g => g.Count());

        var duplicateLangs = langCounts
            .Where(kv => kv.Value > 1)
            .Select(kv => kv.Key)
            .ToHashSet();

        foreach (var trackId in selectedTrackIds)
        {
            var track = structure.Tracks.FirstOrDefault(t => t.TrackId == trackId);
            if (track == null) continue;

            string ext = GetExtensionForTrack(track);

            (string? outPath, string? outFilename) = PlanTrackOutput(
                filePath,
                baseDir,
                settings,
                fileIndex,
                nameFormat,
                track,
                ext,
                duplicateLangs,
                overwrite,
                skippedValid,
                skippedMessages,
                duplicateWarnings);

            if (outPath == null || outFilename == null)
            {
                continue;
            }

            ResolveCodecArguments(filePath, track, ext, out string codecFlag, out string codecValue);

            ffmpegArgs.Add("-map");
            ffmpegArgs.Add($"0:{track.TrackId}");
            ffmpegArgs.Add(codecFlag);
            ffmpegArgs.Add(codecValue);
            ffmpegArgs.Add($"\"{outPath}\"");

            filesToExtract.Add(outPath);
            trackMetaByPath[outPath] = (track.TrackId, outFilename);
        }
    }

    /// <summary>
    /// Вычисляет имя и путь дорожки с защитой от коллизий в батче.
    /// Возвращает (null, null), если файл уже существует и перезапись выключена.
    /// </summary>
    private (string? OutPath, string? OutFilename) PlanTrackOutput(
        string filePath,
        string baseDir,
        Dictionary<string, object> settings,
        int fileIndex,
        string nameFormat,
        MediaTrack track,
        string ext,
        HashSet<string> duplicateLangs,
        bool overwrite,
        List<string> skippedValid,
        List<string> skippedMessages,
        List<string> duplicateWarnings)
    {
        string nameSuffix = "";
        if (!string.IsNullOrEmpty(track.Language) && duplicateLangs.Contains(track.Language) && !string.IsNullOrEmpty(track.Name))
        {
            nameSuffix = SanitizeName(track.Name);
        }

        string outFilename = FormatFilename(Path.GetFileNameWithoutExtension(filePath), track, ext, nameFormat, nameSuffix);
        string trackStem = Path.GetFileNameWithoutExtension(outFilename);
        string trackExt = Path.GetExtension(outFilename);
        string renamedStem = ApplyPowerRename(trackStem, fileIndex + 1, settings);
        outFilename = $"{renamedStem}{trackExt}";
        string outPath = Path.Combine(baseDir, outFilename);

        // Защита от коллизий внутри батча: одинаковые имена из шаблона
        // (например {original} для двух дорожек с одним расширением или
        // одноимённые выходы разных файлов очереди) разводятся детерминированным
        // суффиксом _trackXX по ID потока, а не случайным (1).
        // Набор занятых путей общий для всех файлов батча (см. PrepareBatch).
        lock (_reservationLock)
        {
            if (_batchReservedOutPaths.Contains(outPath))
            {
                string originalFilename = outFilename;
                outFilename = BuildUniqueTrackFilename(baseDir, outFilename, track.TrackId, _batchReservedOutPaths);
                outPath = Path.Combine(baseDir, outFilename);
                string warnMsg = $"⚠ Одинаковое имя '{originalFilename}': дорожка #{track.TrackId} сохранена как '{outFilename}'. Добавьте {{id}} в шаблон имени, чтобы избежать переименования";
                duplicateWarnings.Add(warnMsg);
                _logService.Write("script.track_extractor.duplicate_renamed", LogLevel.Warning, LogStatus.Changed, $"Имя '{LogProps.FileName(originalFilename)}' уже занято в этой очереди, дорожка #{track.TrackId} сохранена как '{LogProps.FileName(outFilename)}'", source: Name, properties: LogProps.Create("Index", track.TrackId).With("FileName", LogProps.FileName(originalFilename)).With("OutputName", LogProps.FileName(outFilename)).With("InputName", LogProps.FileName(filePath)));
            }

            _batchReservedOutPaths.Add(outPath);
        }

        // Проверка заглушек: пустой файл (0 байт) удаляется и идёт на повторное извлечение.
        // Пропуск только для валидных артефактов (существует и длина больше нуля).
        if (File.Exists(outPath))
        {
            long existingLength = 0;
            try
            {
                existingLength = new FileInfo(outPath).Length;
            }
            catch (Exception)
            {
                existingLength = 0;
            }

            if (existingLength == 0)
            {
                RemoveZeroByteStub(outPath);
            }
            else if (!overwrite)
            {
                _logService.Write("script.track_extractor.track_skipped", LogLevel.Debug, LogStatus.Skipped, $"Дорожка #{track.TrackId} пропущена: файл '{LogProps.FileName(outFilename)}' уже существует", source: Name, properties: LogProps.Create("Index", track.TrackId).With("OutputName", LogProps.FileName(outFilename)));
                skippedValid.Add(outPath);
                skippedMessages.Add($"⏭ Пропущена дорожка {track.TrackId}: {outFilename}");
                return (null, null);
            }
        }

        return (outPath, outFilename);
    }

    /// <summary>
    /// Подбирает флаг и значение кодека для дорожки: копирование, распаковка PCM или конвертация субтитров.
    /// </summary>
    private void ResolveCodecArguments(
        string filePath,
        MediaTrack track,
        string ext,
        out string codecFlag,
        out string codecValue)
    {
        if (track.TrackType.Equals("video", StringComparison.OrdinalIgnoreCase))
        {
            codecFlag = "-c:v";
            codecValue = "copy";
        }
        else if (track.TrackType.Equals("audio", StringComparison.OrdinalIgnoreCase))
        {
            codecFlag = "-c:a";
            // Blu-ray PCM в m2ts/mts/ts хранится без заголовка WAV, поэтому прямое копирование
            // даёт пустой или неиграемый файл. Распаковываем в pcm_s24le строго в скоупе m2ts/mts/ts,
            // чтобы не затрагивать прочие контейнеры.
            string codecName = track.Codec ?? string.Empty;
            bool isM2tsScope = filePath.EndsWith(".m2ts", StringComparison.OrdinalIgnoreCase)
                || filePath.EndsWith(".mts", StringComparison.OrdinalIgnoreCase)
                || filePath.EndsWith(".ts", StringComparison.OrdinalIgnoreCase);
            if (isM2tsScope &&
                codecName.Contains("pcm", StringComparison.OrdinalIgnoreCase) &&
                ext.Equals(".wav", StringComparison.OrdinalIgnoreCase))
            {
                codecValue = "pcm_s24le";
                _logService.Write("script.track_extractor.pcm_unpack", LogLevel.Debug, LogStatus.Running, $"Применяется распаковка Blu-ray PCM в WAV 24 бит для дорожки #{track.TrackId}", source: Name, properties: LogProps.Create("Index", track.TrackId).With("Codec", LogRedactor.CompactSafeToken(codecName)).With("Container", "wav"));
            }
            else
            {
                codecValue = "copy";
            }
        }
        else // Субтитры
        {
            codecFlag = "-c:s";
            string subtitleCodec = track.Codec ?? string.Empty;
            if (AppConstants.SubtitleConvertCodecs.TryGetValue(subtitleCodec, out string? convertCodec))
            {
                codecValue = convertCodec;
                _logService.Write("script.track_extractor.subtitle_convert", LogLevel.Debug, LogStatus.Running, $"Применяется конвертация субтитров {LogRedactor.CompactSafeToken(subtitleCodec)} -> {LogRedactor.CompactSafeToken(convertCodec)} для дорожки #{track.TrackId}", source: Name, properties: LogProps.Create("Index", track.TrackId).With("Codec", LogRedactor.CompactSafeToken(convertCodec)));
            }
            else
            {
                codecValue = "copy";
            }
        }
    }

    /// <summary>
    /// Планирует извлечение шрифтов: коллизии разводятся, заглушки удаляются, валидные пропускаются.
    /// </summary>
    private void PlanFonts(
        string filePath,
        string baseDir,
        MediaStructure structure,
        List<int>? selectedAttachmentIds,
        bool hasAttachments,
        bool overwrite,
        List<string> fontsToExtract,
        Dictionary<string, string> fontMetaByPath,
        Dictionary<string, MediaAttachment> fontByPlannedPath,
        List<string> skippedValid,
        List<string> skippedMessages,
        List<string> duplicateWarnings)
    {
        List<MediaAttachment> activeFontsForPlan = new();
        if (hasAttachments && selectedAttachmentIds != null)
        {
            activeFontsForPlan = structure.Attachments
                .Where(a => selectedAttachmentIds.Contains(a.AttachmentId) && a.IsFont)
                .ToList();
            foreach (var font in activeFontsForPlan)
            {
                string plannedFontPath = Path.Combine(baseDir, font.FileName);
                lock (_reservationLock)
                {
                    if (_batchReservedOutPaths.Contains(plannedFontPath))
                    {
                        string originalFontName = font.FileName;
                        string uniqueFontName = BuildUniqueFilename(baseDir, font.FileName, _batchReservedOutPaths);
                        plannedFontPath = Path.Combine(baseDir, uniqueFontName);
                        string warnMsg = $"⚠ Одинаковое имя '{originalFontName}': шрифт #{font.AttachmentId} сохранён как '{uniqueFontName}'";
                        duplicateWarnings.Add(warnMsg);
                        _logService.Write("script.track_extractor.duplicate_renamed", LogLevel.Warning, LogStatus.Changed, $"Имя '{LogProps.FileName(originalFontName)}' уже занято в этой очереди, шрифт #{font.AttachmentId} сохранён как '{LogProps.FileName(uniqueFontName)}'", source: Name, properties: LogProps.Create("Index", font.AttachmentId).With("FileName", LogProps.FileName(originalFontName)).With("OutputName", LogProps.FileName(uniqueFontName)).With("InputName", LogProps.FileName(filePath)));
                    }

                    _batchReservedOutPaths.Add(plannedFontPath);
                }
                if (File.Exists(plannedFontPath))
                {
                    long fontLen = 0;
                    try
                    {
                        fontLen = new FileInfo(plannedFontPath).Length;
                    }
                    catch (Exception)
                    {
                        fontLen = 0;
                    }

                    if (fontLen == 0)
                    {
                        RemoveZeroByteStub(plannedFontPath);
                    }
                    else if (!overwrite)
                    {
                        _logService.Write("script.track_extractor.font_skipped", LogLevel.Debug, LogStatus.Skipped, $"Шрифт пропущен: '{LogProps.FileName(font.FileName)}' уже существует", source: Name, properties: LogProps.Create("Index", font.AttachmentId).With("OutputName", LogProps.FileName(font.FileName)));
                        skippedValid.Add(plannedFontPath);
                        skippedMessages.Add($"Шрифт пропущен: '{LogProps.FileName(font.FileName)}' уже существует");
                        continue;
                    }
                }

                fontsToExtract.Add(plannedFontPath);
                fontMetaByPath[plannedFontPath] = Path.GetFileName(plannedFontPath);
                fontByPlannedPath[plannedFontPath] = font;
            }
        }
    }

    /// <summary>
    /// Возвращает пропуск «уже обработано», если извлекать нечего, иначе null.
    /// </summary>
    private ExecutionResult? BuildAlreadyProcessedResult(
        int expectedCount,
        List<string> skippedValid,
        List<string> skippedMessages,
        List<string> results,
        ScriptProgressCallback progressCallback,
        int fileIndex,
        int totalCount,
        ExecutionContext context)
    {
        if (expectedCount != 0)
        {
            return null;
        }

        _logService.Write("script.track_extractor.already_processed", LogLevel.Info, LogStatus.Skipped, "Все дорожки и шрифты уже извлечены, повторная обработка не требуется", source: Name, properties: LogProps.Create("Count", skippedValid.Count).With("Verified", true));
        progressCallback(fileIndex, totalCount, "Уже обработано, пропуск", 100.0);
        results.AddRange(skippedMessages);
        results.Add("Все файлы уже извлечены, повторная обработка не требуется");
        return ExecutionResult.Skipped(
            context,
            results,
            errorCode: "already-processed",
            outputFile: skippedValid.FirstOrDefault(),
            outputExists: true,
            cleanupState: CleanupState.NotRequired);
    }

    /// <summary>
    /// Снимает снепшоты артефактов дорожек до запуска FFmpeg.
    /// </summary>
    private static Dictionary<string, (long Length, DateTime MtimeUtc)> CaptureTrackSnapshots(List<string> filesToExtract)
    {
        var trackSnapshots = new Dictionary<string, (long Length, DateTime MtimeUtc)>(StringComparer.OrdinalIgnoreCase);
        foreach (var plannedPath in filesToExtract)
        {
            var snapshot = CaptureArtifactSnapshot(plannedPath);
            if (snapshot.HasValue)
            {
                trackSnapshots[plannedPath] = snapshot.Value;
            }
        }

        return trackSnapshots;
    }

    /// <summary>
    /// Пробрасывает прогресс FFmpeg в интерфейс и останавливает прогон при отмене.
    /// </summary>
    private Action<ProgressInfo> BuildTracksProgressHandler(
        CancellationTokenSource cts,
        int fileIndex,
        int totalCount,
        ScriptProgressCallback progressCallback)
    {
        return p =>
        {
            if (IsCancelled)
            {
                cts.Cancel();
                return;
            }
            string speedStr = p.Speed.HasValue ? $"{p.Speed.Value:F1}x" : "н/д";
            progressCallback(fileIndex, totalCount, $"Извлечение дорожек | {p.Percent:F1}% | Скорость: {speedStr}", p.Percent, p.Fps, p.Bitrate);
        };
    }

    /// <summary>
    /// Подчищает недописанные дорожки и формирует результат отмены на этапе извлечения.
    /// </summary>
    private ExecutionResult BuildTracksCancelledResult(
        string filePath,
        List<string> filesToExtract,
        List<string> results,
        ExecutionContext context)
    {
        CleanupIfCancelled(filesToExtract.ToArray());
        string cancelMsg = $"⚠ Извлечение отменено пользователем: {Path.GetFileName(filePath)}";
        _logService.Write("script.track_extractor.cancelled", LogLevel.Info, LogStatus.Cancelled, cancelMsg, source: Name, properties: LogProps.Create("Reason", "UserRequested").With("CleanupState", "NotStarted"));
        results.Add(cancelMsg);
        var cancelledValid = filesToExtract.Where(IsValidArtifact).ToList();
        return ExecutionResult.Cancelled(
            context,
            results,
            errorCode: "cancelled",
            outputFile: cancelledValid.FirstOrDefault(),
            outputExists: cancelledValid.Count > 0,
            cleanupState: CleanupState.Completed);
    }

    /// <summary>
    /// Подчищает пустые артефакты и формирует отказ FFmpeg на извлечении дорожек.
    /// </summary>
    private ExecutionResult BuildExtractionFailedResult(
        string filePath,
        List<string> filesToExtract,
        ProcessResult tracksRun,
        List<string> duplicateWarnings,
        List<string> results,
        ExecutionContext context)
    {
        RemoveZeroByteArtifacts(filesToExtract);
        string plannedList = string.Join(", ", filesToExtract.Select(p => $"'{Path.GetFileName(p)}'").Take(4));
        string failMsg = $"❌ FFmpeg не смог извлечь дорожки из '{Path.GetFileName(filePath)}' (код {tracksRun.ErrorCode ?? "ffmpeg-error"}): ожидались {plannedList}";
        _logService.Write("script.track_extractor.failed", LogLevel.Error, LogStatus.Failed, $"FFmpeg не смог извлечь дорожки из '{LogProps.FileName(filePath)}': ожидались {plannedList}", source: Name, properties: LogProps.Create("ErrorCode", "TRACK_EXTRACTION_FAILED").With("InputName", LogProps.FileName(filePath)).With("Retryable", true));
        results.AddRange(duplicateWarnings);
        results.Add(failMsg);
        var failedValid = filesToExtract.Where(IsValidArtifact).ToList();
        return ExecutionResult.Failed(
            context,
            results,
            errorCode: "track-extraction-failed",
            outputFile: failedValid.FirstOrDefault(),
            outputExists: failedValid.Count > 0,
            retryable: true,
            cleanupState: CleanupState.Completed);
    }

    /// <summary>
    /// Проверяет извлечённые дорожки: наличие, ненулевой размер и свежесть при перезаписи.
    /// </summary>
    private void CollectValidTracks(
        List<string> filesToExtract,
        Dictionary<string, (long Length, DateTime MtimeUtc)> trackSnapshots,
        bool overwrite,
        Dictionary<string, (int TrackId, string FileName)> trackMetaByPath,
        List<string> validTracks,
        List<string> extractResults)
    {
        // Верификация артефактов дорожек: существует и длина больше нуля, без порога в килобайтах.
        // При перезаписи дополнительно требуется свежесть: новее по времени или другой размер.
        foreach (var plannedPath in filesToExtract)
        {
            trackSnapshots.TryGetValue(plannedPath, out var before);
            bool hasBefore = trackSnapshots.ContainsKey(plannedPath);
            if (IsFreshArtifact(plannedPath, hasBefore ? before : null, overwrite))
            {
                validTracks.Add(plannedPath);
            }
            else
            {
                if (File.Exists(plannedPath))
                {
                    try
                    {
                        if (new FileInfo(plannedPath).Length == 0)
                        {
                            RemoveZeroByteStub(plannedPath);
                        }
                    }
                    catch (Exception)
                    {
                    }
                }

                string invalidName = trackMetaByPath.TryGetValue(plannedPath, out var meta)
                    ? meta.FileName
                    : Path.GetFileName(plannedPath);
                int invalidId = trackMetaByPath.TryGetValue(plannedPath, out var metaId)
                    ? metaId.TrackId
                    : 0;
                _logService.Write("script.track_extractor.artifact_invalid", LogLevel.Error, LogStatus.Failed, $"Дорожка #{invalidId} не извлечена: файл '{LogProps.FileName(invalidName)}' отсутствует или пуст. Проверьте шаблон имени, место на диске и исходную дорожку", source: Name, properties: LogProps.Create("ErrorCode", "OUTPUT_MISSING").With("Index", invalidId).With("OutputName", LogProps.FileName(invalidName)).With("Retryable", true));
                extractResults.Add($"❌ Дорожка #{invalidId} не извлечена: файл '{invalidName}' отсутствует или пуст");
            }
        }
    }

    /// <summary>
    /// Извлекает отобранные шрифты по одному, проверяя артефакт после каждого извлечения.
    /// </summary>
    private async Task ExtractFontsAsync(
        string filePath,
        MediaStructure structure,
        List<string> fontsToExtract,
        Dictionary<string, MediaAttachment> fontByPlannedPath,
        bool overwrite,
        int fileIndex,
        int totalCount,
        ScriptProgressCallback progressCallback,
        List<string> validFonts,
        List<string> extractResults)
    {
        int fontIndex = 0;
        int totalFonts = fontsToExtract.Count;

        foreach (var outFontPath in fontsToExtract)
        {
            if (IsCancelled)
            {
                break;
            }

            if (!fontByPlannedPath.TryGetValue(outFontPath, out var font))
            {
                continue;
            }

            fontIndex++;
            var fontBefore = CaptureArtifactSnapshot(outFontPath);

            progressCallback(fileIndex, totalCount, $"Извлечение шрифтов | {fontIndex} из {totalFonts} ({font.FileName})", 100.0 * fontIndex / totalFonts);

            string inputExt = Path.GetExtension(filePath)
                .ToLowerInvariant();
            bool isMkv =
                inputExt.Equals(
                    ".mkv",
                    StringComparison.OrdinalIgnoreCase) ||
                inputExt.Equals(
                    ".mka",
                    StringComparison.OrdinalIgnoreCase);
            int ffmpegAttachmentIndex = isMkv
                ? structure.Tracks.Count +
                  structure.Attachments.IndexOf(font)
                : font.AttachmentId;

            _logService.Write("font.extract.started", LogLevel.Debug, LogStatus.Running, $"Запуск извлечения шрифта #{font.AttachmentId} (индекс FFmpeg: {ffmpegAttachmentIndex}, файл: {font.FileName})", source: SourceName, properties: LogProps.Create("InputName", LogProps.FileName(font.FileName)).With("Count", font.AttachmentId).With("Total", ffmpegAttachmentIndex));

            ProcessResult fResult = await _ffmpegRunner.ExtractAttachmentAsync(
                filePath,
                ffmpegAttachmentIndex,
                outFontPath,
                cancellationToken: CancellationToken);

            if (fResult.IsCancelled || IsCancelled)
            {
                CleanupIfCancelled(outFontPath);
                break;
            }

            if (!fResult.IsSuccess)
            {
                _logService.Write("script.track_extractor.font_failed", LogLevel.Error, LogStatus.Failed, $"Шрифт #{font.AttachmentId} не извлечён", source: Name, properties: LogProps.Create("ErrorCode", "ATTACHMENT_EXTRACTION_FAILED").With("Index", font.AttachmentId).With("OutputName", LogProps.FileName(font.FileName)).With("Retryable", true));
                extractResults.Add($"❌ Ошибка извлечения шрифта: {font.FileName}");
                RemoveZeroByteStub(outFontPath);
                continue;
            }

            if (IsFreshArtifact(outFontPath, fontBefore, overwrite))
            {
                validFonts.Add(outFontPath);
            }
            else
            {
                _logService.Write("script.track_extractor.font_failed", LogLevel.Error, LogStatus.Failed, $"Шрифт #{font.AttachmentId} не извлечён: файл отсутствует, пуст или устарел", source: Name, properties: LogProps.Create("ErrorCode", "ATTACHMENT_EXTRACTION_FAILED").With("Index", font.AttachmentId).With("OutputName", LogProps.FileName(font.FileName)).With("Retryable", true));
                extractResults.Add($"❌ Шрифт не извлечён (пустой или устаревший файл): {font.FileName}");
                RemoveZeroByteStub(outFontPath);
            }
        }
    }

    /// <summary>
    /// Формирует результат отмены после этапа извлечения шрифтов.
    /// </summary>
    private ExecutionResult BuildCancelledAfterFontsResult(
        string filePath,
        List<string> validTracks,
        List<string> validFonts,
        List<string> results,
        ExecutionContext context)
    {
        string cancelMsg = $"⚠ Извлечение отменено пользователем: {Path.GetFileName(filePath)}";
        _logService.Write("script.track_extractor.cancelled", LogLevel.Info, LogStatus.Cancelled, cancelMsg, source: Name, properties: LogProps.Create("Reason", "UserRequested").With("CleanupState", "NotStarted"));
        results.Add(cancelMsg);
        var cancelledValid = validTracks.Concat(validFonts).Where(IsValidArtifact).ToList();
        return ExecutionResult.Cancelled(
            context,
            results,
            errorCode: "cancelled",
            outputFile: cancelledValid.FirstOrDefault(),
            outputExists: cancelledValid.Count > 0,
            cleanupState: CleanupState.Partial);
    }

    /// <summary>
    /// Записывает сообщения об успешно извлечённых дорожках и шрифтах.
    /// </summary>
    private static void AppendExtractedMessages(
        List<string> validTracks,
        List<string> validFonts,
        Dictionary<string, (int TrackId, string FileName)> trackMetaByPath,
        Dictionary<string, string> fontMetaByPath,
        List<string> extractResults)
    {
        foreach (var validPath in validTracks)
        {
            string validName = trackMetaByPath.TryGetValue(validPath, out var meta)
                ? meta.FileName
                : Path.GetFileName(validPath);
            int validId = trackMetaByPath.TryGetValue(validPath, out var metaId)
                ? metaId.TrackId
                : 0;
            extractResults.Add($"✅ Извлечена дорожка {validId}: {validName}");
        }

        foreach (var validFontPath in validFonts)
        {
            string validFontName = fontMetaByPath.TryGetValue(validFontPath, out var stored)
                ? stored
                : Path.GetFileName(validFontPath);
            extractResults.Add($"✅ Извлечен шрифт: {validFontName}");
        }
    }

    /// <summary>
    /// Формирует итоговый результат извлечения: успех, частичный успех или отказ.
    /// </summary>
    private ExecutionResult BuildFinalExtractionResult(
        string filePath,
        int expectedCount,
        List<string> filesToExtract,
        List<string> fontsToExtract,
        List<string> allValid,
        List<string> results,
        ScriptProgressCallback progressCallback,
        int fileIndex,
        int totalCount,
        ExecutionContext context)
    {
        int validCount = allValid.Count;

        if (validCount == expectedCount && expectedCount > 0)
        {
            _logService.Write("script.track_extractor.completed", LogLevel.Info, LogStatus.Succeeded, $"Извлечение дорожек для '{LogProps.FileName(filePath)}' завершено", source: Name, properties: LogProps.Create("InputName", LogProps.FileName(filePath)).With("Count", validCount).With("Total", expectedCount).With("Verified", true));
            progressCallback(fileIndex, totalCount, "Успешно завершено!", 100.0);
            return ExecutionResult.Succeeded(
                context,
                results,
                outputFile: allValid.FirstOrDefault(),
                outputExists: true,
                cleanupState: CleanupState.Completed);
        }

        if (validCount > 0)
        {
            _logService.Write("script.track_extractor.partially_completed", LogLevel.Warning, LogStatus.PartiallySucceeded, $"Извлечение для '{LogProps.FileName(filePath)}' завершено частично: {validCount} из {expectedCount}", source: Name, properties: LogProps.Create("InputName", LogProps.FileName(filePath)).With("Count", validCount).With("Total", expectedCount).With("Verified", false));
            progressCallback(fileIndex, totalCount, "Завершено частично", 100.0);
            return ExecutionResult.PartiallySucceeded(
                context,
                results,
                errorCode: "partial-extraction",
                outputFile: allValid.FirstOrDefault(),
                outputExists: true,
                cleanupState: CleanupState.Partial);
        }

        RemoveZeroByteArtifacts(filesToExtract.Concat(fontsToExtract));
        string plannedList = string.Join(", ", filesToExtract.Concat(fontsToExtract).Select(p => $"'{Path.GetFileName(p)}'").Take(4));
        if (filesToExtract.Count + fontsToExtract.Count > 4)
        {
            plannedList += $" и ещё {filesToExtract.Count + fontsToExtract.Count - 4}";
        }

        string failMsg = $"❌ Не извлечена ни одна дорожка из {expectedCount} (файл '{Path.GetFileName(filePath)}'): {plannedList}. Проверьте шаблон имени, место на диске и исходные дорожки";
        _logService.Write("script.track_extractor.failed", LogLevel.Error, LogStatus.Failed, $"Не извлечена ни одна дорожка из {expectedCount} для '{LogProps.FileName(filePath)}': ожидались {plannedList}", source: Name, properties: LogProps.Create("ErrorCode", "TRACK_EXTRACTION_FAILED").With("InputName", LogProps.FileName(filePath)).With("Count", validCount).With("Total", expectedCount).With("Verified", false).With("Retryable", true));
        progressCallback(fileIndex, totalCount, "Ошибка выполнения", 0.0);
        results.Add(failMsg);
        return ExecutionResult.Failed(
            context,
            results,
            errorCode: "output-missing",
            outputExists: false,
            retryable: true,
            cleanupState: CleanupState.Completed);
    }

    /// <summary>
    /// Формирует результат по непойманному исключению при извлечении.
    /// </summary>
    private ExecutionResult BuildExtractionExceptionResult(
        Exception ex,
        string filePath,
        List<string> validTracks,
        List<string> validFonts,
        List<string> results,
        ExecutionContext context)
    {
        string errorMsg = $"❌ Ошибка выполнения скрипта для {Path.GetFileName(filePath)}";
        results.Add(errorMsg);
        _logService.Write("script.track_extractor.failed", LogLevel.Error, LogStatus.Failed, $"Извлечение дорожек для '{LogProps.FileName(filePath)}' не выполнено", ex, Name, properties: LogProps.Create("ErrorCode", "TRACK_EXTRACTION_FAILED").With("InputName", LogProps.FileName(filePath)).With("Retryable", true));
        var exceptionValid = validTracks.Concat(validFonts).Where(IsValidArtifact).ToList();
        return ExecutionResult.FromException(
            context,
            ex,
            results,
            errorCode: "track-extraction-exception",
            outputFile: exceptionValid.FirstOrDefault(),
            outputExists: exceptionValid.Count > 0,
            cleanupState: CleanupState.Completed);
    }

    /// <summary>
    /// Возвращает расширение файла для дорожки на основе ее кодека.
    /// </summary>
    private string GetExtensionForTrack(MediaTrack track)
    {
        return AppConstants.ResolveRawExtension(track.Codec, track.TrackType);
    }

    /// <summary>
    /// Очищает имя дорожки от недопустимых символов файловой системы Windows.
    /// </summary>
    private static string SanitizeName(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return string.Empty;
        string clean = name.Trim('\'', '"', ' ');
        clean = SanitizeRegex.Replace(clean, "");
        clean = clean.Replace(" ", "_");
        return clean;
    }

    /// <summary>
    /// Строит уникальное имя дорожки при коллизии в одной очереди.
    /// Первым пробуется детерминированный суффикс _trackXX по ID потока (стабилен между запусками
    /// и виден в панели выбора дорожек), заголовок не используется: он часто пуст или одинаков
    /// у всех дорожек. При повторной коллизии добавляется числовой суффикс _1, _2.
    /// </summary>
    private static string BuildUniqueTrackFilename(
        string baseDir,
        string collidingFilename,
        int trackId,
        HashSet<string> reservedOutPaths)
    {
        string stem = Path.GetFileNameWithoutExtension(collidingFilename);
        string ext = Path.GetExtension(collidingFilename);
        string candidate = $"{stem}_track{trackId:D2}{ext}";
        if (!reservedOutPaths.Contains(Path.Combine(baseDir, candidate)))
        {
            return candidate;
        }

        return BuildUniqueFilename(baseDir, candidate, reservedOutPaths);
    }

    /// <summary>
    /// Строит уникальное имя файла числовым суффиксом _1, _2 при повторной коллизии.
    /// </summary>
    private static string BuildUniqueFilename(
        string baseDir,
        string collidingFilename,
        HashSet<string> reservedOutPaths)
    {
        string stem = Path.GetFileNameWithoutExtension(collidingFilename);
        string ext = Path.GetExtension(collidingFilename);
        int counter = 1;
        string candidate;
        do
        {
            candidate = $"{stem}_{counter}{ext}";
            counter++;
        }
        while (reservedOutPaths.Contains(Path.Combine(baseDir, candidate)));

        return candidate;
    }

    /// <summary>
    /// Форматирует имя выходного файла в соответствии с выбранным шаблоном навигации.
    /// Поддерживает плейсхолдеры: {original}, {lang}, {id}, {title}, {codec} и их синонимы.
    /// </summary>
    private string FormatFilename(
        string originalStem,
        MediaTrack track,
        string ext,
        string nameFormat,
        string nameSuffix)
    {
        string lang = !string.IsNullOrEmpty(track.Language) && track.Language != "und" ? track.Language : "";

        if (!string.IsNullOrEmpty(nameSuffix))
        {
            lang = !string.IsNullOrEmpty(lang) ? $"{lang}_{nameSuffix}" : nameSuffix;
        }

        string trackIdStr = $"track{track.TrackId:D2}";
        string trackTitle = SanitizeName(track.Name);
        string trackCodec = SanitizeName(track.Codec).ToLowerInvariant();

        string name = nameFormat;

        // 1. Подстановка имени оригинального файла
        name = ReplacePlaceholder(name, new[] { "{original}", "{original_name}", "{file_name}" }, originalStem);

        // 2. Подстановка ID дорожки
        name = ReplacePlaceholder(name, new[] { "{id}", "{track_id}" }, trackIdStr);

        // 3. Подстановка названия/заголовка дорожки
        name = ReplacePlaceholder(name, new[] { "{title}", "{track_title}", "{name}" }, trackTitle);

        // 4. Подстановка кодека
        name = ReplacePlaceholder(name, new[] { "{codec}", "{track_codec}" }, trackCodec);

        // 5. Подстановка языка
        name = ReplacePlaceholder(name, new[] { "{lang}", "{language}" }, lang);

        // Очистка от дублирующихся или висящих разделителей
        name = CleanSeparators(name);

        if (string.IsNullOrWhiteSpace(name))
        {
            name = $"{originalStem}_{trackIdStr}";
        }

        return $"{name}{ext}";
    }

    /// <summary>
    /// Безопасно заменяет плейсхолдеры на значения, убирая лишние разделители при отсутствии значения.
    /// </summary>
    private static string ReplacePlaceholder(string template, string[] placeholders, string value)
    {
        foreach (var placeholder in placeholders)
        {
            if (template.Contains(placeholder, StringComparison.OrdinalIgnoreCase))
            {
                if (!string.IsNullOrEmpty(value))
                {
                    template = Regex.Replace(template, Regex.Escape(placeholder), value, RegexOptions.IgnoreCase);
                }
                else
                {
                    template = Regex.Replace(template, "_" + Regex.Escape(placeholder), "", RegexOptions.IgnoreCase);
                    template = Regex.Replace(template, Regex.Escape(placeholder) + "_", "", RegexOptions.IgnoreCase);
                    template = Regex.Replace(template, "-" + Regex.Escape(placeholder), "", RegexOptions.IgnoreCase);
                    template = Regex.Replace(template, Regex.Escape(placeholder) + "-", "", RegexOptions.IgnoreCase);
                    template = Regex.Replace(template, Regex.Escape(placeholder), "", RegexOptions.IgnoreCase);
                }
            }
        }
        return template;
    }

    /// <summary>
    /// Очищает имя от лишних разделителей.
    /// </summary>
    private static string CleanSeparators(string name)
    {
        if (string.IsNullOrEmpty(name)) return string.Empty;

        // 1. Очистка пустых скобок, оставшихся от незаполненных плейсхолдеров
        name = Regex.Replace(name, @"\[\s*\]", "");
        name = Regex.Replace(name, @"\(\s*\)", "");
        name = Regex.Replace(name, @"\{\s*\}", "");

        // 2. Схлопывание дублирующихся разделителей и пробелов
        name = Regex.Replace(name, @"_+", "_");
        name = Regex.Replace(name, @"-+", "-");
        name = Regex.Replace(name, @"\s+", " ");
        name = Regex.Replace(name, @"_-", "-");
        name = Regex.Replace(name, @"-_", "-");

        return name.Trim('_', '-', ' ');
    }

    /// <summary>
    /// Проверяет артефакт по наличию и ненулевому размеру без порога в килобайтах.
    /// </summary>
    private static bool IsValidArtifact(string path)
    {
        try
        {
            return File.Exists(path) && new FileInfo(path).Length > 0;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// Проверяет свежесть артефакта с учётом перезаписи.
    /// </summary>
    private static bool IsFreshArtifact(string path, (long Length, DateTime MtimeUtc)? before, bool overwrite)
    {
        try
        {
            if (!File.Exists(path))
            {
                return false;
            }

            long currentLength = new FileInfo(path).Length;
            if (currentLength <= 0)
            {
                return false;
            }

            if (!before.HasValue)
            {
                return true;
            }

            if (!overwrite)
            {
                return true;
            }

            DateTime currentMtime = File.GetLastWriteTimeUtc(path);
            return currentMtime > before.Value.MtimeUtc || currentLength != before.Value.Length;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// Снимает снепшот размера и времени изменения для проверки свежести.
    /// </summary>
    private static (long Length, DateTime MtimeUtc)? CaptureArtifactSnapshot(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            long length = new FileInfo(path).Length;
            DateTime mtime = File.GetLastWriteTimeUtc(path);
            return (length, mtime);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// Удаляет пустую заглушку (0 байт) перед повторным извлечением.
    /// </summary>
    private void RemoveZeroByteStub(string path)
    {
        try
        {
            if (File.Exists(path) && new FileInfo(path).Length == 0)
            {
                File.Delete(path);
                _logService.Write("script.track_extractor.temp_removed", LogLevel.Debug, LogStatus.Succeeded, "Пустой файл-заглушка удалён перед повторным извлечением", source: Name, properties: LogProps.Create("OutputName", LogProps.FileName(path)).With("CleanupState", "Removed"));
            }
        }
        catch (Exception ex)
        {
            _logService.Write("script.track_extractor.temp_cleanup_failed", LogLevel.Warning, LogStatus.Failed, "Пустой файл-заглушка не удалён", ex, Name, properties: LogProps.Create("ErrorCode", "TEMP_CLEANUP_FAILED").With("OutputName", LogProps.FileName(path)).With("CleanupState", "Failed"));
        }
    }

    /// <summary>
    /// Удаляет только пустые артефакты после сбоя, валидные файлы сохраняет.
    /// </summary>
    private void RemoveZeroByteArtifacts(IEnumerable<string> paths)
    {
        foreach (var path in paths)
        {
            RemoveZeroByteStub(path);
        }
    }

    /// <summary>
    /// Безопасно подчищает частично записанные файлы с диска в случае отмены операции.
    /// </summary>
    private void CleanupIfCancelled(params string[] filePaths)
    {
        foreach (var path in filePaths)
        {
            if (File.Exists(path))
            {
                try
                {
                    File.Delete(path);
                    _logService.Write("script.track_extractor.temp_removed", LogLevel.Debug, LogStatus.Succeeded, "Временный недописанный файл удалён", source: Name, properties: LogProps.Create("OutputName", LogProps.FileName(path)).With("CleanupState", "Removed"));
                }
                catch (Exception ex)
                {
                    _logService.Write("script.track_extractor.temp_cleanup_failed", LogLevel.Warning, LogStatus.Failed, "Временный файл не удалён при отмене операции", ex, Name, properties: LogProps.Create("ErrorCode", "TEMP_CLEANUP_FAILED").With("OutputName", LogProps.FileName(path)).With("CleanupState", "Failed"));
                }
            }
        }
    }
}
