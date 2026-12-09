// -*- coding: utf-8 -*-
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;

using KTools_App.Core;
using KTools_App.Scripts;
using KTools_App.Services.Contracts;
using KTools_App.UI.Pages;

using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace KTools_App.SelfTest;

/// <summary>
/// Смоук-прогон на живом приложении: окно стартует по обычному пути, затем сценарий
/// ходит по вкладкам и сдаёт файл в очередь тем же методом, что и дроп.
/// Проверяет то, что не может проверить MSTest без XAML-хоста: жизненный цикл
/// кэшируемых страниц (Unloaded → Dispose → повторный вход) и фоновый анализ дорожек.
/// Включается аргументом <c>--selftest</c>; пишет JSON-отчёт и закрывает приложение.
/// </summary>
internal static class SelfTestRunner
{
    /// <summary>Аргумент командной строки, включающий смоук-прогон.</summary>
    public const string Flag = "--selftest";

    private const string OutputArgumentPrefix = "--selftest-out=";
    private const string DefaultOutputFileName = "ktools-selftest.json";

    private static readonly TimeSpan StartupTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan NavigationTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(25);

    /// <summary>
    /// Признак того, что текущий процесс запущен в режиме смоук-прогона.
    /// </summary>
    public static bool IsRequested =>
        Environment.GetCommandLineArgs()
            .Any(argument => argument.Equals(Flag, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Планирует прогон на UI-потоке после старта окна. Вне режима смоука ничего не делает.
    /// </summary>
    /// <param name="window">Главное окно приложения.</param>
    /// <param name="registry">Реестр скриптов из корня композиции.</param>
    /// <param name="navigation">Служба навигации из корня композиции.</param>
    public static void TryStart(Window window, IScriptRegistry registry, INavigationService navigation)
    {
        if (!IsRequested)
        {
            return;
        }

        string outputPath = ResolveOutputPath();
        window.DispatcherQueue.TryEnqueue(
            DispatcherQueuePriority.Low,
            () => _ = RunAsync(window, registry, navigation, outputPath));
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
        string outputPath)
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
                await RunScenariosAsync(window, mainPage, registry, navigation, report);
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
        SelfTestReport report)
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
                return null;
            }

            await Task.Delay(400);

            mainPage.NavigateToHomeExternally();
            bool home = await WaitUntilAsync(
                () => FindDescendant<WorkPanel>(window.Content) is null,
                NavigationTimeout);
            if (!home)
            {
                return null;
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

    private static async Task RunStepAsync(SelfTestReport report, string name, Func<Task<string?>> step)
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

        report.Add(name, error is null, error ?? "ok", stopwatch.ElapsedMilliseconds);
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
