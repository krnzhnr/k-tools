// -*- coding: utf-8 -*-
using KTools_App.Diagnostics;

namespace KTools_App.Core;

internal sealed class LogWorkItem
{
    public LogWorkItem(LogWorkKind kind, LogEvent? logEvent, int estimatedBytes, TaskCompletionSource<bool>? completion)
    {
        Kind = kind;
        Event = logEvent;
        EstimatedBytes = estimatedBytes;
        Completion = completion;
    }

    public LogWorkKind Kind { get; }

    public LogEvent? Event { get; }

    public int EstimatedBytes { get; }

    public TaskCompletionSource<bool>? Completion { get; }
}
