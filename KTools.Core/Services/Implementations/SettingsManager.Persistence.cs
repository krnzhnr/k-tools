// -*- coding: utf-8 -*-
using System.Text.Encodings.Web;
using System.Text.Json;

using KTools_App.Diagnostics;
using KTools_App.Services.Contracts;

namespace KTools_App.Core;

public sealed partial class SettingsManager
{
    private const int FailedBatchRetryDelayMilliseconds = 1000;
    private const int MaxFailedBatchRetries = 1;
    private const int PersistQuiescencePollMilliseconds = 25;
    private const int PersistQuiescenceTimeoutMilliseconds = 5000;

    private static readonly JsonSerializerOptions SaveOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly object _saveGate = new();

    /// <summary>
    /// Путь к временному файлу атомарной записи, всегда рядом с актуальным файлом настроек.
    /// </summary>
    private string SettingsTempFilePath => SettingsFilePath + TempFileSuffix;

    private Timer? _saveTimer;
    private int _persistInFlight;

    private void MarkCacheDirty()
    {
        Interlocked.Increment(ref _cacheVersion);
    }

    private void RecordPendingChange(string group, string key, object? value)
    {
        lock (_saveTimerLock)
        {
            _pendingChanges[group + "/" + key] = PersistenceValueHash.Compute(value);
        }
    }

    private List<KeyValuePair<string, string>> DrainPendingChanges()
    {
        lock (_saveTimerLock)
        {
            var drained = new List<KeyValuePair<string, string>>(_pendingChanges);
            _pendingChanges.Clear();
            _pendingBatchReported = false;
            drained.Sort(static (left, right) => string.Compare(left.Key, right.Key, StringComparison.OrdinalIgnoreCase));
            return drained;
        }
    }

    private int DiscardPendingChanges()
    {
        lock (_saveTimerLock)
        {
            int count = _pendingChanges.Count;
            _pendingChanges.Clear();
            _pendingBatchReported = false;
            return count;
        }
    }

    private IReadOnlyList<string> SnapshotPendingKeys()
    {
        lock (_saveTimerLock)
        {
            var keys = new List<string>(_pendingChanges.Count);
            foreach (string key in _pendingChanges.Keys)
            {
                keys.Add(key);
            }

            keys.Sort(StringComparer.OrdinalIgnoreCase);
            return keys;
        }
    }

    private void RestorePendingChanges(IReadOnlyList<KeyValuePair<string, string>> drained)
    {
        lock (_saveTimerLock)
        {
            foreach (KeyValuePair<string, string> change in drained)
            {
                _pendingChanges[change.Key] = change.Value;
            }
        }
    }

    private bool ScheduleDeferredSave()
    {
        return ArmDeferredTimer(SaveDebounceMilliseconds, reportPendingBatch: true);
    }

    /// <summary>
    /// Взводит таймер отложенной записи. Возвращает false, если менеджер освобождается
    /// и таймер взвести уже нельзя: в этом случае отложенная запись не будет выполнена.
    /// </summary>
    private bool ArmDeferredTimer(int delayMilliseconds, bool reportPendingBatch)
    {
        lock (_saveTimerLock)
        {
            if (IsDisposed)
            {
                return false;
            }

            _saveTimer?.Dispose();
            _saveTimer = new Timer(
                static state => ((SettingsManager)state!).OnDebouncedTimerElapsed(),
                this,
                delayMilliseconds,
                Timeout.Infinite);
        }

        if (reportPendingBatch)
        {
            ReportPendingBatchOnce();
        }

        return true;
    }

    private bool HasPendingChanges
    {
        get
        {
            lock (_saveTimerLock)
            {
                return _pendingChanges.Count > 0;
            }
        }
    }

    private void CancelPendingSave()
    {
        lock (_saveTimerLock)
        {
            Timer? timer = _saveTimer;
            _saveTimer = null;
            timer?.Dispose();
        }
    }

    private void OnDebouncedTimerElapsed()
    {
        if (IsDisposed)
        {
            return;
        }

        try
        {
            PersistenceResult result = PersistNow();
            if (result.IsSuccess && result.Persisted)
            {
                Interlocked.Exchange(ref _failedBatchRetries, 0);
                return;
            }

            if (string.Equals(result.ErrorCode, PersistenceErrorCodes.DegradedLoad, StringComparison.Ordinal))
            {
                return;
            }

            ScheduleFailedBatchRetry();
        }
        catch (Exception ex)
        {
            LogPersistenceFailure(
                PersistenceResult.Failed(
                    PersistenceErrorCodes.WriteFailed,
                    PersistenceSummaries.WriteFailure,
                    ex),
                0);
            ScheduleFailedBatchRetry();
        }
    }

