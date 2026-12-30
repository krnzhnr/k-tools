// -*- coding: utf-8 -*-
using System.Diagnostics;

using KTools_App.Core;
using KTools_App.Diagnostics;
using KTools_App.Services.Contracts;

namespace KTools_App.Infrastructure;

/// <summary>
/// Синглтон-обертка для запуска кодировщика Apple AAC (qaac64.exe) через конвейер с FFmpeg.
/// </summary>
public sealed class QaacRunner
{
    private const string SourceName = nameof(QaacRunner);
    private const string RuntimeDirectoryName = "KTools_Qaac_runtime";
    private const string RuntimeDirectoryPrefix = "KTools_Qaac_";
    private static readonly TimeSpan StaleRuntimeAge = TimeSpan.FromHours(24);
    private readonly ILogService _logService;
    private readonly IPathManager _pathManager;

    private static readonly object TempEnvLock = new();
    private static string? _cachedTempDir;
    private static bool _processExitHookRegistered;

    /// <summary>
    /// Инициализирует новый экземпляр QaacRunner с внедрением зависимостей.
    /// </summary>
    /// <param name="logService">Сервис логирования.</param>
    /// <param name="pathManager">Менеджер путей.</param>
    public QaacRunner(ILogService logService, IPathManager pathManager)
    {
        _logService = logService ?? throw new ArgumentNullException(nameof(logService));
        _pathManager = pathManager ?? throw new ArgumentNullException(nameof(pathManager));
    }

    /// <summary>
    /// Запустить кодирование AAC через потоковый конвейер FFmpeg | QAAC64.
    /// </summary>
    public async Task<ProcessResult> RunAsync(
        string inputPath,
        string outputPath,
        string tvbr = "127",
        bool adts = false,
        List<string>? extraArgs = null,
        double totalDuration = 0.0,
        Action<ProgressInfo>? onProgress = null,
        CancellationToken cancellationToken = default,
        string mode = "True VBR (-V)",
        string qualityOrBitrate = "127",
        bool noDelay = false,
        bool limiter = false,
        ProcessExecutionContext? context = null)
    {
        string inputName = Path.GetFileName(inputPath);
        string outputName = Path.GetFileName(outputPath);
        ProcessExecutionContext executionContext = (context ?? ProcessExecutionContext.NewOperation("qaac64"))
            .WithExpectedArtifact(outputPath);
        string pipelineId = ProcessExecutionContext.CreateProcessId();

        // Проверка наличия обоих исполняемых файлов конвейера до любых действий с диском
        ProcessResult? binaryProblem = EnsureBinaries(executionContext, out string qaacPath, out string ffmpegPath);
        if (binaryProblem is not null)
        {
            return binaryProblem;
        }

        // Изолированное временное окружение для обхода ограничений AppContainer
        PrepareRuntime(qaacPath, executionContext, out string tempDir, out string tempQaacPath);

        // Аргументы обоих процессов конвейера: FFmpeg декодирует в WAV на stdout, QAAC читает stdin
        string ffmpegArgs = BuildFfmpegArguments(inputPath);
        string qaacArgs = BuildQaacArguments(adts, noDelay, limiter, mode, qualityOrBitrate, outputPath, extraArgs);

        ProcessStartInfo ffmpegStartInfo = CreateFfmpegStartInfo(ffmpegPath, ffmpegArgs);
        ProcessStartInfo qaacStartInfo = CreateQaacStartInfo(tempQaacPath, qaacArgs, tempDir);

        // Заполняем переменную PATH во временном процессе
        SetupQaacEnvironment(qaacStartInfo, tempDir);

        using var ffmpegProc = new Process { StartInfo = ffmpegStartInfo };
        using var qaacProc = new Process { StartInfo = qaacStartInfo };

        string ffmpegProcessId = ProcessExecutionContext.CreateProcessId();
        string qaacProcessId = ProcessExecutionContext.CreateProcessId();
        var stopwatch = Stopwatch.StartNew();

        try
        {
            StartPipeline(ffmpegProc, qaacProc);
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            TryTerminate(ffmpegProc);
            TryTerminate(qaacProc);
            CleanupTempDir(tempDir, executionContext);
            _logService.Write(
                ProcessEventIds.StartFailed,
                LogLevel.Error,
                LogStatus.Failed,
                "Не удалось запустить процессы конвейера QAAC",
                ex,
                "QaacRunner",
                executionContext.ToLogContext(),
                new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["ProcessId"] = pipelineId,
                    ["ErrorCode"] = ProcessResult.ErrorStartFailed
                });
            return ProcessResult.Failed(
                executionContext,
                ProcessResult.ErrorStartFailed,
                "Не удалось запустить процессы конвейера QAAC",
                pipelineId,
                pid: null,
                durationMs: stopwatch.Elapsed.TotalMilliseconds,
                exception: ex);
        }

        WriteDecoderLaunchEvent(inputName, executionContext, ffmpegProcessId, ffmpegProc, ffmpegArgs, ffmpegPath);
        WriteEncoderLaunchEvent(inputName, mode, noDelay, limiter, executionContext, qaacProcessId, qaacProc, qaacArgs, tempQaacPath);

        ProcessOutputBuffer ffmpegErrors = new() { Stream = "ffmpeg-stderr" };
        ProcessOutputBuffer qaacErrors = new() { Stream = "qaac-stderr" };
        ProcessOutputBuffer qaacWarnings = new() { Stream = "qaac-warnings" };

