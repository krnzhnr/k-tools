// -*- coding: utf-8 -*-
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

using CommunityToolkit.Mvvm.ComponentModel;

using KTools_App.Core;
using KTools_App.Diagnostics;
using KTools_App.Infrastructure;
using KTools_App.Models;
using KTools_App.Services.Contracts;

namespace KTools_App.ViewModels;

/// <summary>
/// Модель представления для окна предпросмотра субтитров.
/// </summary>
public sealed partial class SubtitlePreviewViewModel : ThreadSafeViewModel
{
    private const string SourceName = nameof(SubtitlePreviewViewModel);

    private readonly IAssParser _assParser;
    private readonly ISettingsManager _settingsManager;
    private readonly ILogService _logService;
    private readonly SubtitleFilterState _filterState;
    private readonly ObservableRangeCollection<SubtitlePreviewLine> _filteredLines = new();
    private bool _isBulkUpdating;
    private readonly string? _settingsGroupName;
    private readonly List<FilterItemViewModel> _allActors = new();
    private readonly List<FilterItemViewModel> _allStyles = new();
    private readonly List<FilterItemViewModel> _allEffects = new();
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _searchDebounceTimer;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _fileCardsDebounceTimer;

    /// <summary>
    /// Полный список строк субтитров.
    /// </summary>
    public ObservableRangeCollection<SubtitlePreviewLine> SubtitleLines { get; } = new();

    /// <summary>
    /// Список строк субтитров после фильтрации поисковым запросом.
    /// </summary>
    public ObservableRangeCollection<SubtitlePreviewLine> FilteredLines => _filteredLines;

    /// <summary>
    /// Список уникальных актеров.
    /// </summary>
    public ObservableRangeCollection<FilterItemViewModel> Actors { get; } = new();

    /// <summary>
    /// Список уникальных стилей.
    /// </summary>
    public ObservableRangeCollection<FilterItemViewModel> Styles { get; } = new();

    /// <summary>
    /// Список уникальных эффектов.
    /// </summary>
    public ObservableRangeCollection<FilterItemViewModel> Effects { get; } = new();

    /// <summary>
    /// Удалять теги форматирования.
    /// </summary>
    [ObservableProperty]
    public partial bool StripFormatting { get; set; }

    /// <summary>
    /// Удалять текст в верхнем регистре (CAPS LOCK).
    /// </summary>
    [ObservableProperty]
    public partial bool StripCaps { get; set; }

    /// <summary>
    /// Список карточек файлов субтитров для обзорного экрана предпросмотра.
    /// </summary>
    public ObservableRangeCollection<SubtitleFileCardItem> FileCards { get; } = new();

    /// <summary>
    /// Указывает, активен ли детальный просмотр строк (конкретного файла или всех файлов).
    /// Если false — отображается обзорный экран с карточками файлов.
    /// </summary>
    [ObservableProperty]
    public partial bool IsDetailedViewActive { get; set; }

    /// <summary>
    /// Путь к выбранному файлу субтитров для фильтрации предпросмотра (null для всех файлов).
    /// </summary>
    [ObservableProperty]
    public partial string? SelectedFilePath { get; set; }

    partial void OnSelectedFilePathChanged(string? value)
    {
        UpdateFilteredLines();
    }

    /// <summary>
    /// Текст для поиска по репликам.
    /// </summary>
    [ObservableProperty]
    public partial string SearchText { get; set; } = string.Empty;

    /// <summary>
    /// Текст поиска для вкладки актеров.
    /// </summary>
    [ObservableProperty]
    public partial string ActorsSearchText { get; set; } = string.Empty;

    /// <summary>
    /// Текст поиска для вкладки стилей.
    /// </summary>
    [ObservableProperty]
    public partial string StylesSearchText { get; set; } = string.Empty;

    /// <summary>
    /// Текст поиска для вкладки эффектов.
    /// </summary>
    [ObservableProperty]
    public partial string EffectsSearchText { get; set; } = string.Empty;

