// -*- coding: utf-8 -*-
using System.Globalization;

using KTools_App.Core;
using KTools_App.Diagnostics;
using KTools_App.Infrastructure;
using KTools_App.Models;
using KTools_App.Services.Contracts;

using ExecutionContext = KTools_App.Models.ExecutionContext;

namespace KTools_App.Scripts;

/// <summary>
/// Скрипт для сдвига аудиопотока (задержки или опережения) с сохранением в Lossless-форматы WAV/FLAC.
/// Все комментарии, логи и документация выполнены на русском языке в соответствии с регламентом.
/// </summary>
public sealed class AudioShiftScript : AbstractScript
{
    private readonly IFFmpegRunner _ffmpegRunner;
    private readonly IEac3toRunner _eac3toRunner;
    private readonly IMediaProbeService _mediaProbeService;

    public AudioShiftScript(
        ILogService logService,
        ISettingsManager settingsManager,
        IPathManager pathManager,
        IFFmpegRunner ffmpegRunner,
        IEac3toRunner eac3toRunner,
        IMediaProbeService mediaProbeService)
        : base(logService, settingsManager, pathManager)
    {
        _ffmpegRunner = ffmpegRunner ?? throw new ArgumentNullException(nameof(ffmpegRunner));
        _eac3toRunner = eac3toRunner ?? throw new ArgumentNullException(nameof(eac3toRunner));
        _mediaProbeService = mediaProbeService ?? throw new ArgumentNullException(nameof(mediaProbeService));
    }

    /// <summary>
    /// Русское название скрипта.
    /// </summary>
    public override string Name => AppConstants.ScriptMetadata.AudioShiftName;

    /// <summary>
    /// Русское описание назначения скрипта для интерфейса.
    /// </summary>
    public override string Description => AppConstants.ScriptMetadata.AudioShiftDesc;

    /// <summary>
    /// Категория медиаобработки.
    /// </summary>
    public override string Category => AppConstants.ScriptCategory.Audio;

    /// <summary>
    /// Имя Fluent-иконки для отображения в меню.
    /// </summary>
    public override string IconName => AppConstants.ScriptIcons.AudioShift;

    /// <summary>
    /// Список поддерживаемых расширений файлов.
    /// </summary>
    public override string[] FileExtensions => AppConstants.AudioStreams
        .Concat(AppConstants.AudioContainers)
        .Concat(AppConstants.VideoContainers)
        .ToArray();

    /// <summary>
    /// Список внешних зависимостей.
    /// </summary>
    public override string[] RequiredDependencies => new[] { "ffmpeg", "eac3to" };

    /// <summary>
    /// Поддерживает ли скрипт параллельную обработку файлов.
    /// </summary>
    public override bool SupportsParallel => true;

    /// <summary>
    /// Схема настроек параметров скрипта для генерации UI.
    /// </summary>
    public override List<SettingField> SettingsSchema => new()
    {
        new SettingField(
            "ShiftMs",
            "Величина сдвига (мс)",
            SettingType.Int,
            1000,
            "Настройки сдвига"),

        new SettingField(
            "ShiftDirection",
            "Направление сдвига",
            SettingType.Combo,
            ShiftDirectionLabels.Forward,
            "Настройки сдвига",
            options: new List<string> { ShiftDirectionLabels.Forward, ShiftDirectionLabels.Backward }),

        new SettingField(
            "OutputFormat",
            "Формат и режим вывода",
            SettingType.Combo,
            "eac3to Bitstream (Без перекодирования)",
            "Настройки экспорта",
            options: new List<string> { "eac3to Bitstream (Без перекодирования)", "FLAC (FFmpeg Lossless)", "WAV (FFmpeg PCM)" })
    };
    /// <summary>
    /// Выполнение сдвига аудио для одного файла.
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
        string originalName = Path.GetFileName(filePath);

