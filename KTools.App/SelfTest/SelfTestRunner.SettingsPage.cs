// -*- coding: utf-8 -*-
using System.Globalization;

using KTools_App.Core;
using KTools_App.Services.Contracts;
using KTools_App.UI.Pages;
using KTools_App.ViewModels;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;

namespace KTools_App.SelfTest;

internal static partial class SelfTestRunner
{
    private const string ContextMenuSettingsGroup = "Shell";
    private const string ContextMenuEnabledSettingKey = "IsContextMenuEnabled";

    // Заголовок, который MainPage выставляет в шапке по тегу "settings" (UpdateHeader);
    // эталон для проверки видимого HeaderTitle.
    private const string SettingsHeaderTitle = "Настройки";

    // Короткое ожидание фиксации текста штатной потерей фокуса: в окне смоука
    // фокус не всегда применяется, поэтому долго ждать этот путь не нужно —
    // при неудаче значение сразу фиксируется запасным изменением модели.
    private static readonly TimeSpan SettingsBlurCommitTimeout = TimeSpan.FromSeconds(1);

    // Короткая пауза возврата слайдера, исходная настройка которого вне диапазона
    // контрола: за это время привязка x:Bind успевает либо принять значение модели
    // представления, либо перетереть его прижатым к границе значением контрола.
    private static readonly TimeSpan SettingsOutOfRangeBindSettleDelay = TimeSpan.FromMilliseconds(300);

    /// <summary>
    /// Шаг settings-page: открывает страницу настроек выбором встроенного пункта
    /// «Настройки» в NavigationView и по очереди переключает тумблеры и слайдеры
    /// страницы. Каждое изменение идёт через живой контрол (двусторонний x:Bind),
    /// проверяется в SettingsViewModel и менеджере настроек, затем контрол
    /// возвращается к исходному значению. После проверок приложение возвращается
    /// на главную.
    /// </summary>
    private static async Task<string?> CheckSettingsPageAsync(
        Window window,
        MainPage mainPage,
        ISettingsManager settingsManager)
    {
        if (!mainPage.SelectSettingsForSelfTest())
        {
            return "пункт меню «Настройки» не найден в NavigationView";
        }

        SettingsPage? page = null;
        bool opened = await WaitUntilAsync(
            () =>
            {
                page = FindDescendant<SettingsPage>(window.Content);
                return page is not null && IsHeaderTitle(mainPage, SettingsHeaderTitle);
            },
            SettingsUiTimeout);
        if (!opened || page is null)
        {
            return $"пункт меню «Настройки»: ожидалась страница SettingsPage с заголовком «{SettingsHeaderTitle}», " +
                $"фактически {ReadCurrentPageName(mainPage)} с заголовком «{ReadHeaderTitle(mainPage)}»";
        }

        string? controlsError = null;
        string? homeError = null;
        try
        {
            controlsError = await CheckSettingsControlsAsync(page, settingsManager);
        }
        finally
        {
            // Возврат на главную выполняем при любом исходе проверок, чтобы
            // следующие шаги не зависели от текущей страницы.
            homeError = await ReturnToHomeAsync(window, mainPage);
        }

        return controlsError ?? homeError;
    }

    /// <summary>
    /// Обходит проверяемые тумблеры и слайдеры страницы настроек в порядке разделов
    /// XAML; останавливается на первой ошибке.
    /// </summary>
    private static async Task<string?> CheckSettingsControlsAsync(
        SettingsPage page,
        ISettingsManager settingsManager)
    {
        string? error = await CheckSettingsToggleAsync(
            page,
            "OverwriteToggle",
            () => settingsManager.OverwriteExisting,
            viewModel => viewModel.OverwriteExisting);
        if (error is not null)
        {
            return error;
        }

        error = await CheckSettingsToggleAsync(
            page,
            "ClearListToggle",
            () => settingsManager.ClearListOnAdd,
            viewModel => viewModel.ClearListOnAdd);
        if (error is not null)
        {
            return error;
        }

        error = await CheckSettingsToggleAsync(
            page,
            "RememberOutputPathsToggle",
            () => settingsManager.RememberOutputPaths,
            viewModel => viewModel.RememberOutputPaths);
        if (error is not null)
        {
            return error;
        }

        error = await CheckSettingsToggleAsync(
            page,
            "ContextMenuToggle",
            () => settingsManager.GetSetting(ContextMenuSettingsGroup, ContextMenuEnabledSettingKey, false),
            viewModel => viewModel.IsContextMenuEnabled);
        if (error is not null)
        {
            return error;
        }

        error = await CheckSettingsToggleAsync(
            page,
            "EnableParallelToggle",
            () => settingsManager.EnableParallel,
            viewModel => viewModel.EnableParallel);
        if (error is not null)
        {
            return error;
        }

        error = await CheckSettingsSliderAsync(
            page,
            "ParallelSlider",
            () => settingsManager.MaxParallelTasks,
            viewModel => viewModel.MaxParallelTasks,
            static (viewModel, value) => viewModel.MaxParallelTasks = value,
            value => settingsManager.MaxParallelTasks = value);
        if (error is not null)
        {
            return error;
        }

        error = await CheckSettingsToggleAsync(
            page,
            "EnableParallelDemuxToggle",
            () => settingsManager.EnableParallelDemux,
            viewModel => viewModel.EnableParallelDemux);
        if (error is not null)
        {
            return error;
        }

        error = await CheckSettingsSliderAsync(
            page,
            "ParallelDemuxSlider",
            () => settingsManager.MaxParallelDemuxTasks,
            viewModel => viewModel.MaxParallelDemuxTasks,
            static (viewModel, value) => viewModel.MaxParallelDemuxTasks = value,
            value => settingsManager.MaxParallelDemuxTasks = value);
        if (error is not null)
        {
            return error;
        }

        error = await CheckSettingsToggleAsync(
            page,
            "AutoSubfolderToggle",
            () => settingsManager.UseAutoSubfolder,
            viewModel => viewModel.UseAutoSubfolder);
        if (error is not null)
        {
            return error;
        }

        return await CheckSettingsToggleAsync(
            page,
            "RenameRegexToggle",
            () => settingsManager.RenameEnableRegex,
            viewModel => viewModel.RenameEnableRegex);
    }

