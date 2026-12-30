// -*- coding: utf-8 -*-
using System.Text;

using KTools_App.Models;
using KTools_App.Scripts;
using KTools_App.Services.Contracts;
using KTools_App.UI.Pages;
using KTools_App.ViewModels;

using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;

namespace KTools_App.SelfTest;

internal static partial class SelfTestRunner
{
    private const string SubtitlePreviewAddPatternButtonName = "AddPatternButton";
    private const string SubtitlePreviewDoneButtonName = "DoneButton";

    // Уникальное слово из первой SRT-реплики: поиск обязан оставить одну строку.
    private const string SubtitlePreviewSearchQuery = "курсивом";

    // Ожидаемое число реплик во временных файлах шага: 2 строки SRT + 3 диалога ASS.
    private const int SubtitlePreviewExpectedLines = 5;

    private const string SubtitlePreviewSrtContent = """
        1
        00:00:01,000 --> 00:00:03,000
        <i>Первая реплика с курсивом</i>

        2
        00:00:04,000 --> 00:00:06,000
        Вторая реплика без тегов
        """;

    // ASS даёт разные актёры, стили и непустой спецэффект для вкладок фильтров.
    private const string SubtitlePreviewAssContent = """
        [Script Info]
        Title: Selftest
        ScriptType: v4.00+

        [V4+ Styles]
        Format: Name, Fontname, Fontsize
        Style: Default,Arial,20

        [Events]
        Format: Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text
        Dialogue: 0:00:01.00,0:00:03.00,Основной,Актёр Альфа,0,0,0,,Реплика первого актёра
        Dialogue: 0:00:04.00,0:00:06.00,Второстепенный,Актёр Бета,0,0,0,Karaoke,Реплика второго актёра
        Dialogue: 0:00:07.00,0:00:09.00,Основной,Актёр Альфа,0,0,0,,Ещё одна реплика первого актёра
        """;

    /// <summary>
    /// Шаг subtitle-preview: открывает окно предпросмотра субтитров на временных
    /// SRT и ASS файлах, проверяет загрузку и статистику, переключает разделы
    /// бокового меню, щёлкает фильтры актёров/стилей/эффектов и кнопки «Выбрать все»/
    /// «Снять все», вводит поисковую строку, добавляет и удаляет паттерн, закрывает
    /// окно кнопкой «Готово». Снимок настроек группы скрипта и состояния фильтра
    /// восстанавливается в finally, временные файлы удаляются.
    /// </summary>
    private static async Task<string?> CheckSubtitlePreviewAsync(
        IScriptRegistry registry,
        ISettingsManager settingsManager)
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

        // Снимок настроек группы, которые модель представления пишет сама:
        // strip_formatting/strip_caps (тумблеры чистки) и text_patterns (паттерны).
        bool originalStripFormatting = settingsManager.GetSetting(settingsGroup, "strip_formatting", true);
        bool originalStripCaps = settingsManager.GetSetting(settingsGroup, "strip_caps", false);
        List<Dictionary<string, object>> originalPatterns =
            settingsManager.GetSetting<List<Dictionary<string, object>>?>(settingsGroup, "text_patterns", null)
            ?? new List<Dictionary<string, object>>();

        // Снимок состояния фильтра скрипта в памяти: исключения актёров/стилей/эффектов,
        // флаги чистки и паттерны; шаг обязан вернуть их как было.
        bool originalFilterStripFormatting = filterState.StripFormatting;
        bool originalFilterStripCaps = filterState.StripCaps;
        List<string> originalExcludedActors = filterState.ExcludedActors.ToList();
        List<string> originalExcludedStyles = filterState.ExcludedStyles.ToList();
        List<string> originalExcludedEffects = filterState.ExcludedEffects.ToList();
        List<Dictionary<string, object>> originalFilterPatterns = filterState.TextPatterns
            .Select(pattern => new Dictionary<string, object>(pattern, StringComparer.Ordinal))
            .ToList();

        string srtPath = BuildTempFilePath("subtitle-preview-srt", 1, ".srt");
        string assPath = BuildTempFilePath("subtitle-preview-ass", 2, ".ass");

