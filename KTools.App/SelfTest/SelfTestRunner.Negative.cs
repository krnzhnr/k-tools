// -*- coding: utf-8 -*-
using KTools_App.Core;
using KTools_App.Models;
using KTools_App.Scripts;
using KTools_App.Services.Contracts;
using KTools_App.UI.Pages;
using KTools_App.ViewModels;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;

namespace KTools_App.SelfTest;

internal static partial class SelfTestRunner
{
    private const string NegativeSettingsRegexControlName = "RenameRegexSearchTextBox";
    private const string NegativeSettingsRegexToggleName = "RenameRegexToggle";
    private const string NegativeInvalidRegexPattern = "[";
    private const string NegativeMissingFilePathPrefix = "ktools-selftest-missing";

    // Штатный статус панели при нажатии кнопки действия по пустой очереди
    // (WorkPanelViewModel.HandleEmptyQueue).
    private const string NegativeEmptyQueueStatus = "Очередь пуста";

    // Сводная строка модели предпросмотра без загруженных файлов (AllFilesDescriptionText).
    private const string NegativeEmptySubtitleDescription =
        "Всего файлов: 0 • Реплик: 0 • Активных: 0 • Исключено: 0";

    /// <summary>
    /// Шаг negative: негативные сценарии с проверкой наблюдаемого состояния и
    /// штатных сообщений. Некорректный ввод времени в калькуляторе сдвига
    /// (пустая строка, «abc», «99:99:999») нормализуется потерей фокуса в исходную
    /// маску, результат не содержит мусора, страница восстанавливается валидной
    /// парой. Рабочая панель не принимает отсутствующий файл в очередь, а кнопка
    /// действия по пустой очереди не запускает обработку и показывает штатный
    /// статус «Очередь пуста». Модель предпросмотра субтитров не падает на
    /// отсутствующем файле и остаётся пустой. Страница настроек сохраняет
    /// некорректное регулярное выражение как есть, без ошибки. В конце приложение
    /// возвращается на главную, настройки, история и состояние скрипта возвращаются
    /// к исходному виду.
    /// </summary>
    private static async Task<string?> CheckNegativeAsync(
        Window window,
        MainPage mainPage,
        INavigationService navigation,
        IScriptRegistry registry,
        ISettingsManager settingsManager,
        AbstractScript script,
        NegativeOutcome outcome)
    {
        string? error = null;
        try
        {
            error = await CheckNegativeTimingAsync(window, mainPage, settingsManager, outcome);
            if (error is null)
            {
                error = await CheckNegativeWorkPanelAsync(window, navigation, script, outcome);
            }

            if (error is null)
            {
                error = await CheckNegativeSubtitlePreviewViewModelAsync(registry, settingsManager, outcome);
            }

            if (error is null)
            {
                error = await CheckNegativeSettingsFieldAsync(window, mainPage, settingsManager, outcome);
            }
        }
        finally
        {
            // Возврат на главную выполняем при любом исходе проверок, чтобы
            // следующие шаги не зависели от текущей страницы.
            string? homeError = await ReturnToHomeAsync(window, mainPage);
            if (homeError is not null)
            {
                error = error is null ? homeError : $"{error}; {homeError}";
            }
        }

        return error;
    }

