// -*- coding: utf-8 -*-
using System.Globalization;
using System.Text.Json;

using KTools_App.Diagnostics;
using KTools_App.Services.Contracts;

namespace KTools_App.Core;

public sealed partial class SettingsManager
{
    private const string CorruptBackupInfix = ".corrupt-";
    private const string CorruptBackupSuffix = ".bak";
    private const int CorruptBackupNameAttempts = 8;
    private const int CorruptBackupRetentionCount = 5;
    private const int CorruptBackupMaxAgeDays = 30;
    private const long CorruptBackupMaxTotalBytes = 4L * 1024 * 1024;

    private PersistenceResult LoadSettingsCore(out bool corruptBackupCreated)
    {
        corruptBackupCreated = false;
        Dictionary<string, Dictionary<string, object>>? loaded = null;
        PersistenceResult? failure = null;

        try
        {
            if (File.Exists(SettingsFilePath))
            {
                // Защита от OOM: раздутый файл не читается в память,
                // а сразу переходит в деградированную загрузку зеркально лимиту записи.
                if (new FileInfo(SettingsFilePath).Length > MaxSettingsFileBytes)
                {
                    failure = PersistenceResult.Failed(
                        PersistenceErrorCodes.SnapshotTooLarge,
                        PersistenceSummaries.ReadFailure,
                        null,
                        degraded: true,
                        source: PersistenceSource.Fallback);
                }
                else
                {
                    string json = File.ReadAllText(SettingsFilePath, FileEncoding);
                    loaded = JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, object>>>(json)
                        ?? new Dictionary<string, Dictionary<string, object>>();
                }
            }
            else
            {
                failure = PersistenceResult.Succeeded(
                    Array.Empty<string>(),
                    PersistenceSource.Defaults,
                    persisted: false);
            }
        }
        catch (JsonException ex)
        {
            failure = PersistenceResult.Failed(
                PersistenceErrorCodes.ParseFailed,
                PersistenceSummaries.ReadFailure,
                ex,
                degraded: true,
                source: PersistenceSource.Fallback);
        }
        catch (Exception ex)
        {
            failure = PersistenceResult.Failed(
                ClassifyReadError(ex),
                PersistenceSummaries.ReadFailure,
                ex,
                degraded: true,
                source: PersistenceSource.Fallback);
        }

        if (failure != null && failure.IsFailure)
        {
            Interlocked.Exchange(ref _degradedLoad, 1);

            // Резервная копия создаётся только при повреждении содержимого файла.
            // Транзиентные ошибки (занятый файл, отказ доступа) резервной копии
            // не требуют: исходный файл остаётся нетронутым и сам по себе.
            if (string.Equals(failure.ErrorCode, PersistenceErrorCodes.ParseFailed, StringComparison.Ordinal))
            {
                corruptBackupCreated = TryBackupCorruptSettingsFile();
            }
        }

        ReplaceCache(loaded);

        if (failure != null)
        {
            return failure;
        }

        return PersistenceResult.Succeeded(source: PersistenceSource.Disk, persisted: true);
    }

    private void ReplaceCache(Dictionary<string, Dictionary<string, object>>? data)
    {
        _lock.EnterWriteLock();
        try
        {
            _cache.Clear();
            if (data != null)
            {
                foreach (KeyValuePair<string, Dictionary<string, object>> group in data)
                {
                    if (group.Value == null)
                    {
                        continue;
                    }

                    // Единая политика регистра: загруженные группы переупаковываются
                    // в регистронезависимые словари, как и весь остальной кэш.
                    // Файл прошлой версии может содержать дубли «CRF»/«crf»: схлопываем
                    // в один слот, первое вхождение побеждает как более старое.
                    if (!_cache.TryGetValue(group.Key, out var existingGroup))
                    {
                        existingGroup = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
                        _cache[group.Key] = existingGroup;
                    }

                    foreach (KeyValuePair<string, object> entry in group.Value)
                    {
                        existingGroup.TryAdd(entry.Key, entry.Value);
                    }
                }
            }

            // Сброс dirty-состояния выполняется под той же блокировкой кэша,
            // что и замена содержимого: диск и кэш не могут разъехаться вне блокировки.
            Interlocked.Exchange(ref _cacheVersion, 0);
            Interlocked.Exchange(ref _persistedVersion, 0);
        }
        finally
        {
            _lock.ExitWriteLock();
        }
    }