        string? error = null;
        SubtitlePreviewWindow? previewWindow = null;
        bool previewWindowClosed = false;
        try
        {
            File.WriteAllText(srtPath, SubtitlePreviewSrtContent, new UTF8Encoding(false));
            File.WriteAllText(assPath, SubtitlePreviewAssContent, new UTF8Encoding(false));

            // Синхронизация FilterState с настройками — тот же путь, что в
            // WorkPanel.PreviewButton_Click перед созданием модели представления.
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

            var viewModel = SubtitlePreviewWindow.CreateViewModelForSelfTest(
                filterState,
                settingsGroup,
                settingsManager,
                PageContext.CreateAssParser(),
                PageContext.LogService);
            await viewModel.LoadDataAsync(new[] { srtPath, assPath });

            previewWindow = new SubtitlePreviewWindow(viewModel, PageContext.CreateAssParser(), settingsManager, PageContext.LogService);
            previewWindow.Closed += (_, _) => previewWindowClosed = true;
            previewWindow.Activate();

            SubtitlePreviewPage? page = null;
            bool pageReady = await WaitUntilAsync(
                () =>
                {
                    page = previewWindow.Content as SubtitlePreviewPage
                        ?? FindDescendant<SubtitlePreviewPage>(previewWindow.Content);
                    return page is not null && page.IsLoaded;
                },
                NavigationTimeout);
            if (!pageReady || page is null)
            {
                error = "страница предпросмотра субтитров не появилась в окне за отведённое время";
            }
            else
            {
                error = await CheckSubtitlePreviewPageAsync(
                    page,
                    viewModel,
                    settingsManager,
                    settingsGroup,
                    originalPatterns.Count);
            }

            if (error is null && page is not null)
            {
                error = await CloseSubtitlePreviewByDoneAsync(page, () => previewWindowClosed);
            }
        }
        finally
        {
            string? closeError = null;
            if (previewWindow is not null && !previewWindowClosed)
            {
                previewWindow.Close();
                bool closed = await WaitUntilAsync(() => previewWindowClosed, SettingsFieldTimeout);
                if (!closed)
                {
                    closeError = "окно предпросмотра субтитров не закрылось принудительно в finally";
                }
            }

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

            DeleteTempFiles(new[] { srtPath, assPath });

            error = CombineSubtitlePreviewErrors(error, closeError);
            error = CombineSubtitlePreviewErrors(error, restoreError);
        }

