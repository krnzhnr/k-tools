// -*- coding: utf-8 -*-
using System.Diagnostics;
using System.Globalization;

using KTools_App.Core;
using KTools_App.Diagnostics;
using KTools_App.Models;
using KTools_App.Services.Contracts;

namespace KTools_App.Infrastructure;

/// <summary>
/// Общий путь исполнения внешних консольных утилит: проверка бинарника, запуск процесса,
/// чтение stdout/stderr, ожидание с таймаутом и отменой, учёт в трекере процессов,
/// принудительное завершение и классификация результата. Различия раннеров вынесены
/// в переопределяемые точки обвязки.
/// </summary>
public abstract class ProcessRunnerBase
{
    private const int KillWaitMilliseconds = 5000;
    private const int PollIntervalMilliseconds = 100;

    protected ILogService Log { get; }

    protected ProcessRunnerBase(ILogService logService)
    {
        Log = logService ?? throw new ArgumentNullException(nameof(logService));
    }

    /// <summary>
    /// Запрос на однократный запуск внешней утилиты.
    /// </summary>
    protected sealed class ProcessRunRequest
    {
        public required string BinaryPath { get; init; }

        public required string Tool { get; init; }

        public required ProcessExecutionContext ExecutionContext { get; init; }

        public required string CommandLine { get; init; }

        public string? Arguments { get; init; }

        public IReadOnlyList<string>? ArgumentList { get; init; }

        public string? WorkingDir { get; init; }

        public string? ExpectedArtifact { get; init; }

        public int MaxSuccessExitCode { get; init; }

        public Func<bool>? VerifyPostcondition { get; init; }

        public TimeSpan? Timeout { get; init; }

        public CancellationToken CancellationToken { get; init; }

        public Action<string>? OnOutputLine { get; init; }

        public Action<string>? OnErrorLine { get; init; }

        public Func<bool>? IsCancellationRequested { get; init; }

        public bool EmitOutputSamples { get; init; }

        public Action<string, string, ProcessExecutionContext, string, LogContext>? OnOutputSample { get; init; }
    }

