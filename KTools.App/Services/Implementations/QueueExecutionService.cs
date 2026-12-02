// -*- coding: utf-8 -*-
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;

using KTools_App.Core;
using KTools_App.Services.Contracts;

namespace KTools_App.Services.Implementations;

/// <summary>
/// Реализация единственного источника правды о выполнении очередей (ишью #121).
/// Сессии регистрируются по скриптам, отсоединённые элементы — в множестве
/// с блокировкой: пополняется в UI-потоке, читается из фоновых задач.
/// Отмена зонда делегируется <see cref="IMediaProbeService"/>.
/// </summary>
public sealed class QueueExecutionService : IQueueExecutionService
{
    private readonly IMediaProbeService _mediaProbeService;
    private readonly ConcurrentDictionary<AbstractScript, QueueExecutionSession> _sessions = new();
    private readonly HashSet<FileQueueItem> _detachedItems = new();
    private readonly object _detachedLock = new();

    public QueueExecutionService(IMediaProbeService mediaProbeService)
    {
        ArgumentNullException.ThrowIfNull(mediaProbeService);
        _mediaProbeService = mediaProbeService;
    }

    /// <inheritdoc />
    public QueueExecutionSession CreateSession(AbstractScript script, List<FileQueueItem> files)
    {
        ArgumentNullException.ThrowIfNull(script);
        ArgumentNullException.ThrowIfNull(files);

        var session = new QueueExecutionSession(script, files)
        {
            StartTime = DateTime.UtcNow
        };
        for (int i = 0; i < files.Count; i++)
        {
            session.FilesProgress[i] = 0.0;
        }

        _sessions[script] = session;
        return session;
    }

    /// <inheritdoc />
    public QueueExecutionSession EnsureSession(AbstractScript script, List<FileQueueItem> items)
    {
        ArgumentNullException.ThrowIfNull(script);
        ArgumentNullException.ThrowIfNull(items);

        if (_sessions.TryGetValue(script, out QueueExecutionSession? existing)
            && existing.Files.Count == items.Count)
        {
            return existing;
        }

        var session = new QueueExecutionSession(script, items);
        for (int i = 0; i < items.Count; i++)
        {
            session.FilesProgress[i] = 0.0;
        }

        _sessions[script] = session;
        return session;
    }

    /// <inheritdoc />
    public bool TryGetSession(AbstractScript script, out QueueExecutionSession? session)
    {
        if (script is null)
        {
            session = null;
            return false;
        }

        return _sessions.TryGetValue(script, out session);
    }

    /// <inheritdoc />
    public bool RemoveSession(AbstractScript script)
    {
        if (script is null)
        {
            return false;
        }

        return _sessions.TryRemove(script, out _);
    }

    /// <inheritdoc />
    public IReadOnlyCollection<KeyValuePair<AbstractScript, QueueExecutionSession>> Sessions =>
        _sessions.ToArray();

    /// <inheritdoc />
    public void DetachItem(FileQueueItem item)
    {
        if (item is null)
        {
            return;
        }

        lock (_detachedLock)
        {
            _detachedItems.Add(item);
        }

        foreach (var pair in _sessions)
        {
            QueueExecutionSession session = pair.Value;
            for (int i = 0; i < session.Files.Count; i++)
            {
                if (ReferenceEquals(session.Files[i], item))
                {
                    session.TryCancelItem(i);
                }
            }
        }

        // Отмена зонда конкретного файла — после гашения токенов и под стражей:
        // сбой зонда не должен пропускать отмену задач (ишью #124).
        // Остальные пробы продолжают работу.
        try
        {
            _mediaProbeService.CancelProbe(item.FilePath);
        }
        catch (Exception)
        {
        }
    }

    /// <inheritdoc />
    public bool IsDetached(FileQueueItem item)
    {
        if (item is null)
        {
            return false;
        }

        lock (_detachedLock)
        {
            return _detachedItems.Contains(item);
        }
    }

    /// <inheritdoc />
    public void Reattach(FileQueueItem item)
    {
        if (item is null)
        {
            return;
        }

        lock (_detachedLock)
        {
            _detachedItems.Remove(item);
        }
    }

    /// <inheritdoc />
    public void PruneDetached(IEnumerable<FileQueueItem> alive)
    {
        if (alive is null)
        {
            return;
        }

        lock (_detachedLock)
        {
            _detachedItems.RemoveWhere(item => alive.Contains(item));
        }
    }

    /// <inheritdoc />
    public void ClearSessionDetached(QueueExecutionSession session)
    {
        if (session is null)
        {
            return;
        }

        lock (_detachedLock)
        {
            foreach (FileQueueItem item in session.Files)
            {
                _detachedItems.Remove(item);
            }
        }
    }
}
