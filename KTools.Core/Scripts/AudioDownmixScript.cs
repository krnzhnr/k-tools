// -*- coding: utf-8 -*-
using KTools_App.Core;
using KTools_App.Diagnostics;
using KTools_App.Infrastructure;
using KTools_App.Models;
using KTools_App.Services.Contracts;

using ExecutionContext = KTools_App.Models.ExecutionContext;

namespace KTools_App.Scripts;

/// <summary>
/// Скрипт для сведения многоканального аудио в стерео (Stereo 2.0).
/// Поддерживает Dolby Encoding Engine (DEE) и FFmpeg с нормализацией EBU R128.
/// </summary>
public sealed class AudioDownmixScript : AbstractScript
{
    private readonly IDependencyManager _dependencyManager;
    private readonly IMediaProbeService _mediaProbeService;
    private readonly IFFmpegRunner _ffmpegRunner;
    private readonly DeeRunner _deeRunner;

    public AudioDownmixScript(ILogService logService, ISettingsManager settingsManager, IPathManager pathManager, IDependencyManager dependencyManager, IMediaProbeService mediaProbeService, IFFmpegRunner ffmpegRunner, DeeRunner deeRunner)
        : base(logService, settingsManager, pathManager)
    {
        _dependencyManager = dependencyManager ?? throw new ArgumentNullException(nameof(dependencyManager));
        _mediaProbeService = mediaProbeService ?? throw new ArgumentNullException(nameof(mediaProbeService));
        _ffmpegRunner = ffmpegRunner ?? throw new ArgumentNullException(nameof(ffmpegRunner));
        _deeRunner = deeRunner ?? throw new ArgumentNullException(nameof(deeRunner));
    }

    /// <summary>
    /// Русское название скрипта.
    /// </summary>
    public override string Name => AppConstants.ScriptMetadata.AudioDownmixName;

    /// <summary>
    /// Русское описание возможностей скрипта для UI.
    /// </summary>
    public override string Description => AppConstants.ScriptMetadata.AudioDownmixDesc;

    /// <summary>
    /// Категория медиаобработки.
    /// </summary>
    public override string Category => AppConstants.ScriptCategory.Audio;

    /// <summary>
    /// Название системной Fluent-иконки.
    /// </summary>
    public override string IconName => AppConstants.ScriptIcons.AudioDownmix;

    /// <summary>
    /// Поддерживаемые расширения медиафайлов.
    /// </summary>
    public override string[] FileExtensions => AppConstants.AudioContainers
        .Concat(AppConstants.AudioStreams)
        .Concat(AppConstants.VideoContainers)
        .ToArray();

    /// <summary>
    /// Зависимости скрипта (FFmpeg нужен в обоих режимах).
    /// </summary>
    public override string[] RequiredDependencies => new[] { "ffmpeg" };

    /// <summary>
    /// Поддержка параллельной обработки файлов.
    /// </summary>
    public override bool SupportsParallel => true;

    /// <summary>
    /// Декларативная схема настроек скрипта.
    /// </summary>
    public override List<SettingField> SettingsSchema => new()
    {
        new SettingField(
            "DownmixMode",
            "Режим сведения в стерео",
            SettingType.Combo,
            "FFmpeg",
            "Параметры сведения в стерео",
            options: new List<string> {
                "FFmpeg",
                "Dolby Encoding Engine (DEE)"
            }),

        new SettingField(
            "OutputFormat",
            "Формат вывода",
            SettingType.Combo,
            "E-AC3",
            "Параметры сведения в стерео",
            options: new List<string> {
                "E-AC3",
                "AC3",
                "AAC",
                "FLAC"
            }),

        new SettingField(
            "Bitrate",
            "Битрейт (кбит/с)",
            SettingType.Combo,
            "256",
            "Параметры сведения в стерео",
            options: new List<string> {
                "128", "192", "224", "256", "320", "384", "448", "640"
            },
            visibleIfKey: "OutputFormat",
            visibleIfValues: new List<string> { "E-AC3", "AC3", "AAC" }),

        new SettingField(
            "Suffix",
            "Суффикс файла",
            SettingType.Text,
            "_stereo",
            "Общие"),

        new SettingField(
            "DeleteOriginal",
            "Удалить исходный файл",
            SettingType.Checkbox,
            false,
            "Общие")
    };
    /// <summary>
    /// Выполнить сведение аудио в стерео для одного файла.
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

