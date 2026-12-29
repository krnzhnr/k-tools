// -*- coding: utf-8 -*-
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

using KTools_App.Core;
using KTools_App.Models;
using KTools_App.Scripts;
using KTools_App.Services.Contracts;
using KTools_App.UI.Controls;
using KTools_App.UI.Pages;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace KTools_App.SelfTest;

internal static partial class SelfTestRunner
{
    // Лимит ожидания одного шага замера: тесный опрос каждую миллисекунду,
    // но без права висеть на зависшем состоянии.
    private static readonly TimeSpan PerfWaitTimeout = TimeSpan.FromSeconds(10);

    // Готовность найденного флажка к вводу (загрузка и раскладка после сборки вкладки).
    private static readonly TimeSpan PerfFieldReadyTimeout = TimeSpan.FromSeconds(2);

    private const int PerfNavRounds = 3;
    private const int PerfToggleCount = 20;
    private const int PerfSubtitleLineCount = 2000;
    private const int PerfTimingBatchCount = 5;
    private const int PerfTimingCallsPerBatch = 5000;
    private const string PerfTimingSample = "1:23:45.67";
    private const int PerfQueueFileCount = 200;

    // Пауза на «оседание» панели после замера: при быстром цикле скриптов
    // отложенные колбэки WinUI не успевают отработать и после возврата на
    // главную бросают необработанный COMException 0x80004005. В замер не входит.
    private const int PerfPanelSettleDelayMs = 250;