    /// <summary>
    /// Проверка 1: открывает страницу калькулятора сдвига, снимает исходные поля и
    /// историю, вводит некорректные значения и возвращает исходное состояние в finally.
    /// </summary>
    private static async Task<string?> CheckNegativeTimingAsync(
        Window window,
        MainPage mainPage,
        ISettingsManager settingsManager,
        NegativeOutcome outcome)
    {
        if (!mainPage.SelectNavItemForSelfTest(TimingCalculatorNavTag))
        {
            return $"пункт меню «{TimingCalculatorNavTag}» не найден в NavigationView";
        }

        TimingCalculatorPage? page = null;
        bool opened = await WaitUntilAsync(
            () =>
            {
                page = FindDescendant<TimingCalculatorPage>(window.Content);
                return page is not null && page.IsLoaded && IsHeaderTitle(mainPage, TimingCalculatorHeaderTitle);
            },
            NavigationTimeout);
        if (!opened || page is null)
        {
            return $"пункт меню «{TimingCalculatorNavTag}»: ожидалась страница TimingCalculatorPage " +
                $"с заголовком «{TimingCalculatorHeaderTitle}», фактически {ReadCurrentPageName(mainPage)} " +
                $"с заголовком «{ReadHeaderTitle(mainPage)}»";
        }

        string originalBefore = page.TimeBeforeTextForSelfTest;
        string originalAfter = page.TimeAfterTextForSelfTest;
        List<TimingHistoryEntry> originalHistory = TimingCalculatorPage.LoadHistory(settingsManager);
        string? error = null;
        try
        {
            error = await CheckNegativeTimingInputsAsync(page, outcome);
        }
        finally
        {
            page.EnterTimePairForSelfTest(originalBefore, originalAfter);
            string? restoreError = await RestoreTimingCalculatorHistoryAsync(page, settingsManager, originalHistory);
            if (restoreError is not null)
            {
                error = error is null ? restoreError : $"{error}; {restoreError}";
            }
        }

        return error;
    }

    /// <summary>
    /// Вводит в оба поля времени некорректные значения в обход маски и поднимает
    /// штатную потерю фокуса: ожидаются исходная маска 0:00:00.000, нулевой
    /// результат без мусора и подпись «Сдвиг отсутствует». Затем проверяет
    /// нормализацию пути вставки (некорректное значение заменяется маской) и
    /// восстановление страницы валидной парой.
    /// </summary>
    private static async Task<string?> CheckNegativeTimingInputsAsync(
        TimingCalculatorPage page,
        NegativeOutcome outcome)
    {
        string[] invalidValues = { string.Empty, "abc", "99:99:999" };
        var observed = new List<string>(invalidValues.Length);
        foreach (string invalid in invalidValues)
        {
            page.EnterRawTimeTextForSelfTest(invalid, invalid);

            string label = invalid.Length == 0 ? "пустая строка" : $"«{invalid}»";
            bool normalized = await WaitUntilAsync(
                () => string.Equals(page.TimeBeforeTextForSelfTest, TimingDefaultTime, StringComparison.Ordinal)
                    && string.Equals(page.TimeAfterTextForSelfTest, TimingDefaultTime, StringComparison.Ordinal)
                    && string.Equals(page.ResultTimeTextForSelfTest, TimingZeroShift, StringComparison.Ordinal)
                    && string.Equals(page.ResultMsTextForSelfTest, TimingZeroMsText, StringComparison.Ordinal)
                    && string.Equals(page.DirectionTextForSelfTest, TimingZeroDirection, StringComparison.Ordinal),
                SettingsFieldTimeout);
            if (!normalized)
            {
                return $"TimingCalculator, ввод {label}: ожидались поля «{TimingDefaultTime}» и «{TimingDefaultTime}», " +
                    $"результат «{TimingZeroShift}», «{TimingZeroMsText}», направление «{TimingZeroDirection}»; " +
                    $"фактически поля «{page.TimeBeforeTextForSelfTest}» и «{page.TimeAfterTextForSelfTest}», " +
                    $"результат «{page.ResultTimeTextForSelfTest}», «{page.ResultMsTextForSelfTest}», " +
                    $"направление «{page.DirectionTextForSelfTest}»";
            }

            observed.Add($"{(invalid.Length == 0 ? "пусто" : invalid)} → {page.TimeBeforeTextForSelfTest}, «{page.ResultMsTextForSelfTest}»");
        }

        outcome.TimingInvalidInputs = string.Join("; ", observed);

        // Путь вставки (NormalizeTimeText): некорректное значение заменяется исходной
        // маской, целевое время считается штатно — 0:00:03.500 даёт 3500 ms.
        page.EnterTimePairForSelfTest("abc", TimingForwardAfter);
        string? error = await WaitForTimingCalculatorResultAsync(
            page,
            "нормализация некорректного значения «abc»",
            TimingDefaultTime,
            TimingForwardAfter,
            "0:00:03.50",
            "3500 ms",
            TimingForwardDirection);
        if (error is not null)
        {
            return error;
        }

        // Страница восстанавливается: валидная пара снова даёт эталонный результат.
        page.EnterTimePairForSelfTest(TimingForwardBefore, TimingForwardAfter);
        return await WaitForTimingCalculatorResultAsync(
            page,
            "валидный ввод после некорректного",
            TimingForwardBefore,
            TimingForwardAfter,
            TimingForwardShift,
            TimingForwardMsText,
            TimingForwardDirection);
    }

