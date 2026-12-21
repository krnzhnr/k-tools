// -*- coding: utf-8 -*-
using System.Text;
using System.Text.RegularExpressions;

using KTools_App.Core;
using KTools_App.Diagnostics;
using KTools_App.Infrastructure;
using KTools_App.Models;
using KTools_App.Services.Contracts;

using ExecutionContext = KTools_App.Models.ExecutionContext;

namespace KTools_App.Scripts;

/// <summary>
/// Скрипт загрузки медиаконтента из сети через утилиту yt-dlp.
/// Поддерживает индивидуальный выбор качества видео и аудио, скачивание субтитров и отображение прогресса.
/// </summary>
public sealed class MediaDownloaderScript : AbstractScript
{
    private static readonly Regex ProgressRegex = new(@"\[download\]\s+(\d+(?:\.\d+)?)%\s+of", RegexOptions.Compiled);

    /// <summary>
    /// Вайтлист кодов языков субтитров: 2-8 латинских букв с необязательным регионом через дефис.
    /// Всё, что не подошло (кавычки, пробелы, флаги), отбрасывается и в командную строку не попадает.
    /// </summary>
    private static readonly Regex SubtitleCodeAllowlist = new(@"^[A-Za-z]{2,8}(?:-[A-Za-z]{2,8})?$", RegexOptions.Compiled);

    public override string Name => AppConstants.ScriptMetadata.MediaDownloaderName;
    public override string Description => AppConstants.ScriptMetadata.MediaDownloaderDesc;
    public override string Category => AppConstants.ScriptCategory.Network;
    public override string IconName => AppConstants.ScriptIcons.MediaDownloader;
    public override string[] FileExtensions => new[] { ".url", ".html" }; // Виртуальные расширения

    public override string FirstTabHeader => "Загрузка";
    public override bool ShowUrlInputBar => true;

    public override string[] RequiredDependencies => new[] { "yt-dlp", "ffmpeg" };

    public override List<SettingField> SettingsSchema => new()
    {
        new SettingField("VideoContainer", "Контейнер видео", SettingType.Combo, "Авто", "Формат сохранения",
            comment: "Целевой видеоконтейнер при объединении видео и аудиодорожек",
            options: new List<string> { "Авто", "MP4", "MKV" }),
        new SettingField("AudioFormat", "Формат аудио", SettingType.Combo, "Исходный", "Формат сохранения",
            comment: "Формат сохранения аудиофайлов при выборе только звуковой дорожки",
            options: new List<string> { "Исходный", "MP3 (320k)", "M4A (AAC)", "FLAC", "Opus" }),
        new SettingField("ForceOverwrite", "Перезаписывать существующие файлы", SettingType.Checkbox, false, "Формат сохранения",
            comment: "Принудительно скачивать и перезаписывать медиафайлы при повторном запуске"),
        new SettingField("DownloadSubtitles", "Скачивать субтитры", SettingType.Checkbox, false, "Субтитры"),
        new SettingField("EmbedSubtitles", "Встраивать субтитры в видео", SettingType.Checkbox, true, "Субтитры",
            visibleIfKey: "DownloadSubtitles",
            visibleIfValues: new List<string> { "True" }),
        new SettingField("CleanSubtitles", "Очищать и форматировать субтитры (WebVTT)", SettingType.Checkbox, true, "Субтитры",
            visibleIfKey: "DownloadSubtitles",
            visibleIfValues: new List<string> { "True" }),
        new SettingField("AdditionalArgs", "Дополнительные аргументы yt-dlp", SettingType.Text, string.Empty, "Дополнительно")
    };

    public MediaDownloaderScript(ILogService logService, ISettingsManager settingsManager, IPathManager pathManager)
        : base(logService, settingsManager, pathManager)
    {
    }

