// -*- coding: utf-8 -*-
namespace KTools_App.ViewModels;

/// <summary>
/// Сообщение для уведомления об изменении типа фона (Mica/Acrylic/None) приложения.
/// </summary>
public sealed class BackdropChangedMessage
{
    /// <summary>Новый выбранный тип фона ("Mica", "Acrylic" или "None").</summary>
    public string NewBackdrop { get; }

    /// <summary>
    /// Инициализирует новый экземпляр сообщения.
    /// </summary>
    public BackdropChangedMessage(string newBackdrop)
    {
        NewBackdrop = newBackdrop;
    }
}
