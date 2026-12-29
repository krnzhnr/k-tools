// -*- coding: utf-8 -*-
using System.ComponentModel;

using KTools_App.Infrastructure;
using KTools_App.ViewModels;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;

using Windows.UI;
using Windows.UI.Text;

namespace KTools_App.UI.Pages;

/// <summary>
/// Страница предпросмотра субтитров и управления фильтрами.
/// </summary>
public sealed partial class SubtitlePreviewPage : Page
{
    // Глиф кнопки удаления паттерна из шаблона XAML (Content="&#xE74D;").
    private const string PatternDeleteGlyph = "\uE74D";

    // Курсор «рука»: InputSystemCursor живёт всё время работы страницы,
    // поэтому создаётся один раз, а не на каждое наведение указателя.
    private static readonly Microsoft.UI.Input.InputSystemCursor HandCursor =
        Microsoft.UI.Input.InputSystemCursor.Create(Microsoft.UI.Input.InputSystemCursorShape.Hand);

    private readonly IAssParser _assParser;
    /// <summary>
    /// Предоставляет доступ к элементу заголовка окна для интеграции с TitleBar.
    /// </summary>
    public TitleBar TitleBarElement => AppTitleBar;

    /// <summary>
    /// Ссылка на родительское окно.
    /// </summary>
    public Window? OwnerWindow { get; set; }

    /// <summary>
    /// Модель представления для управления данными предпросмотра.
    /// </summary>
    public SubtitlePreviewViewModel ViewModel { get; }

    /// <summary>
    /// Инициализирует новый экземпляр класса SubtitlePreviewPage.
    /// </summary>
    /// <param name="viewModel">Модель представления предпросмотра.</param>
    /// <param name="assParser">Парсер ASS-субтитров.</param>
    public SubtitlePreviewPage(SubtitlePreviewViewModel viewModel, IAssParser assParser)
    {
        _assParser = assParser ?? throw new ArgumentNullException(nameof(assParser));
        ViewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        InitializeComponent();



        // Слушаем изменения коллекции строк для обновления статистики
        ViewModel.PropertyChanged += OnViewModelPropertyChanged;

        // По умолчанию выбираем раздел «Предпросмотр» в боковом меню
        MainNavigation.SelectedItem = PreviewNavigationItem;

        UpdateStatsText();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        _cachedPatterns = null;
        if (e.PropertyName == nameof(SubtitlePreviewViewModel.SearchText) ||
            e.PropertyName == nameof(SubtitlePreviewViewModel.SubtitleLines) ||
            e.PropertyName == nameof(SubtitlePreviewViewModel.SelectedFilePath))
        {
            UpdateStatsText();
        }
    }

    /// <summary>
    /// Переключает видимость контентных панелей в зависимости от выбранного пункта бокового меню.
    /// </summary>
    private void MainNavigation_SelectionChanged(
        NavigationView sender,
        NavigationViewSelectionChangedEventArgs args)
    {
        if (args.SelectedItemContainer is NavigationViewItem item)
        {
            string tag = item.Tag?.ToString() ?? string.Empty;

            if (tag == "preview")
            {
                PreviewGrid.Visibility = Visibility.Visible;
                ActorsGrid.Visibility = Visibility.Collapsed;
                StylesGrid.Visibility = Visibility.Collapsed;
                EffectsGrid.Visibility = Visibility.Collapsed;
                PatternsGrid.Visibility = Visibility.Collapsed;

                UpdateStatsText();
            }
            else
            {
                PreviewGrid.Visibility = Visibility.Collapsed;
                ActorsGrid.Visibility = tag == "actors" ? Visibility.Visible : Visibility.Collapsed;
                StylesGrid.Visibility = tag == "styles" ? Visibility.Visible : Visibility.Collapsed;
                EffectsGrid.Visibility = tag == "effects" ? Visibility.Visible : Visibility.Collapsed;
                PatternsGrid.Visibility = tag == "patterns" ? Visibility.Visible : Visibility.Collapsed;
            }
        }
    }

    /// <summary>
    /// Обработчик клика по карточке «Все файлы» для перехода к общему списку строк.
    /// </summary>
    private void AllFilesCard_Click(object sender, RoutedEventArgs e)
    {
        DetailTitleTextBlock.Text = "Все файлы (весь сезон)";
        ViewModel.OpenFileDetail(null);
        UpdateStatsText();
    }

