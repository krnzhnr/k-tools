// -*- coding: utf-8 -*-
using KTools_App.Core;
using KTools_App.Services.Contracts;
using KTools_App.UI.Controls;
using KTools_App.UI.Pages;

using Microsoft.UI.Xaml;

namespace KTools_App.SelfTest;

internal static partial class SelfTestRunner
{
    /// <summary>
    /// Проверяет условную видимость: для каждого управляющего параметра берётся
    /// первый зависимый пункт, условие оценивается оракулом, контрол показан ровно
    /// при истинном условии. Всегда покрывается локальное переименование.
    /// </summary>
    private static async Task<string?> CheckSettingsVisibilityAsync(
        WorkPanel panel,
        ISettingsManager settingsManager,
        AbstractScript script,
        string group,
        HashSet<string> touchedKeys,
        SettingsRoundTripOutcome outcome)
    {
        List<(string Controller, SettingField Field)> pairs = CollectVisibilityPairs(script);
        foreach ((string controller, SettingField field) in pairs)
        {
            string? error = await CheckOneVisibilityAsync(
                panel, settingsManager, script, group, controller, field, touchedKeys, outcome);
            if (error is not null)
            {
                return error;
            }
        }

        return null;
    }

    /// <summary>
    /// Собирает представительное подмножество проверок видимости: первый зависимый
    /// пункт для каждого управляющего параметра (не более трёх) плюс локальное
    /// переименование, чьё условие есть у каждого скрипта.
    /// </summary>
    private static List<(string Controller, SettingField Field)> CollectVisibilityPairs(AbstractScript script)
    {
        var pairs = new List<(string Controller, SettingField Field)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (SettingField field in FlattenSettingsFields(script))
        {
            foreach (string controller in VisibilityControllers(field))
            {
                if (controller.StartsWith("LocalRename", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (seen.Add(controller))
                {
                    pairs.Add((controller, field));
                }

                if (pairs.Count >= 3)
                {
                    break;
                }
            }

            if (pairs.Count >= 3)
            {
                break;
            }
        }

        SettingField? renameField = FlattenSettingsFields(script)
            .FirstOrDefault(candidate => candidate.VisibleIfKey is not null
                && candidate.VisibleIfKey.StartsWith("LocalRename", StringComparison.OrdinalIgnoreCase));
        if (renameField?.VisibleIfKey is not null && seen.Add(renameField.VisibleIfKey))
        {
            pairs.Add((renameField.VisibleIfKey, renameField));
        }

        return pairs;
    }

    /// <summary>
    /// Перечисляет управляющие параметры, от которых зависит видимость пункта.
    /// </summary>
    private static IEnumerable<string> VisibilityControllers(SettingField field)
    {
        if (!string.IsNullOrEmpty(field.VisibleIfKey))
        {
            yield return field.VisibleIfKey;
        }

        if (field.VisibilityConditions is not null)
        {
            foreach (SettingVisibilityCondition condition in field.VisibilityConditions)
            {
                yield return condition.Key;
            }
        }
    }

    /// <summary>
    /// Ставит управляющий параметр в показывающее и скрывающее значения (по оракулу
    /// условий) и сверяет видимость контрола, затем возвращает параметр обратно.
    /// </summary>
    private static async Task<string?> CheckOneVisibilityAsync(
        WorkPanel panel,
        ISettingsManager settingsManager,
        AbstractScript script,
        string group,
        string controller,
        SettingField field,
        HashSet<string> touchedKeys,
        SettingsRoundTripOutcome outcome)
    {
        ScriptSettingsControl settingsControl = panel.SettingsControlForSelfTest;
        SettingField? controllerField = FindSchemaField(script, controller);
        if (controllerField is null
            || controllerField.Type is not (SettingType.Checkbox
                or SettingType.Expander
                or SettingType.Combo
                or SettingType.Int
                or SettingType.Float
                or SettingType.Text))
        {
            outcome.Skipped++;
            return null;
        }

        string current = ReadSettingsFieldValue(settingsManager, group, controllerField);

        if (controllerField.Type == SettingType.Checkbox && controllerField.RequiresWarning)
        {
            // Отключение открывает диалог подтверждения: только сверка текущего
            // состояния с оракулом, без переключений.
            settingsControl.ShowSettingsGroupForSelfTest(MainSettingsGroup(field));
            bool expected = SettingConditionEvaluator.IsVisible(field, key => ControllerLiveValue(key));
            FrameworkElement? currentElement = settingsControl.FindSettingElementForSelfTest(field.Key);
            if (currentElement is null)
            {
                if (expected)
                {
                    return $"пункт '{field.Key}' скрипта '{script.Name}' не построен при выполненном условии видимости";
                }

                outcome.Visibility++;
                return null;
            }

            bool actual = currentElement.Visibility == Visibility.Visible;
            if (actual != expected)
            {
                return expected
                    ? $"пункт '{field.Key}' скрипта '{script.Name}' скрыт вопреки выполненному условию видимости"
                    : $"пункт '{field.Key}' скрипта '{script.Name}' показан вопреки невыполненному условию видимости";
            }

            outcome.Visibility++;
            return null;
        }

        string ControllerLiveValue(string key)
        {
            SettingField? other = FindSchemaField(script, key);
            return other is null
                ? CanonicalSettingsValue(settingsManager.GetSetting<object?>(group, key, null))
                : ReadSettingsFieldValue(settingsManager, group, other);
        }

        string? showValue = PickControllerValue(
            settingsControl, settingsManager, script, group, field, controller, controllerField, true);
        string? hideValue = PickControllerValue(
            settingsControl, settingsManager, script, group, field, controller, controllerField, false);

        if (showValue is null || hideValue is null)
        {
            outcome.Skipped++;
            return null;
        }

        touchedKeys.Add(controller);

        settingsControl.ShowSettingsGroupForSelfTest(MainSettingsGroup(controllerField));
        (bool showProceed, string? showError) = await DriveControllerAsync(
            panel, settingsManager, script, group, controllerField, showValue, false);
        if (showError is not null)
        {
            return showError;
        }

        if (!showProceed)
        {
            outcome.Skipped++;
            return null;
        }

        settingsControl.ShowSettingsGroupForSelfTest(MainSettingsGroup(field));
        FrameworkElement? shownElement = settingsControl.FindSettingElementForSelfTest(field.Key);
        if (shownElement is null)
        {
            return $"пункт '{field.Key}' скрипта '{script.Name}' не построен при выполненном условии видимости";
        }

        if (shownElement.Visibility != Visibility.Visible)
        {
            return $"пункт '{field.Key}' скрипта '{script.Name}' скрыт вопреки выполненному условию видимости";
        }

        settingsControl.ShowSettingsGroupForSelfTest(MainSettingsGroup(controllerField));
        (bool hideProceed, string? hideError) = await DriveControllerAsync(
            panel, settingsManager, script, group, controllerField, hideValue, false);
        if (hideError is not null)
        {
            return hideError;
        }

        if (!hideProceed)
        {
            outcome.Skipped++;
            return null;
        }

        settingsControl.ShowSettingsGroupForSelfTest(MainSettingsGroup(field));
        FrameworkElement? hiddenElement = settingsControl.FindSettingElementForSelfTest(field.Key);
        if (hiddenElement is not null && hiddenElement.Visibility != Visibility.Collapsed)
        {
            return $"пункт '{field.Key}' скрипта '{script.Name}' показан вопреки невыполненному условию видимости";
        }

        settingsControl.ShowSettingsGroupForSelfTest(MainSettingsGroup(controllerField));
        (bool restoreProceed, string? restoreError) = await DriveControllerAsync(
            panel, settingsManager, script, group, controllerField, current, true);
        if (restoreError is not null)
        {
            return restoreError;
        }

        if (!restoreProceed)
        {
            outcome.Skipped++;
            return null;
        }

        outcome.Visibility++;
        return null;
    }

    /// <summary>
    /// Находит пункт схемы по ключу среди верхних и дочерних полей.
    /// </summary>
    private static SettingField? FindSchemaField(AbstractScript script, string key)
    {
        return FlattenSettingsFields(script)
            .FirstOrDefault(field => field.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Перечисляет значения-кандидаты управляющего параметра: оба состояния флага,
    /// живые варианты списка, текущее значение для числа и строки.
    /// </summary>
    private static List<string> ControllerCandidates(
        ScriptSettingsControl settingsControl,
        SettingField controllerField,
        string controller,
        string current)
    {
        var candidates = new List<string>();
        switch (controllerField.Type)
        {
            case SettingType.Checkbox:
            case SettingType.Expander:
                candidates.Add("True");
                candidates.Add("False");
                break;
            case SettingType.Combo:
                foreach (string option in settingsControl.GetSettingOptionsForSelfTest(controller))
                {
                    if (!candidates.Contains(option, StringComparer.OrdinalIgnoreCase))
                    {
                        candidates.Add(option);
                    }
                }

                break;
            default:
                candidates.Add(current);
                break;
        }

        return candidates;
    }

    /// <summary>
    /// Сравнивает строки настроек с допуском на «ё/е»: канонические метки
    /// пишутся с «ё», ранее сохранённые — без, приложение считает их равными.
    /// </summary>
    private static bool SettingsTextEquals(string? left, string? right)
    {
        if (string.Equals(left, right, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (left is null || right is null)
        {
            return false;
        }

        return left.Replace('ё', 'е').Replace('Ё', 'Е')
            .Equals(right.Replace('ё', 'е').Replace('Ё', 'Е'), StringComparison.OrdinalIgnoreCase);
    }
}
