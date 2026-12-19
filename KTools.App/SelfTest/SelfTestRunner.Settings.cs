// -*- coding: utf-8 -*-
using System.Diagnostics;
using System.Globalization;
using System.Text;

using KTools_App.Core;
using KTools_App.Scripts;
using KTools_App.Services.Contracts;
using KTools_App.UI.Controls;
using KTools_App.UI.Pages;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace KTools_App.SelfTest;

internal static partial class SelfTestRunner
{
    /// <summary>
    /// Схемный обход настроек всех скриптов реестра: вкладка настроек строится
    /// без пустот, каждый пункт схемы меняет значение через живой контрол
    /// (проверяется настоящий путь обработки, а не геттер), условная видимость
    /// соответствует условию, снапшот восстанавливается без остатка.
    /// Временные файлы не создаются, изменений настроек пользователя не остаётся.
    /// </summary>
    private static async Task<string?> CheckSettingsRoundTripAsync(
        Window window,
        IScriptRegistry registry,
        INavigationService navigation,
        ISettingsManager settingsManager,
        AbstractScript smokeScript,
        bool full,
        SettingsRoundTripOutcome outcome)
    {
        // Полный обход — все скрипты со схемой (минуты); по умолчанию —
        // представительное подмножество: экспандеры с дочерними полями,
        // списки с legacy-метками, динамическая схема кодеков, смоук-скрипт.
        List<AbstractScript> targets = registry.Scripts
            .Where(script => (script.GetFullSettingsSchema()?.Count ?? 0) > 0)
            .Where(script => full
                || ReferenceEquals(script, smokeScript)
                || script is MkvAssemblyScript
                || script is SubtitleShiftScript
                || script is VideoEncodingScript)
            .ToList();
        if (targets.Count == 0)
        {
            return "в реестре нет скриптов со схемой настроек";
        }

        foreach (AbstractScript script in targets)
        {
            string? error = await CheckOneScriptSettingsAsync(window, navigation, settingsManager, script, outcome);
            if (error is not null)
            {
                return error;
            }
        }

        outcome.Scripts = targets.Count;
        return null;
    }

    /// <summary>
    /// Обходит настройки одного скрипта: снапшот, открытие вкладки, проверка
    /// непустоты, переключение каждого пункта схемы через живой контрол,
    /// проверка условной видимости, восстановление снапшота со сверкой.
    /// </summary>
    private static async Task<string?> CheckOneScriptSettingsAsync(
        Window window,
        INavigationService navigation,
        ISettingsManager settingsManager,
        AbstractScript script,
        SettingsRoundTripOutcome outcome)
    {
        WorkPanel? panel = await OpenWorkPanelAsync(window, navigation, script);
        if (panel is null)
        {
            return $"панель скрипта '{script.Name}' не открылась";
        }

        string group = settingsManager.GetSafeGroupName(script.Name);
        Dictionary<string, object> snapshot = settingsManager.GetAllSettingsInGroup(group);

        // Ключи, ни разу не записанные (дефолты схемы не сидированы), читаются
        // как дефолты: фиксируем их в снапшоте, чтобы восстановление приводило
        // состояние к исходному, а не падало на «новом» ключе.
        foreach (SettingField schemaField in FlattenSettingsFields(script))
        {
            if (!snapshot.ContainsKey(schemaField.Key))
            {
                snapshot[schemaField.Key] = schemaField.DefaultValue;
            }
        }

        panel.SelectTab("settings");

        ScriptSettingsControl settingsControl = panel.SettingsControlForSelfTest;
        bool built = await WaitUntilAsync(
            () => settingsControl.IsSettingsUIBuiltForSelfTest,
            SettingsUiTimeout);
        if (!built)
        {
            return $"вкладка настроек скрипта '{script.Name}' не построилась за отведённое время";
        }

        if (settingsControl.SettingsControlCountForSelfTest == 0)
        {
            return $"вкладка настроек скрипта '{script.Name}' пуста";
        }

        if (!string.Equals(settingsControl.SettingsGroupForSelfTest, group, StringComparison.Ordinal))
        {
            return $"контрол настроек скрипта '{script.Name}' работает с чужой группой настроек";
        }

        // Пауза на раскладку: шаблоны контролов применяются проходом компоновки,
        // программный ввод до него обрабатывается не полностью (прецедент — пауза
        // в проверке переходов между панелью и главной).
        await Task.Delay(500);

        var doneKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var touchedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        string? roundTripError;
        try
        {
            roundTripError = await RoundTripAllFieldsAsync(
                panel, settingsManager, script, group, doneKeys, touchedKeys, outcome);
            if (roundTripError is null)
            {
                roundTripError = await CheckSettingsVisibilityAsync(
                    panel, settingsManager, script, group, touchedKeys, outcome);
            }
        }
        finally
        {
            // Сбой обхода не оставляет переключённых тестовых значений: снапшот
            // возвращается в менеджер и на диск даже при ошибке, иначе один
            // красный смоук портил бы настройки владельца.
            foreach (string key in touchedKeys)
            {
                if (snapshot.TryGetValue(key, out object? original))
                {
                    settingsManager.SetSetting(group, key, original);
                }
            }

            _ = settingsManager.SaveSettings();
        }

        if (roundTripError is not null)
        {
            return roundTripError;
        }

        foreach (string key in touchedKeys)
        {
            if (!snapshot.TryGetValue(key, out object? original))
            {
                return $"у скрипта '{script.Name}' появился новый ключ '{key}' без значения в снапшоте";
            }

            settingsManager.SetSetting(group, key, original);
        }

        PersistenceResult saveResult = settingsManager.SaveSettings();
        if (saveResult.IsFailure)
        {
            return $"снапшот настроек скрипта '{script.Name}' не записан на диск";
        }

        Dictionary<string, object> after = settingsManager.GetAllSettingsInGroup(group);
        if (after.Count != snapshot.Count)
        {
            return $"после восстановления у скрипта '{script.Name}' {after.Count} записей вместо {snapshot.Count}";
        }

        foreach (KeyValuePair<string, object> pair in snapshot)
        {
            if (!after.TryGetValue(pair.Key, out object? restored)
                || !string.Equals(
                    CanonicalSettingsValue(pair.Value),
                    CanonicalSettingsValue(restored),
                    StringComparison.Ordinal))
            {
                return $"ключ '{pair.Key}' скрипта '{script.Name}' не восстановлен из снапшота";
            }
        }

        return null;
    }

