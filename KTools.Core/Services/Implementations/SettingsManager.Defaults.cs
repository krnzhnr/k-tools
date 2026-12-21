// -*- coding: utf-8 -*-
using System.Text.Json;

using KTools_App.Services.Contracts;

namespace KTools_App.Core;

public sealed partial class SettingsManager
{
    private const int ErrorSharingViolation = 32;
    private const int ErrorLockViolation = 33;

    private static void SplitCompositeKey(string compositeKey, out string group, out string key)
    {
        int separator = compositeKey.IndexOf('/');
        if (separator <= 0)
        {
            group = compositeKey;
            key = string.Empty;
            return;
        }

        group = compositeKey[..separator];
        key = compositeKey[(separator + 1)..];
    }

    private int ApplyDefaultsNoLock(
        ISettingsDefaultsProvider defaultsProvider,
        out List<string> removedKeys,
        out List<string> unknownGroups)
    {
        removedKeys = new List<string>();
        unknownGroups = new List<string>();
        int applied = 0;
        var knownGroups = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        _lock.EnterWriteLock();
        try
        {
            applied += ApplyGeneralDefaultsNoLock();
            applied += ApplyGeneralRenameDefaultsNoLock();
            applied += ApplyLoggingDefaultsNoLock();
            applied += ApplyUpdatesDefaultsNoLock();
            applied += ApplyScriptDefaultsNoLock(defaultsProvider, knownGroups, removedKeys);
            AppendUnknownScriptGroupsNoLock(knownGroups, unknownGroups);

            if (applied > 0)
            {
                MarkCacheDirty();
            }

            return applied;
        }
        finally
        {
            _lock.ExitWriteLock();
        }
    }

    private int ApplyGeneralDefaultsNoLock()
    {
        int applied = 0;

        // Общие глобальные настройки
        if (SetDefaultIfMissing("General", "OverwriteExisting", false))
        {
            applied++;
        }
        if (SetDefaultIfMissing("General", "DefaultOutputSubfolder", "KTools_Result"))
        {
            applied++;
        }
        if (SetDefaultIfMissing("General", "UseAutoSubfolder", false))
        {
            applied++;
        }
        if (SetDefaultIfMissing("General", "Theme", "Dark"))
        {
            applied++;
        }
        if (SetDefaultIfMissing("General", "BackdropType", "Mica"))
        {
            applied++;
        }
        if (SetDefaultIfMissing("General", "MaxParallelTasks", Math.Max(1, Environment.ProcessorCount / 2)))
        {
            applied++;
        }
        if (SetDefaultIfMissing("General", "EnableParallel", true))
        {
            applied++;
        }
        if (SetDefaultIfMissing("General", "MaxParallelDemuxTasks", Math.Max(1, Environment.ProcessorCount / 2)))
        {
            applied++;
        }
        if (SetDefaultIfMissing("General", "EnableParallelDemux", false))
        {
            applied++;
        }
        if (SetDefaultIfMissing("General", "ClearListOnAdd", false))
        {
            applied++;
        }
        if (SetDefaultIfMissing("General", "RememberOutputPaths", true))
        {
            applied++;
        }
        if (SetDefaultIfMissing("General", "ShowFrameRateBadge", false))
        {
            applied++;
        }
        if (SetDefaultIfMissing("General", "ShowFrameModeBadge", false))
        {
            applied++;
        }
        if (SetDefaultIfMissing("General", "QueueBadgeMode", 0))
        {
            applied++;
        }

        return applied;
    }

    private int ApplyGeneralRenameDefaultsNoLock()
    {
        int applied = 0;

        // Общие глобальные настройки: переименование и шаблоны поиска/замены
        if (SetDefaultIfMissing("General", "RenameEnableRegex", false))
        {
            applied++;
        }
        if (SetDefaultIfMissing("General", "RenameRegexSearch", string.Empty))
        {
            applied++;
        }
        if (SetDefaultIfMissing("General", "RenameRegexReplace", string.Empty))
        {
            applied++;
        }
        if (SetDefaultIfMissing("General", "RenameUseRegex", true))
        {
            applied++;
        }
        if (SetDefaultIfMissing("General", "RenameCaseSensitive", false))
        {
            applied++;
        }
        if (SetDefaultIfMissing("General", "SearchTemplates", SettingsDefaults.GetDefaultSearchTemplates()))
        {
            applied++;
        }
        if (SetDefaultIfMissing("General", "ReplaceTemplates", SettingsDefaults.GetDefaultReplaceTemplates()))
        {
            applied++;
        }

        return applied;
    }

