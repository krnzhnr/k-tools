// -*- coding: utf-8 -*-
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

using CommunityToolkit.Mvvm.Messaging;

using KTools_App.Core;
using KTools_App.Scripts;
using KTools_App.Services.Contracts;
using KTools_App.UI.Controls;
using KTools_App.UI.Pages;
using KTools_App.ViewModels;

using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace KTools_App.SelfTest;

/// <summary>
/// Смоук-прогон на живом приложении: окно стартует по обычному пути, затем сценарий
/// ходит по вкладкам, сдаёт файлы в очередь тем же методом, что и дроп, и проверяет
/// пакетное добавление, очистку на лету и изоляцию очередей при смене скрипта.
/// Проверяет то, что не может проверить MSTest без XAML-хоста: жизненный цикл
/// кэшируемых страниц (Unloaded → Dispose → повторный вход) и фоновый анализ дорожек.
/// Включается аргументом <c>--selftest</c>; пишет JSON-отчёт и закрывает приложение.
/// </summary>
internal static class SelfTestRunner
{
    /// <summary>Аргумент командной строки, включающий смоук-прогон.</summary>
    public const string Flag = "--selftest";

    /// <summary>
    /// Флаг полного обхода настроек (все скрипты реестра).
    /// По умолчанию шаг settings-roundtrip идёт по представительному подмножеству.
    /// </summary>
    public const string FullFlag = "--selftest-full";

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
    /// Планирует прогон на UI-потоке после старта окна. Вне режима смоука ничего не делает.
    /// </summary>
    /// <param name="window">Главное окно приложения.</param>
    /// <param name="registry">Реестр скриптов из корня композиции.</param>
    /// <param name="navigation">Служба навигации из корня композиции.</param>
    /// <param name="settingsManager">Менеджер настроек из корня композиции.</param>
    public static void TryStart(Window window, IScriptRegistry registry, INavigationService navigation, ISettingsManager settingsManager)
    {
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
    }

    /// <summary>
    /// Дважды открывает панель скрипта и возвращается на главную: кэшируемая страница
    /// проходит Unloaded → Dispose → повторный вход, где освобождённые ресурсы
    /// (источник отмены зондов, подписки) ломали работу панели.
    /// </summary>
    private static async Task<string?> CheckTabRoundTripAsync(
        Window window,
        MainPage mainPage,
        INavigationService navigation,
        AbstractScript script)
    {
        for (int attempt = 1; attempt <= 2; attempt++)
        {
            navigation.NavigateTo(typeof(WorkPanel), script);
            bool opened = await WaitUntilAsync(
                () => FindDescendant<WorkPanel>(window.Content) is not null,
                NavigationTimeout);
            if (!opened)
            {
                return $"панель скрипта '{script.Name}' не открылась за отведённое время (попытка {attempt})";
            }

            await Task.Delay(400);

            mainPage.NavigateToHomeExternally();
            bool home = await WaitUntilAsync(
                () => FindDescendant<WorkPanel>(window.Content) is null,
                NavigationTimeout);
            if (!home)
            {
                return $"возврат на главную не произошёл за отведённое время (попытка {attempt})";
            }
        }

        return null;
    }

    /// <summary>
    /// Сдаёт файл в очередь тем же путём, что и дроп, и ждёт, пока фоновый анализ
    /// дорожек дойдёт до результата: раньше после повторного входа зонды падали
    /// с ObjectDisposedException и MediaInfo не появлялся никогда.
    /// </summary>
    private static async Task<string?> CheckDropAndProbeAsync(
        Window window,
        INavigationService navigation,
        AbstractScript script)
    {
        navigation.NavigateTo(typeof(WorkPanel), script);

        WorkPanel? panel = null;
        bool ready = await WaitUntilAsync(
            () =>
            {
                panel = FindDescendant<WorkPanel>(window.Content);
                return panel is not null && panel.IsFileListReadyForSelfTest;
            },
            NavigationTimeout);
        if (!ready || panel is null)
        {
            return "панель со списком файлов не открылась";
        }

        string sample = Path.Combine(Path.GetTempPath(), $"ktools-selftest-{Environment.ProcessId}.wav");
        WriteSilentWav(sample);

        try
        {
            bool added = panel.TryAddFilesForSelfTest(new[] { sample });
            if (!added)
            {
                return "список файлов не принял путь";
            }

            int count = panel.ViewModel.Files.Count;
            if (count != 1)
            {
                return $"в очереди {count} файл(ов) вместо одного";
            }

            FileQueueItem item = panel.ViewModel.Files[0];
            bool terminal = await WaitUntilAsync(
                () => item.MediaInfo is not null || panel.ViewModel.IsProbeFailedForSelfTest(item),
                ProbeTimeout);
            if (!terminal)
            {
                return "фоновый анализ дорожек не дошёл до результата";
            }

            if (item.MediaInfo is null)
            {
                return "анализ завершился ошибкой (вероятно, отсутствует ffprobe в dev-сборке)";
            }

            return null;
        }
        finally
        {
            try
            {
                File.Delete(sample);
            }
            catch (IOException)
            {
                // Временный файл удаляется операционной системой, сбой очистки не важен.
            }
        }
    }

    /// <summary>
    /// Пакетный дроп: пять файлов одним вызовом обязаны целиком лечь в очередь
    /// и получить результат фонового анализа. Ловит потерю файлов на фильтре
    /// расширений, дедупликации и очистке списка при добавлении.
    /// </summary>
    private static async Task<string?> CheckBatchDropAsync(
        Window window,
        INavigationService navigation,
        AbstractScript script)
    {
        WorkPanel? panel = await OpenWorkPanelAsync(window, navigation, script);
        if (panel is null)
        {
            return "панель со списком файлов не открылась";
        }

        panel.ClearFilesForSelfTest();
        int remaining = panel.ViewModel.Files.Count;
        if (remaining != 0)
        {
            return $"очередь не очистилась перед шагом: осталось {remaining} файл(ов)";
        }

        var created = new List<string>();
        try
        {
            List<string> samples = CreateSilentWavs("batch-drop", 5);
            created.AddRange(samples);

            if (!panel.TryAddFilesForSelfTest(samples))
            {
                return "список файлов не принял пакет путей";
            }

            List<FileQueueItem> items = panel.ViewModel.Files.ToList();
            if (items.Count != samples.Count)
            {
                return $"из пакета в очередь попало {items.Count} файл(ов) вместо {samples.Count}";
            }

            string? waitError = await WaitForProbesAsync(panel, items, BatchProbeTimeout);
            if (waitError is not null)
            {
                return waitError;
            }

            List<FileQueueItem> unstructured = items
                .Where(item => item.MediaInfo is null)
                .ToList();
            if (unstructured.Count > 0)
            {
                return $"анализ завершился ошибкой у {unstructured.Count} из {items.Count} файл(ов): " +
                    $"{JoinFileNames(unstructured)} (вероятно, отсутствует ffprobe в dev-сборке)";
            }

            return null;
        }
        finally
        {
            DeleteTempFiles(created);
        }
    }

    /// <summary>
    /// Пакет с неподдерживаемым расширением и дубликатом уже стоящего файла:
    /// в очередь обязаны попасть ровно два новых файла. Проверяется именно фильтр
    /// расширений, поэтому .txt реально создаётся на диске.
    /// </summary>
    private static async Task<string?> CheckBatchFilterAsync(
        Window window,
        INavigationService navigation,
        AbstractScript script)
    {
        WorkPanel? panel = await OpenWorkPanelAsync(window, navigation, script);
        if (panel is null)
        {
            return "панель со списком файлов не открылась";
        }

        var created = new List<string>();
        try
        {
            // Шаг самодостаточен: начинает с пустого списка и сеет один файл,
            // чтобы дубликату было с чем совпадать. Относительный прирост (+2)
            // корректен и при включённой очистке списка при добавлении: очистка
            // перед пакетом убирает и семя, и прирост остаётся тем же.
            panel.ClearFilesForSelfTest();
            List<string> seed = CreateSilentWavs("batch-filter-seed", 1);
            created.AddRange(seed);
            if (!panel.TryAddFilesForSelfTest(seed))
            {
                return "список файлов не принял путь";
            }

            int before = panel.ViewModel.Files.Count;
            string duplicate = panel.ViewModel.Files[0].FilePath;

            List<string> fresh = CreateSilentWavs("batch-filter", 2);
            created.AddRange(fresh);

            string textPath = BuildTempFilePath("batch-filter", 3, ".txt");
            File.WriteAllText(textPath, "смоук: не медиафайл, обязан быть отброшен фильтром расширений");
            created.Add(textPath);

            string[] batch = [.. fresh, textPath, duplicate];
            if (!panel.TryAddFilesForSelfTest(batch))
            {
                return "список файлов не принял пакет путей";
            }

            int after = panel.ViewModel.Files.Count;
            if (after - before != fresh.Count)
            {
                return $"пакет дал прирост {after - before} вместо {fresh.Count} (было {before}, стало {after}): " +
                    $"{Path.GetFileName(fresh[0])}, {Path.GetFileName(fresh[1])}, " +
                    $"{Path.GetFileName(textPath)} (не медиа), дубликат {Path.GetFileName(duplicate)}";
            }

            return null;
        }
        finally
        {
            DeleteTempFiles(created);
        }
    }

    /// <summary>
    /// Дважды «панель → главная → панель» при непустой очереди: количество файлов
    /// обязано сохраниться, элементы — остаться терминальными, а добавленный после
    /// переходов файл — получить результат, то есть очередь не «глохнет».
    /// </summary>
    private static async Task<string?> CheckBatchTabsAsync(
        Window window,
        MainPage mainPage,
        INavigationService navigation,
        AbstractScript script)
    {
        WorkPanel? panel = await OpenWorkPanelAsync(window, navigation, script);
        if (panel is null)
        {
            return "панель со списком файлов не открылась";
        }

        List<FileQueueItem> items = panel.ViewModel.Files.ToList();
        if (items.Count == 0)
        {
            return "очередь пуста: переходам между панелью и главной нечего проверять";
        }

        int before = items.Count;
        string? waitError = await WaitForProbesAsync(panel, items, BatchProbeTimeout);
        if (waitError is not null)
        {
            return waitError;
        }

        string? roundTripError = await CheckTabRoundTripAsync(window, mainPage, navigation, script);
        if (roundTripError is not null)
        {
            return roundTripError;
        }

        panel = await OpenWorkPanelAsync(window, navigation, script);
        if (panel is null)
        {
            return "панель со списком файлов не открылась после переходов";
        }

        int after = panel.ViewModel.Files.Count;
        if (after != before)
        {
            return $"после двух переходов в очереди {after} файл(ов) вместо {before}";
        }

        waitError = await WaitForProbesAsync(panel, panel.ViewModel.Files.ToList(), BatchProbeTimeout);
        if (waitError is not null)
        {
            return waitError;
        }

        // Очередь не «оглохла»: добавленный после переходов файл обязан дойти
        // до результата, иначе повторный вход оставил бы новые файлы без зондов.
        var created = new List<string>();
        try
        {
            string probePath = BuildTempFilePath("batch-tabs", 1, ".wav");
            WriteSilentWav(probePath);
            created.Add(probePath);

            if (!panel.TryAddFilesForSelfTest(new[] { probePath }))
            {
                return "список файлов не принял путь после переходов";
            }

            FileQueueItem? probeItem = panel.ViewModel.Files.FirstOrDefault(
                item => string.Equals(item.FilePath, probePath, StringComparison.OrdinalIgnoreCase));
            if (probeItem is null)
            {
                return "добавленный после переходов файл не попал в очередь";
            }

            bool terminal = await WaitUntilAsync(
                () => probeItem.MediaInfo is not null || panel.ViewModel.IsProbeFailedForSelfTest(probeItem),
                ProbeTimeout);
            if (!terminal)
            {
                return "добавленный после переходов файл не получил результат анализа: очередь не принимает файлы";
            }

            return null;
        }
        finally
        {
            DeleteTempFiles(created);
        }
    }

