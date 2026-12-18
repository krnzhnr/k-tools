// -*- coding: utf-8 -*-
using CommunityToolkit.Mvvm.ComponentModel;

namespace KTools_App.ViewModels;

/// <summary>
/// Представляет один элемент списка фильтрации (чекбокс) в боковом меню.
/// </summary>
public sealed class FilterItemViewModel : ObservableObject
{
    private bool _isChecked;

    /// <summary>
    /// Имя элемента (например, имя актера или название стиля).
    /// </summary>
    public string Name { get; }

    /// <summary>
    /// Состояние выбора (включен ли данный элемент в фильтр).
    /// </summary>
    public bool IsChecked
    {
        get => _isChecked;
        set => SetProperty(ref _isChecked, value);
    }

    /// <summary>
    /// Инициализирует новый экземпляр FilterItemViewModel.
    /// </summary>
    public FilterItemViewModel(string name, bool isChecked)
    {
        Name = name;
        _isChecked = isChecked;
    }
}
