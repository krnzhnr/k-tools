// -*- coding: utf-8 -*-
using KTools_App.Core;
using KTools_App.Diagnostics;
using KTools_App.Services.Contracts;

namespace KTools_App.Infrastructure;

/// <summary>
/// Абстрактный базовый класс для безопасного асинхронного запуска дочерних консольных утилит.
/// </summary>
public abstract class AbstractProcessRunner : ProcessRunnerBase
{
    protected IPathManager PathManager { get; }

    /// <summary>
    /// Инициализирует новый экземпляр AbstractProcessRunner.
    /// </summary>
    /// <param name="logService">Сервис логирования.</param>
    /// <param name="pathManager">Менеджер путей.</param>
    protected AbstractProcessRunner(ILogService logService, IPathManager pathManager)
        : base(logService)
    {
        PathManager = pathManager ?? throw new ArgumentNullException(nameof(pathManager));
    }

    /// <summary>
    /// </summary>
    /// <param name="binaryName">Имя бинарного файла без расширения (например, "ffmpeg").</param>
    /// <param name="onOutputLine">Делегат для построчного перехвата стандартного вывода (stdout).</param>
    /// <param name="onErrorLine">Делегат для построчного перехвата вывода ошибок (stderr).</param>
    /// <param name="cancellationToken">Токен отмены для принудительного прерывания задачи.</param>
    protected async Task<ProcessResult> RunProcessAsync(
        string binaryName,
        string arguments,
        Action<string>? onOutputLine = null,
        Action<string>? onErrorLine = null,
        CancellationToken cancellationToken = default,
        string? workingDir = null,
        ProcessExecutionContext? context = null,
        string? expectedArtifact = null,
        int maxSuccessExitCode = 0,
        Func<bool>? verifyParseResult = null,
        string? explicitBinaryPath = null,
        bool emitOutputSamples = false,
        TimeSpan? timeout = null)
    {
        // Невалидный лимит отклоняется сразу: ждать ноль секунд или вечность по ошибке нельзя.
        ValidateTimeout(timeout);

        string tool = ProcessExecutionContext.NormalizeToolName(binaryName);
        ProcessExecutionContext baseContext = context ?? ProcessExecutionContext.Create(tool);
        ProcessExecutionContext executionContext = ApplyExpectedArtifact(baseContext, expectedArtifact);
        string binaryPath = string.IsNullOrWhiteSpace(explicitBinaryPath)
            ? PathManager.GetBinaryPath(binaryName)
            : explicitBinaryPath!;

        Action<string, string, ProcessExecutionContext, string, LogContext>? outputSampleSink = null;
        if (emitOutputSamples)
        {
            outputSampleSink = (stream, line, sampleContext, processId, logContext) =>
            {
                try
                {
                    Log.Write(
                        ProcessEventIds.OutputSampled,
                        LogLevel.Debug,
                        LogStatus.Running,
                        line,
                        source: stream,
                        context: logContext,
                        properties: new Dictionary<string, object?>(StringComparer.Ordinal)
                        {
                            ["ProcessId"] = processId,
                            ["Tool"] = sampleContext.Tool,
                            ["Stage"] = stream
                        });
                }
                catch (Exception)
                {
                }
            };
        }

        return await ExecuteProcessAsync(new ProcessRunRequest
        {
            BinaryPath = binaryPath,
            Arguments = arguments,
            ArgumentList = null,
            Tool = tool,
            ExecutionContext = executionContext,
            CommandLine = FormatCommandLine(binaryPath, arguments),
            WorkingDir = workingDir,
            ExpectedArtifact = expectedArtifact,
            MaxSuccessExitCode = maxSuccessExitCode,
            VerifyPostcondition = verifyParseResult,
            Timeout = timeout,
            CancellationToken = cancellationToken,
            OnOutputLine = onOutputLine,
            OnErrorLine = onErrorLine,
            EmitOutputSamples = emitOutputSamples,
            OnOutputSample = outputSampleSink
        }).ConfigureAwait(false);
    }

    /// <inheritdoc />
    protected override void WriteStartFailedEvent(
        ProcessResult result,
        ProcessExecutionContext executionContext,
        Exception? exception,
        string? commandLine,
        int argumentCount,
        string workingDirLabel,
        bool includeOutputTail)
    {
        WriteProcessEvent(
            ProcessEventIds.StartFailed,
            LogLevel.Error,
            LogStatus.Failed,
            result.Message,
            executionContext,
            result,
            exception: exception,
            includeOutputTail: includeOutputTail,
            extraProperties: BuildLaunchProperties(commandLine, argumentCount, workingDirLabel));
    }

    /// <inheritdoc />
    protected override void WriteLaunchEvent(
        string tool,
        ProcessExecutionContext executionContext,
        string processId,
        int osPid,
        string commandLine,
        int argumentCount,
        string workingDirLabel)
    {
        WriteProcessEvent(
            osPid > 0 ? ProcessEventIds.Started : ProcessEventIds.Launched,
            LogLevel.Info,
            LogStatus.Running,
            $"Запущен внешний процесс '{tool}'",
            executionContext,
            result: null,
            processId: processId,
            pid: osPid,
            extraProperties: BuildLaunchProperties(commandLine, argumentCount, workingDirLabel));
    }

