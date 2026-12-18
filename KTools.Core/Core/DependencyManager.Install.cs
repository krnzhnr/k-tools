// -*- coding: utf-8 -*-
using System.Diagnostics;

using KTools_App.Diagnostics;

namespace KTools_App.Core;

public partial class DependencyManager
{
    private const string DepsReleaseTag = "deps-v1";
    // Стабильный канал зависимостей: тег обновляется только сборкой с main
    // (см. .github/workflows/upload-dependencies.yml), пуш в develop его не трогает.
    private const string DepsBaseUrl = $"https://github.com/krnzhnr/k-tools/releases/download/{DepsReleaseTag}";

    /// <summary>
    /// Минимальный интервал между событиями прогресса скачивания одной зависимости (ишью 141).
    /// Дополняет дедупликацию и временное окно в DependencySetupViewModel: шторм событий
    /// на каждый 8-КБ чанк не уходит дальше очереди диспетчера.
    /// </summary>
    private const int ProgressEventThrottleMs = 100;

    /// <summary>
    /// Проверяет, установлены ли все обязательные зависимости приложения.
    /// </summary>
    public bool AreRequiredDependenciesInstalled()
    {
        return _registry.Where(d => d.IsRequired).All(IsBinaryPresent);
    }

    /// <summary>
    /// Запускает асинхронный процесс скачивания и установки зависимости.
    /// </summary>
    /// <param name="key">Уникальный ключ зависимости.</param>
    public async Task InstallDependencyAsync(string key)
    {
        var dep = _registry.FirstOrDefault(d => d.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
        if (dep == null)
        {
            _logService.Write(
                "dependency.install.unknown_key",
                LogLevel.Error,
                LogStatus.Failed,
                $"Запрошена установка неизвестной зависимости '{LogRedactor.CompactSafeToken(key)}'",
                source: SourceName,
                properties: LogProps
                    .Create("Key", LogRedactor.CompactSafeToken(key))
                    .With("ErrorCode", "DEPENDENCY_NOT_IN_MANIFEST"));
            InstallFinished?.Invoke(key, false, "Зависимость не найдена в реестре манифеста.");
            return;
        }

        if (GetBinarySource(key) != BinarySource.Builtin)
        {
            _logService.Write(
                "dependency.install.skipped",
                LogLevel.Info,
                LogStatus.Skipped,
                $"Установка зависимости '{dep.DisplayName}' пропущена: задан свой источник бинарника",
                source: SourceName,
                properties: LogProps
                    .Create("Key", LogRedactor.CompactSafeToken(dep.Key))
                    .With("ErrorCode", "BINARY_SOURCE_CUSTOM"));
            InstallFinished?.Invoke(key, false, "Для зависимости задан свой путь или поиск в PATH: сначала сбросьте источник к встроенным.");
            return;
        }

        lock (_activeDownloads)
        {
            if (_activeDownloads.ContainsKey(key))
            {
                return; // Процесс уже запущен
            }
            var cts = new CancellationTokenSource();
            _activeDownloads[key] = cts;
        }

        _logService.Write(
            "dependency.install.started",
            LogLevel.Info,
            LogStatus.Running,
            $"Начата установка зависимости '{dep.DisplayName}'",
            source: SourceName,
            properties: LogProps
                .Create("Key", LogRedactor.CompactSafeToken(dep.Key))
                .With("Group", dep.DisplayName));

        // Предварительная проверка доступности бинарных файлов на запись (не заняты ли они другими процессами)
        string verifyPath = Path.Combine(BinDir, dep.Subfolder, dep.VerifyBinary);
        if (File.Exists(verifyPath))
        {
            try
            {
                using (var testStream = new FileStream(verifyPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                {
                    // Файл свободно доступен для перезаписи
                }
            }
            catch (IOException ex)
            {
                _logService.Write("dependency.binary_locked", LogLevel.Warning, LogStatus.Skipped, $"Исполняемый файл зависимости '{key}' заблокирован другим процессом", ex, "DependencyManager");
                InstallFinished?.Invoke(key, false, $"Файл '{dep.VerifyBinary}' заблокирован. Остановите активные задачи кодирования/загрузки в KTools или сторонний процесс, использующий этот файл, и повторите попытку.");
                lock (_activeDownloads)
                {
                    if (_activeDownloads.TryGetValue(key, out var cts))
                    {
                        cts.Dispose();
                        _activeDownloads.Remove(key);
                    }
                }
                return;
            }
        }

        SetStatus(key, DependencyStatus.Downloading);
        string tempArchivePath = Path.Combine(Path.GetTempPath(), dep.ArchiveName);

        try
        {
            // 1. Асинхронное скачивание архива
            string downloadUrl = await ResolveDownloadUrlAsync(key, dep);
            await DownloadArchiveAsync(key, dep, downloadUrl, tempArchivePath);
            if (!VerifyArchiveHash(key, dep, tempArchivePath))
            {
                return;
            }

            // 2. Распаковка архива
            string? destinationFolder = PrepareDestinationFolder(key, dep);
            if (destinationFolder == null)
            {
                return;
            }

            var cancellationToken = _activeDownloads[key].Token;
            await UnpackArchiveAsync(key, dep, tempArchivePath, destinationFolder, cancellationToken);
            // Декодеры eac3to ставятся их же тихим установщиком с повышением прав
            await InstallEac3toDecodersAsync(key, dep, destinationFolder, cancellationToken);

            // 3. Верификация установки
            await VerifyInstallationAsync(key, dep);
        }
        catch (OperationCanceledException)
        {
            SetStatus(key, DependencyStatus.NotInstalled);
            _logService.Write(
                "dependency.install_cancelled",
                LogLevel.Info,
                LogStatus.Cancelled,
                $"Установка зависимости '{dep.DisplayName}' отменена по запросу пользователя",
                null,
                "DependencyManager",
                properties: new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["Key"] = key,
                    ["ErrorCode"] = "cancelled"
                });
            InstallFinished?.Invoke(key, false, "Установка отменена пользователем.");
        }
        catch (Exception ex)
        {
            SetStatus(key, DependencyStatus.Error);
            _logService.Write(
                "dependency.install_failed",
                LogLevel.Error,
                LogStatus.Failed,
                $"Критический сбой в процессе загрузки, верификации или распаковки зависимости '{dep.DisplayName}' (ключ: {dep.Key})",
                ex,
                "DependencyManager",
                properties: new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["Key"] = key,
                    ["Stage"] = "install",
                    ["ErrorCode"] = "install-failed",
                    ["Retryable"] = true
                });
            InstallFinished?.Invoke(key, false, "Не удалось установить зависимость. Подробности в журнале приложения.");
        }
        finally
        {
            // Безопасное удаление временного архива
            if (File.Exists(tempArchivePath))
            {
                try { File.Delete(tempArchivePath); } catch { /* Игнорируем ошибки удаления временных файлов */ }
            }

            lock (_activeDownloads)
            {
                if (_activeDownloads.TryGetValue(key, out var cts))
                {
                    cts.Dispose();
                    _activeDownloads.Remove(key);
                }
            }

            lock (_downloadProgress)
            {
                _downloadProgress.Remove(key);
            }

            lock (_downloadSpeed)
            {
                _downloadSpeed.Remove(key);
            }
        }
    }

    /// <summary>
    /// Определяет адрес архива зависимости: свой адрес из реестра, адрес релиза или динамически разрешённый.
    /// </summary>
    /// <param name="key">Уникальный ключ зависимости.</param>
    /// <param name="dep">Описание зависимости из реестра.</param>
    /// <returns>Адрес, с которого скачивается архив.</returns>
    private async Task<string> ResolveDownloadUrlAsync(string key, DependencyInfo dep)
    {
        string downloadUrl = !string.IsNullOrEmpty(dep.CustomDownloadUrl)
            ? dep.CustomDownloadUrl
            : $"{DepsBaseUrl}/{dep.ArchiveName}";

        // Для компонентов Whisper без пина хеша динамически получаем актуальный URL
        // релиза с бинарными сборками, если доступен. Записи с заданным Sha256 качают
        // строго pinned-URL из реестра (ишью 84: детерминизм и проверяемость поставки).
        if (key.StartsWith("whisper_", StringComparison.OrdinalIgnoreCase) && string.IsNullOrWhiteSpace(dep.Sha256))
        {
            string resolvedUrl = await ResolveWhisperDownloadUrlAsync(key, dep.ArchiveName, downloadUrl);
            if (!string.IsNullOrEmpty(resolvedUrl))
            {
                downloadUrl = resolvedUrl;
            }
        }

        return downloadUrl;
    }

    /// <summary>
    /// Скачивает архив зависимости во временный файл, отправляя прогресс и скорость скачивания.
    /// </summary>
    /// <param name="key">Уникальный ключ зависимости.</param>
    /// <param name="dep">Описание зависимости из реестра.</param>
    /// <param name="downloadUrl">Адрес архива.</param>
    /// <param name="tempArchivePath">Путь временного файла архива.</param>
    private async Task DownloadArchiveAsync(string key, DependencyInfo dep, string downloadUrl, string tempArchivePath)
    {
        _logService.Write(
            "dependency.download_started",
            LogLevel.Info,
            LogStatus.Running,
            $"Начало скачивания архива зависимости '{key}'",
            null,
            "DependencyManager",
            properties: new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["Key"] = key,
                ["Stage"] = "download",
                ["HostLabel"] = SafeHostLabel(downloadUrl),
                ["FileName"] = dep.ArchiveName
            });
        var downloadToken = _activeDownloads[key].Token;
        using (var response = await _httpClient.GetAsync(new Uri(downloadUrl), HttpCompletionOption.ResponseHeadersRead, downloadToken))
        {
            response.EnsureSuccessStatusCode();
            long? totalBytes = response.Content.Headers.ContentLength;

            using (var contentStream = await response.Content.ReadAsStreamAsync(downloadToken))
            using (var fileStream = new FileStream(tempArchivePath, FileMode.Create, FileAccess.Write, FileShare.None, 8192, true))
            {
                var buffer = new byte[8192];
                long totalRead = 0;
                int bytesRead;
                var stopwatch = Stopwatch.StartNew();
                long lastBytesRead = 0;
                var lastSpeedUpdate = DateTime.UtcNow;
                // Троттлинг источника прогресса (ишью 141): событие уходит только при смене
                // процента и не чаще окна; кэш _downloadProgress обновляется всегда.
                int lastFiredProgressPercent = -1;
                int lastFiredProgressTick = Environment.TickCount;

                var token = downloadToken;

                while ((bytesRead = await contentStream.ReadAsync(buffer, token)) != 0)
                {
                    token.ThrowIfCancellationRequested();

                    await fileStream.WriteAsync(buffer.AsMemory(0, bytesRead), token);
                    totalRead += bytesRead;

                    // Расчет и отправка прогресса скачивания
                    if (totalBytes.HasValue && totalBytes.Value > 0)
                    {
                        int pct = (int)((totalRead * 100) / totalBytes.Value);
                        lock (_downloadProgress)
                        {
                            _downloadProgress[key] = pct;
                        }

                        // Временное окно поверх дедупликации: событие при смене процента
                        // и не чаще раза в 100 мс; финальные 100% уходят всегда.
                        // Дедупликация и второе окно живут в DependencySetupViewModel.
                        if (pct != lastFiredProgressPercent
                            && (pct >= 100 || unchecked(Environment.TickCount - lastFiredProgressTick) >= ProgressEventThrottleMs))
                        {
                            lastFiredProgressPercent = pct;
                            lastFiredProgressTick = Environment.TickCount;
                            ProgressChanged?.Invoke(key, pct);
                        }
                    }

                    // Расчет и отправка скорости скачивания раз в секунду
                    var now = DateTime.UtcNow;
                    double elapsedSeconds = (now - lastSpeedUpdate).TotalSeconds;
                    if (elapsedSeconds >= 1.0)
                    {
                        long bytesDelta = totalRead - lastBytesRead;
                        double speedBytesPerSec = bytesDelta / elapsedSeconds;
                        string formattedSpeed = FormatSpeed(speedBytesPerSec);
                        lock (_downloadSpeed)
                        {
                            _downloadSpeed[key] = formattedSpeed;
                        }
                        SpeedUpdated?.Invoke(key, formattedSpeed);

                        lastBytesRead = totalRead;
                        lastSpeedUpdate = now;
                    }
                }
            }
        }

        _logService.Write(
            "dependency.download_completed",
            LogLevel.Info,
            LogStatus.Succeeded,
            $"Файл/архив '{dep.ArchiveName}' успешно скачан на диск",
            null,
            "DependencyManager",
            properties: new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["Key"] = key,
                ["Stage"] = "download",
                ["FileName"] = dep.ArchiveName
            });
    }

    /// <summary>
    /// Сверяет контрольную сумму скачанного архива до распаковки и запуска.
    /// </summary>
    /// <param name="key">Уникальный ключ зависимости.</param>
    /// <param name="dep">Описание зависимости из реестра.</param>
    /// <param name="tempArchivePath">Путь скачанного архива.</param>
    /// <returns>true, если архив можно распаковывать; false — установка прервана.</returns>
    private bool VerifyArchiveHash(string key, DependencyInfo dep, string tempArchivePath)
    {
        // Сверка целостности до распаковки и запуска: подмена детектируется здесь,
        // отбракованный файл удаляется и установка прерывается с понятной ошибкой.
        if (!string.IsNullOrWhiteSpace(dep.Sha256))
        {
            try
            {
                FileIntegrity.VerifySha256(tempArchivePath, dep.Sha256);
                _logService.Write(
                    "dependency.hash.verified",
                    LogLevel.Debug,
                    LogStatus.Succeeded,
                    "Контрольная сумма скачанного файла совпала с ожидаемой",
                    source: SourceName,
                    properties: LogProps
                        .Create("Key", LogRedactor.CompactSafeToken(dep.Key))
                        .With("FileName", LogProps.FileName(dep.ArchiveName))
                        .With("Fingerprint", LogProps.Fingerprint(dep.Sha256)));
                return true;
            }
            catch (Exception ex) when (ex is InvalidDataException || ex is FileNotFoundException || ex is IOException || ex is UnauthorizedAccessException)
            {
                try
                {
                    if (File.Exists(tempArchivePath))
                    {
                        File.Delete(tempArchivePath);
                    }
                }
                catch { /* Игнорируем ошибки удаления отбракованного файла */ }
                SetStatus(key, DependencyStatus.Error);
                _logService.Write(
                    "dependency.hash.mismatch",
                    LogLevel.Error,
                    LogStatus.Failed,
                    "Скачанный файл не прошёл проверку целостности и удалён, установка прервана",
                    ex,
                    SourceName,
                    properties: LogProps
                        .Create("Key", LogRedactor.CompactSafeToken(dep.Key))
                        .With("FileName", LogProps.FileName(dep.ArchiveName))
                        .With("ErrorCode", "DEPENDENCY_HASH_MISMATCH"));
                InstallFinished?.Invoke(key, false, "Скачанный файл не прошёл проверку целостности (хеш SHA-256 не совпал). Файл удалён, повторите попытку позже.");
                return false;
            }
        }
        else
        {
            _logService.Write(
                "dependency.hash.skipped",
                LogLevel.Warning,
                LogStatus.Skipped,
                "Для зависимости не задан ожидаемый хеш, проверка целостности пропущена",
                source: SourceName,
                properties: LogProps
                    .Create("Key", LogRedactor.CompactSafeToken(dep.Key))
                    .With("FileName", LogProps.FileName(dep.ArchiveName))
                    .With("Reason", "HashNotPinned"));
            return true;
        }
    }

    /// <summary>
    /// Готовит папку установки: создаёт её и очищает от файлов прошлой версии.
    /// </summary>
    /// <param name="key">Уникальный ключ зависимости.</param>
    /// <param name="dep">Описание зависимости из реестра.</param>
    /// <returns>Путь папки установки либо null, если нет прав доступа.</returns>
    private string? PrepareDestinationFolder(string key, DependencyInfo dep)
    {
        string destinationFolder = Path.Combine(BinDir, dep.Subfolder);

        // Гарантируем наличие целевых папок и очистку от старых файлов перед новой распаковкой
        try
        {
            if (Directory.Exists(destinationFolder))
            {
                // Если папка уже существовала, очищаем её содержимое перед установкой/обновлением,
                // чтобы исключить дублирование и накопление устаревших файлов
                try
                {
                    var di = new DirectoryInfo(destinationFolder);
                    foreach (var file in di.GetFiles())
                    {
                        try { file.Delete(); } catch { /* Игнорируем заблокированные файлы */ }
                    }
                    foreach (var dir in di.GetDirectories())
                    {
                        try { dir.Delete(true); } catch { /* Игнорируем вложенные каталоги с блокировками */ }
                    }
                }
                catch (Exception ex)
                {
                    _logService.Write(
                        "dependency.precleanup_failed",
                        LogLevel.Warning,
                        LogStatus.PartiallySucceeded,
                        "Предупреждение при предварительной очистке папки установки зависимости",
                        ex,
                        "DependencyManager",
                        properties: new Dictionary<string, object?>(StringComparer.Ordinal)
                        {
                            ["Key"] = key,
                            ["Stage"] = "precleanup",
                            ["ErrorCode"] = "precleanup-failed"
                        });
                }
            }
            else
            {
                Directory.CreateDirectory(destinationFolder);
            }
        }
        catch (UnauthorizedAccessException ex)
        {
            SetStatus(key, DependencyStatus.Error);
            string errMsg = $"Нет прав доступа для создания папки установки зависимости '{dep.DisplayName}'. " +
                "Это может быть связано с ограничениями MSIX или прав пользователя. " +
                "Убедитесь, что приложение запущено от правильного пользователя.";
            _logService.Write(
                "dependency.access_denied",
                LogLevel.Error,
                LogStatus.Failed,
                $"Ошибка доступа при распаковке/установке '{dep.DisplayName}'",
                ex,
                "DependencyManager",
                properties: LogProps
                    .Create("Key", LogRedactor.CompactSafeToken(key))
                    .With("Group", dep.DisplayName)
                    .With("ErrorCode", "DEPENDENCY_INSTALL_ACCESS_DENIED"));
            InstallFinished?.Invoke(key, false, errMsg);
            return null;
        }

        return destinationFolder;
    }

    /// <summary>
    /// Раскладывает скачанный файл по месту: копирует одиночный бинарник или распаковывает архив.
    /// </summary>
    /// <param name="key">Уникальный ключ зависимости.</param>
    /// <param name="dep">Описание зависимости из реестра.</param>
    /// <param name="tempArchivePath">Путь скачанного файла.</param>
    /// <param name="destinationFolder">Папка установки.</param>
    /// <param name="cancellationToken">Токен отмены установки.</param>
    private async Task UnpackArchiveAsync(string key, DependencyInfo dep, string tempArchivePath, string destinationFolder, CancellationToken cancellationToken)
    {
        if (dep.IsRawExecutable)
        {
            _logService.Write(
                "dependency.install.binary_copy_started",
                LogLevel.Debug,
                LogStatus.Running,
                "Исполняемый файл зависимости копируется в целевую папку",
                source: SourceName,
                properties: LogProps
                    .Create("Key", LogRedactor.CompactSafeToken(dep.Key))
                    .With("FileName", LogProps.FileName(destinationFolder)));
            string targetPath = Path.Combine(destinationFolder, dep.VerifyBinary);
            if (File.Exists(targetPath))
            {
                try { File.Delete(targetPath); } catch { /* Игнорируем ошибки удаления старого файла */ }
            }
            File.Move(tempArchivePath, targetPath, true);
            _logService.Write(
                "dependency.install.binary_copied",
                LogLevel.Debug,
                LogStatus.Succeeded,
                "Исполняемый файл зависимости скопирован в целевую папку",
                source: SourceName,
                properties: LogProps
                    .Create("Key", LogRedactor.CompactSafeToken(dep.Key))
                    .With("FileName", dep.VerifyBinary));
        }
        else
        {
            // 2. Распаковка архива
            SetStatus(key, DependencyStatus.Extracting);
            _logService.Write(
                "dependency.install.archive_extract_started",
                LogLevel.Debug,
                LogStatus.Running,
                "Начата распаковка архива зависимости",
                source: SourceName,
                properties: LogProps
                    .Create("Key", LogRedactor.CompactSafeToken(dep.Key))
                    .With("FileName", LogProps.FileName(dep.ArchiveName)));
            await _archiveExtractor.ExtractAsync(dep, tempArchivePath, destinationFolder, cancellationToken);
            _logService.Write(
                "dependency.install.archive_extract_completed",
                LogLevel.Debug,
                LogStatus.Succeeded,
                "Архив зависимости распакован",
                source: SourceName,
                properties: LogProps
                    .Create("Key", LogRedactor.CompactSafeToken(dep.Key))
                    .With("FileName", LogProps.FileName(dep.ArchiveName)));
        }
    }

    /// <summary>
    /// Запускает тихую установку декодеров eac3to с повышением прав после распаковки архива.
    /// </summary>
    /// <param name="key">Уникальный ключ зависимости.</param>
    /// <param name="dep">Описание зависимости из реестра.</param>
    /// <param name="destinationFolder">Папка установки.</param>
    /// <param name="cancellationToken">Токен отмены установки.</param>
    private async Task InstallEac3toDecodersAsync(string key, DependencyInfo dep, string destinationFolder, CancellationToken cancellationToken)
    {
        // Если устанавливаем декодеры eac3to, нужно запустить тихую установку с повышением прав
        if (key.Equals("eac3to_decoders", StringComparison.OrdinalIgnoreCase))
        {
            string setupPath = Path.Combine(destinationFolder, dep.VerifyBinary);
            if (File.Exists(setupPath))
            {
                _logService.Write(
                    "dependency.eac3to_decoders.setup_started",
                    LogLevel.Debug,
                    LogStatus.Running,
                    "Запущен тихий установщик декодеров eac3to с повышением прав",
                    source: SourceName,
                    properties: LogProps
                        .Create("Key", LogRedactor.CompactSafeToken(dep.Key))
                        .With("FileName", LogProps.FileName(setupPath))
                        .With("IsAdmin", true));
                // Ишью 84: повышение прав здесь обосновано и сохранено осознанно.
                // Официальный установщик декодеров пишет DirectShow-фильтры в System32/SysWOW64
                // и разделы HKLM — без администратора установка невозможна. Запуск строго
                // по явному действию пользователя на странице «Компоненты», событие логируется
                // с IsAdmin. Целостность архива перед запуском уже сверена по Sha256 выше.
                var startInfo = new ProcessStartInfo
                {
                    FileName = setupPath,
                    Arguments = "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART",
                    UseShellExecute = true,
                    Verb = "runas"
                };

                try
                {
                    using var process = Process.Start(startInfo);
                    if (process != null)
                    {
                        _logService.Write(
                            "dependency.eac3to_decoders.setup_waiting",
                            LogLevel.Debug,
                            LogStatus.Running,
                            "Ожидание завершения установщика декодеров eac3to",
                            source: SourceName,
                            properties: LogProps.Create("Key", LogRedactor.CompactSafeToken(dep.Key)));
                        await process.WaitForExitAsync(cancellationToken);
                        _logService.Write(
                            "dependency.eac3to_decoders.setup_completed",
                            LogLevel.Debug,
                            LogStatus.Succeeded,
                            "Установщик декодеров eac3to завершил работу",
                            source: SourceName,
                            properties: LogProps
                                .Create("Key", LogRedactor.CompactSafeToken(dep.Key))
                                .With("ExitCode", process.ExitCode));
                    }
                    else
                    {
                        throw new InvalidOperationException("Не удалось инициализировать процесс установщика декодеров.");
                    }
                }
                catch (Exception ex)
                {
                    _logService.Write(
                        "dependency.eac3to_installer_failed",
                        LogLevel.Error,
                        LogStatus.Failed,
                        "Ошибка при выполнении тихого установщика декодеров eac3to",
                        ex,
                        "DependencyManager",
                        properties: LogProps
                            .Create("Key", LogRedactor.CompactSafeToken(dep.Key))
                            .With("Tool", "eac3to_decoders")
                            .With("ErrorCode", "EAC3TO_SETUP_FAILED"));
                    throw new InvalidOperationException("Не удалось выполнить тихий установщик декодеров eac3to.", ex);
                }
            }
            else
            {
                string missingSetupErr = $"Файл установщика декодеров '{setupPath}' не найден после распаковки архива.";
                _logService.Write(
                    "dependency.eac3to_decoders.setup_missing",
                    LogLevel.Error,
                    LogStatus.Failed,
                    "Файл установщика декодеров eac3to не найден",
                    source: SourceName,
                    properties: LogProps
                        .Create("Key", LogRedactor.CompactSafeToken(dep.Key))
                        .With("FileName", LogProps.FileName(setupPath))
                        .With("ErrorCode", "EAC3TO_SETUP_MISSING"));
                throw new FileNotFoundException(missingSetupErr);
            }
        }
    }

    /// <summary>
    /// Проверяет установку после распаковки: обновляет статусы, сбрасывает кэш версий и пробу NVENC.
    /// </summary>
    /// <param name="key">Уникальный ключ зависимости.</param>
    /// <param name="dep">Описание зависимости из реестра.</param>
    private async Task VerifyInstallationAsync(string key, DependencyInfo dep)
    {
        // 3. Верификация установки
        RefreshAllStatuses();
        if (IsInstalled(key))
        {
            lock (_cachedVersions)
            {
                _cachedVersions.Remove(key);
                if (key.Equals("ffmpeg", StringComparison.OrdinalIgnoreCase))
                {
                    _cachedVersions.Remove("qaac");
                }
            }
            InvalidatePersistentCachedVersion(key);
            if (key.Equals("ffmpeg", StringComparison.OrdinalIgnoreCase))
            {
                InvalidatePersistentCachedVersion("qaac");
            }
            lock (_updatesAvailable)
            {
                _updatesAvailable[key] = false;
            }
            SetStatus(key, DependencyStatus.Installed);
            _logService.Write(
                "dependency.install.verified",
                LogLevel.Info,
                LogStatus.Succeeded,
                $"Зависимость '{dep.DisplayName}' установлена и проверена",
                source: SourceName,
                properties: LogProps
                    .Create("Key", LogRedactor.CompactSafeToken(dep.Key))
                    .With("Group", dep.DisplayName)
                    .With("Verified", true));
            InstallFinished?.Invoke(key, true, string.Empty);

            // После установки FFmpeg повторно определяем аппаратные возможности (NVENC):
            // кэш мог быть инициализирован, когда бинарник ещё отсутствовал.
            // Интерфейс о завершении пробы уведомляет сам кэш (событие CapabilitiesInitialized),
            // поэтому отдельное сообщение здесь не отправляется.
            if (key.Equals("ffmpeg", StringComparison.OrdinalIgnoreCase))
            {
                _hardwareCache.Invalidate();
                await _hardwareCache.InitializeAsync();
            }
        }
        else
        {
            SetStatus(key, DependencyStatus.Error);
            string err = $"Файл-маркер '{dep.VerifyBinary}' отсутствует на диске после распаковки.";
            _logService.Write(
                "dependency.install.verify_failed",
                LogLevel.Error,
                LogStatus.Failed,
                $"Зависимость '{dep.DisplayName}' не прошла проверку после установки",
                source: SourceName,
                properties: LogProps
                    .Create("Key", LogRedactor.CompactSafeToken(dep.Key))
                    .With("Group", dep.DisplayName)
                    .With("Verified", false)
                    .With("ErrorCode", "DEPENDENCY_VERIFY_FAILED"));
            InstallFinished?.Invoke(key, false, err);
        }
    }

    /// <summary>
    /// Отменяет активную задачу загрузки/установки указанной зависимости.
    /// </summary>
    public void CancelInstallation(string key)
    {
        lock (_activeDownloads)
        {
            if (_activeDownloads.TryGetValue(key, out var cts))
            {
                cts.Cancel();
            }
        }
    }

    /// <summary>
    /// Вспомогательный метод для форматирования скорости скачивания в человекочитаемый вид.
    /// </summary>
    private static string FormatSpeed(double bytesPerSec)
    {
        if (bytesPerSec >= 1048576)
        {
            return $"{bytesPerSec / 1048576:F1} МБ/с";
        }
        if (bytesPerSec >= 1024)
        {
            return $"{bytesPerSec / 1024:F1} КБ/с";
        }
        return $"{bytesPerSec:F0} Б/с";
    }
}
