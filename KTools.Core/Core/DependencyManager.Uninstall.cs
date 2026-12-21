// -*- coding: utf-8 -*-
using System.Diagnostics;

using KTools_App.Diagnostics;

namespace KTools_App.Core;

public partial class DependencyManager
{
    /// <summary>
    /// Физически удаляет папку зависимости с диска и сбрасывает статус.
    /// </summary>
    public async Task<bool> RemoveDependencyAsync(string key)
    {
        var dep = _registry.FirstOrDefault(d => d.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
        if (dep == null)
        {
            _logService.Write(
                "dependency.remove.unknown_key",
                LogLevel.Error,
                LogStatus.Failed,
                $"Запрошено удаление неизвестной зависимости '{LogRedactor.CompactSafeToken(key)}'",
                source: SourceName,
                properties: LogProps
                    .Create("Key", LogRedactor.CompactSafeToken(key))
                    .With("ErrorCode", "DEPENDENCY_NOT_IN_MANIFEST"));
            return false;
        }

        if (GetBinarySource(key) != BinarySource.Builtin)
        {
            // Свой файл пользователя никогда не удаляется: встроенной папки
            // может не быть, статус пересчитывается по фактическому наличию файла.
            _logService.Write(
                "dependency.remove.custom_source_skipped",
                LogLevel.Info,
                LogStatus.Skipped,
                $"Удаление зависимости '{dep.DisplayName}' пропущено: задан свой источник бинарника",
                source: SourceName,
                properties: LogProps
                    .Create("Key", LogRedactor.CompactSafeToken(dep.Key))
                    .With("ErrorCode", "BINARY_SOURCE_CUSTOM"));
            RefreshAllStatuses();
            return true;
        }

        _logService.Write(
            "dependency.remove.started",
            LogLevel.Info,
            LogStatus.Running,
            $"Начато удаление зависимости '{dep.DisplayName}'",
            source: SourceName,
            properties: LogProps
                .Create("Key", LogRedactor.CompactSafeToken(dep.Key))
                .With("Group", dep.DisplayName));

        if (key.Equals("eac3to_decoders", StringComparison.OrdinalIgnoreCase))
        {
            await UninstallEac3toDecodersAsync(dep);
        }

        // Удаление папок с диска и сброс кэшей версий
        return RemoveDependencyFolders(key, dep);
    }

    /// <summary>
    /// Снимает декодеры eac3to: официальным деинсталлятором, при его отсутствии — резервным сценарием.
    /// </summary>
    /// <param name="dep">Описание зависимости из реестра.</param>
    private async Task UninstallEac3toDecodersAsync(DependencyInfo dep)
    {
        _logService.Write(
            "dependency.eac3to_decoders.uninstall_started",
            LogLevel.Info,
            LogStatus.Running,
            "Удаление декодеров eac3to: используется оригинальный деинсталлятор из реестра",
            source: SourceName,
            properties: LogProps.Create("Key", LogRedactor.CompactSafeToken(dep.Key)));

        if (!await TryRunOfficialEac3toUninstallerAsync(dep))
        {
            await RunEac3toFallbackUninstallAsync(dep);
        }
    }

    /// <summary>
    /// Запускает официальный деинсталлятор декодеров eac3to из реестра с повышением прав.
    /// </summary>
    /// <param name="dep">Описание зависимости из реестра.</param>
    /// <returns>true, если деинсталлятор отработал; иначе false — нужен резервный сценарий.</returns>
    private async Task<bool> TryRunOfficialEac3toUninstallerAsync(DependencyInfo dep)
    {
        try
        {
            string? uninstallStr = GetEac3toDecodersUninstallString();
            if (!string.IsNullOrEmpty(uninstallStr))
            {
                string exePath = uninstallStr.Trim().Trim('"');
                if (File.Exists(exePath))
                {
                    _logService.Write(
                        "dependency.eac3to_decoders.uninstaller_started",
                        LogLevel.Debug,
                        LogStatus.Running,
                        "Запущен оригинальный деинсталлятор декодеров eac3to в тихом режиме",
                        source: SourceName,
                        properties: LogProps
                            .Create("Key", LogRedactor.CompactSafeToken(dep.Key))
                            .With("FileName", LogProps.FileName(exePath))
                            .With("IsAdmin", true));
                    // Ишью 84: повышение прав обосновано — официальный деинсталлятор чистит
                    // системные фильтры и реестр HKLM. Запуск только по явному действию
                    // пользователя (удаление компонента), событие логируется с IsAdmin.
                    var startInfo = new ProcessStartInfo
                    {
                        FileName = exePath,
                        Arguments = "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART",
                        UseShellExecute = true,
                        Verb = "runas"
                    };
                    using var process = Process.Start(startInfo);
                    if (process != null)
                    {
                        await process.WaitForExitAsync();
                        _logService.Write(
                            "dependency.eac3to_decoders.uninstaller_completed",
                            LogLevel.Debug,
                            LogStatus.Succeeded,
                            "Деинсталлятор декодеров eac3to завершил работу",
                            source: SourceName,
                            properties: LogProps
                                .Create("Key", LogRedactor.CompactSafeToken(dep.Key))
                                .With("ExitCode", process.ExitCode));
                        return true;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _logService.Write(
                "dependency.eac3to_uninstall_failed",
                LogLevel.Error,
                LogStatus.Failed,
                "Ошибка при вызове официального деинсталлятора eac3to",
                ex,
                "DependencyManager",
                properties: LogProps
                    .Create("Key", LogRedactor.CompactSafeToken(dep.Key))
                    .With("Tool", "eac3to_decoders")
                    .With("ErrorCode", "EAC3TO_UNINSTALLER_FAILED"));
        }

        return false;
    }

    /// <summary>
    /// Удаляет декодеры eac3to резервным сценарием: снимает фильтры, файлы и ветки реестра.
    /// </summary>
    /// <param name="dep">Описание зависимости из реестра.</param>
    private async Task RunEac3toFallbackUninstallAsync(DependencyInfo dep)
    {
        _logService.Write(
            "dependency.eac3to_decoders.uninstaller_fallback",
            LogLevel.Warning,
            LogStatus.RetryScheduled,
            "Официальный деинсталлятор декодеров eac3to недоступен, применяется резервная ручная деинсталляция",
            source: SourceName,
            properties: LogProps
                .Create("Key", LogRedactor.CompactSafeToken(dep.Key))
                .With("ErrorCode", "EAC3TO_UNINSTALLER_UNAVAILABLE")
                .With("Retryable", true));
        string tempBatPath = Path.Combine(Path.GetTempPath(), $"uninstall_eac3to_decoders_{Guid.NewGuid():N}.bat");
        try
        {
            var commands = new List<string>
            {
                "@echo off",
                "chcp 65001 > nul",
                "",
                ":: Разрегистрация DirectShow-фильтров из SysWOW64",
                "if exist \"%SystemRoot%\\SysWOW64\\NeAudio2.ax\" \"%SystemRoot%\\SysWOW64\\regsvr32.exe\" /u /s \"%SystemRoot%\\SysWOW64\\NeAudio2.ax\"",
                "if exist \"%SystemRoot%\\SysWOW64\\ASAudioHD.ax\" \"%SystemRoot%\\SysWOW64\\regsvr32.exe\" /u /s \"%SystemRoot%\\SysWOW64\\ASAudioHD.ax\"",
                "if exist \"%SystemRoot%\\SysWOW64\\CinemasterAudio.dll\" \"%SystemRoot%\\SysWOW64\\regsvr32.exe\" /u /s \"%SystemRoot%\\SysWOW64\\CinemasterAudio.dll\"",
                "",
                ":: Разрегистрация DirectShow-фильтров из System32",
                "if exist \"%SystemRoot%\\System32\\NeAudio2.ax\" \"%SystemRoot%\\System32\\regsvr32.exe\" /u /s \"%SystemRoot%\\System32\\NeAudio2.ax\"",
                "if exist \"%SystemRoot%\\System32\\ASAudioHD.ax\" \"%SystemRoot%\\System32\\regsvr32.exe\" /u /s \"%SystemRoot%\\System32\\ASAudioHD.ax\"",
                "if exist \"%SystemRoot%\\System32\\CinemasterAudio.dll\" \"%SystemRoot%\\System32\\regsvr32.exe\" /u /s \"%SystemRoot%\\System32\\CinemasterAudio.dll\"",
                "",
                ":: Удаление специфичных файлов декодеров из SysWOW64",
                "if exist \"%SystemRoot%\\SysWOW64\\NeAudio2.ax\" del /f /q \"%SystemRoot%\\SysWOW64\\NeAudio2.ax\"",
                "if exist \"%SystemRoot%\\SysWOW64\\NeDtsDec.dll\" del /f /q \"%SystemRoot%\\SysWOW64\\NeDtsDec.dll\"",
                "if exist \"%SystemRoot%\\SysWOW64\\NeEacDec.dll\" del /f /q \"%SystemRoot%\\SysWOW64\\NeEacDec.dll\"",
                "if exist \"%SystemRoot%\\SysWOW64\\AdvrCntr2.dll\" del /f /q \"%SystemRoot%\\SysWOW64\\AdvrCntr2.dll\"",
                "if exist \"%SystemRoot%\\SysWOW64\\ASAudioHD.ax\" del /f /q \"%SystemRoot%\\SysWOW64\\ASAudioHD.ax\"",
                "if exist \"%SystemRoot%\\SysWOW64\\checkactivate.dll\" del /f /q \"%SystemRoot%\\SysWOW64\\checkactivate.dll\"",
                "if exist \"%SystemRoot%\\SysWOW64\\MagCore.dll\" del /f /q \"%SystemRoot%\\SysWOW64\\MagCore.dll\"",
                "if exist \"%SystemRoot%\\SysWOW64\\MagPCMac.dll\" del /f /q \"%SystemRoot%\\SysWOW64\\MagPCMac.dll\"",
                "if exist \"%SystemRoot%\\SysWOW64\\MagUIEngine.dll\" del /f /q \"%SystemRoot%\\SysWOW64\\MagUIEngine.dll\"",
                "if exist \"%SystemRoot%\\SysWOW64\\MagUIInter.dll\" del /f /q \"%SystemRoot%\\SysWOW64\\MagUIInter.dll\"",
                "if exist \"%SystemRoot%\\SysWOW64\\dtsdecoderdll.dll\" del /f /q \"%SystemRoot%\\SysWOW64\\dtsdecoderdll.dll\"",
                "if exist \"%SystemRoot%\\SysWOW64\\CinemasterAudio.dll\" del /f /q \"%SystemRoot%\\SysWOW64\\CinemasterAudio.dll\"",
                "",
                ":: Удаление специфичных файлов декодеров из System32",
                "if exist \"%SystemRoot%\\System32\\NeAudio2.ax\" del /f /q \"%SystemRoot%\\System32\\NeAudio2.ax\"",
                "if exist \"%SystemRoot%\\System32\\NeDtsDec.dll\" del /f /q \"%SystemRoot%\\System32\\NeDtsDec.dll\"",
                "if exist \"%SystemRoot%\\System32\\NeEacDec.dll\" del /f /q \"%SystemRoot%\\System32\\NeEacDec.dll\"",
                "if exist \"%SystemRoot%\\System32\\AdvrCntr2.dll\" del /f /q \"%SystemRoot%\\System32\\AdvrCntr2.dll\"",
                "if exist \"%SystemRoot%\\System32\\ASAudioHD.ax\" del /f /q \"%SystemRoot%\\System32\\ASAudioHD.ax\"",
                "if exist \"%SystemRoot%\\System32\\checkactivate.dll\" del /f /q \"%SystemRoot%\\System32\\checkactivate.dll\"",
                "if exist \"%SystemRoot%\\System32\\MagCore.dll\" del /f /q \"%SystemRoot%\\System32\\MagCore.dll\"",
                "if exist \"%SystemRoot%\\System32\\MagPCMac.dll\" del /f /q \"%SystemRoot%\\System32\\MagPCMac.dll\"",
                "if exist \"%SystemRoot%\\System32\\MagUIEngine.dll\" del /f /q \"%SystemRoot%\\System32\\MagUIEngine.dll\"",
                "if exist \"%SystemRoot%\\System32\\MagUIInter.dll\" del /f /q \"%SystemRoot%\\System32\\MagUIInter.dll\"",
                "if exist \"%SystemRoot%\\System32\\dtsdecoderdll.dll\" del /f /q \"%SystemRoot%\\System32\\dtsdecoderdll.dll\"",
                "if exist \"%SystemRoot%\\System32\\CinemasterAudio.dll\" del /f /q \"%SystemRoot%\\System32\\CinemasterAudio.dll\"",
                "",
                ":: Удаление файлов из директории Windows",
                "if exist \"%SystemRoot%\\neroAacEnc.exe\" del /f /q \"%SystemRoot%\\neroAacEnc.exe\"",
                "if exist \"%SystemRoot%\\surcode\" rd /s /q \"%SystemRoot%\\surcode\"",
                "",
                ":: Очистка разделов реестра",
                "reg delete \"HKLM\\SOFTWARE\\Ahead\\Installation\\Families\\Nero 7\" /f >nul 2>&1",
                "reg delete \"HKLM\\SOFTWARE\\Ahead\\Installation\\Families\\Plugins\" /f >nul 2>&1",
                "reg delete \"HKLM\\SOFTWARE\\Sonic\\CommonMPEGDecoders\\4.2\\AudioDecoder\" /f >nul 2>&1",
                "reg delete \"HKLM\\SOFTWARE\\Minnetonka Audio Software\\SurCode DVD-DTS\" /f >nul 2>&1",
                "reg delete \"HKLM\\SOFTWARE\\WOW6432Node\\Microsoft\\Windows\\CurrentVersion\\Uninstall\\{167887DA-6C4F-4265-8139-8750A543FD52}_is1\" /f >nul 2>&1",
                "reg delete \"HKLM\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Uninstall\\{167887DA-6C4F-4265-8139-8750A543FD52}_is1\" /f >nul 2>&1"
            };

            File.WriteAllLines(tempBatPath, commands, System.Text.Encoding.ASCII);

            _logService.Write(
                "dependency.eac3to_decoders.manual_uninstall_started",
                LogLevel.Debug,
                LogStatus.Running,
                "Запущен резервный сценарий удаления декодеров eac3to с повышением прав",
                source: SourceName,
                properties: LogProps
                    .Create("Key", LogRedactor.CompactSafeToken(dep.Key))
                    .With("FileName", LogProps.FileName(tempBatPath))
                    .With("IsAdmin", true));
            // Ишью 84: повышение прав обосновано — резервная чистка системных фильтров
            // (System32/SysWOW64) и веток HKLM без официального деинсталлятора.
            // Запуск только по явному действию пользователя, скрипт генерируется
            // локально (не скачивается), событие логируется с IsAdmin.
            var startInfo = new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/c \"{tempBatPath}\"",
                UseShellExecute = true,
                Verb = "runas",
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            };

            using var process = Process.Start(startInfo);
            if (process != null)
            {
                await process.WaitForExitAsync();
                _logService.Write(
                    "dependency.eac3to_decoders.manual_uninstall_completed",
                    LogLevel.Debug,
                    LogStatus.Succeeded,
                    "Резервное удаление декодеров eac3to завершено",
                    source: SourceName,
                    properties: LogProps
                        .Create("Key", LogRedactor.CompactSafeToken(dep.Key))
                        .With("ExitCode", process.ExitCode));
            }
            else
            {
                throw new InvalidOperationException("Не удалось запустить процесс удаления.");
            }
        }
        catch (Exception ex)
        {
            _logService.Write(
                "dependency.nero_fallback_removal_failed",
                LogLevel.Error,
                LogStatus.Failed,
                "Ошибка при резервном удалении декодеров Nero",
                ex,
                "DependencyManager",
                properties: LogProps
                    .Create("Key", LogRedactor.CompactSafeToken(dep.Key))
                    .With("Tool", "eac3to_decoders")
                    .With("ErrorCode", "NERO_FALLBACK_REMOVAL_FAILED"));
        }
        finally
        {
            if (File.Exists(tempBatPath))
            {
                try { File.Delete(tempBatPath); } catch { /* Игнорируем ошибки удаления временного файла */ }
            }
        }
    }

    /// <summary>
    /// Удаляет папки зависимости с диска (текущую и оставшуюся от миграции) и сбрасывает кэши версий.
    /// </summary>
    /// <param name="key">Уникальный ключ зависимости.</param>
    /// <param name="dep">Описание зависимости из реестра.</param>
    /// <returns>true, если папка удалена или её не было; false — удалить не удалось.</returns>
    private bool RemoveDependencyFolders(string key, DependencyInfo dep)
    {
        string folderPath = Path.Combine(BinDir, dep.Subfolder);
        // Переходный период миграции (ишью 46): файлы могли остаться в каталоге
        // установки (<exe>\bin), пока канонический каталог уже используется.
        // Удаляем обе папки, чтобы статус «Компонентов» не расходился с диском
        // («показывает установлено, а удалить не даёт»).
        string legacyFolderPath = Path.Combine(_pathManager.GetBaseDirectory(), "bin", dep.Subfolder);
        bool legacyDiffers = !PathsEqual(folderPath, legacyFolderPath);
        lock (_cachedVersions)
        {
            _cachedVersions.Remove(key);
            if (key.Equals("ffmpeg", StringComparison.OrdinalIgnoreCase))
            {
                _cachedVersions.Remove("qaac");
            }
        }
        InvalidatePersistentCachedVersion(key);
        if (key.Equals("ffmpeg", StringComparison.OrdinalIgnoreCase))
        {
            InvalidatePersistentCachedVersion("qaac");
        }
        lock (_updatesAvailable)
        {
            _updatesAvailable[key] = false;
        }

        bool canonicalExists = Directory.Exists(folderPath);
        bool legacyExists = legacyDiffers && Directory.Exists(legacyFolderPath);
        if (!canonicalExists && !legacyExists)
        {
            _logService.Write(
                "dependency.folder_missing",
                LogLevel.Warning,
                LogStatus.Skipped,
                $"Папка зависимости '{dep.DisplayName}' не обнаружена на диске, статус сброшен в NotInstalled",
                null,
                "DependencyManager",
                properties: new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["Key"] = key,
                    ["ErrorCode"] = "folder-missing"
                });
            SetStatus(key, DependencyStatus.NotInstalled);
            return true;
        }

        // Legacy-остаток удаляем только при побайтовой идентичности дереву назначения:
        // расходящиеся файлы (например, конфликт после миграции) молча не трём —
        // это скачанные данные пользователя, а не мусор.
        bool legacyMatches = canonicalExists && legacyExists && TreesIdentical(legacyFolderPath, folderPath);
        if (canonicalExists && legacyExists && !legacyMatches)
        {
            _logService.Write(
                "dependency.remove.legacy_diverged",
                LogLevel.Warning,
                LogStatus.Skipped,
                $"В каталоге установки остались отличающиеся файлы зависимости '{dep.DisplayName}', удалена только копия из LocalAppData",
                null,
                "DependencyManager",
                properties: LogProps
                    .Create("Key", LogRedactor.CompactSafeToken(dep.Key))
                    .With("Group", dep.DisplayName)
                    .With("Retryable", true));
        }

        try
        {
            if (canonicalExists)
            {
                Directory.Delete(folderPath, true);
            }

            if (legacyExists && (!canonicalExists || legacyMatches))
            {
                Directory.Delete(legacyFolderPath, true);
                _logService.Write(
                    "dependency.remove.legacy_cleaned",
                    LogLevel.Info,
                    LogStatus.Succeeded,
                    $"Удалён остаток зависимости '{dep.DisplayName}' из каталога установки",
                    source: SourceName,
                    properties: LogProps
                        .Create("Key", LogRedactor.CompactSafeToken(dep.Key))
                        .With("Group", dep.DisplayName));
            }

            if (legacyExists && canonicalExists && !legacyMatches)
            {
                _logService.Write(
                    "dependency.folder_removal_failed",
                    LogLevel.Warning,
                    LogStatus.Skipped,
                    $"Не удалось полностью удалить зависимость '{dep.DisplayName}': в каталоге установки остались отличающиеся файлы",
                    null,
                    "DependencyManager",
                    properties: LogProps
                        .Create("Key", LogRedactor.CompactSafeToken(dep.Key))
                        .With("Group", dep.DisplayName)
                        .With("ErrorCode", "DEPENDENCY_LEGACY_DIVERGED"));
                RefreshAllStatuses();
                return false;
            }

            _logService.Write(
                "dependency.remove.completed",
                LogLevel.Info,
                LogStatus.Succeeded,
                $"Папка зависимости '{dep.DisplayName}' удалена с диска",
                source: SourceName,
                properties: LogProps
                    .Create("Key", LogRedactor.CompactSafeToken(dep.Key))
                    .With("Group", dep.DisplayName)
                    .With("Verified", true));
            SetStatus(key, DependencyStatus.NotInstalled);
            return true;
        }
        catch (Exception ex)
        {
            _logService.Write(
                "dependency.folder_removal_failed",
                LogLevel.Error,
                LogStatus.Failed,
                $"Не удалось удалить папку зависимости '{dep.DisplayName}'",
                ex,
                "DependencyManager",
                properties: LogProps
                    .Create("Key", LogRedactor.CompactSafeToken(dep.Key))
                    .With("Group", dep.DisplayName)
                    .With("ErrorCode", "DEPENDENCY_FOLDER_REMOVAL_FAILED"));
            SetStatus(key, DependencyStatus.Error);
            return false;
        }
    }

    /// <summary>
    /// Ищет строку деинсталляции eac3to Decoder Pack в реестре Windows.
    /// </summary>
    private static string? GetEac3toDecodersUninstallString()
    {
        string[] registryPaths = new[]
        {
            @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall",
            @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall"
        };

        foreach (var path in registryPaths)
        {
            try
            {
                using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(path);
                if (key == null) continue;

                // Сначала пробуем прямой поиск по известному GUID инсталлятора
                using var subKeyGuid = key.OpenSubKey("{167887DA-6C4F-4265-8139-8750A543FD52}_is1");
                if (subKeyGuid != null)
                {
                    var val = subKeyGuid.GetValue("UninstallString")?.ToString();
                    if (!string.IsNullOrEmpty(val)) return val;
                }

                // Резервный поиск по DisplayName в цикле
                foreach (var subKeyName in key.GetSubKeyNames())
                {
                    try
                    {
                        using var subKey = key.OpenSubKey(subKeyName);
                        if (subKey == null) continue;

                        var displayName = subKey.GetValue("DisplayName")?.ToString();
                        if (displayName != null && displayName.Contains("eac3to Decoder Pack", StringComparison.OrdinalIgnoreCase))
                        {
                            var val = subKey.GetValue("UninstallString")?.ToString();
                            if (!string.IsNullOrEmpty(val)) return val;
                        }
                    }
                    catch { /* Игнорируем ошибки доступа к отдельным разделам */ }
                }
            }
            catch { /* Игнорируем ошибки доступа к ветке реестра */ }
        }
        return null;
    }
}