    /// <summary>
    /// Переключает тумблер как пользователь (IsOn = !IsOn), дожидается нового значения
    /// в менеджере настроек и совпадения со свойством модели представления, затем
    /// возвращает исходное значение даже при ошибке проверки.
    /// </summary>
    private static async Task<string?> CheckSettingsToggleAsync(
        SettingsPage page,
        string controlName,
        Func<bool> readManager,
        Func<SettingsViewModel, bool> readViewModel)
    {
        ToggleSwitch? toggle = page.FindToggleSwitchForSelfTest(controlName);
        if (toggle is null)
        {
            return $"тумблер «{controlName}» не найден на странице настроек";
        }

        SettingsViewModel viewModel = page.ViewModel;
        bool originalControl = toggle.IsOn;
        bool originalManager = readManager();
        bool target = !originalControl;
        string? error = null;

        try
        {
            toggle.IsOn = target;
            bool changed = await WaitUntilAsync(
                () => toggle.IsOn == target
                    && readViewModel(viewModel) == target
                    && readManager() == target,
                SettingsFieldTimeout);
            if (!changed)
            {
                error = $"тумблер «{controlName}»: после переключения ожидалось «{BoolText(target)}» " +
                    $"в настройках, модели представления и на контроле; фактически настройки «{BoolText(readManager())}», " +
                    $"модель «{BoolText(readViewModel(viewModel))}», контрол «{BoolText(toggle.IsOn)}»";
            }
        }
        finally
        {
            toggle.IsOn = originalControl;
            bool restored = await WaitUntilAsync(
                () => toggle.IsOn == originalControl
                    && readViewModel(viewModel) == originalControl
                    && readManager() == originalManager,
                SettingsFieldTimeout);
            if (!restored)
            {
                string restoreError = $"тумблер «{controlName}»: исходное значение не вернулось; " +
                    $"ожидались настройки «{BoolText(originalManager)}» и контрол «{BoolText(originalControl)}», " +
                    $"фактически настройки «{BoolText(readManager())}», " +
                    $"модель «{BoolText(readViewModel(viewModel))}», контрол «{BoolText(toggle.IsOn)}»";
                error = error is null ? restoreError : $"{error}; {restoreError}";
            }
        }

        return error;
    }

    /// <summary>
    /// Сдвигает слайдер на соседнее допустимое значение, дожидается нового значения
    /// в менеджере настроек и совпадения со свойством модели представления, затем
    /// возвращает исходное значение даже при ошибке проверки. Если исходная настройка
    /// лежит вне диапазона слайдера (значение контрола прижато к границе), настройка
    /// и модель представления возвращаются к исходному значению настройки, а не к
    /// значению контрола: иначе пользовательская настройка была бы испорчена.
    /// </summary>
    private static async Task<string?> CheckSettingsSliderAsync(
        SettingsPage page,
        string controlName,
        Func<int> readManager,
        Func<SettingsViewModel, int> readViewModel,
        Action<SettingsViewModel, int> writeViewModel,
        Action<int> writeManager)
    {
        Slider? slider = page.FindSliderForSelfTest(controlName);
        if (slider is null)
        {
            return $"слайдер «{controlName}» не найден на странице настроек";
        }

        SettingsViewModel viewModel = page.ViewModel;
        double originalControl = slider.Value;
        int originalValue = (int)Math.Round(originalControl);
        int originalManager = readManager();
        int? neighbor = PickSliderNeighborValue(slider, originalValue);
        if (neighbor is null)
        {
            return $"слайдер «{controlName}»: нет соседнего допустимого значения " +
                $"в диапазоне [{slider.Minimum}; {slider.Maximum}] при текущем {originalValue}";
        }

        // Исходная настройка вне диапазона контрола (например, 32 при Maximum 16):
        // контрол прижат к границе, поэтому возврат только по контролю записал бы
        // в настройку граничное значение вместо исходного значения настройки.
        bool managerOutsideControlRange = originalManager < slider.Minimum || originalManager > slider.Maximum;

        int target = neighbor.Value;
        string? error = null;

        try
        {
            slider.Value = target;
            bool changed = await WaitUntilAsync(
                () => SliderValueMatches(slider, target)
                    && readViewModel(viewModel) == target
                    && readManager() == target,
                SettingsFieldTimeout);
            if (!changed)
            {
                error = $"слайдер «{controlName}»: после изменения ожидалось значение {target} " +
                    $"в настройках, модели представления и на контроле; фактически настройки {readManager()}, " +
                    $"модель {readViewModel(viewModel)}, контрол {SliderValueText(slider)}";
            }
        }
        finally
        {
            slider.Value = originalControl;
            bool restored;
            if (managerOutsideControlRange)
            {
                // Вне диапазона контрол получает исходное (прижатое к границе) значение,
                // а настройка и модель представления возвращаются штатным путём модели
                // к исходному значению настройки.
                writeViewModel(viewModel, originalManager);
                restored = await WaitUntilAsync(
                    () => SliderValueMatches(slider, originalValue)
                        && readViewModel(viewModel) == originalManager
                        && readManager() == originalManager,
                    SettingsOutOfRangeBindSettleDelay);
                if (!restored)
                {
                    // Привязка x:Bind могла перетереть модель и менеджер обратно к
                    // значению контрола: установку модели не зацикливаем, а после
                    // короткой паузы удерживаем настройку напрямую в менеджере.
                    await Task.Delay(SettingsOutOfRangeBindSettleDelay);
                    if (readManager() != originalManager)
                    {
                        writeManager(originalManager);
                    }

                    restored = await WaitUntilAsync(
                        () => SliderValueMatches(slider, originalValue)
                            && readViewModel(viewModel) == originalManager
                            && readManager() == originalManager,
                        SettingsFieldTimeout);
                }
            }
            else
            {
                restored = await WaitUntilAsync(
                    () => SliderValueMatches(slider, originalValue)
                        && readViewModel(viewModel) == originalValue
                        && readManager() == originalManager,
                    SettingsFieldTimeout);
            }

            if (!restored)
            {
                string restoreError = $"слайдер «{controlName}»: исходное значение не вернулось; " +
                    $"ожидались настройки {originalManager} и контрол {originalValue}, " +
                    $"фактически настройки {readManager()}, модель {readViewModel(viewModel)}, " +
                    $"контрол {SliderValueText(slider)}";
                error = error is null ? restoreError : $"{error}; {restoreError}";
            }
        }

        return error;
    }

