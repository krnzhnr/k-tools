// -*- coding: utf-8 -*-
using CommunityToolkit.Mvvm.ComponentModel;

namespace KTools_App.ViewModels;

/// <summary>
/// Пункт контекстного меню Проводника с отдельным переключателем (ишью #18).
/// Top-level тип для компилируемых привязок x:Bind в шаблонах.
/// Выбор пользователя хранится в группе Shell и применяется при регистрации.
/// </summary>
public sealed partial class ContextMenuScriptItem : ObservableObject
{
    /// <summary>Отображаемое имя скрипта.</summary>
    public string Name { get; }

    /// <summary>Код подпункта меню в реестре.</summary>
    public string Code { get; }

    /// <summary>Включён ли пункт в контекстное меню.</summary>
    [ObservableProperty]
    public partial bool IsEnabled { get; set; }

    /// <summary>
    /// Инициализирует пункт меню.
    /// </summary>
    public ContextMenuScriptItem(string name, string code, bool isEnabled)
    {
        Name = name;
        Code = code;
        IsEnabled = isEnabled;
    }
}
