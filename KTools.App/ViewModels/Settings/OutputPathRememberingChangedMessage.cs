// -*- coding: utf-8 -*-
namespace KTools_App.ViewModels;

/// <summary>
/// Сообщение об изменении переключателя «Запоминать выходные пути».
/// Открытая панель работы сразу сбрасывает путь при выключении, чтобы
/// результаты пошли в папки исходных файлов, а не в ранее запомненную.
/// </summary>
public sealed class OutputPathRememberingChangedMessage
{
    /// <summary>Новое состояние переключателя.</summary>
    public bool IsEnabled { get; }

    /// <summary>
    /// Инициализирует новый экземпляр сообщения.
    /// </summary>
    public OutputPathRememberingChangedMessage(bool isEnabled)
    {
        IsEnabled = isEnabled;
    }
}