    /// <summary>
    /// Проверки 2 и 3: открывает рабочую панель скрипта, снимает состояние скрипта,
    /// проверяет отсутствующий файл и кнопку действия по пустой очереди, в finally
    /// возвращает статус, журнал, прогресс и раскрытие журнала.
    /// </summary>
    private static async Task<string?> CheckNegativeWorkPanelAsync(
        Window window,
        INavigationService navigation,
        AbstractScript script,
        NegativeOutcome outcome)
    {
        WorkPanel? panel = await OpenWorkPanelAsync(window, navigation, script);
        if (panel is null)
        {
            return $"панель скрипта '{script.Name}' не открылась за отведённое время";
        }

        bool loaded = await WaitUntilAsync(
            () => panel.IsLoaded && ReferenceEquals(panel.ViewModel.ActiveScript, script),
            NavigationTimeout);
        if (!loaded)
        {
            return $"панель скрипта '{script.Name}' не догрузилась за отведённое время";
        }

        string originalStatus = script.SavedStatusText;
        string originalLog = script.SavedLogText;
        string originalOutput = script.SavedOutputPath;
        double originalProgress = script.SavedGlobalProgress;
        bool originalLogExpanded = panel.ViewModel.IsLogExpanded;
        string missingPath = Path.Combine(
            Path.GetTempPath(),
            $"{NegativeMissingFilePathPrefix}-{Guid.NewGuid():N}.wav");

        string? error = null;
        try
        {
            error = await CheckNegativeWorkPanelScenarioAsync(panel, script, missingPath, outcome);
        }
        finally
        {
            RestoreNegativeWorkPanelState(
                window,
                script,
                originalStatus,
                originalLog,
                originalOutput,
                originalProgress,
                originalLogExpanded);
        }

        return error;
    }