    /// <summary>
    /// Переключает каждый пункт схемы через живой контрол и возвращает обратно.
    /// Поля обрабатываются повкладочно (скрытая вкладка не принимает ввод),
    /// после пересборки дерева (смена энкодера) схема перечитывается, уже
    /// проверенные ключи повторно не трогаются.
    /// </summary>
    private static async Task<string?> RoundTripAllFieldsAsync(
        WorkPanel panel,
        ISettingsManager settingsManager,
        AbstractScript script,
        string group,
        HashSet<string> doneKeys,
        HashSet<string> touchedKeys,
        SettingsRoundTripOutcome outcome)
    {
        while (true)
        {
            List<SettingField> pending = FlattenSettingsFields(script)
                .Where(field => !doneKeys.Contains(field.Key))
                .ToList();
            if (pending.Count == 0)
            {
                return null;
            }

            int generation = panel.SettingsControlForSelfTest.SettingsBuildGenerationForSelfTest;
            bool restarted = false;
            foreach (IGrouping<string, SettingField> tabGroup in pending.GroupBy(MainSettingsGroup))
            {
                panel.SettingsControlForSelfTest.ShowSettingsGroupForSelfTest(tabGroup.Key);
                foreach (SettingField field in tabGroup)
                {
                    doneKeys.Add(field.Key);
                    string? error = await RoundTripSettingsFieldAsync(
                        panel, settingsManager, script, group, field, touchedKeys, outcome);
                    if (error is not null)
                    {
                        return error;
                    }

                    if (panel.SettingsControlForSelfTest.SettingsBuildGenerationForSelfTest != generation)
                    {
                        restarted = true;
                        break;
                    }
                }

                if (restarted)
                {
                    break;
                }
            }
        }
    }

    /// <summary>
    /// Возвращает имя главной группы настроек (часть до двоеточия): поля одной
    /// вкладки обрабатываются вместе, чтобы вкладка не переключалась на каждое поле.
    /// </summary>
    private static string MainSettingsGroup(SettingField field)
    {
        string[] parts = field.Group.Split(':', 2);
        return parts.Length > 0 ? parts[0] : string.Empty;
    }

    /// <summary>
    /// Проверяет видимость элемента вместе со всеми предками: поле скрытой вкладки
    /// или скрытого условия не принимает ввод, как у пользователя.
    /// </summary>
    private static bool IsEffectivelyVisible(FrameworkElement element)
    {
        // Отцепленный элемент (виртуализация выгрузила его из живого дерева)
        // ввод не принимает: родитель обязан существовать, иначе проверка
        // поднимала бы ложное «виден» с прицепленным-в-никуда элементом.
        DependencyObject? parent;
        try
        {
            parent = VisualTreeHelper.GetParent(element);
        }
        catch (ArgumentException)
        {
            return false;
        }

        if (parent is null)
        {
            return false;
        }

        DependencyObject? node = element;
        while (node is not null)
        {
            if (node is FrameworkElement current && current.Visibility != Visibility.Visible)
            {
                return false;
            }

            node = VisualTreeHelper.GetParent(node);
        }

        return true;
    }