        _logService.Write(
            "script.audio_shift.started",
            LogLevel.Debug,
            LogStatus.Running,
            $"Начат сдвиг аудиодорожки для файла '{originalName}'",
            source: Name,
            properties: LogProps.Create("InputName", LogProps.FileName(filePath)));
        progressCallback(fileIndex, totalCount, "Чтение метаданных длительности...", 0.0);

        // 1. Пользовательские параметры сдвига
        int shiftMs = GetSettingValue(settings, "ShiftMs", 1000);
        ShiftDirection direction = ShiftDirectionLabels.Parse(GetSettingValue(settings, "ShiftDirection", ShiftDirectionLabels.Forward));
        string directionLabel = ShiftDirectionLabels.GetLabel(direction);
        string format = GetSettingValue(settings, "OutputFormat", "eac3to Bitstream (Без перекодирования)");

        _logService.Write(
            "script.audio_shift.parameters",
            LogLevel.Debug,
            LogStatus.Running,
            $"Параметры сдвига: {shiftMs} мс, направление {directionLabel}, режим {LogRedactor.CompactSafeToken(format)}",
            source: Name,
            properties: LogProps
                .Create("InputName", LogProps.FileName(filePath))
                .With("DurationMs", (double)shiftMs)
                .With("Container", LogRedactor.CompactSafeToken(format)));

        // 2. Путь результата, его расширение и режим вывода
        (string outputFilePath, string outputName, string ext, bool isPassthrough) = ResolveOutputTarget(
            filePath,
            outputPath,
            format,
            settings);

        // 3. Проверка существующего результата и флага перезаписи
        ExecutionResult? skipResult = BuildSkipResultIfExists(
            filePath,
            outputFilePath,
            outputName,
            results,
            progressCallback,
            fileIndex,
            totalCount,
            context);
        if (skipResult is not null)
        {
            return skipResult;
        }

        int signedShiftMs = direction == ShiftDirection.Backward ? -Math.Abs(shiftMs) : Math.Abs(shiftMs);

        // 4. Обработка через eac3to Bitstream (без перекодирования)
        if (isPassthrough)
        {
            return await ExecuteEac3toPassthroughAsync(
                filePath,
                originalName,
                outputFilePath,
                outputName,
                signedShiftMs,
                results,
                progressCallback,
                fileIndex,
                totalCount,
                context,
                cancellationToken);
        }

        // 5. Получение длительности для FFmpeg Lossless
        double duration = await ReadDurationAsync(filePath, originalName, cancellationToken);

        // 6. Формирование аргументов FFmpeg
        List<string> extraArgs = BuildFfmpegShiftArgs(direction, shiftMs, ext);

        // 7. Запуск FFmpeg и проверка результата
        ProcessResult? success = await RunFfmpegShiftAsync(
            filePath,
            outputFilePath,
            extraArgs,
            duration,
            originalName,
            progressCallback,
            fileIndex,
            totalCount,
            cancellationToken);

        if (IsCancelled || success?.IsSuccess != true || !File.Exists(outputFilePath))
        {
            return await BuildProcessFailureResultAsync(
                false,
                $"Сдвиг аудио для '{LogProps.FileName(filePath)}' не выполнен, см. ограниченный хвост вывода FFmpeg",
                filePath,
                originalName,
                outputFilePath,
                outputName,
                results,
                progressCallback,
                fileIndex,
                totalCount,
                context);
        }

        // 8. Итог строится по фактически существующему выходному файлу
        _logService.Write(
            "script.audio_shift.completed",
            LogLevel.Info,
            LogStatus.Succeeded,
            $"Сдвиг аудио выполнен, результат: '{LogProps.FileName(outputFilePath)}'",
            source: Name,
            properties: LogProps
                .Create("OutputName", LogProps.FileName(outputFilePath))
                .With("Verified", true));
        progressCallback(fileIndex, totalCount, "Завершено", 100.0);
        results.Add($"✔ Сдвиг аудио выполнен успешно: {outputName}");