    /// <summary>
    /// Очищает очередь и пробует добавить отсутствующий файл тем же путём, что дроп:
    /// FileListControl.AddFiles отсеивает его по File.Exists, поэтому очередь остаётся
    /// пустой, а хук возвращает признак готовности списка. Затем нажимает кнопку
    /// действия по пустой очереди и проверяет, что обработка не началась, а статус
    /// штатный — «Очередь пуста».
    /// </summary>
    private static async Task<string?> CheckNegativeWorkPanelScenarioAsync(
        WorkPanel panel,
        AbstractScript script,
        string missingPath,
        NegativeOutcome outcome)
    {
        panel.ClearFilesForSelfTest();
        bool cleared = await WaitUntilAsync(
            () => panel.ViewModel.Files.Count == 0,
            SettingsFieldTimeout);
        if (!cleared)
        {
            return $"очередь не очистилась перед проверкой отсутствующего файла: осталось {panel.ViewModel.Files.Count} файл(ов)";
        }

        if (File.Exists(missingPath))
        {
            return $"временный путь отсутствующего файла уже занят: '{missingPath}'";
        }

        bool accepted = panel.TryAddFilesForSelfTest(new[] { missingPath });
        await Task.Delay(WorkPanelControlsSettleDelay);

        int filesAfter = panel.ViewModel.Files.Count;
        outcome.MissingFileAccepted = accepted;
        outcome.MissingFileCount = filesAfter;

        if (!accepted)
        {
            return "TryAddFilesForSelfTest вернул false: список файлов панели не создан";
        }

        if (!panel.IsFileListReadyForSelfTest)
        {
            return "список файлов панели недоступен после попытки добавить отсутствующий файл";
        }

        if (filesAfter != 0)
        {
            return $"отсутствующий файл попал в очередь: ожидалось 0, фактически {filesAfter}";
        }

        // Пустая очередь + кнопка действия: шаг workpanel-controls проверяет это подробно,
        // здесь только фиксируем, что запуск не начался и статус штатный, без ошибки.
        if (panel.ViewModel.IsProcessing || script.IsProcessing)
        {
            return "до нажатия кнопки действия по пустой очереди уже идёт обработка";
        }

        Button actionButton = panel.ActionButtonForSelfTest;
        if (!actionButton.IsEnabled)
        {
            return "кнопка действия недоступна при пустой очереди";
        }

        string beforeContent = ReadButtonContent(actionButton);
        new ButtonAutomationPeer(actionButton).Invoke();

        bool handled = await WaitUntilAsync(
            () => string.Equals(panel.ViewModel.StatusText, NegativeEmptyQueueStatus, StringComparison.Ordinal)
                && string.Equals(panel.StatusTextBlockForSelfTest.Text, panel.ViewModel.StatusText, StringComparison.Ordinal),
            SettingsFieldTimeout);
        outcome.EmptyQueueStatus = panel.ViewModel.StatusText;

        if (panel.ViewModel.IsProcessing || script.IsProcessing)
        {
            return $"нажатие кнопки «{beforeContent}» по пустой очереди запустило обработку: " +
                $"IsProcessing = {panel.ViewModel.IsProcessing}, скрипт {script.IsProcessing}";
        }

        string afterContent = ReadButtonContent(actionButton);
        if (!string.Equals(afterContent, beforeContent, StringComparison.Ordinal))
        {
            return $"текст кнопки действия изменился после нажатия по пустой очереди: «{beforeContent}» → «{afterContent}»";
        }

        if (!handled)
        {
            return $"нажатие кнопки действия по пустой очереди: ожидался штатный статус «{NegativeEmptyQueueStatus}»; " +
                $"фактически модель «{panel.ViewModel.StatusText}», блок «{panel.StatusTextBlockForSelfTest.Text}»";
        }

        if (panel.ViewModel.Files.Count != 0)
        {
            return $"после нажатия по пустой очереди в очереди появилось файлов: {panel.ViewModel.Files.Count}";
        }

        return null;
    }

    /// <summary>
    /// Возвращает сохранённое состояние скрипта и раскрытие журнала панели,
    /// снятое до шага negative.
    /// </summary>
    private static void RestoreNegativeWorkPanelState(
        Window window,
        AbstractScript script,
        string originalStatus,
        string originalLog,
        string originalOutput,
        double originalProgress,
        bool originalLogExpanded)
    {
        script.SavedLogText = originalLog;
        script.SavedStatusText = originalStatus;
        script.SavedGlobalProgress = originalProgress;
        script.SavedOutputPath = originalOutput;

        WorkPanel? current = FindDescendant<WorkPanel>(window.Content);
        if (current is not null && ReferenceEquals(current.ViewModel.ActiveScript, script))
        {
            script.RaiseStateChanged();
            current.ViewModel.IsLogExpanded = originalLogExpanded;
        }
    }

