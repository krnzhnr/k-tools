// -*- coding: utf-8 -*-
using CommunityToolkit.Mvvm.ComponentModel;

using KTools_App.Infrastructure;
using KTools_App.Models;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

using Windows.UI;
using Windows.UI.Text;

namespace KTools_App.ViewModels;

/// <summary>
/// Представляет модель строки субтитров для отображения в списке предпросмотра.
/// </summary>
public sealed class SubtitlePreviewLine : ObservableObject
{
    private readonly IAssParser _assParser;
    private readonly SubtitleFilterState _filterState;
    private bool _isChecked;
    private string _status = "ОК";
    private string _statusColor = "#22b473";
    private bool _isTextStrikethrough;
    private string _finalText = string.Empty;
    private string? _textWithoutCaps;
    private string? _textWithoutBoth;
    private bool _isFirstLineInFile;

    /// <summary>
    /// Глобальный индекс строки во всем списке субтитров.
    /// </summary>
    public int GlobalIndex { get; set; }

    /// <summary>
    /// Указывает, является ли эта строка первой отображаемой строкой для своего файла.
    /// </summary>
    public bool IsFirstLineInFile
    {
        get => _isFirstLineInFile;
        set => SetProperty(ref _isFirstLineInFile, value);
    }

    /// <summary>
    /// Индекс строки диалога в исходном файле (0-based).
    /// </summary>
    public int Index { get; }

    /// <summary>
    /// Время начала реплики.
    /// </summary>
    public string Start { get; }

    /// <summary>
    /// Время окончания реплики.
    /// </summary>
    public string End { get; }

    /// <summary>
    /// Название стиля реплики.
    /// </summary>
    public string Style { get; }

    /// <summary>
    /// Имя актера реплики.
    /// </summary>
    public string Actor { get; }

    /// <summary>
    /// Спецэффект реплики.
    /// </summary>
    public string Effect { get; }

    /// <summary>
    /// Абсолютный путь к исходному файлу субтитров.
    /// </summary>
    public string FilePath { get; }

    /// <summary>
    /// Имя исходного файла субтитров.
    /// </summary>
    public string FileName { get; }

    /// <summary>
    /// Оригинальный текст реплики (со всеми тегами).
    /// </summary>
    public string OriginalText { get; }

    /// <summary>
    /// Очищенный от тегов текст реплики.
    /// </summary>
    public string CleanText { get; }

    /// <summary>
    /// Указывает, была ли реплика изначально пустой.
    /// </summary>
    public bool IsOriginallyEmpty { get; }

    /// <summary>
    /// Указывает, пуста ли реплика после применения фильтров очистки (капс, теги).
    /// </summary>
    public bool IsEmptyAfterFilters { get; set; }

    /// <summary>
    /// Конструктор модели строки предпросмотра субтитров.
    /// </summary>
    public SubtitlePreviewLine(
        int index,
        AssDialogue dialogue,
        string filePath,
        SubtitleFilterState filterState,
        IAssParser assParser,
        List<(System.Text.RegularExpressions.Regex Regex, bool OnlyPart)>? compiledPatterns = null)
    {
        _assParser = assParser ?? throw new ArgumentNullException(nameof(assParser));
        Index = index;
        Start = dialogue.Start;
        End = dialogue.End;
        Style = dialogue.Style ?? string.Empty;
        Actor = dialogue.Actor ?? string.Empty;
        Effect = dialogue.Effect ?? string.Empty;
        FilePath = filePath;
        FileName = Path.GetFileName(filePath);
        OriginalText = dialogue.Text ?? string.Empty;
        _filterState = filterState;

        CleanText = _assParser.StripTags(OriginalText);
        IsOriginallyEmpty = string.IsNullOrWhiteSpace(CleanText);

        UpdateState(false, compiledPatterns);
    }

    /// <summary>
    /// Статус включения строки в результирующий экспорт (активный чекбокс).
    /// </summary>
    public bool IsChecked
    {
        get => _isChecked;
        set
        {
            if (SetProperty(ref _isChecked, value))
            {
                OnUserCheckChanged(value);
            }
        }
    }

    /// <summary>
    /// Текстовый статус реплики для вывода.
    /// </summary>
    public string Status
    {
        get => _status;
        set => SetProperty(ref _status, value);
    }

    /// <summary>
    /// Цвет статуса реплики в формате Hex.
    /// </summary>
    public string StatusColor
    {
        get => _statusColor;
        set => SetProperty(ref _statusColor, value);
    }

    /// <summary>
    /// Флаг зачеркивания текста реплики (если строка удалена).
    /// </summary>
    public bool IsTextStrikethrough
    {
        get => _isTextStrikethrough;
        set => SetProperty(ref _isTextStrikethrough, value);
    }