    /// <summary>
    /// Повторно взводит отложенную запись неуспешного пакета с ограниченной задержкой.
    /// Повтор разрешён не более <see cref="MaxFailedBatchRetries"/> раз на пакет,
    /// поэтому постоянно непроходимая запись не превращается в бесконечный цикл fsync.
    /// </summary>
    private void ScheduleFailedBatchRetry()
    {
        if (IsDisposed || !HasPendingChanges)
        {
            return;
        }

        if (Interlocked.Increment(ref _failedBatchRetries) > MaxFailedBatchRetries)
        {
            Interlocked.Decrement(ref _failedBatchRetries);
            return;
        }

        ArmDeferredTimer(FailedBatchRetryDelayMilliseconds, reportPendingBatch: false);
    }

    private PersistenceResult PersistNow()
    {
        if (IsDisposed)
        {
            return PersistenceResult.Cancelled(
                PersistenceSummaries.Disposed,
                PersistenceErrorCodes.Disposed);
        }

        Interlocked.Increment(ref _persistInFlight);
        try
        {
            if (IsDisposed)
            {
                return PersistenceResult.Cancelled(
                    PersistenceSummaries.Disposed,
                    PersistenceErrorCodes.Disposed);
            }

            PersistenceResult writeResult;
            long snapshotVersion;
            lock (_saveGate)
            {
                Dictionary<string, Dictionary<string, object>>? snapshot;
                try
                {
                    _lock.EnterReadLock();
                    try
                    {
                        snapshot = CreateSnapshotNoLock();
                        snapshotVersion = Interlocked.Read(ref _cacheVersion);
                    }
                    finally
                    {
                        _lock.ExitReadLock();
                    }
                }
                catch (ObjectDisposedException)
                {
                    return PersistenceResult.Cancelled(
                        PersistenceSummaries.Disposed,
                        PersistenceErrorCodes.Disposed);
                }

                if (snapshot is null)
                {
                    return PersistenceResult.Cancelled(
                        PersistenceSummaries.Disposed,
                        PersistenceErrorCodes.Disposed);
                }

                writeResult = WriteSettingsFile(snapshot);
            }

            if (writeResult.IsSuccess && writeResult.Persisted)
            {
                Interlocked.Exchange(ref _lastDiskSaveTick, Environment.TickCount64);

                // Подтверждённая запись снимает dirty-состояние ровно до версии
                // снятого снимка: более поздние изменения остаются несохранёнными.
                Interlocked.Exchange(ref _persistedVersion, snapshotVersion);
            }

            List<KeyValuePair<string, string>> drained = DrainPendingChanges();

            if (!writeResult.IsSuccess && !writeResult.IsCancelled)
            {
                RestorePendingChanges(drained);
            }

            List<string> changedKeys = new(drained.Count);
            foreach (KeyValuePair<string, string> change in drained)
            {
                changedKeys.Add(change.Key);
            }

            PersistenceResult result = writeResult.WithChangedKeys(changedKeys);
            ReportSaveOutcome(result, drained);
            return result;
        }
        finally
        {
            if (Interlocked.Decrement(ref _persistInFlight) == 0)
            {
                lock (_saveGate)
                {
                    Monitor.PulseAll(_saveGate);
                }
            }
        }
    }

    private void WaitForPersistQuiescence()
    {
        lock (_saveGate)
        {
            int waited = 0;
            while (Volatile.Read(ref _persistInFlight) != 0)
            {
                if (waited >= PersistQuiescenceTimeoutMilliseconds)
                {
                    return;
                }

                Monitor.Wait(_saveGate, PersistQuiescencePollMilliseconds);
                waited += PersistQuiescencePollMilliseconds;
            }
        }
    }

    private void ReleaseCacheLock()
    {
        try
        {
            _lock.Dispose();
        }
        catch (Exception)
        {
            // Освобождение блокировки не должно бросать исключение в Dispose.
        }
    }

    private Dictionary<string, Dictionary<string, object>> CreateSnapshotNoLock()
    {
        var snapshot = new Dictionary<string, Dictionary<string, object>>(_cache.Count, StringComparer.OrdinalIgnoreCase);
        foreach (KeyValuePair<string, Dictionary<string, object>> group in _cache)
        {
            var groupCopy = new Dictionary<string, object>(group.Value.Count, StringComparer.OrdinalIgnoreCase);
            foreach (KeyValuePair<string, object> entry in group.Value)
            {
                object? cloned = SettingsValueSnapshot.Clone(entry.Value);
                if (cloned != null)
                {
                    groupCopy[entry.Key] = cloned;
                }
            }

            snapshot[group.Key] = groupCopy;
        }

        return snapshot;
    }

