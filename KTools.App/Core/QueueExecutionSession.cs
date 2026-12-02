// -*- coding: utf-8 -*-
using System;
using System.Collections.Generic;
using System.Threading;

using KTools_App.Models;

namespace KTools_App.Core;

/// <summary>
/// Изолированное состояние одной запущенной очереди (ишью #121).
/// Живёт в <see cref="Services.Contracts.IQueueExecutionService"/> — единственном
/// источнике правды о сессиях; ViewModel только проецирует его в UI.
/// Позволяет выполнять несколько скриптов параллельно: каждый запуск
/// держит собственные прогресс, счётчики и контексты, а не общие поля модели.
/// </summary>
public sealed class QueueExecutionSession
{
    public QueueExecutionSession(AbstractScript script, List<FileQueueItem> files)
    {
        Script = script;
        Files = files;
        BatchContext = Models.ExecutionContext.CreateBatch(script.GetType().Name, files.Count);
        ItemContexts = files
            .Select((_, index) => BatchContext.ForItem(index))
            .ToList();
        BatchCts = new CancellationTokenSource();
    }

    /// <summary>
    /// Источник отмены всего батча очереди (ишью #122).
    /// Отменяется командой отмены; per-item токены связаны с ним.
    /// </summary>
    public CancellationTokenSource BatchCts { get; }

    /// <summary>
    /// Источники отмены отдельных элементов очереди по индексу (ишью #122).
    /// Создаются при старте элемента и связаны с <see cref="BatchCts"/>.
    /// </summary>
    public Dictionary<int, CancellationTokenSource> ItemSources { get; } = new();

    /// <summary>
    /// Отменяет выполнение отдельного элемента очереди, если он ещё работает.
    /// </summary>
    public void TryCancelItem(int index)
    {
        CancellationTokenSource? source;
        lock (ItemSources)
        {
            ItemSources.TryGetValue(index, out source);
        }

        if (source is not null)
        {
            try
            {
                source.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    public AbstractScript Script { get; }

    public List<FileQueueItem> Files { get; }

    public DateTime StartTime { get; set; } = DateTime.UtcNow;

    public Dictionary<int, double> FilesProgress { get; } = new();

    public double ProgressSumTotal { get; set; }

    public int FinishedCountIndex { get; set; }

    public Dictionary<int, (int Tick, double Percent, string Msg, double Fps, string Bitrate)> LastProgressEmit { get; } = new();

    public HashSet<int> FinishedIndices { get; } = new();

    public Dictionary<int, double> ActiveFps { get; } = new();

    public Dictionary<int, string> ActiveBitrates { get; } = new();

    public object ResultLock { get; } = new();

    public Dictionary<string, ExecutionResult> ItemResults { get; } = new(StringComparer.Ordinal);

    public List<Models.ExecutionContext> ItemContexts { get; }

    public Models.ExecutionContext BatchContext { get; }

    public int SucceededCount { get; set; }

    public int FailedCount { get; set; }

    public int CancelledCount { get; set; }

    public int SkippedCount { get; set; }

    public int PartiallySucceededCount { get; set; }

    public ExecutionResult? LastQueueResult { get; set; }

    public object ProgressLock { get; } = new();
}