    /// <summary>
    /// Подбирает соседнее допустимое значение слайдера: шаг берётся из контрола
    /// (StepFrequency или TickFrequency), границы — из Minimum/Maximum. Ноль
    /// исключён: модель представления принудительно поднимает лимит до 1.
    /// </summary>
    private static int? PickSliderNeighborValue(Slider slider, int current)
    {
        double step = Math.Max(1, Math.Max(slider.StepFrequency, slider.TickFrequency));
        double minimum = Math.Max(1, Math.Ceiling(slider.Minimum));
        double maximum = Math.Floor(slider.Maximum);

        double up = current + step;
        if (up <= maximum)
        {
            return (int)Math.Round(up);
        }

        double down = current - step;
        if (down >= minimum)
        {
            return (int)Math.Round(down);
        }

        return null;
    }

    private static bool SliderValueMatches(Slider slider, int expected)
        => (int)Math.Round(slider.Value) == expected;

    private static string SliderValueText(Slider slider)
        => slider.Value.ToString("0.##", CultureInfo.InvariantCulture);

    private static string BoolText(bool value)
        => value ? "Вкл" : "Выкл";

    /// <summary>
    /// Возвращает приложение на главную страницу штатным внешним путём MainPage
    /// и ждёт HomePage с заголовком шапки.
    /// </summary>
    private static async Task<string?> ReturnToHomeAsync(Window window, MainPage mainPage)
    {
        mainPage.NavigateToHomeExternally();
        HomePage? home = null;
        bool opened = await WaitUntilAsync(
            () =>
            {
                home = FindDescendant<HomePage>(window.Content);
                return home is not null && IsHeaderTitle(mainPage, HomeHeaderTitle);
            },
            NavigationTimeout);
        if (opened && home is not null)
        {
            return null;
        }

        return $"возврат на главную: ожидалась страница HomePage с заголовком «{HomeHeaderTitle}», " +
            $"фактически {ReadCurrentPageName(mainPage)} с заголовком «{ReadHeaderTitle(mainPage)}»";
    }

    /// <summary>
    /// Шаг settings-fields: открывает страницу настроек и проверяет текстовые поля
    /// (имя подпапки, поиск и замена регулярного выражения), кнопки добавления и
    /// удаления шаблонов и оставшиеся тумблеры страницы. Каждое изменение идёт через
    /// живой контрол, проверяется в менеджере настроек и модели представления, затем
    /// возвращается к исходному значению. После проверок приложение возвращается
    /// на главную.
    /// </summary>
    private static async Task<string?> CheckSettingsFieldsAsync(
        Window window,
        MainPage mainPage,
        ISettingsManager settingsManager)
    {
        if (!mainPage.SelectSettingsForSelfTest())
        {
            return "пункт меню «Настройки» не найден в NavigationView";
        }

        SettingsPage? page = null;
        bool opened = await WaitUntilAsync(
            () =>
            {
                page = FindDescendant<SettingsPage>(window.Content);
                return page is not null && IsHeaderTitle(mainPage, SettingsHeaderTitle);
            },
            SettingsUiTimeout);
        if (!opened || page is null)
        {
            return $"пункт меню «Настройки»: ожидалась страница SettingsPage с заголовком «{SettingsHeaderTitle}», " +
                $"фактически {ReadCurrentPageName(mainPage)} с заголовком «{ReadHeaderTitle(mainPage)}»";
        }

        string? fieldsError = null;
        string? homeError = null;
        try
        {
            fieldsError = await CheckSettingsFieldsCoreAsync(page, settingsManager);
        }
        finally
        {
            // Возврат на главную выполняем при любом исходе проверок, чтобы
            // следующие шаги не зависели от текущей страницы.
            homeError = await ReturnToHomeAsync(window, mainPage);
        }

        return fieldsError ?? homeError;
    }