    /// <summary>
    /// Проверяет ссылку до первого запуска yt-dlp: только http/https без пробелов, кавычек и управляющих символов.
    /// </summary>
    public static bool IsValidDownloadUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return false;
        }

        string candidate = url.Trim();
        foreach (char character in candidate)
        {
            if (char.IsWhiteSpace(character) || char.IsControl(character))
            {
                return false;
            }

            if (character is '"' or '\'' or '<' or '>' or '\\' or '^' or '`')
            {
                return false;
            }
        }

        if (!Uri.TryCreate(candidate, UriKind.Absolute, out Uri? uri))
        {
            return false;
        }

        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
        {
            return false;
        }

        return !string.IsNullOrEmpty(uri.Host);
    }

    /// <summary>
    /// Проверяет код языка субтитров из JSON сайта по вайтлисту.
    /// </summary>
    public static bool IsSafeSubtitleCode(string? code)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            return false;
        }

        string candidate = code.Trim();
        if (candidate.Length is < 2 or > 10)
        {
            return false;
        }

        return SubtitleCodeAllowlist.IsMatch(candidate);
    }

    /// <summary>
    /// Разбивает дополнительные аргументы пользователя на токены с учётом кавычек.
    /// </summary>
    private static List<string> SplitAdditionalArgs(string additionalArgs)
    {
        var tokens = new List<string>();
        var current = new StringBuilder();
        bool inQuotes = false;
        foreach (char character in additionalArgs)
        {
            if (character == '"')
            {
                inQuotes = !inQuotes;
                continue;
            }

            if (char.IsWhiteSpace(character) && !inQuotes)
            {
                if (current.Length > 0)
                {
                    tokens.Add(current.ToString());
                    current.Clear();
                }

                continue;
            }

            current.Append(character);
        }

        if (current.Length > 0)
        {
            tokens.Add(current.ToString());
        }

        return tokens;
    }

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
        string hostLabel = SafeHostLabel(filePath);
        ProcessExecutionContext processContext = ProcessExecutionContext.FromOperation(
            context.OperationId,
            "yt-dlp",
            context.ItemId);

        // 1. Проверка ссылки до первого запуска yt-dlp
        ExecutionResult? invalidUrlFailure = RejectInvalidUrl(filePath, results, context, processContext);
        if (invalidUrlFailure is not null)
        {
            return invalidUrlFailure;
        }

        // 2. Настройки скрипта и выбранные в очереди качество и субтитры
        (string videoContainer, string audioFormatSetting, bool forceOverwrite, bool downloadSubs, bool embedSubs, bool cleanSubs, string additionalArgs) =
            ReadDownloadSettings(settings);
        (string formatArgValue, bool isAudioOnly, string subtitleCode) = ResolveQueueSelection(filePath);

        // 3. Директория сохранения и снимок файлов до запуска
        (string targetDir, DateTime downloadStartedUtc, HashSet<string> filesBefore, ExecutionResult? directoryFailure) =
            PrepareTargetDirectory(outputPath, results, context, processContext, hostLabel);
        if (directoryFailure is not null)
        {
            return directoryFailure;
        }

        // 4. Проверка наличия исполняемого файла yt-dlp
        (string ytdlpPath, ExecutionResult? dependencyFailure) =
            ResolveYtdlpPath(results, context, processContext, hostLabel);
        if (dependencyFailure is not null)
        {
            return dependencyFailure;
        }

        progressCallback(fileIndex, totalCount, "Запуск скачивания...", 0.0);

        // 5. Аргументы yt-dlp
        List<string> args = BuildDownloadArguments(
            filePath,
            targetDir,
            formatArgValue,
            forceOverwrite,
            isAudioOnly,
            audioFormatSetting,
            videoContainer,
            downloadSubs,
            subtitleCode,
            embedSubs,
            additionalArgs);

        // 6. Прогон yt-dlp: журнал вывода, прогресс и обработка сбоя процесса
        var runner = new DirectProcessRunner(_logService);
        var journalLimiter = new ProcessOutputRateLimiter(4, 1000);
        int lastRaiseTick = Environment.TickCount;

        void AppendJournal(string prefix, string line)
        {
            if (!journalLimiter.TryAcquire())
            {
                return;
            }

            lock (results)
            {
                AppendToLog(prefix + LogRedactor.Default.RedactDetailToken(line) + "\r\n");
                TrimSavedLogToTail(50000, 40000);
            }
        }

        ProcessResult runResult;
        using var linkedCts = CreateLinkedCancellationSource(cancellationToken);
        try
        {
            runResult = await runner.RunAsync(
                ytdlpPath,
                "yt-dlp",
                (IReadOnlyList<string>)args,
                processContext,
                onOutputLine: line =>
                {
                    var match = ProgressRegex.Match(line);
                    double? percent = null;
                    if (match.Success && double.TryParse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture, out double p))
                    {
                        percent = p;
                    }

                    AppendJournal(string.Empty, line);
                    progressCallback(fileIndex, totalCount, line, percent);

                    if (Environment.TickCount - lastRaiseTick > 250)
                    {
                        lastRaiseTick = Environment.TickCount;
                        RaiseStateChanged();
                    }
                },
                onErrorLine: line => AppendJournal("[stderr] ", line),
                isCancellationRequested: () => IsCancellationRequested(cancellationToken),
                cancellationToken: linkedCts.Token,
                workingDir: targetDir);
        }
        catch (Exception ex)
        {
            WriteOutcome(
                "media_download.critical_failure",
                LogLevel.Error,
                LogStatus.Failed,
                "Критическая ошибка при загрузке",
                processContext,
                ex,
                new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["ErrorCode"] = "download-exception",
                    ["HostLabel"] = hostLabel
                });
            results.Add("Критическая ошибка при загрузке");
            return ExecutionResult.FromException(
                context,
                ex,
                results,
                errorCode: "download-exception",
                cleanupState: CleanupState.Unknown);
        }

        RaiseStateChanged();

        // 7. Файлы, появившиеся в папке сохранения за время загрузки
        List<string> outputArtifacts = CollectDownloadedArtifacts(targetDir, filesBefore, downloadStartedUtc);

        // 8. Отмена загрузки
        if (runResult.IsCancelled)
        {
            results.Add("Загрузка отменена");
            return ExecutionResult.Cancelled(
                context,
                results,
                errorCode: "cancelled",
                exitCode: runResult.ExitCode,
                outputFile: outputArtifacts.FirstOrDefault(),
                outputExists: outputArtifacts.Count > 0,
                cleanupState: CleanupState.Partial);
        }

        // 9. Очистка загруженных субтитров
        bool cleanupFailed = CleanDownloadedSubtitles(
            runResult,
            downloadSubs,
            cleanSubs,
            outputArtifacts,
            targetDir,
            processContext,
            hostLabel);

        // 10. Итог по фактическому результату прогона
        return BuildDownloadResult(
            runResult,
            outputArtifacts,
            cleanupFailed,
            results,
            context,
            progressCallback,
            fileIndex,
            totalCount);
    }

    /// <summary>
    /// Отклоняет ссылку, которая не пройдёт проверку до запуска yt-dlp.
    /// </summary>
    private ExecutionResult? RejectInvalidUrl(
        string filePath,
        List<string> results,
        ExecutionContext context,
        ProcessExecutionContext processContext)
    {
        if (IsValidDownloadUrl(filePath))
        {
            return null;
        }

        WriteOutcome(
            "media_download.rejected",
            LogLevel.Warning,
            LogStatus.Skipped,
            "Отклонена невалидная ссылка для скачивания",
            processContext,
            null,
            new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["ErrorCode"] = "invalid-url",
                ["Stage"] = "validate"
            });
        results.Add("Недопустимый URL: поддерживаются только http:// и https://");
        return ExecutionResult.Failed(
            context,
            results,
            errorCode: "invalid-url",
            retryable: false);
    }

    /// <summary>
    /// Читает пользовательские настройки скрипта.
    /// </summary>
    private (string VideoContainer, string AudioFormat, bool ForceOverwrite, bool DownloadSubs, bool EmbedSubs, bool CleanSubs, string AdditionalArgs) ReadDownloadSettings(
        Dictionary<string, object> settings)
    {
        string videoContainer = GetSettingValue(settings, "VideoContainer", "Авто");
        string audioFormatSetting = GetSettingValue(settings, "AudioFormat", "Исходный");
        bool forceOverwrite = GetSettingValue(settings, "ForceOverwrite", false) || _settingsManager.OverwriteExisting;
        bool downloadSubs = GetSettingValue(settings, "DownloadSubtitles", false);
        bool embedSubs = GetSettingValue(settings, "EmbedSubtitles", true);
        bool cleanSubs = GetSettingValue(settings, "CleanSubtitles", true);
        string additionalArgs = GetSettingValue(settings, "AdditionalArgs", string.Empty);
        return (videoContainer, audioFormatSetting, forceOverwrite, downloadSubs, embedSubs, cleanSubs, additionalArgs);
    }

    /// <summary>
    /// Берёт из очереди выбранное качество и код субтитров, отбрасывая небезопасный код.
    /// </summary>
    private (string FormatArg, bool IsAudioOnly, string SubtitleCode) ResolveQueueSelection(string filePath)
    {
        // Получаем информацию о качестве и субтитрах для данной ссылки
        var queueItem = FilesQueue.FirstOrDefault(f => f.FilePath == filePath);
        string formatArgValue = queueItem?.SelectedFormat?.FormatArg ?? "bv*+ba/b";
        bool isAudioOnly = queueItem?.SelectedFormat?.IsAudioOnly ?? (formatArgValue == "ba" || formatArgValue == "ba/b");
        string rawSubtitleCode = queueItem?.SelectedSubtitle?.Code ?? "none";
        string subtitleCode = rawSubtitleCode is "all" or "none"
            ? rawSubtitleCode
            : IsSafeSubtitleCode(rawSubtitleCode) ? rawSubtitleCode : "none";
        return (formatArgValue, isAudioOnly, subtitleCode);
    }

    /// <summary>
    /// Определяет папку сохранения, создаёт её при необходимости и снимает список файлов до запуска.
    /// </summary>
    private (string TargetDir, DateTime StartedUtc, HashSet<string> FilesBefore, ExecutionResult? Failure) PrepareTargetDirectory(
        string? outputPath,
        List<string> results,
        ExecutionContext context,
        ProcessExecutionContext processContext,
        string hostLabel)
    {
        // Определяем директорию сохранения
        string targetDir = string.IsNullOrEmpty(outputPath)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads")
            : outputPath;
        DateTime downloadStartedUtc = DateTime.UtcNow;
        HashSet<string> filesBefore = Directory.Exists(targetDir)
            ? Directory.GetFiles(targetDir, "*", SearchOption.TopDirectoryOnly)
                .ToHashSet(StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (Directory.Exists(targetDir))
        {
            return (targetDir, downloadStartedUtc, filesBefore, null);
        }

        try
        {
            Directory.CreateDirectory(targetDir);
        }
        catch (Exception ex)
        {
            WriteOutcome(
                "media_download.output_directory_failed",
                LogLevel.Error,
                LogStatus.Failed,
                "Не удалось создать папку сохранения",
                processContext,
                ex,
                new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["ErrorCode"] = "output-directory-failed",
                    ["HostLabel"] = hostLabel,
                    ["Stage"] = "prepare"
                });
            results.Add("Ошибка создания папки сохранения");
            return (targetDir, downloadStartedUtc, filesBefore, ExecutionResult.FromException(
                context,
                ex,
                results,
                errorCode: "output-directory-failed",
                cleanupState: CleanupState.NotStarted));
        }

        return (targetDir, downloadStartedUtc, filesBefore, null);
    }

    /// <summary>
    /// Проверяет наличие исполняемого файла yt-dlp и возвращает сбой, если его нет.
    /// </summary>
    private (string Path, ExecutionResult? Failure) ResolveYtdlpPath(
        List<string> results,
        ExecutionContext context,
        ProcessExecutionContext processContext,
        string hostLabel)
    {
        string ytdlpPath = _pathManager.GetBinaryPath("yt-dlp");
        if (File.Exists(ytdlpPath))
        {
            return (ytdlpPath, null);
        }

        WriteOutcome(
            "media_download.dependency_missing",
            LogLevel.Error,
            LogStatus.Failed,
            "Отсутствует исполняемый файл внешней утилиты 'yt-dlp'",
            processContext,
            null,
            new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["ErrorCode"] = "missing-dependency",
                ["HostLabel"] = hostLabel,
                ["Stage"] = "prepare"
            });
        results.Add("Отсутствует исполняемый файл yt-dlp");
        return (ytdlpPath, ExecutionResult.Failed(
            context,
            results,
            errorCode: "missing-dependency",
            retryable: false));
    }

    /// <summary>
    /// Собирает список токенов yt-dlp: формат, пути, перезапись, субтитры, вспомогательные утилиты.
    /// </summary>
    private List<string> BuildDownloadArguments(
        string filePath,
        string targetDir,
        string formatArgValue,
        bool forceOverwrite,
        bool isAudioOnly,
        string audioFormatSetting,
        string videoContainer,
        bool downloadSubs,
        string subtitleCode,
        bool embedSubs,
        string additionalArgs)
    {
        // Формируем аргументы списком токенов: каждый элемент уходит в процесс
        // ровно одним аргументом через ProcessStartInfo.ArgumentList без разбора кавычек.
        // Пользовательские AdditionalArgs, адрес ссылки и её
        // query-часть в журнал не попадают: только количество аргументов и их хеш.
        var args = new List<string>
        {
            "-f", formatArgValue,
            "--paths", targetDir,
            "--output", "%(title)s.%(ext)s",
            "--http-chunk-size", "10M",
            "--concurrent-fragments", "4",
            "--retries", "25",
            "--fragment-retries", "25"
        };

        if (forceOverwrite)
        {
            args.Add("--force-overwrites");
        }
        else
        {
            args.Add("--no-force-overwrites");
        }

        // Централизованное управление форматом сохранения:
        if (isAudioOnly)
        {
            switch (audioFormatSetting)
            {
                case "MP3 (320k)":
                    args.Add("--extract-audio");
                    args.Add("--audio-format");
                    args.Add("mp3");
                    args.Add("--audio-quality");
                    args.Add("0");
                    break;
                case "M4A (AAC)":
                    args.Add("--extract-audio");
                    args.Add("--audio-format");
                    args.Add("m4a");
                    break;
                case "FLAC":
                    args.Add("--extract-audio");
                    args.Add("--audio-format");
                    args.Add("flac");
                    break;
                case "Opus":
                    args.Add("--extract-audio");
                    args.Add("--audio-format");
                    args.Add("opus");
                    break;
                default:
                    break;
            }
        }
        else
        {
            if (videoContainer.Equals("MP4", StringComparison.OrdinalIgnoreCase))
            {
                args.Add("--merge-output-format");
                args.Add("mp4");
                args.Add("--remux-video");
                args.Add("mp4");
            }
            else if (videoContainer.Equals("MKV", StringComparison.OrdinalIgnoreCase))
            {
                args.Add("--merge-output-format");
                args.Add("mkv");
            }
        }

        // Обработка субтитров
        if (downloadSubs)
        {
            if (subtitleCode == "all")
            {
                args.Add("--write-subs");
                args.Add("--write-auto-subs");
                args.Add("--all-subs");
            }
            else if (subtitleCode != "none")
            {
                args.Add("--write-subs");
                args.Add("--write-auto-subs");
                args.Add("--sub-langs");
                args.Add(subtitleCode);
            }

            if (subtitleCode != "none" && embedSubs && !isAudioOnly)
            {
                args.Add("--embed-subs");
                if (!videoContainer.Equals("MP4", StringComparison.OrdinalIgnoreCase))
                {
                    // Пара флаг+значение лежит двумя argv (ишью #82), поэтому glued-проверка
                    // Contains здесь не сработала бы и дала бы дубль флага.
                    bool hasMergeMkv = false;
                    for (int i = 0; i + 1 < args.Count; i++)
                    {
                        if (args[i] == "--merge-output-format" && args[i + 1] == "mkv")
                        {
                            hasMergeMkv = true;
                            break;
                        }
                    }
                    if (!hasMergeMkv)
                    {
                        args.Add("--merge-output-format");
                        args.Add("mkv");
                    }
                }
            }
        }

        // Путь к ffmpeg для сборки видео+аудио
        string ffmpegPath = _pathManager.GetBinaryPath("ffmpeg");
        if (File.Exists(ffmpegPath))
        {
            args.Add("--ffmpeg-location");
            args.Add(ffmpegPath);
        }

        if (!string.IsNullOrWhiteSpace(additionalArgs))
        {
            args.AddRange(SplitAdditionalArgs(additionalArgs));
        }

        string nodePath = _pathManager.GetBinaryPath("node");
        if (File.Exists(nodePath))
        {
            args.Add("--js-runtimes");
            args.Add($"node:{nodePath}");
        }

        args.Add(filePath);
        return args;
    }

    /// <summary>
    /// Отбирает файлы, появившиеся или обновлённые в папке сохранения с начала загрузки.
    /// </summary>
    private static List<string> CollectDownloadedArtifacts(
        string targetDir,
        HashSet<string> filesBefore,
        DateTime downloadStartedUtc)
    {
        if (!Directory.Exists(targetDir))
        {
            return new List<string>();
        }

        return Directory.GetFiles(targetDir, "*", SearchOption.TopDirectoryOnly)
            .Where(path => !filesBefore.Contains(path) || File.GetLastWriteTimeUtc(path) >= downloadStartedUtc.AddSeconds(-2))
            .Where(IsDownloadedArtifact)
            .ToList();
    }

    /// <summary>
    /// Приводит скачанные субтитры к выбранному формату; возвращает признак сбоя очистки.
    /// </summary>
    private bool CleanDownloadedSubtitles(
        ProcessResult runResult,
        bool downloadSubs,
        bool cleanSubs,
        IReadOnlyList<string> outputArtifacts,
        string targetDir,
        ProcessExecutionContext processContext,
        string hostLabel)
    {
        if (runResult.ExitCode != 0 || !downloadSubs || !cleanSubs || outputArtifacts.Count == 0)
        {
            return false;
        }

        try
        {
            CleanDownloadedVttFiles(targetDir);
            return false;
        }
        catch (Exception ex)
        {
            WriteOutcome(
                "media_download.subtitle_cleanup_failed",
                LogLevel.Warning,
                LogStatus.PartiallySucceeded,
                "Ошибка автоматической очистки загруженных субтитров",
                processContext,
                ex,
                new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["ErrorCode"] = "subtitle-cleanup-failed",
                    ["HostLabel"] = hostLabel,
                    ["CleanupState"] = "failed"
                });
            return true;
        }
    }

    /// <summary>
    /// Строит итоговый результат загрузки: отсутствие файла, сбой процесса, успех или частичный успех.
    /// </summary>
    private ExecutionResult BuildDownloadResult(
        ProcessResult runResult,
        IReadOnlyList<string> outputArtifacts,
        bool cleanupFailed,
        List<string> results,
        ExecutionContext context,
        ScriptProgressCallback progressCallback,
        int fileIndex,
        int totalCount)
    {
        if (runResult.ExitCode == 0 && outputArtifacts.Count == 0)
        {
            results.Add("Загрузка завершена без выходного файла");
            return ExecutionResult.Failed(
                context,
                results,
                errorCode: "artifact-missing",
                exitCode: runResult.ExitCode,
                outputExists: false,
                retryable: true,
                cleanupState: CleanupState.Completed);
        }

        if (!runResult.IsSuccess)
        {
            results.Add($"Ошибка загрузки (код: {runResult.ExitCode?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "н/д"})");
            return ExecutionResult.Failed(
                context,
                results,
                errorCode: runResult.ErrorCode ?? "process-exit",
                exitCode: runResult.ExitCode,
                outputFile: outputArtifacts.FirstOrDefault(),
                outputExists: outputArtifacts.Count > 0,
                retryable: true,
                cleanupState: CleanupState.Completed);
        }

        progressCallback(fileIndex, totalCount, "Загрузка успешно завершена!", 100.0);
        results.Add("Загрузка завершена");
        if (cleanupFailed)
        {
            return ExecutionResult.PartiallySucceeded(
                context,
                results,
                errorCode: "subtitle-cleanup-failed",
                exitCode: runResult.ExitCode,
                outputFile: outputArtifacts[0],
                outputExists: true,
                cleanupState: CleanupState.Partial);
        }

        return ExecutionResult.Succeeded(
            context,
            results,
            outputFile: outputArtifacts[0],
            outputExists: true,
            exitCode: runResult.ExitCode,
            cleanupState: CleanupState.Completed);
    }
    private void WriteOutcome(
        string eventId,
        LogLevel level,
        LogStatus status,
        string message,
        ProcessExecutionContext context,
        Exception? exception,
        IReadOnlyDictionary<string, object?>? properties)
    {
        try
        {
            Dictionary<string, object?> merged = context.ToLogProperties();
            if (properties is not null)
            {
                foreach (KeyValuePair<string, object?> pair in properties)
                {
                    merged[pair.Key] = pair.Value;
                }
            }

            ExceptionInfo? info = null;
            if (exception is not null)
            {
                try
                {
                    info = ExceptionInfo.FromException(exception);
                }
                catch (Exception)
                {
                    info = null;
                }
            }

            _logService.Write(new LogEvent
            {
                EventId = eventId,
                Level = level,
                Status = status,
                Source = "MediaDownloaderScript",
                Message = message,
                OperationId = context.OperationId,
                ItemId = context.ItemId,
                Attempt = context.Attempt,
                Tool = context.Tool,
                Properties = merged,
                Exception = info
            });
        }
        catch (Exception)
        {
        }
    }

    private static string SafeHostLabel(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return "unknown";
        }

        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri))
        {
            return "unknown";
        }

        return string.IsNullOrEmpty(uri.Host) ? "unknown" : LogRedactor.CompactSafeToken(uri.Host);
    }

    private static bool IsDownloadedArtifact(string path)
    {
        string extension = Path.GetExtension(path);
        return !extension.Equals(".part", StringComparison.OrdinalIgnoreCase)
            && !extension.Equals(".ytdl", StringComparison.OrdinalIgnoreCase)
            && !extension.Equals(".tmp", StringComparison.OrdinalIgnoreCase)
            && !extension.Equals(".download", StringComparison.OrdinalIgnoreCase);
    }

    private void CleanDownloadedVttFiles(string directory)
    {
        if (!Directory.Exists(directory)) return;

        var vttFiles = Directory.GetFiles(directory, "*.vtt", SearchOption.TopDirectoryOnly);
        foreach (var file in vttFiles)
        {
            var lastWrite = File.GetLastWriteTime(file);
            if ((DateTime.Now - lastWrite).TotalMinutes > 3) continue;

            CleanVttFile(file);
        }
    }

    private void CleanVttFile(string filePath)
    {
        try
        {
            var lines = File.ReadAllLines(filePath);
            var cleanedLines = new List<string>();

            foreach (var line in lines)
            {
                if (string.IsNullOrWhiteSpace(line))
                {
                    cleanedLines.Add(line);
                    continue;
                }

                if (line.Contains("-->"))
                {
                    // Очищаем настройки позиционирования в таймстампе
                    var match = Regex.Match(line, @"\d{2}:\d{2}:\d{2}[.,]\d{3}\s+-->\s+\d{2}:\d{2}:\d{2}[.,]\d{3}");
                    if (match.Success)
                    {
                        cleanedLines.Add(match.Value);
                    }
                    else
                    {
                        cleanedLines.Add(line);
                    }
                }
                else if (line.StartsWith("WEBVTT") || line.StartsWith("NOTE") || line.StartsWith("STYLE"))
                {
                    cleanedLines.Add(line);
                }
                else
                {
                    // Декодируем сущности
                    string cleaned = line;
                    cleaned = cleaned.Replace("&lt;", "<").Replace("&gt;", ">");
                    cleaned = cleaned.Replace("&amp;", "&").Replace("&quot;", "\"").Replace("&apos;", "'").Replace("&#39;", "'");

                    // Удаляем теги форматирования и внутренние таймстампы
                    cleaned = Regex.Replace(cleaned, @"<[^>]+>", "");

                    // Нормализуем пробелы
                    cleaned = Regex.Replace(cleaned, @"\s+", " ").Trim();

                    cleanedLines.Add(cleaned);
                }
            }

            File.WriteAllLines(filePath, cleanedLines, System.Text.Encoding.UTF8);
            _logService.Write(
                "script.download.subtitles_formatted",
                LogLevel.Debug,
                LogStatus.Succeeded,
                $"Субтитры загружены и приведены к выбранному формату: '{LogProps.FileName(filePath)}'",
                source: Name,
                properties: LogProps
                    .Create("InputName", LogProps.FileName(filePath))
                    .With("Extension", Path.GetExtension(filePath)));
        }
        catch (Exception ex)
        {
            _logService.Write(
                "media_download.subtitle_format_failed",
                LogLevel.Warning,
                LogStatus.PartiallySucceeded,
                $"Файл субтитров '{LogProps.FileName(filePath)}' не приведён к выбранному формату",
                ex,
                "MediaDownloaderScript",
                properties: new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["Stage"] = "subtitle_format",
                    ["FileName"] = LogProps.FileName(filePath)
                });
        }
    }
}
