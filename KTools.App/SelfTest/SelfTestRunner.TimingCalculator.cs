// -*- coding: utf-8 -*-
using KTools_App.Services.Contracts;
using KTools_App.UI.Pages;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;

namespace KTools_App.SelfTest;

internal static partial class SelfTestRunner
{
    // Эталонные пары времён и ожидаемые строки результата сняты с UpdateCalculation:
    // сдвиг для Aegisub форматируется в сотых долях секунды с усечением (FormatMsToAegisub),
    // миллисекунды выводятся целым числом со знаком и суффиксом «ms».
    private const string TimingForwardBefore = "0:00:01.000";
    private const string TimingForwardAfter = "0:00:03.500";
    private const string TimingForwardShift = "0:00:02.50";
    private const long TimingForwardMs = 2500;
    private const string TimingForwardMsText = "2500 ms";
    private const string TimingForwardDirection = "Вперёд";

    private const string TimingBackwardBefore = "0:00:05.000";
    private const string TimingBackwardAfter = "0:00:02.000";
    private const string TimingBackwardShift = "0:00:03.00";
    private const long TimingBackwardMs = -3000;
    private const string TimingBackwardMsText = "-3000 ms";
    private const string TimingBackwardDirection = "Назад";

    // Компактная запись Aegisub (Ч:ММ:СС.сс): хук ввода нормализует её в полную маску.
    private const string TimingCompactBefore = "0:00:05.00";
    private const string TimingCompactAfter = "0:00:02.00";

    // Состояние после сброса полей: нулевой сдвиг, направление страница подписывает
    // отдельным текстом «Сдвиг отсутствует» (не меткой истории «Совпадает»).
    private const string TimingDefaultTime = "0:00:00.000";
    private const string TimingZeroShift = "0:00:00.00";
    private const string TimingZeroMsText = "0 ms";
    private const string TimingZeroDirection = "Сдвиг отсутствует";

    private const string TimingResetButtonName = "ResetButton";
    private const string TimingClearHistoryButtonName = "ClearHistoryButton";