    /// <summary>
    /// Обходит поля, шаблоны и оставшиеся тумблеры страницы настроек; останавливается
    /// на первой ошибке. До начала проверок снимаются копии списков шаблонов поиска
    /// и замены: в finally при любом расхождении возвращается исходное содержимое
    /// списков (порядок и поля), а не только количество записей.
    /// </summary>
    private static async Task<string?> CheckSettingsFieldsCoreAsync(
        SettingsPage page,
        ISettingsManager settingsManager)
    {
        List<TemplateItem> originalSearchTemplates = CloneTemplates(settingsManager.SearchTemplates);
        List<TemplateItem> originalReplaceTemplates = CloneTemplates(settingsManager.ReplaceTemplates);
        string? error = null;
        try
        {
            error = await CheckSettingsFieldsChecksAsync(
                page,
                settingsManager,
                originalSearchTemplates,
                originalReplaceTemplates);
        }
        finally
        {
            string? restoreError = await RestoreSettingsTemplatesAsync(
                page,
                settingsManager,
                originalSearchTemplates,
                originalReplaceTemplates);
            if (restoreError is not null)
            {
                error = error is null ? restoreError : $"{error}; {restoreError}";
            }
        }

        return error;
    }

    /// <summary>
    /// Выполняет проверки полей и тумблеров страницы настроек; поля переименования
    /// и шаблоны требуют включённого тумблера «RenameRegexToggle»: если он был
    /// выключен, на время проверок включается и возвращается в исходное состояние
    /// в конце.
    /// </summary>
    private static async Task<string?> CheckSettingsFieldsChecksAsync(
        SettingsPage page,
        ISettingsManager settingsManager,
        IReadOnlyList<TemplateItem> originalSearchTemplates,
        IReadOnlyList<TemplateItem> originalReplaceTemplates)
    {
        string? error = await CheckSettingsSubfolderFieldAsync(page, settingsManager);
        if (error is not null)
        {
            return error;
        }

        ToggleSwitch? renameToggle = page.FindToggleSwitchForSelfTest("RenameRegexToggle");
        if (renameToggle is null)
        {
            return "тумблер «RenameRegexToggle» не найден на странице настроек";
        }

        SettingsViewModel viewModel = page.ViewModel;
        bool originalRenameControl = renameToggle.IsOn;
        bool originalRenameManager = settingsManager.RenameEnableRegex;
        try
        {
            if (!renameToggle.IsOn)
            {
                renameToggle.IsOn = true;
                bool enabled = await WaitUntilAsync(
                    () => renameToggle.IsOn
                        && viewModel.RenameEnableRegex
                        && settingsManager.RenameEnableRegex,
                    SettingsFieldTimeout);
                if (!enabled)
                {
                    error = "тумблер «RenameRegexToggle»: не удалось включить для ввода полей переименования";
                }
            }

            if (error is null)
            {
                error = await CheckSettingsTextFieldAsync(
                    page,
                    "RenameRegexSearchTextBox",
                    "selftest_(\\d+)",
                    () => settingsManager.RenameRegexSearch,
                    vm => vm.RenameRegexSearch,
                    static value => value);
            }

            if (error is null)
            {
                error = await CheckSettingsTextFieldAsync(
                    page,
                    "RenameRegexReplaceTextBox",
                    "selftest_$1",
                    () => settingsManager.RenameRegexReplace,
                    vm => vm.RenameRegexReplace,
                    static value => value);
            }

            if (error is null)
            {
                error = await CheckSettingsTemplateAsync(
                    page,
                    settingsManager,
                    "шаблоны поиска",
                    "AddSearchTemplateButton",
                    true,
                    originalSearchTemplates);
            }

            if (error is null)
            {
                error = await CheckSettingsTemplateAsync(
                    page,
                    settingsManager,
                    "шаблоны замены",
                    "AddReplaceTemplateButton",
                    false,
                    originalReplaceTemplates);
            }

            if (error is null)
            {
                error = await CheckSettingsToggleAsync(
                    page,
                    "ShowFrameRateBadgeToggle",
                    () => settingsManager.ShowFrameRateBadge,
                    vm => vm.ShowFrameRateBadge);
            }

            if (error is null)
            {
                error = await CheckSettingsToggleAsync(
                    page,
                    "ShowFrameModeBadgeToggle",
                    () => settingsManager.ShowFrameModeBadge,
                    vm => vm.ShowFrameModeBadge);
            }

            if (error is null)
            {
                error = await CheckSettingsToggleAsync(
                    page,
                    "ShowLogsTabToggle",
                    () => settingsManager.ShowLogsTab,
                    vm => vm.ShowLogsTab);
            }

            if (error is null)
            {
                error = await CheckSettingsToggleAsync(
                    page,
                    "AutoCheckUpdatesToggle",
                    () => settingsManager.AutoCheckUpdates,
                    vm => vm.AutoCheckUpdates);
            }

            if (error is null)
            {
                error = await CheckSettingsToggleAsync(
                    page,
                    "IncludePreReleasesToggle",
                    () => settingsManager.IncludePreReleases,
                    vm => vm.IncludePreReleases);
            }

            if (error is null)
            {
                error = await CheckSettingsToggleAsync(
                    page,
                    "ShowWhatsNewToggle",
                    () => settingsManager.ShowWhatsNewAfterUpdate,
                    vm => vm.ShowWhatsNewAfterUpdate);
            }

            if (error is null)
            {
                error = await CheckSettingsToggleAsync(
                    page,
                    "RenameUseRegexToggle",
                    () => settingsManager.RenameUseRegex,
                    vm => vm.RenameUseRegex);
            }
        }
        finally
        {
            renameToggle.IsOn = originalRenameControl;
            bool restored = await WaitUntilAsync(
                () => renameToggle.IsOn == originalRenameControl
                    && viewModel.RenameEnableRegex == originalRenameControl
                    && settingsManager.RenameEnableRegex == originalRenameManager,
                SettingsFieldTimeout);
            if (!restored)
            {
                string restoreError = "тумблер «RenameRegexToggle»: исходное значение не вернулось; " +
                    $"ожидались настройки «{BoolText(originalRenameManager)}» и контрол «{BoolText(originalRenameControl)}», " +
                    $"фактически настройки «{BoolText(settingsManager.RenameEnableRegex)}», " +
                    $"модель «{BoolText(viewModel.RenameEnableRegex)}», контрол «{BoolText(renameToggle.IsOn)}»";
                error = error is null ? restoreError : $"{error}; {restoreError}";
            }
        }

        return error;
    }

