// -*- coding: utf-8 -*-

namespace KTools_App.Core;

/// <summary>
/// Представляет один элемент шаблона (регулярного выражения или переменной автозамены) с описанием.
/// </summary>
public class TemplateItem
{
    /// <summary>
    /// Шаблон регулярного выражения или переменная.
    /// </summary>
    public string Pattern { get; set; } = string.Empty;

    /// <summary>
    /// Русское описание назначения шаблона.
    /// </summary>
    public string Description { get; set; } = string.Empty;
}