    private int ApplyLoggingDefaultsNoLock()
    {
        int applied = 0;

        // Настройки логирования
        if (SetDefaultIfMissing("Logging", "ShowLogsTab", false))
        {
            applied++;
        }
        if (SetDefaultIfMissing("Logging", "LogDir", string.Empty))
        {
            applied++;
        }

        return applied;
    }

    private int ApplyUpdatesDefaultsNoLock()
    {
        int applied = 0;

        // Настройки обновлений
        if (SetDefaultIfMissing("Updates", "AutoCheckUpdates", true))
        {
            applied++;
        }
        if (SetDefaultIfMissing("Updates", "LastSeenWhatsNewVersion", string.Empty))
        {
            applied++;
        }
        if (SetDefaultIfMissing("Updates", "ShowWhatsNewAfterUpdate", true))
        {
            applied++;
        }
        if (SetDefaultIfMissing("Updates", "IncludePreReleases", IsPreviewBuild))
        {
            applied++;
        }
        if (SetDefaultIfMissing("Debug", "DebugSimulateOldVersion", false))
        {
            applied++;
        }
        if (SetDefaultIfMissing("Debug", "DebugDisableUpdateAction", false))
        {
            applied++;
        }

        return applied;
    }

    private int ApplyScriptDefaultsNoLock(
        ISettingsDefaultsProvider defaultsProvider,
        HashSet<string> knownGroups,
        List<string> removedKeys)
    {
        int applied = 0;

        // Инициализация настроек для каждого скрипта: уровень настроек работает
        // только с абстракцией поставщика и не знает конкретных скриптов.
        foreach (ScriptSettingsDefaults script in defaultsProvider.GetScriptDefaults())
        {
            if (script is null)
            {
                continue;
            }

            ArgumentException.ThrowIfNullOrEmpty(script.ScriptName);

            string groupName = GetSafeGroupName(script.ScriptName);
            knownGroups.Add(groupName);
            foreach (SettingDefaultValue field in script.Fields)
            {
                if (field is null)
                {
                    continue;
                }

                if (SetDefaultIfMissing(groupName, field.Key, field.DefaultValue))
                {
                    applied++;
                }

                if (field.Children != null && field.Children.Count > 0)
                {
                    foreach (SettingDefaultValue child in field.Children)
                    {
                        if (child is null)
                        {
                            continue;
                        }

                        if (SetDefaultIfMissing(groupName, child.Key, child.DefaultValue))
                        {
                            applied++;
                        }
                    }
                }
            }

            // Нормализация настроек: удаление лишних ключей, которых нет в схеме
            applied += RemoveObsoleteScriptKeysNoLock(groupName, script, removedKeys);
        }

        return applied;
    }

    private int RemoveObsoleteScriptKeysNoLock(
        string groupName,
        ScriptSettingsDefaults script,
        List<string> removedKeys)
    {
        int applied = 0;

        if (_cache.TryGetValue(groupName, out var groupDict))
        {
            var validKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (script.KnownKeys.Count > 0)
            {
                // Поставщик перечислил все допустимые ключи скрипта, включая динамические поля
                // энкодеров и кодеков: их значения не должны удаляться при холодном старте.
                foreach (string knownKey in script.KnownKeys)
                {
                    if (!string.IsNullOrEmpty(knownKey))
                    {
                        validKeys.Add(knownKey);
                    }
                }
            }
            else
            {
                CollectDefaultFieldKeys(script, validKeys);
            }

            var keysToRemove = new List<string>();
            foreach (var key in groupDict.Keys)
            {
                if (!validKeys.Contains(key))
                {
                    keysToRemove.Add(key);
                }
            }

            foreach (string key in keysToRemove)
            {
                groupDict.Remove(key);
                removedKeys.Add(groupName + "/" + key);
                applied++;
            }
        }

        return applied;
    }

