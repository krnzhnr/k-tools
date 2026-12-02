using System;
using System.Collections.Generic;
using System.Linq;

using Microsoft.Win32;

namespace KTools_App.Core;

/// <summary>
/// Класс для интеграции KTools с контекстным меню Windows Проводника.
/// Все комментарии и логи выполнены строго на русском языке.
/// </summary>
public static class ShellIntegration
{
    private const string RootKeyPath = @"Software\Classes\*\shell\KTools";
    private const string FolderKeyPath = @"Software\Classes\Directory\shell\KTools";

    private static readonly Dictionary<string, string> ScriptTagMap = new()
    {
        { AppConstants.ScriptMetadata.VideoProcessorName, "video_encoding" },
        { AppConstants.ScriptMetadata.ContainerConvName, "container_conversion" },
        { AppConstants.ScriptMetadata.MetadataCleanName, "metadata_cleanup" },
        { AppConstants.ScriptMetadata.AudioConverterName, "audio_encoding" },
        { AppConstants.ScriptMetadata.AudioDownmixName, "audio_downmix" },
        { AppConstants.ScriptMetadata.AudioSpeedName, "audio_speed" },
        { AppConstants.ScriptMetadata.AudioSplitName, "audio_channels" },
        { AppConstants.ScriptMetadata.AudioShiftName, "audio_shift" },
        { AppConstants.ScriptMetadata.AudioTransplantName, "audio_transplant" },
        { AppConstants.ScriptMetadata.MuxerName, "mkv_assembly" },
        { AppConstants.ScriptMetadata.StreamMgrName, "stream_management" },
        { AppConstants.ScriptMetadata.StreamReplName, "stream_replacement" },
        { AppConstants.ScriptMetadata.TrackExtrName, "container_demux" },
        { AppConstants.ScriptMetadata.AssToVttName, "subtitles_convert" },
        { AppConstants.ScriptMetadata.SubtitleShiftName, "subtitles_shift" },
        { AppConstants.ScriptMetadata.SpeechRecognitionName, "speech_recognition" },
        { "Загрузка медиа", "media_downloader" }
    };

    /// <summary>
    /// Возвращает код контекстного меню для имени скрипта (ишью #18).
    /// Неизвестные имена преобразуются резервным способом, как при регистрации.
    /// </summary>
    /// <param name="scriptName">Отображаемое имя скрипта.</param>
    /// <returns>Код подпункта меню.</returns>
    public static string GetScriptCode(string scriptName)
    {
        if (scriptName is not null && ScriptTagMap.TryGetValue(scriptName, out string? code))
        {
            return code;
        }

        return (scriptName ?? string.Empty).Replace(" ", "_", StringComparison.Ordinal).ToLowerInvariant();
    }

    /// <summary>
    /// Строит упорядоченный список пунктов меню для имён скриптов (ишью #18).
    /// </summary>
    /// <param name="scriptNames">Отображаемые имена скриптов из реестра.</param>
    /// <returns>Пары имя/код в порядке реестра.</returns>
    public static IReadOnlyList<(string Name, string Code)> ResolveScripts(IEnumerable<string> scriptNames)
    {
        var scripts = new List<(string Name, string Code)>();
        foreach (string name in scriptNames)
        {
            scripts.Add((name, GetScriptCode(name)));
        }

        return scripts;
    }

    /// <summary>
    /// Отбирает пункты меню по выбранным кодам (ишью #18).
    /// Null означает отсутствие выбора — все пункты (поведение до настройки).
    /// Пустой набор означает «не выбран ни один пункт» — Register снимает подразделы.
    /// </summary>
    /// <param name="scripts">Полный список пунктов меню.</param>
    /// <param name="enabledCodes">Выбранные коды; null — все, пусто — ни один.</param>
    /// <returns>Отфильтрованный список в исходном порядке.</returns>
    public static IReadOnlyList<(string Name, string Code)> ApplySelection(
        IReadOnlyList<(string Name, string Code)> scripts,
        IReadOnlyCollection<string>? enabledCodes)
    {
        if (enabledCodes is null)
        {
            return scripts;
        }

        if (enabledCodes.Count == 0)
        {
            return Array.Empty<(string Name, string Code)>();
        }

        var enabled = new HashSet<string>(enabledCodes, StringComparer.Ordinal);
        return scripts.Where(item => enabled.Contains(item.Code)).ToList();
    }

    /// <summary>
    /// Регистрирует KTools в контекстном меню проводника.
    /// </summary>
    /// <param name="exePath">Полный путь к исполняемому файлу приложения.</param>
    /// <param name="scriptNames">Список названий скриптов для добавления в меню.</param>
    public static void Register(string exePath, List<string> scriptNames)
    {
        Register(exePath, scriptNames, enabledCodes: null);
    }

    /// <summary>
    /// Регистрирует выбранные пункты KTools в контекстном меню проводника (ишью #18).
    /// Пустой выбор снимает подразделы, корневые ключи при этом удаляются.
    /// </summary>
    /// <param name="exePath">Полный путь к исполняемому файлу приложения.</param>
    /// <param name="scriptNames">Список названий скриптов для добавления в меню.</param>
    /// <param name="enabledCodes">Выбранные коды пунктов; null — все пункты, пусто — снять подразделы.</param>
    public static void Register(string exePath, List<string> scriptNames, IReadOnlyCollection<string>? enabledCodes)
    {
        IReadOnlyList<(string Name, string Code)> scripts = ApplySelection(ResolveScripts(scriptNames), enabledCodes);

        // Выбрано ничего: подразделы не нужны, остатки прошлых записей удаляются.
        if (scripts.Count == 0)
        {
            Unregister();
            return;
        }

        RegisterForKey(Registry.CurrentUser, RootKeyPath, exePath, scripts);
        RegisterForKey(Registry.CurrentUser, FolderKeyPath, exePath, scripts);
    }