    /// <summary>
    /// Проверяет поле имени подпапки: при выключенном «AutoSubfolderToggle» поле
    /// недоступно, поэтому тумблер временно включается и возвращается в исходное
    /// состояние в конце.
    /// </summary>
    private static async Task<string?> CheckSettingsSubfolderFieldAsync(
        SettingsPage page,
        ISettingsManager settingsManager)
    {
        TextBox? box = page.FindTextBoxForSelfTest("SubfolderNameTextBox");
        if (box is null)
        {
            return "поле «SubfolderNameTextBox» не найдено на странице настроек";
        }

        ToggleSwitch? autoToggle = page.FindToggleSwitchForSelfTest("AutoSubfolderToggle");
        if (autoToggle is null)
        {
            return "тумблер «AutoSubfolderToggle» не найден на странице настроек";
        }

        SettingsViewModel viewModel = page.ViewModel;
        bool originalAutoControl = autoToggle.IsOn;
        bool originalAutoManager = settingsManager.UseAutoSubfolder;
        string? error = null;

        try
        {
            if (!box.IsEnabled)
            {
                autoToggle.IsOn = true;
                bool enabled = await WaitUntilAsync(
                    () => autoToggle.IsOn
                        && viewModel.UseAutoSubfolder
                        && settingsManager.UseAutoSubfolder
                        && box.IsEnabled,
                    SettingsFieldTimeout);
                if (!enabled)
                {
                    error = "поле «SubfolderNameTextBox» недоступно: после включения «AutoSubfolderToggle» поле не стало активным";
                }
            }

            if (error is null)
            {
                error = await CheckSettingsTextFieldAsync(
                    page,
                    "SubfolderNameTextBox",
                    "selftest_subfolder",
                    () => settingsManager.DefaultOutputSubfolder,
                    vm => vm.DefaultOutputSubfolder,
                    static value => string.IsNullOrEmpty(value) ? "KTools_Result" : value);
            }
        }
        finally
        {
            autoToggle.IsOn = originalAutoControl;
            bool restored = await WaitUntilAsync(
                () => autoToggle.IsOn == originalAutoControl
                    && viewModel.UseAutoSubfolder == originalAutoControl
                    && settingsManager.UseAutoSubfolder == originalAutoManager,
                SettingsFieldTimeout);
            if (!restored)
            {
                string restoreError = "тумблер «AutoSubfolderToggle»: исходное значение не вернулось; " +
                    $"ожидались настройки «{BoolText(originalAutoManager)}» и контрол «{BoolText(originalAutoControl)}», " +
                    $"фактически настройки «{BoolText(settingsManager.UseAutoSubfolder)}», " +
                    $"модель «{BoolText(viewModel.UseAutoSubfolder)}», контрол «{BoolText(autoToggle.IsOn)}»";
                error = error is null ? restoreError : $"{error}; {restoreError}";
            }
        }

        return error;
    }