        // Потоки ошибок и перекачка данных между процессами стартуют до ожидания завершения
        Task ffmpegErrorTask = ReadBoundedAsync(ffmpegProc.StandardError, ffmpegErrors, null);
        Task qaacErrorTask = ReadBoundedAsync(
            qaacProc.StandardError,
            qaacErrors,
            line => ReportEncoderProgress(line, onProgress, totalDuration));
        Task pipeTask = StartPipelinePumpAsync(
            ffmpegProc.StandardOutput.BaseStream,
            qaacProc.StandardInput.BaseStream,
            executionContext,
            pipelineId,
            cancellationToken);

        bool cancelled = await WaitPipelineAsync(
            ffmpegProc,
            qaacProc,
            cancellationToken,
            pipeTask,
            ffmpegErrorTask,
            qaacErrorTask);

        stopwatch.Stop();

        if (!cancelled)
        {
            ActiveProcessTracker.Unregister(ffmpegProc);
            ActiveProcessTracker.Unregister(qaacProc);
        }

        int? ffmpegExit = SafeExitCode(ffmpegProc);
        int? qaacExit = SafeExitCode(qaacProc);
        double durationMs = Math.Round(stopwatch.Elapsed.TotalMilliseconds, 3);

        WriteDecoderOutcomeEvent(executionContext, ffmpegProcessId, ffmpegProc, ffmpegExit, qaacExit, cancelled, durationMs);
        WriteEncoderOutcomeEvent(executionContext, qaacProcessId, qaacProc, qaacExit, ffmpegExit, cancelled, durationMs, qaacErrors);

        if (cancelled)
        {
            bool terminationVerified = await TerminatePipelineAsync(
                ffmpegProc,
                qaacProc,
                pipeTask,
                ffmpegErrorTask,
                qaacErrorTask).ConfigureAwait(false);
            ffmpegExit = SafeExitCode(ffmpegProc);
            qaacExit = SafeExitCode(qaacProc);
            DeletePartialOutput(outputPath, outputName, executionContext, pipelineId);
            CleanupTempDir(tempDir, executionContext);
            return ProcessResult.Cancelled(
                executionContext,
                terminationVerified ? ProcessResult.MessageCancelled : ProcessResult.MessageUnverifiedTermination,
                pipelineId,
                SafePid(ffmpegProc),
                qaacExit ?? ffmpegExit,
                durationMs,
                false,
                qaacErrors.BuildTail(),
                qaacErrors.Truncated,
                ProcessOutputPolicy.CountWarnings(qaacErrors.Snapshot()),
                ProcessOutputPolicy.CountErrors(qaacErrors.Snapshot()),
                terminationVerified: terminationVerified,
                errorCode: terminationVerified ? ProcessResult.ErrorCancelled : ProcessResult.ErrorTerminationUnverified);
        }

        bool artifactExists = FileExistsNonEmpty(outputPath);
        bool success = ffmpegExit == 0 && qaacExit == 0 && artifactExists;
        int warnings = ProcessOutputPolicy.CountWarnings(qaacErrors.Snapshot());
        string tail = qaacErrors.BuildTail();

        if (!success)
        {
            string errorCode = ffmpegExit != 0
                ? "ffmpeg-failed"
                : qaacExit != 0
                    ? "qaac-failed"
                    : ProcessResult.ErrorArtifactMissing;

            if (artifactExists)
            {
                DeletePartialOutput(outputPath, outputName, executionContext, pipelineId);
            }

            CleanupTempDir(tempDir, executionContext);

            return ProcessResult.Failed(
                executionContext,
                errorCode,
                $"Сбой конвейера кодирования AAC: ffmpeg={DescribeExit(ffmpegExit)}, qaac64={DescribeExit(qaacExit)}, артефакт={(artifactExists ? "создан" : "отсутствует")}",
                pipelineId,
                SafePid(ffmpegProc),
                qaacExit ?? ffmpegExit,
                durationMs,
                artifactExists,
                tail,
                qaacErrors.Truncated,
                warnings,
                ProcessOutputPolicy.CountErrors(qaacErrors.Snapshot()));
        }

        CleanupTempDir(tempDir, executionContext);

        if (warnings > 0)
        {
            return ProcessResult.PartiallySucceeded(
                executionContext,
                $"Конвейер кодирования AAC завершён с предупреждениями: '{outputName}'",
                pipelineId,
                SafePid(ffmpegProc),
                qaacExit,
                durationMs,
                true,
                tail,
                qaacErrors.Truncated,
                warnings,
                0);
        }

