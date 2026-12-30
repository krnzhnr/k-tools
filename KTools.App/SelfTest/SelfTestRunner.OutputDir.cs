// -*- coding: utf-8 -*-
using KTools_App.Core;
using KTools_App.Scripts;
using KTools_App.Services.Contracts;
using KTools_App.UI.Pages;
using KTools_App.ViewModels;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace KTools_App.SelfTest;

internal static partial class SelfTestRunner
{
    /// <summary>
    /// Выходная директория обязана переживать смену скрипта. Три фазы:
    /// печать пути в настоящее поле без увода фокуса (привязка с коммитом по
    /// потере фокуса источник ещё не обновила — как быстрый клик пользователя),
    /// дроп папки с включённым закреплением (проверяется запись в настройки) и
    /// дроп без закрепления (путь не пишется на диск, но обязан жить
    /// в рамках сессии). Конфигурация владельца (ключи обоих скриптов, флаги
    /// закрепления) восстанавливается без остатка.
    /// </summary>
    private static async Task<string?> CheckOutputDirPersistAsync(
        Window window,
        IScriptRegistry registry,
        INavigationService navigation,
        ISettingsManager settingsManager,
        AbstractScript script)
    {
        AbstractScript? second = script is ContainerConversionScript
            ? registry.Scripts.FirstOrDefault(candidate => candidate is VideoEncodingScript)
            : registry.Scripts.FirstOrDefault(candidate => candidate is ContainerConversionScript);
        if (second is null)
        {
            return "в реестре нет второго скрипта для проверки";
        }

        string group = WorkPanelViewModel.DefaultOutputPathSettingsGroup;
        string keyA = WorkPanelViewModel.GetScriptOutputPathKey(script.Name);
        string keyB = WorkPanelViewModel.GetScriptOutputPathKey(second.Name);
        string pinKeyA = WorkPanelViewModel.GetScriptOutputPathPinnedKey(script.Name);
        string pinKeyB = WorkPanelViewModel.GetScriptOutputPathPinnedKey(second.Name);
        string? savedPinA0 = settingsManager.GetSetting<string?>(group, pinKeyA, null);
        string? savedPinB0 = settingsManager.GetSetting<string?>(group, pinKeyB, null);

        string dir = Path.Combine(Path.GetTempPath(), $"ktools-outdir-{Environment.ProcessId}");
        try
        {
            Directory.CreateDirectory(dir);

            foreach ((string phaseName, bool typedUnfocused, bool pinEnabled) in new[]
            {
                ("печать с закреплением", true, true),
                ("дроп с закреплением", false, true),
                ("дроп без закрепления", false, false)
            })
            {
                string? error = await OutputDirSwitchRoundTripAsync(
                    window, navigation, settingsManager, script, second, dir, typedUnfocused, pinEnabled);
                if (error is not null)
                {
                    return $"{phaseName}: {error}";
                }
            }

            // Кнопка-иголка управляет только записью на диск: переключение
            // при выставленном пути не трогает поле, а включение закрепления
            // записывает текущий путь в настройки.
            return await CheckPinToggleKeepsPathAsync(
                window, navigation, settingsManager, script, dir);
        }
        finally
        {
            settingsManager.SetSetting(group, pinKeyA, savedPinA0);
            settingsManager.SetSetting(group, pinKeyB, savedPinB0);
            try
            {
                Directory.Delete(dir, true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    /// <summary>
    /// Проверяет, что переключение кнопки-иголки не трогает поле
    /// выходного пути в сессии: путь задаётся дропом без закрепления,
    /// затем иголка снимается и ставится — поле не пустеет, а при
    /// включении закрепления текущий путь записывается на диск.
    /// </summary>
    private static async Task<string?> CheckPinToggleKeepsPathAsync(
        Window window,
        INavigationService navigation,
        ISettingsManager settingsManager,
        AbstractScript script,
        string dir)
    {
        string group = WorkPanelViewModel.DefaultOutputPathSettingsGroup;
        string keyA = WorkPanelViewModel.GetScriptOutputPathKey(script.Name);
        string pinKeyA = WorkPanelViewModel.GetScriptOutputPathPinnedKey(script.Name);

        WorkPanel? panel = await OpenWorkPanelAsync(window, navigation, script);
        if (panel is null)
        {
            return $"панель скрипта '{script.Name}' не открылась за отведённое время";
        }

        string originalVm = panel.ViewModel.OutputPath ?? string.Empty;
        bool originalPinned = panel.ViewModel.IsOutputPathPinned;
        string? savedA = settingsManager.GetSetting<string?>(group, keyA, null);
        string? savedPin = settingsManager.GetSetting<string?>(group, pinKeyA, null);
        try
        {
            // Пин выключен, путь задан: на диск не пишется.
            panel.ViewModel.IsOutputPathPinned = false;
            panel.ViewModel.OutputPath = dir;

            // Снятие закрепления: запись на диск прекращается, поле не пустеет.
            panel.ViewModel.IsOutputPathPinned = false;
            string afterDisable = panel.ViewModel.OutputPath ?? string.Empty;
            if (!string.Equals(afterDisable, dir, StringComparison.OrdinalIgnoreCase))
            {
                return $"снятие закрепления очистило выходной путь скрипта '{script.Name}' в сессии";
            }

            // Включение закрепления: текущий путь сразу записывается на диск.
            panel.ViewModel.IsOutputPathPinned = true;
            string persisted = settingsManager.GetSetting<string?>(group, keyA, null) ?? string.Empty;
            if (!string.Equals(persisted, dir, StringComparison.OrdinalIgnoreCase))
            {
                return $"включение закрепления не записало текущий путь скрипта '{script.Name}' в настройки";
            }

            return null;
        }
        finally
        {
            panel.ViewModel.OutputPath = originalVm;
            panel.ViewModel.IsOutputPathPinned = originalPinned;
            settingsManager.SetSetting(group, keyA, savedA);
            settingsManager.SetSetting(group, pinKeyA, savedPin);
        }
    }

    /// <summary>
    /// Один виток смены скрипта с указанной выходной директорией: путь задаётся
    /// печатью в поле без увода фокуса или дропом папки (тот же вызов модели,
    /// что и в обработчике дропа нижней панели), затем уход на второй скрипт,
    /// возврат и сверка модели.
    /// </summary>
    /// <param name="typedUnfocused">Печать в поле без увода фокуса; иначе дроп.</param>
    /// <param name="pinEnabled">Включено ли закрепление пути для фазы.</param>
    private static async Task<string?> OutputDirSwitchRoundTripAsync(
        Window window,
        INavigationService navigation,
        ISettingsManager settingsManager,
        AbstractScript script,
        AbstractScript second,
        string dir,
        bool typedUnfocused,
        bool pinEnabled)
    {
        string group = WorkPanelViewModel.DefaultOutputPathSettingsGroup;
        string keyA = WorkPanelViewModel.GetScriptOutputPathKey(script.Name);
        string keyB = WorkPanelViewModel.GetScriptOutputPathKey(second.Name);
        string pinKeyA = WorkPanelViewModel.GetScriptOutputPathPinnedKey(script.Name);
        string pinKeyB = WorkPanelViewModel.GetScriptOutputPathPinnedKey(second.Name);

        string? savedA = settingsManager.GetSetting<string?>(group, keyA, null);
        string? savedB = settingsManager.GetSetting<string?>(group, keyB, null);
        string? savedPinA = settingsManager.GetSetting<string?>(group, pinKeyA, null);
        string? savedPinB = settingsManager.GetSetting<string?>(group, pinKeyB, null);
        string? savedLegacy = settingsManager.GetSetting<string?>(
            group, WorkPanelViewModel.LegacyRememberOutputPathsSettingsKey, null);

        WorkPanel? panel = await OpenWorkPanelAsync(window, navigation, script);
        if (panel is null)
        {
            return $"панель скрипта '{script.Name}' не открылась за отведённое время";
        }

        string originalVm = panel.ViewModel.OutputPath ?? string.Empty;
        bool originalPinned = panel.ViewModel.IsOutputPathPinned;
        try
        {
            // Фазовый контроль пина обязан быть детерминированным: явный per-script
            // ключ важнее legacy-миграции, поэтому снимаем legacy на время фаз.
            // Сброс закреплённого пути ключа скрипта обязателен: пустая запись после
            // очистки поля в предыдущей фазе (маркер «явно очищено») ломает
            // восстановление внутрисессионного пути.
            settingsManager.SetSetting(group, pinKeyA, pinEnabled ? "True" : "False");
            settingsManager.SetSetting(group, pinKeyB, pinEnabled ? "True" : "False");
            settingsManager.SetSetting(group, WorkPanelViewModel.LegacyRememberOutputPathsSettingsKey, (string?)null);
            if (!pinEnabled)
            {
                settingsManager.SetSetting(group, keyA, (string?)null);
                settingsManager.SetSetting(group, keyB, (string?)null);
            }

            panel.ViewModel.IsOutputPathPinned = pinEnabled;

            if (typedUnfocused)
            {
                // Печать пользователя: текст в поле, фокус не уводим. Привязка
                // с коммитом по потере фокуса источник ещё не обновила —
                // как быстрый клик пользователя по другому скрипту.
                TextBox? box = panel.OutputPathBoxForSelfTest;
                if (box is null)
                {
                    return $"панель скрипта '{script.Name}': поле выходной директории не построено";
                }

                box.Focus(FocusState.Programmatic);
                box.Text = dir;
            }
            else
            {
                // Дроп папки на нижнюю панель: тот же вызов модели, что и в
                // обработчике дропа — фокус и текстовое поле ни при чём.
                panel.ViewModel.OutputPath = dir;
            }

            navigation.NavigateTo(typeof(WorkPanel), second);
            if (await WaitForActiveScriptAsync(window, second) is null)
            {
                return $"панель скрипта '{second.Name}' не открылась за отведённое время";
            }

            navigation.NavigateTo(typeof(WorkPanel), script);
            WorkPanel? backPanel = await WaitForActiveScriptAsync(window, script);
            if (backPanel is null)
            {
                return $"возврат на панель скрипта '{script.Name}' не произошёл за отведённое время";
            }

            string actual = backPanel.ViewModel.OutputPath ?? string.Empty;
            if (!string.Equals(actual, dir, StringComparison.OrdinalIgnoreCase))
            {
                string remembered = pinEnabled
                    ? "с закреплением"
                    : "внутрисессионно (закрепление выключено)";
                return $"выходная директория не пережила смену скрипта '{script.Name}' → '{second.Name}' → '{script.Name}' {remembered}: ожидалось '{dir}', прочитано '{actual}'";
            }

            if (pinEnabled)
            {
                string persisted = settingsManager.GetSetting<string?>(group, keyA, null) ?? string.Empty;
                if (!string.Equals(persisted, dir, StringComparison.OrdinalIgnoreCase))
                {
                    return $"выходная директория скрипта '{script.Name}' не записана в настройки";
                }
            }
            else
            {
                string persisted = settingsManager.GetSetting<string?>(group, keyA, null) ?? string.Empty;
                if (string.Equals(persisted, dir, StringComparison.OrdinalIgnoreCase))
                {
                    return $"выходная директория скрипта '{script.Name}' записана в настройки при выключенном закреплении";
                }
            }

            return null;
        }
        finally
        {
            try
            {
                WorkPanel? current = FindDescendant<WorkPanel>(window.Content);
                if (current is not null && ReferenceEquals(current.ViewModel.ActiveScript, script))
                {
                    current.ViewModel.OutputPath = originalVm;
                    current.ViewModel.IsOutputPathPinned = originalPinned;
                }
            }
            finally
            {
                settingsManager.SetSetting(group, keyA, savedA);
                settingsManager.SetSetting(group, keyB, savedB);
                settingsManager.SetSetting(group, pinKeyA, savedPinA);
                settingsManager.SetSetting(group, pinKeyB, savedPinB);
                settingsManager.SetSetting(group, WorkPanelViewModel.LegacyRememberOutputPathsSettingsKey, savedLegacy);
            }
        }
    }
}
