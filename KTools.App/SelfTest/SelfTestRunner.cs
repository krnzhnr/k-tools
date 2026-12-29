// -*- coding: utf-8 -*-
using KTools_App.Scripts;
using KTools_App.Services.Contracts;
using KTools_App.UI;

using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace KTools_App.SelfTest;

/// <summary>
/// Смоук-прогон на живом приложении: окно стартует по обычному пути, затем сценарий
/// ходит по вкладкам, сдаёт файлы в очередь тем же методом, что и дроп, и проверяет
/// пакетное добавление, очистку на лету и изоляцию очередей при смене скрипта.
/// Проверяет то, что не может проверить MSTest без XAML-хоста: жизненный цикл
/// кэшируемых страниц (Unloaded → Dispose → повторный вход) и фоновый анализ дорожек.
/// Включается аргументом <c>--selftest</c>; пишет JSON-отчёт и закрывает приложение.
/// </summary>
internal static partial class SelfTestRunner
{
    /// <summary>Аргумент командной строки, включающий смоук-прогон.</summary>
    public const string Flag = "--selftest";

    /// <summary>
    /// Флаг полного обхода настроек (все скрипты реестра).
    /// По умолчанию шаг settings-roundtrip идёт по представительному подмножеству.
    /// </summary>
    public const string FullFlag = "--selftest-full";

    /// <summary>
    /// Флаг режима микрозамеров реальных операций интерфейса (отчёт с медианами
    /// вместо проверок поведения). Взаимоисключающий с обычным смоуком: при
    /// наличии этого флага прогон идёт только по замерам.
    /// </summary>
    public const string PerfFlag = "--selftest-perf";

    private const string OutputArgumentPrefix = "--selftest-out=";
    private const string DefaultOutputFileName = "ktools-selftest.json";

    private static readonly TimeSpan StartupTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan NavigationTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(25);

    /// <summary>
    /// Пакет из пяти файлов зондируется параллельно: общий таймаут шага выше
    /// одиночного, иначе медленная машина краснела бы на честно работающем анализе.
    /// </summary>
    private static readonly TimeSpan BatchProbeTimeout = TimeSpan.FromSeconds(45);