    /// <summary>
    /// Проверка 4: создаёт модель предпросмотра субтитров тем же путём, что шаг
    /// subtitle-preview, и загружает отсутствующий файл. Исключение обрабатывается
    /// внутри (ParseSubtitleFile выходит по File.Exists), реплики и фильтры остаются
    /// пустыми. Снимок настроек группы и состояния фильтра восстанавливается в finally.
    /// </summary>
    private static async Task<string?> CheckNegativeSubtitlePreviewViewModelAsync(
        IScriptRegistry registry,
        ISettingsManager settingsManager,
        NegativeOutcome outcome)
    {
        SubtitlesConvertScript? subScript = registry.Scripts
            .OfType<SubtitlesConvertScript>()
            .FirstOrDefault();
        if (subScript is null)
        {
            return "в реестре нет скрипта конвертации субтитров SubtitlesConvertScript";
        }

        string settingsGroup = settingsManager.GetSafeGroupName(subScript.Name);
        SubtitleFilterState filterState = subScript.FilterState;

        bool originalStripFormatting = settingsManager.GetSetting(settingsGroup, "strip_formatting", true);
        bool originalStripCaps = settingsManager.GetSetting(settingsGroup, "strip_caps", false);
        List<Dictionary<string, object>> originalPatterns =
            settingsManager.GetSetting<List<Dictionary<string, object>>?>(settingsGroup, "text_patterns", null)
            ?? new List<Dictionary<string, object>>();

        bool originalFilterStripFormatting = filterState.StripFormatting;
        bool originalFilterStripCaps = filterState.StripCaps;
        List<string> originalExcludedActors = filterState.ExcludedActors.ToList();
        List<string> originalExcludedStyles = filterState.ExcludedStyles.ToList();
        List<string> originalExcludedEffects = filterState.ExcludedEffects.ToList();
        List<Dictionary<string, object>> originalFilterPatterns = filterState.TextPatterns
            .Select(pattern => new Dictionary<string, object>(pattern, StringComparer.Ordinal))
            .ToList();

        string missingPath = Path.Combine(
            Path.GetTempPath(),
            $"{NegativeMissingFilePathPrefix}-{Guid.NewGuid():N}.srt");

        string? error = null;
        try
        {
            // Синхронизация FilterState с настройками — тот же путь, что в шаге subtitle-preview.
            filterState.StripFormatting = settingsManager.GetSetting(settingsGroup, "strip_formatting", true);
            filterState.StripCaps = settingsManager.GetSetting(settingsGroup, "strip_caps", false);
            filterState.ExcludedActors.Clear();
            filterState.ExcludedStyles.Clear();
            filterState.ExcludedEffects.Clear();
            filterState.TextPatterns.Clear();
            var rawPatterns = settingsManager.GetSetting<List<Dictionary<string, object>>?>(
                settingsGroup,
                "text_patterns",
                null);
            if (rawPatterns != null)
            {
                filterState.TextPatterns.AddRange(rawPatterns);
            }

            if (File.Exists(missingPath))
            {
                return $"временный путь отсутствующего файла уже занят: '{missingPath}'";
            }

            var viewModel = SubtitlePreviewWindow.CreateViewModelForSelfTest(
                filterState,
                settingsGroup,
                settingsManager,
                PageContext.CreateAssParser(),
                PageContext.LogService);
            await viewModel.LoadDataAsync(new[] { missingPath });

            int lines = viewModel.SubtitleLines.Count;
            int filtered = viewModel.FilteredLines.Count;
            string description = viewModel.AllFilesDescriptionText;
            outcome.SubtitleLinesCount = lines;
            outcome.SubtitleDescription = description;

            if (lines != 0 || filtered != 0)
            {
                return $"SubtitlePreview, отсутствующий файл: ожидалось реплик 0; " +
                    $"фактически SubtitleLines {lines}, FilteredLines {filtered}";
            }

            if (viewModel.Actors.Count != 0 || viewModel.Styles.Count != 0 || viewModel.Effects.Count != 0)
            {
                return "SubtitlePreview, отсутствующий файл: фильтры не пусты; " +
                    $"актёров {viewModel.Actors.Count}, стилей {viewModel.Styles.Count}, эффектов {viewModel.Effects.Count}";
            }

            if (viewModel.FileCards.Count != 0)
            {
                return $"SubtitlePreview, отсутствующий файл: ожидалось карточек файлов 0, фактически {viewModel.FileCards.Count}";
            }

            if (viewModel.TotalLinesCount != 0 || viewModel.TotalActiveLinesCount != 0 || viewModel.TotalDeletedLinesCount != 0)
            {
                return "SubtitlePreview, отсутствующий файл: счётчики не нулевые; " +
                    $"всего {viewModel.TotalLinesCount}, активных {viewModel.TotalActiveLinesCount}, " +
                    $"исключено {viewModel.TotalDeletedLinesCount}";
            }

            if (!string.Equals(description, NegativeEmptySubtitleDescription, StringComparison.Ordinal))
            {
                return $"SubtitlePreview, отсутствующий файл: ожидалась сводка «{NegativeEmptySubtitleDescription}», " +
                    $"фактически «{description}»";
            }
        }
        finally
        {
            filterState.StripFormatting = originalFilterStripFormatting;
            filterState.StripCaps = originalFilterStripCaps;
            filterState.ExcludedActors.Clear();
            filterState.ExcludedActors.UnionWith(originalExcludedActors);
            filterState.ExcludedStyles.Clear();
            filterState.ExcludedStyles.UnionWith(originalExcludedStyles);
            filterState.ExcludedEffects.Clear();
            filterState.ExcludedEffects.UnionWith(originalExcludedEffects);
            filterState.TextPatterns.Clear();
            filterState.TextPatterns.AddRange(
                originalFilterPatterns.Select(pattern => new Dictionary<string, object>(pattern, StringComparer.Ordinal)));

            settingsManager.SetSetting(settingsGroup, "strip_formatting", originalStripFormatting);
            settingsManager.SetSetting(settingsGroup, "strip_caps", originalStripCaps);
            settingsManager.SetSetting(settingsGroup, "text_patterns", originalPatterns);
            PersistenceResult saveResult = settingsManager.SaveSettings();
            string? restoreError = CheckSubtitlePreviewSettingsRestored(
                settingsManager,
                settingsGroup,
                originalStripFormatting,
                originalStripCaps,
                originalPatterns,
                saveResult);
            if (restoreError is not null)
            {
                error = error is null ? restoreError : $"{error}; {restoreError}";
            }
        }

        return error;
    }

