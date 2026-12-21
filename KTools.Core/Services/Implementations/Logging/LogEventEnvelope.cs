// -*- coding: utf-8 -*-
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

using KTools_App.Diagnostics;

namespace KTools_App.Core;

internal sealed class LogEventEnvelope
{
    [JsonPropertyName("schemaVersion")]
    public int SchemaVersion { get; set; }

    [JsonPropertyName("channel")]
    public string? Channel { get; set; }

    [JsonPropertyName("app")]
    public string? App { get; set; }

    [JsonPropertyName("appVersion")]
    public string? AppVersion { get; set; }

    [JsonPropertyName("session")]
    public string? Session { get; set; }

    [JsonPropertyName("timestampUtc")]
    public string? TimestampUtc { get; set; }

    [JsonPropertyName("sequence")]
    public long Sequence { get; set; }

    [JsonPropertyName("eventId")]
    public string? EventId { get; set; }

    [JsonPropertyName("level")]
    public string? Level { get; set; }

    [JsonPropertyName("status")]
    public string? Status { get; set; }

    [JsonPropertyName("source")]
    public string? Source { get; set; }

    [JsonPropertyName("message")]
    public string? Message { get; set; }

    [JsonPropertyName("properties")]
    public Dictionary<string, JsonElement>? Properties { get; set; }

    [JsonPropertyName("exception")]
    public ExceptionEnvelope? Exception { get; set; }

    [JsonPropertyName("operation")]
    public string? Operation { get; set; }

    [JsonPropertyName("item")]
    public string? Item { get; set; }

    [JsonPropertyName("process")]
    public string? Process { get; set; }

    [JsonPropertyName("pid")]
    public int? Pid { get; set; }

    [JsonPropertyName("attempt")]
    public int? Attempt { get; set; }

    [JsonPropertyName("tool")]
    public string? Tool { get; set; }

    [JsonPropertyName("toolVersion")]
    public string? ToolVersion { get; set; }

    [JsonPropertyName("exitCode")]
    public int? ExitCode { get; set; }

    [JsonPropertyName("durationMs")]
    public double? DurationMs { get; set; }

    [JsonPropertyName("input")]
    public string? Input { get; set; }

    [JsonPropertyName("output")]
    public string? Output { get; set; }

    [JsonPropertyName("statusCode")]
    public string? StatusCode { get; set; }

    [JsonPropertyName("errorCode")]
    public string? ErrorCode { get; set; }

    public LogEvent? ToLogEvent()
    {
        if (SchemaVersion != LogService.SchemaVersion)
        {
            return null;
        }

        if (!string.Equals(Channel, LogService.ApplicationChannel, StringComparison.Ordinal))
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(EventId) || !LogRedactor.IsValidEventId(EventId))
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(Source) || string.IsNullOrWhiteSpace(App))
        {
            return null;
        }

        if (Message is null || Sequence <= 0)
        {
            return null;
        }

        if (!Guid.TryParse(Session, out Guid session) || session == Guid.Empty)
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(TimestampUtc) ||
            !DateTimeOffset.TryParse(
                TimestampUtc,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal,
                out DateTimeOffset timestamp))
        {
            return null;
        }

        if (!TryParseStrict(Level, out LogLevel level) || !TryParseStrict(Status, out LogStatus status))
        {
            return null;
        }

        return new LogEvent
        {
            TimestampUtc = timestamp,
            Sequence = Sequence,
            SessionId = session,
            EventId = EventId!,
            Level = level,
            Status = status,
            Source = Source,
            OperationId = Operation,
            ItemId = Item,
            ProcessId = Process,
            Pid = Pid,
            Attempt = Attempt,
            Message = Message,
            Properties = ToProperties(Properties),
            Exception = Exception?.ToExceptionInfo(),
            Tool = Tool,
            ToolVersion = ToolVersion,
            ExitCode = ExitCode,
            DurationMs = DurationMs,
            Input = Input,
            Output = Output,
            StatusCode = StatusCode,
            ErrorCode = ErrorCode
        };
    }

    private static bool TryParseStrict<TEnum>(string? value, out TEnum result) where TEnum : struct, Enum
    {
        result = default;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        if (!Enum.TryParse(value, true, out result))
        {
            return false;
        }

        return Enum.IsDefined(result) && string.Equals(value, result.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    private static IReadOnlyDictionary<string, object?> ToProperties(Dictionary<string, JsonElement>? properties)
    {
        if (properties is null || properties.Count == 0)
        {
            return LogEvent.EmptyProperties;
        }

        Dictionary<string, object?> result = new(properties.Count, StringComparer.Ordinal);
        foreach (KeyValuePair<string, JsonElement> pair in properties)
        {
            result[pair.Key] = ToClrValue(pair.Value);
        }

        return result;
    }

    private static object? ToClrValue(JsonElement element)
    {
        return element.ValueKind switch
        {
            JsonValueKind.String => element.GetString(),
            JsonValueKind.Number => element.TryGetInt64(out long integral) ? integral : element.GetDouble(),
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Null or JsonValueKind.Undefined => null,
            _ => element.ToString()
        };
    }
}