    /// <summary>
    /// Инициализирует новый экземпляр SubtitlePreviewViewModel с поддержкой DI.
    /// </summary>
    public SubtitlePreviewViewModel(
        SubtitleFilterState filterState,
        string? settingsGroupName,
        IAssParser assParser,
        ISettingsManager settingsManager,
        ILogService logService)
    {
        // Ишью 139: ViewModel не обращается к корню композиции напрямую.
        // Зависимости поступают только через конструктор от вызывающего кода.
        _assParser = assParser ?? throw new ArgumentNullException(nameof(assParser));
        _settingsManager = settingsManager ?? throw new ArgumentNullException(nameof(settingsManager));
        _logService = logService ?? throw new ArgumentNullException(nameof(logService));
        _filterState = filterState;
        _settingsGroupName = settingsGroupName;
        StripFormatting = _filterState.StripFormatting;
        StripCaps = _filterState.StripCaps;

        Patterns.CollectionChanged += OnPatternsCollectionChanged;
        LoadPatterns(_filterState.TextPatterns);

        PropertyChanged += OnViewModelPropertyChanged;
    }

    private void OnViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(StripFormatting) || e.PropertyName == nameof(StripCaps))
        {
            ApplyFilters();
            if (!string.IsNullOrEmpty(_settingsGroupName))
            {
                if (e.PropertyName == nameof(StripFormatting))
                {
                    _settingsManager.SetSetting(_settingsGroupName, "strip_formatting", StripFormatting);
                }
                else if (e.PropertyName == nameof(StripCaps))
                {
                    _settingsManager.SetSetting(_settingsGroupName, "strip_caps", StripCaps);
                }
            }
        }
    }

    /// <summary>
    /// Вызывает метод фильтрации при изменении текста поиска.
    /// </summary>
    partial void OnSearchTextChanged(string value)
    {
        if (_searchDebounceTimer == null)
        {
            try
            {
                _searchDebounceTimer = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread().CreateTimer();
                _searchDebounceTimer.Interval = TimeSpan.FromMilliseconds(250);
                _searchDebounceTimer.IsRepeating = false;
                _searchDebounceTimer.Tick += (s, e) => UpdateFilteredLines();
            }
            catch
            {
                _searchDebounceTimer = null;
                UpdateFilteredLines();
                return;
            }
        }

        _searchDebounceTimer.Stop();
        _searchDebounceTimer.Start();
    }

    partial void OnActorsSearchTextChanged(string value)
    {
        UpdateFilteredActors();
    }

    partial void OnStylesSearchTextChanged(string value)
    {
        UpdateFilteredStyles();
    }

    partial void OnEffectsSearchTextChanged(string value)
    {
        UpdateFilteredEffects();
    }

    /// <summary>
    /// Обновить отфильтрованный список актеров на основе поискового запроса.
    /// </summary>
    public void UpdateFilteredActors()
    {
        var query = ActorsSearchText?.Trim();
        var targetList = string.IsNullOrEmpty(query)
            ? _allActors
            : _allActors.Where(a => a.Name.Contains(query, StringComparison.OrdinalIgnoreCase)).ToList();

        SyncCollection(Actors, targetList);
    }

    /// <summary>
    /// Обновить отфильтрованный список стилей на основе поискового запроса.
    /// </summary>
    public void UpdateFilteredStyles()
    {
        var query = StylesSearchText?.Trim();
        var targetList = string.IsNullOrEmpty(query)
            ? _allStyles
            : _allStyles.Where(s => s.Name.Contains(query, StringComparison.OrdinalIgnoreCase)).ToList();

        SyncCollection(Styles, targetList);
    }

    /// <summary>
    /// Обновить отфильтрованный список эффектов на основе поискового запроса.
    /// </summary>
    public void UpdateFilteredEffects()
    {
        var query = EffectsSearchText?.Trim();
        var targetList = string.IsNullOrEmpty(query)
            ? _allEffects
            : _allEffects.Where(e => e.Name.Contains(query, StringComparison.OrdinalIgnoreCase)).ToList();

        SyncCollection(Effects, targetList);
    }

    private void SyncCollection<T>(ObservableRangeCollection<T> collection, IList<T> targetList)
    {
        if (collection.Count == targetList.Count && collection.SequenceEqual(targetList))
        {
            return;
        }

        collection.ReplaceRange(targetList);
    }

    private void OnSubtitleLinePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_isBulkUpdating) return;
        if (e.PropertyName == nameof(SubtitlePreviewLine.IsChecked))
        {
            OnPropertyChanged(nameof(SubtitleLines));
            if (_fileCardsDebounceTimer == null)
            {
                try
                {
                    _fileCardsDebounceTimer = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread().CreateTimer();
                    _fileCardsDebounceTimer.Interval = TimeSpan.FromMilliseconds(100);
                    _fileCardsDebounceTimer.IsRepeating = false;
                    _fileCardsDebounceTimer.Tick += (s, e2) => UpdateFileCards();
                }
                catch
                {
                    _fileCardsDebounceTimer = null;
                }
            }

            if (_fileCardsDebounceTimer != null)
            {
                _fileCardsDebounceTimer.Stop();
                _fileCardsDebounceTimer.Start();
            }
            else
            {
                UpdateFileCards();
            }
        }
    }

    /// <summary>
    /// Асинхронно загрузить данные из файлов субтитров в модель представления.
    /// </summary>
    public async Task LoadDataAsync(IEnumerable<string> filePaths)
    {
        ClearLoadedData();

        var (tempLines, uniqueActors, uniqueStyles, uniqueEffects) = await ParseSubtitleFilesAsync(filePaths);

        ApplyLoadedLines(tempLines);

        AddActorFilterItems(uniqueActors);
        AddStyleFilterItems(uniqueStyles);
        AddEffectFilterItems(uniqueEffects);

        RefreshFilteredViews();
    }

    private void ClearLoadedData()
    {
        SubtitleLines.Clear();
        _allActors.Clear();
        _allStyles.Clear();
        _allEffects.Clear();
        Actors.Clear();
        Styles.Clear();
        Effects.Clear();
    }

    private async Task<(
        List<SubtitlePreviewLine> TempLines,
        HashSet<string> UniqueActors,
        HashSet<string> UniqueStyles,
        HashSet<string> UniqueEffects)> ParseSubtitleFilesAsync(IEnumerable<string> filePaths)
    {
        var tempLines = new List<SubtitlePreviewLine>();
        var uniqueActors = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var uniqueStyles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var uniqueEffects = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        await Task.Run(() =>
        {
            // Компилируем активные паттерны один раз на загрузку, а не на каждую реплику.
            var compiledPatterns = CompileActivePatterns();
            foreach (var path in filePaths)
            {
                ParseSubtitleFile(path, tempLines, uniqueActors, uniqueStyles, uniqueEffects, compiledPatterns);
            }
        });

        return (tempLines, uniqueActors, uniqueStyles, uniqueEffects);
    }

    private void ParseSubtitleFile(
        string path,
        List<SubtitlePreviewLine> tempLines,
        HashSet<string> uniqueActors,
        HashSet<string> uniqueStyles,
        HashSet<string> uniqueEffects,
        List<(System.Text.RegularExpressions.Regex Regex, bool OnlyPart)> compiledPatterns)
    {
        if (!File.Exists(path)) return;
        try
        {
            var assData = _assParser.Parse(path);
            for (int i = 0; i < assData.Dialogues.Count; i++)
            {
                var dialogue = assData.Dialogues[i];
                var line = new SubtitlePreviewLine(i, dialogue, path, _filterState, _assParser, compiledPatterns);
                tempLines.Add(line);

                if (!string.IsNullOrEmpty(dialogue.Actor)) uniqueActors.Add(dialogue.Actor);
                if (!string.IsNullOrEmpty(dialogue.Style)) uniqueStyles.Add(dialogue.Style);
                if (!string.IsNullOrEmpty(dialogue.Effect)) uniqueEffects.Add(dialogue.Effect);
            }
        }
        catch (Exception ex)
        {
            _logService.Write(
                "ui.subtitle_preview.parse_failed",
                LogLevel.Warning,
                LogStatus.Failed,
                $"Файл не разобран при подготовке предпросмотра: '{LogProps.FileName(path)}'",
                ex,
                SourceName,
                properties: LogProps
                    .Create("FileName", LogProps.FileName(path))
                    .With("ErrorCode", "SUBTITLE_PARSE_FAILED"));
        }
    }

    private void ApplyLoadedLines(List<SubtitlePreviewLine> tempLines)
    {
        int globalIdx = 0;
        foreach (var line in tempLines)
        {
            line.GlobalIndex = globalIdx++;
            line.PropertyChanged += OnSubtitleLinePropertyChanged;
        }

        SubtitleLines.ReplaceRange(tempLines);
    }

    private void AddActorFilterItems(IEnumerable<string> uniqueActors)
    {
        foreach (var actor in uniqueActors.OrderBy(a => a))
        {
            var isExcluded = _filterState.ExcludedActors.Contains(actor);
            var item = new FilterItemViewModel(actor, !isExcluded);
            item.PropertyChanged += (s, e) =>
            {
                if (e.PropertyName == nameof(FilterItemViewModel.IsChecked))
                {
                    if (!_isBulkUpdating)
                    {
                        if (item.IsChecked) _filterState.ExcludedActors.Remove(item.Name);
                        else _filterState.ExcludedActors.Add(item.Name);
                        ApplyFilters();
                    }
                }
            };
            _allActors.Add(item);
        }
    }

    private void AddStyleFilterItems(IEnumerable<string> uniqueStyles)
    {
        foreach (var style in uniqueStyles.OrderBy(s => s))
        {
            var isExcluded = _filterState.ExcludedStyles.Contains(style);
            var item = new FilterItemViewModel(style, !isExcluded);
            item.PropertyChanged += (s, e) =>
            {
                if (e.PropertyName == nameof(FilterItemViewModel.IsChecked))
                {
                    if (!_isBulkUpdating)
                    {
                        if (item.IsChecked) _filterState.ExcludedStyles.Remove(item.Name);
                        else _filterState.ExcludedStyles.Add(item.Name);
                        ApplyFilters();
                    }
                }
            };
            _allStyles.Add(item);
        }
    }

    private void AddEffectFilterItems(IEnumerable<string> uniqueEffects)
    {
        foreach (var effect in uniqueEffects.OrderBy(e => e))
        {
            var isExcluded = _filterState.ExcludedEffects.Contains(effect);
            var item = new FilterItemViewModel(effect, !isExcluded);
            item.PropertyChanged += (s, e) =>
            {
                if (e.PropertyName == nameof(FilterItemViewModel.IsChecked))
                {
                    if (!_isBulkUpdating)
                    {
                        if (item.IsChecked) _filterState.ExcludedEffects.Remove(item.Name);
                        else _filterState.ExcludedEffects.Add(item.Name);
                        ApplyFilters();
                    }
                }
            };
            _allEffects.Add(item);
        }
    }

    private void RefreshFilteredViews()
    {
        UpdateFilteredActors();
        UpdateFilteredStyles();
        UpdateFilteredEffects();
        UpdateFilteredLines();
        UpdateFileCards();
    }

    /// <summary>
    /// Пересчитать статистику строк в карточках файлов.
    /// </summary>
    public void UpdateFileCards()
    {
        var fileGroups = SubtitleLines.GroupBy(l => l.FilePath, StringComparer.OrdinalIgnoreCase).ToList();
        var existingDict = FileCards.ToDictionary(c => c.FilePath, StringComparer.OrdinalIgnoreCase);
        var newCardList = new List<SubtitleFileCardItem>();

        foreach (var group in fileGroups)
        {
            string path = group.Key;
            int total = group.Count();
            int active = group.Count(l => l.IsChecked);
            int deleted = total - active;

            if (existingDict.TryGetValue(path, out var card))
            {
                card.TotalLines = total;
                card.ActiveLines = active;
                card.DeletedLines = deleted;
                newCardList.Add(card);
            }
            else
            {
                newCardList.Add(new SubtitleFileCardItem(path, total, active, deleted));
            }
        }

        FileCards.ReplaceRange(newCardList);
        OnPropertyChanged(nameof(TotalLinesCount));
        OnPropertyChanged(nameof(TotalActiveLinesCount));
        OnPropertyChanged(nameof(TotalDeletedLinesCount));
        OnPropertyChanged(nameof(AllFilesDescriptionText));
    }

    /// <summary>
    /// Общее количество всех строк во всех загруженных файлах.
    /// </summary>
    public int TotalLinesCount => SubtitleLines.Count;

    /// <summary>
    /// Общее количество активных строк во всех файлах.
    /// </summary>
    public int TotalActiveLinesCount => SubtitleLines.Count(l => l.IsChecked);

    /// <summary>
    /// Общее количество исключенных строк во всех файлах.
    /// </summary>
    public int TotalDeletedLinesCount => TotalLinesCount - TotalActiveLinesCount;

    /// <summary>
    /// Описание сводной статистики для карточки «Все файлы».
    /// </summary>
    public string AllFilesDescriptionText =>
        $"Всего файлов: {FileCards.Count} • Реплик: {TotalLinesCount} • Активных: {TotalActiveLinesCount} • Исключено: {TotalDeletedLinesCount}";

    /// <summary>
    /// Открыть детальный просмотр реплик для конкретного файла (или всех файлов, если filePath == null).
    /// </summary>
    /// <param name="filePath">Путь к файлу субтитров или null для показа всех файлов.</param>
    public void OpenFileDetail(string? filePath)
    {
        SelectedFilePath = filePath;
        IsDetailedViewActive = true;
    }

    /// <summary>
    /// Вернуться из детального просмотра к списку карточек файлов.
    /// </summary>
    public void BackToFilesHub()
    {
        IsDetailedViewActive = false;
    }

    /// <summary>
    /// Список паттернов регулярных выражений для очистки.
    /// </summary>
    public List<Dictionary<string, object>> TextPatterns => _filterState.TextPatterns;

    /// <summary>
    /// Коллекция моделей паттернов для привязки к ListView.
    /// </summary>
    public ObservableCollection<PatternItemViewModel> Patterns { get; } = new();

    private bool _isSuppressingSave = false;

    private void OnPatternsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_isSuppressingSave) return;

        if (e.OldItems != null)
        {
            foreach (PatternItemViewModel item in e.OldItems)
            {
                item.PropertyChanged -= OnPatternItemPropertyChanged;
            }
        }
        if (e.NewItems != null)
        {
            foreach (PatternItemViewModel item in e.NewItems)
            {
                item.PropertyChanged += OnPatternItemPropertyChanged;
            }
        }

        SavePatterns();
    }

    private void OnPatternItemPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_isSuppressingSave) return;

        if (e.PropertyName == nameof(PatternItemViewModel.Word) ||
            e.PropertyName == nameof(PatternItemViewModel.Active) ||
            e.PropertyName == nameof(PatternItemViewModel.OnlyPart))
        {
            SavePatterns();
        }
    }

    public void LoadPatterns(List<Dictionary<string, object>> rawList)
    {
        _isSuppressingSave = true;

        foreach (var item in Patterns)
        {
            item.PropertyChanged -= OnPatternItemPropertyChanged;
        }
        Patterns.Clear();

        foreach (var item in rawList)
        {
            string word = item.TryGetValue("word", out var w) ? w?.ToString() ?? "" : "";
            bool active = !item.TryGetValue("active", out var act) || SafeGetBool(act);
            bool onlyPart = !item.TryGetValue("only_part", out var op) || SafeGetBool(op);

            var vm = new PatternItemViewModel(word, active, onlyPart);
            vm.PropertyChanged += OnPatternItemPropertyChanged;
            Patterns.Add(vm);
        }

        _isSuppressingSave = false;
        SavePatterns();
    }

    /// <summary>
    /// Сохранить список паттернов регулярных выражений в состоянии фильтра и настройках.
    /// </summary>
    public void SavePatterns()
    {
        var rawList = new List<Dictionary<string, object>>();
        foreach (var item in Patterns)
        {
            rawList.Add(new Dictionary<string, object>
            {
                { "word", item.Word },
                { "active", item.Active },
                { "only_part", item.OnlyPart }
            });
        }

        _filterState.TextPatterns.Clear();
        _filterState.TextPatterns.AddRange(rawList);

        if (!string.IsNullOrEmpty(_settingsGroupName))
        {
            _settingsManager.SetSetting(_settingsGroupName, "text_patterns", rawList);
        }

        ResetAllLinesCacheAndApply();
    }

    /// <summary>
    /// Сбросить кэш текстовых представлений у всех строк и переприменить фильтры.
    /// </summary>
    public void ResetAllLinesCacheAndApply()
    {
        foreach (var line in SubtitleLines)
        {
            line.ResetCache();
        }
        ApplyFilters();
    }

    /// <summary>
    /// Скомпилировать активные текстовые паттерны фильтрации один раз для пакетного применения к репликам.
    /// </summary>
    private List<(System.Text.RegularExpressions.Regex Regex, bool OnlyPart)> CompileActivePatterns()
    {
        var compiledPatterns = new List<(System.Text.RegularExpressions.Regex Regex, bool OnlyPart)>();
        foreach (var patternDict in _filterState.TextPatterns)
        {
            if (patternDict.TryGetValue("active", out var act) && SafeGetBool(act) &&
                patternDict.TryGetValue("word", out var p) && p?.ToString() is string pattern && !string.IsNullOrEmpty(pattern))
            {
                bool onlyPart = patternDict.TryGetValue("only_part", out var op) && SafeGetBool(op);
                try
                {
                    compiledPatterns.Add((new System.Text.RegularExpressions.Regex(pattern), onlyPart));
                }
                catch
                {
                    // Игнорируем некорректные regex в превью
                }
            }
        }

        return compiledPatterns;
    }

    /// <summary>
    /// Применить глобальные фильтры к репликам.
    /// </summary>
    public void ApplyFilters()
    {
        _isBulkUpdating = true;
        try
        {
            _filterState.StripFormatting = StripFormatting;
            _filterState.StripCaps = StripCaps;

            var compiledPatterns = CompileActivePatterns();

            foreach (var line in SubtitleLines)
            {
                line.UpdateState(true, compiledPatterns);
            }
        }
        finally
        {
            _isBulkUpdating = false;
        }

        OnPropertyChanged(nameof(SubtitleLines));
        UpdateFilteredLines();
        UpdateFileCards();
    }

    /// <summary>
    /// Установить состояние выбора для всех фильтров в указанной категории пакетно.
    /// </summary>
    /// <param name="category">Категория фильтров ("actors", "styles", "effects").</param>
    /// <param name="isChecked">Состояние выбора.</param>
    public void SetFiltersCheckedState(string category, bool isChecked)
    {
        _isBulkUpdating = true;
        try
        {
            if (category == "actors")
            {
                foreach (var actor in Actors)
                {
                    actor.IsChecked = isChecked;
                    if (isChecked) _filterState.ExcludedActors.Remove(actor.Name);
                    else _filterState.ExcludedActors.Add(actor.Name);
                }
            }
            else if (category == "styles")
            {
                foreach (var style in Styles)
                {
                    style.IsChecked = isChecked;
                    if (isChecked) _filterState.ExcludedStyles.Remove(style.Name);
                    else _filterState.ExcludedStyles.Add(style.Name);
                }
            }
            else if (category == "effects")
            {
                foreach (var effect in Effects)
                {
                    effect.IsChecked = isChecked;
                    if (isChecked) _filterState.ExcludedEffects.Remove(effect.Name);
                    else _filterState.ExcludedEffects.Add(effect.Name);
                }
            }
        }
        finally
        {
            _isBulkUpdating = false;
            ApplyFilters();
        }
    }

    /// <summary>
    /// Пересчитать отфильтрованные строки по строке поиска и выбранному файлу с пакетным обновлением списка.
    /// </summary>
    public void UpdateFilteredLines()
    {
        var query = SearchText?.Trim();

        IEnumerable<SubtitlePreviewLine> items = SubtitleLines;

        if (!string.IsNullOrEmpty(SelectedFilePath))
        {
            items = items.Where(l => l.FilePath.Equals(SelectedFilePath, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrEmpty(query))
        {
            items = items.Where(l =>
                l.OriginalText.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                l.FileName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                l.Actor.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                l.Style.Contains(query, StringComparison.OrdinalIgnoreCase));
        }

        var targetList = items.ToList();

        // Проставляем флаг первой строки в файле
        string? currentFile = null;
        foreach (var line in targetList)
        {
            if (line.FileName != currentFile)
            {
                line.IsFirstLineInFile = true;
                currentFile = line.FileName;
            }
            else
            {
                line.IsFirstLineInFile = false;
            }
        }

        _filteredLines.ReplaceRange(targetList);
    }

    private static bool SafeGetBool(object? obj)
    {
        if (obj == null) return false;
        if (obj is bool b) return b;
        if (obj is System.Text.Json.JsonElement elem)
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
}