    /// <summary>
    /// Проверка 5: открывает страницу настроек выбором пункта «Настройки» и
    /// передаёт управление сценарию ввода некорректного регулярного выражения.
    /// </summary>
    private static async Task<string?> CheckNegativeSettingsFieldAsync(
        Window window,
        MainPage mainPage,
        ISettingsManager settingsManager,
        NegativeOutcome outcome)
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

        return await CheckNegativeSettingsRegexFieldAsync(window, page, settingsManager, outcome);
    }

    /// <summary>
    /// Вводит некорректное регулярное выражение в поле шаблона поиска переименования
    /// тем же путём, что шаг settings-fields (фокус, текст, потеря фокуса, запасная
    /// фиксация моделью). Ожидается: приложение не падает, значение сохраняется как
    /// есть в модели и настройках, фиксация не помечена сбоем. Исходный текст и
    /// положение тумблера возвращаются в finally.
    /// </summary>
    private static async Task<string?> CheckNegativeSettingsRegexFieldAsync(
        Window window,
        SettingsPage page,
        ISettingsManager settingsManager,
        NegativeOutcome outcome)
    {
        TextBox? box = page.FindTextBoxForSelfTest(NegativeSettingsRegexControlName);
        if (box is null)
        {
            return "поле «RenameRegexSearchTextBox» не найдено на странице настроек";
        }

        ToggleSwitch? renameToggle = page.FindToggleSwitchForSelfTest(NegativeSettingsRegexToggleName);
        if (renameToggle is null)
        {
            return "тумблер «RenameRegexToggle» не найден на странице настроек";
        }

        SettingsViewModel viewModel = page.ViewModel;
        bool originalToggle = renameToggle.IsOn;
        string originalText = box.Text;
        string originalViewModel = viewModel.RenameRegexSearch;
        string originalManager = settingsManager.RenameRegexSearch;
        string invalidPattern = string.Equals(originalText, NegativeInvalidRegexPattern, StringComparison.Ordinal)
            ? NegativeInvalidRegexPattern + "("
            : NegativeInvalidRegexPattern;

        string? error = null;
        try
        {
            if (!renameToggle.IsOn)
            {
                renameToggle.IsOn = true;
                bool enabled = await WaitUntilAsync(
                    () => renameToggle.IsOn
                        && viewModel.RenameEnableRegex
                        && settingsManager.RenameEnableRegex
                        && box.IsEnabled,
                    SettingsFieldTimeout);
                if (!enabled)
                {
                    error = "тумблер «RenameRegexToggle»: не удалось включить для ввода шаблона поиска";
                }
            }

            if (error is null)
            {
                error = await EnterNegativeInvalidRegexAsync(page, box, viewModel, settingsManager, invalidPattern, outcome);
            }

            if (error is null)
            {
                bool alive = await WaitUntilAsync(
                    () => ReferenceEquals(FindDescendant<SettingsPage>(window.Content), page) && page.IsLoaded,
                    SettingsFieldTimeout);
                if (!alive)
                {
                    error = "страница настроек перестала быть активной после ввода некорректного шаблона";
                }
            }
        }
        finally
        {
            string? restoreError = await RestoreNegativeSettingsRegexAsync(
                page,
                renameToggle,
                box,
                viewModel,
                settingsManager,
                originalText,
                originalViewModel,
                originalManager,
                originalToggle);
            if (restoreError is not null)
            {
                error = error is null ? restoreError : $"{error}; {restoreError}";
            }
        }

        return error;
    }

    /// <summary>
    /// Вводит некорректный шаблон в поле тем же путём, что settings-fields, и
    /// проверяет наблюдаемое состояние: текст поля, модель, настройки и состояние
    /// последней фиксации.
    /// </summary>
    private static async Task<string?> EnterNegativeInvalidRegexAsync(
        SettingsPage page,
        TextBox box,
        SettingsViewModel viewModel,
        ISettingsManager settingsManager,
        string invalidPattern,
        NegativeOutcome outcome)
    {
        if (!box.IsEnabled)
        {
            return "поле «RenameRegexSearchTextBox» недоступно для ввода после включения переименования";
        }

        bool focused = page.FocusSettingTextBoxForSelfTest(NegativeSettingsRegexControlName);
        box.Text = invalidPattern;
        page.BlurSettingTextBoxForSelfTest();

        bool stored = focused && await WaitUntilAsync(
            () => string.Equals(box.Text, invalidPattern, StringComparison.Ordinal)
                && string.Equals(viewModel.RenameRegexSearch, invalidPattern, StringComparison.Ordinal)
                && string.Equals(settingsManager.RenameRegexSearch, invalidPattern, StringComparison.Ordinal),
            SettingsBlurCommitTimeout);
        if (!stored)
        {
            page.CommitSettingTextBoxForSelfTest(NegativeSettingsRegexControlName);
            stored = await WaitUntilAsync(
                () => string.Equals(viewModel.RenameRegexSearch, invalidPattern, StringComparison.Ordinal)
                    && string.Equals(settingsManager.RenameRegexSearch, invalidPattern, StringComparison.Ordinal),
                SettingsFieldTimeout);
        }

        outcome.InvalidRegex = invalidPattern;
        outcome.InvalidRegexCommitState = viewModel.LastCommitState.ToString();

        if (!stored)
        {
            return $"поле «RenameRegexSearchTextBox»: некорректный шаблон «{invalidPattern}» не сохранился; " +
                $"поле «{box.Text}», модель «{viewModel.RenameRegexSearch}», настройки «{settingsManager.RenameRegexSearch}»";
        }

        if (!string.Equals(box.Text, invalidPattern, StringComparison.Ordinal))
        {
            return $"после фиксации некорректного шаблона поле показало «{box.Text}» вместо «{invalidPattern}»";
        }

        if (viewModel.LastCommitState == SettingCommitState.Failed)
        {
            return $"фиксация некорректного шаблона «{invalidPattern}» отмечена сбоем: " +
                $"код «{viewModel.LastCommitErrorCode}»";
        }

        return null;
    }

    /// <summary>
    /// Возвращает исходный текст поля поиска переименования и положение тумблера
    /// «RenameRegexToggle» тем же путём, что и ввод, и сверяет модель, настройки и
    /// контролы со снимком.
    /// </summary>
    private static async Task<string?> RestoreNegativeSettingsRegexAsync(
        SettingsPage page,
        ToggleSwitch renameToggle,
        TextBox box,
        SettingsViewModel viewModel,
        ISettingsManager settingsManager,
        string originalText,
        string originalViewModel,
        string originalManager,
        bool originalToggle)
    {
        bool focused = page.FocusSettingTextBoxForSelfTest(NegativeSettingsRegexControlName);
        box.Text = originalText;
        page.BlurSettingTextBoxForSelfTest();

        bool restored = focused && await WaitUntilAsync(
            () => string.Equals(box.Text, originalText, StringComparison.Ordinal)
                && string.Equals(viewModel.RenameRegexSearch, originalViewModel, StringComparison.Ordinal)
                && string.Equals(settingsManager.RenameRegexSearch, originalManager, StringComparison.Ordinal),
            SettingsBlurCommitTimeout);
        if (!restored)
        {
            page.CommitSettingTextBoxForSelfTest(NegativeSettingsRegexControlName);
            restored = await WaitUntilAsync(
                () => string.Equals(viewModel.RenameRegexSearch, originalViewModel, StringComparison.Ordinal)
                    && string.Equals(settingsManager.RenameRegexSearch, originalManager, StringComparison.Ordinal),
                SettingsFieldTimeout);
        }

        string? error = null;
        if (!restored)
        {
            error = "поле «RenameRegexSearchTextBox»: исходное значение не вернулось; " +
                $"ожидались модель «{originalViewModel}» и настройки «{originalManager}», " +
                $"фактически поле «{box.Text}», модель «{viewModel.RenameRegexSearch}», " +
                $"настройки «{settingsManager.RenameRegexSearch}»";
        }

        if (renameToggle.IsOn != originalToggle)
        {
            renameToggle.IsOn = originalToggle;
            bool toggleRestored = await WaitUntilAsync(
                () => renameToggle.IsOn == originalToggle
                    && viewModel.RenameEnableRegex == originalToggle
                    && settingsManager.RenameEnableRegex == originalToggle,
                SettingsFieldTimeout);
            if (!toggleRestored)
            {
                string toggleError = "тумблер «RenameRegexToggle»: исходное положение не вернулось; " +
                    $"ожидалось {BoolText(originalToggle)}; фактически контрол {BoolText(renameToggle.IsOn)}, " +
                    $"модель {BoolText(viewModel.RenameEnableRegex)}, настройки {BoolText(settingsManager.RenameEnableRegex)}";
                error = error is null ? toggleError : $"{error}; {toggleError}";
            }
        }

        return error;
    }
}

