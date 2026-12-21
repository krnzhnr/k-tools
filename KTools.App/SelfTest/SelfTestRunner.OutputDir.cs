// -*- coding: utf-8 -*-
using CommunityToolkit.Mvvm.Messaging;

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
    /// дроп папки с включённым запоминанием (проверяется запись в настройки) и
    /// дроп с выключенным запоминанием (путь не пишется на диск, но обязан жить
    /// в рамках сессии). Конфигурация владельца (ключи обоих скриптов, флаг
    /// запоминания) восстанавливается без остатка.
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
        string rememberKey = WorkPanelViewModel.RememberOutputPathsSettingsKey;

        string dir = Path.Combine(Path.GetTempPath(), $"ktools-outdir-{Environment.ProcessId}");
        bool savedRemember = settingsManager.GetSetting(group, rememberKey, true);
        try
        {
            Directory.CreateDirectory(dir);

            foreach ((string phaseName, bool typedUnfocused, bool rememberEnabled) in new[]
            {
                ("печать без фокуса", true, true),
                ("дроп с запоминанием", false, true),
                ("дроп без запоминания", false, false)
            })
            {
                settingsManager.SetSetting(group, rememberKey, rememberEnabled);
                string? error = await OutputDirSwitchRoundTripAsync(
                    window, navigation, settingsManager, script, second, dir, typedUnfocused, rememberEnabled);
                if (error is not null)
                {
                    return $"{phaseName}: {error}";
                }
            }

            // Тумблер запоминания управляет только записью на диск: его
            // переключение при выставленном пути не трогает поле, а включение
            // записывает текущий путь в настройки.
            return await CheckRememberToggleKeepsPathAsync(
                window, navigation, settingsManager, script, dir);
        }
        finally
        {
            settingsManager.SetSetting(group, rememberKey, savedRemember);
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
    /// Проверяет, что переключение тумблера запоминания не трогает поле
    /// выходного пути в сессии: путь задаётся дропом при выключенном тумблере,
    /// затем тумблер выключается и включается — поле не пустеет, а при
    /// включении текущий путь записывается на диск.
    /// </summary>
    private static async Task<string?> CheckRememberToggleKeepsPathAsync(
        Window window,
        INavigationService navigation,
        ISettingsManager settingsManager,
        AbstractScript script,
        string dir)
    {
        string group = WorkPanelViewModel.DefaultOutputPathSettingsGroup;
        string keyA = WorkPanelViewModel.GetScriptOutputPathKey(script.Name);
        string rememberKey = WorkPanelViewModel.RememberOutputPathsSettingsKey;

        WorkPanel? panel = await OpenWorkPanelAsync(window, navigation, script);
        if (panel is null)
        {
            return $"панель скрипта '{script.Name}' не открылась за отведённое время";
        }

        string originalVm = panel.ViewModel.OutputPath ?? string.Empty;
        string? savedA = settingsManager.GetSetting<string?>(group, keyA, null);
        try
        {
            // Тумблер выключен, путь задан дропом: на диск не пишется.
            settingsManager.SetSetting(group, rememberKey, false);
            panel.ViewModel.OutputPath = dir;

            // Выключение запоминания: запись на диск прекращается, поле не пустеет.
            // Порядок как у реального тумблера: сначала значение в менеджер, затем уведомление.
            WeakReferenceMessenger.Default.Send(new OutputPathRememberingChangedMessage(false));
            string afterDisable = panel.ViewModel.OutputPath ?? string.Empty;
            if (!string.Equals(afterDisable, dir, StringComparison.OrdinalIgnoreCase))
            {
                return $"выключение запоминания очистило выходной путь скрипта '{script.Name}' в сессии";
            }

            // Включение запоминания: текущий путь сразу записывается на диск.
            settingsManager.SetSetting(group, rememberKey, true);
            WeakReferenceMessenger.Default.Send(new OutputPathRememberingChangedMessage(true));
            string persisted = settingsManager.GetSetting<string?>(group, keyA, null) ?? string.Empty;
            if (!string.Equals(persisted, dir, StringComparison.OrdinalIgnoreCase))
            {
                return $"включение запоминания не записало текущий путь скрипта '{script.Name}' в настройки";
            }

            return null;
        }
        finally
        {
            panel.ViewModel.OutputPath = originalVm;
            settingsManager.SetSetting(group, keyA, savedA);
        }
    }

    /// <summary>
    /// Один виток смены скрипта с указанной выходной директорией: путь задаётся
    /// печатью в поле без увода фокуса или дропом папки (тот же вызов модели,
    /// что и в обработчике дропа нижней панели), затем уход на второй скрипт,
    /// возврат и сверка модели.
    /// </summary>
    /// <param name="typedUnfocused">Печать в поле без увода фокуса; иначе дроп.</param>
    /// <param name="rememberEnabled">Включено ли запоминание путей для фазы.</param>
    private static async Task<string?> OutputDirSwitchRoundTripAsync(
        Window window,
        INavigationService navigation,
        ISettingsManager settingsManager,
        AbstractScript script,
        AbstractScript second,
        string dir,
        bool typedUnfocused,
        bool rememberEnabled)
    {
        string group = WorkPanelViewModel.DefaultOutputPathSettingsGroup;
        string keyA = WorkPanelViewModel.GetScriptOutputPathKey(script.Name);
        string keyB = WorkPanelViewModel.GetScriptOutputPathKey(second.Name);

        string? savedA = settingsManager.GetSetting<string?>(group, keyA, null);
        string? savedB = settingsManager.GetSetting<string?>(group, keyB, null);

        WorkPanel? panel = await OpenWorkPanelAsync(window, navigation, script);
        if (panel is null)
        {
            return $"панель скрипта '{script.Name}' не открылась за отведённое время";
        }

        string originalVm = panel.ViewModel.OutputPath ?? string.Empty;
        try
        {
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
                string remembered = rememberEnabled
                    ? "с запоминанием"
                    : "внутрисессионно (тумблер запоминания выключен)";
                return $"выходная директория не пережила смену скрипта '{script.Name}' → '{second.Name}' → '{script.Name}' {remembered}: ожидалось '{dir}', прочитано '{actual}'";
            }

            if (rememberEnabled)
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
                    return $"выходная директория скрипта '{script.Name}' записана в настройки при выключенном запоминании";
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
                }
            }
            finally
            {
                settingsManager.SetSetting(group, keyA, savedA);
                settingsManager.SetSetting(group, keyB, savedB);
            }
        }
    }
}
