// -*- coding: utf-8 -*-
using System.Collections.Generic;

using KTools_App.Core;

namespace KTools_App.Services.Contracts;

/// <summary>
/// Единственный источник правды о выполнении очередей (ишью #121).
/// Владеет сессиями запусков по скриптам, множеством отсоединённых
/// (удалось/заменённых во время обработки) элементов и их отменой.
/// ViewModel проецирует это состояние в UI и держит чтение настроек
/// (<c>ReadCurrentSettings</c> остаётся в ViewModel), Code-Behind
/// делегирует чтение настроек туда же — трёх источников прогресса
/// больше нет.
/// </summary>
public interface IQueueExecutionService
{
    /// <summary>
    /// Создаёт и регистрирует новую изолированную сессию очереди,
    /// заменяя предыдущую сессию того же скрипта.
    /// </summary>
    QueueExecutionSession CreateSession(AbstractScript script, List<FileQueueItem> files);

    /// <summary>
    /// Возвращает зарегистрированную сессию скрипта для отчётности о сбоях,
    /// чтобы терминальные события не потеряли корреляцию. Пересоздаёт сессию,
    /// если состав файлов изменился.
    /// </summary>
    QueueExecutionSession EnsureSession(AbstractScript script, List<FileQueueItem> items);

    /// <summary>
    /// Пытается получить сессию скрипта.
    /// </summary>
    bool TryGetSession(AbstractScript script, out QueueExecutionSession? session);

    /// <summary>
    /// Снимает сессию скрипта с регистрации.
    /// </summary>
    bool RemoveSession(AbstractScript script);

    /// <summary>
    /// Все зарегистрированные сессии (для точечной отмены элементов).
    /// </summary>
    IReadOnlyCollection<KeyValuePair<AbstractScript, QueueExecutionSession>> Sessions { get; }

    /// <summary>
    /// Помечает элемент отсоединённым, гасит его per-item токены во всех
    /// сессиях и отменяет его активный зонд, не дожидаясь добегания.
    /// </summary>
    void DetachItem(FileQueueItem item);

    /// <summary>
    /// Проверяет, отсоединён ли элемент (удалён/заменён во время обработки).
    /// </summary>
    bool IsDetached(FileQueueItem item);

    /// <summary>
    /// Возвращает элемент в очередь (повторное добавление того же объекта).
    /// </summary>
    void Reattach(FileQueueItem item);

    /// <summary>
    /// Снимает отметку отсоединения с элементов, вернувшихся в живую коллекцию.
    /// </summary>
    void PruneDetached(IEnumerable<FileQueueItem> alive);

    /// <summary>
    /// Снимает отметку отсоединения со всех файлов завершённой сессии.
    /// </summary>
    void ClearSessionDetached(QueueExecutionSession session);
}
