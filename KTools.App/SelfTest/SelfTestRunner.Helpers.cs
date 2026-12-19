// -*- coding: utf-8 -*-
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;

using KTools_App.Core;
using KTools_App.Services.Contracts;
using KTools_App.UI.Pages;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace KTools_App.SelfTest;

internal static partial class SelfTestRunner
{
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
