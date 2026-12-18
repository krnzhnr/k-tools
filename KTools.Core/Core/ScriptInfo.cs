// -*- coding: utf-8 -*-

namespace KTools_App.Core;

/// <summary>
/// Модель данных, представляющая карточку скрипта обработки медиа.
/// Содержит метаданные и свойства для Fluent стилизации.
/// </summary>
public class ScriptInfo
{
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string Category { get; set; } = string.Empty;
    public string IconName { get; set; } = string.Empty;
    public bool IsAvailable { get; set; } = true;

    /// <summary>
    /// Непрозрачность карточки (уменьшается для недоступных скриптов).
    /// </summary>
    public double CardOpacity => IsAvailable ? 1.0 : 0.4;
}