    private void ReportLoadOutcome(PersistenceResult result)
    {
        if (result.IsSuccess && result.Source == PersistenceSource.Defaults)
        {
            var defaultsProperties = new Dictionary<string, object?>(4, StringComparer.Ordinal)
            {
                ["Persisted"] = false,
                ["Status"] = result.Status.ToString(),
                ["Succeeded"] = true,
                ["Reason"] = "first_run"
            };

            _logService.Write(
                SettingsEventIds.LoadCompleted,
                LogLevel.Info,
                LogStatus.Succeeded,
                "Файл настроек не найден, применены значения по умолчанию",
                null,
                SettingsEventIds.Source,
                null,
                defaultsProperties);
            return;
        }

        if (result.IsFailure)
        {
            var failedProperties = new Dictionary<string, object?>(6, StringComparer.Ordinal)
            {
                ["ErrorCode"] = result.ErrorCode,
                ["Failed"] = true,
                ["Persisted"] = false,
                ["Status"] = result.Status.ToString(),
                ["Succeeded"] = false,
                ["Reason"] = result.Source.ToString()
            };

            _logService.Write(
                SettingsEventIds.LoadDegraded,
                LogLevel.Error,
                LogStatus.Failed,
                result.UserSummary,
                result.RawException,
                SettingsEventIds.Source,
                null,
                failedProperties.With("ErrorCode", result.ErrorCode));
            return;
        }

        var properties = new Dictionary<string, object?>(4, StringComparer.Ordinal)
        {
            ["Persisted"] = true,
            ["Status"] = result.Status.ToString(),
            ["Succeeded"] = true,
            ["Reason"] = result.Source.ToString()
        };

        _logService.Write(
            SettingsEventIds.LoadCompleted,
            LogLevel.Info,
            LogStatus.Succeeded,
            "Настройки загружены из файла конфигурации",
            null,
            SettingsEventIds.Source,
            null,
            properties);
    }

    /// <summary>
    /// Сообщает о созданной резервной копии повреждённого файла.
    /// Если копия не создана, отдельного сообщения нет: о неуспешном чтении
    /// уже сообщает событие деградированной загрузки, поэтому ложное
    /// «резервная копия сохранена» не создаётся.
    /// </summary>
    private void ReportCorruptBackup(bool created)
    {
        if (!created)
        {
            return;
        }

        var properties = new Dictionary<string, object?>(6, StringComparer.Ordinal)
        {
            ["Count"] = 1,
            ["Changed"] = false,
            ["ErrorCode"] = PersistenceErrorCodes.ParseFailed,
            ["Failed"] = false,
            ["Persisted"] = false,
            ["Reason"] = "corrupt_backup_created"
        };

        _logService.Write(
            SettingsEventIds.CorruptBackup,
            LogLevel.Warning,
            LogStatus.Changed,
            PersistenceSummaries.CorruptBackupCreated,
            null,
            SettingsEventIds.Source,
            null,
            properties);
    }