    /// <summary>
    /// Обработчик клика по карточке конкретного файла субтитров.
    /// </summary>
    private void FileCard_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement element && element.DataContext is SubtitleFileCardItem fileCard)
        {
            DetailTitleTextBlock.Text = fileCard.FileName;
            ViewModel.OpenFileDetail(fileCard.FilePath);
            UpdateStatsText();
        }
    }

    /// <summary>
    /// Обработчик кнопки возврата к списку карточек файлов.
    /// </summary>
    private void BackToFilesButton_Click(object sender, RoutedEventArgs e)
    {
        ViewModel.BackToFilesHub();
    }

    /// <summary>
    /// Выделить все чекбоксы в выбранной категории фильтров.
    /// </summary>
    private void SelectAllFilters_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button button && button.Tag is string tag)
        {
            ViewModel.SetFiltersCheckedState(tag, true);
        }
    }

    /// <summary>
    /// Снять выделение со всех чекбоксов в выбранной категории фильтров.
    /// </summary>
    private void DeselectAllFilters_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button button && button.Tag is string tag)
        {
            ViewModel.SetFiltersCheckedState(tag, false);
        }
    }

    /// <summary>
    /// Обработчик клика по чекбоксу фильтра (актеры, стили, эффекты).
    /// </summary>
    private void FilterCheckBox_Click(object sender, RoutedEventArgs e)
    {
        if (sender is CheckBox checkBox && checkBox.DataContext is FilterItemViewModel item)
        {
            item.IsChecked = checkBox.IsChecked ?? false;
        }
    }

    /// <summary>
    /// Обработчик клика по чекбоксу конкретной строки субтитров.
    /// </summary>
    private void SubtitleCheckBox_Click(object sender, RoutedEventArgs e)
    {
        if (sender is CheckBox checkBox && checkBox.DataContext is SubtitlePreviewLine line)
        {
            line.IsChecked = checkBox.IsChecked ?? false;
        }
    }


    /// <summary>
    /// Обновить текст статистики сверху с учетом выбранного файла.
    /// </summary>
    private void UpdateStatsText()
    {
        var lines = ViewModel.SubtitleLines.AsEnumerable();
        if (!string.IsNullOrEmpty(ViewModel.SelectedFilePath))
        {
            lines = lines.Where(l => l.FilePath.Equals(ViewModel.SelectedFilePath, StringComparison.OrdinalIgnoreCase));
        }

        var linesList = lines.ToList();
        int total = linesList.Count;
        int active = linesList.Count(l => l.IsChecked);
        int deleted = total - active;
        int filtered = ViewModel.FilteredLines.Count;

        if (string.IsNullOrEmpty(ViewModel.SearchText))
        {
            StatsTextBlock.Text = $"Всего реплик: {total} | Активных: {active} | Исключено: {deleted}";
        }
        else
        {
            StatsTextBlock.Text = $"Найдено по поиску: {filtered} из {total} | Активных: {active} | Исключено: {deleted}";
        }
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<TextBlock, PropertyChangedEventHandler> _handlers = new();
    private readonly SolidColorBrush _purpleBrush = new(Color.FromArgb(255, 146, 84, 222));
    private readonly SolidColorBrush _redBrush = new(Color.FromArgb(255, 232, 17, 35));

    /// <summary>
    /// Обработчик изменения контекста данных для текстового блока субтитра.
    /// Выполняет динамическую подсветку и зачеркивание тегов и CAPS-реплик.
    /// </summary>
    private void SubtitleTextBlock_DataContextChanged(FrameworkElement sender, DataContextChangedEventArgs args)
    {
        if (sender is not TextBlock textBlock) return;

        // Отписываемся от старой строки, если она была привязана
        if (_handlers.TryRemove(textBlock, out var oldHandler) && textBlock.Tag is SubtitlePreviewLine oldLine)
        {
            oldLine.PropertyChanged -= oldHandler;
        }

        if (args.NewValue is SubtitlePreviewLine line)
        {
            textBlock.Tag = line;
            PropertyChangedEventHandler newHandler = (s, e) =>
            {
                textBlock.DispatcherQueue.TryEnqueue(() => RenderSubtitleText(textBlock, line));
            };
            line.PropertyChanged += newHandler;
            _handlers[textBlock] = newHandler;

            RenderSubtitleText(textBlock, line);
        }
        else
        {
            textBlock.Tag = null;
            textBlock.Inlines.Clear();
        }
    }

    /// <summary>
    /// Отрисовывает текст субтитра с подсветкой тегов форматирования и CAPS-реплик.
    /// </summary>
    private void ApplyStandardStyles(Run run, bool isTag, bool shouldStripCaps, Brush primaryBrush)
    {
        if (isTag)
        {
            if (shouldStripCaps)
            {
                run.Foreground = _redBrush;
                run.TextDecorations = TextDecorations.Strikethrough;
            }
            else if (ViewModel.StripFormatting)
            {
                run.Foreground = _redBrush;
                run.TextDecorations = TextDecorations.Strikethrough;
            }
            else
            {
                run.Foreground = _purpleBrush;
            }
        }
        else
        {
            if (shouldStripCaps)
            {
                run.Foreground = _redBrush;
                run.TextDecorations = TextDecorations.Strikethrough;
            }
            else
            {
                run.Foreground = primaryBrush;
            }
        }
    }

    private void RenderPart(TextBlock textBlock, string part, int startOriginalIndex, bool[] isDeletedByRegex, bool isTag, bool isTransfer, bool shouldStripCaps, Brush primaryBrush)
    {
        int i = 0;
        while (i < part.Length)
        {
            bool isDeleted = isDeletedByRegex[startOriginalIndex + i];
            int runStart = i;
            while (i < part.Length && isDeletedByRegex[startOriginalIndex + i] == isDeleted)
            {
                i++;
            }

            string runText = part.Substring(runStart, i - runStart);
            var run = new Run { Text = runText };
            if (isDeleted)
            {
                run.Foreground = _redBrush;
                run.TextDecorations = TextDecorations.Strikethrough;
            }
            else
            {
                if (isTransfer)
                {
                    if (ViewModel.StripFormatting)
                    {
                        run.Foreground = _redBrush;
                        run.TextDecorations = TextDecorations.Strikethrough;
                    }
                    else
                    {
                        run.Foreground = _purpleBrush;
                    }
                }
                else
                {
                    ApplyStandardStyles(run, isTag, shouldStripCaps, primaryBrush);
                }
            }
            textBlock.Inlines.Add(run);
        }
    }

    private static readonly System.Text.RegularExpressions.Regex LineBreakRegex =
        new(@"(\\N|\\n)", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);
    private static readonly System.Text.RegularExpressions.Regex TagRegex =
        new(@"(\{[^}]*\}|</?[a-z][a-z0-9]*(?:\s+[^>]*?)?>)", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

    private List<(System.Text.RegularExpressions.Regex Regex, bool OnlyPart)>? _cachedPatterns;

    private List<(System.Text.RegularExpressions.Regex Regex, bool OnlyPart)> GetActivePatterns()
    {
        if (_cachedPatterns != null) return _cachedPatterns;

        var list = new List<(System.Text.RegularExpressions.Regex Regex, bool OnlyPart)>();
        if (ViewModel.TextPatterns != null)
        {
            foreach (var patternDict in ViewModel.TextPatterns)
            {
                if (patternDict.TryGetValue("active", out var act) && SafeGetBool(patternDict, "active") &&
                    patternDict.TryGetValue("only_part", out var op) && SafeGetBool(patternDict, "only_part") &&
                    patternDict.TryGetValue("word", out var p) && p?.ToString() is string pattern && !string.IsNullOrEmpty(pattern))
                {
                    try
                    {
                        var regex = new System.Text.RegularExpressions.Regex(pattern, System.Text.RegularExpressions.RegexOptions.Compiled);
                        list.Add((regex, true));
                    }
                    catch
                    {
                        // Игнорируем некорректные regex
                    }
                }
            }
        }
        _cachedPatterns = list;
        return list;
    }

    /// <summary>
    /// Отрисовывает текст субтитра с подсветкой тегов форматирования, CAPS-реплик и частей, удаляемых регулярными выражениями.
    /// </summary>
    private void RenderSubtitleText(TextBlock textBlock, SubtitlePreviewLine line)
    {
        textBlock.Inlines.Clear();

        string text = line.OriginalText;
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        var primaryBrush = (Brush)Application.Current.Resources["TextFillColorPrimaryBrush"];

        // Если строка удалена целиком (ручным чекбоксом или общим фильтром)
        if (line.IsTextStrikethrough)
        {
            var run = new Run { Text = text };
            textBlock.TextDecorations = TextDecorations.Strikethrough;
            textBlock.Foreground = _redBrush;
            textBlock.Inlines.Add(run);
            return;
        }

        textBlock.TextDecorations = TextDecorations.None;
        textBlock.Foreground = primaryBrush;

        // Построение карты удаления символов по регулярным выражениям
        bool[] isDeletedByRegex = new bool[text.Length];
        var nonDeletedChars = new List<(char Char, int OriginalIndex)>();
        for (int i = 0; i < text.Length; i++)
        {
            nonDeletedChars.Add((text[i], i));
        }

        var activePatterns = GetActivePatterns();
        foreach (var (regex, _) in activePatterns)
        {
            try
            {
                string activeString = new string(nonDeletedChars.Select(x => x.Char).ToArray());
                var matches = regex.Matches(activeString);
                var indicesToRemove = new HashSet<int>();
                foreach (System.Text.RegularExpressions.Match match in matches)
                {
                    for (int m = 0; m < match.Length; m++)
                    {
                        indicesToRemove.Add(match.Index + m);
                    }
                }

                foreach (int idx in indicesToRemove)
                {
                    int originalIndex = nonDeletedChars[idx].OriginalIndex;
                    isDeletedByRegex[originalIndex] = true;
                }

                nonDeletedChars = nonDeletedChars.Where((x, idx) => !indicesToRemove.Contains(idx)).ToList();
            }
            catch
            {
                // Игнорируем некорректные regex
            }
        }

        // Разделяем строку по переносам \N и \n с сохранением разделителей
        string[] lineParts = LineBreakRegex.Split(text);
        int currentOriginalIndex = 0;

        for (int i = 0; i < lineParts.Length; i++)
        {
            string part = lineParts[i];
            if (string.IsNullOrEmpty(part)) continue;

            if (i % 2 == 1)
            {
                // Это перенос строки (\N или \n)
                RenderPart(textBlock, part, currentOriginalIndex, isDeletedByRegex, false, true, false, primaryBrush);
                currentOriginalIndex += part.Length;
            }
            else
            {
                // Проверяем, является ли часть строки полным CAPS LOCK
                bool isCaps = _assParser.IsFullCaps(part);
                bool shouldStripCaps = isCaps && ViewModel.StripCaps;

                // Разделяем на теги форматирования и обычный текст
                string[] subParts = TagRegex.Split(part);

                for (int j = 0; j < subParts.Length; j++)
                {
                    string subPart = subParts[j];
                    if (string.IsNullOrEmpty(subPart)) continue;

                    RenderPart(textBlock, subPart, currentOriginalIndex, isDeletedByRegex, j % 2 == 1, false, shouldStripCaps, primaryBrush);
                    currentOriginalIndex += subPart.Length;
                }
            }
        }
    }

    /// <summary>
    /// Обработчик клика по кнопке "Готово". Закрывает окно предпросмотра.
    /// </summary>
    private void DoneButton_Click(object sender, RoutedEventArgs e)
    {
        OwnerWindow?.Close();
    }

    private void AddPatternButton_Click(object sender, RoutedEventArgs e)
    {
        var vm = new PatternItemViewModel(string.Empty, true, true);
        ViewModel.Patterns.Add(vm);
    }

    private void DeletePatternButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button button && button.DataContext is PatternItemViewModel item)
        {
            ViewModel.Patterns.Remove(item);
        }
    }

    private static bool SafeGetBool(System.Collections.Generic.Dictionary<string, object> dict, string key)
    {
        if (!dict.TryGetValue(key, out var val)) return false;
        return SafeGetBool(val);
    }

    private static bool SafeGetBool(object? val)
    {
        if (val == null) return false;
        if (val is bool b) return b;
        if (val is System.Text.Json.JsonElement elem)
        {
            if (elem.ValueKind == System.Text.Json.JsonValueKind.True) return true;
            if (elem.ValueKind == System.Text.Json.JsonValueKind.False) return false;
            if (elem.ValueKind == System.Text.Json.JsonValueKind.String)
            {
                return bool.TryParse(elem.GetString(), out var parsed) && parsed;
            }
        }
        return false;
    }

    private void DragIcon_PointerEntered(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (sender is UIElement element)
        {
            typeof(UIElement).GetProperty("ProtectedCursor", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public)
                ?.SetValue(element, HandCursor);
        }
    }

    /// <summary>
    /// Смоук-хук (шаг subtitle-preview): выбирает пункт бокового меню по тегу
    /// так же, как пользователь, — присваиванием SelectedItem у NavigationView.
    /// </summary>
    /// <param name="tag">Тег пункта меню (preview, actors, styles, effects, patterns).</param>
    /// <returns>Признак того, что пункт с таким тегом найден и выбран.</returns>
    internal bool SelectSectionForSelfTest(string tag)
    {
        NavigationViewItem? item = MainNavigation.MenuItems
            .OfType<NavigationViewItem>()
            .FirstOrDefault(candidate => string.Equals(candidate.Tag?.ToString(), tag, StringComparison.Ordinal));
        if (item is null)
        {
            return false;
        }

        MainNavigation.SelectedItem = item;
        return true;
    }

    /// <summary>
    /// Смоук-хук (шаг subtitle-preview): видимость контентной панели раздела.
    /// </summary>
    /// <param name="tag">Тег раздела (preview, actors, styles, effects, patterns).</param>
    /// <returns>Признак того, что соответствующая панель видима (Visibility.Visible).</returns>
    internal bool SectionVisibleForSelfTest(string tag)
    {
        Grid? grid = tag switch
        {
            "preview" => PreviewGrid,
            "actors" => ActorsGrid,
            "styles" => StylesGrid,
            "effects" => EffectsGrid,
            "patterns" => PatternsGrid,
            _ => null
        };
        return grid is not null && grid.Visibility == Visibility.Visible;
    }

    /// <summary>
    /// Смоук-хук (шаг subtitle-preview): видимость детального экрана со списком строк.
    /// </summary>
    internal bool DetailVisibleForSelfTest => LinesDetailGrid.Visibility == Visibility.Visible;

    /// <summary>
    /// Смоук-хук (шаг subtitle-preview): открывает детальный экран «Все файлы»
    /// тем же обработчиком карточки, что и клик пользователя по SettingsCard.
    /// </summary>
    internal void OpenAllFilesDetailForSelfTest()
        => AllFilesCard_Click(AllFilesCard, new RoutedEventArgs());

    /// <summary>
    /// Смоук-хук (шаг subtitle-preview): текст блока статистики над списком реплик.
    /// </summary>
    internal string StatsTextForSelfTest => StatsTextBlock.Text;

    /// <summary>
    /// Смоук-хук (шаг subtitle-preview): число элементов списка предпросмотра реплик.
    /// </summary>
    internal int PreviewItemsCountForSelfTest => PreviewListView.Items.Count;

    /// <summary>
    /// Смоук-хук (шаг subtitle-preview): число построенных чекбоксов фильтров категории.
    /// </summary>
    /// <param name="category">Категория фильтров (actors, styles, effects).</param>
    /// <returns>Число чекбоксов в визуальном дереве списка категории.</returns>
    internal int FilterCheckBoxCountForSelfTest(string category)
    {
        ListView? list = ResolveFilterListForSelfTest(category);
        if (list is null)
        {
            return 0;
        }

        list.UpdateLayout();
        return CollectFilterCheckBoxesForSelfTest(list).Count;
    }

    /// <summary>
    /// Смоук-хук (шаг subtitle-preview): состояние чекбокса фильтра по имени элемента.
    /// </summary>
    /// <param name="category">Категория фильтров (actors, styles, effects).</param>
    /// <param name="name">Имя актёра, стиля или эффекта.</param>
    /// <returns>Состояние IsChecked или null, если чекбокс ещё не построен.</returns>
    internal bool? FilterCheckBoxStateForSelfTest(string category, string name)
        => FindFilterCheckBoxForSelfTest(category, name)?.IsChecked;

    /// <summary>
    /// Смоук-хук (шаг subtitle-preview): переключает чекбокс фильтра тем же
    /// обработчиком FilterCheckBox_Click, что и клик пользователя.
    /// </summary>
    /// <param name="category">Категория фильтров (actors, styles, effects).</param>
    /// <param name="name">Имя актёра, стиля или эффекта.</param>
    /// <returns>Признак того, что чекбокс найден и переключён.</returns>
    internal bool ToggleFilterCheckBoxForSelfTest(string category, string name)
    {
        CheckBox? checkBox = FindFilterCheckBoxForSelfTest(category, name);
        if (checkBox is null)
        {
            return false;
        }

        checkBox.IsChecked = !(checkBox.IsChecked ?? false);
        FilterCheckBox_Click(checkBox, new RoutedEventArgs());
        return true;
    }

    /// <summary>
    /// Смоук-хук (шаг subtitle-preview): кнопка «Выбрать все» или «Снять все»
    /// в панели категории фильтров.
    /// </summary>
    /// <param name="category">Категория фильтров (actors, styles, effects).</param>
    /// <param name="selectAll">True — «Выбрать все», false — «Снять все».</param>
    /// <returns>Кнопка или null, если не найдена.</returns>
    internal Button? FilterBatchButtonForSelfTest(string category, bool selectAll)
    {
        Grid? grid = category switch
        {
            "actors" => ActorsGrid,
            "styles" => StylesGrid,
            "effects" => EffectsGrid,
            _ => null
        };
        if (grid is null)
        {
            return null;
        }

        string expectedContent = selectAll ? "Выбрать все" : "Снять все";
        var buttons = new List<Button>();
        CollectButtonsForSelfTest(grid, buttons);
        return buttons.FirstOrDefault(button =>
            string.Equals(button.Tag?.ToString(), category, StringComparison.Ordinal)
            && string.Equals(button.Content?.ToString(), expectedContent, StringComparison.Ordinal));
    }

    /// <summary>
    /// Смоук-хук (шаг subtitle-preview): вводит текст в поле поиска (x:Bind Text → SearchText).
    /// </summary>
    /// <param name="text">Текст поискового запроса.</param>
    internal void SetSearchTextForSelfTest(string text)
        => SearchBox.Text = text;

    /// <summary>
    /// Смоук-хук (шаг subtitle-preview): фактический текст поля поиска.
    /// </summary>
    internal string SearchTextForSelfTest => SearchBox.Text;

    /// <summary>
    /// Смоук-хук (шаг subtitle-preview): находит кнопку страницы по имени элемента XAML.
    /// </summary>
    /// <param name="name">Имя элемента x:Name.</param>
    /// <returns>Кнопка или null, если имя не относится к проверяемым кнопкам.</returns>
    internal Button? FindButtonForSelfTest(string name) => name switch
    {
        nameof(AddPatternButton) => AddPatternButton,
        nameof(DoneButton) => DoneButton,
        _ => null
    };

    /// <summary>
    /// Смоук-хук (шаг subtitle-preview): число элементов списка паттернов.
    /// </summary>
    internal int PatternsListCountForSelfTest => PatternsListView.Items.Count;

    /// <summary>
    /// Смоук-хук (шаг subtitle-preview): кнопка удаления паттерна по индексу модели.
    /// </summary>
    /// <param name="index">Индекс паттерна в ViewModel.Patterns.</param>
    /// <returns>Кнопка удаления или null, если элемент ещё не построен в дереве.</returns>
    internal Button? PatternDeleteButtonForSelfTest(int index)
    {
        if (index < 0 || index >= ViewModel.Patterns.Count)
        {
            return null;
        }

        PatternsListView.UpdateLayout();
        PatternItemViewModel target = ViewModel.Patterns[index];
        var buttons = new List<Button>();
        CollectButtonsForSelfTest(PatternsListView, buttons);
        return buttons.FirstOrDefault(button =>
            ReferenceEquals(button.DataContext, target)
            && string.Equals(button.Content?.ToString(), PatternDeleteGlyph, StringComparison.Ordinal));
    }

    private ListView? ResolveFilterListForSelfTest(string category) => category switch
    {
        "actors" => ActorsListView,
        "styles" => StylesListView,
        "effects" => EffectsListView,
        _ => null
    };

    private CheckBox? FindFilterCheckBoxForSelfTest(string category, string name)
    {
        ListView? list = ResolveFilterListForSelfTest(category);
        if (list is null)
        {
            return null;
        }

        list.UpdateLayout();
        return CollectFilterCheckBoxesForSelfTest(list)
            .FirstOrDefault(checkBox => checkBox.DataContext is FilterItemViewModel item
                && string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase));
    }

    private static List<CheckBox> CollectFilterCheckBoxesForSelfTest(DependencyObject root)
    {
        var checkBoxes = new List<CheckBox>();
        CollectFilterCheckBoxes(root, checkBoxes);
        return checkBoxes;
    }

    private static void CollectFilterCheckBoxes(DependencyObject root, List<CheckBox> checkBoxes)
    {
        if (root is CheckBox checkBox && checkBox.DataContext is FilterItemViewModel)
        {
            checkBoxes.Add(checkBox);
        }

        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            CollectFilterCheckBoxes(VisualTreeHelper.GetChild(root, i), checkBoxes);
        }
    }

    private static void CollectButtonsForSelfTest(DependencyObject root, List<Button> buttons)
    {
        if (root is Button button)
        {
            buttons.Add(button);
        }

        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            CollectButtonsForSelfTest(VisualTreeHelper.GetChild(root, i), buttons);
        }
    }
}