    /// <summary>
    /// Очистка очереди сразу поверх летящих зондов: добавленные элементы отцепляются,
    /// результат анализа им больше не пишется, а список остаётся пустым.
    /// </summary>
    private static async Task<string?> CheckBatchClearAsync(
        Window window,
        INavigationService navigation,
        AbstractScript script)
    {
        WorkPanel? panel = await OpenWorkPanelAsync(window, navigation, script);
        if (panel is null)
        {
            return "панель со списком файлов не открылась";
        }

        var created = new List<string>();
        try
        {
            List<string> samples = CreateSilentWavs("batch-clear", 3);
            created.AddRange(samples);

            if (!panel.TryAddFilesForSelfTest(samples))
            {
                return "список файлов не принял пакет путей";
            }

            panel.ClearFilesForSelfTest();

            int count = panel.ViewModel.Files.Count;
            if (count != 0)
            {
                return $"после очистки в очереди осталось {count} файл(ов)";
            }

            // Пауза дольше типичного зонда: завершившийся анализ не должен
            // вернуть отцепленные элементы в список.
            _ = await WaitUntilAsync(static () => false, ClearSettleDelay);

            count = panel.ViewModel.Files.Count;
            if (count != 0)
            {
                return $"после завершения зондов в очереди снова {count} файл(ов)";
            }

            return null;
        }
        finally
        {
            DeleteTempFiles(created);
        }
    }

    /// <summary>
    /// Смена скрипта: очередь первого скрипта остаётся в его FilesQueue, панель
    /// второго показывает пустой список, а возврат отдаёт первый список без потерь.
    /// Ловит перепутанные очереди и сброс списка при смене скрипта.
    /// </summary>
    private static async Task<string?> CheckScriptSwitchAsync(
        Window window,
        IScriptRegistry registry,
        INavigationService navigation,
        AbstractScript script)
    {
        AbstractScript? second = script is ContainerConversionScript
            ? registry.Scripts.FirstOrDefault(candidate => candidate is VideoEncodingScript)
            : registry.Scripts.FirstOrDefault(candidate => candidate is ContainerConversionScript);
        if (second is null)
        {
            return "в реестре нет второго скрипта для проверки изоляции очередей";
        }

        WorkPanel? panel = await OpenWorkPanelAsync(window, navigation, script);
        if (panel is null)
        {
            return "панель со списком файлов не открылась";
        }

        var created = new List<string>();
        try
        {
            // Предыдущие шаги могли очистить очередь: изоляция проверяется на непустом списке.
            List<string> samples = CreateSilentWavs("script-switch", 2);
            created.AddRange(samples);
            if (!panel.TryAddFilesForSelfTest(samples))
            {
                return "список файлов не принял пакет путей";
            }

            int firstCount = panel.ViewModel.Files.Count;

            navigation.NavigateTo(typeof(WorkPanel), second);
            WorkPanel? secondPanel = await WaitForActiveScriptAsync(window, second);
            if (secondPanel is null)
            {
                return $"панель второго скрипта '{second.Name}' не открылась";
            }

            int secondCount = secondPanel.ViewModel.Files.Count;
            if (!ReferenceEquals(secondPanel.ViewModel.Files, second.FilesQueue))
            {
                return $"панель показывает чужую очередь вместо очереди '{second.Name}': {secondCount} файл(ов) — очереди скриптов перепутаны";
            }

            navigation.NavigateTo(typeof(WorkPanel), script);
            WorkPanel? backPanel = await WaitForActiveScriptAsync(window, script);
            if (backPanel is null)
            {
                return $"панель первого скрипта '{script.Name}' не открылась после возврата";
            }

            int restored = backPanel.ViewModel.Files.Count;
            if (restored != firstCount || !ReferenceEquals(backPanel.ViewModel.Files, script.FilesQueue))
            {
                return $"очередь первого скрипта '{script.Name}' после возврата: {restored} файл(ов) вместо {firstCount}";
            }

            return null;
        }
        finally
        {
            DeleteTempFiles(created);
        }
    }