    /// <summary>
    /// Финальный отформатированный текст реплики (без тегов, с переносами строк).
    /// </summary>
    public string FinalText
    {
        get => _finalText;
        set => SetProperty(ref _finalText, value);
    }

    /// <summary>
    /// Объединенная строка Актёра и Стиля.
    /// </summary>
    public string ActorAndStyle =>
        string.IsNullOrEmpty(Actor) ? Style : $"{Actor} / {Style}";

    /// <summary>
    /// Отформатированный интервал времени реплики.
    /// </summary>
    public string Timing => $"{Start} ➔ {End}";

    /// <summary>
    /// Значение перечисления TextDecorations для привязки к текстовому блоку.
    /// </summary>
    public TextDecorations TextDecorations =>
        IsTextStrikethrough ? TextDecorations.Strikethrough : TextDecorations.None;

    /// <summary>
    /// Кисть для цвета текста реплики в списке (приглушает удаленные строки).
    /// </summary>
    public Brush TextBrush =>
        (Brush)Application.Current.Resources[IsTextStrikethrough ? "TextFillColorTertiaryBrush" : "TextFillColorPrimaryBrush"];

    private static readonly Dictionary<string, SolidColorBrush> StatusBrushCache =
        new(StringComparer.OrdinalIgnoreCase);
    private static readonly object StatusBrushCacheLock = new();

    /// <summary>
    /// Кисть для цвета статуса реплики.
    /// </summary>
    public Brush StatusBrush
    {
        get
        {
            string? statusColor = StatusColor;
            if (string.IsNullOrEmpty(statusColor))
            {
                return (Brush)Application.Current.Resources["TextFillColorPrimaryBrush"];
            }

            lock (StatusBrushCacheLock)
            {
                if (StatusBrushCache.TryGetValue(statusColor, out var cached))
                {
                    return cached;
                }

                try
                {
                    string hex = statusColor.Replace("#", "");
                    SolidColorBrush? brush = null;
                    if (hex.Length == 6)
                    {
                        byte r = byte.Parse(hex.Substring(0, 2), System.Globalization.NumberStyles.HexNumber);
                        byte g = byte.Parse(hex.Substring(2, 2), System.Globalization.NumberStyles.HexNumber);
                        byte b = byte.Parse(hex.Substring(4, 2), System.Globalization.NumberStyles.HexNumber);
                        brush = new SolidColorBrush(Color.FromArgb(255, r, g, b));
                    }
                    else if (hex.Length == 8)
                    {
                        byte a = byte.Parse(hex.Substring(0, 2), System.Globalization.NumberStyles.HexNumber);
                        byte r = byte.Parse(hex.Substring(2, 2), System.Globalization.NumberStyles.HexNumber);
                        byte g = byte.Parse(hex.Substring(4, 2), System.Globalization.NumberStyles.HexNumber);
                        byte b = byte.Parse(hex.Substring(6, 2), System.Globalization.NumberStyles.HexNumber);
                        brush = new SolidColorBrush(Color.FromArgb(a, r, g, b));
                    }

                    if (brush != null)
                    {
                        StatusBrushCache[statusColor] = brush;
                        return brush;
                    }
                }
                catch
                {
                }
            }

            return (Brush)Application.Current.Resources["TextFillColorPrimaryBrush"];
        }
    }

    /// <summary>
    /// Обновить визуальное состояние строки на основе текущих фильтров.
    /// </summary>
    public void UpdateState(bool notify = true, List<(System.Text.RegularExpressions.Regex Regex, bool OnlyPart)>? compiledPatterns = null)
    {
        if (IsOriginallyEmpty)
        {
            ApplyOriginallyEmptyState(notify);
            return;
        }

        // Вычисляем состояние пустоты после фильтров динамически с использованием кэширования
        string textAfterFilters = OriginalText;

        // Последовательно применяем активные regex-паттерны
        List<(System.Text.RegularExpressions.Regex Regex, bool OnlyPart)> activeRegexes = ResolveActiveRegexes(compiledPatterns);

        var regexResult = ApplyRegexPatterns(activeRegexes, textAfterFilters);
        textAfterFilters = regexResult.TextAfterFilters;
        bool isDeletedByRegex = regexResult.IsDeletedByRegex;

        textAfterFilters = ApplyStripFilters(textAfterFilters);

        bool isEmpty = DetermineEmptiness(isDeletedByRegex, textAfterFilters);
        IsEmptyAfterFilters = isEmpty;

        // Вычисляем финальный вид текста реплики с переносами
        string final = BuildFinalText(textAfterFilters);

        // Проверяем фильтрацию по актеру, стилю, эффекту
        bool isFiltered = IsFilteredByActorStyleEffect();

        // Проверяем ручные переопределения
        bool isManuallyIncluded = IsManuallyIncluded();
        bool isManuallyExcluded = IsManuallyExcluded();

        // Строка считается удаленной, если:
        // 1. Исключена вручную
        // 2. Пустая после CAPS/тегов/regex и не включена вручную
        // 3. Отфильтрована по актеру/стилю/эффекту и не включена вручную
        bool newIsDeleted = IsLineDeleted(isManuallyExcluded, isEmpty, isManuallyIncluded, isFiltered);

        bool newIsChecked = !newIsDeleted;
        var (newStatus, newStatusColor) = ResolveStatus(newIsDeleted, isManuallyExcluded, isEmpty, isDeletedByRegex, isManuallyIncluded);

        bool hasChanges = HasStateChanges(newIsChecked, newStatus, newStatusColor, newIsDeleted, final);

        if (hasChanges)
        {
            ApplyStateChanges(newIsChecked, newStatus, newStatusColor, newIsDeleted, final, notify);
        }
    }