    /// <summary>
    /// Собирает допустимые ключи из полей значений по умолчанию, когда поставщик
    /// не передал расширенный список ключей (совместимость со старыми провайдерами).
    /// </summary>
    private static void CollectDefaultFieldKeys(ScriptSettingsDefaults script, HashSet<string> validKeys)
    {
        foreach (SettingDefaultValue field in script.Fields)
        {
            if (field is null)
            {
                continue;
            }

            validKeys.Add(field.Key);
            if (field.Children != null && field.Children.Count > 0)
            {
                foreach (SettingDefaultValue child in field.Children)
                {
                    if (child is not null)
                    {
                        validKeys.Add(child.Key);
                    }
                }
            }
        }
    }

    private void AppendUnknownScriptGroupsNoLock(
        HashSet<string> knownGroups,
        List<string> unknownGroups)
    {
        // Секции незарегистрированных скриптов не удаляются (потеря данных),
        // а возвращаются вызывающему коду для фиксации в журнале как mismatch:
        // молчаливое хранение чужих секций маскировало бы отсутствующий скрипт.
        foreach (string cachedGroup in _cache.Keys)
        {
            if (cachedGroup.StartsWith("Script_", StringComparison.OrdinalIgnoreCase)
                && !knownGroups.Contains(cachedGroup))
            {
                unknownGroups.Add(cachedGroup);
            }
        }
    }

    private bool SetDefaultIfMissing(string group, string key, object? value)
    {
        if (HasSetting(group, key))
        {
            return false;
        }

        SetSettingInternal(group, key, value);
        return true;
    }

    private bool HasSetting(string group, string key)
    {
        return _cache.TryGetValue(group, out var groupDict) &&
               groupDict.ContainsKey(key);
    }

    private void SetSettingInternal(string group, string key, object? value)
    {
        if (!_cache.TryGetValue(group, out var groupDict))
        {
            // Единая политика регистра: слот группы регистронезависимый, как схема.
            groupDict = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            _cache[group] = groupDict;
        }

        groupDict[key] = SettingsValueSnapshot.Clone(value)!;
    }

    private static string ClassifyReadError(Exception ex)
    {
        if (IsLockError(ex))
        {
            return PersistenceErrorCodes.FileLocked;
        }

        return ex switch
        {
            JsonException => PersistenceErrorCodes.ParseFailed,
            UnauthorizedAccessException => PersistenceErrorCodes.AccessDenied,
            DirectoryNotFoundException => PersistenceErrorCodes.InvalidPath,
            FileNotFoundException => PersistenceErrorCodes.InvalidPath,
            PathTooLongException => PersistenceErrorCodes.InvalidPath,
            NotSupportedException => PersistenceErrorCodes.InvalidPath,
            ArgumentException => PersistenceErrorCodes.InvalidPath,
            IOException => PersistenceErrorCodes.ReadFailed,
            _ => PersistenceErrorCodes.ReadFailed
        };
    }

    private static string ClassifyPersistenceError(Exception ex)
    {
        if (IsLockError(ex))
        {
            return PersistenceErrorCodes.FileLocked;
        }

        return ex switch
        {
            UnauthorizedAccessException => PersistenceErrorCodes.AccessDenied,
            DirectoryNotFoundException => PersistenceErrorCodes.InvalidPath,
            FileNotFoundException => PersistenceErrorCodes.InvalidPath,
            PathTooLongException => PersistenceErrorCodes.InvalidPath,
            NotSupportedException => PersistenceErrorCodes.InvalidPath,
            ArgumentException => PersistenceErrorCodes.InvalidPath,
            JsonException => PersistenceErrorCodes.SerializeFailed,
            IOException => PersistenceErrorCodes.WriteFailed,
            _ => PersistenceErrorCodes.WriteFailed
        };
    }

    private static bool IsLockError(Exception exception)
    {
        int code = exception.HResult & 0xFFFF;
        return code is ErrorSharingViolation or ErrorLockViolation;
    }
}
