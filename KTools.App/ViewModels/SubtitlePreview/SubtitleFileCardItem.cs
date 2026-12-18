// -*- coding: utf-8 -*-
using CommunityToolkit.Mvvm.ComponentModel;

namespace KTools_App.ViewModels;

/// <summary>
/// Представляет элемент карточки файла субтитров для обзорного экрана предпросмотра.
/// </summary>
public sealed class SubtitleFileCardItem : ObservableObject
{
    private int _totalLines;
    private int _activeLines;
    private int _deletedLines;

    /// <summary>
    /// Полный путь к файлу субтитров.
    /// </summary>
    public string FilePath { get; }

    /// <summary>
    /// Отображаемое имя файла.
    /// </summary>
    public string FileName { get; }

    /// <summary>
    /// Общее количество реплик в файле.
    /// </summary>
    public int TotalLines
    {
        get => _totalLines;
        set
        {
            if (SetProperty(ref _totalLines, value))
            {
                OnPropertyChanged(nameof(DescriptionText));
                OnPropertyChanged(nameof(StatusBadgeText));
            }
        }
    }

    /// <summary>
    /// Количество активных (включенных) реплик в файле.
    /// </summary>
    public int ActiveLines
    {
        get => _activeLines;
        set
        {
            if (SetProperty(ref _activeLines, value))
            {
                OnPropertyChanged(nameof(DescriptionText));
                OnPropertyChanged(nameof(StatusBadgeText));
            }
        }
    }

    /// <summary>
    /// Количество исключенных (удаленных) реплик в файле.
    /// </summary>
    public int DeletedLines
    {
        get => _deletedLines;
        set
        {
            if (SetProperty(ref _deletedLines, value))
            {
                OnPropertyChanged(nameof(DescriptionText));
                OnPropertyChanged(nameof(StatusBadgeText));
            }
        }
    }

    /// <summary>
    /// Текстовое описание статистики реплик для отображения в Description карточки SettingsCard.
    /// </summary>
    public string DescriptionText =>
        $"Всего реплик: {TotalLines} • Активных: {ActiveLines} • Исключено: {DeletedLines}";

    /// <summary>
    /// Краткий текст для правого бейджа карточки.
    /// </summary>
    public string StatusBadgeText =>
        DeletedLines > 0 ? $"-{DeletedLines}" : $"{TotalLines}";

    /// <summary>
    /// Инициализирует новый экземпляр карточки файла субтитров.
    /// </summary>
    public SubtitleFileCardItem(string filePath, int totalLines, int activeLines, int deletedLines)
    {
        FilePath = filePath ?? string.Empty;
        FileName = string.IsNullOrEmpty(filePath) ? string.Empty : Path.GetFileName(filePath);
        _totalLines = totalLines;
        _activeLines = activeLines;
        _deletedLines = deletedLines;
    }
}