    /// <summary>
    /// Ожидание построения вкладки настроек: дерево строится синхронно при открытии,
    /// запас нужен только на навигацию и очередь диспетчера.
    /// </summary>
    private static readonly TimeSpan SettingsUiTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Ожидание отражения переключённого значения в менеджере настроек: обработчики
    /// контролов пишут синхронно, запас нужен только на очередь диспетчера.
    /// </summary>
    private static readonly TimeSpan SettingsFieldTimeout = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Пауза после очистки очереди: зонды уже добавленных файлов успевают
    /// завершиться и попытаться записать результат в отцепленные элементы.
    /// </summary>
    private static readonly TimeSpan ClearSettleDelay = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Признак того, что текущий процесс запущен в режиме смоук-прогона.
    /// </summary>
    public static bool IsRequested =>
        Environment.GetCommandLineArgs()
            .Any(argument => argument.Equals(Flag, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Признак того, что запрошен полный обход настроек.
    /// </summary>
    public static bool IsFullRequested =>
        Environment.GetCommandLineArgs()
            .Any(argument => argument.Equals(FullFlag, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Признак того, что текущий процесс запущен в режиме микрозамеров.
    /// </summary>
    public static bool IsPerfRequested =>
        Environment.GetCommandLineArgs()
            .Any(argument => argument.Equals(PerfFlag, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Контекст зависимостей UI-слоя из корня композиции (передан в <see cref="TryStart"/>).
    /// Через него смоук создаёт окна и диалоги теми же зависимостями, что и рабочая панель.
    /// </summary>
    private static UiPageContext PageContext { get; set; } = null!;

    /// <summary>
    /// Планирует прогон на UI-потоке после старта окна. Вне режимов смоука и
    /// микрозамеров ничего не делает.
    /// </summary>
    /// <param name="window">Главное окно приложения.</param>
    /// <param name="registry">Реестр скриптов из корня композиции.</param>
    /// <param name="navigation">Служба навигации из корня композиции.</param>
    /// <param name="settingsManager">Менеджер настроек из корня композиции.</param>
    /// <param name="pageContext">Контекст зависимостей UI-слоя из корня композиции.</param>
    public static void TryStart(
        Window window,
        IScriptRegistry registry,
        INavigationService navigation,
        ISettingsManager settingsManager,
        UiPageContext pageContext)
    {
        PageContext = pageContext ?? throw new ArgumentNullException(nameof(pageContext));

        if (IsPerfRequested)
        {
            // Режим замеров важнее смоука: отчёт с медианами требует чистого
            // прохода по сценариям без проверок поведения.
            string perfOutputPath = ResolveOutputPath();
            window.DispatcherQueue.TryEnqueue(
                DispatcherQueuePriority.Low,
                () => _ = RunPerfAsync(window, registry, navigation, settingsManager, perfOutputPath));
            return;
        }

        if (!IsRequested)
        {
            return;
        }

        string outputPath = ResolveOutputPath();
        bool full = IsFullRequested;
        window.DispatcherQueue.TryEnqueue(
            DispatcherQueuePriority.Low,
            () => _ = RunAsync(window, registry, navigation, settingsManager, outputPath, full));
    }

    private static string ResolveOutputPath()
    {
        string? argument = Environment.GetCommandLineArgs()
            .FirstOrDefault(a => a.StartsWith(OutputArgumentPrefix, StringComparison.OrdinalIgnoreCase));

        if (argument is not null)
        {
            string path = argument[OutputArgumentPrefix.Length..].Trim('"');
            if (!string.IsNullOrWhiteSpace(path))
            {
                return path;
            }
        }

        return Path.Combine(Path.GetTempPath(), DefaultOutputFileName);
    }

    private static async Task RunAsync(
        Window window,
        IScriptRegistry registry,
        INavigationService navigation,
        ISettingsManager settingsManager,
        string outputPath,
        bool full)
    {
        var report = new SelfTestReport
        {
            StartedAtUtc = DateTimeOffset.UtcNow,
            ProcessId = Environment.ProcessId
        };

        try
        {
            MainPage? mainPage = null;
            bool started = await WaitUntilAsync(
                () =>
                {
                    mainPage = FindDescendant<MainPage>(window.Content);
                    return mainPage is not null;
                },
                StartupTimeout);

            if (!started || mainPage is null)
            {
                report.Fail("startup", "главная страница не появилась за отведённое время");
            }
            else
            {
                await RunScenariosAsync(window, mainPage, registry, navigation, settingsManager, report, full);
            }
        }
        catch (Exception ex)
        {
            report.Fail("unhandled", $"{ex.GetType().Name}: {ex.Message}");
        }

        report.FinishedAtUtc = DateTimeOffset.UtcNow;
        report.DurationMs = (long)(report.FinishedAtUtc - report.StartedAtUtc).TotalMilliseconds;

        WriteReport(outputPath, report);
        Application.Current.Exit();
    }

    private static async Task RunScenariosAsync(
        Window window,
        MainPage mainPage,
        IScriptRegistry registry,
        INavigationService navigation,
        ISettingsManager settingsManager,
        SelfTestReport report,
        bool full)
    {
        // Скрипт для смоука выбирается по принимаемым расширениям: список файлов
        // отбрасывает всё, чего нет в FileExtensions, и проба обязана пройти по-настоящему.
        var script = registry.Scripts.FirstOrDefault(
                s => s.FileExtensions.Contains(".wav", StringComparer.OrdinalIgnoreCase))
            ?? registry.Scripts.FirstOrDefault(s => s is ContainerConversionScript)
            ?? registry.Scripts.FirstOrDefault();
        if (script is null)
        {
            report.Fail("scripts", "реестр скриптов пуст");
            return;
        }

        await RunStepAsync(report, "tabs", () => CheckTabRoundTripAsync(window, mainPage, navigation, script));
        await RunStepAsync(report, "drop-probe", () => CheckDropAndProbeAsync(window, navigation, script));
        await RunStepAsync(report, "batch-drop", () => CheckBatchDropAsync(window, navigation, script));
        await RunStepAsync(report, "batch-filter", () => CheckBatchFilterAsync(window, navigation, script));
        await RunStepAsync(report, "batch-tabs", () => CheckBatchTabsAsync(window, mainPage, navigation, script));
        await RunStepAsync(report, "batch-clear", () => CheckBatchClearAsync(window, navigation, script));
        await RunStepAsync(report, "script-switch", () => CheckScriptSwitchAsync(window, registry, navigation, script));
        await RunStepAsync(report, "output-dir-persist", () => CheckOutputDirPersistAsync(window, registry, navigation, settingsManager, script));

        var settingsOutcome = new SettingsRoundTripOutcome();
        await RunStepAsync(
            report,
            "settings-roundtrip",
            () => CheckSettingsRoundTripAsync(window, registry, navigation, settingsManager, script, full, settingsOutcome),
            () => $"ok: скриптов {settingsOutcome.Scripts}, полей {settingsOutcome.Fields}, " +
                $"пропусков {settingsOutcome.Skipped}, проверок видимости {settingsOutcome.Visibility}, " +
                $"прямых фиксаций текста {settingsOutcome.TextFallbacks}, " +
                $"прямых восстановлений чисел {settingsOutcome.RestoreFallbacks}");
        await RunStepAsync(report, "home-nav", () => CheckHomeNavigationAsync(window, mainPage, registry, script));
        await RunStepAsync(report, "settings-page", () => CheckSettingsPageAsync(window, mainPage, settingsManager));
        await RunStepAsync(report, "settings-fields", () => CheckSettingsFieldsAsync(window, mainPage, settingsManager));
        await RunStepAsync(report, "timing-calculator", () => CheckTimingCalculatorAsync(window, mainPage, settingsManager));
        await RunStepAsync(report, "subtitle-preview", () => CheckSubtitlePreviewAsync(registry, settingsManager));
        await RunStepAsync(report, "log-page", () => CheckLogPageAsync(window, mainPage));
        await RunStepAsync(report, "dependencies-page", () => CheckDependenciesPageAsync(window, mainPage));
        var workPanelControlsOutcome = new WorkPanelControlsOutcome();
        await RunStepAsync(
            report,
            "workpanel-controls",
            () => CheckWorkPanelControlsAsync(window, mainPage, navigation, settingsManager, script, workPanelControlsOutcome),
            () => workPanelControlsOutcome.Summary);
        var windowsDialogsOutcome = new WindowsDialogsOutcome();
        await RunStepAsync(
            report,
            "windows-dialogs",
            () => CheckWindowsDialogsAsync(window, mainPage, windowsDialogsOutcome),
            () => windowsDialogsOutcome.Summary);
        var negativeOutcome = new NegativeOutcome();
        await RunStepAsync(
            report,
            "negative",
            () => CheckNegativeAsync(window, mainPage, navigation, registry, settingsManager, script, negativeOutcome),
            () => negativeOutcome.Summary);
    }
}
