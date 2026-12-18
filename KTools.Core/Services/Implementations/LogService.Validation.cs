// -*- coding: utf-8 -*-
using KTools_App.Diagnostics;
using KTools_App.Services.Contracts;

namespace KTools_App.Core;

public sealed partial class LogService
{
    private static bool IsDefined<TEnum>(TEnum value) where TEnum : struct, Enum => Enum.IsDefined(value);

    private static T? SafeResolve<T>(LogContext? context, Func<LogContext, T?> resolver) where T : struct
    {
        if (context is null)
        {
            return null;
        }

        try
        {
            return resolver(context);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static string? SafeResolve(LogContext? context, Func<LogContext, string?> resolver)
    {
        if (context is null)
        {
            return null;
        }

        try
        {
            return resolver(context);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private string? ValidateStructure(LogEvent logEvent)
    {
        string eventId = logEvent.EventId ?? string.Empty;

        try
        {
            if (string.IsNullOrWhiteSpace(eventId))
            {
                return null;
            }

            if (!LogRedactor.IsValidEventId(eventId))
            {
                return "invalid-event-id";
            }

            if (!IsDefined(logEvent.Level))
            {
                return "invalid-level";
            }

            if (!IsDefined(logEvent.Status))
            {
                return "invalid-status";
            }

            if (string.IsNullOrWhiteSpace(logEvent.Source))
            {
                return "invalid-source";
            }

            if (logEvent.Message is null)
            {
                return "invalid-message";
            }

            if (logEvent.Attempt is int attempt && attempt < 1)
            {
                return "invalid-attempt";
            }

            if (logEvent.DurationMs is double duration && (!double.IsFinite(duration) || duration < 0))
            {
                return "invalid-duration";
            }

            if (logEvent.ExitCode is int exitCode && exitCode < 0)
            {
                return "invalid-exit-code";
            }

            return ValidateConditionalSchema(logEvent);
        }
        catch (Exception)
        {
            return "validation-failed";
        }
    }

    private string? ValidateConditionalSchema(LogEvent logEvent)
    {
        return ValidateConditionalSchema(logEvent, HasSafeIdentifier);
    }

    /// <summary>
    /// Проверяет событие по той же условной схеме, что и реальная запись в журнал.
    /// Возвращает код отказа или null, если структура события допустима.
    /// Используется тестовыми двойниками <see cref="ILogService"/>, чтобы отклонённые
    /// события не проходили проверки качества незаметно.
    /// </summary>
    public static string? ValidateEventSchema(LogEvent logEvent)
    {
        if (logEvent is null)
        {
            return "invalid-event";
        }

        return ValidateConditionalSchema(logEvent, HasSafeIdentifierStatic);
    }

    private static bool HasSafeIdentifierStatic(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        try
        {
            return !string.Equals(LogRedactor.Default.SanitizeIdentifier(value), LogRedactor.UnknownIdentifier, StringComparison.Ordinal);
        }
        catch (Exception)
        {
            return false;
        }
    }

    internal static string? ValidateConditionalSchema(LogEvent logEvent, Func<string?, bool> hasSafeIdentifier)
    {
        try
        {
            if (logEvent.Attempt is int attempt && attempt < 1)
            {
                return "invalid-attempt";
            }

            string eventId = logEvent.EventId ?? string.Empty;
            if (eventId.StartsWith("exec.item.", StringComparison.OrdinalIgnoreCase))
            {
                if (!hasSafeIdentifier(logEvent.OperationId))
                {
                    return "exec-item-missing-operation-id";
                }

                return hasSafeIdentifier(logEvent.ItemId) ? null : "exec-item-missing-item-id";
            }

            if (eventId.StartsWith("process.", StringComparison.OrdinalIgnoreCase))
            {
                if (!hasSafeIdentifier(logEvent.OperationId))
                {
                    return "process-missing-operation-id";
                }

                if (!hasSafeIdentifier(logEvent.Tool))
                {
                    return "process-missing-tool";
                }

                if (!hasSafeIdentifier(logEvent.ProcessId))
                {
                    return "process-missing-internal-id";
                }

                if (eventId.Equals("process.started", StringComparison.OrdinalIgnoreCase))
                {
                    if (!logEvent.Pid.HasValue)
                    {
                        return "process-missing-os-pid";
                    }

                    if (logEvent.Pid.Value <= 0)
                    {
                        return "process-invalid-os-pid";
                    }

                    return logEvent.Status == LogStatus.Running ? null : "process-started-invalid-status";
                }

                if (!eventId.Equals("process.exit", StringComparison.OrdinalIgnoreCase))
                {
                    return null;
                }

                if (!logEvent.Pid.HasValue)
                {
                    return "process-missing-os-pid";
                }

                if (logEvent.Pid.Value <= 0)
                {
                    return "process-invalid-os-pid";
                }

                if (!logEvent.ExitCode.HasValue)
                {
                    return "process-exit-missing-exit-code";
                }

                if (!logEvent.DurationMs.HasValue)
                {
                    return "process-exit-missing-duration";
                }

                if (!double.IsFinite(logEvent.DurationMs.Value) || logEvent.DurationMs.Value < 0d)
                {
                    return "process-exit-invalid-duration";
                }

                return IsTerminalStatus(logEvent.Status) ? null : "process-exit-invalid-status";
            }

            if (eventId.StartsWith("exec.queue.", StringComparison.OrdinalIgnoreCase)
                || eventId.StartsWith("batch.", StringComparison.OrdinalIgnoreCase))
            {
                return hasSafeIdentifier(logEvent.OperationId) ? null : "batch-missing-operation-id";
            }

            return null;
        }
        catch (Exception)
        {
            return "conditional-validation-failed";
        }
    }

    private string? ValidateConditionalSchemaForRead(LogEvent logEvent)
    {
        return ValidateConditionalSchema(logEvent, HasSafeIdentifier);
    }

    private static bool IsTerminalStatus(LogStatus status)
    {
        return status is LogStatus.Succeeded
            or LogStatus.Failed
            or LogStatus.Cancelled
            or LogStatus.Skipped
            or LogStatus.PartiallySucceeded;
    }

    private bool HasSafeIdentifier(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        try
        {
            return !string.Equals(_redactor.SanitizeIdentifier(value), LogRedactor.UnknownIdentifier, StringComparison.Ordinal);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private LogEvent CreateRejectedEvent(LogEvent source, string errorCode)
    {
        string safeSource = LogRedactor.UnknownIdentifier;
        try
        {
            safeSource = _redactor.SanitizeIdentifier(source.Source);
        }
        catch (Exception)
        {
        }

        return new LogEvent
        {
            EventId = LogEventMarkerNames.RejectedEvent,
            Level = LogLevel.Warning,
            Status = LogStatus.Failed,
            Source = LogEventMarkerNames.LogSource,
            SessionId = _sessionId,
            TimestampUtc = DateTimeOffset.UtcNow,
            Sequence = 0,
            Message = "Событие журнала отклонено проверкой структуры",
            ErrorCode = errorCode,
            Properties = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["ErrorCode"] = errorCode,
                ["Source"] = safeSource,
                ["DroppedCount"] = 1L
            }
        };
    }

    private LogEvent CreateReadRejectedEvent(LogEvent source, string errorCode)
    {
        string safeSource = LogRedactor.UnknownIdentifier;
        try
        {
            safeSource = _redactor.SanitizeIdentifier(source.Source);
        }
        catch (Exception)
        {
        }

        return new LogEvent
        {
            TimestampUtc = source.TimestampUtc,
            Sequence = source.Sequence,
            SessionId = source.SessionId,
            EventId = LogEventMarkerNames.RejectedEvent,
            Level = LogLevel.Warning,
            Status = LogStatus.Failed,
            Source = LogEventMarkerNames.LogSource,
            Message = "Событие журнала отклонено проверкой структуры",
            ErrorCode = errorCode,
            Properties = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["ErrorCode"] = errorCode,
                ["Source"] = safeSource
            }
        };
    }
}