        return ProcessResult.Succeeded(
            executionContext,
            pipelineId,
            SafePid(ffmpegProc),
            qaacExit,
            durationMs,
            true,
            tail,
            qaacErrors.Truncated,
            0,
            0);
    }

    /// <summary>
    /// Проверяет наличие исполняемых файлов конвейера и возвращает отказ, если хотя бы одного нет.
    /// </summary>
    /// <param name="executionContext">Контекст выполнения операции.</param>
    /// <param name="qaacPath">Путь к кодировщику QAAC64.</param>
    /// <param name="ffmpegPath">Путь к декодеру FFmpeg.</param>
    /// <returns>Результат «не запущено» при отсутствии файла, иначе null.</returns>
    private ProcessResult? EnsureBinaries(
        ProcessExecutionContext executionContext,
        out string qaacPath,
        out string ffmpegPath)
    {
        qaacPath = _pathManager.GetBinaryPath("qaac64");
        ffmpegPath = _pathManager.GetBinaryPath("ffmpeg");

        if (!File.Exists(qaacPath))
        {
            return ProcessResult.NotStarted(
                executionContext,
                ProcessResult.ErrorBinaryMissing,
                "Отсутствует кодировщик qaac64");
        }

        if (!File.Exists(ffmpegPath))
        {
            return ProcessResult.NotStarted(
                executionContext,
                ProcessResult.ErrorBinaryMissing,
                "Отсутствует декодер ffmpeg");
        }

        return null;
    }

    /// <summary>
    /// Создаёт изолированную временную папку с копией QAAC и библиотеками Apple Application Support
    /// для обхода ограничений AppContainer (WinUI 3 MSIX). Папка одна на пользователя
    /// (<see cref="RuntimeDirectoryName"/>), а при выходе из процесса удаляется: иначе
    /// копия около 47 МБ оставалась бы в системном Temp после каждого запуска.
    /// </summary>
    /// <param name="qaacPath">Путь к установленному кодировщику QAAC64.</param>
    /// <param name="executionContext">Контекст выполнения операции.</param>
    /// <param name="tempDir">Рабочая папка временного окружения.</param>
    /// <param name="tempQaacPath">Путь к копии кодировщика во временном окружении.</param>
    private void PrepareRuntime(
        string qaacPath,
        ProcessExecutionContext executionContext,
        out string tempDir,
        out string tempQaacPath)
    {
        lock (TempEnvLock)
        {
            try
            {
                // Папку кэша могли убрать извне (чистильщик Temp) — тогда готовим окружение заново.
                if (!string.IsNullOrEmpty(_cachedTempDir) && !Directory.Exists(_cachedTempDir))
                {
                    _cachedTempDir = null;
                }

                if (string.IsNullOrEmpty(_cachedTempDir))
                {
                    CleanupStaleRuntimeDirectories();
                    _cachedTempDir = Path.Combine(Path.GetTempPath(), RuntimeDirectoryName);
                    // Папка с фиксированным именем могла остаться от аварийно завершённого
                    // запуска (и даже с бинарями прежней версии) — начинаем с чистой копии.
                    if (Directory.Exists(_cachedTempDir))
                    {
                        TryDeleteOwnRuntimeDirectory(_cachedTempDir);
                    }

                    Directory.CreateDirectory(_cachedTempDir);
                    RegisterProcessExitCleanup();
                }

                tempDir = _cachedTempDir;

                // Копируем исполняемый файл во временную директорию
                if (!File.Exists(Path.Combine(tempDir, "qaac64.exe")))
                {
                    File.Copy(qaacPath, Path.Combine(tempDir, "qaac64.exe"), true);
                }

                // Копируем все DLL библиотеки Apple из подпапки QTfiles64 / QTFiles64
                string baseDir = Path.GetDirectoryName(qaacPath) ?? AppContext.BaseDirectory;
                string[] sourceSubfolders = { "QTfiles64", "QTFiles64", "QTFiles", "QTfiles" };
                string? sourceDir = null;

                foreach (var subfolder in sourceSubfolders)
                {
                    string path = Path.Combine(baseDir, subfolder);
                    if (Directory.Exists(path) && File.Exists(Path.Combine(path, "CoreAudioToolbox.dll")))
                    {
                        sourceDir = path;
                        break;
                    }
                }

                if (sourceDir == null)
                {
                    _logService.Write(
                        "qaac.runtime_incomplete",
                        LogLevel.Warning,
                        LogStatus.PartiallySucceeded,
                        "Не найдена папка QTfiles64 с библиотеками Apple Application Support. Возможен сбой запуска",
                        null,
                        "QaacRunner",
                        executionContext.ToLogContext(),
                        new Dictionary<string, object?>(StringComparer.Ordinal)
                        {
                            ["Stage"] = "runtime_prepare"
                        });
                }
                else
                {
                    var dllFiles = Directory.GetFiles(sourceDir, "*.dll");
                    foreach (var dllFile in dllFiles)
                    {
                        string dllDestPath = Path.Combine(tempDir, Path.GetFileName(dllFile));
                        if (!File.Exists(dllDestPath))
                        {
                            File.Copy(dllFile, dllDestPath, true);
                        }
                    }
                }

                tempQaacPath = Path.Combine(tempDir, "qaac64.exe");
            }
            catch (Exception ex)
            {
                _logService.Write(
                    "qaac.runtime_prepare_failed",
                    LogLevel.Error,
                    LogStatus.Failed,
                    "Не удалось подготовить изолированное временное окружение для QAAC",
                    ex,
                    "QaacRunner",
                    executionContext.ToLogContext(),
                    new Dictionary<string, object?>(StringComparer.Ordinal)
                    {
                        ["Stage"] = "runtime_prepare",
                        ["ErrorCode"] = "runtime-prepare-failed"
                    });
                // Неудачная подготовка не должна оставлять пустую папку в Temp:
                // кэш сбрасывается, следующая попытка начнёт с чистого листа.
                DropEmptyCachedRuntime();
                // Фоллбэк: пробуем запуск из оригинальной папки
                tempQaacPath = qaacPath;
                tempDir = Path.GetDirectoryName(qaacPath) ?? AppContext.BaseDirectory;
            }
        }
    }

    /// <summary>
    /// Удаляет кэшированное временное окружение QAAC и забывает его путь: вызывается
    /// при завершении процесса, чтобы копия qaac64 и библиотек Apple не оставалась в Temp.
    /// </summary>
    internal static void ReleaseCachedRuntime()
    {
        string? dir;
        lock (TempEnvLock)
        {
            dir = _cachedTempDir;
            _cachedTempDir = null;
        }

        if (!string.IsNullOrEmpty(dir))
        {
            TryDeleteOwnRuntimeDirectory(dir);
        }
    }

    /// <summary>
    /// Убирает осиротевшие временные окружения QAAC от прошлых запусков и аварийных
    /// завершений: только папки с нашим префиксом в системном Temp, не фиксированную
    /// текущую и не моложе суток (более свежую может держать другой процесс).
    /// </summary>
    internal static void CleanupStaleRuntimeDirectories()
    {
        try
        {
            foreach (string dir in Directory.EnumerateDirectories(Path.GetTempPath(), RuntimeDirectoryPrefix + "*"))
            {
                if (string.Equals(Path.GetFileName(dir), RuntimeDirectoryName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (DateTime.UtcNow - Directory.GetLastWriteTimeUtc(dir) < StaleRuntimeAge)
                {
                    continue;
                }

                TryDeleteOwnRuntimeDirectory(dir);
            }
        }
        catch (Exception)
        {
            // Уборка Temp вспомогательная: ошибка перечисления каталога не должна ломать кодирование.
        }
    }

    /// <summary>
    /// Регистрирует однократную уборку кэша при выходе из процесса.
    /// </summary>
    private static void RegisterProcessExitCleanup()
    {
        if (_processExitHookRegistered)
        {
            return;
        }

        _processExitHookRegistered = true;
        AppDomain.CurrentDomain.ProcessExit += OnProcessExitCleanup;
    }

    private static void OnProcessExitCleanup(object? sender, EventArgs e)
    {
        ReleaseCachedRuntime();
    }

    /// <summary>
    /// Сбрасывает кэш после неудачной подготовки окружения и удаляет только что
    /// созданную пустую папку, чтобы она не осталась мусором в Temp.
    /// </summary>
    private static void DropEmptyCachedRuntime()
    {
        string? dir = _cachedTempDir;
        _cachedTempDir = null;
        if (string.IsNullOrEmpty(dir))
        {
            return;
        }

        try
        {
            if (Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any())
            {
                Directory.Delete(dir);
            }
        }
        catch (Exception)
        {
            // Остаток уберёт уборка осиротевших окружений при следующем запуске.
        }
    }

    /// <summary>
    /// Удаляет папку временного окружения QAAC, только если это наша папка внутри
    /// системного Temp; установленные папки приложения не трогает.
    /// </summary>
    private static void TryDeleteOwnRuntimeDirectory(string dir)
    {
        try
        {
            string tempRoot = Path.GetTempPath();
            string normalizedRoot = tempRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string normalizedDir = dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

            if (!normalizedDir.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase) ||
                !Path.GetFileName(normalizedDir).StartsWith(RuntimeDirectoryPrefix, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            if (Directory.Exists(normalizedDir))
            {
                Directory.Delete(normalizedDir, true);
            }
        }
        catch (Exception)
        {
            // Папку может держать параллельный процесс — уберём её при следующем запуске.
        }
    }

    /// <summary>
    /// Формирует аргументы FFmpeg: декодирование в WAV с выводом в stdout.
    /// </summary>
    /// <param name="inputPath">Путь к исходному файлу.</param>
    /// <returns>Строка аргументов FFmpeg.</returns>
    private static string BuildFfmpegArguments(string inputPath) => $"-v error -i \"{inputPath}\" -f wav -";

    /// <summary>
    /// Формирует аргументы QAAC: флаги, режим и значение качества, чтение из stdin и запись в файл.
    /// </summary>
    /// <param name="adts">Признак включения ADTS.</param>
    /// <param name="noDelay">Признак включения --no-delay.</param>
    /// <param name="limiter">Признак включения --limiter.</param>
    /// <param name="mode">Выбранный режим кодирования.</param>
    /// <param name="qualityOrBitrate">Значение качества или битрейта из интерфейса.</param>
    /// <param name="outputPath">Путь к выходному файлу.</param>
    /// <param name="extraArgs">Дополнительные аргументы пользователя.</param>
    /// <returns>Строка аргументов QAAC.</returns>
    private static string BuildQaacArguments(
        bool adts,
        bool noDelay,
        bool limiter,
        string mode,
        string qualityOrBitrate,
        string outputPath,
        List<string>? extraArgs)
    {
        var qaacArgsList = new List<string>();
        if (adts)
        {
            qaacArgsList.Add("--adts");
        }

        if (noDelay)
        {
            qaacArgsList.Add("--no-delay");
        }

        if (limiter)
        {
            qaacArgsList.Add("--limiter");
        }

        // Очищаем значение битрейта если выбран с суффиксом " (Авто/Максимальный)"
        string cleanVal = qualityOrBitrate;
        if (cleanVal.Contains(" "))
        {
            cleanVal = cleanVal.Split(' ')[0];
        }

        if (mode.StartsWith("Constrained VBR", StringComparison.OrdinalIgnoreCase))
        {
            qaacArgsList.Add("-v");
            qaacArgsList.Add(cleanVal);
        }
        else if (mode.StartsWith("ABR", StringComparison.OrdinalIgnoreCase))
        {
            qaacArgsList.Add("-a");
            qaacArgsList.Add(cleanVal);
        }
        else if (mode.StartsWith("CBR", StringComparison.OrdinalIgnoreCase))
        {
            qaacArgsList.Add("-c");
            qaacArgsList.Add(cleanVal);
        }
        else if (mode.StartsWith("HE AAC", StringComparison.OrdinalIgnoreCase))
        {
            qaacArgsList.Add("--he");
            qaacArgsList.Add("-v");
            qaacArgsList.Add(cleanVal);
        }
        else
        {
            // По умолчанию True VBR (-V)
            qaacArgsList.Add("-V");
            qaacArgsList.Add(cleanVal);
        }

        qaacArgsList.Add("-");
        qaacArgsList.Add("-o");
        qaacArgsList.Add($"\"{outputPath}\"");

        if (extraArgs != null)
        {
            qaacArgsList.AddRange(extraArgs);
        }

        return string.Join(" ", qaacArgsList);
    }

    /// <summary>
    /// Готовит параметры запуска процесса декодера.
    /// </summary>
    /// <param name="ffmpegPath">Путь к декодеру FFmpeg.</param>
    /// <param name="ffmpegArgs">Аргументы декодера.</param>
    /// <returns>Параметры запуска процесса декодера.</returns>
    private static ProcessStartInfo CreateFfmpegStartInfo(string ffmpegPath, string ffmpegArgs)
    {
        return new ProcessStartInfo
        {
            FileName = ffmpegPath,
            Arguments = ffmpegArgs,
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardErrorEncoding = ProcessOutputPolicy.ResolveEncoding(),
            WorkingDirectory = Path.GetDirectoryName(ffmpegPath) ?? AppContext.BaseDirectory
        };
    }

    /// <summary>
    /// Готовит параметры запуска процесса кодировщика.
    /// </summary>
    /// <param name="tempQaacPath">Путь к кодировщику во временном окружении.</param>
    /// <param name="qaacArgs">Аргументы кодировщика.</param>
    /// <param name="tempDir">Рабочая папка временного окружения.</param>
    /// <returns>Параметры запуска процесса кодировщика.</returns>
    private static ProcessStartInfo CreateQaacStartInfo(string tempQaacPath, string qaacArgs, string tempDir)
    {
        return new ProcessStartInfo
        {
            FileName = tempQaacPath,
            Arguments = qaacArgs,
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardErrorEncoding = ProcessOutputPolicy.ResolveEncoding(),
            WorkingDirectory = tempDir
        };
    }

    /// <summary>
    /// Запускает оба процесса конвейера и ставит их на учёт в трекере активных процессов.
    /// </summary>
    /// <param name="ffmpegProc">Процесс декодера.</param>
    /// <param name="qaacProc">Процесс кодировщика.</param>
    private static void StartPipeline(Process ffmpegProc, Process qaacProc)
    {
        ffmpegProc.Start();
        qaacProc.Start();
        ActiveProcessTracker.Register(ffmpegProc);
        ActiveProcessTracker.Register(qaacProc);
    }

    /// <summary>
    /// Записывает в журнал событие запуска декодера конвейера.
    /// </summary>
    /// <param name="inputName">Имя исходного файла.</param>
    /// <param name="executionContext">Контекст выполнения операции.</param>
    /// <param name="ffmpegProcessId">Идентификатор процесса декодера.</param>
    /// <param name="ffmpegProc">Процесс декодера.</param>
    /// <param name="ffmpegArgs">Аргументы декодера.</param>
    /// <param name="ffmpegPath">Путь к декодеру FFmpeg.</param>
    private void WriteDecoderLaunchEvent(
        string inputName,
        ProcessExecutionContext executionContext,
        string ffmpegProcessId,
        Process ffmpegProc,
        string ffmpegArgs,
        string ffmpegPath)
    {
        WritePipelineEvent(
            ProcessEventIds.Started,
            LogLevel.Info,
            LogStatus.Running,
            $"Запущен декодер конвейера AAC для '{inputName}'",
            executionContext,
            ffmpegProcessId,
            ffmpegProc,
            "ffmpeg",
            PipelineLaunchProperties(ffmpegArgs, ffmpegPath));
    }

    /// <summary>
    /// Записывает в журнал событие запуска кодировщика конвейера.
    /// </summary>
    /// <param name="inputName">Имя исходного файла.</param>
    /// <param name="mode">Выбранный режим кодирования.</param>
    /// <param name="noDelay">Признак включения --no-delay.</param>
    /// <param name="limiter">Признак включения --limiter.</param>
    /// <param name="executionContext">Контекст выполнения операции.</param>
    /// <param name="qaacProcessId">Идентификатор процесса кодировщика.</param>
    /// <param name="qaacProc">Процесс кодировщика.</param>
    /// <param name="qaacArgs">Аргументы кодировщика.</param>
    /// <param name="tempQaacPath">Путь к кодировщику во временном окружении.</param>
    private void WriteEncoderLaunchEvent(
        string inputName,
        string mode,
        bool noDelay,
        bool limiter,
        ProcessExecutionContext executionContext,
        string qaacProcessId,
        Process qaacProc,
        string qaacArgs,
        string tempQaacPath)
    {
        WritePipelineEvent(
            ProcessEventIds.Started,
            LogLevel.Info,
            LogStatus.Running,
            $"Запущен кодировщик AAC для '{inputName}' (режим: {mode}, no-delay: {noDelay}, limiter: {limiter})",
            executionContext,
            qaacProcessId,
            qaacProc,
            "qaac64",
            PipelineLaunchProperties(qaacArgs, tempQaacPath));
    }

    /// <summary>
    /// Передаёт строку вывода кодировщика парсеру прогресса QAAC и отдаёт результат получателю.
    /// </summary>
    /// <param name="line">Строка стандартного потока ошибок кодировщика.</param>
    /// <param name="onProgress">Получатель прогресса кодирования.</param>
    /// <param name="totalDuration">Общая длительность материала в секундах.</param>
    private static void ReportEncoderProgress(string line, Action<ProgressInfo>? onProgress, double totalDuration)
    {
        if (onProgress is not null)
        {
            var progress = QaacOutputParser.ParseLine(line, totalDuration);
            if (progress != null)
            {
                onProgress(progress);
            }
        }
    }

    /// <summary>
    /// Запускает конвейеризацию данных из stdout FFmpeg в stdin QAAC.
    /// Потоки передаются уже открытыми, чтобы задача не держала ссылку на процессы.
    /// </summary>
    /// <param name="ffmpegOutput">Поток стандартного вывода декодера.</param>
    /// <param name="qaacInput">Поток стандартного ввода кодировщика.</param>
    /// <param name="executionContext">Контекст выполнения операции.</param>
    /// <param name="pipelineId">Идентификатор конвейера.</param>
    /// <param name="cancellationToken">Токен отмены.</param>
    /// <returns>Задача перекачки данных между процессами.</returns>
    private Task StartPipelinePumpAsync(
        Stream ffmpegOutput,
        Stream qaacInput,
        ProcessExecutionContext executionContext,
        string pipelineId,
        CancellationToken cancellationToken)
    {
        return Task.Run(async () =>
        {
            try
            {
                byte[] buffer = new byte[65536];
                using var input = ffmpegOutput;
                using var output = qaacInput;

                int bytesRead;
                while ((bytesRead = await input.ReadAsync(buffer, 0, buffer.Length, cancellationToken)) > 0)
                {
                    await output.WriteAsync(buffer, 0, bytesRead, cancellationToken);
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                _logService.Write(
                    "qaac.pipeline_transfer_failed",
                    LogLevel.Error,
                    LogStatus.Failed,
                    "Ошибка конвейерной передачи данных в конвейере AAC",
                    ex,
                    "QaacRunner",
                    executionContext.ToLogContext(),
                    new Dictionary<string, object?>(StringComparer.Ordinal)
                    {
                        ["ErrorCode"] = "QAAC_PIPELINE_TRANSFER_FAILED",
                        ["ProcessId"] = pipelineId,
                        ["Stage"] = "pipe"
                    });
            }
            finally
            {
                try
                {
                    qaacInput.Close();
                }
                catch (Exception)
                {
                }
            }
        });
    }

    /// <summary>
    /// Ожидает завершения процессов и всех задач конвейера либо отмены по токену.
    /// </summary>
    /// <param name="ffmpegProc">Процесс декодера.</param>
    /// <param name="qaacProc">Процесс кодировщика.</param>
    /// <param name="cancellationToken">Токен отмены.</param>
    /// <param name="pipeTask">Задача перекачки данных между процессами.</param>
    /// <param name="ffmpegErrorTask">Задача чтения ошибок декодера.</param>
    /// <param name="qaacErrorTask">Задача чтения ошибок кодировщика.</param>
    /// <returns>Признак отмены конвейера.</returns>
    private static async Task<bool> WaitPipelineAsync(
        Process ffmpegProc,
        Process qaacProc,
        CancellationToken cancellationToken,
        Task pipeTask,
        Task ffmpegErrorTask,
        Task qaacErrorTask)
    {
        try
        {
            var waitFfmpeg = ffmpegProc.WaitForExitAsync(cancellationToken);
            var waitQaac = qaacProc.WaitForExitAsync(cancellationToken);

            await Task.WhenAll(waitFfmpeg, waitQaac, pipeTask, ffmpegErrorTask, qaacErrorTask);
            return false;
        }
        catch (OperationCanceledException)
        {
            return true;
        }
    }

    /// <summary>
    /// Записывает в журнал событие завершения декодера конвейера.
    /// </summary>
    /// <param name="executionContext">Контекст выполнения операции.</param>
    /// <param name="ffmpegProcessId">Идентификатор процесса декодера.</param>
    /// <param name="ffmpegProc">Процесс декодера.</param>
    /// <param name="ffmpegExit">Код возврата декодера.</param>
    /// <param name="qaacExit">Код возврата кодировщика.</param>
    /// <param name="cancelled">Признак отмены конвейера.</param>
    /// <param name="durationMs">Длительность конвейера в миллисекундах.</param>
    private void WriteDecoderOutcomeEvent(
        ProcessExecutionContext executionContext,
        string ffmpegProcessId,
        Process ffmpegProc,
        int? ffmpegExit,
        int? qaacExit,
        bool cancelled,
        double durationMs)
    {
        WritePipelineEvent(
            PipelineOutcomeEventId(ffmpegProc, ffmpegExit),
            cancelled ? LogLevel.Info : ResolvePipelineLevel(ffmpegExit, qaacExit),
            cancelled ? LogStatus.Cancelled : ResolvePipelineStatus(ffmpegExit, qaacExit),
            cancelled
                ? "Конвейер кодирования AAC прерван по запросу отмены"
                : $"Декодер конвейера AAC завершён: {DescribeExit(ffmpegExit)}",
            executionContext,
            ffmpegProcessId,
            ffmpegProc,
            "ffmpeg",
            new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["Stage"] = "pipeline_ffmpeg",
                ["DurationMs"] = durationMs
            },
            ffmpegExit,
            durationMs);
    }

    /// <summary>
    /// Записывает в журнал событие завершения кодировщика конвейера с хвостом его вывода.
    /// </summary>
    /// <param name="executionContext">Контекст выполнения операции.</param>
    /// <param name="qaacProcessId">Идентификатор процесса кодировщика.</param>
    /// <param name="qaacProc">Процесс кодировщика.</param>
    /// <param name="qaacExit">Код возврата кодировщика.</param>
    /// <param name="ffmpegExit">Код возврата декодера.</param>
    /// <param name="cancelled">Признак отмены конвейера.</param>
    /// <param name="durationMs">Длительность конвейера в миллисекундах.</param>
    /// <param name="qaacErrors">Буфер ошибок кодировщика.</param>
    private void WriteEncoderOutcomeEvent(
        ProcessExecutionContext executionContext,
        string qaacProcessId,
        Process qaacProc,
        int? qaacExit,
        int? ffmpegExit,
        bool cancelled,
        double durationMs,
        ProcessOutputBuffer qaacErrors)
    {
        WritePipelineEvent(
            PipelineOutcomeEventId(qaacProc, qaacExit),
            cancelled ? LogLevel.Info : ResolvePipelineLevel(ffmpegExit, qaacExit),
            cancelled ? LogStatus.Cancelled : ResolvePipelineStatus(ffmpegExit, qaacExit),
            cancelled
                ? "Конвейер кодирования AAC прерван по запросу отмены"
                : $"Кодировщик AAC завершён: {DescribeExit(qaacExit)}",
            executionContext,
            qaacProcessId,
            qaacProc,
            "qaac64",
            new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["Stage"] = "pipeline_qaac",
                ["DurationMs"] = durationMs,
                ["WarningCount"] = ProcessOutputPolicy.CountWarnings(qaacErrors.Snapshot()),
                ["OutputTail"] = qaacErrors.BuildTail(),
                ["OutputTruncated"] = qaacErrors.Truncated
            },
            qaacExit,
            durationMs);
    }

    private static bool FileExistsNonEmpty(string path)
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

    private static string PipelineOutcomeEventId(Process process, int? exitCode) =>
        SafePid(process) > 0 && exitCode.HasValue ? ProcessEventIds.Exit : ProcessEventIds.Completed;

    private static async Task ReadBoundedAsync(StreamReader reader, ProcessOutputBuffer buffer, Action<string>? lineSink)
    {
        var accumulator = new System.Text.StringBuilder();
        char[] chunk = new char[4096];

        try
        {
            while (true)
            {
                int read = await reader.ReadAsync(chunk, 0, chunk.Length).ConfigureAwait(false);
                if (read <= 0)
                {
                    break;
                }

                for (int index = 0; index < read; index++)
                {
                    char raw = chunk[index];
                    if (raw is '\r' or '\n')
                    {
                        if (accumulator.Length > 0)
                        {
                            Dispatch(accumulator.ToString());
                        }

                        continue;
                    }

                    if (accumulator.Length < ProcessOutputPolicy.MaxSingleLineLength)
                    {
                        accumulator.Append(raw);
                    }
                }
            }

            if (accumulator.Length > 0)
            {
                Dispatch(accumulator.ToString());
            }
        }
        catch (Exception)
        {
        }

        void Dispatch(string rawLine)
        {
            accumulator.Clear();
            string line = ProcessOutputPolicy.NormalizeLine(rawLine);
            if (line.Length == 0)
            {
                return;
            }

            buffer.Append(line);
            if (lineSink is null)
            {
                return;
            }

            try
            {
                lineSink(line);
            }
            catch (Exception)
            {
            }
        }
    }

    private static Dictionary<string, object?> PipelineLaunchProperties(string arguments, string binaryPath)
    {
        return new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["CommandLine"] = $"\"{binaryPath}\" {arguments}",
            ["ArgumentCount"] = ProcessExecutionContext.CountArguments(arguments),
            ["WorkingDirLabel"] = ProcessExecutionContext.LabelDirectory(Path.GetDirectoryName(binaryPath))
        };
    }

    private void WritePipelineEvent(
        string eventId,
        LogLevel level,
        LogStatus status,
        string message,
        ProcessExecutionContext executionContext,
        string processId,
        Process process,
        string tool,
        IReadOnlyDictionary<string, object?> properties,
        int? exitCode = null,
        double? durationMs = null)
    {
        try
        {
            Dictionary<string, object?> merged = executionContext.ToLogProperties();
            merged["ProcessId"] = processId;
            merged["Tool"] = tool;
            foreach (KeyValuePair<string, object?> pair in properties)
            {
                merged[pair.Key] = pair.Value;
            }

            int pid = SafePid(process);
            _logService.Write(new LogEvent
            {
                EventId = eventId,
                Level = level,
                Status = status,
                Source = "QaacRunner",
                Message = message,
                OperationId = executionContext.OperationId,
                ItemId = executionContext.ItemId,
                ProcessId = processId,
                Pid = pid > 0 ? pid : null,
                Attempt = executionContext.Attempt,
                Tool = tool,
                ExitCode = exitCode,
                DurationMs = durationMs,
                Properties = merged
            });
        }
        catch (Exception)
        {
        }
    }

    private static LogLevel ResolvePipelineLevel(int? ffmpegExit, int? qaacExit)
    {
        if (ffmpegExit == 0 && qaacExit == 0)
        {
            return LogLevel.Info;
        }

        return LogLevel.Error;
    }

    private static LogStatus ResolvePipelineStatus(int? ffmpegExit, int? qaacExit)
    {
        return ffmpegExit == 0 && qaacExit == 0 ? LogStatus.Succeeded : LogStatus.Failed;
    }

    private static string DescribeExit(int? exitCode) =>
        exitCode.HasValue ? exitCode.Value.ToString(System.Globalization.CultureInfo.InvariantCulture) : "unknown";

    private static int SafePid(Process process)
    {
        try
        {
            return process.HasExited ? process.Id : process.Id;
        }
        catch (Exception)
        {
            return 0;
        }
    }

    private static int? SafeExitCode(Process process)
    {
        try
        {
            return process.HasExited ? process.ExitCode : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// Принудительно завершает процесс конвейера и доказывает факт его выхода ожиданием.
    /// Сам по себе вызов Kill успехом не считается: результат содержит признак доказанного выхода.
    /// </summary>
    /// <param name="process">Процесс, который требуется завершить.</param>
    /// <returns>Типизированный результат завершения с признаком доказанного выхода.</returns>
    private static ProcessTerminationResult TryTerminate(Process process)
    {
        try
        {
            return ActiveProcessTracker.TerminateProcess(process, TimeSpan.FromSeconds(5));
        }
        catch (Exception)
        {
            return new ProcessTerminationResult("proc-unknown", 0, true, false, true, false, null, null);
        }
    }

    /// <summary>
    /// Завершает оба процесса конвейера AAC с доказанным выходом, дожидается ридеров
    /// конвейера и только после этого снимает процессы с учёта в трекере.
    /// </summary>
    /// <param name="ffmpegProc">Процесс декодера.</param>
    /// <param name="qaacProc">Процесс кодировщика.</param>
    /// <param name="pipeTask">Задача перекачки данных между процессами.</param>
    /// <param name="ffmpegErrorTask">Задача чтения ошибок декодера.</param>
    /// <param name="qaacErrorTask">Задача чтения ошибок кодировщика.</param>
    /// <returns>Признак доказанного выхода обоих процессов.</returns>
    private static async Task<bool> TerminatePipelineAsync(
        Process ffmpegProc,
        Process qaacProc,
        Task pipeTask,
        Task ffmpegErrorTask,
        Task qaacErrorTask)
    {
        ProcessTerminationResult ffmpegTermination = TryTerminate(ffmpegProc);
        ProcessTerminationResult qaacTermination = TryTerminate(qaacProc);
        await WaitForPipelineReadersAsync(pipeTask, ffmpegErrorTask, qaacErrorTask).ConfigureAwait(false);
        ActiveProcessTracker.Unregister(ffmpegProc);
        ActiveProcessTracker.Unregister(qaacProc);
        return ffmpegTermination.Verified && qaacTermination.Verified;
    }

    /// <summary>
    /// Дожидается завершения ридеров конвейера с ограничением по времени,
    /// чтобы отмена не зависала на незакрытых потоках.
    /// </summary>
    private static async Task WaitForPipelineReadersAsync(Task pipeTask, Task ffmpegErrorTask, Task qaacErrorTask)
    {
        try
        {
            await Task.WhenAll(pipeTask, ffmpegErrorTask, qaacErrorTask)
                .WaitAsync(TimeSpan.FromSeconds(5))
                .ConfigureAwait(false);
        }
        catch (Exception)
        {
        }
    }

    private void DeletePartialOutput(
        string outputPath,
        string outputName,
        ProcessExecutionContext executionContext,
        string pipelineId)
    {
        if (!File.Exists(outputPath))
        {
            return;
        }

        try
        {
            File.Delete(outputPath);
            _logService.Write(
                ProcessEventIds.ArtifactMissing,
                LogLevel.Debug,
                LogStatus.Succeeded,
                $"Неполный выходной файл конвейера AAC удалён: '{outputName}'",
                source: SourceName,
                context: executionContext.ToLogContext(),
                properties: LogProps
                    .Create("OutputName", LogProps.FileName(outputName))
                    .With("CleanupState", "Removed"));
        }
        catch (Exception ex)
        {
            _logService.Write(
                ProcessEventIds.ArtifactMissing,
                LogLevel.Warning,
                LogStatus.PartiallySucceeded,
                $"Не удалось удалить неполный выходной файл '{outputName}' конвейера AAC",
                ex,
                "QaacRunner",
                executionContext.ToLogContext(),
                new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["ProcessId"] = pipelineId,
                    ["Stage"] = "artifact_cleanup",
                    ["ErrorCode"] = ProcessResult.ErrorArtifactMissing
                });
        }
    }

    /// <summary>
    /// Настраивает PATH для Apple Application Support в окружении процесса QAAC.
    /// </summary>
    private void SetupQaacEnvironment(ProcessStartInfo qaacStartInfo, string tempDir)
    {
        string pathKey = "PATH";
        string currentPath = string.Empty;

        foreach (var key in qaacStartInfo.Environment.Keys)
        {
            if (key.Equals("PATH", StringComparison.OrdinalIgnoreCase))
            {
                pathKey = key;
                currentPath = qaacStartInfo.Environment[key] ?? string.Empty;
                break;
            }
        }

        if (string.IsNullOrEmpty(currentPath))
        {
            currentPath = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        }

        string newPath = tempDir + Path.PathSeparator + currentPath;
        qaacStartInfo.Environment[pathKey] = newPath;
    }

    /// <summary>
    /// Безопасно удаляет временное изолированное окружение QAAC.
    /// Кэшированное окружение не удаляется, так как переиспользуется между запусками.
    /// </summary>
    private void CleanupTempDir(string tempDir, ProcessExecutionContext executionContext)
    {
        if (string.Equals(tempDir, _cachedTempDir, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        // Удаляем только созданные нами временные папки внутри системного Temp.
        // При отказе создания окружения tempDir может указывать на установленную
        // папку QAAC — её удаление снесло бы qaac64.exe и библиотеки Apple.
        string tempRoot = Path.GetTempPath();
        string normalizedRoot = tempRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string normalizedDir = tempDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        if (!normalizedDir.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase) ||
            !Path.GetFileName(normalizedDir).StartsWith("KTools_Qaac_", StringComparison.OrdinalIgnoreCase))
        {
            _logService.Write(
                "qaac.cleanup.skipped",
                LogLevel.Debug,
                LogStatus.Skipped,
                "Удаление временной папки окружения AAC пропущено: это не созданное приложением окружение",
                source: SourceName,
                context: executionContext.ToLogContext(),
                properties: LogProps
                    .Create("FileName", LogProps.FileName(tempDir))
                    .With("CleanupState", "Skipped"));
            return;
        }

        try
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, true);
            }
        }
        catch (Exception ex)
        {
            _logService.Write(
                "qaac.cleanup_failed",
                LogLevel.Warning,
                LogStatus.PartiallySucceeded,
                "Не удалось удалить временную папку изолированного окружения AAC",
                ex,
                "QaacRunner",
                executionContext.ToLogContext(),
                new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["Stage"] = "cleanup",
                    ["CleanupState"] = "failed"
                });
        }
    }
}