        return error;
    }

    /// <summary>
    /// Проходит сценарий окна по элементам управления: загрузка и статистика,
    /// разделы меню, чекбоксы фильтров, кнопки «Выбрать все»/«Снять все», поиск,
    /// паттерны. Останавливается на первой ошибке.
    /// </summary>
    private static async Task<string?> CheckSubtitlePreviewPageAsync(
        SubtitlePreviewPage page,
        SubtitlePreviewViewModel viewModel,
        ISettingsManager settingsManager,
        string settingsGroup,
        int originalSettingsPatternCount)
    {
        if (viewModel.SubtitleLines.Count != SubtitlePreviewExpectedLines)
        {
            return $"после загрузки ожидалось реплик {SubtitlePreviewExpectedLines}, " +
                $"фактически {viewModel.SubtitleLines.Count}";
        }

        string expectedStats = ExpectedSubtitlePreviewStats(viewModel);
        bool loaded = await WaitUntilAsync(
            () => page.PreviewItemsCountForSelfTest == viewModel.FilteredLines.Count
                && page.PreviewItemsCountForSelfTest > 0
                && string.Equals(page.StatsTextForSelfTest, expectedStats, StringComparison.Ordinal),
            NavigationTimeout);
        if (!loaded)
        {
            return "после загрузки список предпросмотра и статистика не совпали с загруженными репликами: " +
                $"элементов списка {page.PreviewItemsCountForSelfTest}, " +
                $"строк после фильтрации {viewModel.FilteredLines.Count}, " +
                $"статистика «{page.StatsTextForSelfTest}», ожидалось «{expectedStats}»";
        }

        if (!page.StatsTextForSelfTest.Contains($"Всего реплик: {SubtitlePreviewExpectedLines} |", StringComparison.Ordinal))
        {
            return $"статистика после загрузки не содержит итог по {SubtitlePreviewExpectedLines} репликам: " +
                $"«{page.StatsTextForSelfTest}»";
        }

        string? error = await CheckSubtitlePreviewSectionsAsync(page);
        if (error is not null)
        {
            return error;
        }

        // Детальный экран «Все файлы»: поиск и список реплик живут в нём.
        page.OpenAllFilesDetailForSelfTest();
        bool detailVisible = await WaitUntilAsync(() => page.DetailVisibleForSelfTest, SettingsFieldTimeout);
        if (!detailVisible)
        {
            return "детальный экран со списком реплик не стал видимым после открытия карточки «Все файлы»";
        }

        foreach ((string category, string itemName) in new[]
        {
            ("actors", "Актёр Бета"),
            ("styles", "Второстепенный"),
            ("effects", "Karaoke")
        })
        {
            error = await CheckSubtitlePreviewFilterToggleAsync(page, viewModel, category, itemName);
            if (error is not null)
            {
                return error;
            }
        }

        foreach (string category in new[] { "actors", "styles", "effects" })
        {
            error = await CheckSubtitlePreviewBatchFiltersAsync(page, viewModel, category);
            if (error is not null)
            {
                return error;
            }
        }

        error = await CheckSubtitlePreviewSearchAsync(page, viewModel);
        if (error is not null)
        {
            return error;
        }

        return await CheckSubtitlePreviewPatternsAsync(
            page,
            viewModel,
            settingsManager,
            settingsGroup,
            originalSettingsPatternCount);
    }

    /// <summary>
    /// Переключает разделы бокового меню окна предпросмотра и сверяет
    /// видимость соответствующих панелей: видна только выбранная.
    /// </summary>
    private static async Task<string?> CheckSubtitlePreviewSectionsAsync(SubtitlePreviewPage page)
    {
        string[] tags = { "preview", "actors", "styles", "effects", "patterns" };
        foreach (string selectedTag in new[] { "preview", "actors", "styles", "effects", "patterns", "preview" })
        {
            if (!page.SelectSectionForSelfTest(selectedTag))
            {
                return $"пункт меню «{selectedTag}» не найден в NavigationView окна предпросмотра";
            }

            bool visible = await WaitUntilAsync(
                () => tags.All(tag => page.SectionVisibleForSelfTest(tag) == string.Equals(tag, selectedTag, StringComparison.Ordinal)),
                SettingsFieldTimeout);
            if (!visible)
            {
                string actual = string.Join(
                    ", ",
                    tags.Select(tag => $"{tag}={(page.SectionVisibleForSelfTest(tag) ? "видим" : "скрыт")}"));
                return $"раздел «{selectedTag}»: ожидалась видимой только его панель, фактически {actual}";
            }
        }

        return null;
    }

    /// <summary>
    /// Щёлкает один чекбокс фильтра категории и проверяет изменение состояния
    /// модели и статистики, затем возвращает чекбокс и сверяет восстановление.
    /// </summary>
    private static async Task<string?> CheckSubtitlePreviewFilterToggleAsync(
        SubtitlePreviewPage page,
        SubtitlePreviewViewModel viewModel,
        string category,
        string itemName)
    {
        if (!page.SelectSectionForSelfTest(category))
        {
            return $"пункт меню «{category}» не найден в NavigationView окна предпросмотра";
        }

        IReadOnlyList<FilterItemViewModel> items = GetSubtitlePreviewFilterItems(viewModel, category);
        FilterItemViewModel? item = items.FirstOrDefault(candidate =>
            string.Equals(candidate.Name, itemName, StringComparison.OrdinalIgnoreCase));
        if (item is null)
        {
            return $"в разделе «{category}» нет фильтра «{itemName}»; " +
                $"фактически: {string.Join(", ", items.Select(candidate => candidate.Name))}";
        }

        bool boxesReady = await WaitUntilAsync(
            () => page.SectionVisibleForSelfTest(category)
                && page.FilterCheckBoxCountForSelfTest(category) == items.Count
                && page.FilterCheckBoxStateForSelfTest(category, item.Name) is not null,
            SettingsFieldTimeout);
        if (!boxesReady)
        {
            return $"чекбоксы фильтров раздела «{category}» не построились: элементов {items.Count}, " +
                $"чекбоксов {page.FilterCheckBoxCountForSelfTest(category)}";
        }

        if (page.FilterCheckBoxStateForSelfTest(category, item.Name) != true || !item.IsChecked)
        {
            return $"фильтр «{category}/{item.Name}» до проверки не отмечен: " +
                $"чекбокс {page.FilterCheckBoxStateForSelfTest(category, item.Name)}, модель {item.IsChecked}";
        }

        int activeBefore = viewModel.SubtitleLines.Count(line => line.IsChecked);
        string statsBefore = page.StatsTextForSelfTest;
        int expectedExcluded = viewModel.SubtitleLines.Count(line =>
            IsSubtitlePreviewLineOfFilter(line, category, item.Name) && line.IsChecked);
        if (expectedExcluded <= 0)
        {
            return $"фильтр «{category}/{item.Name}»: ни одна активная реплика не подпадает под фильтр";
        }

        if (!page.ToggleFilterCheckBoxForSelfTest(category, item.Name))
        {
            return $"не удалось переключить чекбокс фильтра «{category}/{item.Name}»";
        }

        bool uncheckedOk = await WaitUntilAsync(
            () => !item.IsChecked
                && page.FilterCheckBoxStateForSelfTest(category, item.Name) == false
                && viewModel.SubtitleLines.All(line =>
                    !IsSubtitlePreviewLineOfFilter(line, category, item.Name) || !line.IsChecked)
                && viewModel.SubtitleLines.Count(line => line.IsChecked) == activeBefore - expectedExcluded
                && string.Equals(page.StatsTextForSelfTest, ExpectedSubtitlePreviewStats(viewModel), StringComparison.Ordinal),
            SettingsFieldTimeout);
        if (!uncheckedOk)
        {
            return $"фильтр «{category}/{item.Name}» после снятия: ожидалось активно реплик " +
                $"{activeBefore - expectedExcluded}; фактически {viewModel.SubtitleLines.Count(line => line.IsChecked)}, " +
                $"чекбокс {page.FilterCheckBoxStateForSelfTest(category, item.Name)}, модель {item.IsChecked}, " +
                $"статистика «{page.StatsTextForSelfTest}»";
        }

        string statsAfter = page.StatsTextForSelfTest;
        if (string.Equals(statsAfter, statsBefore, StringComparison.Ordinal))
        {
            return $"фильтр «{category}/{item.Name}» не изменил статистику: «{statsAfter}»";
        }

        if (!page.ToggleFilterCheckBoxForSelfTest(category, item.Name))
        {
            return $"не удалось вернуть чекбокс фильтра «{category}/{item.Name}»";
        }

        bool checkedBack = await WaitUntilAsync(
            () => item.IsChecked
                && page.FilterCheckBoxStateForSelfTest(category, item.Name) == true
                && viewModel.SubtitleLines.Count(line => line.IsChecked) == activeBefore
                && string.Equals(page.StatsTextForSelfTest, statsBefore, StringComparison.Ordinal),
            SettingsFieldTimeout);
        if (!checkedBack)
        {
            return $"фильтр «{category}/{item.Name}» после возврата чекбокса: ожидалось активно реплик " +
                $"{activeBefore} и статистика «{statsBefore}»; фактически активно " +
                $"{viewModel.SubtitleLines.Count(line => line.IsChecked)}, чекбокс " +
                $"{page.FilterCheckBoxStateForSelfTest(category, item.Name)}, статистика «{page.StatsTextForSelfTest}»";
        }

        return null;
    }

    /// <summary>
    /// Нажимает кнопки «Снять все» и «Выбрать все» категории фильтров через
    /// ButtonAutomationPeer и сверяет чекбоксы всех элементов, модель и статистику.
    /// </summary>
    private static async Task<string?> CheckSubtitlePreviewBatchFiltersAsync(
        SubtitlePreviewPage page,
        SubtitlePreviewViewModel viewModel,
        string category)
    {
        if (!page.SelectSectionForSelfTest(category))
        {
            return $"пункт меню «{category}» не найден в NavigationView окна предпросмотра";
        }

        IReadOnlyList<FilterItemViewModel> items = GetSubtitlePreviewFilterItems(viewModel, category);
        if (items.Count == 0)
        {
            return $"раздел фильтров «{category}» пуст";
        }

        bool ready = await WaitUntilAsync(
            () => page.SectionVisibleForSelfTest(category)
                && page.FilterCheckBoxCountForSelfTest(category) == items.Count
                && page.FilterBatchButtonForSelfTest(category, false) is not null
                && page.FilterBatchButtonForSelfTest(category, true) is not null,
            SettingsFieldTimeout);
        if (!ready)
        {
            return $"панель фильтров «{category}» не готова: элементов {items.Count}, " +
                $"чекбоксов {page.FilterCheckBoxCountForSelfTest(category)}";
        }

        int activeBefore = viewModel.SubtitleLines.Count(line => line.IsChecked);
        string statsBefore = page.StatsTextForSelfTest;
        int expectedAfterDeselect = viewModel.SubtitleLines.Count(line =>
            !items.Any(item => IsSubtitlePreviewLineOfFilter(line, category, item.Name)) && line.IsChecked);

        Button? deselectButton = page.FilterBatchButtonForSelfTest(category, false);
        if (deselectButton is null)
        {
            return $"кнопка «Снять все» раздела «{category}» не найдена";
        }

        new ButtonAutomationPeer(deselectButton).Invoke();
        bool deselected = await WaitUntilAsync(
            () => items.All(item => !item.IsChecked)
                && items.All(item => page.FilterCheckBoxStateForSelfTest(category, item.Name) == false)
                && viewModel.SubtitleLines.Count(line => line.IsChecked) == expectedAfterDeselect
                && string.Equals(page.StatsTextForSelfTest, ExpectedSubtitlePreviewStats(viewModel), StringComparison.Ordinal),
            SettingsFieldTimeout);
        if (!deselected)
        {
            return $"кнопка «Снять все» раздела «{category}»: ожидалось активно реплик {expectedAfterDeselect}; " +
                $"фактически {viewModel.SubtitleLines.Count(line => line.IsChecked)}, статистика " +
                $"«{page.StatsTextForSelfTest}», отметки: " +
                $"{string.Join(", ", items.Select(item => $"{item.Name}={(page.FilterCheckBoxStateForSelfTest(category, item.Name) == true ? "вкл" : "выкл")}"))}";
        }

        if (expectedAfterDeselect != activeBefore
            && string.Equals(page.StatsTextForSelfTest, statsBefore, StringComparison.Ordinal))
        {
            return $"кнопка «Снять все» раздела «{category}» не изменила статистику: «{statsBefore}»";
        }

        Button? selectButton = page.FilterBatchButtonForSelfTest(category, true);
        if (selectButton is null)
        {
            return $"кнопка «Выбрать все» раздела «{category}» не найдена";
        }

        new ButtonAutomationPeer(selectButton).Invoke();
        bool selected = await WaitUntilAsync(
            () => items.All(item => item.IsChecked)
                && items.All(item => page.FilterCheckBoxStateForSelfTest(category, item.Name) == true)
                && viewModel.SubtitleLines.Count(line => line.IsChecked) == activeBefore
                && string.Equals(page.StatsTextForSelfTest, statsBefore, StringComparison.Ordinal),
            SettingsFieldTimeout);
        if (!selected)
        {
            return $"кнопка «Выбрать все» раздела «{category}»: ожидалось активно реплик {activeBefore} и статистика " +
                $"«{statsBefore}»; фактически активно {viewModel.SubtitleLines.Count(line => line.IsChecked)}, " +
                $"статистика «{page.StatsTextForSelfTest}»";
        }

        return null;
    }

    /// <summary>
    /// Вводит в поле поиска слово одной реплики: число строк в PreviewListView
    /// уменьшается до ожидаемого совпадения; очистка поля возвращает исходное число.
    /// </summary>
    private static async Task<string?> CheckSubtitlePreviewSearchAsync(
        SubtitlePreviewPage page,
        SubtitlePreviewViewModel viewModel)
    {
        if (!page.SelectSectionForSelfTest("preview"))
        {
            return "пункт меню «preview» не найден в NavigationView окна предпросмотра";
        }

        bool previewVisible = await WaitUntilAsync(
            () => page.SectionVisibleForSelfTest("preview") && page.DetailVisibleForSelfTest,
            SettingsFieldTimeout);
        if (!previewVisible)
        {
            return "экран детального предпросмотра не видим перед проверкой поиска";
        }

        int initialFiltered = viewModel.FilteredLines.Count;
        if (initialFiltered == 0 || page.PreviewItemsCountForSelfTest != initialFiltered)
        {
            return $"список предпросмотра до поиска: ожидалось элементов {initialFiltered}, " +
                $"фактически {page.PreviewItemsCountForSelfTest}";
        }

        string query = SubtitlePreviewSearchQuery;
        int expectedMatches = viewModel.SubtitleLines.Count(line => SubtitlePreviewLineMatchesSearch(line, query));
        if (expectedMatches <= 0 || expectedMatches >= initialFiltered)
        {
            return $"поисковый запрос «{query}»: ожидалось частичное совпадение (1..{initialFiltered - 1}), " +
                $"фактически {expectedMatches}";
        }

        string initialStats = page.StatsTextForSelfTest;
        page.SetSearchTextForSelfTest(query);
        bool searched = await WaitUntilAsync(
            () => string.Equals(viewModel.SearchText, query, StringComparison.Ordinal)
                && string.Equals(page.SearchTextForSelfTest, query, StringComparison.Ordinal)
                && viewModel.FilteredLines.Count == expectedMatches
                && page.PreviewItemsCountForSelfTest == expectedMatches,
            SettingsFieldTimeout);
        if (!searched)
        {
            return $"поиск «{query}»: ожидалось строк {expectedMatches}; фактически SearchText " +
                $"«{viewModel.SearchText}», в модели {viewModel.FilteredLines.Count}, " +
                $"в списке {page.PreviewItemsCountForSelfTest}";
        }

        page.SetSearchTextForSelfTest(string.Empty);
        bool cleared = await WaitUntilAsync(
            () => string.IsNullOrEmpty(viewModel.SearchText)
                && string.IsNullOrEmpty(page.SearchTextForSelfTest)
                && viewModel.FilteredLines.Count == initialFiltered
                && page.PreviewItemsCountForSelfTest == initialFiltered
                && string.Equals(page.StatsTextForSelfTest, initialStats, StringComparison.Ordinal),
            SettingsFieldTimeout);
        if (!cleared)
        {
            return $"очистка поиска: ожидалось строк {initialFiltered} и статистика «{initialStats}»; " +
                $"фактически SearchText «{viewModel.SearchText}», в модели {viewModel.FilteredLines.Count}, " +
                $"в списке {page.PreviewItemsCountForSelfTest}, статистика «{page.StatsTextForSelfTest}»";
        }

        return null;
    }

    /// <summary>
    /// Проверяет вкладку паттернов: кнопкой «Добавить паттерн» добавляет правило,
    /// сверяет рост модели, списка и настроек, затем кнопкой удаления в строке
    /// возвращает список к исходному числу записей.
    /// </summary>
    private static async Task<string?> CheckSubtitlePreviewPatternsAsync(
        SubtitlePreviewPage page,
        SubtitlePreviewViewModel viewModel,
        ISettingsManager settingsManager,
        string settingsGroup,
        int originalSettingsPatternCount)
    {
        if (!page.SelectSectionForSelfTest("patterns"))
        {
            return "пункт меню «patterns» не найден в NavigationView окна предпросмотра";
        }

        bool ready = await WaitUntilAsync(
            () => page.SectionVisibleForSelfTest("patterns")
                && page.PatternsListCountForSelfTest == viewModel.Patterns.Count
                && page.FindButtonForSelfTest(SubtitlePreviewAddPatternButtonName) is not null,
            SettingsFieldTimeout);
        if (!ready)
        {
            return $"раздел паттернов не готов: в модели {viewModel.Patterns.Count}, " +
                $"в списке {page.PatternsListCountForSelfTest}";
        }

        int initialCount = viewModel.Patterns.Count;
        if (initialCount != originalSettingsPatternCount)
        {
            return $"паттерны из настроек загрузились не полностью: в настройках " +
                $"{originalSettingsPatternCount}, в модели {initialCount}";
        }

        Button? addButton = page.FindButtonForSelfTest(SubtitlePreviewAddPatternButtonName);
        if (addButton is null || !addButton.IsEnabled)
        {
            return "кнопка «Добавить паттерн» не найдена или недоступна";
        }

        new ButtonAutomationPeer(addButton).Invoke();
        bool added = await WaitUntilAsync(
            () => viewModel.Patterns.Count == initialCount + 1
                && page.PatternsListCountForSelfTest == initialCount + 1
                && GetSubtitlePreviewSettingsPatternCount(settingsManager, settingsGroup) == initialCount + 1,
            SettingsFieldTimeout);
        if (!added)
        {
            return $"после «Добавить паттерн» ожидалось записей {initialCount + 1}; фактически в модели " +
                $"{viewModel.Patterns.Count}, в списке {page.PatternsListCountForSelfTest}, " +
                $"в настройках {GetSubtitlePreviewSettingsPatternCount(settingsManager, settingsGroup)}";
        }

        PatternItemViewModel addedItem = viewModel.Patterns[^1];
        if (!string.IsNullOrEmpty(addedItem.Word) || !addedItem.Active || !addedItem.OnlyPart)
        {
            return "добавленный паттерн не совпал с ожидаемым пустым активным правилом: " +
                $"Word «{addedItem.Word}», Active {addedItem.Active}, OnlyPart {addedItem.OnlyPart}";
        }

        Button? deleteButton = null;
        bool deleteReady = await WaitUntilAsync(
            () =>
            {
                deleteButton = page.PatternDeleteButtonForSelfTest(initialCount);
                return deleteButton is not null;
            },
            SettingsFieldTimeout);
        if (!deleteReady || deleteButton is null)
        {
            return "кнопка удаления добавленного паттерна не появилась в списке";
        }

        new ButtonAutomationPeer(deleteButton).Invoke();
        bool deleted = await WaitUntilAsync(
            () => viewModel.Patterns.Count == initialCount
                && page.PatternsListCountForSelfTest == initialCount
                && GetSubtitlePreviewSettingsPatternCount(settingsManager, settingsGroup) == initialCount,
            SettingsFieldTimeout);
        if (!deleted)
        {
            return $"после удаления паттерна ожидалось записей {initialCount}; фактически в модели " +
                $"{viewModel.Patterns.Count}, в списке {page.PatternsListCountForSelfTest}, " +
                $"в настройках {GetSubtitlePreviewSettingsPatternCount(settingsManager, settingsGroup)}";
        }

        return null;
    }

    /// <summary>
    /// Нажимает кнопку «Готово» штатным путём автоматизации и ждёт события Closed
    /// окна предпросмотра; возвращает ошибку, если окно не закрылось.
    /// </summary>
    private static async Task<string?> CloseSubtitlePreviewByDoneAsync(
        SubtitlePreviewPage page,
        Func<bool> isClosed)
    {
        if (isClosed())
        {
            return "окно предпросмотра закрылось до нажатия «Готово»";
        }

        Button? doneButton = page.FindButtonForSelfTest(SubtitlePreviewDoneButtonName);
        if (doneButton is null)
        {
            return "кнопка «Готово» не найдена в окне предпросмотра";
        }

        if (!doneButton.IsEnabled)
        {
            return "кнопка «Готово» недоступна";
        }

        new ButtonAutomationPeer(doneButton).Invoke();
        bool closed = await WaitUntilAsync(isClosed, SettingsFieldTimeout);
        if (!closed)
        {
            return "окно предпросмотра не закрылось после нажатия «Готово»";
        }

        return null;
    }

    /// <summary>
    /// Сверяет восстановление настроек группы субтитров после шага с исходным
    /// снимком: флаги чистки и список паттернов.
    /// </summary>
    private static string? CheckSubtitlePreviewSettingsRestored(
        ISettingsManager settingsManager,
        string settingsGroup,
        bool expectedStripFormatting,
        bool expectedStripCaps,
        List<Dictionary<string, object>> expectedPatterns,
        PersistenceResult saveResult)
    {
        if (saveResult.IsFailure)
        {
            return "восстановленный снимок настроек группы субтитров не записан на диск";
        }

        bool restoredStripFormatting = settingsManager.GetSetting(settingsGroup, "strip_formatting", true);
        bool restoredStripCaps = settingsManager.GetSetting(settingsGroup, "strip_caps", false);
        List<Dictionary<string, object>>? restoredPatterns =
            settingsManager.GetSetting<List<Dictionary<string, object>>?>(settingsGroup, "text_patterns", null);
        if (restoredStripFormatting != expectedStripFormatting
            || restoredStripCaps != expectedStripCaps
            || !string.Equals(
                CanonicalSettingsValue(restoredPatterns),
                CanonicalSettingsValue(expectedPatterns),
                StringComparison.Ordinal))
        {
            return "настройки группы субтитров после шага не совпали с исходным снимком: " +
                $"strip_formatting {restoredStripFormatting} (ожидалось {expectedStripFormatting}), " +
                $"strip_caps {restoredStripCaps} (ожидалось {expectedStripCaps}), " +
                $"text_patterns «{CanonicalSettingsValue(restoredPatterns)}» " +
                $"(ожидалось «{CanonicalSettingsValue(expectedPatterns)}»)";
        }

        return null;
    }

    private static string ExpectedSubtitlePreviewStats(SubtitlePreviewViewModel viewModel)
    {
        int total = viewModel.SubtitleLines.Count;
        int active = viewModel.SubtitleLines.Count(line => line.IsChecked);
        int deleted = total - active;
        return $"Всего реплик: {total} | Активных: {active} | Исключено: {deleted}";
    }

    private static IReadOnlyList<FilterItemViewModel> GetSubtitlePreviewFilterItems(
        SubtitlePreviewViewModel viewModel,
        string category) => category switch
    {
        "actors" => viewModel.Actors,
        "styles" => viewModel.Styles,
        "effects" => viewModel.Effects,
        _ => Array.Empty<FilterItemViewModel>()
    };

    private static bool IsSubtitlePreviewLineOfFilter(SubtitlePreviewLine line, string category, string name)
    {
        string value = category switch
        {
            "actors" => line.Actor,
            "styles" => line.Style,
            "effects" => line.Effect,
            _ => string.Empty
        };
        return string.Equals(value, name, StringComparison.OrdinalIgnoreCase);
    }

    private static bool SubtitlePreviewLineMatchesSearch(SubtitlePreviewLine line, string query)
        => line.OriginalText.Contains(query, StringComparison.OrdinalIgnoreCase)
            || line.FileName.Contains(query, StringComparison.OrdinalIgnoreCase)
            || line.Actor.Contains(query, StringComparison.OrdinalIgnoreCase)
            || line.Style.Contains(query, StringComparison.OrdinalIgnoreCase);

    private static int GetSubtitlePreviewSettingsPatternCount(ISettingsManager settingsManager, string settingsGroup)
        => settingsManager.GetSetting<List<Dictionary<string, object>>?>(settingsGroup, "text_patterns", null)?.Count ?? 0;

    private static string? CombineSubtitlePreviewErrors(string? first, string? second)
    {
        if (second is null)
        {
            return first;
        }

        return first is null ? second : $"{first}; {second}";
    }
}
