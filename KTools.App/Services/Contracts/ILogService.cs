// -*- coding: utf-8 -*-
using System;
using System.Collections.Generic;

using KTools_App.Core;
using KTools_App.Diagnostics;

namespace KTools_App.Services.Contracts;

public interface ILogService : IDisposable
{
    event EventHandler<LogEvent>? LogReceived;

    void InitializeLogFile();

    void InitializeLogFile(string? customLogDir);

    /// <summary>
    /// Транспортная перегрузка (ишью 128): принимает готовое событие и ставит его
    /// в очередь. Нужна исполнителям процессов и очереди (AbstractProcessRunner,
    /// DirectProcessRunner, QaacRunner, WorkPanelViewModel), которые несут типизированные поля
    /// (OperationId, ItemId, ProcessId, Pid, Attempt, Tool, ExitCode, DurationMs),
    /// не выражаемые человекочитаемой перегрузкой ниже. Каноническая перегрузка
    /// Write(eventId, level, status, ...) делегирует сюда через построение события,
    /// поэтому воронка записи одна. Прямые вызовы с «сырыми» событиями вне
    /// транспортного слоя не приветствуются: свойства — только через LogProps
    /// и белый список LogRedactor.AllowedPropertyKeys.
    /// </summary>
    void Write(LogEvent logEvent);

    /// <summary>
    /// Канонический способ записи событий (LOGGING п.2.2, ишью 128): человекочитаемый
    /// вызов с явными EventId/Level/Status. Внутри делегирует построение события
    /// и постановку в очередь перегрузке <see cref="Write(LogEvent)"/>.
    /// Устаревших методов DebugLog/Info/Warn/Error/Fatal/Exception в контракте нет.
    /// </summary>
    void Write(
        string eventId,
        LogLevel level,
        LogStatus status,
        string message,
        Exception? exception = null,
        string source = "System",
        LogContext? context = null,
        IReadOnlyDictionary<string, object?>? properties = null);

    string ReadCurrentLog();

    IReadOnlyList<LogEvent> ReadRecentEvents(int maxCount);

    bool ClearCurrentLog();

    void Flush();

    bool Flush(TimeSpan timeout);

    LogLevel MinLevel { get; set; }

    LogServiceStatus Status { get; }

    string? EffectiveLogDirectory { get; }

    string? CurrentLogFile { get; }

    long QueuedEventCount { get; }

    long QueuedEventBytes { get; }

    long DroppedEventCount { get; }

    long WriteErrorCount { get; }

    long RotationErrorCount { get; }

    long RejectedEventCount { get; }

    long SubscriberErrorCount { get; }

    long SubscriberDroppedCount { get; }

    long DisposeErrorCount { get; }

    long ReadErrorCount { get; }
}