    /// <summary>
    /// Единственный путь исполнения процесса для всех раннеров.
    /// </summary>
    protected async Task<ProcessResult> ExecuteProcessAsync(ProcessRunRequest request)
    {
        ProcessExecutionContext executionContext = request.ExecutionContext;
        string tool = request.Tool;
        string processId = ProcessExecutionContext.CreateProcessId();
        string workingDirLabel = ProcessExecutionContext.LabelDirectory(request.WorkingDir);
        int argumentCount = request.ArgumentList?.Count ?? ProcessExecutionContext.CountArguments(request.Arguments);

        if (string.IsNullOrWhiteSpace(request.BinaryPath) || !File.Exists(request.BinaryPath))
        {
            ProcessResult missing = ProcessResult.NotStarted(
                executionContext,
                ProcessResult.ErrorBinaryMissing,
                $"Отсутствует исполняемый файл внешней утилиты '{tool}'",
                processId: processId);
            WriteStartFailedEvent(
                missing,
                executionContext,
                exception: null,
                commandLine: null,
                argumentCount: 0,
                workingDirLabel,
                includeOutputTail: false);
            return missing;
        }

        ValidateTimeout(request.Timeout);

        ProcessStartInfo startInfo = CreateStartInfo(request);
        using var process = new Process { StartInfo = startInfo };
        ProcessOutputBuffer stdoutBuffer = new() { Stream = "stdout" };
        ProcessOutputBuffer stderrBuffer = new() { Stream = "stderr" };
        ProcessOutputRateLimiter limiter = new();
        var stopwatch = Stopwatch.StartNew();

        try
        {
            process.Start();
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            ProcessResult startFailure = ProcessResult.Failed(
                executionContext,
                ProcessResult.ErrorStartFailed,
                $"Не удалось запустить внешний процесс '{tool}'",
                processId,
                pid: null,
                exitCode: null,
                durationMs: stopwatch.Elapsed.TotalMilliseconds,
                exception: ex);
            WriteStartFailedEvent(
                startFailure,
                executionContext,
                ex,
                request.CommandLine,
                argumentCount,
                workingDirLabel,
                includeOutputTail: true);
            return startFailure;
        }

        int osPid = RegisterStartedProcess(process);
        LogContext? logContext = request.OnOutputSample is null
            ? null
            : executionContext.ToLogContext().WithProcess(processId);

        WriteLaunchEvent(
            tool,
            executionContext,
            processId,
            osPid,
            request.CommandLine,
            argumentCount,
            workingDirLabel);

        bool cancelled = false;
        using CancellationPoller? poller = request.IsCancellationRequested is null
            ? null
            : new CancellationPoller(request.IsCancellationRequested, () =>
            {
                if (!SafeHasExited(process))
                {
                    cancelled = true;
                }
            });
        poller?.Start();

        try
        {
            // CA2025: задачи чтения потоков завершаются (Task.WhenAll с Swallow) до удаления
            // Process в finally; анализатор не прослеживает это через PumpAsync.
#pragma warning disable CA2025
            Task stdoutTask = PumpAsync(
                process.StandardOutput,
                "stdout",
                stdoutBuffer,
                request.OnOutputLine,
                limiter,
                request.EmitOutputSamples,
                executionContext,
                processId,
                logContext,
                request.IsCancellationRequested,
                () => cancelled = true,
                request.OnOutputSample);
            Task stderrTask = PumpAsync(
                process.StandardError,
                "stderr",
                stderrBuffer,
                request.OnErrorLine,
                limiter,
                request.EmitOutputSamples,
                executionContext,
                processId,
                logContext,
                request.IsCancellationRequested,
                () => cancelled = true,
                request.OnOutputSample);
#pragma warning restore CA2025

            bool timedOut = false;
            try
            {
                if (request.Timeout is null)
                {
                    await process.WaitForExitAsync(request.CancellationToken).ConfigureAwait(false);
                }
                else
                {
                    timedOut = await WaitForExitWithTimeoutAsync(process, request.Timeout.Value, request.CancellationToken).ConfigureAwait(false);
                    if (timedOut)
                    {
                        cancelled = true;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                cancelled = true;
            }

            if (cancelled)
            {
                bool alreadyExited = SafeHasExited(process);
                ProcessTerminationResult? termination = alreadyExited && SkipTerminateWhenAlreadyExited
                    ? null
                    : ActiveProcessTracker.TerminateProcess(process, TimeSpan.FromMilliseconds(KillWaitMilliseconds));
                int? terminatedExit = termination?.ExitCode ?? SafeExitCode(process);
                int terminatedPid = termination is not null && termination.Pid > 0 ? termination.Pid : osPid;
                bool verified = alreadyExited || (termination is not null && termination.Verified);
                if (AwaitPumpsOnCancellation)
                {
                    await Task.WhenAll(Swallow(stdoutTask), Swallow(stderrTask)).ConfigureAwait(false);
                }

                stopwatch.Stop();
                double cancelDurationMs = stopwatch.Elapsed.TotalMilliseconds;
                ProcessResult cancelResult = BuildCancellationResult(
                    executionContext,
                    processId,
                    timedOut,
                    verified,
                    terminatedPid,
                    terminatedExit,
                    request.ExpectedArtifact,
                    cancelDurationMs,
                    stderrBuffer,
                    stdoutBuffer);
                WriteCancellationEvent(
                    timedOut,
                    verified,
                    cancelResult,
                    executionContext,
                    request.CommandLine,
                    argumentCount,
                    workingDirLabel,
                    limiter);
                return cancelResult;
            }

            await Task.WhenAll(Swallow(stdoutTask), Swallow(stderrTask)).ConfigureAwait(false);
        }
        finally
        {
            ActiveProcessTracker.Unregister(process);
        }

        stopwatch.Stop();
        int? exitCode = SafeExitCode(process);
        double durationMs = stopwatch.Elapsed.TotalMilliseconds;
        string tail = stderrBuffer.BuildTail();
        string combinedTail = tail.Length > 0 ? tail : stdoutBuffer.BuildTail();
        bool truncated = stdoutBuffer.Truncated || stderrBuffer.Truncated;
        int warnings = ProcessOutputPolicy.CountWarnings(stderrBuffer.Snapshot());
        int errorLines = ProcessOutputPolicy.CountErrors(stderrBuffer.Snapshot());
        bool? outputExists = string.IsNullOrWhiteSpace(request.ExpectedArtifact)
            ? null
            : FileExistsNonEmpty(request.ExpectedArtifact);
        ProcessOutputMetrics metrics = CombineOutputMetrics(stdoutBuffer, stderrBuffer);

        ProcessResult outcome = BuildOutcome(
            executionContext,
            tool,
            processId,
            osPid,
            exitCode,
            request.MaxSuccessExitCode,
            outputExists,
            request.VerifyPostcondition,
            durationMs,
            combinedTail,
            truncated,
            warnings,
            errorLines);
        outcome = outcome with { OutputMetrics = metrics };

        WriteExitEvent(
            outcome,
            osPid,
            exitCode,
            executionContext,
            request.CommandLine,
            argumentCount,
            workingDirLabel,
            limiter);
        return outcome;
    }

    /// <summary>
    /// Проверяет, что лимит времени выполнения положителен.
    /// </summary>
    protected static void ValidateTimeout(TimeSpan? timeout)
    {
        // Невалидный лимит отклоняется сразу: ждать ноль секунд или вечность по ошибке нельзя.
        if (timeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout), "Лимит времени выполнения должен быть положительным");
        }
    }