    /// <summary>
    /// Вводит значение в текстовое поле как пользователь: ставит фокус, задаёт
    /// текст, уводит фокус и ждёт сохранения в менеджере настроек и модели
    /// представления. Если окно прогона не принимает фокус, значение фиксируется
    /// запасным вызовом того же изменения модели. Исходный текст возвращается
    /// в любом случае.
    /// </summary>
    private static async Task<string?> CheckSettingsTextFieldAsync(
        SettingsPage page,
        string controlName,
        string target,
        Func<string> readManager,
        Func<SettingsViewModel, string> readViewModel,
        Func<string, string> normalizeRestoredManager)
    {
        TextBox? box = page.FindTextBoxForSelfTest(controlName);
        if (box is null)
        {
            return $"поле «{controlName}» не найдено на странице настроек";
        }

        if (!box.IsEnabled)
        {
            return $"поле «{controlName}» недоступно для ввода";
        }

        SettingsViewModel viewModel = page.ViewModel;
        string originalText = box.Text;
        string originalViewModel = readViewModel(viewModel);
        string restoredManagerValue = normalizeRestoredManager(originalText);
        string? error = null;

        try
        {
            string typed = target;
            if (string.Equals(box.Text, typed, StringComparison.Ordinal))
            {
                // Значение совпало с исходным: без отличия привязка не подняла бы
                // изменение, поэтому вводим вариант с суффиксом.
                typed = target + "_";
            }

            bool focused = page.FocusSettingTextBoxForSelfTest(controlName);
            box.Text = typed;
            page.BlurSettingTextBoxForSelfTest();

            // Штатная фиксация по потере фокуса возможна только когда поле
            // действительно получило фокус; иначе ждём короткий таймаут и сразу
            // фиксируем значение запасным путём, не тратя полный таймаут поля.
            bool stored = focused && await WaitUntilAsync(
                () => string.Equals(box.Text, typed, StringComparison.Ordinal)
                    && string.Equals(readViewModel(viewModel), typed, StringComparison.Ordinal)
                    && string.Equals(readManager(), typed, StringComparison.Ordinal),
                SettingsBlurCommitTimeout);
            if (!stored)
            {
                page.CommitSettingTextBoxForSelfTest(controlName);
                stored = await WaitUntilAsync(
                    () => string.Equals(readViewModel(viewModel), typed, StringComparison.Ordinal)
                        && string.Equals(readManager(), typed, StringComparison.Ordinal),
                    SettingsFieldTimeout);
            }

            if (!stored)
            {
                error = $"поле «{controlName}»: после ввода ожидалось значение длиной {typed.Length} " +
                    $"в настройках и модели представления; фактически настройки длиной {readManager().Length}, " +
                    $"модель длиной {readViewModel(viewModel).Length}, поле длиной {box.Text.Length}";
            }
        }
        finally
        {
            bool focused = page.FocusSettingTextBoxForSelfTest(controlName);
            box.Text = originalText;
            page.BlurSettingTextBoxForSelfTest();

            // Ветка восстановления повторяет путь ввода: сначала короткое
            // ожидание штатной потери фокуса, затем запасная фиксация.
            bool restored = focused && await WaitUntilAsync(
                () => string.Equals(box.Text, originalText, StringComparison.Ordinal)
                    && string.Equals(readViewModel(viewModel), originalViewModel, StringComparison.Ordinal)
                    && string.Equals(readManager(), restoredManagerValue, StringComparison.Ordinal),
                SettingsBlurCommitTimeout);
            if (!restored)
            {
                page.CommitSettingTextBoxForSelfTest(controlName);
                restored = await WaitUntilAsync(
                    () => string.Equals(readViewModel(viewModel), originalViewModel, StringComparison.Ordinal)
                        && string.Equals(readManager(), restoredManagerValue, StringComparison.Ordinal),
                    SettingsFieldTimeout);
            }

            if (!restored)
            {
                string restoreError = $"поле «{controlName}»: исходное значение не вернулось; " +
                    $"ожидались текст длиной {originalText.Length} и настройка длиной {restoredManagerValue.Length}; " +
                    $"фактически настройки длиной {readManager().Length}, " +
                    $"модель длиной {readViewModel(viewModel).Length}, поле длиной {box.Text.Length}";
                error = error is null ? restoreError : $"{error}; {restoreError}";
            }
        }

        return error;
    }

