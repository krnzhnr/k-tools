// -*- coding: utf-8 -*-
namespace KTools_App.ViewModels;

/// <summary>
/// Сообщение для уведомления об изменении темы оформления приложения.
/// </summary>
public sealed class ThemeChangedMessage
{
    /// <summary>Новая выбранная тема ("Light" или "Dark").</summary>
    public string NewTheme { get; }

    /// <summary>
    /// Инициализирует новый экземпляр сообщения.
    /// </summary>
    public ThemeChangedMessage(string newTheme)
    {
        NewTheme = newTheme;
    }
}