    /// <inheritdoc />
    protected override void WriteCancellationEvent(
        bool timedOut,
        bool verified,
        ProcessResult cancelResult,
        ProcessExecutionContext executionContext,
        string commandLine,
        int argumentCount,
        string workingDirLabel,
        ProcessOutputRateLimiter limiter)
    {
        WriteProcessEvent(
            timedOut
                ? ProcessEventIds.TimeoutExceeded
                : verified ? ProcessEventIds.Cancelled : ProcessEventIds.TerminationUnverified,
            timedOut || !verified ? LogLevel.Warning : LogLevel.Info,
            cancelResult.Status,
            cancelResult.Message,
            executionContext,
            cancelResult,
            includeOutputTail: true,
            extraProperties: BuildExitProperties(commandLine, argumentCount, workingDirLabel, limiter, exitCodeKnown: true));
    }

    /// <inheritdoc />
    protected override void WriteExitEvent(
        ProcessResult outcome,
        int osPid,
        int? exitCode,
        ProcessExecutionContext executionContext,
        string commandLine,
        int argumentCount,
        string workingDirLabel,
        ProcessOutputRateLimiter limiter)
    {
        WriteProcessEvent(
            osPid > 0 && outcome.ExitCode.HasValue ? ProcessEventIds.Exit : ProcessEventIds.Completed,
            ResolveExitLevel(outcome),
            outcome.Status,
            outcome.Message,
            executionContext,
            outcome,
            exception: null,
            includeOutputTail: true,
            extraProperties: BuildExitProperties(
                commandLine,
                argumentCount,
                workingDirLabel,
                limiter,
                osPid > 0 && outcome.ExitCode.HasValue));
    }

    /// <inheritdoc />
    protected override string GetPostconditionFailureMessage(string tool)
    {
        return $"Внешний процесс '{tool}' завершился без кода ошибки, но результат разбора непригоден";
    }

    private static LogLevel ResolveExitLevel(ProcessResult result) => result.Status switch
    {
        LogStatus.Succeeded => LogLevel.Info,
        LogStatus.PartiallySucceeded => LogLevel.Warning,
        LogStatus.Cancelled => LogLevel.Info,
        _ => LogLevel.Error
    };

    private static Dictionary<string, object?> BuildLaunchProperties(
        string? commandLine,
        int argumentCount,
        string workingDirLabel)
    {
        var properties = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["ArgumentCount"] = argumentCount,
            ["WorkingDirLabel"] = workingDirLabel
        };

        if (!string.IsNullOrEmpty(commandLine))
        {
            properties["CommandLine"] = commandLine;
        }

        return properties;
    }

    /// <summary>
    /// Свойства терминального события. При недоступном коде возврата событие уходит
    /// под идентификатором <c>process.completed</c> (код возврата не выдумывается), но
    /// получает явный маркер недоступности, чтобы потеря кода не выглядела как нулевой код.
    /// </summary>
    private static Dictionary<string, object?> BuildExitProperties(
        string? commandLine,
        int argumentCount,
        string workingDirLabel,
        ProcessOutputRateLimiter limiter,
        bool exitCodeKnown)
    {
        Dictionary<string, object?> properties = BuildLaunchProperties(commandLine, argumentCount, workingDirLabel);
        if (!exitCodeKnown)
        {
            properties["ExitCode"] = "unavailable";
        }

        long suppressed = limiter.SuppressedCount;
        if (suppressed > 0)
        {
            properties["SuppressedCount"] = suppressed;
        }

        return properties;
    }

    private void WriteProcessEvent(
        string eventId,
        LogLevel level,
        LogStatus status,
        string message,
        ProcessExecutionContext context,
        ProcessResult? result,
        string? processId = null,
        int? pid = null,
        Exception? exception = null,
        bool includeOutputTail = true,
        IReadOnlyDictionary<string, object?>? extraProperties = null)
    {
        try
        {
            Dictionary<string, object?> properties = result is null
                ? context.ToLogProperties()
                : result.ToLogProperties(includeOutputTail);

            if (result is null)
            {
                if (!string.IsNullOrEmpty(processId))
                {
                    properties["ProcessId"] = processId;
                }

                if (pid is > 0)
                {
                    properties["Pid"] = pid.Value;
                }
            }

            if (extraProperties is not null)
            {
                foreach (KeyValuePair<string, object?> pair in extraProperties)
                {
                    properties[pair.Key] = pair.Value;
                }
            }

            ExceptionInfo? exceptionInfo = null;
            if (exception is not null)
            {
                try
                {
                    exceptionInfo = ExceptionInfo.FromException(exception);
                }
                catch (Exception)
                {
                    exceptionInfo = null;
                }
            }

            Log.Write(new LogEvent
            {
                EventId = eventId,
                Level = level,
                Status = status,
                Source = context.Tool,
                Message = message,
                OperationId = context.OperationId,
                ItemId = context.ItemId,
                ProcessId = result?.ProcessId ?? processId,
                Pid = result?.Pid ?? (pid is > 0 ? pid : null),
                Attempt = context.Attempt,
                Tool = context.Tool,
                ToolVersion = context.ToolVersion,
                ExitCode = result?.ExitCode,
                DurationMs = result is { DurationMs: > 0 } ? result.DurationMs : null,
                ErrorCode = result?.ErrorCode,
                Properties = properties,
                Exception = exceptionInfo
            });
        }
        catch (Exception)
        {
        }
    }
}
