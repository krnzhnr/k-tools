// -*- coding: utf-8 -*-
using System.Text.Json.Serialization;

using KTools_App.Diagnostics;

namespace KTools_App.Core;

internal sealed class ExceptionEnvelope
{
    [JsonPropertyName("type")]
    public string? Type { get; set; }

    [JsonPropertyName("message")]
    public string? Message { get; set; }

    [JsonPropertyName("hresult")]
    public int HResult { get; set; }

    [JsonPropertyName("stack")]
    public string? Stack { get; set; }

    [JsonPropertyName("exceptionTruncated")]
    public bool ExceptionTruncated { get; set; }

    [JsonPropertyName("originalExceptionCount")]
    public int OriginalExceptionCount { get; set; }

    [JsonPropertyName("keptExceptionCount")]
    public int KeptExceptionCount { get; set; }

    [JsonPropertyName("exception")]
    public ExceptionEnvelope? Inner { get; set; }

    public ExceptionInfo ToExceptionInfo()
    {
        return ExceptionInfo.Create(
            Type ?? "Exception",
            Message ?? string.Empty,
            HResult,
            Stack,
            Inner?.ToExceptionInfo(),
            ExceptionTruncated,
            OriginalExceptionCount,
            KeptExceptionCount);
    }
}
