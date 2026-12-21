// -*- coding: utf-8 -*-
using KTools_App.Core;
using KTools_App.Services.Contracts;
using KTools_App.UI.Pages;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;

namespace KTools_App.SelfTest;

internal static partial class SelfTestRunner
{
    private const string HomeNavTag = "home";
    private const string LogsNavTag = "logs";
    private const string DependenciesNavTag = "dependencies";
    private const string TimingCalculatorNavTag = "tool:timing_calculator";
    private const string ScriptNavTagPrefix = "script:";

    // Заголовки, которые MainPage выставляет в шапке при переходе по пунктам меню
    // (Navigate и UpdateHeader); эталоны для проверки видимого HeaderTitle.
    // ResolvePageTitle для журнала даёт «Журнал», но шапка показывает «Логи».
    private const string HomeHeaderTitle = "KTools";
    private const string LogsHeaderTitle = "Логи";
    private const string DependenciesHeaderTitle = "Компоненты";
    private const string TimingCalculatorHeaderTitle = "Калькулятор сдвига";

    private static readonly string[] HomeCardHosts =
    {
        "VideoGridView",
        "AudioGridView",
        "ContainersGridView",
        "SubtitlesGridView",
        "NetworkGridView",
        "ToolsGridView"
    };

    /// <summary>
    /// Шаг home-nav: реальными кликами проверяет навигацию главной страницы —
    /// нажатие карточек скриптов (ButtonAutomationPeer) и выбор пунктов бокового
    /// меню (NavigationView). Каждая проверяемая страница открывается из главной,
    /// после чего возврат на главную идёт пунктом меню «Главная»; цикл повторяется
    /// дважды, чтобы кэшируемые страницы прошли Unloaded и повторный вход.
    /// </summary>
    private static async Task<string?> CheckHomeNavigationAsync(
        Window window,
        MainPage mainPage,
        IScriptRegistry registry,
        AbstractScript script)
    {
        mainPage.NavigateToHomeExternally();
        bool homeOpened = await WaitUntilAsync(
            () => FindDescendant<HomePage>(window.Content) is not null,
            NavigationTimeout);
        if (!homeOpened)
        {
            return $"переход на главную: ожидалась страница HomePage, фактически {ReadCurrentPageName(mainPage)}";
        }

        string? cardsError = await CheckHomeCardsAsync(window, mainPage, registry);
        if (cardsError is not null)
        {
            return cardsError;
        }

        string scriptTag = $"{ScriptNavTagPrefix}{script.Name}";
        for (int pass = 1; pass <= 2; pass++)
        {
            string? error = await CheckNavPageRoundTripAsync<LogPage>(
                window, mainPage, LogsNavTag, LogsHeaderTitle);
            if (error is not null)
            {
                return $"проход {pass}: {error}";
            }

            error = await CheckNavPageRoundTripAsync<DependencySetupPage>(
                window, mainPage, DependenciesNavTag, DependenciesHeaderTitle);
            if (error is not null)
            {
                return $"проход {pass}: {error}";
            }

            error = await CheckNavPageRoundTripAsync<TimingCalculatorPage>(
                window, mainPage, TimingCalculatorNavTag, TimingCalculatorHeaderTitle);
            if (error is not null)
            {
                return $"проход {pass}: {error}";
            }

            error = await CheckScriptNavRoundTripAsync(window, mainPage, scriptTag, script);
            if (error is not null)
            {
                return $"проход {pass}: {error}";
            }
        }

        return null;
    }

    /// <summary>
    /// Проверяет карточки HomePage: по одной карточке из каждой непустой категории
    /// нажимается кнопкой карточки, затем ожидается WorkPanel с соответствующим
    /// скриптом и возврат на главную пунктом бокового меню.
    /// </summary>
    private static async Task<string?> CheckHomeCardsAsync(
        Window window,
        MainPage mainPage,
        IScriptRegistry registry)
    {
        foreach (string hostName in HomeCardHosts)
        {
            HomePage? home = null;
            bool ready = await WaitUntilAsync(
                () =>
                {
                    home = FindDescendant<HomePage>(window.Content);
                    if (home is null)
                    {
                        return false;
                    }

                    home.UpdateLayout();
                    return home.CategoryCardsForSelfTest().Count > 0;
                },
                NavigationTimeout);
            if (!ready || home is null)
            {
                return $"карточки HomePage не построились для категории {hostName}: " +
                    $"фактически {ReadCurrentPageName(mainPage)}";
            }

            (string Host, Button Button, ScriptInfo Info)? card = null;
            AbstractScript? expected = null;
            foreach (var candidate in home.CategoryCardsForSelfTest())
            {
                if (!string.Equals(candidate.Host, hostName, StringComparison.Ordinal))
                {
                    continue;
                }

                AbstractScript? resolved = registry.GetScriptByName(candidate.Info.Name);
                if (resolved is null)
                {
                    // Синтетическая карточка без скрипта реестра (калькулятор сдвига).
                    continue;
                }

                card = candidate;
                expected = resolved;
                break;
            }

            if (card is null || expected is null)
            {
                // Пустая категория или в ней только карточки без скриптов реестра.
                continue;
            }

            string? clickError = InvokeCardButton(card.Value.Button);
            if (clickError is not null)
            {
                return $"карточка «{card.Value.Info.Name}» ({hostName}): {clickError}";
            }

            WorkPanel? panel = await WaitForActiveScriptAsync(window, expected);
            if (panel is null)
            {
                return $"карточка «{card.Value.Info.Name}» ({hostName}): ожидалась панель WorkPanel " +
                    $"со скриптом «{expected.Name}», фактически {ReadCurrentPageName(mainPage)} " +
                    $"с заголовком «{ReadHeaderTitle(mainPage)}»";
            }

            string? backError = await ClickNavHomeAsync(window, mainPage);
            if (backError is not null)
            {
                return $"возврат с карточки «{card.Value.Info.Name}» ({hostName}): {backError}";
            }
        }

        return null;
    }