    private void ApplyOriginallyEmptyState(bool notify)
    {
        if (_isChecked != false || _status != "Пустая" || _statusColor != "#ff85c0" || _isTextStrikethrough != true || !string.IsNullOrEmpty(_finalText))
        {
            _isChecked = false;
            _status = "Пустая";
            _statusColor = "#ff85c0"; // Розовый
            _isTextStrikethrough = true;
            _finalText = string.Empty;
            if (notify)
            {
                OnPropertyChanged(nameof(IsChecked));
                OnPropertyChanged(nameof(Status));
                OnPropertyChanged(nameof(StatusColor));
                OnPropertyChanged(nameof(IsTextStrikethrough));
                OnPropertyChanged(nameof(FinalText));
            }
        }
    }

    private List<(System.Text.RegularExpressions.Regex Regex, bool OnlyPart)> ResolveActiveRegexes(
        List<(System.Text.RegularExpressions.Regex Regex, bool OnlyPart)>? compiledPatterns)
    {
        if (compiledPatterns != null)
        {
            return compiledPatterns;
        }

        var activeRegexes = new List<(System.Text.RegularExpressions.Regex, bool)>();
        foreach (var patternDict in _filterState.TextPatterns)
        {
            if (patternDict.TryGetValue("active", out var act) && SafeGetBool(act) &&
                patternDict.TryGetValue("word", out var p) && p?.ToString() is string pattern && !string.IsNullOrEmpty(pattern))
            {
                bool onlyPart = patternDict.TryGetValue("only_part", out var op) && SafeGetBool(op);
                try
                {
                    activeRegexes.Add((new System.Text.RegularExpressions.Regex(pattern), onlyPart));
                }
                catch
                {
                    // Игнорируем некорректные regex в превью
                }
            }
        }

        return activeRegexes;
    }

    private (string TextAfterFilters, bool IsDeletedByRegex) ApplyRegexPatterns(
        List<(System.Text.RegularExpressions.Regex Regex, bool OnlyPart)> activeRegexes,
        string textAfterFilters)
    {
        bool isDeletedByRegex = false;
        foreach (var (regex, onlyPart) in activeRegexes)
        {
            if (regex.IsMatch(textAfterFilters))
            {
                if (onlyPart)
                {
                    textAfterFilters = regex.Replace(textAfterFilters, string.Empty);
                }
                else
                {
                    isDeletedByRegex = true;
                    break;
                }
            }
        }

        return (textAfterFilters, isDeletedByRegex);
    }

    private string ApplyStripFilters(string textAfterFilters)
    {
        if (_filterState.StripCaps)
        {
            if (_textWithoutCaps == null)
            {
                _textWithoutCaps = _assParser.StripCaps(textAfterFilters);
            }
            textAfterFilters = _textWithoutCaps;
        }

        if (_filterState.StripFormatting)
        {
            if (_textWithoutBoth == null)
            {
                _textWithoutBoth = _assParser.StripTags(textAfterFilters);
            }
            textAfterFilters = _textWithoutBoth;
        }

        return textAfterFilters;
    }

    private bool DetermineEmptiness(bool isDeletedByRegex, string textAfterFilters) =>
        isDeletedByRegex || string.IsNullOrWhiteSpace(_assParser.StripTags(textAfterFilters));

    private static string BuildFinalText(string textAfterFilters) =>
        textAfterFilters.Replace("\\N", Environment.NewLine, StringComparison.OrdinalIgnoreCase)
                        .Replace("\\n", Environment.NewLine, StringComparison.OrdinalIgnoreCase);

    private bool IsFilteredByActorStyleEffect() =>
        (!string.IsNullOrEmpty(Actor) && _filterState.ExcludedActors.Contains(Actor)) ||
        (!string.IsNullOrEmpty(Style) && _filterState.ExcludedStyles.Contains(Style)) ||
        (!string.IsNullOrEmpty(Effect) && _filterState.ExcludedEffects.Contains(Effect));

