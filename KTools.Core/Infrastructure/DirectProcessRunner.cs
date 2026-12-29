// -*- coding: utf-8 -*-
using System.Diagnostics;
using System.Text;

using KTools_App.Core;
using KTools_App.Diagnostics;
using KTools_App.Services.Contracts;

namespace KTools_App.Infrastructure;

public sealed class DirectProcessRunner : ProcessRunnerBase
{
    public DirectProcessRunner(ILogService logService)
        : base(logService)
    {
    }

    public async Task<ProcessResult> RunAsync(
        string binaryPath,
        string tool,
        string arguments,
        ProcessExecutionContext context,
        Action<string>? onOutputLine = null,
        Action<string>? onErrorLine = null,
        Func<bool>? isCancellationRequested = null,
        CancellationToken cancellationToken = default,
        string? workingDir = null,
        string? expectedArtifact = null,
        int maxSuccessExitCode = 0,
        Func<bool>? verifyPostcondition = null,
        TimeSpan? timeout = null)
    {
        ProcessExecutionContext executionContext = ApplyExpectedArtifact(context, expectedArtifact);

        return await ExecuteProcessAsync(new ProcessRunRequest
        {
            BinaryPath = binaryPath,
            Tool = tool,
            Arguments = arguments,
            ArgumentList = null,
            ExecutionContext = executionContext,
            CommandLine = FormatCommandLine(binaryPath, arguments),
            WorkingDir = workingDir,
            ExpectedArtifact = expectedArtifact,
            MaxSuccessExitCode = maxSuccessExitCode,
            VerifyPostcondition = verifyPostcondition,
            Timeout = timeout,
            CancellationToken = cancellationToken,
            OnOutputLine = onOutputLine,
            OnErrorLine = onErrorLine,
            IsCancellationRequested = isCancellationRequested
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// Запускает внешний процесс со списком аргументов через <c>ProcessStartInfo.ArgumentList</c>.
    /// Каждый элемент списка передаётся процессу ровно одним аргументом без разбора кавычек,
    /// поэтому враждебные значения (ссылки, коды субтитров) не могут добавить произвольные флаги.
    /// </summary>
    public async Task<ProcessResult> RunAsync(
        string binaryPath,
        string tool,
        IReadOnlyList<string> argumentList,
        ProcessExecutionContext context,
        Action<string>? onOutputLine = null,
        Action<string>? onErrorLine = null,
        Func<bool>? isCancellationRequested = null,
        CancellationToken cancellationToken = default,
        string? workingDir = null,
        string? expectedArtifact = null,
        int maxSuccessExitCode = 0,
        Func<bool>? verifyPostcondition = null,
        TimeSpan? timeout = null)
    {
        // Проверка аргументов выполняется в начале: пустой список недопустим.
        ArgumentNullException.ThrowIfNull(argumentList);

        ProcessExecutionContext executionContext = ApplyExpectedArtifact(context, expectedArtifact);

        return await ExecuteProcessAsync(new ProcessRunRequest
        {
            BinaryPath = binaryPath,
            Tool = tool,
            Arguments = null,
            ArgumentList = argumentList,
            ExecutionContext = executionContext,
            CommandLine = $"\"{binaryPath}\" {BuildCommandLine(argumentList)}",
            WorkingDir = workingDir,
            ExpectedArtifact = expectedArtifact,
            MaxSuccessExitCode = maxSuccessExitCode,
            VerifyPostcondition = verifyPostcondition,
            Timeout = timeout,
            CancellationToken = cancellationToken,
            OnOutputLine = onOutputLine,
            OnErrorLine = onErrorLine,
            IsCancellationRequested = isCancellationRequested
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// Экранирует одиночный аргумент по правилам <c>CommandLineToArgvW</c>:
    /// значение в кавычках с удвоением обратных слешей перед кавычками.
    /// </summary>
    public static string EscapeArgument(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return "\"\"";
        }

        bool needQuotes = false;
        foreach (char character in value)
        {
            if (char.IsWhiteSpace(character) || character == '"')
            {
                needQuotes = true;
                break;
            }
        }

        if (!needQuotes)
        {
            return value;
        }

        var builder = new StringBuilder(value.Length + 2);
        builder.Append('"');
        int backslashes = 0;
        foreach (char character in value)
        {
            if (character == '\\')
            {
                backslashes++;
                continue;
            }

            if (character == '"')
            {
                builder.Append('\\', (backslashes * 2) + 1);
                builder.Append('"');
                backslashes = 0;
                continue;
            }

            if (backslashes > 0)
            {
                builder.Append('\\', backslashes);
                backslashes = 0;
            }

            builder.Append(character);
        }

        if (backslashes > 0)
        {
            builder.Append('\\', backslashes * 2);
        }

        builder.Append('"');
        return builder.ToString();
    }

    /// <summary>
    /// Собирает отображаемую командную строку из списка аргументов для журнала.
    /// </summary>
    public static string BuildCommandLine(IEnumerable<string>? arguments)
    {
        if (arguments is null)
        {
            return string.Empty;
        }

        var builder = new StringBuilder();
        foreach (string argument in arguments)
        {
            if (builder.Length > 0)
            {
                builder.Append(' ');
            }

            builder.Append(EscapeArgument(argument));
        }

        return builder.ToString();
    }

    /// <inheritdoc />
    protected override int RegisterStartedProcess(Process process)
    {
        // Привязка к заданию с KILL_ON_JOB_CLOSE идёт сразу после запуска:
        // ОС завершит дочерний процесс при гибели приложения даже без штатного завершения.
        // Отказ безопасен: кооперативное завершение через реестр продолжает работать.
        ActiveProcessTracker.TryAttachToJob(process);
        ActiveProcessTracker.Register(process);
        return SafePid(process);
    }

    /// <inheritdoc />
    protected override bool SkipTerminateWhenAlreadyExited => true;

    /// <inheritdoc />
    protected override bool AwaitPumpsOnCancellation => true;

    /// <inheritdoc />
    protected override bool IncludeStdoutInCancellationDiagnostics => true;

    /// <inheritdoc />
    protected override ProcessOutputMetrics CombineOutputMetrics(
        ProcessOutputBuffer stdoutBuffer,
        ProcessOutputBuffer stderrBuffer)
    {
        return ProcessOutputMetrics.Combine(stderrBuffer.Metrics(), stdoutBuffer.Metrics());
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
        WriteEvent(
            ProcessEventIds.StartFailed,
            LogLevel.Error,
            LogStatus.Failed,
            result.Message,
            executionContext,
            result,
            exception,
            includeOutputTail: includeOutputTail);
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
        WriteEvent(
            osPid > 0 ? ProcessEventIds.Started : ProcessEventIds.Launched,
            LogLevel.Info,
            LogStatus.Running,
            $"Запущен внешний процесс '{tool}'",
            executionContext,
            result: null,
            processId: processId,
            pid: osPid,
            properties: new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["CommandLine"] = commandLine,
                ["ArgumentCount"] = argumentCount,
                ["WorkingDirLabel"] = workingDirLabel
            });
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
        WriteEvent(
            timedOut
                ? ProcessEventIds.TimeoutExceeded
                : verified ? ProcessEventIds.Cancelled : ProcessEventIds.TerminationUnverified,
            timedOut || !verified ? LogLevel.Warning : LogLevel.Info,
            LogStatus.Cancelled,
            cancelResult.Message,
            executionContext,
            cancelResult,
            properties: new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["CommandLine"] = commandLine,
                ["ArgumentCount"] = argumentCount,
                ["WorkingDirLabel"] = workingDirLabel
            });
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
        bool exitCodeKnown = osPid > 0 && exitCode.HasValue;

        var exitProperties = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["CommandLine"] = commandLine,
            ["ArgumentCount"] = argumentCount,
            ["WorkingDirLabel"] = workingDirLabel
        };

        if (!exitCodeKnown)
        {
            exitProperties["ExitCode"] = "unavailable";
        }

        WriteEvent(
            exitCodeKnown ? ProcessEventIds.Exit : ProcessEventIds.Completed,
            outcome.Status switch
            {
                LogStatus.Succeeded => LogLevel.Info,
                LogStatus.PartiallySucceeded => LogLevel.Warning,
                _ => LogLevel.Error
            },
            outcome.Status,
            outcome.Message,
            executionContext,
            outcome,
            properties: exitProperties);
    }

    /// <inheritdoc />
    protected override string GetPostconditionFailureMessage(string tool)
    {
        return $"Внешний процесс '{tool}' завершился без кода ошибки, но результат операции не подтверждён";
    }

    private void WriteEvent(
        string eventId,
        LogLevel level,
        LogStatus status,
        string message,
        ProcessExecutionContext context,
        ProcessResult? result,
        Exception? exception = null,
        bool includeOutputTail = true,
        string? processId = null,
        int? pid = null,
        IReadOnlyDictionary<string, object?>? properties = null)
    {
        try
        {
            Dictionary<string, object?> merged = result is null
                ? context.ToLogProperties()
                : result.ToLogProperties(includeOutputTail);

            if (result is null)
            {
                if (!string.IsNullOrEmpty(processId))
                {
                    merged["ProcessId"] = processId;
                }

                if (pid is > 0)
                {
                    merged["Pid"] = pid.Value;
                }
            }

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
                ExitCode = result?.ExitCode,
                DurationMs = result is { DurationMs: > 0 } ? result.DurationMs : null,
                ErrorCode = result?.ErrorCode,
                Properties = merged,
                Exception = info
            });
        }
        catch (Exception)
        {
        }
    }
}