    /// <summary>
    /// Проверяет кнопки шаблонов: дожидается, что отложенный LoadTemplatesUI уже
    /// построил строки и они совпадают с менеджером настроек, затем нажимает кнопку
    /// добавления штатным путём автоматизации, убеждается, что строка появилась и
    /// настройка сохранилась, после чего удаляет добавленную строку её штатной
    /// кнопкой удаления. В конце сверяет сохранённый список со снимком (порядок и
    /// поля); при любом расхождении возвращает исходное содержимое целиком.
    /// </summary>
    private static async Task<string?> CheckSettingsTemplateAsync(
        SettingsPage page,
        ISettingsManager settingsManager,
        string label,
        string addButtonName,
        bool isSearch,
        IReadOnlyList<TemplateItem> originalTemplates)
    {
        StackPanel container = page.FindTemplateContainerForSelfTest(isSearch);
        Button? addButton = page.FindButtonForSelfTest(addButtonName);
        if (addButton is null)
        {
            return $"кнопка «{addButtonName}» ({label}) не найдена на странице настроек";
        }

        Func<List<TemplateItem>> readManager = isSearch
            ? () => settingsManager.SearchTemplates
            : () => settingsManager.ReplaceTemplates;
        string managerKey = isSearch ? "SearchTemplates" : "ReplaceTemplates";

        // Строки шаблонов строит отложенный LoadTemplatesUI (DispatcherQueue Low):
        // до его выполнения рабочий список страницы пуст, и нажатие кнопки
        // добавления перезаписало бы настройку усечённым списком. Ждём, пока
        // строки, рабочий список страницы и менеджер настроек совпадут по числу.
        await WaitUntilAsync(() => page.AreTemplatesReadyForSelfTest(), SettingsUiTimeout);

        // Жёсткая защита от потери данных: если инвариант «строки == записи в
        // менеджере» и совпадение с исходным снимком не выполнены, шаг завершается
        // ошибкой БЕЗ клика по кнопке добавления.
        int originalRows = container.Children.Count;
        int originalManagerCount = readManager().Count;
        bool ready = originalRows == originalManagerCount
            && originalRows == originalTemplates.Count
            && page.AreTemplatesReadyForSelfTest()
            && TemplatesMatchNormalized(readManager(), originalTemplates);
        if (!ready)
        {
            return $"шаблоны ({label}): строки страницы не готовы к проверке; " +
                $"ожидалось строк {originalTemplates.Count} и записей {originalTemplates.Count} " +
                $"в настройке {managerKey}, фактически строк {originalRows}, записей {originalManagerCount}; " +
                $"готовность страницы: {BoolText(page.AreTemplatesReadyForSelfTest())}, " +
                $"{DescribeTemplatesMismatch(readManager(), originalTemplates)}";
        }

        string? error = null;
        try
        {
            if (!addButton.IsEnabled)
            {
                error = $"кнопка «{addButtonName}» ({label}) недоступна";
            }
            else
            {
                new ButtonAutomationPeer(addButton).Invoke();
                bool added = await WaitUntilAsync(
                    () => container.Children.Count == originalRows + 1
                        && readManager().Count == originalManagerCount + 1,
                    SettingsFieldTimeout);
                if (!added)
                {
                    error = $"шаблоны ({label}): после нажатия «{addButtonName}» ожидалось строк {originalRows + 1} " +
                        $"и записей {originalManagerCount + 1}; фактически строк {container.Children.Count}, " +
                        $"записей {readManager().Count} в настройке {managerKey}";
                }
                else if (!IsExpectedTemplateAddition(readManager(), originalTemplates))
                {
                    error = $"шаблоны ({label}): после нажатия «{addButtonName}» список в настройке {managerKey} " +
                        $"изменился не добавлением пустого шаблона в конец; " +
                        $"{DescribeTemplatesMismatch(readManager(), originalTemplates)}";
                }
                else if (!TryInvokeLastTemplateDelete(container))
                {
                    error = $"шаблоны ({label}): в добавленной строке не найдена кнопка удаления";
                }
                else
                {
                    bool deleted = await WaitUntilAsync(
                        () => container.Children.Count == originalRows
                            && readManager().Count == originalManagerCount,
                        SettingsFieldTimeout);
                    if (!deleted)
                    {
                        error = $"шаблоны ({label}): после удаления добавленного шаблона ожидалось строк {originalRows} " +
                            $"и записей {originalManagerCount}; фактически строк {container.Children.Count}, " +
                            $"записей {readManager().Count} в настройке {managerKey}";
                    }
                    else if (!TemplatesMatchNormalized(readManager(), originalTemplates))
                    {
                        error = $"шаблоны ({label}): после удаления добавленного шаблона сохранённый список " +
                            $"в настройке {managerKey} не равен исходному; " +
                            $"{DescribeTemplatesMismatch(readManager(), originalTemplates)}";
                    }
                }
            }
        }
        finally
        {
            // Гарантированный возврат к исходному числу строк: убираем всё, что
            // осталось добавлено сверх исходного количества.
            while (container.Children.Count > originalRows && TryInvokeLastTemplateDelete(container))
            {
                int before = container.Children.Count;
                await WaitUntilAsync(() => container.Children.Count < before, SettingsFieldTimeout);
                if (container.Children.Count >= before)
                {
                    break;
                }
            }

            // Жёсткая защита от потери данных: при любом расхождении содержимого
            // возвращаем исходный список целиком (порядок и поля), а не только
            // количество записей, и перестраиваем строки страницы из настроек.
            bool contentRestored = TemplatesMatchNormalized(readManager(), originalTemplates);
            if (!contentRestored)
            {
                WriteTemplates(settingsManager, isSearch, originalTemplates);
                contentRestored = await WaitUntilAsync(
                    () => TemplatesMatchExact(readManager(), originalTemplates),
                    SettingsFieldTimeout);
                page.ReloadTemplatesForSelfTest();
            }

            bool rowsRestored = container.Children.Count == originalRows;
            if (!rowsRestored)
            {
                page.ReloadTemplatesForSelfTest();
                rowsRestored = await WaitUntilAsync(
                    () => container.Children.Count == originalRows,
                    SettingsFieldTimeout);
            }

            if (!rowsRestored || !contentRestored)
            {
                string restoreError = $"шаблоны ({label}): исходное содержимое не вернулось; " +
                    $"ожидалось строк {originalRows} и записей {originalTemplates.Count} " +
                    $"в настройке {managerKey}; фактически строк {container.Children.Count}, " +
                    $"записей {readManager().Count}; {DescribeTemplatesMismatch(readManager(), originalTemplates)}";
                error = error is null ? restoreError : $"{error}; {restoreError}";
            }
        }

        return error;
    }

    /// <summary>
    /// Снимает глубокую копию списка шаблонов, чтобы снимок не зависел от
    /// последующих правок объектов в менеджере настроек и на странице.
    /// </summary>
    private static List<TemplateItem> CloneTemplates(IReadOnlyList<TemplateItem> templates)
    {
        var copy = new List<TemplateItem>(templates.Count);
        foreach (TemplateItem item in templates)
        {
            copy.Add(new TemplateItem
            {
                Pattern = item.Pattern ?? string.Empty,
                Description = item.Description ?? string.Empty
            });
        }

        return copy;
    }

    /// <summary>
    /// Записывает копию списка шаблонов в нужную настройку менеджера: сеттер
    /// выполняет штатную фиксацию (SetSetting) с записью в кэш и на диск.
    /// </summary>
    private static void WriteTemplates(
        ISettingsManager settingsManager,
        bool isSearch,
        IReadOnlyList<TemplateItem> templates)
    {
        List<TemplateItem> copy = CloneTemplates(templates);
        if (isSearch)
        {
            settingsManager.SearchTemplates = copy;
        }
        else
        {
            settingsManager.ReplaceTemplates = copy;
        }
    }

    /// <summary>
    /// Жёсткая защита от потери данных: сверяет списки шаблонов в менеджере
    /// настроек со снимками, снятыми до начала шага, и при любом расхождении
    /// возвращает исходное содержимое (порядок и поля) целиком, после чего
    /// перестраивает строки страницы из восстановленных настроек.
    /// </summary>
    private static async Task<string?> RestoreSettingsTemplatesAsync(
        SettingsPage page,
        ISettingsManager settingsManager,
        IReadOnlyList<TemplateItem> originalSearchTemplates,
        IReadOnlyList<TemplateItem> originalReplaceTemplates)
    {
        bool searchChanged = !TemplatesMatchExact(settingsManager.SearchTemplates, originalSearchTemplates);
        bool replaceChanged = !TemplatesMatchExact(settingsManager.ReplaceTemplates, originalReplaceTemplates);
        if (!searchChanged && !replaceChanged)
        {
            return null;
        }

        if (searchChanged)
        {
            WriteTemplates(settingsManager, true, originalSearchTemplates);
        }

        if (replaceChanged)
        {
            WriteTemplates(settingsManager, false, originalReplaceTemplates);
        }

        bool restored = await WaitUntilAsync(
            () => TemplatesMatchExact(settingsManager.SearchTemplates, originalSearchTemplates)
                && TemplatesMatchExact(settingsManager.ReplaceTemplates, originalReplaceTemplates),
            SettingsFieldTimeout);

        // Перестраиваем строки страницы из восстановленных настроек, чтобы
        // локальные списки страницы не могли позже перезаписать восстановленное.
        page.ReloadTemplatesForSelfTest();
        return restored
            ? null
            : "шаблоны: исходное содержимое списков шаблонов не вернулось в настройки";
    }