    private bool TryBackupCorruptSettingsFile()
    {
        if (!File.Exists(SettingsFilePath))
        {
            return false;
        }

        string stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        for (int attempt = 0; attempt < CorruptBackupNameAttempts; attempt++)
        {
            string suffix = attempt == 0
                ? string.Empty
                : "-" + attempt.ToString(CultureInfo.InvariantCulture);
            string backupName = string.Concat(
                SettingsFileName,
                CorruptBackupInfix,
                stamp,
                suffix,
                CorruptBackupSuffix);
            string backupPath = Path.Combine(
                Path.GetDirectoryName(SettingsFilePath) ?? string.Empty,
                backupName);

            try
            {
                File.Copy(SettingsFilePath, backupPath, overwrite: false);
                PruneCorruptBackups();
                return true;
            }
            catch (IOException)
            {
                continue;
            }
            catch (UnauthorizedAccessException)
            {
                return false;
            }
            catch (Exception)
            {
                return false;
            }
        }

        return false;
    }

    /// <summary>
    /// Ограничивает накопление резервных копий: по количеству, возрасту и суммарному размеру.
    /// Имена и пути в журнал не попадают, удаление ошибок не прерывает работу менеджера.
    /// </summary>
    private void PruneCorruptBackups()
    {
        try
        {
            string? directory = Path.GetDirectoryName(SettingsFilePath);
            if (string.IsNullOrEmpty(directory))
            {
                return;
            }

            string[] backups = Directory.GetFiles(
                directory,
                SettingsFileName + CorruptBackupInfix + "*" + CorruptBackupSuffix);
            if (backups.Length <= 0)
            {
                return;
            }

            var entries = new List<(string Path, DateTime WrittenUtc, long Bytes)>(backups.Length);
            foreach (string backup in backups)
            {
                try
                {
                    var info = new FileInfo(backup);
                    entries.Add((backup, info.LastWriteTimeUtc, info.Length));
                }
                catch (Exception)
                {
                }
            }

            if (entries.Count == 0)
            {
                return;
            }

            entries.Sort(static (left, right) => right.WrittenUtc.CompareTo(left.WrittenUtc));

            DateTime cutoff = DateTime.UtcNow.AddDays(-CorruptBackupMaxAgeDays);
            long totalBytes = 0;
            for (int index = 0; index < entries.Count; index++)
            {
                bool tooMany = index >= CorruptBackupRetentionCount;
                bool tooOld = entries[index].WrittenUtc < cutoff;
                bool overBudget = totalBytes + entries[index].Bytes > CorruptBackupMaxTotalBytes;
                if (tooMany || tooOld || overBudget)
                {
                    TryDeleteBackup(entries[index].Path);
                    continue;
                }

                totalBytes += entries[index].Bytes;
            }
        }
        catch (Exception)
        {
        }
    }

