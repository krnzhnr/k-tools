// -*- coding: utf-8 -*-
using System.Runtime.CompilerServices;

using KTools_App.Core;
using KTools_App.Diagnostics;
using KTools_App.Services.Contracts;

namespace KTools_App.UI;

/// <summary>
/// Единая безопасная обёртка асинхронных обработчиков UI-событий.
/// Исключение, вылетевшее из <c>async void</c>, роняет приложение (ловится только
/// <see cref="CrashCoordinator"/>), поэтому обработчики передают свою асинхронную
/// часть сюда: исключение перехватывается и пишется в журнал, не прерывая работу интерфейса.
/// </summary>
internal static class UiEventGuard
{
    /// <summary>Идентификатор события журнала для исключения из обработчика события интерфейса.</summary>
    public const string FailedEventId = "ui.event_handler.failed";

    /// <summary>
    /// Единственная допустимая обёртка <c>async void</c> для UI-событий:
    /// запускает асинхронный обработчик и перехватывает любые его исключения в журнал.
    /// </summary>
    /// <param name="logService">Сервис журналирования вызывающего компонента.</param>
    /// <param name="source">Имя компонента-источника для журнала.</param>
    /// <param name="action">Асинхронная часть обработчика события.</param>
    /// <param name="handler">Имя обработчика; подставляется компилятором.</param>
    public static async void Run(
        ILogService logService,
        string source,
        Func<Task> action,
        [CallerMemberName] string handler = "")
    {
        ArgumentNullException.ThrowIfNull(logService);
        ArgumentNullException.ThrowIfNull(action);

        try
        {
            await action();
        }
        catch (Exception ex)
        {
            logService.Write(
                FailedEventId,
                LogLevel.Error,
                LogStatus.Failed,
                "Необработанная ошибка в обработчике события интерфейса",
                ex,
                source,
                properties: LogProps.Create("ErrorCode", "UI_EVENT_HANDLER_FAILED").With("Stage", handler));
        }
    }
}
