// -*- coding: utf-8 -*-
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

using KTools_App.Diagnostics;

namespace KTools_App.Core;

internal static class LogEventJson
{
    internal static JsonWriterOptions WriterOptions { get; } = new()
    {
        Indented = false,
        SkipValidation = false,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static readonly JsonSerializerOptions ReadOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    /// <summary>
    /// Пишет одно событие в JSONL напрямую в переиспользуемый приёмник байтов.
    /// Контракт строки (одна строка на событие, UTF-8 без BOM, \n) задаёт вызывающий:
    /// он же дописывает перевод строки и считает байты для ротации.
    /// </summary>
    public static void WriteEvent(Utf8JsonWriter writer, LogEvent logEvent, string applicationVersion, string sessionText)
    {
        Span<char> timestamp = stackalloc char[24];
        int timestampLength = FormatTimestamp(logEvent.TimestampUtc.UtcDateTime, timestamp);

        writer.WriteStartObject();
        writer.WriteNumber("schemaVersion", LogService.SchemaVersion);
        writer.WriteString("channel", LogService.ApplicationChannel);
        writer.WriteString("app", LogService.ApplicationName);
        writer.WriteString("appVersion", applicationVersion);
        writer.WriteString("session", sessionText);
        writer.WritePropertyName("timestampUtc");
        if (timestampLength == 0)
        {
            writer.WriteStringValue(logEvent.TimestampUtc.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture));
        }
        else
        {
            writer.WriteStringValue(timestamp[..timestampLength]);
        }

        writer.WriteNumber("sequence", logEvent.Sequence);
        writer.WriteString("eventId", logEvent.EventId);
        writer.WriteString("level", LevelText(logEvent.Level));
        writer.WriteString("status", StatusText(logEvent.Status));
        writer.WriteString("source", logEvent.Source);
        writer.WriteString("message", logEvent.Message);
        writer.WritePropertyName("properties");
        WriteProperties(writer, logEvent.Properties);
        WriteException(writer, logEvent.Exception);
        WriteOptional(writer, "operation", logEvent.OperationId);
        WriteOptional(writer, "item", logEvent.ItemId);
        WriteOptional(writer, "process", logEvent.ProcessId);
        if (logEvent.Pid.HasValue) writer.WriteNumber("pid", logEvent.Pid.Value);
        if (logEvent.Attempt.HasValue) writer.WriteNumber("attempt", logEvent.Attempt.Value);
        WriteOptional(writer, "tool", logEvent.Tool);
        WriteOptional(writer, "toolVersion", logEvent.ToolVersion);
        if (logEvent.ExitCode.HasValue) writer.WriteNumber("exitCode", logEvent.ExitCode.Value);
        if (logEvent.DurationMs.HasValue && double.IsFinite(logEvent.DurationMs.Value)) writer.WriteNumber("durationMs", logEvent.DurationMs.Value);
        WriteOptional(writer, "input", logEvent.Input);
        WriteOptional(writer, "output", logEvent.Output);
        WriteOptional(writer, "statusCode", logEvent.StatusCode);
        WriteOptional(writer, "errorCode", logEvent.ErrorCode);
        writer.WriteEndObject();
    }

    private static readonly string[] LevelTexts =
    {
        "Debug", "Info", "Warning", "Error", "Fatal"
    };

    private static readonly string[] StatusTexts =
    {
        "None", "Running", "Succeeded", "Failed", "Cancelled", "Skipped",
        "PartiallySucceeded", "RetryScheduled", "Changed"
    };

    private static string LevelText(LogLevel level)
    {
        int index = (int)level;
        return index >= 0 && index < LevelTexts.Length ? LevelTexts[index] : LevelTexts[(int)LogLevel.Info];
    }

    private static string StatusText(LogStatus status)
    {
        int index = (int)status;
        return index >= 0 && index < StatusTexts.Length ? StatusTexts[index] : StatusTexts[0];
    }

    /// <summary>
    /// Форматирует метку времени UTC в фиксированный буфер без выделения строки.
    /// Возвращает 0, если год не укладывается в схему yyyy.
    /// </summary>
    private static int FormatTimestamp(DateTime value, Span<char> buffer)
    {
        int year = value.Year;
        if (year < 1 || year > 9999)
        {
            return 0;
        }

        WriteDigits(buffer, 0, year, 4);
        buffer[4] = '-';
        WriteDigits(buffer, 5, value.Month, 2);
        buffer[7] = '-';
        WriteDigits(buffer, 8, value.Day, 2);
        buffer[10] = 'T';
        WriteDigits(buffer, 11, value.Hour, 2);
        buffer[13] = ':';
        WriteDigits(buffer, 14, value.Minute, 2);
        buffer[16] = ':';
        WriteDigits(buffer, 17, value.Second, 2);
        buffer[19] = '.';
        WriteDigits(buffer, 20, value.Millisecond, 3);
        buffer[23] = 'Z';
        return 24;
    }

