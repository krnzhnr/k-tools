// -*- coding: utf-8 -*-
using KTools_App.Core;
using KTools_App.Scripts;
using KTools_App.Services.Contracts;
using KTools_App.UI.Pages;

using Microsoft.UI.Xaml;

namespace KTools_App.SelfTest;

internal static partial class SelfTestRunner
{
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
}