    /// <summary>
    /// Нажимает кнопку карточки штатным путём автоматизации: ButtonAutomationPeer.Invoke
    /// поднимает тот же Click, что и клик пользователя.
    /// </summary>
    private static string? InvokeCardButton(Button button)
    {
        if (!button.IsEnabled)
        {
            return "кнопка карточки недоступна";
        }

        new ButtonAutomationPeer(button).Invoke();
        return null;
    }

    /// <summary>
    /// Выбирает пункт меню, проверяет открытие ожидаемой страницы с заголовком
    /// и возвращается на главную пунктом меню «Главная».
    /// </summary>
    private static async Task<string?> CheckNavPageRoundTripAsync<TPage>(
        Window window,
        MainPage mainPage,
        string tag,
        string expectedTitle)
        where TPage : Page
    {
        if (!mainPage.SelectNavItemForSelfTest(tag))
        {
            return $"пункт меню «{tag}» не найден в NavigationView";
        }

        TPage? page = null;
        bool opened = await WaitUntilAsync(
            () =>
            {
                page = FindDescendant<TPage>(window.Content);
                return page is not null && IsHeaderTitle(mainPage, expectedTitle);
            },
            NavigationTimeout);
        if (!opened || page is null)
        {
            return $"пункт меню «{tag}»: ожидалась страница {typeof(TPage).Name} с заголовком «{expectedTitle}», " +
                $"фактически {ReadCurrentPageName(mainPage)} с заголовком «{ReadHeaderTitle(mainPage)}»";
        }

        return await ClickNavHomeAsync(window, mainPage);
    }

    /// <summary>
    /// Выбирает пункт меню скрипта, ждёт WorkPanel с этим скриптом и возвращается
    /// на главную пунктом меню «Главная».
    /// </summary>
    private static async Task<string?> CheckScriptNavRoundTripAsync(
        Window window,
        MainPage mainPage,
        string tag,
        AbstractScript script)
    {
        if (!mainPage.SelectNavItemForSelfTest(tag))
        {
            return $"пункт меню «{tag}» не найден в NavigationView";
        }

        WorkPanel? panel = await WaitForActiveScriptAsync(window, script);
        if (panel is null)
        {
            return $"пункт меню «{tag}»: ожидалась панель WorkPanel со скриптом «{script.Name}», " +
                $"фактически {ReadCurrentPageName(mainPage)} с заголовком «{ReadHeaderTitle(mainPage)}»";
        }

        bool titled = await WaitUntilAsync(
            () => IsHeaderTitle(mainPage, script.Name),
            NavigationTimeout);
        if (!titled)
        {
            return $"пункт меню «{tag}»: ожидался заголовок «{script.Name}», " +
                $"фактически «{ReadHeaderTitle(mainPage)}»";
        }

        return await ClickNavHomeAsync(window, mainPage);
    }

    /// <summary>
    /// Возвращается на главную выбором пункта «Главная» и ждёт HomePage с заголовком шапки.
    /// </summary>
    private static async Task<string?> ClickNavHomeAsync(Window window, MainPage mainPage)
    {
        if (!mainPage.SelectNavItemForSelfTest(HomeNavTag))
        {
            return $"пункт меню «{HomeNavTag}» не найден в NavigationView";
        }

        HomePage? home = null;
        bool opened = await WaitUntilAsync(
            () =>
            {
                home = FindDescendant<HomePage>(window.Content);
                return home is not null && IsHeaderTitle(mainPage, HomeHeaderTitle);
            },
            NavigationTimeout);
        if (opened && home is not null)
        {
            return null;
        }

        return $"пункт меню «{HomeNavTag}»: ожидалась страница HomePage с заголовком «{HomeHeaderTitle}», " +
            $"фактически {ReadCurrentPageName(mainPage)} с заголовком «{ReadHeaderTitle(mainPage)}»";
    }

    private static bool IsHeaderTitle(MainPage mainPage, string expected)
        => string.Equals(ReadHeaderTitle(mainPage), expected, StringComparison.Ordinal);

    private static string ReadHeaderTitle(MainPage mainPage)
        => mainPage.HeaderTitleTextForSelfTest;

    private static string ReadCurrentPageName(MainPage mainPage)
        => mainPage.ContentPageNameForSelfTest;
}