    /// <summary>
    /// Шаг timing-calculator: открывает страницу «Калькулятор сдвига» выбором пункта
    /// бокового меню (тег tool:timing_calculator), вводит две пары времён как
    /// пользователь, сверяет сдвиг для Aegisub, миллисекунды и направление с
    /// эталонными литералами, проверяет фиксацию в истории, подстановку из карточки,
    /// удаление, очистку и сброс полей. Снимок истории складывается до шага и
    /// возвращается в finally; в конце приложение возвращается на главную.
    /// </summary>
    private static async Task<string?> CheckTimingCalculatorAsync(
        Window window,
        MainPage mainPage,
        ISettingsManager settingsManager)
    {
        if (!mainPage.SelectNavItemForSelfTest(TimingCalculatorNavTag))
        {
            return $"пункт меню «{TimingCalculatorNavTag}» не найден в NavigationView";
        }

        TimingCalculatorPage? page = null;
        bool opened = await WaitUntilAsync(
            () =>
            {
                page = FindDescendant<TimingCalculatorPage>(window.Content);
                return page is not null && page.IsLoaded && IsHeaderTitle(mainPage, TimingCalculatorHeaderTitle);
            },
            NavigationTimeout);
        if (!opened || page is null)
        {
            return $"пункт меню «{TimingCalculatorNavTag}»: ожидалась страница TimingCalculatorPage " +
                $"с заголовком «{TimingCalculatorHeaderTitle}», фактически {ReadCurrentPageName(mainPage)} " +
                $"с заголовком «{ReadHeaderTitle(mainPage)}»";
        }

        string? checksError = null;
        string? homeError = null;
        try
        {
            checksError = await CheckTimingCalculatorCoreAsync(page, settingsManager);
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
    /// Снимает историю расчётов до шага, выполняет сценарий и в finally возвращает
    /// исходную историю в настройки и на страницу с проверкой размера и содержимого.
    /// </summary>
    private static async Task<string?> CheckTimingCalculatorCoreAsync(
        TimingCalculatorPage page,
        ISettingsManager settingsManager)
    {
        List<TimingHistoryEntry> original = TimingCalculatorPage.LoadHistory(settingsManager);
        string? error = null;
        try
        {
            error = await CheckTimingCalculatorScenarioAsync(page, settingsManager, original);
        }
        finally
        {
            string? restoreError = await RestoreTimingCalculatorHistoryAsync(page, settingsManager, original);
            if (restoreError is not null)
            {
                error = error is null ? restoreError : $"{error}; {restoreError}";
            }
        }

        return error;
    }

    /// <summary>
    /// Выполняет сценарий шага по порядку: исходное состояние истории, две пары
    /// времён с фиксацией в истории, нормализация компактной записи, клик по
    /// карточке истории, удаление записи, очистка истории и сброс полей.
    /// Останавливается на первой ошибке.
    /// </summary>
    private static async Task<string?> CheckTimingCalculatorScenarioAsync(
        TimingCalculatorPage page,
        ISettingsManager settingsManager,
        List<TimingHistoryEntry> original)
    {
        int originalCount = original.Count;

        // Исходное состояние списка: страница перечитывает историю из настроек
        // тем же путём, что при открытии (RestoreHistory).
        page.ReloadHistoryForSelfTest();
        page.UpdateLayout();
        if (page.HistoryItems.Count != originalCount || page.HistoryListCountForSelfTest != originalCount)
        {
            return $"история расчётов до проверок: ожидалось записей {originalCount} (снимок настроек), " +
                $"фактически на странице {page.HistoryItems.Count}, в списке {page.HistoryListCountForSelfTest}";
        }

        string? error = CheckTimingCalculatorHistoryVisibility(page, "до проверок", originalCount == 0);
        if (error is not null)
        {
            return error;
        }

        // Пара 1: положительный сдвиг, результат 2500 мс и 0:00:02.50 (сотые с усечением).
        page.EnterTimePairForSelfTest(TimingForwardBefore, TimingForwardAfter);
        error = await WaitForTimingCalculatorResultAsync(
            page,
            "пара «вперёд»",
            TimingForwardBefore,
            TimingForwardAfter,
            TimingForwardShift,
            TimingForwardMsText,
            TimingForwardDirection);
        if (error is not null)
        {
            return error;
        }

        // Фиксация в истории: страница не плодит подряд идущий дубль и не растёт
        // сверх лимита записей — ожидание учитывает оба штатных правила.
        bool duplicateHead = page.HistoryItems.Count > 0
            && string.Equals(page.HistoryItems[0].Before, TimingForwardBefore, StringComparison.Ordinal)
            && string.Equals(page.HistoryItems[0].After, TimingForwardAfter, StringComparison.Ordinal);
        int expectedAfterForward = duplicateHead
            ? originalCount
            : Math.Min(originalCount + 1, TimingCalculatorPage.MaxHistoryCount);
        page.RecordHistoryForSelfTest();
        error = await CheckTimingCalculatorHistoryAsync(
            page,
            settingsManager,
            "после фиксации пары «вперёд»",
            expectedAfterForward,
            TimingForwardBefore,
            TimingForwardAfter,
            TimingForwardShift,
            TimingForwardMs,
            TimingForwardDirection);
        if (error is not null)
        {
            return error;
        }

        // Пара 2: отрицательный сдвиг, другое направление и другая сотовая часть.
        page.EnterTimePairForSelfTest(TimingBackwardBefore, TimingBackwardAfter);
        error = await WaitForTimingCalculatorResultAsync(
            page,
            "пара «назад»",
            TimingBackwardBefore,
            TimingBackwardAfter,
            TimingBackwardShift,
            TimingBackwardMsText,
            TimingBackwardDirection);
        if (error is not null)
        {
            return error;
        }

        int countAfterForward = page.HistoryItems.Count;
        int expectedAfterBackward = Math.Min(countAfterForward + 1, TimingCalculatorPage.MaxHistoryCount);
        page.RecordHistoryForSelfTest();
        error = await CheckTimingCalculatorHistoryAsync(
            page,
            settingsManager,
            "после фиксации пары «назад»",
            expectedAfterBackward,
            TimingBackwardBefore,
            TimingBackwardAfter,
            TimingBackwardShift,
            TimingBackwardMs,
            TimingBackwardDirection);
        if (error is not null)
        {
            return error;
        }

        // Повторная фиксация той же пары не добавляет дубль подряд (правило RecordHistory).
        int countAfterBackward = page.HistoryItems.Count;
        page.RecordHistoryForSelfTest();
        if (page.HistoryItems.Count != countAfterBackward || page.HistoryListCountForSelfTest != countAfterBackward)
        {
            return $"история после повторной фиксации той же пары: ожидалось записей {countAfterBackward} без дубля; " +
                $"фактически на странице {page.HistoryItems.Count}, в списке {page.HistoryListCountForSelfTest}";
        }

        // Нормализация компактной записи Aegisub в полную маску тем же хуком ввода.
        page.EnterTimePairForSelfTest(TimingCompactBefore, TimingCompactAfter);
        error = await WaitForTimingCalculatorResultAsync(
            page,
            "компактная запись Aegisub",
            TimingBackwardBefore,
            TimingBackwardAfter,
            TimingBackwardShift,
            TimingBackwardMsText,
            TimingBackwardDirection);
        if (error is not null)
        {
            return error;
        }

        // Клик по карточке второй записи (пара «вперёд») подставляет её значения в поля.
        page.UpdateLayout();
        error = InvokeTimingCalculatorButton(page.HistoryCardButtonForSelfTest(1), "карточка истории");
        if (error is not null)
        {
            return error;
        }

        error = await WaitForTimingCalculatorResultAsync(
            page,
            "после клика по карточке истории",
            TimingForwardBefore,
            TimingForwardAfter,
            TimingForwardShift,
            TimingForwardMsText,
            TimingForwardDirection);
        if (error is not null)
        {
            return error;
        }

        if (page.HistoryItems.Count != countAfterBackward || page.HistoryListCountForSelfTest != countAfterBackward)
        {
            return $"клик по карточке истории изменил число записей: ожидалось {countAfterBackward}, " +
                $"фактически на странице {page.HistoryItems.Count}, в списке {page.HistoryListCountForSelfTest}";
        }

        // Удаление первой записи (пара «назад») кнопкой удаления в её карточке.
        page.UpdateLayout();
        error = InvokeTimingCalculatorButton(page.HistoryDeleteButtonForSelfTest(0), "удаление записи истории");
        if (error is not null)
        {
            return error;
        }

        error = await CheckTimingCalculatorHistoryAsync(
            page,
            settingsManager,
            "после удаления первой записи",
            countAfterBackward - 1,
            TimingForwardBefore,
            TimingForwardAfter,
            TimingForwardShift,
            TimingForwardMs,
            TimingForwardDirection);
        if (error is not null)
        {
            return error;
        }

        // Очистка истории: список пуст в настройках и на странице, видна заглушка.
        error = InvokeTimingCalculatorButton(
            page.FindButtonForSelfTest(TimingClearHistoryButtonName),
            "Очистить историю");
        if (error is not null)
        {
            return error;
        }

        bool cleared = await WaitUntilAsync(
            () => page.HistoryItems.Count == 0
                && page.HistoryListCountForSelfTest == 0
                && TimingCalculatorPage.LoadHistory(settingsManager).Count == 0,
            SettingsFieldTimeout);
        if (!cleared)
        {
            return "история после очистки: ожидалось записей 0; фактически на странице " +
                $"{page.HistoryItems.Count}, в списке {page.HistoryListCountForSelfTest}, " +
                $"в настройках {TimingCalculatorPage.LoadHistory(settingsManager).Count}";
        }

        error = CheckTimingCalculatorHistoryVisibility(page, "после очистки", true);
        if (error is not null)
        {
            return error;
        }

        // Сброс полей: нулевая маска и нулевой результат.
        error = InvokeTimingCalculatorButton(
            page.FindButtonForSelfTest(TimingResetButtonName),
            "Сбросить поля");
        if (error is not null)
        {
            return error;
        }

        return await WaitForTimingCalculatorResultAsync(
            page,
            "после сброса полей",
            TimingDefaultTime,
            TimingDefaultTime,
            TimingZeroShift,
            TimingZeroMsText,
            TimingZeroDirection);
    }

    /// <summary>
    /// Нажимает кнопку страницы штатным путём автоматизации: ButtonAutomationPeer.Invoke
    /// поднимает тот же Click, что и клик пользователя.
    /// </summary>
    private static string? InvokeTimingCalculatorButton(Button? button, string label)
    {
        if (button is null)
        {
            return $"кнопка «{label}» не найдена на странице калькулятора сдвига";
        }

        if (!button.IsEnabled)
        {
            return $"кнопка «{label}» недоступна";
        }

        new ButtonAutomationPeer(button).Invoke();
        return null;
    }

    /// <summary>
    /// Ждёт, пока поля и блоки результата совпадут с эталонными строками, и
    /// возвращает описание расхождения с фактическими значениями.
    /// </summary>
    private static async Task<string?> WaitForTimingCalculatorResultAsync(
        TimingCalculatorPage page,
        string label,
        string expectedBefore,
        string expectedAfter,
        string expectedShift,
        string expectedMsText,
        string expectedDirection)
    {
        bool ready = await WaitUntilAsync(
            () => string.Equals(page.TimeBeforeTextForSelfTest, expectedBefore, StringComparison.Ordinal)
                && string.Equals(page.TimeAfterTextForSelfTest, expectedAfter, StringComparison.Ordinal)
                && string.Equals(page.ResultTimeTextForSelfTest, expectedShift, StringComparison.Ordinal)
                && string.Equals(page.ResultMsTextForSelfTest, expectedMsText, StringComparison.Ordinal)
                && string.Equals(page.DirectionTextForSelfTest, expectedDirection, StringComparison.Ordinal),
            SettingsFieldTimeout);
        if (ready)
        {
            return null;
        }

        return $"{label}: ожидались поля «{expectedBefore}» и «{expectedAfter}», результат " +
            $"«{expectedShift}», «{expectedMsText}», направление «{expectedDirection}»; фактически поля " +
            $"«{page.TimeBeforeTextForSelfTest}» и «{page.TimeAfterTextForSelfTest}», результат " +
            $"«{page.ResultTimeTextForSelfTest}», «{page.ResultMsTextForSelfTest}», направление " +
            $"«{page.DirectionTextForSelfTest}»";
    }

    /// <summary>
    /// Проверяет историю после действия: число записей в HistoryItems, списке и
    /// настройках, а при непустой истории — поля первой записи и сохранённую копию.
    /// </summary>
    private static async Task<string?> CheckTimingCalculatorHistoryAsync(
        TimingCalculatorPage page,
        ISettingsManager settingsManager,
        string label,
        int expectedCount,
        string headBefore,
        string headAfter,
        string headShift,
        long headMs,
        string headDirection)
    {
        bool ready = await WaitUntilAsync(
            () => page.HistoryItems.Count == expectedCount
                && page.HistoryListCountForSelfTest == expectedCount
                && TimingCalculatorPage.LoadHistory(settingsManager).Count == expectedCount,
            SettingsFieldTimeout);
        if (!ready)
        {
            return $"история {label}: ожидалось записей {expectedCount}; фактически на странице " +
                $"{page.HistoryItems.Count}, в списке {page.HistoryListCountForSelfTest}, " +
                $"в настройках {TimingCalculatorPage.LoadHistory(settingsManager).Count}";
        }

        string? visibilityError = CheckTimingCalculatorHistoryVisibility(page, label, expectedCount == 0);
        if (visibilityError is not null)
        {
            return visibilityError;
        }

        if (expectedCount == 0)
        {
            return null;
        }

        string? pageError = CompareTimingCalculatorHistoryHead(
            page.HistoryItems,
            label,
            headBefore,
            headAfter,
            headShift,
            headMs,
            headDirection);
        if (pageError is not null)
        {
            return pageError;
        }

        return CompareTimingCalculatorHistoryHead(
            TimingCalculatorPage.LoadHistory(settingsManager),
            $"{label} (настройки)",
            headBefore,
            headAfter,
            headShift,
            headMs,
            headDirection);
    }

    /// <summary>
    /// Сверяет первую запись истории (новейшие первыми) с ожидаемыми полями записи.
    /// </summary>
    private static string? CompareTimingCalculatorHistoryHead(
        IReadOnlyList<TimingHistoryEntry> entries,
        string label,
        string expectedBefore,
        string expectedAfter,
        string expectedShift,
        long expectedMs,
        string expectedDirection)
    {
        if (entries.Count == 0)
        {
            return $"история {label}: список пуст, ожидалась первая запись {expectedBefore} → {expectedAfter}";
        }

        TimingHistoryEntry head = entries[0];
        if (!string.Equals(head.Before, expectedBefore, StringComparison.Ordinal)
            || !string.Equals(head.After, expectedAfter, StringComparison.Ordinal)
            || !string.Equals(head.ShiftAegisub, expectedShift, StringComparison.Ordinal)
            || head.ShiftMs != expectedMs
            || !string.Equals(head.Direction, expectedDirection, StringComparison.Ordinal))
        {
            return $"история {label}: первая запись не совпала; ожидалось «{expectedBefore} → {expectedAfter}», " +
                $"сдвиг «{expectedShift}», «{expectedMs} ms», «{expectedDirection}»; фактически " +
                $"«{head.Before} → {head.After}», сдвиг «{head.ShiftAegisub}», «{head.ShiftMsText}», «{head.Direction}»";
        }

        return null;
    }

    /// <summary>
    /// Проверяет согласованность видимости истории: при пустой истории видна
    /// заглушка, список скрыт, очистка недоступна; при непустой — наоборот.
    /// </summary>
    private static string? CheckTimingCalculatorHistoryVisibility(
        TimingCalculatorPage page,
        string label,
        bool expectEmpty)
    {
        if (page.EmptyHistoryTextVisibleForSelfTest == expectEmpty
            && page.HistoryListVisibleForSelfTest == !expectEmpty
            && page.ClearHistoryEnabledForSelfTest == !expectEmpty)
        {
            return null;
        }

        return $"история {label}: ожидались заглушка {(expectEmpty ? "видима" : "скрыта")}, " +
            $"список {(expectEmpty ? "скрыт" : "видим")}, очистка {(expectEmpty ? "недоступна" : "доступна")}; " +
            $"фактически заглушка {(page.EmptyHistoryTextVisibleForSelfTest ? "видима" : "скрыта")}, " +
            $"список {(page.HistoryListVisibleForSelfTest ? "видим" : "скрыт")}, " +
            $"очистка {(page.ClearHistoryEnabledForSelfTest ? "доступна" : "недоступна")}";
    }

    /// <summary>
    /// Возвращает снимок истории в настройки и перечитывает её на странице, затем
    /// проверяет размер и полное содержимое (порядок и поля записей).
    /// </summary>
    private static async Task<string?> RestoreTimingCalculatorHistoryAsync(
        TimingCalculatorPage page,
        ISettingsManager settingsManager,
        List<TimingHistoryEntry> original)
    {
        TimingCalculatorPage.SaveHistory(settingsManager, original);
        page.ReloadHistoryForSelfTest();
        bool restored = await WaitUntilAsync(
            () => TimingCalculatorPage.LoadHistory(settingsManager).Count == original.Count
                && page.HistoryItems.Count == original.Count
                && page.HistoryListCountForSelfTest == original.Count
                && TimingCalculatorHistoryMatches(page.HistoryItems, original),
            SettingsFieldTimeout);
        if (restored)
        {
            return null;
        }

        return $"история расчётов: исходное содержимое не вернулось; ожидалось записей {original.Count}, " +
            $"в настройках {TimingCalculatorPage.LoadHistory(settingsManager).Count}, на странице " +
            $"{page.HistoryItems.Count}, в списке {page.HistoryListCountForSelfTest}";
    }

    /// <summary>
    /// Сверяет список истории с исходным снимком: порядок и поля записей.
    /// </summary>
    private static bool TimingCalculatorHistoryMatches(
        IReadOnlyList<TimingHistoryEntry> actual,
        IReadOnlyList<TimingHistoryEntry> expected)
    {
        if (actual.Count != expected.Count)
        {
            return false;
        }

        for (int i = 0; i < expected.Count; i++)
        {
            if (!string.Equals(actual[i].Before, expected[i].Before, StringComparison.Ordinal)
                || !string.Equals(actual[i].After, expected[i].After, StringComparison.Ordinal)
                || !string.Equals(actual[i].ShiftAegisub, expected[i].ShiftAegisub, StringComparison.Ordinal)
                || actual[i].ShiftMs != expected[i].ShiftMs
                || !string.Equals(actual[i].Direction, expected[i].Direction, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }
}