    private void TryDeleteBackup(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception)
        {
        }
    }

    private void ReportPendingDiscarded(int discarded)
    {
        if (discarded <= 0)
        {
            return;
        }

        var properties = new Dictionary<string, object?>(5, StringComparer.Ordinal)
        {
            ["Count"] = discarded,
            ["Changed"] = false,
            ["Failed"] = true,
            ["Persisted"] = false,
            ["Reason"] = "pending_discarded_on_reload"
        };

        _logService.Write(
            SettingsEventIds.PendingDiscarded,
            LogLevel.Warning,
            LogStatus.Changed,
            "Несохранённые изменения настроек отменены перечитыванием файла настроек",
            null,
            SettingsEventIds.Source,
            null,
            properties);
    }

    private void ReportDirectoryConfigured(string? requested)
    {
        string? effective = ReadEffectiveLogDirectory();
        bool applied = IsLogDirectoryApplied(requested, effective);
        string displayValue = string.IsNullOrWhiteSpace(requested)
            ? string.Empty
            : LogProps.FileName(requested);
        var properties = new Dictionary<string, object?>(8, StringComparer.Ordinal)
        {
            ["Persisted"] = false,
            ["Status"] = applied ? "Succeeded" : "Failed",
            ["Succeeded"] = applied,
            ["Failed"] = !applied,
            ["Reason"] = applied ? "configured" : "log_dir_not_applied",
            ["Key"] = "LogDir",
            ["Value"] = displayValue,
            ["ValueHash"] = PersistenceValueHash.Compute(requested)
        };

        _logService.Write(
            SettingsEventIds.DirectoryConfigured,
            applied ? LogLevel.Info : LogLevel.Warning,
            applied ? LogStatus.Succeeded : LogStatus.Failed,
            applied
                ? "Каталог журналирования сконфигурирован для текущего сеанса"
                : "Запрошенный каталог журналирования не применён, используется каталог по умолчанию",
            null,
            SettingsEventIds.Source,
            null,
            properties);
    }

    private string? ReadEffectiveLogDirectory()
    {
        try
        {
            return _logService.EffectiveLogDirectory;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static bool IsLogDirectoryApplied(string? requested, string? effective)
    {
        if (string.IsNullOrWhiteSpace(effective))
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(requested))
        {
            return true;
        }

        return string.Equals(
            requested.TrimEnd('\\', '/'),
            effective.TrimEnd('\\', '/'),
            StringComparison.OrdinalIgnoreCase);
    }

    private void ReportNormalized(IReadOnlyList<string> removedKeys)
    {
        if (removedKeys.Count == 0)
        {
            return;
        }

        var properties = new Dictionary<string, object?>(4, StringComparer.Ordinal)
        {
            ["Count"] = removedKeys.Count,
            ["Changed"] = true,
            ["Persisted"] = false,
            ["Status"] = "Succeeded"
        };

        _logService.Write(
            SettingsEventIds.Normalized,
            LogLevel.Debug,
            LogStatus.Changed,
            "Из схемы удалены параметры, отсутствующие в актуальной версии",
            null,
            SettingsEventIds.Source,
            null,
            properties);
    }

    /// <summary>
    /// Фиксирует в журнале секции настроек, не связанные ни с одним
    /// зарегистрированным скриптом. Значения не удаляются, только журналируются:
    /// молчаливое хранение маскировало бы незарегистрированный скрипт.
    /// </summary>
    private void ReportProviderMismatch(IReadOnlyList<string> unknownGroups)
    {
        if (unknownGroups.Count == 0)
        {
            return;
        }

        var orderedGroups = new List<string>(unknownGroups);
        orderedGroups.Sort(StringComparer.Ordinal);

        var properties = new Dictionary<string, object?>(5, StringComparer.Ordinal)
        {
            ["Count"] = unknownGroups.Count,
            ["Changed"] = false,
            ["Persisted"] = false,
            ["Status"] = "Skipped",
            ["Group"] = string.Join(";", orderedGroups)
        };

        _logService.Write(
            SettingsEventIds.DefaultsMismatch,
            LogLevel.Warning,
            LogStatus.Skipped,
            "В файле настроек найдены секции, не связанные с зарегистрированными скриптами, значения сохранены без изменений",
            null,
            SettingsEventIds.Source,
            null,
            properties);
    }

    private PersistenceResult ReportDefaultsDeferred(int appliedCount, IReadOnlyList<string> removedKeys)
    {
        var properties = new Dictionary<string, object?>(6, StringComparer.Ordinal)
        {
            ["Count"] = appliedCount,
            ["Changed"] = appliedCount > 0,
            ["ErrorCode"] = PersistenceErrorCodes.DegradedLoad,
            ["Failed"] = true,
            ["Persisted"] = false,
            ["Status"] = "Failed"
        };

        _logService.Write(
            SettingsEventIds.DefaultsDeferred,
            LogLevel.Error,
            LogStatus.Failed,
            PersistenceSummaries.DegradedLoad,
            null,
            SettingsEventIds.Source,
            null,
            properties.With("ErrorCode", PersistenceErrorCodes.DegradedLoad));

        return PersistenceResult.Failed(
            PersistenceErrorCodes.DegradedLoad,
            PersistenceSummaries.DegradedLoad,
            null,
            removedKeys,
            degraded: true,
            source: PersistenceSource.Fallback);
    }
}