    private bool IsManuallyIncluded() =>
        _filterState.ManualInclusions.TryGetValue(FilePath, out var incSet) && incSet.Contains(Index);

    private bool IsManuallyExcluded() =>
        _filterState.ManualExclusions.TryGetValue(FilePath, out var excSet) && excSet.Contains(Index);

    private static bool IsLineDeleted(bool isManuallyExcluded, bool isEmpty, bool isManuallyIncluded, bool isFiltered) =>
        isManuallyExcluded ||
        (isEmpty && !isManuallyIncluded) ||
        (isFiltered && !isManuallyIncluded);

    private static (string Status, string StatusColor) ResolveStatus(
        bool newIsDeleted,
        bool isManuallyExcluded,
        bool isEmpty,
        bool isDeletedByRegex,
        bool isManuallyIncluded)
    {
        string newStatus;
        string newStatusColor;

        if (newIsDeleted)
        {
            if (isManuallyExcluded)
            {
                newStatus = "Искл. вручную";
                newStatusColor = "#e81123"; // Красный
            }
            else if (isEmpty)
            {
                newStatus = isDeletedByRegex ? "Удалено (Regex)" : "Удалено (CAPS/Теги)";
                newStatusColor = "#ffa940"; // Оранжевый
            }
            else
            {
                newStatus = "Удалено (Фильтр)";
                newStatusColor = "#e81123"; // Красный
            }
        }
        else
        {
            if (isManuallyIncluded)
            {
                newStatus = "Вкл. вручную";
                newStatusColor = "#faad14"; // Золотой
            }
            else
            {
                newStatus = "ОК";
                newStatusColor = "#22b473"; // Зеленый
            }
        }

        return (newStatus, newStatusColor);
    }

    private bool HasStateChanges(bool newIsChecked, string newStatus, string newStatusColor, bool newIsDeleted, string final) =>
        _isChecked != newIsChecked ||
        _status != newStatus ||
        _statusColor != newStatusColor ||
        _isTextStrikethrough != newIsDeleted ||
        _finalText != final;

    private void ApplyStateChanges(bool newIsChecked, string newStatus, string newStatusColor, bool newIsDeleted, string final, bool notify)
    {
        _isChecked = newIsChecked;
        _status = newStatus;
        _statusColor = newStatusColor;
        _isTextStrikethrough = newIsDeleted;
        _finalText = final;

        if (notify)
        {
            OnPropertyChanged(nameof(IsChecked));
            OnPropertyChanged(nameof(Status));
            OnPropertyChanged(nameof(StatusColor));
            OnPropertyChanged(nameof(IsTextStrikethrough));
            OnPropertyChanged(nameof(TextDecorations));
            OnPropertyChanged(nameof(TextBrush));
            OnPropertyChanged(nameof(StatusBrush));
            OnPropertyChanged(nameof(FinalText));
        }
    }

    private void OnUserCheckChanged(bool checkedState)
    {
        if (IsOriginallyEmpty) return;

        bool isFiltered =
            (!string.IsNullOrEmpty(Actor) && _filterState.ExcludedActors.Contains(Actor)) ||
            (!string.IsNullOrEmpty(Style) && _filterState.ExcludedStyles.Contains(Style)) ||
            (!string.IsNullOrEmpty(Effect) && _filterState.ExcludedEffects.Contains(Effect));

        bool shouldBeManual = isFiltered || IsEmptyAfterFilters;

        if (checkedState)
        {
            // Пользователь включает реплику
            if (_filterState.ManualExclusions.TryGetValue(FilePath, out var excSet))
            {
                excSet.Remove(Index);
            }

            if (shouldBeManual)
            {
                if (!_filterState.ManualInclusions.TryGetValue(FilePath, out var incSet))
                {
                    incSet = new HashSet<int>();
                    _filterState.ManualInclusions[FilePath] = incSet;
                }
                incSet.Add(Index);
            }
        }
        else
        {
            // Пользователь выключает реплику
            if (_filterState.ManualInclusions.TryGetValue(FilePath, out var incSet))
            {
                incSet.Remove(Index);
            }

            if (!shouldBeManual)
            {
                if (!_filterState.ManualExclusions.TryGetValue(FilePath, out var excSet))
                {
                    excSet = new HashSet<int>();
                    _filterState.ManualExclusions[FilePath] = excSet;
                }
                excSet.Add(Index);
            }
        }

        UpdateState(true);
    }

    /// <summary>
    /// Сбросить кэшированные текстовые представления (при изменении динамических паттернов).
    /// </summary>
    public void ResetCache()
    {
        _textWithoutCaps = null;
        _textWithoutBoth = null;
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
