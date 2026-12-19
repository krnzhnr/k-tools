// -*- coding: utf-8 -*-
using System.Diagnostics;

using KTools_App.Core;
using KTools_App.Diagnostics;
using KTools_App.Models;
using KTools_App.Services.Contracts;
using KTools_App.UI.Pages;
using KTools_App.ViewModels;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;

namespace KTools_App.SelfTest;

internal static partial class SelfTestRunner
{
    private const string LogPageProbeText = "проверочная запись живого журнала";
    private const int LogPageFileCheckEvents = 64;

    private static readonly TimeSpan LogPageTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan LogPageClearTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan LogPageFlushTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Шаг log-page: открывает страницу «Логи» выбором пункта бокового меню
    /// (тег logs), проверяет заголовок шапки и поступление элементов в список,
    /// пишет в живой журнал проверочную метку, очищает окно кнопкой «Очистить»
    /// и убеждается, что файл журнала очисткой не тронут, затем повторяет запись
    /// и проверяет, что потоковая подписка жива после очистки. Пункты контекстного
    /// меню не нажимаются: без надёжного пользовательского пути проверяется только
    /// доступность команд копирования и очистки. В конце приложение возвращается
    /// на главную.
    /// </summary>
    private static async Task<string?> CheckLogPageAsync(Window window, MainPage mainPage)
    {
        if (!mainPage.SelectNavItemForSelfTest(LogsNavTag))
        {
            return $"пункт меню «{LogsNavTag}» не найден в NavigationView";
        }

        LogPage? page = null;
        bool opened = await WaitUntilAsync(
            () =>
            {
                page = FindDescendant<LogPage>(window.Content);
                return page is not null && page.IsLoaded && IsHeaderTitle(mainPage, LogsHeaderTitle);
            },
            NavigationTimeout);
        if (!opened || page is null)
        {
            return $"пункт меню «{LogsNavTag}»: ожидалась страница LogPage с заголовком «{LogsHeaderTitle}», " +
                $"фактически {ReadCurrentPageName(mainPage)} с заголовком «{ReadHeaderTitle(mainPage)}»";
        }

        string? checksError = null;
        string? homeError = null;
        try
        {
            checksError = await CheckLogPageScenarioAsync(page);
        }
        finally
        {
            // Возврат на главную выполняем при любом исходе проверок, чтобы
            // следующие шаги не зависели от текущей страницы.
            homeError = await ReturnToHomeAsync(window, mainPage);
        }

        return checksError ?? homeError;
    }