    /// <summary>
    /// Применяет ожидаемый артефакт к контексту выполнения.
    /// </summary>
    protected static ProcessExecutionContext ApplyExpectedArtifact(ProcessExecutionContext context, string? expectedArtifact)
    {
        return string.IsNullOrWhiteSpace(expectedArtifact)
            ? context
            : context.WithExpectedArtifact(expectedArtifact);
    }

    /// <summary>
    /// Собирает отображаемую командную строку из пути и строки аргументов.
    /// </summary>
    protected static string FormatCommandLine(string binaryPath, string arguments)
    {
        return $"\"{binaryPath}\" {arguments}";
    }

    /// <summary>
    /// Регистрирует запущенный процесс в трекере активных процессов.
    /// </summary>
    protected virtual int RegisterStartedProcess(Process process)
    {
        ActiveProcessTracker.Register(process);
        return SafePid(process);
    }

    /// <summary>
    /// Признак того, что уже завершившийся процесс не передаётся в принудительное завершение.
    /// </summary>
    protected virtual bool SkipTerminateWhenAlreadyExited => false;

    /// <summary>
    /// Признак необходимости дождаться чтения потоков до сборки результата отмены.
    /// </summary>
    protected virtual bool AwaitPumpsOnCancellation => false;

    /// <summary>
    /// Признак учёта stdout в диагностике отмены (усечение и счётчики буферов).
    /// </summary>
    protected virtual bool IncludeStdoutInCancellationDiagnostics => false;

    /// <summary>
    /// Объединяет счётчики буферов вывода в метрики результата.
    /// </summary>
    protected virtual ProcessOutputMetrics CombineOutputMetrics(
        ProcessOutputBuffer stdoutBuffer,
        ProcessOutputBuffer stderrBuffer)
    {
        return ProcessOutputMetrics.Combine(stdoutBuffer.Metrics(), stderrBuffer.Metrics());
    }

    /// <summary>
    /// Записывает событие сбоя запуска (отсутствие бинарника или отказ старта).
    /// </summary>
    protected abstract void WriteStartFailedEvent(
        ProcessResult result,
        ProcessExecutionContext executionContext,
        Exception? exception,
        string? commandLine,
        int argumentCount,
        string workingDirLabel,
        bool includeOutputTail);

    /// <summary>
    /// Записывает событие запуска внешнего процесса.
    /// </summary>
    protected abstract void WriteLaunchEvent(
        string tool,
        ProcessExecutionContext executionContext,
        string processId,
        int osPid,
        string commandLine,
        int argumentCount,
        string workingDirLabel);

    /// <summary>
    /// Записывает событие остановки процесса (отмена, таймаут, неподтверждённое завершение).
    /// </summary>
    protected abstract void WriteCancellationEvent(
        bool timedOut,
        bool verified,
        ProcessResult cancelResult,
        ProcessExecutionContext executionContext,
        string commandLine,
        int argumentCount,
        string workingDirLabel,
        ProcessOutputRateLimiter limiter);

    /// <summary>
    /// Записывает событие завершения процесса.
    /// </summary>
    protected abstract void WriteExitEvent(
        ProcessResult outcome,
        int osPid,
        int? exitCode,
        ProcessExecutionContext executionContext,
        string commandLine,
        int argumentCount,
        string workingDirLabel,
        ProcessOutputRateLimiter limiter);

    /// <summary>
    /// Текст ошибки неподтверждённого пост-условия для конкретного раннера.
    /// </summary>
    protected abstract string GetPostconditionFailureMessage(string tool);