/// <summary>
/// Наблюдаемые результаты шага negative для итоговой строки отчёта смоука.
/// </summary>
internal sealed class NegativeOutcome
{
    /// <summary>Итог по трём некорректным значениям времени в калькуляторе сдвига.</summary>
    public string TimingInvalidInputs { get; set; } = string.Empty;

    /// <summary>Признак, что путь дропа принят готовым списком файлов панели.</summary>
    public bool MissingFileAccepted { get; set; }

    /// <summary>Число элементов очереди после попытки добавить отсутствующий файл.</summary>
    public int MissingFileCount { get; set; }

    /// <summary>Статус панели после нажатия кнопки действия по пустой очереди.</summary>
    public string EmptyQueueStatus { get; set; } = string.Empty;

    /// <summary>Число реплик модели предпросмотра после загрузки отсутствующего файла.</summary>
    public int SubtitleLinesCount { get; set; }

    /// <summary>Сводная строка модели предпросмотра после загрузки отсутствующего файла.</summary>
    public string SubtitleDescription { get; set; } = string.Empty;

    /// <summary>Некорректный шаблон, введённый в поле поиска переименования.</summary>
    public string InvalidRegex { get; set; } = string.Empty;

    /// <summary>Состояние последней фиксации некорректного шаблона в настройках.</summary>
    public string InvalidRegexCommitState { get; set; } = string.Empty;

    /// <summary>Краткая сводка наблюдаемых значений для отчёта.</summary>
    public string Summary =>
        $"TimingCalculator: {TimingInvalidInputs}, восстановление 2500 ms; " +
        $"WorkPanel: отсутствующий файл — TryAddFilesForSelfTest={MissingFileAccepted}, очередь {MissingFileCount}, " +
        $"пустая очередь — статус «{EmptyQueueStatus}»; " +
        $"SubtitlePreview: реплик {SubtitleLinesCount}, «{SubtitleDescription}»; " +
        $"SettingsPage: шаблон «{InvalidRegex}» сохранён как есть ({InvalidRegexCommitState})";
}