    /// <summary>
    /// Сценарий шага log-page: живая запись метки и её поступление в список,
    /// очистка окна кнопкой и проверка сохранности файла журнала, повторная
    /// запись после очистки и доступность команд копирования и очистки.
    /// </summary>
    private static async Task<string?> CheckLogPageScenarioAsync(LogPage page)
    {
        ILogService? logService = page.LogServiceForSelfTest;
        if (logService is null)
        {
            return "страница журнала не подключена к сервису журнала";
        }

        LogViewModel viewModel = page.ViewModel;

        string firstMarker = CreateLogPageMarker("1");
        WriteLogPageMarker(logService, firstMarker);
        bool firstAppeared = await WaitUntilAsync(
            () => HasLogItemWithMarker(viewModel, firstMarker),
            LogPageTimeout);
        if (!firstAppeared)
        {
            return $"первая проверочная метка не появилась в окне журнала за {LogPageTimeout.TotalSeconds:0} с: " +
                $"записей в коллекции {viewModel.Logs.Count}, EventId {AppEventIds.DiagnosticsStatus}";
        }

        bool listFilled = await WaitUntilAsync(
            () => page.LogListItemsCountForSelfTest > 0
                && page.LogListItemsCountForSelfTest == viewModel.Logs.Count,
            LogPageTimeout);
        if (!listFilled)
        {
            return $"список LogListView не совпал с коллекцией журнала: в списке {page.LogListItemsCountForSelfTest}, " +
                $"в коллекции {viewModel.Logs.Count}";
        }

        Button? clearButton = page.ClearLogButtonForSelfTest;
        if (clearButton is null)
        {
            return "кнопка «ClearLogButton» не найдена на странице журнала";
        }

        if (!clearButton.IsEnabled)
        {
            return "кнопка «ClearLogButton» недоступна";
        }

        if (!viewModel.ClearLogsCommand.CanExecute(null))
        {
            return "команда ClearLogsCommand недоступна (CanExecute = false)";
        }

        new ButtonAutomationPeer(clearButton).Invoke();
        bool windowEmpty = viewModel.Logs.Count == 0
            || await WaitForLogWindowEmptyAsync(viewModel, LogPageClearTimeout);
        if (!windowEmpty)
        {
            return $"окно журнала не очистилось после нажатия «ClearLogButton»: " +
                $"в коллекции осталось записей {viewModel.Logs.Count}";
        }

        bool flushed = logService.Flush(LogPageFlushTimeout);
        if (!flushed)
        {
            return "журнал не сброшен на диск для проверки сохранности файла после очистки окна";
        }

        IReadOnlyList<LogEvent> recentEvents = logService.ReadRecentEvents(LogPageFileCheckEvents);
        bool fileIntact = false;
        foreach (LogEvent recentEvent in recentEvents)
        {
            if (recentEvent.Message.Contains(firstMarker, StringComparison.Ordinal))
            {
                fileIntact = true;
                break;
            }
        }

        if (!fileIntact)
        {
            return "файл журнала после очистки окна не содержит первую проверочную метку: " +
                $"в последних событиях файла {recentEvents.Count}";
        }

        string secondMarker = CreateLogPageMarker("2");
        WriteLogPageMarker(logService, secondMarker);
        bool secondAppeared = await WaitUntilAsync(
            () => HasLogItemWithMarker(viewModel, secondMarker),
            LogPageTimeout);
        if (!secondAppeared)
        {
            return $"вторая проверочная метка не появилась в окне журнала после очистки за " +
                $"{LogPageTimeout.TotalSeconds:0} с: записей в коллекции {viewModel.Logs.Count}";
        }

        if (HasLogItemWithMarker(viewModel, firstMarker))
        {
            return "после очистки окна и повторной записи в коллекции снова присутствует первая проверочная метка";
        }

        bool listUpdated = await WaitUntilAsync(
            () => page.LogListItemsCountForSelfTest > 0
                && page.LogListItemsCountForSelfTest == viewModel.Logs.Count,
            LogPageTimeout);
        if (!listUpdated)
        {
            return $"список LogListView не получил записи после очистки окна: в списке " +
                $"{page.LogListItemsCountForSelfTest}, в коллекции {viewModel.Logs.Count}";
        }

        if (!viewModel.CopyAllLogsCommand.CanExecute(null))
        {
            return "команда CopyAllLogsCommand недоступна (CanExecute = false)";
        }

        if (!viewModel.ClearLogsCommand.CanExecute(null))
        {
            return "команда ClearLogsCommand недоступна (CanExecute = false)";
        }

        return null;
    }

    /// <summary>
    /// Ждёт кратковременного обнуления коллекции окна журнала после нажатия
    /// «Очистить»: последующие живые события могут снова её наполнить, поэтому
    /// проверяется сам факт очистки, а не устойчивый ноль. Опрос частый, чтобы
    /// не пропустить окно между очисткой и поступлением новых событий.
    /// </summary>
    private static async Task<bool> WaitForLogWindowEmptyAsync(LogViewModel viewModel, TimeSpan timeout)
    {
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed < timeout)
        {
            if (viewModel.Logs.Count == 0)
            {
                return true;
            }

            await Task.Delay(20);
        }

        return viewModel.Logs.Count == 0;
    }

    /// <summary>
    /// Собирает уникальную метку проверочной записи журнала: префикс selftest-
    /// с номером записи, идентификатором процесса и случайным маркером.
    /// </summary>
    private static string CreateLogPageMarker(string stage)
        => $"selftest-log-page-{stage}-{Environment.ProcessId}-{Guid.NewGuid():N}";

    /// <summary>
    /// Пишет проверочную метку в живой журнал существующим EventId приложения.
    /// </summary>
    private static void WriteLogPageMarker(ILogService logService, string marker)
    {
        logService.Write(
            AppEventIds.DiagnosticsStatus,
            LogLevel.Info,
            LogStatus.Succeeded,
            $"{marker} — {LogPageProbeText}",
            source: nameof(SelfTestRunner));
    }

    /// <summary>
    /// Ищет в коллекции окна журнала элемент, строка которого содержит метку.
    /// </summary>
    private static bool HasLogItemWithMarker(LogViewModel viewModel, string marker)
    {
        foreach (LogItem item in viewModel.Logs)
        {
            if (item.Message.Contains(marker, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }
}