        // Извлекаем настройки
        string mode = GetSettingValue(
            settings,
            "DownmixMode",
            "FFmpeg");
        string format = GetSettingValue(
            settings,
            "OutputFormat",
            "E-AC3");

        string bitrate = GetSettingValue(
            settings,
            "Bitrate",
            "256");
        string suffix = GetSettingValue(
            settings,
            "Suffix",
            "_stereo");
        bool deleteOriginal = GetSettingValue(
            settings,
            "DeleteOriginal",
            false);

        string originalName = Path.GetFileNameWithoutExtension(filePath);

        // 1. Валидация формата и зависимости для DEE
        ExecutionResult? validationFailure = ValidateDeeRequirements(mode, format, results, context);
        if (validationFailure is not null)
        {
            return validationFailure;
        }

        // 2. Расширение, имя и путь результата
        (string outputFilePath, string outputName) = ResolveOutputTarget(
            filePath,
            outputPath,
            originalName,
            suffix,
            format,
            settings);

        // 3. Проверка существующего результата и флага перезаписи
        bool overwrite = _settingsManager.GetSetting(
            "General",
            "OverwriteExisting",
            false);
        ExecutionResult? skipResult = BuildSkipResultIfExists(
            outputFilePath,
            outputName,
            overwrite,
            results,
            progressCallback,
            fileIndex,
            totalCount,
            context);
        if (skipResult is not null)
        {
            return skipResult;
        }

        // 4. Длительность для прогресса
        double duration = await ReadDurationAsync(filePath, originalName, cancellationToken);

        // 5. Прогон выбранной утилиты сведения
        ProcessResult? success;
        if (mode == "Dolby Encoding Engine (DEE)")
        {
            success = await RunDeeAsync(
                filePath,
                outputFilePath,
                bitrate,
                format,
                originalName,
                progressCallback,
                fileIndex,
                totalCount,
                cancellationToken);
        }
        else
        {
            success = await RunFfmpegDownmixAsync(
                filePath,
                outputFilePath,
                format,
                bitrate,
                duration,
                overwrite,
                originalName,
                progressCallback,
                fileIndex,
                totalCount,
                cancellationToken);
        }

        // 6. Отмена во время прогона
        if (IsCancelled)
        {
            return BuildCancelledResult(outputFilePath, outputName, results, context);
        }