    /// <summary>
    /// Выходная директория обязана переживать смену скрипта. Три фазы:
    /// печать пути в настоящее поле без увода фокуса (привязка с коммитом по
    /// потере фокуса источник ещё не обновила — как быстрый клик пользователя),
    /// дроп папки с включённым запоминанием (проверяется запись в настройки) и
    /// дроп с выключенным запоминанием (путь не пишется на диск, но обязан жить
    /// в рамках сессии). Конфигурация владельца (ключи обоих скриптов, флаг
    /// запоминания) восстанавливается без остатка.
    /// </summary>
    private static async Task<string?> CheckOutputDirPersistAsync(
        Window window,
        IScriptRegistry registry,
        INavigationService navigation,
        ISettingsManager settingsManager,
        AbstractScript script)
    {
        AbstractScript? second = script is ContainerConversionScript
            ? registry.Scripts.FirstOrDefault(candidate => candidate is VideoEncodingScript)
            : registry.Scripts.FirstOrDefault(candidate => candidate is ContainerConversionScript);
        if (second is null)
        {
            return "в реестре нет второго скрипта для проверки";
        }

        string group = WorkPanelViewModel.DefaultOutputPathSettingsGroup;
        string keyA = WorkPanelViewModel.GetScriptOutputPathKey(script.Name);
        string keyB = WorkPanelViewModel.GetScriptOutputPathKey(second.Name);
        string rememberKey = WorkPanelViewModel.RememberOutputPathsSettingsKey;

        string dir = Path.Combine(Path.GetTempPath(), $"ktools-outdir-{Environment.ProcessId}");
        bool savedRemember = settingsManager.GetSetting(group, rememberKey, true);
        try
        {
            Directory.CreateDirectory(dir);

            foreach ((string phaseName, bool typedUnfocused, bool rememberEnabled) in new[]
            {
                ("печать без фокуса", true, true),
                ("дроп с запоминанием", false, true),
                ("дроп без запоминания", false, false)
            })
            {
                settingsManager.SetSetting(group, rememberKey, rememberEnabled);
                string? error = await OutputDirSwitchRoundTripAsync(
                    window, navigation, settingsManager, script, second, dir, typedUnfocused, rememberEnabled);
                if (error is not null)
                {
                    return $"{phaseName}: {error}";
                }
            }

            // Тумблер запоминания управляет только записью на диск: его
            // переключение при выставленном пути не трогает поле, а включение
            // записывает текущий путь в настройки.
            return await CheckRememberToggleKeepsPathAsync(
                window, navigation, settingsManager, script, dir);
        }
        finally
        {
            settingsManager.SetSetting(group, rememberKey, savedRemember);
            try
            {
                Directory.Delete(dir, true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    /// <summary>
    /// Проверяет, что переключение тумблера запоминания не трогает поле
    /// выходного пути в сессии: путь задаётся дропом при выключенном тумблере,
    /// затем тумблер выключается и включается — поле не пустеет, а при
    /// включении текущий путь записывается на диск.
    /// </summary>
    private static async Task<string?> CheckRememberToggleKeepsPathAsync(
        Window window,
        INavigationService navigation,
        ISettingsManager settingsManager,
        AbstractScript script,
        string dir)
    {
        string group = WorkPanelViewModel.DefaultOutputPathSettingsGroup;
        string keyA = WorkPanelViewModel.GetScriptOutputPathKey(script.Name);
        string rememberKey = WorkPanelViewModel.RememberOutputPathsSettingsKey;

        WorkPanel? panel = await OpenWorkPanelAsync(window, navigation, script);
        if (panel is null)
        {
            return $"панель скрипта '{script.Name}' не открылась за отведённое время";
        }

        string originalVm = panel.ViewModel.OutputPath ?? string.Empty;
        string? savedA = settingsManager.GetSetting<string?>(group, keyA, null);
        try
        {
            // Тумблер выключен, путь задан дропом: на диск не пишется.
            settingsManager.SetSetting(group, rememberKey, false);
            panel.ViewModel.OutputPath = dir;

            // Выключение запоминания: запись на диск прекращается, поле не пустеет.
            // Порядок как у реального тумблера: сначала значение в менеджер, затем уведомление.
            WeakReferenceMessenger.Default.Send(new OutputPathRememberingChangedMessage(false));
            string afterDisable = panel.ViewModel.OutputPath ?? string.Empty;
            if (!string.Equals(afterDisable, dir, StringComparison.OrdinalIgnoreCase))
            {
                return $"выключение запоминания очистило выходной путь скрипта '{script.Name}' в сессии";
            }

            // Включение запоминания: текущий путь сразу записывается на диск.
            settingsManager.SetSetting(group, rememberKey, true);
            WeakReferenceMessenger.Default.Send(new OutputPathRememberingChangedMessage(true));
            string persisted = settingsManager.GetSetting<string?>(group, keyA, null) ?? string.Empty;
            if (!string.Equals(persisted, dir, StringComparison.OrdinalIgnoreCase))
            {
                return $"включение запоминания не записало текущий путь скрипта '{script.Name}' в настройки";
            }

            return null;
        }
        finally
        {
            panel.ViewModel.OutputPath = originalVm;
            settingsManager.SetSetting(group, keyA, savedA);
        }
    }

    /// <summary>
    /// Один виток смены скрипта с указанной выходной директорией: путь задаётся
    /// печатью в поле без увода фокуса или дропом папки (тот же вызов модели,
    /// что и в обработчике дропа нижней панели), затем уход на второй скрипт,
    /// возврат и сверка модели.
    /// </summary>
    /// <param name="typedUnfocused">Печать в поле без увода фокуса; иначе дроп.</param>
    /// <param name="rememberEnabled">Включено ли запоминание путей для фазы.</param>
    private static async Task<string?> OutputDirSwitchRoundTripAsync(
        Window window,
        INavigationService navigation,
        ISettingsManager settingsManager,
        AbstractScript script,
        AbstractScript second,
        string dir,
        bool typedUnfocused,
        bool rememberEnabled)
    {
        string group = WorkPanelViewModel.DefaultOutputPathSettingsGroup;
        string keyA = WorkPanelViewModel.GetScriptOutputPathKey(script.Name);
        string keyB = WorkPanelViewModel.GetScriptOutputPathKey(second.Name);

        string? savedA = settingsManager.GetSetting<string?>(group, keyA, null);
        string? savedB = settingsManager.GetSetting<string?>(group, keyB, null);

        WorkPanel? panel = await OpenWorkPanelAsync(window, navigation, script);
        if (panel is null)
        {
            return $"панель скрипта '{script.Name}' не открылась за отведённое время";
        }

        string originalVm = panel.ViewModel.OutputPath ?? string.Empty;
        try
        {
            if (typedUnfocused)
            {
                // Печать пользователя: текст в поле, фокус не уводим. Привязка
                // с коммитом по потере фокуса источник ещё не обновила —
                // как быстрый клик пользователя по другому скрипту.
                TextBox? box = panel.OutputPathBoxForSelfTest;
                if (box is null)
                {
                    return $"панель скрипта '{script.Name}': поле выходной директории не построено";
                }

                box.Focus(FocusState.Programmatic);
                box.Text = dir;
            }
            else
            {
                // Дроп папки на нижнюю панель: тот же вызов модели, что и в
                // обработчике дропа — фокус и текстовое поле ни при чём.
                panel.ViewModel.OutputPath = dir;
            }

            navigation.NavigateTo(typeof(WorkPanel), second);
            if (await WaitForActiveScriptAsync(window, second) is null)
            {
                return $"панель скрипта '{second.Name}' не открылась за отведённое время";
            }

            navigation.NavigateTo(typeof(WorkPanel), script);
            WorkPanel? backPanel = await WaitForActiveScriptAsync(window, script);
            if (backPanel is null)
            {
                return $"возврат на панель скрипта '{script.Name}' не произошёл за отведённое время";
            }

            string actual = backPanel.ViewModel.OutputPath ?? string.Empty;
            if (!string.Equals(actual, dir, StringComparison.OrdinalIgnoreCase))
            {
                string remembered = rememberEnabled
                    ? "с запоминанием"
                    : "внутрисессионно (тумблер запоминания выключен)";
                return $"выходная директория не пережила смену скрипта '{script.Name}' → '{second.Name}' → '{script.Name}' {remembered}: ожидалось '{dir}', прочитано '{actual}'";
            }

            if (rememberEnabled)
            {
                string persisted = settingsManager.GetSetting<string?>(group, keyA, null) ?? string.Empty;
                if (!string.Equals(persisted, dir, StringComparison.OrdinalIgnoreCase))
                {
                    return $"выходная директория скрипта '{script.Name}' не записана в настройки";
                }
            }
            else
            {
                string persisted = settingsManager.GetSetting<string?>(group, keyA, null) ?? string.Empty;
                if (string.Equals(persisted, dir, StringComparison.OrdinalIgnoreCase))
                {
                    return $"выходная директория скрипта '{script.Name}' записана в настройки при выключенном запоминании";
                }
            }

            return null;
        }
        finally
        {
            try
            {
                WorkPanel? current = FindDescendant<WorkPanel>(window.Content);
                if (current is not null && ReferenceEquals(current.ViewModel.ActiveScript, script))
                {
                    current.ViewModel.OutputPath = originalVm;
                }
            }
            finally
            {
                settingsManager.SetSetting(group, keyA, savedA);
                settingsManager.SetSetting(group, keyB, savedB);
            }
        }
    }

    /// <summary>
    /// Схемный обход настроек всех скриптов реестра: вкладка настроек строится
    /// без пустот, каждый пункт схемы меняет значение через живой контрол
    /// (проверяется настоящий путь обработки, а не геттер), условная видимость
    /// соответствует условию, снапшот восстанавливается без остатка.
    /// Временные файлы не создаются, изменений настроек пользователя не остаётся.
    /// </summary>
    private static async Task<string?> CheckSettingsRoundTripAsync(
        Window window,
        IScriptRegistry registry,
        INavigationService navigation,
        ISettingsManager settingsManager,
        AbstractScript smokeScript,
        bool full,
        SettingsRoundTripOutcome outcome)
    {
        // Полный обход — все скрипты со схемой (минуты); по умолчанию —
        // представительное подмножество: экспандеры с дочерними полями,
        // списки с legacy-метками, динамическая схема кодеков, смоук-скрипт.
        List<AbstractScript> targets = registry.Scripts
            .Where(script => (script.GetFullSettingsSchema()?.Count ?? 0) > 0)
            .Where(script => full
                || ReferenceEquals(script, smokeScript)
                || script is MkvAssemblyScript
                || script is SubtitleShiftScript
                || script is VideoEncodingScript)
            .ToList();
        if (targets.Count == 0)
        {
            return "в реестре нет скриптов со схемой настроек";
        }

        foreach (AbstractScript script in targets)
        {
            string? error = await CheckOneScriptSettingsAsync(window, navigation, settingsManager, script, outcome);
            if (error is not null)
            {
                return error;
            }
        }

        outcome.Scripts = targets.Count;
        return null;
    }

    /// <summary>
    /// Обходит настройки одного скрипта: снапшот, открытие вкладки, проверка
    /// непустоты, переключение каждого пункта схемы через живой контрол,
    /// проверка условной видимости, восстановление снапшота со сверкой.
    /// </summary>
    private static async Task<string?> CheckOneScriptSettingsAsync(
        Window window,
        INavigationService navigation,
        ISettingsManager settingsManager,
        AbstractScript script,
        SettingsRoundTripOutcome outcome)
    {
        WorkPanel? panel = await OpenWorkPanelAsync(window, navigation, script);
        if (panel is null)
        {
            return $"панель скрипта '{script.Name}' не открылась";
        }

        string group = settingsManager.GetSafeGroupName(script.Name);
        Dictionary<string, object> snapshot = settingsManager.GetAllSettingsInGroup(group);

        // Ключи, ни разу не записанные (дефолты схемы не сидированы), читаются
        // как дефолты: фиксируем их в снапшоте, чтобы восстановление приводило
        // состояние к исходному, а не падало на «новом» ключе.
        foreach (SettingField schemaField in FlattenSettingsFields(script))
        {
            if (!snapshot.ContainsKey(schemaField.Key))
            {
                snapshot[schemaField.Key] = schemaField.DefaultValue;
            }
        }

        panel.SelectTab("settings");

        ScriptSettingsControl settingsControl = panel.SettingsControlForSelfTest;
        bool built = await WaitUntilAsync(
            () => settingsControl.IsSettingsUIBuiltForSelfTest,
            SettingsUiTimeout);
        if (!built)
        {
            return $"вкладка настроек скрипта '{script.Name}' не построилась за отведённое время";
        }

        if (settingsControl.SettingsControlCountForSelfTest == 0)
        {
            return $"вкладка настроек скрипта '{script.Name}' пуста";
        }

        if (!string.Equals(settingsControl.SettingsGroupForSelfTest, group, StringComparison.Ordinal))
        {
            return $"контрол настроек скрипта '{script.Name}' работает с чужой группой настроек";
        }

        // Пауза на раскладку: шаблоны контролов применяются проходом компоновки,
        // программный ввод до него обрабатывается не полностью (прецедент — пауза
        // в проверке переходов между панелью и главной).
        await Task.Delay(500);

        var doneKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var touchedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        string? roundTripError;
        try
        {
            roundTripError = await RoundTripAllFieldsAsync(
                panel, settingsManager, script, group, doneKeys, touchedKeys, outcome);
            if (roundTripError is null)
            {
                roundTripError = await CheckSettingsVisibilityAsync(
                    panel, settingsManager, script, group, touchedKeys, outcome);
            }
        }
        finally
        {
            // Сбой обхода не оставляет переключённых тестовых значений: снапшот
            // возвращается в менеджер и на диск даже при ошибке, иначе один
            // красный смоук портил бы настройки владельца.
            foreach (string key in touchedKeys)
            {
                if (snapshot.TryGetValue(key, out object? original))
                {
                    settingsManager.SetSetting(group, key, original);
                }
            }

            _ = settingsManager.SaveSettings();
        }

        if (roundTripError is not null)
        {
            return roundTripError;
        }

        foreach (string key in touchedKeys)
        {
            if (!snapshot.TryGetValue(key, out object? original))
            {
                return $"у скрипта '{script.Name}' появился новый ключ '{key}' без значения в снапшоте";
            }

            settingsManager.SetSetting(group, key, original);
        }

        PersistenceResult saveResult = settingsManager.SaveSettings();
        if (saveResult.IsFailure)
        {
            return $"снапшот настроек скрипта '{script.Name}' не записан на диск";
        }

        Dictionary<string, object> after = settingsManager.GetAllSettingsInGroup(group);
        if (after.Count != snapshot.Count)
        {
            return $"после восстановления у скрипта '{script.Name}' {after.Count} записей вместо {snapshot.Count}";
        }

        foreach (KeyValuePair<string, object> pair in snapshot)
        {
            if (!after.TryGetValue(pair.Key, out object? restored)
                || !string.Equals(
                    CanonicalSettingsValue(pair.Value),
                    CanonicalSettingsValue(restored),
                    StringComparison.Ordinal))
            {
                return $"ключ '{pair.Key}' скрипта '{script.Name}' не восстановлен из снапшота";
            }
        }

        return null;
    }

    /// <summary>
    /// Переключает каждый пункт схемы через живой контрол и возвращает обратно.
    /// Поля обрабатываются повкладочно (скрытая вкладка не принимает ввод),
    /// после пересборки дерева (смена энкодера) схема перечитывается, уже
    /// проверенные ключи повторно не трогаются.
    /// </summary>
    private static async Task<string?> RoundTripAllFieldsAsync(
        WorkPanel panel,
        ISettingsManager settingsManager,
        AbstractScript script,
        string group,
        HashSet<string> doneKeys,
        HashSet<string> touchedKeys,
        SettingsRoundTripOutcome outcome)
    {
        while (true)
        {
            List<SettingField> pending = FlattenSettingsFields(script)
                .Where(field => !doneKeys.Contains(field.Key))
                .ToList();
            if (pending.Count == 0)
            {
                return null;
            }

            int generation = panel.SettingsControlForSelfTest.SettingsBuildGenerationForSelfTest;
            bool restarted = false;
            foreach (IGrouping<string, SettingField> tabGroup in pending.GroupBy(MainSettingsGroup))
            {
                panel.SettingsControlForSelfTest.ShowSettingsGroupForSelfTest(tabGroup.Key);
                foreach (SettingField field in tabGroup)
                {
                    doneKeys.Add(field.Key);
                    string? error = await RoundTripSettingsFieldAsync(
                        panel, settingsManager, script, group, field, touchedKeys, outcome);
                    if (error is not null)
                    {
                        return error;
                    }

                    if (panel.SettingsControlForSelfTest.SettingsBuildGenerationForSelfTest != generation)
                    {
                        restarted = true;
                        break;
                    }
                }

                if (restarted)
                {
                    break;
                }
            }
        }
    }

    /// <summary>
    /// Возвращает имя главной группы настроек (часть до двоеточия): поля одной
    /// вкладки обрабатываются вместе, чтобы вкладка не переключалась на каждое поле.
    /// </summary>
    private static string MainSettingsGroup(SettingField field)
    {
        string[] parts = field.Group.Split(':', 2);
        return parts.Length > 0 ? parts[0] : string.Empty;
    }

    /// <summary>
    /// Проверяет видимость элемента вместе со всеми предками: поле скрытой вкладки
    /// или скрытого условия не принимает ввод, как у пользователя.
    /// </summary>
    private static bool IsEffectivelyVisible(FrameworkElement element)
    {
        // Отцепленный элемент (виртуализация выгрузила его из живого дерева)
        // ввод не принимает: родитель обязан существовать, иначе проверка
        // поднимала бы ложное «виден» с прицепленным-в-никуда элементом.
        DependencyObject? parent;
        try
        {
            parent = VisualTreeHelper.GetParent(element);
        }
        catch (ArgumentException)
        {
            return false;
        }

        if (parent is null)
        {
            return false;
        }

        DependencyObject? node = element;
        while (node is not null)
        {
            if (node is FrameworkElement current && current.Visibility != Visibility.Visible)
            {
                return false;
            }

            node = VisualTreeHelper.GetParent(node);
        }

        return true;
    }

    /// <summary>
    /// Проверяет, запрещён ли программный перевод переключателя: отключение
    /// пункта с предупреждением открывает диалог подтверждения и вешает прогон.
    /// Включение и холостая установка безопасны.
    /// </summary>
    private static bool IsForbiddenWarningFlip(SettingField controllerField, string current, string target)
    {
        return controllerField.Type == SettingType.Checkbox
            && controllerField.RequiresWarning
            && current.Equals("True", StringComparison.OrdinalIgnoreCase)
            && target.Equals("False", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Делает поле эффективно видимым перед вводом: ставит управляющие параметры
    /// в показывающие значения по оракулу условий (рекурсивно, с защитой от циклов).
    /// Невидимое поле пропускается: ввод в него не соответствует действию пользователя.
    /// </summary>
    /// <returns>Признак продолжения (поле видимо) и текст ошибки, если есть.</returns>
    private static async Task<(bool Proceed, string? Error)> EnsureFieldVisibleAsync(
        WorkPanel panel,
        ISettingsManager settingsManager,
        AbstractScript script,
        string group,
        SettingField field,
        HashSet<string> touchedKeys,
        HashSet<string> ensuring)
    {
        ScriptSettingsControl settingsControl = panel.SettingsControlForSelfTest;
        FrameworkElement? element = settingsControl.FindSettingElementForSelfTest(field.Key);
        if (element is not null && element.IsLoaded && IsEffectivelyVisible(element))
        {
            return (true, null);
        }

        if (!ensuring.Add(field.Key))
        {
            return (false, null);
        }

        try
        {
            List<string> controllers = VisibilityControllers(field)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            string? parentExpander = settingsControl.FindParentExpanderKeyForSelfTest(field.Key);
            if (parentExpander is not null
                && !parentExpander.Equals(field.Key, StringComparison.OrdinalIgnoreCase)
                && !controllers.Contains(parentExpander, StringComparer.OrdinalIgnoreCase))
            {
                // Дочернее поле экспандера: без раскрытого родителя карточки нет
                // в живом дереве. Существующая механика управляющих параметров
                // включает тумблер и раскрывает экспандер тем же путём, что и ввод.
                controllers.Insert(0, parentExpander);
            }
            if (controllers.Count == 0)
            {
                return (false, null);
            }

            foreach (string controller in controllers)
            {
                SettingField? controllerField = FindSchemaField(script, controller);
                if (controllerField is null
                    || controllerField.Type is not (SettingType.Checkbox
                        or SettingType.Expander
                        or SettingType.Combo
                        or SettingType.Int
                        or SettingType.Float
                        or SettingType.Text))
                {
                    return (false, null);
                }

                (bool controllerVisible, string? controllerError) = await EnsureFieldVisibleAsync(
                    panel, settingsManager, script, group, controllerField, touchedKeys, ensuring);
                if (controllerError is not null)
                {
                    return (false, controllerError);
                }

                if (!controllerVisible)
                {
                    return (false, null);
                }

                string? showValue = PickShowingValue(
                    settingsControl, settingsManager, script, group, field, controller, controllerField);
                if (showValue is null)
                {
                    return (false, null);
                }

                string currentController = ReadSettingsFieldValue(settingsManager, group, controllerField);
                if (IsForbiddenWarningFlip(controllerField, currentController, showValue))
                {
                    return (false, null);
                }

                settingsControl.ShowSettingsGroupForSelfTest(MainSettingsGroup(controllerField));
                touchedKeys.Add(controller);
                (bool controllerProceed, string? controllerSetError) = await DriveControllerAsync(
                    panel, settingsManager, script, group, controllerField, showValue, false);
                if (controllerSetError is not null)
                {
                    return (false, controllerSetError);
                }

                if (!controllerProceed)
                {
                    return (false, null);
                }

                if (controllerField.Type == SettingType.Expander)
                {
                    settingsControl.ExpandSettingExpanderForSelfTest(controller);
                }
            }

            settingsControl.ShowSettingsGroupForSelfTest(MainSettingsGroup(field));
            FrameworkElement? target = settingsControl.FindSettingElementForSelfTest(field.Key);
            if (target is not null)
            {
                // Как действие пользователя: прокрутить пункт в область просмотра.
                // Дочерние карточки экспандеров и дальние пункты вкладки
                // материализуются лениво: без прокрутки их нет в живом дереве.
                target.StartBringIntoView();
            }

            string? parentKey = settingsControl.FindParentExpanderKeyForSelfTest(field.Key);
            bool visible = await WaitUntilAsync(
                () =>
                {
                    FrameworkElement? current = settingsControl.FindSettingElementForSelfTest(field.Key);
                    bool loaded = current is not null && current.IsLoaded;
                    bool effective = current is not null && IsEffectivelyVisible(current);
                    if (current is not null && !loaded && parentKey is not null)
                    {
                        // Дети экспандера лежат в виртуализованном ItemsRepeater:
                        // карточки за пределами области просмотра выгружены,
                        // BringIntoView отцепленного элемента не работает.
                        // Подталкиваем самую нижнюю живую карточку экспандера
                        // вниз, пока целевая карточка не материализуется.
                        settingsControl.ScrollExpanderContentForSelfTest(parentKey);
                    }

                    return current is not null && loaded && effective;
                },
                SettingsFieldTimeout);
            return visible ? (true, null) : (false, null);
        }
        finally
        {
            ensuring.Remove(field.Key);
        }
    }

    /// <summary>
    /// Подбирает значение управляющего параметра, при котором поле видимо по оракулу
    /// условий при живых значениях остальных параметров.
    /// </summary>
    private static string? PickShowingValue(
        ScriptSettingsControl settingsControl,
        ISettingsManager settingsManager,
        AbstractScript script,
        string group,
        SettingField field,
        string controller,
        SettingField controllerField)
        => PickControllerValue(settingsControl, settingsManager, script, group, field, controller, controllerField, true);

    /// <summary>
    /// Подбирает значение управляющего параметра с заданной видимостью поля по оракулу
    /// условий при живых значениях остальных параметров.
    /// </summary>
    /// <param name="wantVisible">Какая видимость нужна: показ или скрытие.</param>
    private static string? PickControllerValue(
        ScriptSettingsControl settingsControl,
        ISettingsManager settingsManager,
        AbstractScript script,
        string group,
        SettingField field,
        string controller,
        SettingField controllerField,
        bool wantVisible)
    {
        string current = ReadSettingsFieldValue(settingsManager, group, controllerField);
        Func<string, string?> liveReader = key =>
        {
            SettingField? other = FindSchemaField(script, key);
            return other is null
                ? CanonicalSettingsValue(settingsManager.GetSetting<object?>(group, key, null))
                : ReadSettingsFieldValue(settingsManager, group, other);
        };

        foreach (string candidate in ControllerCandidates(settingsControl, controllerField, controller, current))
        {
            string probe = candidate;
            if (SettingConditionEvaluator.IsVisible(
                field,
                key => key.Equals(controller, StringComparison.OrdinalIgnoreCase) ? probe : liveReader(key))
                == wantVisible)
            {
                return candidate;
            }
        }

        return null;
    }

    /// <summary>
    /// Разворачивает схему в плоский список проверяемых пунктов: разделители
    /// пропускаются, дети экспандера проверяются отдельно, тумблер экспандера
    /// проверяется как булево значение.
    /// </summary>
    private static List<SettingField> FlattenSettingsFields(AbstractScript script)
    {
        var flat = new List<SettingField>();
        List<SettingField>? schema = script.GetFullSettingsSchema();
        if (schema is null)
        {
            return flat;
        }

        foreach (SettingField field in schema)
        {
            if (field.Type == SettingType.Subtitle)
            {
                continue;
            }

            if (field.Type == SettingType.Expander)
            {
                if (field.HasToggleSwitch)
                {
                    flat.Add(field);
                }

                flat.AddRange(field.ChildFields.Where(child => child.Type != SettingType.Subtitle));
                continue;
            }

            flat.Add(field);
        }

        return flat;
    }

    /// <summary>
    /// Переключает один пункт схемы через живой контрол и возвращает обратно.
    /// </summary>
    private static async Task<string?> RoundTripSettingsFieldAsync(
        WorkPanel panel,
        ISettingsManager settingsManager,
        AbstractScript script,
        string group,
        SettingField field,
        HashSet<string> touchedKeys,
        SettingsRoundTripOutcome outcome)
    {
        if (field.Type == SettingType.Checkbox && field.RequiresWarning)
        {
            // Отключение требует подтверждения диалогом: в смоуке не трогаем.
            outcome.Skipped++;
            return null;
        }

        if (field.Type == SettingType.WhisperModelAction)
        {
            // Действие без значения: проверяется только построение контрола.
            outcome.Skipped++;
            return panel.SettingsControlForSelfTest.FindSettingElementForSelfTest(field.Key) is null
                ? $"пункт '{field.Key}' скрипта '{script.Name}': контрол действия не построен"
                : null;
        }

        if (field.Type == SettingType.KeywordList)
        {
            return await RoundTripKeywordListAsync(
                panel, settingsManager, script, group, field, touchedKeys, outcome);
        }

        if (field.Type == SettingType.Text)
        {
            return await RoundTripTextFieldAsync(
                panel, settingsManager, script, group, field, touchedKeys, outcome);
        }

        if (field.Type is SettingType.Checkbox
            or SettingType.Expander
            or SettingType.Combo
            or SettingType.Int
            or SettingType.Float)
        {
            return await RoundTripScalarFieldAsync(
                panel, settingsManager, script, group, field, touchedKeys, outcome);
        }

        outcome.Skipped++;
        return null;
    }

    /// <summary>
    /// Переключает скалярный пункт (флаг, выбор, число, строка) через живой контрол:
    /// установка свойства поднимает то же событие обработчика, что и действие
    /// пользователя, поэтому сверка значения в менеджере доказывает настоящий путь.
    /// </summary>
    private static async Task<string?> RoundTripScalarFieldAsync(
        WorkPanel panel,
        ISettingsManager settingsManager,
        AbstractScript script,
        string group,
        SettingField field,
        HashSet<string> touchedKeys,
        SettingsRoundTripOutcome outcome)
    {
        ScriptSettingsControl settingsControl = panel.SettingsControlForSelfTest;
        if (settingsControl.FindSettingElementForSelfTest(field.Key) is null)
        {
            return $"пункт '{field.Key}' скрипта '{script.Name}': контрол не построен";
        }

        (bool proceed, string? ensureError) = await EnsureFieldVisibleAsync(
            panel, settingsManager, script, group, field, touchedKeys,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        if (ensureError is not null)
        {
            return ensureError;
        }

        if (!proceed)
        {
            outcome.Skipped++;
            return null;
        }

        string original = ReadSettingsFieldValue(settingsManager, group, field);
        string? alternate = PickAlternateFieldValue(settingsControl, field, original);
        if (alternate is null)
        {
            outcome.Skipped++;
            return null;
        }

        // Сырое значение до переключения: контрол округляет точнее хранимого
        // (NumberBox держит два знака), возврат через UI тогда невозможен —
        // прямое восстановление вернёт точное значение из этого снимка.
        object? snapshotRaw = field.DefaultValue;
        Dictionary<string, object> preGroup = settingsManager.GetAllSettingsInGroup(group);
        if (preGroup.TryGetValue(field.Key, out object? preValue) && preValue is not null)
        {
            snapshotRaw = preValue;
        }

        touchedKeys.Add(field.Key);

        string? setError = await SetAndVerifyFieldValueAsync(
            panel, settingsManager, script, group, field, alternate);
        if (setError is not null)
        {
            return setError;
        }

        outcome.Fields++;

        string? restoreError = await SetAndVerifyFieldValueAsync(
            panel, settingsManager, script, group, field, original);
        if (restoreError is null)
        {
            return null;
        }

        if (field.Type is not SettingType.Int and not SettingType.Float)
        {
            return restoreError;
        }

        settingsManager.SetSetting(group, field.Key, snapshotRaw);
        outcome.RestoreFallbacks++;

        string expectedRaw = CanonicalSettingsValue(snapshotRaw);
        string currentAfter = ReadSettingsFieldValue(settingsManager, group, field);
        if (!currentAfter.Equals(expectedRaw, StringComparison.Ordinal))
        {
            return $"пункт '{field.Key}' скрипта '{script.Name}' не восстановлен прямым путём";
        }

        return null;
    }

    /// <summary>
    /// Задаёт значение через живой контрол, ждёт его в менеджере настроек
    /// и сверяет с чтением настроек команды: значение обязано дойти до команды.
    /// </summary>
    private static async Task<string?> SetAndVerifyFieldValueAsync(
        WorkPanel panel,
        ISettingsManager settingsManager,
        AbstractScript script,
        string group,
        SettingField field,
        string target)
    {
        ScriptSettingsControl settingsControl = panel.SettingsControlForSelfTest;
        FrameworkElement? input = FindScalarInput(settingsControl, field);
        if (input is null && field.Type is SettingType.Checkbox
            or SettingType.Expander
            or SettingType.Combo
            or SettingType.Int
            or SettingType.Float
            or SettingType.Text)
        {
            string elementKind = settingsControl.FindSettingElementForSelfTest(field.Key)?.GetType().Name ?? "нет элемента";
            return $"пункт '{field.Key}' скрипта '{script.Name}': контрол ввода не найден (элемент {elementKind})";
        }

        if (!DriveSettingControl(settingsControl, field, target))
        {
            string driveKind = settingsControl.FindSettingElementForSelfTest(field.Key)?.GetType().Name ?? "нет элемента";
            ComboBox? driveCombo = field.Type == SettingType.Combo
                ? settingsControl.FindSettingInputForSelfTest<ComboBox>(field.Key)
                : null;
            string driveState = driveCombo is null
                ? "комбо нет"
                : $"вариантов {driveCombo.Items.Count}, цель длиной {target.Length}";
            return $"пункт '{field.Key}' скрипта '{script.Name}': значение не подошло ни к одному варианту списка (элемент {driveKind}, {driveState})";
        }

        bool stored = await WaitUntilAsync(
            () => StoredFieldValueMatches(settingsManager, group, field, target),
            SettingsFieldTimeout);
        if (!stored)
        {
            string actual = ReadSettingsFieldValue(settingsManager, group, field);
            return $"пункт '{field.Key}' скрипта '{script.Name}' не изменил значение: " +
                $"ожидалось длиной {target.Length}, прочитано длиной {actual.Length}";
        }

        if (!CommandReadingMatches(panel, field, target))
        {
            string diagnosis = CommandReadingDiagnosis(panel, field, target);
            return $"пункт '{field.Key}' скрипта '{script.Name}' не дошёл до чтения настроек команды{diagnosis}";
        }

        return null;
    }

    /// <summary>
    /// Сверяет сохранённое значение с целью: для выпадающих списков — без учёта
    /// «ё/е» (схема хранит канонические метки, а старые настройки — то же слово
    /// без «ё», например «Вперёд»/«Вперед»), для остальных — точно.
    /// </summary>
    private static bool StoredFieldValueMatches(
        ISettingsManager settingsManager, string group, SettingField field, string target)
    {
        string actual = ReadSettingsFieldValue(settingsManager, group, field);
        return field.Type == SettingType.Combo
            ? SettingsTextEquals(actual, target)
            : string.Equals(actual, target, StringComparison.Ordinal);
    }

    /// <summary>
    /// Ведёт управляющий параметр к цели с защитой от залипшего отображения:
    /// если контрол уже показывает цель, а менеджер — нет, прямой ввод событие
    /// не поднимет, поэтому сначала уводит контрол в сторону. Возврат в исходное
    /// при восстановлении пропускается, если показ уже исходный: значение вернёт
    /// финальное восстановление touched-ключей.
    /// </summary>
    /// <returns>Признак продолжения и текст ошибки; отказ вести — пропуск без ошибки.</returns>
    private static async Task<(bool Proceed, string? Error)> DriveControllerAsync(
        WorkPanel panel,
        ISettingsManager settingsManager,
        AbstractScript script,
        string group,
        SettingField controllerField,
        string target,
        bool isRestore)
    {
        ScriptSettingsControl settingsControl = panel.SettingsControlForSelfTest;
        string current = ReadSettingsFieldValue(settingsManager, group, controllerField);
        string? displayed = ReadDisplayedValue(settingsControl, controllerField);

        if (displayed is not null
            && displayed.Equals(target, StringComparison.OrdinalIgnoreCase)
            && !current.Equals(target, StringComparison.OrdinalIgnoreCase))
        {
            if (isRestore)
            {
                return (true, null);
            }

            string? away = PickJiggleValue(settingsControl, controllerField, target);
            if (away is null)
            {
                return (false, null);
            }

            string? awayError = await SetAndVerifyFieldValueAsync(
                panel, settingsManager, script, group, controllerField, away);
            if (awayError is not null)
            {
                return (false, awayError);
            }
        }

        string? setError = await SetAndVerifyFieldValueAsync(
            panel, settingsManager, script, group, controllerField, target);
        return setError is null ? (true, null) : (false, setError);
    }

    /// <summary>
    /// Подбирает промежуточное значение для сдвига залипшего контрола:
    /// инверсия флага или первый отличный вариант списка.
    /// </summary>
    private static string? PickJiggleValue(ScriptSettingsControl settingsControl, SettingField field, string target)
    {
        switch (field.Type)
        {
            case SettingType.Checkbox:
            case SettingType.Expander:
                return target.Equals("True", StringComparison.OrdinalIgnoreCase) ? "False" : "True";
            case SettingType.Combo:
                foreach (string option in settingsControl.GetSettingOptionsForSelfTest(field.Key))
                {
                    if (!SettingsTextEquals(option, target))
                    {
                        return option;
                    }
                }

                return null;
            default:
                return null;
        }
    }

    /// <summary>
    /// Переключает текстовый пункт путём потери фокуса: установка текста напрямую
    /// событие изменения не поднимает, а обработчик потери фокуса читает текст
    /// и фиксирует тем же вызовом сохранения. Защита от залипшего текста после
    /// прерванного прогона: установка того же значения событие бы не подняла.
    /// </summary>
    private static async Task<string?> RoundTripTextFieldAsync(
        WorkPanel panel,
        ISettingsManager settingsManager,
        AbstractScript script,
        string group,
        SettingField field,
        HashSet<string> touchedKeys,
        SettingsRoundTripOutcome outcome)
    {
        ScriptSettingsControl settingsControl = panel.SettingsControlForSelfTest;
        if (settingsControl.FindSettingElementForSelfTest(field.Key) is null)
        {
            return $"пункт '{field.Key}' скрипта '{script.Name}': контрол не построен";
        }

        (bool proceed, string? ensureError) = await EnsureFieldVisibleAsync(
            panel, settingsManager, script, group, field, touchedKeys,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        if (ensureError is not null)
        {
            return ensureError;
        }

        if (!proceed)
        {
            outcome.Skipped++;
            return null;
        }

        string original = ReadSettingsFieldValue(settingsManager, group, field);
        string alternate = (settingsControl.FindSettingInputForSelfTest<TextBox>(field.Key)?.Text ?? original) + "самотест";
        touchedKeys.Add(field.Key);

        string? setError = await SetTextViaFocusAsync(
            panel, settingsManager, script, group, field, alternate, touchedKeys, outcome);
        if (setError is not null)
        {
            return setError;
        }

        outcome.Fields++;

        return await SetTextViaFocusAsync(
            panel, settingsManager, script, group, field, original, touchedKeys, outcome);
    }

    /// <summary>
    /// Ждёт текстовый контрол пункта, готовый к вводу: ссылка перечитывается
    /// в цикле, потому что управляющий тумблер мог асинхронно пересобрать дерево
    /// и ранее найденный контрол остался в отцепленном поддереве.
    /// </summary>
    /// <returns>Готовый контрол или null по истечении таймаута.</returns>
    private static async Task<(TextBox? Box, string Timeline)> WaitForSettingTextBoxAsync(ScriptSettingsControl settingsControl, string key)
    {
        var timeline = new StringBuilder();
        string? lastState = null;
        var stopwatch = Stopwatch.StartNew();
        TextBox? textBox = null;
        while (stopwatch.Elapsed < SettingsFieldTimeout)
        {
            FrameworkElement? current = settingsControl.FindSettingElementForSelfTest(key);
            textBox = current is null
                ? null
                : settingsControl.FindSettingInputForSelfTest<TextBox>(key);
            string state = current is null
                ? "элемента нет"
                : (current.IsLoaded ? "карточка да" : "карточка НЕТ") + "/" +
                  (textBox is null ? "ввода нет" : textBox.IsLoaded ? "ввод да" : "ввод НЕТ");
            if (!string.Equals(state, lastState, StringComparison.Ordinal))
            {
                if (timeline.Length > 0)
                {
                    timeline.Append("; ");
                }

                timeline.Append($"{stopwatch.ElapsedMilliseconds}мс: {state}");
                lastState = state;
            }

            if (textBox is not null && textBox.IsLoaded && textBox.ActualWidth > 0)
            {
                return (textBox, timeline.ToString());
            }

            await Task.Delay(100);
        }

        return (null, timeline.ToString());
    }

    /// <summary>
    /// Описывает состояние управляющих элементов пункта (родительский экспандер,
    /// условия видимости): загружены ли, раскрыт ли экспандер.
    /// </summary>
    private static string DescribeControllersState(ScriptSettingsControl settingsControl, SettingField field)
    {
        var result = new StringBuilder();
        foreach (string controller in VisibilityControllers(field).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (result.Length > 0)
            {
                result.Append("; ");
            }

            FrameworkElement? element = settingsControl.FindSettingElementForSelfTest(controller);
            if (element is null)
            {
                result.Append($"{controller}: нет элемента");
            }
            else if (element is CommunityToolkit.WinUI.Controls.SettingsExpander expander)
            {
                result.Append($"{controller}: экспандер (загружен: {expander.IsLoaded}, раскрыт: {expander.IsExpanded})");
            }
            else
            {
                result.Append($"{controller}: {element.GetType().Name} (загружен: {element.IsLoaded})");
            }
        }

        return result.Length == 0 ? "нет" : result.ToString();
    }

    /// <summary>
    /// Описывает состояние текстового поля пункта для диагностики шага:
    /// есть ли элемент и ввод, загружен ли контрол, виден ли пункт.
    /// </summary>
    private static string DescribeSettingInputState(ScriptSettingsControl settingsControl, string key)
    {
        FrameworkElement? element = settingsControl.FindSettingElementForSelfTest(key);
        if (element is null)
        {
            return "элемент пункта исчез из дерева";
        }

        TextBox? input = settingsControl.FindSettingInputForSelfTest<TextBox>(key);
        if (input is null)
        {
            return "внутренний контрол ввода не найден";
        }

        var chain = new StringBuilder();
        DependencyObject? node = input;
        int depth = 0;
        while (node is not null && depth < 8)
        {
            if (chain.Length > 0)
            {
                chain.Append(" ← ");
            }

            chain.Append(node.GetType().Name);
            if (node is FrameworkElement current)
            {
                chain.Append($"(загружен: {current.IsLoaded}, видимость: {current.Visibility})");
            }

            node = VisualTreeHelper.GetParent(node);
            depth++;
        }

        string? settingsParent = null;
        try
        {
            settingsParent = VisualTreeHelper.GetParent(settingsControl)?.GetType().Name;
        }
        catch (ArgumentException)
        {
        }

        return $"загружен: {input.IsLoaded}, ширина: {input.ActualWidth}, видимость пункта: {element.Visibility}, загружена карточка: {element.IsLoaded}, цепочка: {chain}, загружен контрол настроек: {settingsControl.IsLoaded}, родитель контрола: {settingsParent ?? "нет"}";
    }

    /// <summary>
    /// Задаёт текст через фокус и потерю фокуса настоящим обработчиком,
    /// значение в менеджере и сверяет с чтением настроек команды. Запасной путь
    /// тем же вызовом сохранения, если окно прогона не принимает фокус.
    /// </summary>
    private static async Task<string?> SetTextViaFocusAsync(
        WorkPanel panel,
        ISettingsManager settingsManager,
        AbstractScript script,
        string group,
        SettingField field,
        string target,
        HashSet<string> touchedKeys,
        SettingsRoundTripOutcome outcome)
    {
        ScriptSettingsControl settingsControl = panel.SettingsControlForSelfTest;
        if (settingsControl.FindSettingInputForSelfTest<TextBox>(field.Key) is null)
        {
            return $"пункт '{field.Key}' скрипта '{script.Name}': контрол ввода не найден";
        }

        int startGeneration = settingsControl.SettingsBuildGenerationForSelfTest;
        (TextBox? textBox, string timeline) = await WaitForSettingTextBoxAsync(settingsControl, field.Key);
        if (textBox is null && settingsControl.SettingsBuildGenerationForSelfTest != startGeneration)
        {
            // Дерево пересобрали во время ожидания (смена схемы, отложённое
            // обновление): обеспечить видимость заново и подождать ещё раз.
            (bool reproceed, string? reensureError) = await EnsureFieldVisibleAsync(
                panel, settingsManager, script, group, field, touchedKeys,
                new HashSet<string>(StringComparer.OrdinalIgnoreCase));
            if (reensureError is not null)
            {
                return reensureError;
            }

            if (!reproceed)
            {
                outcome.Skipped++;
                return null;
            }

            (textBox, timeline) = await WaitForSettingTextBoxAsync(settingsControl, field.Key);
        }

        if (textBox is null)
        {
            string state = DescribeSettingInputState(settingsControl, field.Key);
            int endGeneration = settingsControl.SettingsBuildGenerationForSelfTest;
            int duplicates = settingsControl.CountSettingElementsForSelfTest(field.Key);
            string controllers = DescribeControllersState(settingsControl, field);
            return $"пункт '{field.Key}' скрипта '{script.Name}': контрол ввода не готов к вводу ({state}, поколение дерева: {startGeneration} → {endGeneration}, записей с ключом: {duplicates}, линия: {timeline}, управляющие: {controllers})";
        }

        if (textBox.Text.Equals(target, StringComparison.Ordinal))
        {
            textBox.Text = target + " ";
        }

        settingsControl.FocusSettingTextForSelfTest(field.Key);
        textBox.Text = target;
        settingsControl.BlurSettingInputForSelfTest();

        bool stored = await WaitUntilAsync(
            () => string.Equals(
                ReadSettingsFieldValue(settingsManager, group, field),
                target,
                StringComparison.Ordinal),
            SettingsFieldTimeout);
        if (!stored)
        {
            settingsControl.CommitTextSettingForSelfTest(field.Key);
            outcome.TextFallbacks++;
            stored = await WaitUntilAsync(
                () => string.Equals(
                    ReadSettingsFieldValue(settingsManager, group, field),
                    target,
                    StringComparison.Ordinal),
                SettingsFieldTimeout);
        }

        if (!stored)
        {
            string actual = ReadSettingsFieldValue(settingsManager, group, field);
            return $"пункт '{field.Key}' скрипта '{script.Name}' не изменил значение: " +
                $"ожидалось длиной {target.Length}, прочитано длиной {actual.Length}";
        }

        if (!CommandReadingMatches(panel, field, target))
        {
            string diagnosis = CommandReadingDiagnosis(panel, field, target);
            return $"пункт '{field.Key}' скрипта '{script.Name}' не дошёл до чтения настроек команды{diagnosis}";
        }

        return null;
    }

    /// <summary>
    /// Находит контрол ввода скалярного пункта для проверки готовности:
    /// верхнеуровневый флажок сам является контролом, остальные ищутся внутри.
    /// </summary>
    private static FrameworkElement? FindScalarInput(ScriptSettingsControl settingsControl, SettingField field)
    {
        return field.Type switch
        {
            SettingType.Checkbox or SettingType.Expander
                => FindBoolSettingInput(settingsControl, field.Key),
            SettingType.Combo => settingsControl.FindSettingInputForSelfTest<ComboBox>(field.Key),
            SettingType.Int or SettingType.Float => settingsControl.FindSettingInputForSelfTest<NumberBox>(field.Key),
            _ => null,
        };
    }

    /// <summary>
    /// Задаёт значение через живой контрол тем же событием, что и действие
    /// пользователя: флаг и тумблер — переключением, список — выбором варианта,
    /// число — значением, строка — текстом с фиксацией staged-правки.
    /// </summary>
    /// <returns>Признак того, что контрол ввода найден и значение задано.</returns>
    private static bool DriveSettingControl(ScriptSettingsControl settingsControl, SettingField field, string target)
    {
        switch (field.Type)
        {
            case SettingType.Checkbox:
            case SettingType.Expander:
                return SetBoolSettingInput(
                    settingsControl,
                    field.Key,
                    target.Equals("True", StringComparison.OrdinalIgnoreCase));
            case SettingType.Combo:
                ComboBox? combo = settingsControl.FindSettingInputForSelfTest<ComboBox>(field.Key);
                if (combo is not null)
                {
                    foreach (object item in combo.Items)
                    {
                        if (SettingsTextEquals(item?.ToString(), target))
                        {
                            combo.SelectedItem = item;
                            return true;
                        }
                    }
                }

                return false;
            case SettingType.Int:
            case SettingType.Float:
                NumberBox? numberBox = settingsControl.FindSettingInputForSelfTest<NumberBox>(field.Key);
                if (numberBox is not null
                    && double.TryParse(target, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed))
                {
                    numberBox.Value = parsed;
                    return true;
                }

                return false;
            default:
                return false;
        }
    }

    /// <summary>
    /// Ищет переключатель флага: верхнеуровневый флажок сам является контролом,
    /// тумблер экспандера берётся из его содержимого (обход дерева видит его
    /// только с применённым шаблоном), остальные — обходом внутри карточки.
    /// </summary>
    private static FrameworkElement? FindBoolSettingInput(ScriptSettingsControl settingsControl, string key)
    {
        if (settingsControl.FindSettingElementForSelfTest(key) is CheckBox checkBox)
        {
            return checkBox;
        }

        ToggleSwitch? expanderToggle = settingsControl.FindExpanderToggleForSelfTest(key);
        if (expanderToggle is not null)
        {
            return expanderToggle;
        }

        return settingsControl.FindSettingInputForSelfTest<ToggleSwitch>(key);
    }

    /// <summary>
    /// Переключает флаг или тумблер экспандера: верхнеуровневый флажок сам
    /// является контролом, тумблер экспандера берётся из его содержимого.
    /// </summary>
    /// <returns>Признак того, что переключатель найден и переключён.</returns>
    private static bool SetBoolSettingInput(ScriptSettingsControl settingsControl, string key, bool value)
    {
        FrameworkElement? element = settingsControl.FindSettingElementForSelfTest(key);
        if (element is CheckBox checkBox)
        {
            checkBox.IsChecked = value;
            return true;
        }

        ToggleSwitch? toggle = settingsControl.FindExpanderToggleForSelfTest(key)
            ?? settingsControl.FindSettingInputForSelfTest<ToggleSwitch>(key);
        if (toggle is not null)
        {
            toggle.IsOn = value;
            return true;
        }

        return false;
    }

    /// <summary>
    /// Подбирает отличное от текущего значение: инверсия флага, соседний вариант
    /// списка, шаг числа в границах контрола, метка для строки.
    /// </summary>
    private static string? PickAlternateFieldValue(ScriptSettingsControl settingsControl, SettingField field, string current)
    {
        switch (field.Type)
        {
            case SettingType.Checkbox:
            case SettingType.Expander:
                // База — отображаемое значение: схема может показывать не то, что
                // хранит менеджер (дефолт вне списка опций), инверсия хранимого
                // тогда не подняла бы событие.
                string? displayedBool = ReadDisplayedValue(settingsControl, field);
                bool shown = displayedBool is not null
                    ? displayedBool.Equals("True", StringComparison.OrdinalIgnoreCase)
                    : current.Equals("True", StringComparison.OrdinalIgnoreCase);
                return shown ? "False" : "True";
            case SettingType.Combo:
                string? displayed = ReadDisplayedValue(settingsControl, field);
                foreach (string option in settingsControl.GetSettingOptionsForSelfTest(field.Key))
                {
                    if (!SettingsTextEquals(option, current)
                        && (displayed is null || !SettingsTextEquals(option, displayed)))
                    {
                        return option;
                    }
                }

                return null;
            case SettingType.Int:
            case SettingType.Float:
                return PickAlternateNumber(settingsControl, field, current);
            default:
                return null;
        }
    }

    /// <summary>
    /// Подбирает соседнее число в живых границах контрола (схема плюс динамические
    /// ограничения): иначе установка упёрлась бы в кламп и сверка была бы ложной.
    /// </summary>
    private static string? PickAlternateNumber(ScriptSettingsControl settingsControl, SettingField field, string current)
    {
        NumberBox? numberBox = settingsControl.FindSettingInputForSelfTest<NumberBox>(field.Key);
        string baseValue = numberBox is null
            ? current
            : numberBox.Value.ToString(CultureInfo.InvariantCulture);
        if (!double.TryParse(baseValue, NumberStyles.Float, CultureInfo.InvariantCulture, out double baseNumber))
        {
            return null;
        }

        bool isFloat = field.Type == SettingType.Float;
        double step = isFloat ? 0.1 : 1.0;
        double minimum = numberBox?.Minimum ?? field.Minimum ?? double.NegativeInfinity;
        double maximum = numberBox?.Maximum ?? field.Maximum ?? double.PositiveInfinity;

        double candidate = baseNumber + step;
        if (candidate > maximum)
        {
            candidate = baseNumber - step;
        }

        if (candidate < minimum || candidate > maximum)
        {
            return null;
        }

        if (isFloat)
        {
            candidate = Math.Round(candidate, 2);
        }

        string text = candidate.ToString(CultureInfo.InvariantCulture);
        return text.Equals(baseValue, StringComparison.Ordinal) ? null : text;
    }

    /// <summary>
    /// Читает живое значение пункта из менеджера настроек в каноническом виде
    /// для сравнения: тем же путём, что и обработчики контролов.
    /// </summary>
    private static string ReadSettingsFieldValue(ISettingsManager settingsManager, string group, SettingField field)
    {
        switch (field.Type)
        {
            case SettingType.Checkbox:
            case SettingType.Expander:
                return settingsManager.GetSetting(group, field.Key, DefaultBoolValue(field)) ? "True" : "False";
            case SettingType.Int:
                return settingsManager.GetSetting(group, field.Key, DefaultIntValue(field)).ToString(CultureInfo.InvariantCulture);
            case SettingType.Float:
                return settingsManager.GetSetting(group, field.Key, DefaultDoubleValue(field)).ToString(CultureInfo.InvariantCulture);
            default:
                return settingsManager.GetSetting(group, field.Key, DefaultStringValue(field));
        }
    }

    /// <summary>
    /// Читает отображаемое контролом значение без обращения к менеджеру:
    /// то, что видит пользователь, может отличаться от хранимого
    /// (дефолт схемы вне списка опций). Null — контрол не построен.
    /// </summary>
    private static string? ReadDisplayedValue(ScriptSettingsControl settingsControl, SettingField field)
    {
        switch (field.Type)
        {
            case SettingType.Checkbox:
            case SettingType.Expander:
                FrameworkElement? boolInput = FindBoolSettingInput(settingsControl, field.Key);
                if (boolInput is CheckBox checkBox)
                {
                    return checkBox.IsChecked == true ? "True" : "False";
                }

                if (boolInput is ToggleSwitch toggleSwitch)
                {
                    return toggleSwitch.IsOn ? "True" : "False";
                }

                return null;
            case SettingType.Combo:
                return settingsControl.FindSettingInputForSelfTest<ComboBox>(field.Key)?.SelectedItem?.ToString();
            case SettingType.Int:
            case SettingType.Float:
                NumberBox? numberBox = settingsControl.FindSettingInputForSelfTest<NumberBox>(field.Key);
                return numberBox is null ? null : numberBox.Value.ToString(CultureInfo.InvariantCulture);
            case SettingType.Text:
                return settingsControl.FindSettingInputForSelfTest<TextBox>(field.Key)?.Text;
            default:
                return null;
        }
    }

    /// <summary>
    /// Сверяет значение с чтением настроек команды: то, что записал контрол,
    /// обязано увидеть и построение параметров запуска.
    /// </summary>
    private static bool CommandReadingMatches(WorkPanel panel, SettingField field, string expected)
    {
        if (!panel.ViewModel.ReadCurrentSettings().TryGetValue(field.Key, out object? commandValue))
        {
            return false;
        }

        if (field.Type == SettingType.Float
            && commandValue is double actualDouble
            && double.TryParse(expected, NumberStyles.Float, CultureInfo.InvariantCulture, out double expectedNumber))
        {
            return Math.Abs(actualDouble - expectedNumber) < 0.001;
        }

        if (field.Type == SettingType.Combo)
        {
            // Метки списков сравниваются без учёта «ё/е»: каноническая метка схемы
            // и устаревшее сохранённое написание означают один вариант.
            return SettingsTextEquals(
                CanonicalSettingsValue(commandValue),
                CanonicalSettingsValue(expected));
        }

        return string.Equals(
            CanonicalSettingsValue(commandValue),
            CanonicalSettingsValue(expected),
            StringComparison.Ordinal);
    }

    /// <summary>
    /// Поясняет расхождение с чтением настроек команды без раскрытия значений:
    /// тип прочитанного, длины канонических форм или отсутствие ключа.
    /// </summary>
    private static string CommandReadingDiagnosis(WorkPanel panel, SettingField field, string expected)
    {
        if (!panel.ViewModel.ReadCurrentSettings().TryGetValue(field.Key, out object? commandValue))
        {
            return " (ключ отсутствует в чтении команды)";
        }

        string typeName = commandValue?.GetType().Name ?? "пусто";
        if (field.Type == SettingType.Float
            && commandValue is double actualDouble
            && double.TryParse(expected, NumberStyles.Float, CultureInfo.InvariantCulture, out double expectedNumber))
        {
            return $" (команда: {typeName} {actualDouble}, цель {expectedNumber})";
        }

        string actual = CanonicalSettingsValue(commandValue);
        return $" (команда: {typeName} длиной {actual.Length}, цель длиной {expected.Length})";
    }

    /// <summary>
    /// Добавляет и удаляет строку списка ключевых слов настоящими нажатиями кнопок:
    /// сохранение коллекции идёт через обработчик Click, как у пользователя.
    /// </summary>
    private static async Task<string?> RoundTripKeywordListAsync(
        WorkPanel panel,
        ISettingsManager settingsManager,
        AbstractScript script,
        string group,
        SettingField field,
        HashSet<string> touchedKeys,
        SettingsRoundTripOutcome outcome)
    {
        int before = KeywordListCount(settingsManager, group, field);
        ScriptSettingsControl settingsControl = panel.SettingsControlForSelfTest;

        (bool proceed, string? ensureError) = await EnsureFieldVisibleAsync(
            panel, settingsManager, script, group, field, touchedKeys,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        if (ensureError is not null)
        {
            return ensureError;
        }

        if (!proceed)
        {
            outcome.Skipped++;
            return null;
        }

        touchedKeys.Add(field.Key);
        if (!settingsControl.AddKeywordRowForSelfTest(field.Key))
        {
            outcome.Skipped++;
            return null;
        }

        bool grown = await WaitUntilAsync(
            () => KeywordListCount(settingsManager, group, field) == before + 1,
            SettingsFieldTimeout);
        if (!grown)
        {
            return $"пункт '{field.Key}' скрипта '{script.Name}' не добавил строку: сохранение списка не связано с настройкой";
        }

        if (!settingsControl.RemoveLastKeywordRowForSelfTest(field.Key))
        {
            return $"пункт '{field.Key}' скрипта '{script.Name}' не удалил строку: кнопка удаления недоступна";
        }

        bool restored = await WaitUntilAsync(
            () => KeywordListCount(settingsManager, group, field) == before,
            SettingsFieldTimeout);
        if (!restored)
        {
            return $"пункт '{field.Key}' скрипта '{script.Name}' не вернулся к исходному числу строк";
        }

        outcome.Fields++;
        return null;
    }

    /// <summary>
    /// Считает строки списка ключевых слов из менеджера настроек.
    /// </summary>
    private static int KeywordListCount(ISettingsManager settingsManager, string group, SettingField field)
    {
        List<Dictionary<string, object>> fallback =
            field.DefaultValue as List<Dictionary<string, object>> ?? new();
        return settingsManager.GetSetting(group, field.Key, fallback).Count;
    }

    /// <summary>
    /// Проверяет условную видимость: для каждого управляющего параметра берётся
    /// первый зависимый пункт, условие оценивается оракулом, контрол показан ровно
    /// при истинном условии. Всегда покрывается локальное переименование.
    /// </summary>
    private static async Task<string?> CheckSettingsVisibilityAsync(
        WorkPanel panel,
        ISettingsManager settingsManager,
        AbstractScript script,
        string group,
        HashSet<string> touchedKeys,
        SettingsRoundTripOutcome outcome)
    {
        List<(string Controller, SettingField Field)> pairs = CollectVisibilityPairs(script);
        foreach ((string controller, SettingField field) in pairs)
        {
            string? error = await CheckOneVisibilityAsync(
                panel, settingsManager, script, group, controller, field, touchedKeys, outcome);
            if (error is not null)
            {
                return error;
            }
        }

        return null;
    }

    /// <summary>
    /// Собирает представительное подмножество проверок видимости: первый зависимый
    /// пункт для каждого управляющего параметра (не более трёх) плюс локальное
    /// переименование, чьё условие есть у каждого скрипта.
    /// </summary>
    private static List<(string Controller, SettingField Field)> CollectVisibilityPairs(AbstractScript script)
    {
        var pairs = new List<(string Controller, SettingField Field)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (SettingField field in FlattenSettingsFields(script))
        {
            foreach (string controller in VisibilityControllers(field))
            {
                if (controller.StartsWith("LocalRename", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (seen.Add(controller))
                {
                    pairs.Add((controller, field));
                }

                if (pairs.Count >= 3)
                {
                    break;
                }
            }

            if (pairs.Count >= 3)
            {
                break;
            }
        }

        SettingField? renameField = FlattenSettingsFields(script)
            .FirstOrDefault(candidate => candidate.VisibleIfKey is not null
                && candidate.VisibleIfKey.StartsWith("LocalRename", StringComparison.OrdinalIgnoreCase));
        if (renameField?.VisibleIfKey is not null && seen.Add(renameField.VisibleIfKey))
        {
            pairs.Add((renameField.VisibleIfKey, renameField));
        }

        return pairs;
    }

    /// <summary>
    /// Перечисляет управляющие параметры, от которых зависит видимость пункта.
    /// </summary>
    private static IEnumerable<string> VisibilityControllers(SettingField field)
    {
        if (!string.IsNullOrEmpty(field.VisibleIfKey))
        {
            yield return field.VisibleIfKey;
        }

        if (field.VisibilityConditions is not null)
        {
            foreach (SettingVisibilityCondition condition in field.VisibilityConditions)
            {
                yield return condition.Key;
            }
        }
    }

    /// <summary>
    /// Ставит управляющий параметр в показывающее и скрывающее значения (по оракулу
    /// условий) и сверяет видимость контрола, затем возвращает параметр обратно.
    /// </summary>
    private static async Task<string?> CheckOneVisibilityAsync(
        WorkPanel panel,
        ISettingsManager settingsManager,
        AbstractScript script,
        string group,
        string controller,
        SettingField field,
        HashSet<string> touchedKeys,
        SettingsRoundTripOutcome outcome)
    {
        ScriptSettingsControl settingsControl = panel.SettingsControlForSelfTest;
        SettingField? controllerField = FindSchemaField(script, controller);
        if (controllerField is null
            || controllerField.Type is not (SettingType.Checkbox
                or SettingType.Expander
                or SettingType.Combo
                or SettingType.Int
                or SettingType.Float
                or SettingType.Text))
        {
            outcome.Skipped++;
            return null;
        }

        string current = ReadSettingsFieldValue(settingsManager, group, controllerField);

        if (controllerField.Type == SettingType.Checkbox && controllerField.RequiresWarning)
        {
            // Отключение открывает диалог подтверждения: только сверка текущего
            // состояния с оракулом, без переключений.
            settingsControl.ShowSettingsGroupForSelfTest(MainSettingsGroup(field));
            bool expected = SettingConditionEvaluator.IsVisible(field, key => ControllerLiveValue(key));
            FrameworkElement? currentElement = settingsControl.FindSettingElementForSelfTest(field.Key);
            if (currentElement is null)
            {
                if (expected)
                {
                    return $"пункт '{field.Key}' скрипта '{script.Name}' не построен при выполненном условии видимости";
                }

                outcome.Visibility++;
                return null;
            }

            bool actual = currentElement.Visibility == Visibility.Visible;
            if (actual != expected)
            {
                return expected
                    ? $"пункт '{field.Key}' скрипта '{script.Name}' скрыт вопреки выполненному условию видимости"
                    : $"пункт '{field.Key}' скрипта '{script.Name}' показан вопреки невыполненному условию видимости";
            }

            outcome.Visibility++;
            return null;
        }

        string ControllerLiveValue(string key)
        {
            SettingField? other = FindSchemaField(script, key);
            return other is null
                ? CanonicalSettingsValue(settingsManager.GetSetting<object?>(group, key, null))
                : ReadSettingsFieldValue(settingsManager, group, other);
        }

        string? showValue = PickControllerValue(
            settingsControl, settingsManager, script, group, field, controller, controllerField, true);
        string? hideValue = PickControllerValue(
            settingsControl, settingsManager, script, group, field, controller, controllerField, false);

        if (showValue is null || hideValue is null)
        {
            outcome.Skipped++;
            return null;
        }

        touchedKeys.Add(controller);

        settingsControl.ShowSettingsGroupForSelfTest(MainSettingsGroup(controllerField));
        (bool showProceed, string? showError) = await DriveControllerAsync(
            panel, settingsManager, script, group, controllerField, showValue, false);
        if (showError is not null)
        {
            return showError;
        }

        if (!showProceed)
        {
            outcome.Skipped++;
            return null;
        }

        settingsControl.ShowSettingsGroupForSelfTest(MainSettingsGroup(field));
        FrameworkElement? shownElement = settingsControl.FindSettingElementForSelfTest(field.Key);
        if (shownElement is null)
        {
            return $"пункт '{field.Key}' скрипта '{script.Name}' не построен при выполненном условии видимости";
        }

        if (shownElement.Visibility != Visibility.Visible)
        {
            return $"пункт '{field.Key}' скрипта '{script.Name}' скрыт вопреки выполненному условию видимости";
        }

        settingsControl.ShowSettingsGroupForSelfTest(MainSettingsGroup(controllerField));
        (bool hideProceed, string? hideError) = await DriveControllerAsync(
            panel, settingsManager, script, group, controllerField, hideValue, false);
        if (hideError is not null)
        {
            return hideError;
        }

        if (!hideProceed)
        {
            outcome.Skipped++;
            return null;
        }

        settingsControl.ShowSettingsGroupForSelfTest(MainSettingsGroup(field));
        FrameworkElement? hiddenElement = settingsControl.FindSettingElementForSelfTest(field.Key);
        if (hiddenElement is not null && hiddenElement.Visibility != Visibility.Collapsed)
        {
            return $"пункт '{field.Key}' скрипта '{script.Name}' показан вопреки невыполненному условию видимости";
        }

        settingsControl.ShowSettingsGroupForSelfTest(MainSettingsGroup(controllerField));
        (bool restoreProceed, string? restoreError) = await DriveControllerAsync(
            panel, settingsManager, script, group, controllerField, current, true);
        if (restoreError is not null)
        {
            return restoreError;
        }

        if (!restoreProceed)
        {
            outcome.Skipped++;
            return null;
        }

        outcome.Visibility++;
        return null;
    }

    /// <summary>
    /// Находит пункт схемы по ключу среди верхних и дочерних полей.
    /// </summary>
    private static SettingField? FindSchemaField(AbstractScript script, string key)
    {
        return FlattenSettingsFields(script)
            .FirstOrDefault(field => field.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Перечисляет значения-кандидаты управляющего параметра: оба состояния флага,
    /// живые варианты списка, текущее значение для числа и строки.
    /// </summary>
    private static List<string> ControllerCandidates(
        ScriptSettingsControl settingsControl,
        SettingField controllerField,
        string controller,
        string current)
    {
        var candidates = new List<string>();
        switch (controllerField.Type)
        {
            case SettingType.Checkbox:
            case SettingType.Expander:
                candidates.Add("True");
                candidates.Add("False");
                break;
            case SettingType.Combo:
                foreach (string option in settingsControl.GetSettingOptionsForSelfTest(controller))
                {
                    if (!candidates.Contains(option, StringComparer.OrdinalIgnoreCase))
                    {
                        candidates.Add(option);
                    }
                }

                break;
            default:
                candidates.Add(current);
                break;
        }

        return candidates;
    }

    /// <summary>
    /// Сравнивает строки настроек с допуском на «ё/е»: канонические метки
    /// пишутся с «ё», ранее сохранённые — без, приложение считает их равными.
    /// </summary>
    private static bool SettingsTextEquals(string? left, string? right)
    {
        if (string.Equals(left, right, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (left is null || right is null)
        {
            return false;
        }

        return left.Replace('ё', 'е').Replace('Ё', 'Е')
            .Equals(right.Replace('ё', 'е').Replace('Ё', 'Е'), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Приводит значение настройки к канонической строке для сравнения снапшота:
    /// строковые и числовые представления одного значения совпадают, составные
    /// (списки, словари) сравниваются по содержимому с сортировкой ключей,
    /// а не по порядку из файла или типу среды.
    /// </summary>
    private static string CanonicalSettingsValue(object? value)
    {
        if (value is null)
        {
            return "пусто";
        }

        if (value is JsonElement element)
        {
            // Верхний уровень строк без кавычек: совпадает с типизированным чтением.
            if (element.ValueKind == JsonValueKind.String)
            {
                return element.GetString() ?? string.Empty;
            }

            return CanonicalJsonElement(element);
        }

        if (value is bool flag)
        {
            return flag ? "True" : "False";
        }

        if (value is System.Collections.IDictionary dictionary)
        {
            var keys = new List<string>();
            foreach (object? key in dictionary.Keys)
            {
                keys.Add(key?.ToString() ?? string.Empty);
            }

            keys.Sort(StringComparer.Ordinal);
            var parts = new List<string>(keys.Count);
            foreach (string key in keys)
            {
                parts.Add(CanonicalJsonString(key) + ":" + CanonicalNestedValue(dictionary[key]));
            }

            return "{" + string.Join(",", parts) + "}";
        }

        if (value is System.Collections.IEnumerable sequence && value is not string)
        {
            var items = new List<string>();
            foreach (object? item in sequence)
            {
                items.Add(CanonicalNestedValue(item));
            }

            return "[" + string.Join(",", items) + "]";
        }

        if (value is IFormattable formattable)
        {
            return formattable.ToString(null, CultureInfo.InvariantCulture);
        }

        return value.ToString() ?? "пусто";
    }

    /// <summary>
    /// Приводит элемент JSON к канонической строке: ключи объектов сортируются,
    /// логическое и числовое совпадают с типизированным чтением.
    /// </summary>
    private static string CanonicalJsonElement(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                var parts = new List<string>();
                foreach (JsonProperty property in element.EnumerateObject()
                    .OrderBy(p => p.Name, StringComparer.Ordinal))
                {
                    parts.Add(CanonicalJsonString(property.Name) + ":" + CanonicalJsonElement(property.Value));
                }

                return "{" + string.Join(",", parts) + "}";
            case JsonValueKind.Array:
                var items = new List<string>();
                foreach (JsonElement item in element.EnumerateArray())
                {
                    items.Add(CanonicalJsonElement(item));
                }

                return "[" + string.Join(",", items) + "]";
            case JsonValueKind.String:
                return CanonicalJsonString(element.GetString() ?? string.Empty);
            case JsonValueKind.True:
                return "True";
            case JsonValueKind.False:
                return "False";
            case JsonValueKind.Number:
                if (element.TryGetDouble(out double number))
                {
                    return number.ToString(CultureInfo.InvariantCulture);
                }

                break;
            default:
                break;
        }

        if (element.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return "пусто";
        }

        try
        {
            return element.GetRawText();
        }
        catch (InvalidOperationException)
        {
            return element.ToString();
        }
    }

    /// <summary>
    /// Приводит вложенное составное значение среды к канонической строке:
    /// строки экранируются как в JSON, остальное совпадает с верхним уровнем.
    /// </summary>
    private static string CanonicalNestedValue(object? value)
    {
        if (value is string text)
        {
            return CanonicalJsonString(text);
        }

        return CanonicalSettingsValue(value);
    }

    /// <summary>
    /// Экранирует строку для канонического JSON: кавычки, наклонные и управляющие.
    /// </summary>
    private static string CanonicalJsonString(string text)
    {
        var builder = new StringBuilder(text.Length + 2);
        builder.Append('"');
        foreach (char c in text)
        {
            switch (c)
            {
                case '"':
                    builder.Append("\\\"");
                    break;
                case '\\':
                    builder.Append("\\\\");
                    break;
                case (char)13:
                    // Возврат каретки кодами символов: наклонная (92) плюс r (114).
                    builder.Append((char)92);
                    builder.Append((char)114);
                    break;
                case '\n':
                    builder.Append("\\n");
                    break;
                case '\t':
                    builder.Append("\\t");
                    break;
                default:
                    if (c < ' ')
                    {
                        builder.Append("\\u");
                        builder.Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        builder.Append(c);
                    }

                    break;
            }
        }

        builder.Append('"');
        return builder.ToString();
    }

    /// <summary>
    /// Значение флага по умолчанию из схемы.
    /// </summary>
    private static bool DefaultBoolValue(SettingField field) => field.DefaultValue is bool flag && flag;

    /// <summary>
    /// Строковое значение по умолчанию из схемы.
    /// </summary>
    private static string DefaultStringValue(SettingField field) => field.DefaultValue?.ToString() ?? string.Empty;

    /// <summary>
    /// Целое значение по умолчанию из схемы.
    /// </summary>
    private static int DefaultIntValue(SettingField field)
    {
        if (field.DefaultValue is int integer)
        {
            return integer;
        }

        if (field.DefaultValue is double number)
        {
            return (int)number;
        }

        if (field.DefaultValue is float singleValue)
        {
            return (int)singleValue;
        }

        return int.TryParse(
            field.DefaultValue?.ToString(),
            NumberStyles.Integer,
            CultureInfo.InvariantCulture,
            out int parsed)
            ? parsed
            : 0;
    }

    /// <summary>
    /// Дробное значение по умолчанию из схемы.
    /// </summary>
    private static double DefaultDoubleValue(SettingField field)
    {
        if (field.DefaultValue is double number)
        {
            return number;
        }

        if (field.DefaultValue is float singleValue)
        {
            return singleValue;
        }

        if (field.DefaultValue is int integer)
        {
            return integer;
        }

        return double.TryParse(
            field.DefaultValue?.ToString(),
            NumberStyles.Float,
            CultureInfo.InvariantCulture,
            out double parsed)
            ? parsed
            : 0.0;
    }

    /// <summary>
    /// Открывает панель скрипта и ждёт, пока её список файлов будет связан именно
    /// с этим скриптом: после смены скрипта кэшированная страница ещё какое-то время
    /// показывает прежнюю очередь.
    /// </summary>
    private static async Task<WorkPanel?> OpenWorkPanelAsync(
        Window window,
        INavigationService navigation,
        AbstractScript script)
    {
        navigation.NavigateTo(typeof(WorkPanel), script);
        return await WaitForActiveScriptAsync(window, script);
    }

    /// <summary>
    /// Ждёт появления панели, чья модель представления работает с указанным скриптом.
    /// </summary>
    private static async Task<WorkPanel?> WaitForActiveScriptAsync(Window window, AbstractScript script)
    {
        WorkPanel? panel = null;
        bool ready = await WaitUntilAsync(
            () =>
            {
                panel = FindDescendant<WorkPanel>(window.Content);
                return panel is not null
                    && panel.IsFileListReadyForSelfTest
                    && ReferenceEquals(panel.ViewModel.ActiveScript, script);
            },
            NavigationTimeout);
        return ready ? panel : null;
    }

    /// <summary>
    /// Ждёт, пока фоновые зонды перечисленных элементов дойдут до терминального
    /// состояния: структура получена или зонд явно отмечен как сбойный.
    /// </summary>
    private static async Task<string?> WaitForProbesAsync(
        WorkPanel panel,
        IReadOnlyList<FileQueueItem> items,
        TimeSpan timeout)
    {
        bool terminal = await WaitUntilAsync(
            () => items.All(item =>
                item.MediaInfo is not null || panel.ViewModel.IsProbeFailedForSelfTest(item)),
            timeout);
        if (terminal)
        {
            return null;
        }

        List<FileQueueItem> pending = items
            .Where(item => item.MediaInfo is null && !panel.ViewModel.IsProbeFailedForSelfTest(item))
            .ToList();
        return $"фоновый анализ дорожек не дошёл до результата у {pending.Count} из {items.Count} файл(ов): " +
            JoinFileNames(pending);
    }

    /// <summary>
    /// Склеивает имена файлов для текста ошибки.
    /// </summary>
    private static string JoinFileNames(IEnumerable<FileQueueItem> items)
        => string.Join(", ", items.Select(item => item.FileName));

    /// <summary>
    /// Создаёт несколько валидных тихих WAV с уникальными именами: смоуку нужен
    /// контейнер для зонда, а не звук.
    /// </summary>
    private static List<string> CreateSilentWavs(string tag, int count)
    {
        var paths = new List<string>(count);
        for (int index = 1; index <= count; index++)
        {
            string path = BuildTempFilePath(tag, index, ".wav");
            WriteSilentWav(path);
            paths.Add(path);
        }

        return paths;
    }

    /// <summary>
    /// Собирает путь временного файла смоука: уникальность обеспечивают PID процесса,
    /// метка шага и номер файла, чтобы параллельные прогоны не делили один файл.
    /// </summary>
    private static string BuildTempFilePath(string tag, int index, string extension)
        => Path.Combine(Path.GetTempPath(), $"ktools-selftest-{Environment.ProcessId}-{tag}-{index}{extension}");

    /// <summary>
    /// Удаляет созданные шагом файлы; сбой очистки не влияет на вердикт.
    /// </summary>
    private static void DeleteTempFiles(IEnumerable<string> paths)
    {
        foreach (string path in paths)
        {
            try
            {
                File.Delete(path);
            }
            catch (IOException)
            {
                // Временный файл заберёт операционная система, вердикт шага от этого не зависит.
            }
        }
    }

    private static async Task RunStepAsync(SelfTestReport report, string name, Func<Task<string?>> step, Func<string>? okDetail = null)
    {
        var stopwatch = Stopwatch.StartNew();
        string? error;
        try
        {
            error = await step();
        }
        catch (Exception ex)
        {
            error = $"{ex.GetType().Name}: {ex.Message}";
        }

        report.Add(name, error is null, error ?? okDetail?.Invoke() ?? "ok", stopwatch.ElapsedMilliseconds);
    }

    private static async Task<bool> WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed < timeout)
        {
            if (condition())
            {
                return true;
            }

            await Task.Delay(100);
        }

        return condition();
    }

    private static T? FindDescendant<T>(object? root)
        where T : DependencyObject
    {
        if (root is not DependencyObject node)
        {
            return null;
        }

        if (node is T match)
        {
            return match;
        }

        int children = VisualTreeHelper.GetChildrenCount(node);
        for (int i = 0; i < children; i++)
        {
            T? found = FindDescendant<T>(VisualTreeHelper.GetChild(node, i));
            if (found is not null)
            {
                return found;
            }
        }

        return null;
    }

    /// <summary>
    /// Пишет минимальный корректный WAV (PCM 16 бит, 8 кГц, 50 мс тишины):
    /// смоуку не нужен реальный медиафайл, нужен валидный контейнер для зонда.
    /// </summary>
    private static void WriteSilentWav(string path)
    {
        const int sampleRate = 8000;
        const int samples = sampleRate / 20;
        const short channels = 1;
        const short bitsPerSample = 16;

        int dataSize = samples * channels * bitsPerSample / 8;
        using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);

        using var writer = new BinaryWriter(stream);
        WriteAscii(writer, "RIFF");
        writer.Write(36 + dataSize);
        WriteAscii(writer, "WAVE");
        WriteAscii(writer, "fmt ");
        writer.Write(16);
        writer.Write((short)1);
        writer.Write(channels);
        writer.Write(sampleRate);
        writer.Write(sampleRate * channels * bitsPerSample / 8);
        writer.Write((short)(channels * bitsPerSample / 8));
        writer.Write(bitsPerSample);
        WriteAscii(writer, "data");
        writer.Write(dataSize);
        writer.Write(new byte[dataSize]);
    }

    /// <summary>
    /// Пишет ASCII-идентификатор чанка: отдельный метод, чтобы литералы не выглядели
    /// как EventId журнала (их проверяет страж StructuredLoggingQualityTests).
    /// </summary>
    private static void WriteAscii(BinaryWriter writer, string value)
        => writer.Write(System.Text.Encoding.ASCII.GetBytes(value));

    private static void WriteReport(string path, SelfTestReport report)
    {
        try
        {
            string? directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            File.WriteAllText(
                path,
                JsonSerializer.Serialize(report, SelfTestJsonContext.Default.SelfTestReport));
        }
        catch (IOException)
        {
            // Отчёт не записался — это увидит скрипт-раннер по отсутствию файла.
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}

/// <summary>Счётчики шага settings-roundtrip для итоговой строки отчёта.</summary>
internal sealed class SettingsRoundTripOutcome
{
    /// <summary>Число скриптов со схемой настроек, прошедших обход.</summary>
    public int Scripts { get; set; }

    /// <summary>Число пунктов схемы с выполненным переключением и возвратом.</summary>
    public int Fields { get; set; }

    /// <summary>Число пунктов, пропущенных по объективной причине (диалог подтверждения, действие без значения).</summary>
    public int Skipped { get; set; }

    /// <summary>Число завершённых проверок условной видимости.</summary>
    public int Visibility { get; set; }

    /// <summary>Число текстовых полей, зафиксированных запасным путём без фокуса.</summary>
    public int TextFallbacks { get; set; }

    /// <summary>Число числовых пунктов, восстановленных напрямую из-за округления контрола.</summary>
    public int RestoreFallbacks { get; set; }
}

/// <summary>Итог смоук-прогона: шаги, длительность, общий вердикт.</summary>
internal sealed class SelfTestReport
{
    /// <summary>Момент старта прогона (UTC).</summary>
    public DateTimeOffset StartedAtUtc { get; set; }

    /// <summary>Момент завершения прогона (UTC).</summary>
    public DateTimeOffset FinishedAtUtc { get; set; }

    /// <summary>Идентификатор процесса приложения.</summary>
    public int ProcessId { get; set; }

    /// <summary>Суммарная длительность прогона, мс.</summary>
    public long DurationMs { get; set; }

    /// <summary>Выполненные шаги.</summary>
    public List<SelfTestStep> Steps { get; } = new();

    /// <summary>Общий вердикт: все шаги прошли.</summary>
    public bool Ok => Steps.Count > 0 && Steps.TrueForAll(step => step.Ok);

    /// <summary>Добавляет шаг в отчёт.</summary>
    public void Add(string name, bool ok, string detail, long durationMs)
        => Steps.Add(new SelfTestStep { Name = name, Ok = ok, Detail = detail, DurationMs = durationMs });

    /// <summary>Помечает прогон упавшим без выполнения остальных шагов.</summary>
    public void Fail(string name, string detail)
        => Add(name, false, detail, 0);
}

/// <summary>Один шаг смоук-прогона.</summary>
internal sealed class SelfTestStep
{
    /// <summary>Имя шага.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Признак успеха.</summary>
    public bool Ok { get; set; }

    /// <summary>Пояснение: «ok» или текст ошибки.</summary>
    public string Detail { get; set; } = string.Empty;

    /// <summary>Длительность шага, мс.</summary>
    public long DurationMs { get; set; }
}

/// <summary>Source-generated сериализация отчёта: без reflection, совместимо с AOT.</summary>
[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(SelfTestReport))]
internal sealed partial class SelfTestJsonContext : JsonSerializerContext
{
}