        return ExecutionResult.Succeeded(context, results, outputFile: outputFilePath, outputExists: File.Exists(outputFilePath));
    }

    /// <summary>
    /// Вычисляет путь результата, его расширение и режим вывода (прямоточный eac3to или FFmpeg).
    /// </summary>
    /// <param name="filePath">Путь к исходному файлу.</param>
    /// <param name="outputPath">Каталог, заданный пользователем (может быть пустым).</param>
    /// <param name="format">Выбранный формат вывода.</param>
    /// <param name="settings">Настройки скрипта для безопасного имени.</param>
    /// <returns>Путь результата, имя результата, расширение и признак прямоточного режима.</returns>
    private (string OutputFilePath, string OutputName, string Extension, bool IsPassthrough) ResolveOutputTarget(
        string filePath,
        string? outputPath,
        string format,
        Dictionary<string, object> settings)
    {
        // 1. Определение пути к выходному файлу
        string targetDir = string.IsNullOrEmpty(outputPath)
            ? Path.GetDirectoryName(filePath) ?? AppContext.BaseDirectory
            : outputPath;

        bool isPassthrough = format.StartsWith("eac3to", StringComparison.OrdinalIgnoreCase);
        string inputExt = Path.GetExtension(filePath).TrimStart('.');
        string ext = isPassthrough
            ? inputExt
            : (format.Contains("FLAC", StringComparison.OrdinalIgnoreCase) ? "flac" : "wav");

        string outputName = $"{Path.GetFileNameWithoutExtension(filePath)}_shifted.{ext}";
        string outputFilePath = Path.Combine(targetDir, outputName);
        outputFilePath = GetSafeOutputPath(filePath, outputFilePath, settings);

        return (outputFilePath, outputName, ext, isPassthrough);
    }

    /// <summary>
    /// Проверяет, что готовый результат уже существует и перезапись запрещена,
    /// и возвращает итог пропуска либо null, если обработку нужно продолжить.
    /// </summary>
    /// <param name="filePath">Путь к исходному файлу.</param>
    /// <param name="outputFilePath">Путь результата.</param>
    /// <param name="outputName">Имя результата для сообщений.</param>
    /// <param name="results">Накопитель строк отчёта.</param>
    /// <param name="progressCallback">Обратный вызов прогресса.</param>
    /// <param name="fileIndex">Индекс файла в пакете.</param>
    /// <param name="totalCount">Всего файлов в пакете.</param>
    /// <param name="context">Контекст выполнения.</param>
    /// <returns>Итог пропуска либо null.</returns>
    private ExecutionResult? BuildSkipResultIfExists(
        string filePath,
        string outputFilePath,
        string outputName,
        List<string> results,
        ScriptProgressCallback progressCallback,
        int fileIndex,
        int totalCount,
        ExecutionContext context)
    {
        // Проверка флага перезаписи
        bool overwrite = _settingsManager.GetSetting("General", "OverwriteExisting", false);
        if (!File.Exists(outputFilePath) || overwrite)
        {
            return null;
        }

        string msg = $"Пропуск (существует): {outputName}";
        progressCallback(fileIndex, totalCount, msg, 100.0);
        results.Add($"⏭ ПРОПУСК (файл существует): {outputName}");
        _logService.Write(
            "script.audio_shift.output_exists",
            LogLevel.Info,
            LogStatus.Skipped,
            $"Файл результата '{LogProps.FileName(outputFilePath)}' уже существует, обработка пропущена",
            source: Name,
            properties: LogProps
                .Create("InputName", LogProps.FileName(filePath))
                .With("OutputName", LogProps.FileName(outputFilePath))
                .With("ArtifactExists", true));
        return ExecutionResult.Skipped(
            context,
            results,
            errorCode: "output-exists",
            outputFile: outputFilePath,
            outputExists: true);
    }

    /// <summary>
    /// Выполняет прямоточный сдвиг через eac3to и возвращает итог по фактически созданному файлу.
    /// </summary>
    /// <param name="filePath">Путь к исходному файлу.</param>
    /// <param name="originalName">Имя исходного файла для сообщений.</param>
    /// <param name="outputFilePath">Путь результата.</param>
    /// <param name="outputName">Имя результата для сообщений.</param>
    /// <param name="signedShiftMs">Знаковый сдвиг в миллисекундах.</param>
    /// <param name="results">Накопитель строк отчёта.</param>
    /// <param name="progressCallback">Обратный вызов прогресса.</param>
    /// <param name="fileIndex">Индекс файла в пакете.</param>
    /// <param name="totalCount">Всего файлов в пакете.</param>
    /// <param name="context">Контекст выполнения.</param>
    /// <param name="cancellationToken">Токен отмены.</param>
    /// <returns>Итог выполнения для одного файла.</returns>
    private async Task<ExecutionResult> ExecuteEac3toPassthroughAsync(
        string filePath,
        string originalName,
        string outputFilePath,
        string outputName,
        int signedShiftMs,
        List<string> results,
        ScriptProgressCallback progressCallback,
        int fileIndex,
        int totalCount,
        ExecutionContext context,
        CancellationToken cancellationToken)
    {
        progressCallback(fileIndex, totalCount, "Запуск eac3to прямоточного сдвига (Bitstream)...", 10.0);

        // eac3to не декодирует Opus/Vorbis и ряд других кодеков — останавливаемся сразу
        // с понятным сообщением вместо неинформативной ошибки внешнего процесса.
        string? unsupportedCodec = await FindUnsupportedEac3toCodecAsync(filePath, cancellationToken);
        if (unsupportedCodec is not null)
        {
            string codecMsg = $"❌ Аудиокодек '{unsupportedCodec}' не поддерживается eac3to в режиме Bitstream (без перекодирования). Выберите режим FLAC или WAV.";
            results.Add(codecMsg);
            _logService.Write(
                "script.audio_shift.eac3to_unsupported_codec",
                LogLevel.Error,
                LogStatus.Failed,
                $"Прямоточный сдвиг через eac3to невозможен: кодек '{LogRedactor.CompactSafeToken(unsupportedCodec)}' не поддерживается",
                source: Name,
                properties: LogProps
                    .Create("Tool", "eac3to")
                    .With("InputName", LogProps.FileName(filePath))
                    .With("Codec", LogRedactor.CompactSafeToken(unsupportedCodec))
                    .With("ErrorCode", "EAC3TO_UNSUPPORTED_CODEC")
                    .With("Retryable", false));
            progressCallback(fileIndex, totalCount, "Ошибка: кодек не поддерживается eac3to", 100.0);
            return ExecutionResult.Failed(
                context,
                results,
                errorCode: "eac3to-unsupported-codec",
                outputFile: outputFilePath,
                outputExists: File.Exists(outputFilePath));
        }

        string shiftArg = signedShiftMs >= 0 ? $"+{signedShiftMs}ms" : $"{signedShiftMs}ms";
        var eac3toArgs = new List<string>
        {
            $"\"{filePath}\"",
            $"\"{outputFilePath}\"",
            shiftArg,
            "-silence",
            "-progressnumbers",
            "-log=nul"
        };

        ProcessResult? eac3Success = await RunEac3toShiftAsync(
            eac3toArgs,
            originalName,
            filePath,
            progressCallback,
            fileIndex,
            totalCount,
            cancellationToken);

        if (IsCancelled || eac3Success?.IsSuccess != true || !File.Exists(outputFilePath))
        {
            return await BuildProcessFailureResultAsync(
                true,
                $"Прямоточный сдвиг аудио для '{LogProps.FileName(filePath)}' не выполнен, см. ограниченный хвост вывода eac3to",
                filePath,
                originalName,
                outputFilePath,
                outputName,
                results,
                progressCallback,
                fileIndex,
                totalCount,
                context);
        }

        _logService.Write(
            "script.audio_shift.eac3to_succeeded",
            LogLevel.Info,
            LogStatus.Succeeded,
            $"Прямоточный сдвиг аудио через eac3to выполнен: '{LogProps.FileName(outputFilePath)}'",
            source: Name,
            properties: LogProps
                .Create("Tool", "eac3to")
                .With("OutputName", LogProps.FileName(outputFilePath))
                .With("ArtifactVerified", true));
        progressCallback(fileIndex, totalCount, "Завершено", 100.0);
        results.Add($"✔ Сдвиг аудио (Bitstream) выполнен успешно: {outputName}");
        return ExecutionResult.Succeeded(context, results, outputFile: outputFilePath, outputExists: File.Exists(outputFilePath));
    }

    /// <summary>
    /// Запускает eac3to со сдвигом, отслеживает отмену и перехватывает сбой процесса.
    /// </summary>
    /// <param name="eac3toArgs">Аргументы eac3to.</param>
    /// <param name="originalName">Имя исходного файла для сообщений.</param>
    /// <param name="filePath">Путь к исходному файлу.</param>
    /// <param name="progressCallback">Обратный вызов прогресса.</param>
    /// <param name="fileIndex">Индекс файла в пакете.</param>
    /// <param name="totalCount">Всего файлов в пакете.</param>
    /// <param name="cancellationToken">Токен отмены.</param>
    /// <returns>Результат процесса eac3to либо null при исключении.</returns>
    private async Task<ProcessResult?> RunEac3toShiftAsync(
        List<string> eac3toArgs,
        string originalName,
        string filePath,
        ScriptProgressCallback progressCallback,
        int fileIndex,
        int totalCount,
        CancellationToken cancellationToken)
    {
        using var ctsEac3 = CreateLinkedCancellationSource(cancellationToken);
        var eac3Task = _eac3toRunner.RunAsync(
            args: eac3toArgs,
            onProgress: pct =>
            {
                string text = $"Сдвиг eac3to... {pct:F1}%";
                progressCallback(fileIndex, totalCount, text, pct);
            },
            cancellationToken: ctsEac3.Token);

        while (!eac3Task.IsCompleted)
        {
            if (IsCancelled)
            {
                ctsEac3.Cancel();
                break;
            }
            await Task.Delay(200);
        }

        try
        {
            return await eac3Task;
        }
        catch (Exception ex)
        {
            _logService.Write(
                "script.audio_shift.eac3to_failed",
                LogLevel.Error,
                LogStatus.Failed,
                $"Сдвиг аудио через eac3to для '{originalName}' не выполнен",
                ex,
                Name,
                properties: LogProps
                    .Create("Tool", "eac3to")
                    .With("InputName", LogProps.FileName(filePath))
                    .With("ErrorCode", "EAC3TO_FAILED")
                    .With("Retryable", true));
            return null;
        }
    }

    /// <summary>
    /// Читает длительность исходного файла, при сбое возвращает ноль и пишет предупреждение.
    /// </summary>
    /// <param name="filePath">Путь к исходному файлу.</param>
    /// <param name="originalName">Имя исходного файла для сообщений.</param>
    /// <param name="cancellationToken">Токен отмены.</param>
    /// <returns>Длительность в секундах либо 0.0, если метаданные не прочитаны.</returns>
    private async Task<double> ReadDurationAsync(
        string filePath,
        string originalName,
        CancellationToken cancellationToken)
    {
        try
        {
            var structure = await _mediaProbeService.ProbeAsync(filePath, cancellationToken);
            return structure != null ? structure.Duration : 0.0;
        }
        catch (Exception ex)
        {
            _logService.Write(
                "script.audio_shift.duration_read_failed",
                LogLevel.Warning,
                LogStatus.PartiallySucceeded,
                $"Метаданные длительности для '{originalName}' не прочитаны",
                ex,
                Name,
                properties: LogProps
                    .Create("InputName", LogProps.FileName(filePath))
                    .With("ErrorCode", "DURATION_READ_FAILED")
                    .With("Retryable", false));
            return 0.0;
        }
    }

    /// <summary>
    /// Собирает аргументы FFmpeg для сдвига и выбранного Lossless-кодека.
    /// </summary>
    /// <param name="direction">Направление сдвига.</param>
    /// <param name="shiftMs">Величина сдвига в миллисекундах.</param>
    /// <param name="ext">Расширение результата (flac или wav).</param>
    /// <returns>Список дополнительных аргументов FFmpeg.</returns>
    private List<string> BuildFfmpegShiftArgs(ShiftDirection direction, int shiftMs, string ext)
    {
        var extraArgs = new List<string>();

        if (direction == ShiftDirection.Forward)
        {
            extraArgs.Add("-af");
            extraArgs.Add($"adelay={shiftMs}:all=1");
        }
        else
        {
            double shiftSec = shiftMs / 1000.0;
            string shiftSecStr = shiftSec.ToString("F3", CultureInfo.InvariantCulture);
            extraArgs.Add("-af");
            extraArgs.Add($"atrim=start={shiftSecStr},asetpts=PTS-STARTPTS");
        }

        if (ext == "flac")
        {
            extraArgs.Add("-c:a");
            extraArgs.Add("flac");
        }
        else
        {
            extraArgs.Add("-c:a");
            extraArgs.Add("pcm_s16le");
        }

        return extraArgs;
    }

    /// <summary>
    /// Запускает FFmpeg со сдвигом, отслеживает отмену и перехватывает сбой процесса.
    /// </summary>
    /// <param name="filePath">Путь к исходному файлу.</param>
    /// <param name="outputFilePath">Путь результата.</param>
    /// <param name="extraArgs">Аргументы FFmpeg.</param>
    /// <param name="duration">Длительность входа для расчёта прогресса.</param>
    /// <param name="originalName">Имя исходного файла для сообщений.</param>
    /// <param name="progressCallback">Обратный вызов прогресса.</param>
    /// <param name="fileIndex">Индекс файла в пакете.</param>
    /// <param name="totalCount">Всего файлов в пакете.</param>
    /// <param name="cancellationToken">Токен отмены.</param>
    /// <returns>Результат процесса FFmpeg либо null при исключении.</returns>
    private async Task<ProcessResult?> RunFfmpegShiftAsync(
        string filePath,
        string outputFilePath,
        List<string> extraArgs,
        double duration,
        string originalName,
        ScriptProgressCallback progressCallback,
        int fileIndex,
        int totalCount,
        CancellationToken cancellationToken)
    {
        progressCallback(fileIndex, totalCount, "Запуск FFmpeg обработки...", 0.0);
        using var cts = CreateLinkedCancellationSource(cancellationToken);

        var runTask = _ffmpegRunner.RunAsync(
            inputPath: filePath,
            outputPath: outputFilePath,
            extraArgs: extraArgs,
            overwrite: true,
            totalDuration: duration,
            onProgress: pct =>
            {
                string text = $"Обработка сдвига... {pct.Percent:F1}%";
                progressCallback(fileIndex, totalCount, text, pct.Percent, pct.Fps, pct.Bitrate);
            },
            cancellationToken: cts.Token);

        while (!runTask.IsCompleted)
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
            return await runTask;
        }
        catch (Exception ex)
        {
            _logService.Write(
                "script.audio_shift.ffmpeg_failed",
                LogLevel.Error,
                LogStatus.Failed,
                $"Сдвиг аудио через FFmpeg для '{originalName}' не выполнен",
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
    /// Удаляет неудавшийся результат и формирует итог отмены или сбоя внешнего процесса.
    /// </summary>
    /// <param name="isEac3to">Сбой произошёл в прямоточном режиме eac3to, а не в FFmpeg.</param>
    /// <param name="failedMessage">Готовый текст записи о сбое.</param>
    /// <param name="filePath">Путь к исходному файлу.</param>
    /// <param name="originalName">Имя исходного файла для сообщений.</param>
    /// <param name="outputFilePath">Путь результата.</param>
    /// <param name="outputName">Имя результата для сообщений.</param>
    /// <param name="results">Накопитель строк отчёта.</param>
    /// <param name="progressCallback">Обратный вызов прогресса.</param>
    /// <param name="fileIndex">Индекс файла в пакете.</param>
    /// <param name="totalCount">Всего файлов в пакете.</param>
    /// <param name="context">Контекст выполнения.</param>
    /// <returns>Итог отмены либо сбоя.</returns>
    private async Task<ExecutionResult> BuildProcessFailureResultAsync(
        bool isEac3to,
        string failedMessage,
        string filePath,
        string originalName,
        string outputFilePath,
        string outputName,
        List<string> results,
        ScriptProgressCallback progressCallback,
        int fileIndex,
        int totalCount,
        ExecutionContext context)
    {
        await CleanupFailedOutputFileAsync(outputFilePath);
        if (IsCancelled)
        {
            results.Add($"⚠ Отменено: {outputName}");
            _logService.Write(
                "script.audio_shift.cancelled",
                LogLevel.Info,
                LogStatus.Cancelled,
                $"Сдвиг аудио для '{originalName}' отменён",
                source: Name,
                properties: LogProps
                    .Create("InputName", LogProps.FileName(filePath))
                    .With("Reason", "UserRequested")
                    .With("CleanupState", "NotStarted"));
        }
        else
        {
            results.Add($"❌ Ошибка обработки файла для {originalName}");
            if (isEac3to)
            {
                _logService.Write(
                    "script.audio_shift.eac3to_failed",
                    LogLevel.Error,
                    LogStatus.Failed,
                    failedMessage,
                    source: Name,
                    properties: LogProps
                        .Create("Tool", "eac3to")
                        .With("InputName", LogProps.FileName(filePath))
                        .With("ErrorCode", "EAC3TO_FAILED")
                        .With("Retryable", true));
            }
            else
            {
                _logService.Write(
                    "script.audio_shift.ffmpeg_failed",
                    LogLevel.Error,
                    LogStatus.Failed,
                    failedMessage,
                    source: Name,
                    properties: LogProps
                        .Create("Tool", "ffmpeg")
                        .With("InputName", LogProps.FileName(filePath))
                        .With("ErrorCode", "FFMPEG_FAILED")
                        .With("Retryable", true));
            }
        }
        progressCallback(fileIndex, totalCount, "Ошибка или отмена", 100.0);
        return IsCancelled
            ? ExecutionResult.Cancelled(
                context,
                results,
                errorCode: "cancelled",
                outputFile: outputFilePath,
                outputExists: File.Exists(outputFilePath),
                cleanupState: CleanupState.Completed)
            : ExecutionResult.Failed(
                context,
                results,
                errorCode: "process-failed",
                outputFile: outputFilePath,
                outputExists: File.Exists(outputFilePath));
    }

    /// <summary>
    /// Ищет среди аудиодорожек файла первую с кодеком, неподдерживаемым eac3to.
    /// При отсутствии аудиодорожек или пустом зондировании возвращает null,
    /// оставляя диагностику внешнему процессу.
    /// </summary>
    /// <param name="filePath">Путь к проверяемому медиафайлу.</param>
    /// <returns>Название неподдерживаемого кодека либо null, если запрет не требуется.</returns>
    private async Task<string?> FindUnsupportedEac3toCodecAsync(string filePath, CancellationToken cancellationToken = default)
    {
        MediaStructure? structure = await _mediaProbeService.ProbeAsync(filePath, cancellationToken);
        var audioTracks = structure?.GetAudioTracks();
        if (audioTracks is null || audioTracks.Count == 0)
        {
            return null;
        }

        foreach (MediaTrack track in audioTracks)
        {
            if (!AudioTransplantScript.IsEac3toSupportedCodec(track.Codec))
            {
                return string.IsNullOrWhiteSpace(track.Codec) ? "неизвестный" : track.Codec;
            }
        }

        return null;
    }
}