    private static void WriteDigits(Span<char> buffer, int offset, int value, int width)
    {
        for (int position = width - 1; position >= 0; position--)
        {
            buffer[offset + position] = (char)('0' + (value % 10));
            value /= 10;
        }
    }

    public static string Serialize(LogEvent logEvent, string applicationVersion)
    {
        System.Buffers.ArrayBufferWriter<byte> buffer = new(512);
        using (Utf8JsonWriter writer = new(buffer, WriterOptions))
        {
            WriteEvent(writer, logEvent, applicationVersion, logEvent.SessionId.ToString("D", CultureInfo.InvariantCulture));
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    public static LogEvent? TryParse(
        string line,
        Func<LogEvent, string?>? conditionalValidator = null)
    {
        if (string.IsNullOrWhiteSpace(line) || line.Length > int.MaxValue)
        {
            return null;
        }

        string trimmed = line.Trim();
        if (!trimmed.StartsWith('{'))
        {
            if (LogEvent.TryParseText(trimmed, out LogEvent? textEvent) && textEvent is not null)
            {
                if (conditionalValidator?.Invoke(textEvent) is not null)
                {
                    return null;
                }

                return textEvent;
            }

            return null;
        }

        try
        {
            LogEventEnvelope? envelope = JsonSerializer.Deserialize<LogEventEnvelope>(line, ReadOptions);
            LogEvent? logEvent = envelope?.ToLogEvent();
            if (logEvent is null || conditionalValidator?.Invoke(logEvent) is not null)
            {
                return null;
            }

            return logEvent;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static void WriteProperties(Utf8JsonWriter writer, IReadOnlyDictionary<string, object?> properties)
    {
        writer.WriteStartObject();
        if (properties is LogPropertyCollection snapshot)
        {
            LogPropertyCollection.Enumerator entries = snapshot.GetEnumerator();
            while (entries.MoveNext())
            {
                KeyValuePair<string, object?> pair = entries.Current;
                writer.WritePropertyName(pair.Key);
                WriteValue(writer, pair.Value);
            }
        }
        else if (properties is not null)
        {
            foreach (KeyValuePair<string, object?> pair in properties)
            {
                writer.WritePropertyName(pair.Key);
                WriteValue(writer, pair.Value);
            }
        }

        writer.WriteEndObject();
    }

    private static void WriteValue(Utf8JsonWriter writer, object? value)
    {
        switch (value)
        {
            case null:
                writer.WriteNullValue();
                break;
            case string text:
                writer.WriteStringValue(text);
                break;
            case bool flag:
                writer.WriteBooleanValue(flag);
                break;
            case int number:
                writer.WriteNumberValue(number);
                break;
            case long number:
                writer.WriteNumberValue(number);
                break;
            case short number:
                writer.WriteNumberValue(number);
                break;
            case byte number:
                writer.WriteNumberValue(number);
                break;
            case double number:
                WriteDouble(writer, number);
                break;
            case float number:
                WriteDouble(writer, number);
                break;
            case decimal number:
                writer.WriteNumberValue(number);
                break;
            case DateTimeOffset timestamp:
                writer.WriteStringValue(timestamp.ToString("O", CultureInfo.InvariantCulture));
                break;
            case Guid guid:
                writer.WriteStringValue(guid.ToString("D", CultureInfo.InvariantCulture));
                break;
            case TimeSpan span:
                writer.WriteNumberValue(span.TotalMilliseconds);
                break;
            default:
                writer.WriteStringValue(LogRedactor.Truncate(LogRedactor.SingleLine(value.ToString() ?? string.Empty), 512));
                break;
        }
    }

    private static void WriteDouble(Utf8JsonWriter writer, double value)
    {
        if (double.IsFinite(value))
        {
            writer.WriteNumberValue(value);
        }
        else
        {
            writer.WriteNullValue();
        }
    }

    private static void WriteOptional(Utf8JsonWriter writer, string name, string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            writer.WriteNull(name);
        }
        else
        {
            writer.WriteString(name, value);
        }
    }

    private static void WriteException(Utf8JsonWriter writer, ExceptionInfo? exception)
    {
        if (exception is null)
        {
            writer.WriteNull("exception");
            return;
        }

        writer.WritePropertyName("exception");
        writer.WriteStartObject();
        writer.WriteString("type", exception.Type);
        writer.WriteString("message", exception.Message);
        writer.WriteNumber("hresult", exception.HResult);
        if (string.IsNullOrEmpty(exception.StackTrace))
        {
            writer.WriteNull("stack");
        }
        else
        {
            writer.WriteString("stack", exception.StackTrace);
        }

        writer.WriteBoolean("exceptionTruncated", exception.ExceptionTruncated);
        if (exception.ExceptionTruncated)
        {
            writer.WriteNumber("originalExceptionCount", exception.OriginalChainLength);
            writer.WriteNumber("keptExceptionCount", exception.KeptChainLength);
        }

        WriteException(writer, exception.Inner);
        writer.WriteEndObject();
    }
}