    /// <summary>
    /// Прогон микрозамеров (tools/perf/Measure-Ui.py): выполняет реальные операции
    /// интерфейса — навигацию, сборку вкладки настроек, переключение флажка,
    /// загрузку предпросмотра субтитров, разбор времени и постановку 200 файлов
    /// в очередь — и пишет медианы в JSON-отчёт для сравнения «до/после».
    /// Сценарий, упавший исключением, не роняет отчёт: пишется запись
    /// <c>error.&lt;сценарий&gt;</c>, остальные замеры продолжаются.
    /// </summary>
    private static async Task RunPerfAsync(
        Window window,
        IScriptRegistry registry,
        INavigationService navigation,
        ISettingsManager settingsManager,
        string outputPath)
    {
        var report = new PerfReport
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
                await RunPerfScenarioAsync(report, "nav", () => MeasureNavigationAsync(window, mainPage, registry, report));
                await RunPerfScenarioAsync(
                    report,
                    "settings-build",
                    () => MeasureSettingsBuildAsync(window, mainPage, navigation, registry, report));
                await RunPerfScenarioAsync(
                    report,
                    "settings-toggle",
                    () => MeasureSettingToggleAsync(window, navigation, registry, settingsManager, report));
                await RunPerfScenarioAsync(
                    report,
                    "subtitle",
                    () => MeasureSubtitlePreviewAsync(registry, settingsManager, report));
                await RunPerfScenarioAsync(report, "timing", () => MeasureTimingCalculatorAsync(report));
                await RunPerfScenarioAsync(
                    report,
                    "queue",
                    () => MeasureQueueAddAsync(window, navigation, registry, report));
            }
        }
        catch (Exception ex)
        {
            // Сбой самого раннера (не сценария) — единственный случай Ok=false.
            report.Fail("unhandled", $"{ex.GetType().Name}: {ex.Message}");
        }

        report.FinishedAtUtc = DateTimeOffset.UtcNow;
        report.DurationMs = (long)(report.FinishedAtUtc - report.StartedAtUtc).TotalMilliseconds;

        WritePerfReport(outputPath, report);
        Application.Current.Exit();
    }

    /// <summary>
    /// Выполняет сценарий замера, изолируя его сбой от отчёта: ошибка пишется
    /// отдельной записью <c>error.&lt;имя&gt;</c> с текстом исключения.
    /// </summary>
    private static async Task RunPerfScenarioAsync(PerfReport report, string name, Func<Task> scenario)
    {
        try
        {
            await scenario();
        }
        catch (Exception ex)
        {
            report.Add($"error.{name}", 0, 0, $"{ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// Сценарий 1: навигация боковой панелью по всем группам меню. Один проход —
    /// прогрев (первичная загрузка страниц и JIT), затем три измеряемых раунда;
    /// в каждом раунде «home» — настоящий переход с последней страницы меню.
    /// </summary>
    private static async Task MeasureNavigationAsync(
        Window window,
        MainPage mainPage,
        IScriptRegistry registry,
        PerfReport report)
    {
        List<(string Name, string Tag, string ExpectedPage, AbstractScript? Script)> targets = BuildPerfNavTargets(registry);
        var samples = new Dictionary<string, List<double>>(StringComparer.Ordinal);
        foreach ((string name, _, _, _) in targets)
        {
            samples[name] = new List<double>();
        }

        for (int pass = 0; pass <= PerfNavRounds; pass++)
        {
            foreach ((string name, string tag, string expectedPage, AbstractScript? script) in targets)
            {
                double ms = await NavigatePerfAndWaitAsync(window, mainPage, tag, expectedPage, script);
                if (pass > 0)
                {
                    samples[name].Add(ms);
                }
            }
        }

        // Возврат на главную после замеров: следующий сценарий стартует с HomePage.
        _ = await NavigatePerfAndWaitAsync(window, mainPage, HomeNavTag, nameof(HomePage), null);

        foreach ((string name, string tag, string expectedPage, AbstractScript? script) in targets)
        {
            List<double> values = samples[name];
            string detail = script is null
                ? $"{tag} → {expectedPage}"
                : $"{tag} → {expectedPage} ({script.Name})";
            report.Add($"nav.{name}", Median(values), values.Count, detail);
        }
    }

    /// <summary>
    /// Собирает цели замера навигации: логическое имя группы меню, реальный тег
    /// пункта NavigationView (как его понимает SelectNavItemForSelfTest), ожидаемое
    /// имя страницы и скрипт для скриптовых пунктов (страница WorkPanel кэшируется,
    /// поэтому переход между скриптами проверяется ещё и по активному скрипту).
    /// </summary>
    private static List<(string Name, string Tag, string ExpectedPage, AbstractScript? Script)> BuildPerfNavTargets(
        IScriptRegistry registry)
    {
        var targets = new List<(string Name, string Tag, string ExpectedPage, AbstractScript? Script)>
        {
            ("home", HomeNavTag, nameof(HomePage), null)
        };

        (string Name, string Category)[] categoryGroups =
        {
            ("video", AppConstants.ScriptCategory.Video),
            ("audio", AppConstants.ScriptCategory.Audio),
            ("containers", AppConstants.ScriptCategory.Containers),
            ("subtitles", AppConstants.ScriptCategory.Subtitles),
            ("network", AppConstants.ScriptCategory.Network)
        };

        foreach ((string name, string category) in categoryGroups)
        {
            AbstractScript? script = registry.Scripts.FirstOrDefault(
                candidate => candidate.Category.Equals(category, StringComparison.OrdinalIgnoreCase));
            if (script is null)
            {
                continue;
            }

            targets.Add((name, $"{ScriptNavTagPrefix}{script.Name}", nameof(WorkPanel), script));
        }

        targets.Add(("tools", TimingCalculatorNavTag, nameof(TimingCalculatorPage), null));
        targets.Add(("logs", LogsNavTag, nameof(LogPage), null));
        targets.Add(("dependencies", DependenciesNavTag, nameof(DependencySetupPage), null));
        return targets;
    }

    /// <summary>
    /// Выбирает пункт меню и замеряет время до появления ожидаемой страницы.
    /// </summary>
    private static async Task<double> NavigatePerfAndWaitAsync(
        Window window,
        MainPage mainPage,
        string tag,
        string expectedPage,
        AbstractScript? expectedScript)
    {
        long start = Stopwatch.GetTimestamp();
        if (!mainPage.SelectNavItemForSelfTest(tag))
        {
            throw new InvalidOperationException($"пункт меню «{tag}» не найден в NavigationView");
        }

        bool arrived = await WaitPerfUntilAsync(
            () => IsPerfNavArrived(window, mainPage, expectedPage, expectedScript),
            PerfWaitTimeout);
        double ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        if (!arrived)
        {
            throw new InvalidOperationException(
                $"пункт меню «{tag}»: ожидалась страница {expectedPage}, фактически {mainPage.ContentPageNameForSelfTest}");
        }

        return ms;
    }

    /// <summary>
    /// Признак прибытия навигации: имя страницы в ContentFrame совпало с ожидаемым,
    /// а для скриптового пункта — WorkPanel показывает именно этот скрипт.
    /// </summary>
    private static bool IsPerfNavArrived(
        Window window,
        MainPage mainPage,
        string expectedPage,
        AbstractScript? expectedScript)
    {
        if (!string.Equals(mainPage.ContentPageNameForSelfTest, expectedPage, StringComparison.Ordinal))
        {
            return false;
        }

        if (expectedScript is null)
        {
            return true;
        }

        WorkPanel? panel = FindDescendant<WorkPanel>(window.Content);
        return panel is not null && ReferenceEquals(panel.ViewModel.ActiveScript, expectedScript);
    }

    /// <summary>
    /// Сценарий 2: сборка вкладки настроек каждого скрипта реестра со схемой.
    /// Прогрев идёт на последнем скрипте: следующий замер начинается с первого,
    /// поэтому у всех измеряемых скриптов сборка настоящая, а не повторный показ
    /// уже построенного дерева.
    /// </summary>
    private static async Task MeasureSettingsBuildAsync(
        Window window,
        MainPage mainPage,
        INavigationService navigation,
        IScriptRegistry registry,
        PerfReport report)
    {
        List<AbstractScript> scripts = registry.Scripts
            .Where(script => (script.GetFullSettingsSchema()?.Count ?? 0) > 0)
            .ToList();
        if (scripts.Count == 0)
        {
            throw new InvalidOperationException("в реестре нет скриптов со схемой настроек");
        }

        if (scripts.Count > 1)
        {
            _ = await BuildSettingsTabAsync(window, navigation, scripts[^1]);
        }

        var times = new List<double>(scripts.Count);
        double totalMs = 0;
        double maxMs = 0;
        int maxControls = 0;
        string maxScript = string.Empty;
        foreach (AbstractScript script in scripts)
        {
            (double ms, int controls) = await BuildSettingsTabAsync(window, navigation, script);
            times.Add(ms);
            totalMs += ms;
            if (ms >= maxMs)
            {
                maxMs = ms;
                maxScript = script.Name;
            }

            maxControls = Math.Max(maxControls, controls);
        }

        await ReturnToHomeForPerfAsync(window, mainPage);

        string detail = string.Create(
            CultureInfo.InvariantCulture,
            $"{scripts.Count} скриптов, макс {maxScript}: {maxMs:0.##} мс, контролов макс {maxControls}");
        report.Add("settings.build", Median(times), times.Count, detail);
        report.Add(
            "settings.build.total",
            totalMs,
            scripts.Count,
            string.Create(CultureInfo.InvariantCulture, $"сумма по {scripts.Count} скриптам"));
    }

    /// <summary>
    /// Открывает панель скрипта, переключает вкладку «Настройки» и замеряет время
    /// до готовности дерева контролов. Возвращает длительность и число контролов.
    /// </summary>
    private static async Task<(double Ms, int Controls)> BuildSettingsTabAsync(
        Window window,
        INavigationService navigation,
        AbstractScript script)
    {
        WorkPanel? panel = await OpenWorkPanelAsync(window, navigation, script);
        if (panel is null)
        {
            throw new InvalidOperationException($"панель скрипта '{script.Name}' не открылась");
        }

        ScriptSettingsControl settingsControl = panel.SettingsControlForSelfTest;
        long start = Stopwatch.GetTimestamp();
        panel.SelectTab("settings");
        bool built = await WaitPerfUntilAsync(() => settingsControl.IsSettingsUIBuiltForSelfTest, PerfWaitTimeout);
        double ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        if (!built)
        {
            throw new InvalidOperationException($"вкладка настроек скрипта '{script.Name}' не построилась за отведённое время");
        }

        // Время уже зафиксировано; пауза даёт отложенным колбэкам WinUI
        // доработать панель до открытия следующего скрипта.
        await Task.Delay(PerfPanelSettleDelayMs);

        return (ms, settingsControl.SettingsControlCountForSelfTest);
    }

    /// <summary>
    /// Сценарий 3: переключение безопасного флажка схемы VideoEncodingScript
    /// через живой контрол — 20 переключений туда-обратно, замер каждого.
    /// Исходное значение и настройки группы возвращаются из снапшота.
    /// </summary>
    private static async Task MeasureSettingToggleAsync(
        Window window,
        INavigationService navigation,
        IScriptRegistry registry,
        ISettingsManager settingsManager,
        PerfReport report)
    {
        VideoEncodingScript? script = registry.Scripts.OfType<VideoEncodingScript>().FirstOrDefault();
        if (script is null)
        {
            throw new InvalidOperationException("в реестре нет скрипта VideoEncodingScript");
        }

        WorkPanel? panel = await OpenWorkPanelAsync(window, navigation, script);
        if (panel is null)
        {
            throw new InvalidOperationException("панель скрипта VideoEncodingScript не открылась");
        }

        string group = settingsManager.GetSafeGroupName(script.Name);
        Dictionary<string, object> snapshot = settingsManager.GetAllSettingsInGroup(group);

        panel.SelectTab("settings");
        ScriptSettingsControl settingsControl = panel.SettingsControlForSelfTest;
        bool built = await WaitPerfUntilAsync(() => settingsControl.IsSettingsUIBuiltForSelfTest, PerfWaitTimeout);
        if (!built)
        {
            throw new InvalidOperationException("вкладка настроек VideoEncodingScript не построилась за отведённое время");
        }

        SettingField? field = await FindPerfToggleFieldAsync(script, settingsControl);
        if (field is null)
        {
            throw new InvalidOperationException("в схеме VideoEncodingScript нет безопасного флажка для замера переключения");
        }

        bool original = ReadSettingsFieldValue(settingsManager, group, field)
            .Equals("True", StringComparison.OrdinalIgnoreCase);
        object originalRaw = snapshot.TryGetValue(field.Key, out object? raw) ? raw : field.DefaultValue;

        var times = new List<double>(PerfToggleCount);
        try
        {
            // Синхронизация контрола с исходным значением: переключение обязано менять
            // значение, иначе обработчик не поднимется и замер оказался бы нулевым.
            if (!SetBoolSettingInput(settingsControl, field.Key, original))
            {
                throw new InvalidOperationException($"флажок «{field.Key}» не найден в живом дереве");
            }

            bool synced = await WaitPerfUntilAsync(
                () => string.Equals(
                    ReadSettingsFieldValue(settingsManager, group, field),
                    original ? "True" : "False",
                    StringComparison.Ordinal),
                PerfWaitTimeout);
            if (!synced)
            {
                throw new InvalidOperationException($"флажок «{field.Key}» не совпал с исходным значением настроек");
            }

            bool current = original;
            for (int index = 0; index < PerfToggleCount; index++)
            {
                bool target = !current;
                long start = Stopwatch.GetTimestamp();
                if (!SetBoolSettingInput(settingsControl, field.Key, target))
                {
                    throw new InvalidOperationException($"флажок «{field.Key}» не найден на шаге {index + 1}");
                }

                bool applied = await WaitPerfUntilAsync(
                    () => string.Equals(
                        ReadSettingsFieldValue(settingsManager, group, field),
                        target ? "True" : "False",
                        StringComparison.Ordinal),
                    PerfWaitTimeout);
                double ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                if (!applied)
                {
                    throw new InvalidOperationException(
                        $"флажок «{field.Key}» не отразился в настройках на шаге {index + 1}");
                }

                times.Add(ms);
                current = target;
            }
        }
        finally
        {
            // Возврат из снапшота: контрол и менеджер настроек возвращаются к исходному,
            // отложенная запись сбрасывается на диск сразу.
            _ = SetBoolSettingInput(settingsControl, field.Key, original);
            _ = settingsManager.SetSetting(group, field.Key, originalRaw);
            _ = settingsManager.SaveSettings();
        }

        report.Add(
            "settings.toggle",
            Median(times),
            times.Count,
            string.Create(CultureInfo.InvariantCulture, $"флажок «{field.Key}», {times.Count} переключений"));
    }

    /// <summary>
    /// Ищет безопасный флажок верхнего уровня схемы: тип Checkbox, без диалога
    /// подтверждения, без условий видимости и без условий отключения, реально
    /// видимый и доступный в живом дереве вкладки настроек.
    /// </summary>
    private static async Task<SettingField?> FindPerfToggleFieldAsync(
        AbstractScript script,
        ScriptSettingsControl settingsControl)
    {
        List<SettingField>? schema = script.GetFullSettingsSchema();
        if (schema is null)
        {
            return null;
        }

        foreach (SettingField field in schema)
        {
            if (field.Type != SettingType.Checkbox
                || field.RequiresWarning
                || field.VisibilityConditions is { Count: > 0 }
                || field.DisableConditions is { Count: > 0 })
            {
                continue;
            }

            // Вкладка основной группы: пункты скрытой группы не принимают ввод.
            settingsControl.ShowSettingsGroupForSelfTest(MainSettingsGroup(field));
            bool ready = await WaitPerfUntilAsync(
                () => settingsControl.FindSettingElementForSelfTest(field.Key) is CheckBox checkBox
                    && checkBox.IsLoaded
                    && checkBox.IsEnabled
                    && IsEffectivelyVisible(checkBox),
                PerfFieldReadyTimeout);
            if (ready)
            {
                return field;
            }
        }

        return null;
    }

    /// <summary>
    /// Сценарий 4: загрузка предпросмотра субтитров на временном SRT из 2000 реплик —
    /// без паттернов и с тремя активными текстовыми паттернами. Модель представления
    /// создаётся тем же путём, что и рабочая панель; состояние фильтра и настройки
    /// группы возвращаются из снапшота, временный файл удаляется.
    /// </summary>
    private static async Task MeasureSubtitlePreviewAsync(
        IScriptRegistry registry,
        ISettingsManager settingsManager,
        PerfReport report)
    {
        SubtitlesConvertScript? subScript = registry.Scripts.OfType<SubtitlesConvertScript>().FirstOrDefault();
        if (subScript is null)
        {
            throw new InvalidOperationException("в реестре нет скрипта конвертации субтитров SubtitlesConvertScript");
        }

        string settingsGroup = settingsManager.GetSafeGroupName(subScript.Name);
        SubtitleFilterState filterState = subScript.FilterState;

        bool originalStripFormatting = settingsManager.GetSetting(settingsGroup, "strip_formatting", true);
        bool originalStripCaps = settingsManager.GetSetting(settingsGroup, "strip_caps", false);
        List<Dictionary<string, object>> originalPatterns =
            settingsManager.GetSetting<List<Dictionary<string, object>>?>(settingsGroup, "text_patterns", null)
            ?? new List<Dictionary<string, object>>();

        bool originalFilterStripFormatting = filterState.StripFormatting;
        bool originalFilterStripCaps = filterState.StripCaps;
        List<string> originalExcludedActors = filterState.ExcludedActors.ToList();
        List<string> originalExcludedStyles = filterState.ExcludedStyles.ToList();
        List<string> originalExcludedEffects = filterState.ExcludedEffects.ToList();
        List<Dictionary<string, object>> originalFilterPatterns = filterState.TextPatterns
            .Select(pattern => new Dictionary<string, object>(pattern, StringComparer.Ordinal))
            .ToList();

        string srtPath = BuildTempFilePath("perf-subtitle", 1, ".srt");
        try
        {
            File.WriteAllText(srtPath, BuildPerfSrt(PerfSubtitleLineCount), new UTF8Encoding(false));

            // Синхронизация FilterState с настройками — тот же путь, что в
            // WorkPanel.PreviewButton_Click перед созданием модели представления.
            filterState.StripFormatting = settingsManager.GetSetting(settingsGroup, "strip_formatting", true);
            filterState.StripCaps = settingsManager.GetSetting(settingsGroup, "strip_caps", false);
            filterState.ExcludedActors.Clear();
            filterState.ExcludedStyles.Clear();
            filterState.ExcludedEffects.Clear();
            filterState.TextPatterns.Clear();
            List<Dictionary<string, object>>? rawPatterns =
                settingsManager.GetSetting<List<Dictionary<string, object>>?>(settingsGroup, "text_patterns", null);
            if (rawPatterns != null)
            {
                filterState.TextPatterns.AddRange(rawPatterns);
            }

            var viewModel = SubtitlePreviewWindow.CreateViewModelForSelfTest(
                filterState,
                settingsGroup,
                settingsManager,
                PageContext.CreateAssParser(),
                PageContext.LogService);
            string[] files = { srtPath };

            // Прогрев парсера и кэшей строк — в замер не идёт.
            await viewModel.LoadDataAsync(files);

            long start = Stopwatch.GetTimestamp();
            await viewModel.LoadDataAsync(files);
            double loadMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            report.Add(
                "subtitle.load",
                loadMs,
                1,
                $"2000 реплик, на выходе {viewModel.FilteredLines.Count}");

            List<Dictionary<string, object>> originalViewModelPatterns = viewModel.TextPatterns
                .Select(pattern => new Dictionary<string, object>(pattern, StringComparer.Ordinal))
                .ToList();
            try
            {
                viewModel.TextPatterns.Add(new Dictionary<string, object>
                {
                    { "active", true },
                    { "word", @"\{[^}]+\}" },
                    { "only_part", true }
                });
                viewModel.TextPatterns.Add(new Dictionary<string, object>
                {
                    { "active", true },
                    { "word", "(?i)тест" },
                    { "only_part", false }
                });
                viewModel.TextPatterns.Add(new Dictionary<string, object>
                {
                    { "active", true },
                    { "word", "^- " },
                    { "only_part", true }
                });

                start = Stopwatch.GetTimestamp();
                await viewModel.LoadDataAsync(files);
                double patternsMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                report.Add(
                    "subtitle.patterns.load",
                    patternsMs,
                    1,
                    $"2000 реплик × 3 паттерна, на выходе {viewModel.FilteredLines.Count}");
            }
            finally
            {
                viewModel.TextPatterns.Clear();
                viewModel.TextPatterns.AddRange(
                    originalViewModelPatterns.Select(pattern => new Dictionary<string, object>(pattern, StringComparer.Ordinal)));
            }
        }
        finally
        {
            filterState.StripFormatting = originalFilterStripFormatting;
            filterState.StripCaps = originalFilterStripCaps;
            filterState.ExcludedActors.Clear();
            filterState.ExcludedActors.UnionWith(originalExcludedActors);
            filterState.ExcludedStyles.Clear();
            filterState.ExcludedStyles.UnionWith(originalExcludedStyles);
            filterState.ExcludedEffects.Clear();
            filterState.ExcludedEffects.UnionWith(originalExcludedEffects);
            filterState.TextPatterns.Clear();
            filterState.TextPatterns.AddRange(
                originalFilterPatterns.Select(pattern => new Dictionary<string, object>(pattern, StringComparer.Ordinal)));

            _ = settingsManager.SetSetting(settingsGroup, "strip_formatting", originalStripFormatting);
            _ = settingsManager.SetSetting(settingsGroup, "strip_caps", originalStripCaps);
            _ = settingsManager.SetSetting(settingsGroup, "text_patterns", originalPatterns);
            _ = settingsManager.SaveSettings();

            DeleteTempFiles(new[] { srtPath });
        }
    }

    /// <summary>
    /// Строит временный SRT из заданного числа реплик: часть строк содержит теги
    /// и дефис в начале — чтобы активные паттерны замера находили совпадения.
    /// </summary>
    private static string BuildPerfSrt(int lineCount)
    {
        var builder = new StringBuilder(lineCount * 96);
        for (int index = 1; index <= lineCount; index++)
        {
            long startMs = (index - 1) * 3000L;
            long endMs = startMs + 2500L;
            string number = index.ToString(CultureInfo.InvariantCulture);
            string text = index % 7 == 0
                ? @"{\an8}- Реплика " + number + " тест"
                : index % 5 == 0
                    ? "- Реплика " + number
                    : "Реплика " + number + " без тегов";

            builder.Append(number).Append('\n');
            builder.Append(FormatPerfSrtTime(startMs)).Append(" --> ").Append(FormatPerfSrtTime(endMs)).Append('\n');
            builder.Append(text).Append("\n\n");
        }

        return builder.ToString();
    }

    /// <summary>
    /// Форматирует миллисекунды в метку времени SRT (ЧЧ:ММ:СС,ммм).
    /// </summary>
    private static string FormatPerfSrtTime(long totalMs)
    {
        long hours = totalMs / 3600000L;
        long minutes = (totalMs % 3600000L) / 60000L;
        long seconds = (totalMs % 60000L) / 1000L;
        long millis = totalMs % 1000L;
        return string.Create(CultureInfo.InvariantCulture, $"{hours:00}:{minutes:00}:{seconds:00},{millis:000}");
    }

    /// <summary>
    /// Сценарий 5: разбор времени и форматирование сдвига Aegisub — пять батчей
    /// по 5000 пар вызовов; прогревный батч в медиану не входит.
    /// </summary>
    private static Task MeasureTimingCalculatorAsync(PerfReport report)
    {
        _ = RunPerfTimingBatch();

        var times = new List<double>(PerfTimingBatchCount);
        for (int index = 0; index < PerfTimingBatchCount; index++)
        {
            long start = Stopwatch.GetTimestamp();
            _ = RunPerfTimingBatch();
            times.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
        }

        report.Add("timing.parse", Median(times), times.Count, "2×5000 операций");
        return Task.CompletedTask;
    }

    /// <summary>
    /// Один батч замера калькулятора сдвига: 5000 разборов образца и форматирования
    /// результата. Возвращает контрольную сумму, чтобы вызовы не могли быть отброшены.
    /// </summary>
    private static long RunPerfTimingBatch()
    {
        long checksum = 0;
        for (int index = 0; index < PerfTimingCallsPerBatch; index++)
        {
            long parsedMs = TimingCalculatorPage.ParseTimeToMs(PerfTimingSample);
            string formatted = TimingCalculatorPage.FormatMsToAegisub(parsedMs);
            checksum += parsedMs + formatted.Length;
        }

        return checksum;
    }

    /// <summary>
    /// Сценарий 6: постановка 200 пустых временных .wav в очередь смоук-скрипта
    /// тем же путём, что и дроп. Замеряется синхронная длительность вызова и
    /// ожидание привязки списка (тесный опрос); очередь очищается, файлы удаляются.
    /// </summary>
    private static async Task MeasureQueueAddAsync(
        Window window,
        INavigationService navigation,
        IScriptRegistry registry,
        PerfReport report)
    {
        AbstractScript? script = registry.Scripts.FirstOrDefault(
                candidate => candidate.FileExtensions.Contains(".wav", StringComparer.OrdinalIgnoreCase))
            ?? registry.Scripts.FirstOrDefault(candidate => candidate is ContainerConversionScript)
            ?? registry.Scripts.FirstOrDefault();
        if (script is null)
        {
            throw new InvalidOperationException("реестр скриптов пуст");
        }

        WorkPanel? panel = await OpenWorkPanelAsync(window, navigation, script);
        if (panel is null)
        {
            throw new InvalidOperationException($"панель скрипта '{script.Name}' не открылась");
        }

        panel.ClearFilesForSelfTest();
        var created = new List<string>(PerfQueueFileCount);
        try
        {
            for (int index = 1; index <= PerfQueueFileCount; index++)
            {
                string path = BuildTempFilePath("perf-queue", index, ".wav");
                using (File.Create(path))
                {
                    // Пустой файл: контейнер для списка, а не для зонда.
                }

                created.Add(path);
            }

            long start = Stopwatch.GetTimestamp();
            bool accepted = panel.TryAddFilesForSelfTest(created);
            double syncMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            if (!accepted)
            {
                throw new InvalidOperationException("список файлов не принял пакет из 200 путей");
            }

            long waitStart = Stopwatch.GetTimestamp();
            bool full = await WaitPerfUntilAsync(
                () => panel.FileListItemsCountForSelfTest == PerfQueueFileCount,
                PerfWaitTimeout);
            double waitMs = Stopwatch.GetElapsedTime(waitStart).TotalMilliseconds;
            int actual = panel.FileListItemsCountForSelfTest;

            string detail = full
                ? string.Create(
                    CultureInfo.InvariantCulture,
                    $"200 пустых .wav: синхронно {syncMs:0.##} мс, список догнал за {waitMs:0.##} мс")
                : string.Create(
                    CultureInfo.InvariantCulture,
                    $"200 пустых .wav: синхронно {syncMs:0.##} мс, список не догнал за 10 с (элементов {actual})");
            report.Add("queue.add200", syncMs + waitMs, 1, detail);
        }
        finally
        {
            panel.ClearFilesForSelfTest();
            DeleteTempFiles(created);
        }
    }

    /// <summary>
    /// Возвращает приложение на главную страницу и ждёт появления HomePage.
    /// </summary>
    private static async Task ReturnToHomeForPerfAsync(Window window, MainPage mainPage)
    {
        mainPage.NavigateToHomeExternally();
        bool home = await WaitPerfUntilAsync(
            () => FindDescendant<HomePage>(window.Content) is not null,
            PerfWaitTimeout);
        if (!home)
        {
            throw new InvalidOperationException(
                $"возврат на главную не произошёл за отведённое время, фактически {mainPage.ContentPageNameForSelfTest}");
        }

        // Пауза на оседание экрана скриптов перед переходом на главную:
        // без неё отложенные колбэки WinUI падают COMException после открытия HomePage.
        await Task.Delay(PerfPanelSettleDelayMs);
    }

    /// <summary>
    /// Тесный опрос условия с шагом 1 мс и жёстким лимитом: для замеров нужна
    /// минимальная задержка обнаружения готовности.
    /// </summary>
    private static async Task<bool> WaitPerfUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed < timeout)
        {
            if (condition())
            {
                return true;
            }

            await Task.Delay(1);
        }

        return condition();
    }

    /// <summary>
    /// Медиана выборки с округлением до сотых долей миллисекунды.
    /// </summary>
    private static double Median(List<double> values)
    {
        if (values.Count == 0)
        {
            return 0;
        }

        List<double> sorted = values.OrderBy(value => value).ToList();
        int middle = sorted.Count / 2;
        double median = sorted.Count % 2 == 1
            ? sorted[middle]
            : (sorted[middle - 1] + sorted[middle]) / 2.0;
        return Math.Round(median, 2, MidpointRounding.AwayFromZero);
    }

    private static void WritePerfReport(string path, PerfReport report)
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
                JsonSerializer.Serialize(report, SelfTestPerfJsonContext.Default.PerfReport));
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