    /// <summary>
    /// Проверяет, требуется ли обновить интеграцию с контекстным меню в реестре.
    /// Возвращает true, если записи отсутствуют или не совпадают с текущими параметрами.
    /// </summary>
    public static bool NeedsUpdate(string exePath, List<string> scriptNames)
    {
        return NeedsUpdate(exePath, scriptNames, enabledCodes: null);
    }

    /// <summary>
    /// Проверяет, требуется ли обновить интеграцию с учётом выбранных пунктов (ишью #18).
    /// </summary>
    public static bool NeedsUpdate(string exePath, List<string> scriptNames, IReadOnlyCollection<string>? enabledCodes)
    {
        IReadOnlyList<(string Name, string Code)> scripts = ApplySelection(ResolveScripts(scriptNames), enabledCodes);

        return NeedsUpdateForKey(Registry.CurrentUser, RootKeyPath, exePath, scripts)
            || NeedsUpdateForKey(Registry.CurrentUser, FolderKeyPath, exePath, scripts);
    }

    private static bool NeedsUpdateForKey(RegistryKey root, string subKeyPath, string exePath, IReadOnlyList<(string Name, string Code)> scripts)
    {
        try
        {
            using var mainKey = root.OpenSubKey(subKeyPath, false);
            // Пунктов не выбрано: желаемое состояние — отсутствие ключей.
            if (scripts.Count == 0)
            {
                return mainKey is not null;
            }

            if (mainKey == null) return true;

            var muiVerb = mainKey.GetValue("MUIVerb") as string;
            if (muiVerb != "Открыть в KTools") return true;

            var extendedKey = mainKey.GetValue("ExtendedSubCommandsKey") as string;
            if (extendedKey != subKeyPath.Replace(@"Software\Classes\", "")) return true;

            var icon = mainKey.GetValue("Icon") as string;
            if (icon != $"\"{exePath}\",0") return true;

            using var shellKey = mainKey.OpenSubKey("shell", false);
            if (shellKey == null) return true;

            var subKeys = shellKey.GetSubKeyNames();
            if (subKeys.Length != scripts.Count) return true;

            for (int i = 0; i < scripts.Count; i++)
            {
                var (name, code) = scripts[i];
                string expectedSubKey = $"{i:D2}_{code}";

                using var scriptKey = shellKey.OpenSubKey(expectedSubKey, false);
                if (scriptKey == null) return true;

                var scriptMui = scriptKey.GetValue("MUIVerb") as string;
                if (scriptMui != name) return true;

                using var commandKey = scriptKey.OpenSubKey("command", false);
                if (commandKey == null) return true;

                var cmdValue = commandKey.GetValue("") as string;
                if (cmdValue != $"\"{exePath}\" --script \"{code}\" \"%1\"") return true;
            }

            return false;
        }
        catch
        {
            return true;
        }
    }

    /// <summary>
    /// Удаляет KTools из контекстного меню проводника.
    /// </summary>
    public static void Unregister()
    {
        UnregisterForKey(Registry.CurrentUser, RootKeyPath);
        UnregisterForKey(Registry.CurrentUser, FolderKeyPath);
    }

    private static void RegisterForKey(RegistryKey root, string subKeyPath, string exePath, IReadOnlyList<(string Name, string Code)> scripts)
    {
        try
        {
            using var mainKey = root.CreateSubKey(subKeyPath, true);
            if (mainKey == null) return;

            mainKey.SetValue("MUIVerb", "Открыть в KTools");
            mainKey.SetValue("ExtendedSubCommandsKey", subKeyPath.Replace(@"Software\Classes\", ""));
            mainKey.SetValue("Icon", $"\"{exePath}\",0");

            using var shellKey = mainKey.CreateSubKey("shell", true);
            if (shellKey == null) return;

            // Очищаем старые записи
            foreach (var name in shellKey.GetSubKeyNames())
            {
                shellKey.DeleteSubKeyTree(name, false);
            }

            // Добавляем новые подразделы
            for (int i = 0; i < scripts.Count; i++)
            {
                var (name, code) = scripts[i];
                string codeWithPrefix = $"{i:D2}_{code}";

                using var scriptKey = shellKey.CreateSubKey(codeWithPrefix, true);
                if (scriptKey == null) continue;

                scriptKey.SetValue("MUIVerb", name);

                using var commandKey = scriptKey.CreateSubKey("command", true);
                if (commandKey == null) continue;

                commandKey.SetValue("", $"\"{exePath}\" --script \"{code}\" \"%1\"");
            }
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"Ошибка записи разделов контекстного меню в реестр: {ex.Message}", ex);
        }
    }

    private static void UnregisterForKey(RegistryKey root, string subKeyPath)
    {
        try
        {
            root.DeleteSubKeyTree(subKeyPath, false);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"Ошибка удаления разделов контекстного меню из реестра: {ex.Message}", ex);
        }
    }
}