        // 7. Итог: удаление исходника при успехе, очистка при провале
        return await BuildDownmixResultAsync(
            success,
            filePath,
            outputFilePath,
            outputName,
            originalName,
            deleteOriginal,
            results,
            progressCallback,
            fileIndex,
            totalCount,
            context);
    }

    /// <summary>
    /// Проверяет совместимость выбранного формата с DEE и наличие утилиты dee.
    /// </summary>
    /// <param name="mode">Выбранный режим сведения.</param>
    /// <param name="format">Выбранный формат вывода.</param>
    /// <param name="results">Накопитель строк отчёта.</param>
    /// <param name="context">Контекст выполнения.</param>
    /// <returns>Итог сбоя валидации либо null, если режим допустим.</returns>
    private ExecutionResult? ValidateDeeRequirements(
        string mode,
        string format,
        List<string> results,
        ExecutionContext context)
    {
        if (mode != "Dolby Encoding Engine (DEE)")
        {
            return null;
        }

        if (format != "E-AC3" &&
            format != "AC3")
        {
            string errMsg = "❌ Ошибка: Dolby Encoding Engine " +
                            "поддерживает только форматы E-AC3 и AC3.";
            results.Add(errMsg);
            return ExecutionResult.Failed(
                context,
                results,
                errorCode: "unsupported-format");
        }

        // Динамическая проверка зависимости dee
        if (!_dependencyManager.IsInstalled("dee"))
        {
            string errMsg = "❌ Ошибка: Для работы в режиме DEE " +
                            "необходима установленная утилита 'dee'.";
            results.Add(errMsg);
            return ExecutionResult.Failed(
                context,
                results,
                errorCode: "missing-dependency",
                retryable: true,
                cleanupState: CleanupState.NotRequired);
        }

        return null;
    }

    /// <summary>
    /// Вычисляет расширение, имя и путь выходного файла сведения.
    /// </summary>
    /// <param name="filePath">Путь к исходному файлу.</param>
    /// <param name="outputPath">Каталог, заданный пользователем (может быть пустым).</param>
    /// <param name="originalName">Имя исходного файла без расширения.</param>
    /// <param name="suffix">Суффикс имени результата.</param>
    /// <param name="format">Выбранный формат вывода.</param>
    /// <param name="settings">Настройки скрипта для безопасного имени.</param>
    /// <returns>Путь и имя результата.</returns>
    private (string OutputFilePath, string OutputName) ResolveOutputTarget(
        string filePath,
        string? outputPath,
        string originalName,
        string suffix,
        string format,
        Dictionary<string, object> settings)
    {
        // Определение расширения выходного файла
        string ext = ".eac3";
        if (format == "AC3")
        {
            ext = ".ac3";
        }
        else if (format == "AAC")
        {
            ext = ".m4a";
        }
        else if (format == "FLAC")
        {
            ext = ".flac";
        }

        string outputName = $"{originalName}{suffix}{ext}";

        // Определение директории сохранения
        string targetDir = string.IsNullOrEmpty(outputPath)
            ? Path.GetDirectoryName(filePath) ?? AppContext.BaseDirectory
            : outputPath;

        string outputFilePath = Path.Combine(targetDir, outputName);
        outputFilePath = GetSafeOutputPath(filePath, outputFilePath, settings);

        return (outputFilePath, outputName);
    }

    /// <summary>
    /// Проверяет, что готовый результат уже существует и перезапись запрещена,
    /// и возвращает итог пропуска либо null, если обработку нужно продолжить.
    /// </summary>
    /// <param name="outputFilePath">Путь результата.</param>
    /// <param name="outputName">Имя результата для сообщений.</param>
    /// <param name="overwrite">Разрешена ли перезапись.</param>
    /// <param name="results">Накопитель строк отчёта.</param>
    /// <param name="progressCallback">Обратный вызов прогресса.</param>
    /// <param name="fileIndex">Индекс файла в пакете.</param>
    /// <param name="totalCount">Всего файлов в пакете.</param>
    /// <param name="context">Контекст выполнения.</param>
    /// <returns>Итог пропуска либо null.</returns>
    private ExecutionResult? BuildSkipResultIfExists(
        string outputFilePath,
        string outputName,
        bool overwrite,
        List<string> results,
        ScriptProgressCallback progressCallback,
        int fileIndex,
        int totalCount,
        ExecutionContext context)
    {
        // Проверяем, существует ли файл и нужно ли его перезаписать
        if (!File.Exists(outputFilePath) || overwrite)
        {
            return null;
        }

        string msg = $"Пропуск (существует): {outputName}";
        progressCallback(fileIndex, totalCount, msg, 100.0);
        results.Add($"⏭ ПРОПУСК (файл существует): {outputName}");
        return ExecutionResult.Skipped(
            context,
            results,
            errorCode: "output-exists",
            outputFile: outputFilePath,
            outputExists: true);
    }

    /// <summary>
    /// Читает длительность исходного файла, при сбое возвращает ноль и пишет предупреждение.
    /// </summary>
    /// <param name="filePath">Путь к исходному файлу.</param>
    /// <param name="originalName">Имя исходного файла без расширения.</param>
    /// <param name="cancellationToken">Токен отмены.</param>
    /// <returns>Длительность в секундах либо 0.0, если метаданные не прочитаны.</returns>
    private async Task<double> ReadDurationAsync(
        string filePath,
        string originalName,
        CancellationToken cancellationToken)
    {
        try
        {
            var structure = await _mediaProbeService.ProbeAsync(
                filePath, cancellationToken);
            if (structure != null)
            {
                return structure.Duration;
            }
        }
        catch (Exception ex)
        {
            _logService.Write(
                "script.audio_downmix.duration_read_failed",
                LogLevel.Warning,
                LogStatus.PartiallySucceeded,
                $"Длительность файла '{originalName}' не прочитана, сведение в стерео продолжится с начальными параметрами",
                ex,
                Name,
                properties: LogProps
                    .Create("InputName", LogProps.FileName(filePath))
                    .With("ErrorCode", "DURATION_READ_FAILED")
                    .With("Retryable", false));
        }

        return 0.0;
    }

    /// <summary>
    /// Запускает сведение через Dolby Encoding Engine, следит за отменой и перехватывает сбой.
    /// </summary>
    /// <param name="filePath">Путь к исходному файлу.</param>
    /// <param name="outputFilePath">Путь результата.</param>
    /// <param name="bitrate">Битрейт в кбит/с.</param>
    /// <param name="format">Выбранный формат вывода.</param>
    /// <param name="originalName">Имя исходного файла без расширения.</param>
    /// <param name="progressCallback">Обратный вызов прогресса.</param>
    /// <param name="fileIndex">Индекс файла в пакете.</param>
    /// <param name="totalCount">Всего файлов в пакете.</param>
    /// <param name="cancellationToken">Токен отмены.</param>
    /// <returns>Результат процесса DEE либо null при исключении.</returns>
    private async Task<ProcessResult?> RunDeeAsync(
        string filePath,
        string outputFilePath,
        string bitrate,
        string format,
        string originalName,
        ScriptProgressCallback progressCallback,
        int fileIndex,
        int totalCount,
        CancellationToken cancellationToken)
    {
        progressCallback(
            fileIndex,
            totalCount,
            "Запуск Dolby Encoding Engine...",
            0.0);

        string outputFormat = format == "E-AC3"
            ? "ddp"
            : "dd";

        using var cts = CreateLinkedCancellationSource(cancellationToken);

        // Следим за отменой
        var deeTask = _deeRunner.RunAsync(
            inputPath: filePath,
            outputPath: outputFilePath,
            bitrate: bitrate,
            outputFormat: outputFormat,
            downmixChannels: 2,
            onProgress: pct =>
            {
                string msg = $"Сведение в стерео (DEE) | {pct:F1}%";
                progressCallback(
                    fileIndex,
                    totalCount,
                    msg,
                    pct);
            },
            cancellationToken: cts.Token);

        while (!deeTask.IsCompleted)
        {
            if (IsCancelled)
            {
                cts.Cancel();
                break;
            }
            await Task.Delay(200);
        }

        try
        {
            return await deeTask;
        }
        catch (Exception ex)
        {
            _logService.Write(
                "script.audio_downmix.dee_failed",
                LogLevel.Error,
                LogStatus.Failed,
                $"Сведение в стерео через DEE для '{originalName}' не выполнено",
                ex,
                Name,
                properties: LogProps
                    .Create("Tool", "DEE")
                    .With("InputName", LogProps.FileName(filePath))
                    .With("ErrorCode", "DEE_FAILED")
                    .With("Retryable", true));
            return null;
        }
    }

    /// <summary>
    /// Собирает аргументы FFmpeg для сведения в стерео с учётом формата и битрейта.
    /// </summary>
    /// <param name="format">Выбранный формат вывода.</param>
    /// <param name="bitrate">Битрейт в кбит/с.</param>
    /// <returns>Список аргументов FFmpeg.</returns>
    private List<string> BuildFfmpegDownmixArgs(string format, string bitrate)
    {
        string codec = "aac";
        bool isLossless = false;

        if (format == "E-AC3")
        {
            codec = "eac3";
        }
        else if (format == "AC3")
        {
            codec = "ac3";
        }
        else if (format == "FLAC")
        {
            codec = "flac";
            isLossless = true;
        }

        // Сведение в стерео с коэффициентами HandBrake (center/surround = 0.7071, LFE отброшен).
        // Фильтр pan обходит автоматическую нормализацию матрицы (rematrix_maxval) в libswresample,
        // сохраняя оригинальную громкость фронтальных каналов.
        var extraArgs = new List<string>
        {
            "-af", AppConstants.FFmpegAudio.StereoDownmixPanFilter,
            "-c:a", codec
        };

        if (!isLossless)
        {
            extraArgs.Add("-b:a");
            extraArgs.Add($"{bitrate}k");
        }

        return extraArgs;
    }

    /// <summary>
    /// Запускает сведение через FFmpeg EBU R128, следит за отменой и перехватывает сбой.
    /// </summary>
    /// <param name="filePath">Путь к исходному файлу.</param>
    /// <param name="outputFilePath">Путь результата.</param>
    /// <param name="format">Выбранный формат вывода.</param>
    /// <param name="bitrate">Битрейт в кбит/с.</param>
    /// <param name="duration">Длительность входа для расчёта прогресса.</param>
    /// <param name="overwrite">Разрешена ли перезапись результата.</param>
    /// <param name="originalName">Имя исходного файла без расширения.</param>
    /// <param name="progressCallback">Обратный вызов прогресса.</param>
    /// <param name="fileIndex">Индекс файла в пакете.</param>
    /// <param name="totalCount">Всего файлов в пакете.</param>
    /// <param name="cancellationToken">Токен отмены.</param>
    /// <returns>Результат процесса FFmpeg либо null при исключении.</returns>
    private async Task<ProcessResult?> RunFfmpegDownmixAsync(
        string filePath,
        string outputFilePath,
        string format,
        string bitrate,
        double duration,
        bool overwrite,
        string originalName,
        ScriptProgressCallback progressCallback,
        int fileIndex,
        int totalCount,
        CancellationToken cancellationToken)
    {
        // Режим FFmpeg EBU R128
        progressCallback(fileIndex, totalCount, "Запуск FFmpeg...", 0.0);

        List<string> extraArgs = BuildFfmpegDownmixArgs(format, bitrate);

        using var cts = CreateLinkedCancellationSource(cancellationToken);

        var ffmpegTask = _ffmpegRunner.RunAsync(
            inputPath: filePath,
            outputPath: outputFilePath,
            extraArgs: extraArgs,
            overwrite: overwrite,
            totalDuration: duration,
            onProgress: progressInfo =>
            {
                string speedStr = progressInfo.Speed > 0
                    ? $"{progressInfo.Speed:F1}x"
                    : "н/д";
                string progressLabel;
                if (progressInfo.Percent > 0)
                {
                    progressLabel = $"{progressInfo.Percent:F1}%";
                }
                else
                {
                    TimeSpan ts = TimeSpan.FromSeconds(progressInfo.TimeSeconds);
                    progressLabel = ts.Hours > 0
                        ? $"{ts.Hours:D2}:{ts.Minutes:D2}:{ts.Seconds:D2}"
                        : $"{ts.Minutes:D2}:{ts.Seconds:D2}";
                }

                string msg = $"Сведение в стерео | {progressLabel} | Скорость: {speedStr}";
                progressCallback(
                    fileIndex,
                    totalCount,
                    msg,
                    progressInfo.Percent,
                    progressInfo.Fps,
                    progressInfo.Bitrate);
            },
            cancellationToken: cts.Token);

        while (!ffmpegTask.IsCompleted)
        {
            if (IsCancelled)
            {
                cts.Cancel();
                break;
            }
            await Task.Delay(200);
        }

        try
        {
            return await ffmpegTask;
        }
        catch (Exception ex)
        {
            _logService.Write(
                "script.audio_downmix.ffmpeg_failed",
                LogLevel.Error,
                LogStatus.Failed,
                $"Сведение в стерео через FFmpeg для '{originalName}' не выполнено",
                ex,
                Name,
                properties: LogProps
                    .Create("Tool", "ffmpeg")
                    .With("InputName", LogProps.FileName(filePath))
                    .With("ErrorCode", "FFMPEG_FAILED")
                    .With("Retryable", true));
            return null;
        }
    }

    /// <summary>
    /// Убирает недоделанный результат и формирует итог отмены.
    /// </summary>
    /// <param name="outputFilePath">Путь результата.</param>
    /// <param name="outputName">Имя результата для сообщений.</param>
    /// <param name="results">Накопитель строк отчёта.</param>
    /// <param name="context">Контекст выполнения.</param>
    /// <returns>Итог отмены.</returns>
    private ExecutionResult BuildCancelledResult(
        string outputFilePath,
        string outputName,
        List<string> results,
        ExecutionContext context)
    {
        CleanupIfCancelled(outputFilePath);
        results.Add($"⚠ Отменено: {outputName}");
        return ExecutionResult.Cancelled(
            context,
            results,
            errorCode: "cancelled",
            outputFile: outputFilePath,
            outputExists: File.Exists(outputFilePath),
            cleanupState: CleanupState.Completed);
    }

    /// <summary>
    /// Обрабатывает успех или провал прогона и строит итоговый результат файла.
    /// </summary>
    /// <param name="success">Результат внешней утилиты.</param>
    /// <param name="filePath">Путь к исходному файлу.</param>
    /// <param name="outputFilePath">Путь результата.</param>
    /// <param name="outputName">Имя результата для сообщений.</param>
    /// <param name="originalName">Имя исходного файла без расширения.</param>
    /// <param name="deleteOriginal">Требуется ли удалить исходник после успеха.</param>
    /// <param name="results">Накопитель строк отчёта.</param>
    /// <param name="progressCallback">Обратный вызов прогресса.</param>
    /// <param name="fileIndex">Индекс файла в пакете.</param>
    /// <param name="totalCount">Всего файлов в пакете.</param>
    /// <param name="context">Контекст выполнения.</param>
    /// <returns>Итоговый результат обработки файла.</returns>
    private async Task<ExecutionResult> BuildDownmixResultAsync(
        ProcessResult? success,
        string filePath,
        string outputFilePath,
        string outputName,
        string originalName,
        bool deleteOriginal,
        List<string> results,
        ScriptProgressCallback progressCallback,
        int fileIndex,
        int totalCount,
        ExecutionContext context)
    {
        try
        {
            if (success?.IsSuccess == true && File.Exists(outputFilePath))
            {
                progressCallback(
                    fileIndex,
                    totalCount,
                    "Успешно завершено!",
                    100.0);
                results.Add($"✅ Сведение в стерео выполнено: {outputName}");

                if (deleteOriginal)
                {
                    await DeleteSourceAsync(filePath, results);
                }
            }
            else
            {
                await CleanupFailedOutputFileAsync(outputFilePath);
                results.Add($"❌ Ошибка обработки для {Path.GetFileName(filePath)}");
            }
        }
        catch (Exception ex)
        {
            await CleanupFailedOutputFileAsync(outputFilePath);
            string errorMsg = $"❌ Ошибка выполнения скрипта для {Path.GetFileName(filePath)}: {ex.Message}";
            results.Add(errorMsg);
            _logService.Write(
                "script.audio_downmix.failed",
                LogLevel.Error,
                LogStatus.Failed,
                $"Сведение в стерео для '{originalName}' не выполнено",
                ex,
                Name,
                properties: LogProps
                    .Create("InputName", LogProps.FileName(filePath))
                    .With("ErrorCode", "DOWNMIX_FAILED")
                    .With("Retryable", true));
        }

        bool outputReady = success?.IsSuccess == true && File.Exists(outputFilePath);
        bool sourceCleanupFailed = deleteOriginal && outputReady && File.Exists(filePath);
        if (outputReady && sourceCleanupFailed)
        {
            return ExecutionResult.PartiallySucceeded(
                context,
                results,
                errorCode: "source-cleanup-failed",
                outputFile: outputFilePath,
                outputExists: true,
                cleanupState: CleanupState.Failed);
        }
        if (outputReady)
        {
            return ExecutionResult.Succeeded(
                context,
                results,
                outputFile: outputFilePath,
                outputExists: true,
                cleanupState: deleteOriginal ? CleanupState.Completed : CleanupState.NotRequired);
        }
        return ExecutionResult.Failed(
            context,
            results,
            errorCode: "output-missing",
            outputFile: outputFilePath,
            outputExists: File.Exists(outputFilePath));
    }
}