    private static ProcessStartInfo CreateStartInfo(ProcessRunRequest request)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = request.BinaryPath,
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = ProcessOutputPolicy.ResolveEncoding(),
            StandardErrorEncoding = ProcessOutputPolicy.ResolveEncoding(),
            WorkingDirectory = request.WorkingDir ?? Path.GetDirectoryName(request.BinaryPath) ?? AppContext.BaseDirectory
        };

        if (request.ArgumentList is not null)
        {
            foreach (string argument in request.ArgumentList)
            {
                startInfo.ArgumentList.Add(argument);
            }
        }
        else
        {
            startInfo.Arguments = request.Arguments ?? string.Empty;
        }

        return startInfo;
    }

    private static async Task PumpAsync(
        StreamReader reader,
        string stream,
        ProcessOutputBuffer buffer,
        Action<string>? lineSink,
        ProcessOutputRateLimiter limiter,
        bool emitSamples,
        ProcessExecutionContext context,
        string processId,
        LogContext? logContext,
        Func<bool>? isCancellationRequested,
        Action markCancelled,
        Action<string, string, ProcessExecutionContext, string, LogContext>? onOutputSample)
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
                            Emit(accumulator.ToString());
                        }

                        continue;
                    }

                    if (accumulator.Length < ProcessOutputPolicy.MaxRawLineLength)
                    {
                        accumulator.Append(raw);
                    }
                }
            }

            if (accumulator.Length > 0)
            {
                Emit(accumulator.ToString());
            }
        }
        catch (Exception)
        {
        }

        void Emit(string rawLine)
        {
            accumulator.Clear();

            // Строка парсерам передаётся в исходном виде: mkvmerge --identify и
            // другие потребители собирают из строк JSON либо разбирают значения,
            // и любое нормализование (склейка пробелов, обрезка по длине) ломает
            // разбор. Нормализованный вид используется только для буфера и лога.
            try
            {
                lineSink?.Invoke(rawLine);
            }
            catch (Exception)
            {
            }

            if (isCancellationRequested is not null && isCancellationRequested())
            {
                markCancelled();
            }

            string line = ProcessOutputPolicy.NormalizeLine(rawLine);
            if (line.Length == 0)
            {
                return;
            }

            buffer.Append(line);

            if (emitSamples && limiter.TryAcquire())
            {
                onOutputSample?.Invoke(stream, line, context, processId, logContext!);
            }
        }
    }

    /// <summary>
    /// Ожидает выхода процесса с ограничением по времени.
    /// Возвращает true, если сработал лимит; отмена через токен пробрасывается исключением.
    /// </summary>
    private static async Task<bool> WaitForExitWithTimeoutAsync(Process process, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var timeoutSource = new CancellationTokenSource(timeout);
        using var linkedSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutSource.Token);
        try
        {
            await process.WaitForExitAsync(linkedSource.Token).ConfigureAwait(false);
            return false;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return true;
        }
    }

    private ProcessResult BuildCancellationResult(
        ProcessExecutionContext executionContext,
        string processId,
        bool timedOut,
        bool verified,
        int terminatedPid,
        int? terminatedExit,
        string? expectedArtifact,
        double durationMs,
        ProcessOutputBuffer stderrBuffer,
        ProcessOutputBuffer stdoutBuffer)
    {
        // Срыв лимита времени — отдельная причина остановки: процесс уже
        // доказанно завершён через TerminateProcess, отличается только диагноз.
        string cancelMessage = timedOut
            ? ProcessResult.MessageTimeoutExceeded
            : verified ? ProcessResult.MessageCancelled : ProcessResult.MessageUnverifiedTermination;
        string cancelErrorCode = timedOut
            ? ProcessResult.ErrorTimeoutExceeded
            : verified ? ProcessResult.ErrorCancelled : ProcessResult.ErrorTerminationUnverified;
        bool? outputExists = string.IsNullOrWhiteSpace(expectedArtifact) ? null : FileExistsNonEmpty(expectedArtifact);
        bool outputTruncated = stderrBuffer.Truncated
            || (IncludeStdoutInCancellationDiagnostics && stdoutBuffer.Truncated);
        ProcessOutputMetrics outputMetrics = IncludeStdoutInCancellationDiagnostics
            ? ProcessOutputMetrics.Combine(stderrBuffer.Metrics(), stdoutBuffer.Metrics())
            : stderrBuffer.Metrics();

        return ProcessResult.Cancelled(
            executionContext,
            cancelMessage,
            processId,
            terminatedPid,
            terminatedExit,
            durationMs,
            outputExists,
            stderrBuffer.BuildTail(),
            outputTruncated,
            ProcessOutputPolicy.CountWarnings(stderrBuffer.Snapshot()),
            ProcessOutputPolicy.CountErrors(stderrBuffer.Snapshot()),
            terminationVerified: verified,
            errorCode: cancelErrorCode,
            cleanupState: verified
                ? (outputExists == false ? CleanupState.Partial : CleanupState.Completed)
                : CleanupState.Partial,
            outputMetrics: outputMetrics);
    }

    private ProcessResult BuildOutcome(
        ProcessExecutionContext executionContext,
        string tool,
        string processId,
        int osPid,
        int? exitCode,
        int maxSuccessExitCode,
        bool? outputExists,
        Func<bool>? verifyPostcondition,
        double durationMs,
        string combinedTail,
        bool truncated,
        int warnings,
        int errorLines)
    {
        if (!exitCode.HasValue || exitCode.Value > Math.Max(0, maxSuccessExitCode))
        {
            return ProcessResult.Failed(
                executionContext,
                ProcessResult.ErrorNonZeroExit,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Внешний процесс '{tool}' завершился с кодом возврата {(exitCode.HasValue ? exitCode.Value.ToString(CultureInfo.InvariantCulture) : "неизвестным")}"),
                processId,
                osPid,
                exitCode,
                durationMs,
                outputExists,
                combinedTail,
                truncated,
                warnings,
                errorLines);
        }

        if (outputExists == false)
        {
            return ProcessResult.Failed(
                executionContext,
                ProcessResult.ErrorArtifactMissing,
                ProcessResult.MessageArtifactMissing,
                processId,
                osPid,
                exitCode,
                durationMs,
                false,
                combinedTail,
                truncated,
                warnings,
                errorLines);
        }

        if (verifyPostcondition is not null && !verifyPostcondition())
        {
            return ProcessResult.Failed(
                executionContext,
                ProcessResult.ErrorParseInvalid,
                GetPostconditionFailureMessage(tool),
                processId,
                osPid,
                exitCode,
                durationMs,
                outputExists,
                combinedTail,
                truncated,
                warnings,
                errorLines);
        }

        if (exitCode.Value > 0 || warnings > 0)
        {
            return ProcessResult.PartiallySucceeded(
                executionContext,
                $"Внешний процесс '{tool}' завершён с предупреждениями",
                processId,
                osPid,
                exitCode,
                durationMs,
                outputExists,
                combinedTail,
                truncated,
                warnings,
                errorLines);
        }

        return ProcessResult.Succeeded(
            executionContext,
            processId,
            osPid,
            exitCode,
            durationMs,
            outputExists,
            combinedTail,
            truncated,
            warnings,
            errorLines);
    }

    private static async Task Swallow(Task task)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch (Exception)
        {
        }
    }

    protected static int SafePid(Process process)
    {
        try
        {
            return process.Id;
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

    private static bool SafeHasExited(Process process)
    {
        try
        {
            return process.HasExited;
        }
        catch (Exception)
        {
            return false;
        }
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

    private sealed class CancellationPoller : IDisposable
    {
        private readonly Func<bool>? _isCancellationRequested;
        private readonly Action _onCancelled;
        private readonly CancellationTokenSource _stop = new();
        private Task? _loop;

        public CancellationPoller(Func<bool>? isCancellationRequested, Action onCancelled)
        {
            _isCancellationRequested = isCancellationRequested;
            _onCancelled = onCancelled;
        }

        public void Start()
        {
            if (_isCancellationRequested is null)
            {
                return;
            }

            _loop = Task.Run(async () =>
            {
                try
                {
                    while (!_stop.IsCancellationRequested)
                    {
                        bool requested;
                        try
                        {
                            requested = _isCancellationRequested();
                        }
                        catch (Exception)
                        {
                            return;
                        }

                        if (requested)
                        {
                            try
                            {
                                _onCancelled();
                            }
                            catch (Exception)
                            {
                            }

                            return;
                        }

                        await Task.Delay(PollIntervalMilliseconds, _stop.Token).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception)
                {
                }
            });
        }

        public void Dispose()
        {
            try
            {
                _stop.Cancel();
                _stop.Dispose();
            }
            catch (Exception)
            {
            }

            _ = _loop;
        }
    }
}