/// <summary>Отчёт перф-режима: вердикт раннера и список замеров.</summary>
internal sealed class PerfReport
{
    /// <summary>Признак успеха самого раннера: false только при его сбое.</summary>
    public bool Ok { get; set; } = true;

    /// <summary>Момент старта прогона (UTC).</summary>
    public DateTimeOffset StartedAtUtc { get; set; }

    /// <summary>Момент завершения прогона (UTC).</summary>
    public DateTimeOffset FinishedAtUtc { get; set; }

    /// <summary>Суммарная длительность прогона, мс.</summary>
    public long DurationMs { get; set; }

    /// <summary>Идентификатор процесса приложения.</summary>
    public int ProcessId { get; set; }

    /// <summary>Выполненные замеры и записи об ошибках сценариев.</summary>
    public List<PerfMetric> Metrics { get; } = new();

    /// <summary>Добавляет замер в отчёт, округляя миллисекунды до сотых.</summary>
    public void Add(string name, double ms, int runs, string detail)
        => Metrics.Add(new PerfMetric
        {
            Name = name,
            Ms = Math.Round(ms, 2, MidpointRounding.AwayFromZero),
            Runs = runs,
            Detail = detail
        });

    /// <summary>Помечает прогон упавшим на уровне раннера.</summary>
    public void Fail(string name, string detail)
    {
        Ok = false;
        Add(name, 0, 0, detail);
    }
}

/// <summary>Один замер перф-режима.</summary>
internal sealed class PerfMetric
{
    /// <summary>Имя метрики (nav.home, settings.build, …) или error.&lt;сценарий&gt;.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Медиана одного замера, мс (округление 0.01).</summary>
    public double Ms { get; set; }

    /// <summary>Число замеров, вошедших в медиану.</summary>
    public int Runs { get; set; }

    /// <summary>Краткая русская деталь замера.</summary>
    public string Detail { get; set; } = string.Empty;
}

/// <summary>Source-generated сериализация отчёта перф-режима: без reflection, совместимо с AOT.</summary>
[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(PerfReport))]
internal sealed partial class SelfTestPerfJsonContext : JsonSerializerContext
{
}