    private PersistenceResult WriteSettingsFile(Dictionary<string, Dictionary<string, object>> snapshot)
    {
        if (IsDegradedLoad && !IsResetWriteAuthorized)
        {
            return PersistenceResult.Failed(
                PersistenceErrorCodes.DegradedLoad,
                PersistenceSummaries.DegradedLoadBlocked,
                null,
                degraded: true,
                source: PersistenceSource.Fallback);
        }

        string json;
        try
        {
            json = JsonSerializer.Serialize(snapshot, SaveOptions);
        }
        catch (Exception ex)
        {
            return PersistenceResult.Failed(
                PersistenceErrorCodes.SerializeFailed,
                PersistenceSummaries.WriteFailure,
                ex);
        }

        byte[] payload = FileEncoding.GetBytes(json);
        if (payload.Length > MaxSettingsFileBytes)
        {
            return PersistenceResult.Failed(
                PersistenceErrorCodes.SnapshotTooLarge,
                PersistenceSummaries.WriteFailure,
                null);
        }

        try
        {
            string? directory = Path.GetDirectoryName(SettingsFilePath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            WriteTempFile(payload);
            CommitTempFile();
            return PersistenceResult.Succeeded(source: PersistenceSource.Disk, persisted: true);
        }
        catch (Exception ex)
        {
            TryDeleteTempFile();
            return PersistenceResult.Failed(
                ClassifyPersistenceError(ex),
                PersistenceSummaries.WriteFailure,
                ex);
        }
    }

    private void WriteTempFile(byte[] payload)
    {
        using (var stream = new FileStream(
            SettingsTempFilePath,
            FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            bufferSize: 4096,
            FileOptions.WriteThrough))
        {
            stream.Write(payload, 0, payload.Length);
            stream.Flush(flushToDisk: true);
        }
    }

    private void CommitTempFile()
    {
        try
        {
            File.Move(SettingsTempFilePath, SettingsFilePath, overwrite: true);
            return;
        }
        catch (Exception primary) when (primary is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            if (TryCommitWithReplace())
            {
                return;
            }

            throw;
        }
    }

    private bool TryCommitWithReplace()
    {
        if (!File.Exists(SettingsFilePath))
        {
            return false;
        }

        try
        {
            File.Replace(SettingsTempFilePath, SettingsFilePath, destinationBackupFileName: null, ignoreMetadataErrors: true);
            return true;
        }
        catch (Exception ex)
        {
            ReportFallbackFailure("replace", ex);
            return false;
        }
    }

    private void ReportFallbackFailure(string strategy, Exception ex)
    {
        var properties = new Dictionary<string, object?>(5, StringComparer.Ordinal)
        {
            ["ErrorCode"] = ClassifyPersistenceError(ex),
            ["Failed"] = true,
            ["Persisted"] = false,
            ["Status"] = "Failed",
            ["Reason"] = strategy
        };

        _logService.Write(
            SettingsEventIds.CommitFallback,
            LogLevel.Debug,
            LogStatus.Failed,
            "Резервная стратегия фиксации файла настроек не применена",
            ex,
            SettingsEventIds.Source,
            null,
            properties);
    }

    private void TryDeleteTempFile()
    {
        try
        {
            if (File.Exists(SettingsTempFilePath))
            {
                File.Delete(SettingsTempFilePath);
            }
        }
        catch (Exception)
        {
            // Остаточный временный файл будет удалён при следующей успешной записи.
        }
    }

    private void ReportPendingBatchOnce()
    {
        int count;
        lock (_saveTimerLock)
        {
            if (_pendingBatchReported)
            {
                return;
            }

            _pendingBatchReported = true;
            count = _pendingChanges.Count;
        }

        var properties = new Dictionary<string, object?>(4, StringComparer.Ordinal)
        {
            ["Count"] = count,
            ["Changed"] = true,
            ["Persisted"] = false,
            ["Status"] = "Pending"
        };

        _logService.Write(
            SettingsEventIds.ChangedPending,
            LogLevel.Debug,
            LogStatus.Changed,
            "Изменения настроек ожидают пакетной записи на диск",
            null,
            SettingsEventIds.Source,
            null,
            properties);
    }

    private void ReportSaveOutcome(
        PersistenceResult result,
        IReadOnlyList<KeyValuePair<string, string>> drained)
    {
        if (result.IsSuccess && result.Persisted)
        {
            if (drained.Count == 0)
            {
                return;
            }

            LogChangedPersisted(drained);
            return;
        }

        if (result.IsCancelled)
        {
            LogPersistenceCancelled(result, drained.Count);
            return;
        }

        if (result.IsFailure)
        {
            LogPersistenceFailure(result, drained.Count);
        }
    }

    private void LogChangedPersisted(IReadOnlyList<KeyValuePair<string, string>> drained)
    {
        bool single = drained.Count == 1;
        string displayValue = string.Empty;
        string singleGroup = string.Empty;
        string singleKey = string.Empty;
        if (single)
        {
            SplitCompositeKey(drained[0].Key, out singleGroup, out singleKey);
            try
            {
                _lock.EnterReadLock();
                try
                {
                    if (_cache.TryGetValue(singleGroup, out Dictionary<string, object>? groupDict)
                        && groupDict.TryGetValue(singleKey, out object? raw))
                    {
                        if (raw is string text)
                        {
                            displayValue = text;
                        }
                        else if (raw is JsonElement element)
                        {
                            displayValue = element.ValueKind == JsonValueKind.String
                                ? element.GetString() ?? string.Empty
                                : element.GetRawText();
                        }
                        else if (raw is not null)
                        {
                            try
                            {
                                displayValue = raw.ToString() ?? string.Empty;
                            }
                            catch (Exception)
                            {
                                displayValue = string.Empty;
                            }
                        }
                    }
                }
                finally
                {
                    _lock.ExitReadLock();
                }
            }
            catch (Exception)
            {
                displayValue = string.Empty;
            }
        }

        var properties = new Dictionary<string, object?>(8, StringComparer.Ordinal)
        {
            ["Count"] = drained.Count,
            ["Changed"] = true,
            ["Persisted"] = true,
            ["Status"] = "Succeeded",
            ["Succeeded"] = true,
            ["ValueHash"] = single ? drained[0].Value : PersistenceValueHash.Combine(drained)
        };

        string message;
        if (single)
        {
            properties["Group"] = singleGroup;
            properties["Key"] = singleKey;
            // Приватность важнее открытости значения (ишью #129): значения чувствительных
            // параметров и свободных CLI-аргументов (туда регулярно попадают токены и пароли)
            // в журнал не пишутся — только маркер редактуры и ValueHash.
            // Это осознанное отклонение от буквы ишью 129 (там требовалось отдавать Value
            // открыто по LOGGING п.7): секрет в AdditionalArgs или парольном ключе — сам
            // секрет, и маскирование путей/имени файла его не защищает, а LOGGING п.1
            // требует автоматического маскирования паролей и токенов. Обычные параметры
            // по-прежнему пишутся открыто через Value (см. SettingsChangedValue129Tests),
            // а для чувствительных корреляция сохраняется через ValueHash.
            bool sensitive = LogRedactor.IsSensitiveKeyName(singleKey)
                || singleKey.Equals("AdditionalArgs", StringComparison.OrdinalIgnoreCase);
            if (sensitive)
            {
                properties["Value"] = LogRedactor.RedactedMarker;
                message = $"Параметр '{singleKey}' сохранён в настройках";
            }
            else
            {
                properties["Value"] = displayValue;
                message = string.IsNullOrEmpty(displayValue)
                    ? $"Параметр '{singleKey}' сохранён в настройках"
                    : $"Параметр '{singleKey}' сохранён в настройках: '{displayValue}'";
            }
        }
        else
        {
            message = "Настройки сохранены на диск";
        }

        _logService.Write(
            SettingsEventIds.Changed,
            LogLevel.Info,
            LogStatus.Changed,
            message,
            null,
            SettingsEventIds.Source,
            null,
            properties);
    }

    private void LogPersistenceFailure(PersistenceResult result, int changedCount)
    {
        var properties = new Dictionary<string, object?>(7, StringComparer.Ordinal)
        {
            ["Count"] = changedCount,
            ["Changed"] = changedCount > 0,
            ["ErrorCode"] = result.ErrorCode,
            ["Failed"] = true,
            ["Persisted"] = false,
            ["Succeeded"] = false,
            ["Status"] = result.Status.ToString()
        };

        _logService.Write(
            SettingsEventIds.PersistenceFailed,
            LogLevel.Error,
            LogStatus.Failed,
            result.UserSummary,
            result.RawException,
            SettingsEventIds.Source,
            null,
            properties.With("ErrorCode", result.ErrorCode));
    }

    private void LogPersistenceCancelled(PersistenceResult result, int changedCount)
    {
        var properties = new Dictionary<string, object?>(6, StringComparer.Ordinal)
        {
            ["Count"] = changedCount,
            ["Changed"] = changedCount > 0,
            ["ErrorCode"] = result.ErrorCode,
            ["Persisted"] = false,
            ["Status"] = result.Status.ToString(),
            ["CancelReason"] = "disposed"
        };

        _logService.Write(
            SettingsEventIds.PersistenceFailed,
            LogLevel.Warning,
            LogStatus.Cancelled,
            result.UserSummary,
            null,
            SettingsEventIds.Source,
            null,
            properties.With("CleanupState", "NotRequired"));
    }
}