    /// <summary>
    /// Проверяет, запрещён ли программный перевод переключателя: отключение
    /// пункта с предупреждением открывает диалог подтверждения и вешает прогон.
    /// Включение и холостая установка безопасны.
    /// </summary>
    private static bool IsForbiddenWarningFlip(SettingField controllerField, string current, string target)
    {
        return controllerField.Type == SettingType.Checkbox
            && controllerField.RequiresWarning
            && current.Equals("True", StringComparison.OrdinalIgnoreCase)
            && target.Equals("False", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Делает поле эффективно видимым перед вводом: ставит управляющие параметры
    /// в показывающие значения по оракулу условий (рекурсивно, с защитой от циклов).
    /// Невидимое поле пропускается: ввод в него не соответствует действию пользователя.
    /// </summary>
    /// <returns>Признак продолжения (поле видимо) и текст ошибки, если есть.</returns>
    private static async Task<(bool Proceed, string? Error)> EnsureFieldVisibleAsync(
        WorkPanel panel,
        ISettingsManager settingsManager,
        AbstractScript script,
        string group,
        SettingField field,
        HashSet<string> touchedKeys,
        HashSet<string> ensuring)
    {
        ScriptSettingsControl settingsControl = panel.SettingsControlForSelfTest;
        FrameworkElement? element = settingsControl.FindSettingElementForSelfTest(field.Key);
        if (element is not null && element.IsLoaded && IsEffectivelyVisible(element))
        {
            return (true, null);
        }

        if (!ensuring.Add(field.Key))
        {
            return (false, null);
        }

        try
        {
            List<string> controllers = VisibilityControllers(field)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            string? parentExpander = settingsControl.FindParentExpanderKeyForSelfTest(field.Key);
            if (parentExpander is not null
                && !parentExpander.Equals(field.Key, StringComparison.OrdinalIgnoreCase)
                && !controllers.Contains(parentExpander, StringComparer.OrdinalIgnoreCase))
            {
                // Дочернее поле экспандера: без раскрытого родителя карточки нет
                // в живом дереве. Существующая механика управляющих параметров
                // включает тумблер и раскрывает экспандер тем же путём, что и ввод.
                controllers.Insert(0, parentExpander);
            }
            if (controllers.Count == 0)
            {
                return (false, null);
            }

            foreach (string controller in controllers)
            {
                SettingField? controllerField = FindSchemaField(script, controller);
                if (controllerField is null
                    || controllerField.Type is not (SettingType.Checkbox
                        or SettingType.Expander
                        or SettingType.Combo
                        or SettingType.Int
                        or SettingType.Float
                        or SettingType.Text))
                {
                    return (false, null);
                }

                (bool controllerVisible, string? controllerError) = await EnsureFieldVisibleAsync(
                    panel, settingsManager, script, group, controllerField, touchedKeys, ensuring);
                if (controllerError is not null)
                {
                    return (false, controllerError);
                }

                if (!controllerVisible)
                {
                    return (false, null);
                }

                string? showValue = PickShowingValue(
                    settingsControl, settingsManager, script, group, field, controller, controllerField);
                if (showValue is null)
                {
                    return (false, null);
                }

                string currentController = ReadSettingsFieldValue(settingsManager, group, controllerField);
                if (IsForbiddenWarningFlip(controllerField, currentController, showValue))
                {
                    return (false, null);
                }

                settingsControl.ShowSettingsGroupForSelfTest(MainSettingsGroup(controllerField));
                touchedKeys.Add(controller);
                (bool controllerProceed, string? controllerSetError) = await DriveControllerAsync(
                    panel, settingsManager, script, group, controllerField, showValue, false);
                if (controllerSetError is not null)
                {
                    return (false, controllerSetError);
                }

                if (!controllerProceed)
                {
                    return (false, null);
                }

                if (controllerField.Type == SettingType.Expander)
                {
                    settingsControl.ExpandSettingExpanderForSelfTest(controller);
                }
            }

            settingsControl.ShowSettingsGroupForSelfTest(MainSettingsGroup(field));
            FrameworkElement? target = settingsControl.FindSettingElementForSelfTest(field.Key);
            if (target is not null)
            {
                // Как действие пользователя: прокрутить пункт в область просмотра.
                // Дочерние карточки экспандеров и дальние пункты вкладки
                // материализуются лениво: без прокрутки их нет в живом дереве.
                target.StartBringIntoView();
            }

            string? parentKey = settingsControl.FindParentExpanderKeyForSelfTest(field.Key);
            bool visible = await WaitUntilAsync(
                () =>
                {
                    FrameworkElement? current = settingsControl.FindSettingElementForSelfTest(field.Key);
                    bool loaded = current is not null && current.IsLoaded;
                    bool effective = current is not null && IsEffectivelyVisible(current);
                    if (current is not null && !loaded && parentKey is not null)
                    {
                        // Дети экспандера лежат в виртуализованном ItemsRepeater:
                        // карточки за пределами области просмотра выгружены,
                        // BringIntoView отцепленного элемента не работает.
                        // Подталкиваем самую нижнюю живую карточку экспандера
                        // вниз, пока целевая карточка не материализуется.
                        settingsControl.ScrollExpanderContentForSelfTest(parentKey);
                    }

                    return current is not null && loaded && effective;
                },
                SettingsFieldTimeout);
            return visible ? (true, null) : (false, null);
        }
        finally
        {
            ensuring.Remove(field.Key);
        }
    }

    /// <summary>
    /// Подбирает значение управляющего параметра, при котором поле видимо по оракулу
    /// условий при живых значениях остальных параметров.
    /// </summary>
    private static string? PickShowingValue(
        ScriptSettingsControl settingsControl,
        ISettingsManager settingsManager,
        AbstractScript script,
        string group,
        SettingField field,
        string controller,
        SettingField controllerField)
        => PickControllerValue(settingsControl, settingsManager, script, group, field, controller, controllerField, true);

    /// <summary>
    /// Подбирает значение управляющего параметра с заданной видимостью поля по оракулу
    /// условий при живых значениях остальных параметров.
    /// </summary>
    /// <param name="wantVisible">Какая видимость нужна: показ или скрытие.</param>
    private static string? PickControllerValue(
        ScriptSettingsControl settingsControl,
        ISettingsManager settingsManager,
        AbstractScript script,
        string group,
        SettingField field,
        string controller,
        SettingField controllerField,
        bool wantVisible)
    {
        string current = ReadSettingsFieldValue(settingsManager, group, controllerField);
        Func<string, string?> liveReader = key =>
        {
            SettingField? other = FindSchemaField(script, key);
            return other is null
                ? CanonicalSettingsValue(settingsManager.GetSetting<object?>(group, key, null))
                : ReadSettingsFieldValue(settingsManager, group, other);
        };

        foreach (string candidate in ControllerCandidates(settingsControl, controllerField, controller, current))
        {
            string probe = candidate;
            if (SettingConditionEvaluator.IsVisible(
                field,
                key => key.Equals(controller, StringComparison.OrdinalIgnoreCase) ? probe : liveReader(key))
                == wantVisible)
            {
                return candidate;
            }
        }

        return null;
    }

    /// <summary>
    /// Разворачивает схему в плоский список проверяемых пунктов: разделители
    /// пропускаются, дети экспандера проверяются отдельно, тумблер экспандера
    /// проверяется как булево значение.
    /// </summary>
    private static List<SettingField> FlattenSettingsFields(AbstractScript script)
    {
        var flat = new List<SettingField>();
        List<SettingField>? schema = script.GetFullSettingsSchema();
        if (schema is null)
        {
            return flat;
        }

        foreach (SettingField field in schema)
        {
            if (field.Type == SettingType.Subtitle)
            {
                continue;
            }

            if (field.Type == SettingType.Expander)
            {
                if (field.HasToggleSwitch)
                {
                    flat.Add(field);
                }

                flat.AddRange(field.ChildFields.Where(child => child.Type != SettingType.Subtitle));
                continue;
            }

            flat.Add(field);
        }

        return flat;
    }

    /// <summary>
    /// Переключает один пункт схемы через живой контрол и возвращает обратно.
    /// </summary>
    private static async Task<string?> RoundTripSettingsFieldAsync(
        WorkPanel panel,
        ISettingsManager settingsManager,
        AbstractScript script,
        string group,
        SettingField field,
        HashSet<string> touchedKeys,
        SettingsRoundTripOutcome outcome)
    {
        if (field.Type == SettingType.Checkbox && field.RequiresWarning)
        {
            // Отключение требует подтверждения диалогом: в смоуке не трогаем.
            outcome.Skipped++;
            return null;
        }

        if (field.Type == SettingType.WhisperModelAction)
        {
            // Действие без значения: проверяется только построение контрола.
            outcome.Skipped++;
            return panel.SettingsControlForSelfTest.FindSettingElementForSelfTest(field.Key) is null
                ? $"пункт '{field.Key}' скрипта '{script.Name}': контрол действия не построен"
                : null;
        }

        if (field.Type == SettingType.KeywordList)
        {
            return await RoundTripKeywordListAsync(
                panel, settingsManager, script, group, field, touchedKeys, outcome);
        }

        if (field.Type == SettingType.Text)
        {
            return await RoundTripTextFieldAsync(
                panel, settingsManager, script, group, field, touchedKeys, outcome);
        }

        if (field.Type is SettingType.Checkbox
            or SettingType.Expander
            or SettingType.Combo
            or SettingType.Int
            or SettingType.Float)
        {
            return await RoundTripScalarFieldAsync(
                panel, settingsManager, script, group, field, touchedKeys, outcome);
        }

        outcome.Skipped++;
        return null;
    }

    /// <summary>
    /// Переключает скалярный пункт (флаг, выбор, число, строка) через живой контрол:
    /// установка свойства поднимает то же событие обработчика, что и действие
    /// пользователя, поэтому сверка значения в менеджере доказывает настоящий путь.
    /// </summary>
    private static async Task<string?> RoundTripScalarFieldAsync(
        WorkPanel panel,
        ISettingsManager settingsManager,
        AbstractScript script,
        string group,
        SettingField field,
        HashSet<string> touchedKeys,
        SettingsRoundTripOutcome outcome)
    {
        ScriptSettingsControl settingsControl = panel.SettingsControlForSelfTest;
        if (settingsControl.FindSettingElementForSelfTest(field.Key) is null)
        {
            return $"пункт '{field.Key}' скрипта '{script.Name}': контрол не построен";
        }

        (bool proceed, string? ensureError) = await EnsureFieldVisibleAsync(
            panel, settingsManager, script, group, field, touchedKeys,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        if (ensureError is not null)
        {
            return ensureError;
        }

        if (!proceed)
        {
            outcome.Skipped++;
            return null;
        }

        string original = ReadSettingsFieldValue(settingsManager, group, field);
        string? alternate = PickAlternateFieldValue(settingsControl, field, original);
        if (alternate is null)
        {
            outcome.Skipped++;
            return null;
        }

        // Сырое значение до переключения: контрол округляет точнее хранимого
        // (NumberBox держит два знака), возврат через UI тогда невозможен —
        // прямое восстановление вернёт точное значение из этого снимка.
        object? snapshotRaw = field.DefaultValue;
        Dictionary<string, object> preGroup = settingsManager.GetAllSettingsInGroup(group);
        if (preGroup.TryGetValue(field.Key, out object? preValue) && preValue is not null)
        {
            snapshotRaw = preValue;
        }

        touchedKeys.Add(field.Key);

        string? setError = await SetAndVerifyFieldValueAsync(
            panel, settingsManager, script, group, field, alternate);
        if (setError is not null)
        {
            return setError;
        }

        outcome.Fields++;

        string? restoreError = await SetAndVerifyFieldValueAsync(
            panel, settingsManager, script, group, field, original);
        if (restoreError is null)
        {
            return null;
        }

        if (field.Type is not SettingType.Int and not SettingType.Float)
        {
            return restoreError;
        }

        settingsManager.SetSetting(group, field.Key, snapshotRaw);
        outcome.RestoreFallbacks++;

        string expectedRaw = CanonicalSettingsValue(snapshotRaw);
        string currentAfter = ReadSettingsFieldValue(settingsManager, group, field);
        if (!currentAfter.Equals(expectedRaw, StringComparison.Ordinal))
        {
            return $"пункт '{field.Key}' скрипта '{script.Name}' не восстановлен прямым путём";
        }

        return null;
    }

    /// <summary>
    /// Задаёт значение через живой контрол, ждёт его в менеджере настроек
    /// и сверяет с чтением настроек команды: значение обязано дойти до команды.
    /// </summary>
    private static async Task<string?> SetAndVerifyFieldValueAsync(
        WorkPanel panel,
        ISettingsManager settingsManager,
        AbstractScript script,
        string group,
        SettingField field,
        string target)
    {
        ScriptSettingsControl settingsControl = panel.SettingsControlForSelfTest;
        FrameworkElement? input = FindScalarInput(settingsControl, field);
        if (input is null && field.Type is SettingType.Checkbox
            or SettingType.Expander
            or SettingType.Combo
            or SettingType.Int
            or SettingType.Float
            or SettingType.Text)
        {
            string elementKind = settingsControl.FindSettingElementForSelfTest(field.Key)?.GetType().Name ?? "нет элемента";
            return $"пункт '{field.Key}' скрипта '{script.Name}': контрол ввода не найден (элемент {elementKind})";
        }

        if (!DriveSettingControl(settingsControl, field, target))
        {
            string driveKind = settingsControl.FindSettingElementForSelfTest(field.Key)?.GetType().Name ?? "нет элемента";
            ComboBox? driveCombo = field.Type == SettingType.Combo
                ? settingsControl.FindSettingInputForSelfTest<ComboBox>(field.Key)
                : null;
            string driveState = driveCombo is null
                ? "комбо нет"
                : $"вариантов {driveCombo.Items.Count}, цель длиной {target.Length}";
            return $"пункт '{field.Key}' скрипта '{script.Name}': значение не подошло ни к одному варианту списка (элемент {driveKind}, {driveState})";
        }

        bool stored = await WaitUntilAsync(
            () => StoredFieldValueMatches(settingsManager, group, field, target),
            SettingsFieldTimeout);
        if (!stored)
        {
            string actual = ReadSettingsFieldValue(settingsManager, group, field);
            return $"пункт '{field.Key}' скрипта '{script.Name}' не изменил значение: " +
                $"ожидалось длиной {target.Length}, прочитано длиной {actual.Length}";
        }

        if (!CommandReadingMatches(panel, field, target))
        {
            string diagnosis = CommandReadingDiagnosis(panel, field, target);
            return $"пункт '{field.Key}' скрипта '{script.Name}' не дошёл до чтения настроек команды{diagnosis}";
        }

        return null;
    }

    /// <summary>
    /// Сверяет сохранённое значение с целью: для выпадающих списков — без учёта
    /// «ё/е» (схема хранит канонические метки, а старые настройки — то же слово
    /// без «ё», например «Вперёд»/«Вперед»), для остальных — точно.
    /// </summary>
    private static bool StoredFieldValueMatches(
        ISettingsManager settingsManager, string group, SettingField field, string target)
    {
        string actual = ReadSettingsFieldValue(settingsManager, group, field);
        return field.Type == SettingType.Combo
            ? SettingsTextEquals(actual, target)
            : string.Equals(actual, target, StringComparison.Ordinal);
    }

    /// <summary>
    /// Ведёт управляющий параметр к цели с защитой от залипшего отображения:
    /// если контрол уже показывает цель, а менеджер — нет, прямой ввод событие
    /// не поднимет, поэтому сначала уводит контрол в сторону. Возврат в исходное
    /// при восстановлении пропускается, если показ уже исходный: значение вернёт
    /// финальное восстановление touched-ключей.
    /// </summary>
    /// <returns>Признак продолжения и текст ошибки; отказ вести — пропуск без ошибки.</returns>
    private static async Task<(bool Proceed, string? Error)> DriveControllerAsync(
        WorkPanel panel,
        ISettingsManager settingsManager,
        AbstractScript script,
        string group,
        SettingField controllerField,
        string target,
        bool isRestore)
    {
        ScriptSettingsControl settingsControl = panel.SettingsControlForSelfTest;
        string current = ReadSettingsFieldValue(settingsManager, group, controllerField);
        string? displayed = ReadDisplayedValue(settingsControl, controllerField);

        if (displayed is not null
            && displayed.Equals(target, StringComparison.OrdinalIgnoreCase)
            && !current.Equals(target, StringComparison.OrdinalIgnoreCase))
        {
            if (isRestore)
            {
                return (true, null);
            }

            string? away = PickJiggleValue(settingsControl, controllerField, target);
            if (away is null)
            {
                return (false, null);
            }

            string? awayError = await SetAndVerifyFieldValueAsync(
                panel, settingsManager, script, group, controllerField, away);
            if (awayError is not null)
            {
                return (false, awayError);
            }
        }

        string? setError = await SetAndVerifyFieldValueAsync(
            panel, settingsManager, script, group, controllerField, target);
        return setError is null ? (true, null) : (false, setError);
    }

    /// <summary>
    /// Подбирает промежуточное значение для сдвига залипшего контрола:
    /// инверсия флага или первый отличный вариант списка.
    /// </summary>
    private static string? PickJiggleValue(ScriptSettingsControl settingsControl, SettingField field, string target)
    {
        switch (field.Type)
        {
            case SettingType.Checkbox:
            case SettingType.Expander:
                return target.Equals("True", StringComparison.OrdinalIgnoreCase) ? "False" : "True";
            case SettingType.Combo:
                foreach (string option in settingsControl.GetSettingOptionsForSelfTest(field.Key))
                {
                    if (!SettingsTextEquals(option, target))
                    {
                        return option;
                    }
                }

                return null;
            default:
                return null;
        }
    }

    /// <summary>
    /// Переключает текстовый пункт путём потери фокуса: установка текста напрямую
    /// событие изменения не поднимает, а обработчик потери фокуса читает текст
    /// и фиксирует тем же вызовом сохранения. Защита от залипшего текста после
    /// прерванного прогона: установка того же значения событие бы не подняла.
    /// </summary>
    private static async Task<string?> RoundTripTextFieldAsync(
        WorkPanel panel,
        ISettingsManager settingsManager,
        AbstractScript script,
        string group,
        SettingField field,
        HashSet<string> touchedKeys,
        SettingsRoundTripOutcome outcome)
    {
        ScriptSettingsControl settingsControl = panel.SettingsControlForSelfTest;
        if (settingsControl.FindSettingElementForSelfTest(field.Key) is null)
        {
            return $"пункт '{field.Key}' скрипта '{script.Name}': контрол не построен";
        }

        (bool proceed, string? ensureError) = await EnsureFieldVisibleAsync(
            panel, settingsManager, script, group, field, touchedKeys,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        if (ensureError is not null)
        {
            return ensureError;
        }

        if (!proceed)
        {
            outcome.Skipped++;
            return null;
        }

        string original = ReadSettingsFieldValue(settingsManager, group, field);
        string alternate = (settingsControl.FindSettingInputForSelfTest<TextBox>(field.Key)?.Text ?? original) + "самотест";
        touchedKeys.Add(field.Key);

        string? setError = await SetTextViaFocusAsync(
            panel, settingsManager, script, group, field, alternate, touchedKeys, outcome);
        if (setError is not null)
        {
            return setError;
        }

        outcome.Fields++;

        return await SetTextViaFocusAsync(
            panel, settingsManager, script, group, field, original, touchedKeys, outcome);
    }

    /// <summary>
    /// Ждёт текстовый контрол пункта, готовый к вводу: ссылка перечитывается
    /// в цикле, потому что управляющий тумблер мог асинхронно пересобрать дерево
    /// и ранее найденный контрол остался в отцепленном поддереве.
    /// </summary>
    /// <returns>Готовый контрол или null по истечении таймаута.</returns>
    private static async Task<(TextBox? Box, string Timeline)> WaitForSettingTextBoxAsync(ScriptSettingsControl settingsControl, string key)
    {
        var timeline = new StringBuilder();
        string? lastState = null;
        var stopwatch = Stopwatch.StartNew();
        TextBox? textBox = null;
        while (stopwatch.Elapsed < SettingsFieldTimeout)
        {
            FrameworkElement? current = settingsControl.FindSettingElementForSelfTest(key);
            textBox = current is null
                ? null
                : settingsControl.FindSettingInputForSelfTest<TextBox>(key);
            string state = current is null
                ? "элемента нет"
                : (current.IsLoaded ? "карточка да" : "карточка НЕТ") + "/" +
                  (textBox is null ? "ввода нет" : textBox.IsLoaded ? "ввод да" : "ввод НЕТ");
            if (!string.Equals(state, lastState, StringComparison.Ordinal))
            {
                if (timeline.Length > 0)
                {
                    timeline.Append("; ");
                }

                timeline.Append($"{stopwatch.ElapsedMilliseconds}мс: {state}");
                lastState = state;
            }

            if (textBox is not null && textBox.IsLoaded && textBox.ActualWidth > 0)
            {
                return (textBox, timeline.ToString());
            }

            await Task.Delay(100);
        }

        return (null, timeline.ToString());
    }

    /// <summary>
    /// Описывает состояние управляющих элементов пункта (родительский экспандер,
    /// условия видимости): загружены ли, раскрыт ли экспандер.
    /// </summary>
    private static string DescribeControllersState(ScriptSettingsControl settingsControl, SettingField field)
    {
        var result = new StringBuilder();
        foreach (string controller in VisibilityControllers(field).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (result.Length > 0)
            {
                result.Append("; ");
            }

            FrameworkElement? element = settingsControl.FindSettingElementForSelfTest(controller);
            if (element is null)
            {
                result.Append($"{controller}: нет элемента");
            }
            else if (element is CommunityToolkit.WinUI.Controls.SettingsExpander expander)
            {
                result.Append($"{controller}: экспандер (загружен: {expander.IsLoaded}, раскрыт: {expander.IsExpanded})");
            }
            else
            {
                result.Append($"{controller}: {element.GetType().Name} (загружен: {element.IsLoaded})");
            }
        }

        return result.Length == 0 ? "нет" : result.ToString();
    }

    /// <summary>
    /// Описывает состояние текстового поля пункта для диагностики шага:
    /// есть ли элемент и ввод, загружен ли контрол, виден ли пункт.
    /// </summary>
    private static string DescribeSettingInputState(ScriptSettingsControl settingsControl, string key)
    {
        FrameworkElement? element = settingsControl.FindSettingElementForSelfTest(key);
        if (element is null)
        {
            return "элемент пункта исчез из дерева";
        }

        TextBox? input = settingsControl.FindSettingInputForSelfTest<TextBox>(key);
        if (input is null)
        {
            return "внутренний контрол ввода не найден";
        }

        var chain = new StringBuilder();
        DependencyObject? node = input;
        int depth = 0;
        while (node is not null && depth < 8)
        {
            if (chain.Length > 0)
            {
                chain.Append(" ← ");
            }

            chain.Append(node.GetType().Name);
            if (node is FrameworkElement current)
            {
                chain.Append($"(загружен: {current.IsLoaded}, видимость: {current.Visibility})");
            }

            node = VisualTreeHelper.GetParent(node);
            depth++;
        }

        string? settingsParent = null;
        try
        {
            settingsParent = VisualTreeHelper.GetParent(settingsControl)?.GetType().Name;
        }
        catch (ArgumentException)
        {
        }

        return $"загружен: {input.IsLoaded}, ширина: {input.ActualWidth}, видимость пункта: {element.Visibility}, загружена карточка: {element.IsLoaded}, цепочка: {chain}, загружен контрол настроек: {settingsControl.IsLoaded}, родитель контрола: {settingsParent ?? "нет"}";
    }

    /// <summary>
    /// Задаёт текст через фокус и потерю фокуса настоящим обработчиком,
    /// значение в менеджере и сверяет с чтением настроек команды. Запасной путь
    /// тем же вызовом сохранения, если окно прогона не принимает фокус.
    /// </summary>
    private static async Task<string?> SetTextViaFocusAsync(
        WorkPanel panel,
        ISettingsManager settingsManager,
        AbstractScript script,
        string group,
        SettingField field,
        string target,
        HashSet<string> touchedKeys,
        SettingsRoundTripOutcome outcome)
    {
        ScriptSettingsControl settingsControl = panel.SettingsControlForSelfTest;
        if (settingsControl.FindSettingInputForSelfTest<TextBox>(field.Key) is null)
        {
            return $"пункт '{field.Key}' скрипта '{script.Name}': контрол ввода не найден";
        }

        int startGeneration = settingsControl.SettingsBuildGenerationForSelfTest;
        (TextBox? textBox, string timeline) = await WaitForSettingTextBoxAsync(settingsControl, field.Key);
        if (textBox is null && settingsControl.SettingsBuildGenerationForSelfTest != startGeneration)
        {
            // Дерево пересобрали во время ожидания (смена схемы, отложённое
            // обновление): обеспечить видимость заново и подождать ещё раз.
            (bool reproceed, string? reensureError) = await EnsureFieldVisibleAsync(
                panel, settingsManager, script, group, field, touchedKeys,
                new HashSet<string>(StringComparer.OrdinalIgnoreCase));
            if (reensureError is not null)
            {
                return reensureError;
            }

            if (!reproceed)
            {
                outcome.Skipped++;
                return null;
            }

            (textBox, timeline) = await WaitForSettingTextBoxAsync(settingsControl, field.Key);
        }

        if (textBox is null)
        {
            string state = DescribeSettingInputState(settingsControl, field.Key);
            int endGeneration = settingsControl.SettingsBuildGenerationForSelfTest;
            int duplicates = settingsControl.CountSettingElementsForSelfTest(field.Key);
            string controllers = DescribeControllersState(settingsControl, field);
            return $"пункт '{field.Key}' скрипта '{script.Name}': контрол ввода не готов к вводу ({state}, поколение дерева: {startGeneration} → {endGeneration}, записей с ключом: {duplicates}, линия: {timeline}, управляющие: {controllers})";
        }

        if (textBox.Text.Equals(target, StringComparison.Ordinal))
        {
            textBox.Text = target + " ";
        }

        settingsControl.FocusSettingTextForSelfTest(field.Key);
        textBox.Text = target;
        settingsControl.BlurSettingInputForSelfTest();

        bool stored = await WaitUntilAsync(
            () => string.Equals(
                ReadSettingsFieldValue(settingsManager, group, field),
                target,
                StringComparison.Ordinal),
            SettingsFieldTimeout);
        if (!stored)
        {
            settingsControl.CommitTextSettingForSelfTest(field.Key);
            outcome.TextFallbacks++;
            stored = await WaitUntilAsync(
                () => string.Equals(
                    ReadSettingsFieldValue(settingsManager, group, field),
                    target,
                    StringComparison.Ordinal),
                SettingsFieldTimeout);
        }

        if (!stored)
        {
            string actual = ReadSettingsFieldValue(settingsManager, group, field);
            return $"пункт '{field.Key}' скрипта '{script.Name}' не изменил значение: " +
                $"ожидалось длиной {target.Length}, прочитано длиной {actual.Length}";
        }

        if (!CommandReadingMatches(panel, field, target))
        {
            string diagnosis = CommandReadingDiagnosis(panel, field, target);
            return $"пункт '{field.Key}' скрипта '{script.Name}' не дошёл до чтения настроек команды{diagnosis}";
        }

        return null;
    }

    /// <summary>
    /// Находит контрол ввода скалярного пункта для проверки готовности:
    /// верхнеуровневый флажок сам является контролом, остальные ищутся внутри.
    /// </summary>
    private static FrameworkElement? FindScalarInput(ScriptSettingsControl settingsControl, SettingField field)
    {
        return field.Type switch
        {
            SettingType.Checkbox or SettingType.Expander
                => FindBoolSettingInput(settingsControl, field.Key),
            SettingType.Combo => settingsControl.FindSettingInputForSelfTest<ComboBox>(field.Key),
            SettingType.Int or SettingType.Float => settingsControl.FindSettingInputForSelfTest<NumberBox>(field.Key),
            _ => null,
        };
    }

    /// <summary>
    /// Задаёт значение через живой контрол тем же событием, что и действие
    /// пользователя: флаг и тумблер — переключением, список — выбором варианта,
    /// число — значением, строка — текстом с фиксацией staged-правки.
    /// </summary>
    /// <returns>Признак того, что контрол ввода найден и значение задано.</returns>
    private static bool DriveSettingControl(ScriptSettingsControl settingsControl, SettingField field, string target)
    {
        switch (field.Type)
        {
            case SettingType.Checkbox:
            case SettingType.Expander:
                return SetBoolSettingInput(
                    settingsControl,
                    field.Key,
                    target.Equals("True", StringComparison.OrdinalIgnoreCase));
            case SettingType.Combo:
                ComboBox? combo = settingsControl.FindSettingInputForSelfTest<ComboBox>(field.Key);
                if (combo is not null)
                {
                    foreach (object item in combo.Items)
                    {
                        if (SettingsTextEquals(item?.ToString(), target))
                        {
                            combo.SelectedItem = item;
                            return true;
                        }
                    }
                }

                return false;
            case SettingType.Int:
            case SettingType.Float:
                NumberBox? numberBox = settingsControl.FindSettingInputForSelfTest<NumberBox>(field.Key);
                if (numberBox is not null
                    && double.TryParse(target, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed))
                {
                    numberBox.Value = parsed;
                    return true;
                }

                return false;
            default:
                return false;
        }
    }

    /// <summary>
    /// Ищет переключатель флага: верхнеуровневый флажок сам является контролом,
    /// тумблер экспандера берётся из его содержимого (обход дерева видит его
    /// только с применённым шаблоном), остальные — обходом внутри карточки.
    /// </summary>
    private static FrameworkElement? FindBoolSettingInput(ScriptSettingsControl settingsControl, string key)
    {
        if (settingsControl.FindSettingElementForSelfTest(key) is CheckBox checkBox)
        {
            return checkBox;
        }

        ToggleSwitch? expanderToggle = settingsControl.FindExpanderToggleForSelfTest(key);
        if (expanderToggle is not null)
        {
            return expanderToggle;
        }

        return settingsControl.FindSettingInputForSelfTest<ToggleSwitch>(key);
    }

    /// <summary>
    /// Переключает флаг или тумблер экспандера: верхнеуровневый флажок сам
    /// является контролом, тумблер экспандера берётся из его содержимого.
    /// </summary>
    /// <returns>Признак того, что переключатель найден и переключён.</returns>
    private static bool SetBoolSettingInput(ScriptSettingsControl settingsControl, string key, bool value)
    {
        FrameworkElement? element = settingsControl.FindSettingElementForSelfTest(key);
        if (element is CheckBox checkBox)
        {
            checkBox.IsChecked = value;
            return true;
        }

        ToggleSwitch? toggle = settingsControl.FindExpanderToggleForSelfTest(key)
            ?? settingsControl.FindSettingInputForSelfTest<ToggleSwitch>(key);
        if (toggle is not null)
        {
            toggle.IsOn = value;
            return true;
        }

        return false;
    }

    /// <summary>
    /// Подбирает отличное от текущего значение: инверсия флага, соседний вариант
    /// списка, шаг числа в границах контрола, метка для строки.
    /// </summary>
    private static string? PickAlternateFieldValue(ScriptSettingsControl settingsControl, SettingField field, string current)
    {
        switch (field.Type)
        {
            case SettingType.Checkbox:
            case SettingType.Expander:
                // База — отображаемое значение: схема может показывать не то, что
                // хранит менеджер (дефолт вне списка опций), инверсия хранимого
                // тогда не подняла бы событие.
                string? displayedBool = ReadDisplayedValue(settingsControl, field);
                bool shown = displayedBool is not null
                    ? displayedBool.Equals("True", StringComparison.OrdinalIgnoreCase)
                    : current.Equals("True", StringComparison.OrdinalIgnoreCase);
                return shown ? "False" : "True";
            case SettingType.Combo:
                string? displayed = ReadDisplayedValue(settingsControl, field);
                foreach (string option in settingsControl.GetSettingOptionsForSelfTest(field.Key))
                {
                    if (!SettingsTextEquals(option, current)
                        && (displayed is null || !SettingsTextEquals(option, displayed)))
                    {
                        return option;
                    }
                }

                return null;
            case SettingType.Int:
            case SettingType.Float:
                return PickAlternateNumber(settingsControl, field, current);
            default:
                return null;
        }
    }

    /// <summary>
    /// Подбирает соседнее число в живых границах контрола (схема плюс динамические
    /// ограничения): иначе установка упёрлась бы в кламп и сверка была бы ложной.
    /// </summary>
    private static string? PickAlternateNumber(ScriptSettingsControl settingsControl, SettingField field, string current)
    {
        NumberBox? numberBox = settingsControl.FindSettingInputForSelfTest<NumberBox>(field.Key);
        string baseValue = numberBox is null
            ? current
            : numberBox.Value.ToString(CultureInfo.InvariantCulture);
        if (!double.TryParse(baseValue, NumberStyles.Float, CultureInfo.InvariantCulture, out double baseNumber))
        {
            return null;
        }

        bool isFloat = field.Type == SettingType.Float;
        double step = isFloat ? 0.1 : 1.0;
        double minimum = numberBox?.Minimum ?? field.Minimum ?? double.NegativeInfinity;
        double maximum = numberBox?.Maximum ?? field.Maximum ?? double.PositiveInfinity;

        double candidate = baseNumber + step;
        if (candidate > maximum)
        {
            candidate = baseNumber - step;
        }

        if (candidate < minimum || candidate > maximum)
        {
            return null;
        }

        if (isFloat)
        {
            candidate = Math.Round(candidate, 2);
        }

        string text = candidate.ToString(CultureInfo.InvariantCulture);
        return text.Equals(baseValue, StringComparison.Ordinal) ? null : text;
    }

    /// <summary>
    /// Читает живое значение пункта из менеджера настроек в каноническом виде
    /// для сравнения: тем же путём, что и обработчики контролов.
    /// </summary>
    private static string ReadSettingsFieldValue(ISettingsManager settingsManager, string group, SettingField field)
    {
        switch (field.Type)
        {
            case SettingType.Checkbox:
            case SettingType.Expander:
                return settingsManager.GetSetting(group, field.Key, DefaultBoolValue(field)) ? "True" : "False";
            case SettingType.Int:
                return settingsManager.GetSetting(group, field.Key, DefaultIntValue(field)).ToString(CultureInfo.InvariantCulture);
            case SettingType.Float:
                return settingsManager.GetSetting(group, field.Key, DefaultDoubleValue(field)).ToString(CultureInfo.InvariantCulture);
            default:
                return settingsManager.GetSetting(group, field.Key, DefaultStringValue(field));
        }
    }

    /// <summary>
    /// Читает отображаемое контролом значение без обращения к менеджеру:
    /// то, что видит пользователь, может отличаться от хранимого
    /// (дефолт схемы вне списка опций). Null — контрол не построен.
    /// </summary>
    private static string? ReadDisplayedValue(ScriptSettingsControl settingsControl, SettingField field)
    {
        switch (field.Type)
        {
            case SettingType.Checkbox:
            case SettingType.Expander:
                FrameworkElement? boolInput = FindBoolSettingInput(settingsControl, field.Key);
                if (boolInput is CheckBox checkBox)
                {
                    return checkBox.IsChecked == true ? "True" : "False";
                }

                if (boolInput is ToggleSwitch toggleSwitch)
                {
                    return toggleSwitch.IsOn ? "True" : "False";
                }

                return null;
            case SettingType.Combo:
                return settingsControl.FindSettingInputForSelfTest<ComboBox>(field.Key)?.SelectedItem?.ToString();
            case SettingType.Int:
            case SettingType.Float:
                NumberBox? numberBox = settingsControl.FindSettingInputForSelfTest<NumberBox>(field.Key);
                return numberBox is null ? null : numberBox.Value.ToString(CultureInfo.InvariantCulture);
            case SettingType.Text:
                return settingsControl.FindSettingInputForSelfTest<TextBox>(field.Key)?.Text;
            default:
                return null;
        }
    }

    /// <summary>
    /// Сверяет значение с чтением настроек команды: то, что записал контрол,
    /// обязано увидеть и построение параметров запуска.
    /// </summary>
    private static bool CommandReadingMatches(WorkPanel panel, SettingField field, string expected)
    {
        if (!panel.ViewModel.ReadCurrentSettings().TryGetValue(field.Key, out object? commandValue))
        {
            return false;
        }

        if (field.Type == SettingType.Float
            && commandValue is double actualDouble
            && double.TryParse(expected, NumberStyles.Float, CultureInfo.InvariantCulture, out double expectedNumber))
        {
            return Math.Abs(actualDouble - expectedNumber) < 0.001;
        }

        if (field.Type == SettingType.Combo)
        {
            // Метки списков сравниваются без учёта «ё/е»: каноническая метка схемы
            // и устаревшее сохранённое написание означают один вариант.
            return SettingsTextEquals(
                CanonicalSettingsValue(commandValue),
                CanonicalSettingsValue(expected));
        }

        return string.Equals(
            CanonicalSettingsValue(commandValue),
            CanonicalSettingsValue(expected),
            StringComparison.Ordinal);
    }

    /// <summary>
    /// Поясняет расхождение с чтением настроек команды без раскрытия значений:
    /// тип прочитанного, длины канонических форм или отсутствие ключа.
    /// </summary>
    private static string CommandReadingDiagnosis(WorkPanel panel, SettingField field, string expected)
    {
        if (!panel.ViewModel.ReadCurrentSettings().TryGetValue(field.Key, out object? commandValue))
        {
            return " (ключ отсутствует в чтении команды)";
        }

        string typeName = commandValue?.GetType().Name ?? "пусто";
        if (field.Type == SettingType.Float
            && commandValue is double actualDouble
            && double.TryParse(expected, NumberStyles.Float, CultureInfo.InvariantCulture, out double expectedNumber))
        {
            return $" (команда: {typeName} {actualDouble}, цель {expectedNumber})";
        }

        string actual = CanonicalSettingsValue(commandValue);
        return $" (команда: {typeName} длиной {actual.Length}, цель длиной {expected.Length})";
    }

    /// <summary>
    /// Добавляет и удаляет строку списка ключевых слов настоящими нажатиями кнопок:
    /// сохранение коллекции идёт через обработчик Click, как у пользователя.
    /// </summary>
    private static async Task<string?> RoundTripKeywordListAsync(
        WorkPanel panel,
        ISettingsManager settingsManager,
        AbstractScript script,
        string group,
        SettingField field,
        HashSet<string> touchedKeys,
        SettingsRoundTripOutcome outcome)
    {
        int before = KeywordListCount(settingsManager, group, field);
        ScriptSettingsControl settingsControl = panel.SettingsControlForSelfTest;

        (bool proceed, string? ensureError) = await EnsureFieldVisibleAsync(
            panel, settingsManager, script, group, field, touchedKeys,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        if (ensureError is not null)
        {
            return ensureError;
        }

        if (!proceed)
        {
            outcome.Skipped++;
            return null;
        }

        touchedKeys.Add(field.Key);
        if (!settingsControl.AddKeywordRowForSelfTest(field.Key))
        {
            outcome.Skipped++;
            return null;
        }

        bool grown = await WaitUntilAsync(
            () => KeywordListCount(settingsManager, group, field) == before + 1,
            SettingsFieldTimeout);
        if (!grown)
        {
            return $"пункт '{field.Key}' скрипта '{script.Name}' не добавил строку: сохранение списка не связано с настройкой";
        }

        if (!settingsControl.RemoveLastKeywordRowForSelfTest(field.Key))
        {
            return $"пункт '{field.Key}' скрипта '{script.Name}' не удалил строку: кнопка удаления недоступна";
        }

        bool restored = await WaitUntilAsync(
            () => KeywordListCount(settingsManager, group, field) == before,
            SettingsFieldTimeout);
        if (!restored)
        {
            return $"пункт '{field.Key}' скрипта '{script.Name}' не вернулся к исходному числу строк";
        }

        outcome.Fields++;
        return null;
    }

    /// <summary>
    /// Считает строки списка ключевых слов из менеджера настроек.
    /// </summary>
    private static int KeywordListCount(ISettingsManager settingsManager, string group, SettingField field)
    {
        List<Dictionary<string, object>> fallback =
            field.DefaultValue as List<Dictionary<string, object>> ?? new();
        return settingsManager.GetSetting(group, field.Key, fallback).Count;
    }
}