    /// <summary>
    /// Проверяет точное совпадение списков шаблонов: порядок и поля без
    /// нормализации описаний.
    /// </summary>
    private static bool TemplatesMatchExact(
        IReadOnlyList<TemplateItem> actual,
        IReadOnlyList<TemplateItem> expected)
    {
        if (actual.Count != expected.Count)
        {
            return false;
        }

        for (int i = 0; i < expected.Count; i++)
        {
            if (!string.Equals(actual[i].Pattern ?? string.Empty, expected[i].Pattern ?? string.Empty, StringComparison.Ordinal)
                || !string.Equals(actual[i].Description ?? string.Empty, expected[i].Description ?? string.Empty, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Сверяет списки шаблонов с учётом санитизации описаний, которую страница
    /// выполняет при построении строк и последующей фиксации списка.
    /// </summary>
    private static bool TemplatesMatchNormalized(
        IReadOnlyList<TemplateItem> actual,
        IReadOnlyList<TemplateItem> expected)
    {
        if (actual.Count != expected.Count)
        {
            return false;
        }

        for (int i = 0; i < expected.Count; i++)
        {
            if (!TemplateItemMatchesNormalized(actual[i], expected[i]))
            {
                return false;
            }
        }

        return true;
    }

    private static bool TemplateItemMatchesNormalized(TemplateItem actual, TemplateItem expected)
        => string.Equals(actual.Pattern ?? string.Empty, expected.Pattern ?? string.Empty, StringComparison.Ordinal)
            && string.Equals(
                NormalizeTemplateDescription(actual.Description),
                NormalizeTemplateDescription(expected.Description),
                StringComparison.Ordinal);

    /// <summary>
    /// Повторяет санитизацию описания, которую SettingsPage выполняет при
    /// загрузке строк шаблонов (CleanDescription): обрезка пробелов и ведущего тире.
    /// Сохранённый через страницу список приходит уже очищенным, поэтому сравнение
    /// содержимого учитывает эту нормализацию.
    /// </summary>
    private static string NormalizeTemplateDescription(string? description)
    {
        if (string.IsNullOrEmpty(description))
        {
            return string.Empty;
        }

        string result = description.Trim();
        if (result.StartsWith("—"))
        {
            result = result.Substring(1).Trim();
        }
        else if (result.StartsWith("-"))
        {
            result = result.Substring(1).Trim();
        }

        return result;
    }

    /// <summary>
    /// Проверяет, что после штатного добавления список равен исходному снимку
    /// плюс одна пустая запись в конце.
    /// </summary>
    private static bool IsExpectedTemplateAddition(
        IReadOnlyList<TemplateItem> actual,
        IReadOnlyList<TemplateItem> expected)
    {
        if (actual.Count != expected.Count + 1)
        {
            return false;
        }

        for (int i = 0; i < expected.Count; i++)
        {
            if (!TemplateItemMatchesNormalized(actual[i], expected[i]))
            {
                return false;
            }
        }

        TemplateItem added = actual[actual.Count - 1];
        return string.IsNullOrEmpty(added.Pattern) && string.IsNullOrEmpty(added.Description);
    }

    /// <summary>
    /// Описывает расхождение списка шаблонов с ожидаемым снимком для текста
    /// ошибки шага: количества записей и первая отличающаяся позиция.
    /// </summary>
    private static string DescribeTemplatesMismatch(
        IReadOnlyList<TemplateItem> actual,
        IReadOnlyList<TemplateItem> expected)
    {
        if (actual.Count != expected.Count)
        {
            return $"ожидалось записей {expected.Count}, фактически {actual.Count}";
        }

        for (int i = 0; i < expected.Count; i++)
        {
            bool patternSame = string.Equals(
                actual[i].Pattern ?? string.Empty,
                expected[i].Pattern ?? string.Empty,
                StringComparison.Ordinal);
            bool descriptionSame = string.Equals(
                NormalizeTemplateDescription(actual[i].Description),
                NormalizeTemplateDescription(expected[i].Description),
                StringComparison.Ordinal);
            if (!patternSame || !descriptionSame)
            {
                return $"запись {i + 1} отличается: шаблон {(patternSame ? "совпадает" : "отличается")}, " +
                    $"описание {(descriptionSame ? "совпадает" : "отличается")}";
            }
        }

        return "списки совпадают";
    }

    /// <summary>
    /// Нажимает кнопку удаления последней строки шаблонов (третья колонка строки,
    /// созданная в CreateTemplateRow) штатным путём автоматизации.
    /// </summary>
    private static bool TryInvokeLastTemplateDelete(StackPanel container)
    {
        if (container.Children.Count == 0 || container.Children[^1] is not Grid row)
        {
            return false;
        }

        if (row.Children.Count == 0 || row.Children[^1] is not Button deleteButton)
        {
            return false;
        }

        new ButtonAutomationPeer(deleteButton).Invoke();
        return true;
    }
}
