// -*- coding: utf-8 -*-
using System.Globalization;

using CommunityToolkit.WinUI.Controls;

using KTools_App.Core;
using KTools_App.Services.Contracts;
using KTools_App.UI;
using KTools_App.UI.Dialogs;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace KTools_App.SelfTest;

internal static partial class SelfTestRunner
{
    /// <summary>
    /// Имя файла в синтетическом результате анализа битрейта: окно показывает
    /// его в заголовке, файл на диске не создаётся.
    /// </summary>
    private const string WindowsDialogsBitrateFileName = "selftest-bitrate-sample.mkv";

    /// <summary>Заголовок окна анализа битрейта из XAML.</summary>
    private const string WindowsDialogsBitrateWindowTitle = "Интерактивный анализ битрейта (Win2D GPU)";

    /// <summary>Заголовок окна визуальной синхронизации из XAML.</summary>
    private const string WindowsDialogsAudioSyncWindowTitle = "Визуальная синхронизация аудиодорожек (Win2D)";

    /// <summary>
    /// Финальные статусы загрузки осциллограмм в окне синхронизации: штатный
    /// «Осциллограммы загружены.», а также текст отложенного колбэка прогресса
    /// сервиса (100% «Готово»), который может прийти через очередь диспетчера
    /// уже после установки основного статуса.
    /// </summary>
    private static readonly string[] WindowsDialogsAudioSyncFinalStatuses =
    {
        "Осциллограммы загружены.",
        "Пересадка [100%]: Готово",
    };

    /// <summary>
    /// Начала текстов статуса загрузки осциллограмм для диагностики таймаута
    /// (промежуточные проценты целевой и пересаживаемой дорожек).
    /// </summary>
    private static readonly string[] WindowsDialogsAudioSyncStatusPrefixes =
    {
        "Извлечение ",
        "Цель [",
        "Пересадка [",
        "Осциллограммы ",
        "Ошибка загрузки:",
    };

    /// <summary>Начало текста ошибки загрузки осциллограмм в окне синхронизации.</summary>
    private const string WindowsDialogsAudioSyncErrorPrefix = "Ошибка загрузки:";

    /// <summary>Версия синтетических заметок окна «Что нового».</summary>
    private const string WindowsDialogsWhatsNewVersion = "9.9.9";

    /// <summary>Заголовок версии в шапке окна «Что нового» для синтетических заметок.</summary>
    private const string WindowsDialogsWhatsNewVersionTitle = "Что нового в 9.9.9";

    /// <summary>
    /// Ожидание появления содержимого окон и диалога: новые окна и ContentDialog
    /// получают визуальное дерево через очередь диспетчера.
    /// </summary>
    private static readonly TimeSpan WindowsDialogsContentTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Ожидание генерации осциллограмм обоих тихих WAV-файлов: запуск ffmpeg
    /// и расчёт пиков на меди.
    /// </summary>
    private static readonly TimeSpan WindowsDialogsWaveformTimeout = TimeSpan.FromSeconds(15);

    /// <summary>Ожидание закрытия окна или завершения показа диалога.</summary>
    private static readonly TimeSpan WindowsDialogsCloseTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Шаг windows-dialogs: открывает и закрывает окна и диалоги, доступные без
    /// реальных медиаданных. BitrateViewerWindow строится на синтетическом
    /// результате анализа (имя файла, кодек, средний/максимальный/минимальный
    /// битрейт), AudioSyncWindow — на двух временных тихих WAV с ожиданием
    /// генерации осциллограмм, WhatsNewDialog — на синтетических заметках релиза
    /// с показом через XamlRoot главной страницы и закрытием своей кнопкой
    /// «Закрыть». В finally окна закрываются принудительно, временные файлы
    /// удаляются, приложение возвращается на главную; настройки шаг не меняет.
    /// </summary>
    private static async Task<string?> CheckWindowsDialogsAsync(
        Window window,
        MainPage mainPage,
        WindowsDialogsOutcome outcome)
    {
        string? checksError = null;
        string? homeError = null;
        try
        {
            checksError = await RunWindowsDialogsScenarioAsync(mainPage, outcome);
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
    /// Сценарий шага по порядку: окно анализа битрейта, окно синхронизации
    /// аудиодорожек и диалог «Что нового»; первый сбой останавливает шаг.
    /// </summary>
    private static async Task<string?> RunWindowsDialogsScenarioAsync(MainPage mainPage, WindowsDialogsOutcome outcome)
    {
        string? error = await CheckBitrateViewerWindowAsync(outcome);
        if (error is not null)
        {
            return $"BitrateViewerWindow: {error}";
        }

        error = await CheckAudioSyncWindowAsync(outcome);
        if (error is not null)
        {
            return $"AudioSyncWindow: {error}";
        }

        error = await CheckWhatsNewDialogAsync(mainPage, outcome);
        if (error is not null)
        {
            return $"WhatsNewDialog: {error}";
        }

        return null;
    }

    /// <summary>
    /// Проверяет окно анализа битрейта: создаёт синтетический результат, ждёт
    /// отрисовку и сверяет показанные тексты (имя файла, кодек/кадры/длительность,
    /// средний/максимальный/минимальный битрейт) с входными данными, затем
    /// закрывает окно штатным Close() и ждёт событие Closed.
    /// </summary>
    private static async Task<string?> CheckBitrateViewerWindowAsync(WindowsDialogsOutcome outcome)
    {
        var data = new BitrateAnalysisResult
        {
            FilePath = Path.Combine(Path.GetTempPath(), WindowsDialogsBitrateFileName),
            CodecName = "h264",
            DurationSeconds = 4.0,
            Fps = 25.0,
            TotalFrames = 100,
            PerSecondMbps = new[] { 1.25, 2.5, 3.75, 2.0 },
            FramePackets = new[]
            {
                new FrameBitrateInfo { PtsTime = 0.0, SizeBytes = 4096, IsKeyframe = true },
                new FrameBitrateInfo { PtsTime = 0.04, SizeBytes = 1024, IsKeyframe = false },
                new FrameBitrateInfo { PtsTime = 2.0, SizeBytes = 3072, IsKeyframe = true },
            },
            KeyframeTimes = new[] { 0.0, 2.0 },
            MeanMbps = 2.375,
            MinMbps = 1.25,
            MaxMbps = 3.75,
            StdDevMbps = 0.9,
        };

        // Ожидаемые строки собираются той же интерполяцией, что и в SetData окна:
        // разделитель дробной части завязан на текущую культуру процесса.
        string expectedSubtitle =
            $"Кодек: {data.CodecName.ToUpperInvariant()} | Кадров: {data.TotalFrames} | Длительность: 00:04";
        string expectedMean = $"{data.MeanMbps:F2} Mbps";
        string expectedMax = $"{data.MaxMbps:F2} Mbps";
        string expectedMin = $"{data.MinMbps:F2} Mbps";

        BitrateViewerWindow? viewer = null;
        bool closed = false;
        try
        {
            var bitrateWindow = new BitrateViewerWindow(data, PageContext.SettingsManager, PageContext.LogService);
            viewer = bitrateWindow;
            bitrateWindow.Closed += (_, _) => closed = true;
            bitrateWindow.Activate();

            var texts = new List<string>();
            bool ready = await WaitUntilAsync(
                () =>
                {
                    texts = CollectVisualTexts(bitrateWindow.Content);
                    return texts.Contains(WindowsDialogsBitrateFileName, StringComparer.Ordinal)
                        && texts.Contains(expectedSubtitle, StringComparer.Ordinal);
                },
                WindowsDialogsContentTimeout);
            if (!ready)
            {
                return $"окно не отрисовало данные за {WindowsDialogsContentTimeout.TotalSeconds:F0} с: " +
                    $"в дереве {texts.Count} непустых текстовых элементов";
            }

            string[] expectedTexts =
            {
                WindowsDialogsBitrateFileName,
                expectedSubtitle,
                expectedMean,
                expectedMax,
                expectedMin,
            };
            List<string> missing = expectedTexts
                .Where(expected => !texts.Contains(expected, StringComparer.Ordinal))
                .ToList();
            if (missing.Count > 0)
            {
                return $"в окне нет ожидаемых текстов: {string.Join("; ", missing)}";
            }

            if (!string.Equals(bitrateWindow.Title, WindowsDialogsBitrateWindowTitle, StringComparison.Ordinal))
            {
                return $"заголовок окна «{bitrateWindow.Title}», ожидался «{WindowsDialogsBitrateWindowTitle}»";
            }

            outcome.BitrateSummary =
                $"{WindowsDialogsBitrateFileName}, «{expectedSubtitle}», " +
                $"средний {expectedMean}, макс {expectedMax}, мин {expectedMin}";

            bitrateWindow.Close();
            bool closedInTime = await WaitUntilAsync(() => closed, WindowsDialogsCloseTimeout);
            if (!closedInTime)
            {
                return "окно не закрылось после Close() за отведённое время";
            }

            return null;
        }
        finally
        {
            if (viewer is not null && !closed)
            {
                viewer.Close();
            }
        }
    }

    /// <summary>
    /// Проверяет окно визуальной синхронизации: создаёт два временных тихих WAV,
    /// открывает окно с индексами 0,0, ждёт завершения генерации осциллограмм
    /// (статус «Осциллограммы загружены.» или текст ошибки загрузки), сверяет
    /// заголовки, подпись фактического сдвига и доступность кнопки применения,
    /// затем закрывает окно. Временные файлы удаляются в finally.
    /// </summary>
    private static async Task<string?> CheckAudioSyncWindowAsync(WindowsDialogsOutcome outcome)
    {
        List<string> wavPaths = CreateSilentWavs("windows-dialogs", 2);
        AudioSyncWindow? syncWindow = null;
        bool closed = false;
        try
        {
            var windowLocal = new AudioSyncWindow(PageContext.CreateAudioWaveformService(), wavPaths[0], 0, wavPaths[1], 0);
            syncWindow = windowLocal;
            windowLocal.Closed += (_, _) => closed = true;
            windowLocal.Activate();

            string? errorText = null;
            string? finalStatus = null;
            string? status = null;
            var texts = new List<string>();
            bool loaded = await WaitUntilAsync(
                () =>
                {
                    texts = CollectVisualTexts(windowLocal.Content);
                    errorText = texts.FirstOrDefault(
                        text => text.StartsWith(WindowsDialogsAudioSyncErrorPrefix, StringComparison.Ordinal));
                    finalStatus = texts.FirstOrDefault(
                        text => WindowsDialogsAudioSyncFinalStatuses.Contains(text, StringComparer.Ordinal));
                    status = finalStatus
                        ?? texts.FirstOrDefault(
                            text => WindowsDialogsAudioSyncStatusPrefixes.Any(
                                prefix => text.StartsWith(prefix, StringComparison.Ordinal)));
                    Button? apply = FindVisualButton(windowLocal.Content, "Применить сдвиг");

                    // Готовность определяется фактическим состоянием окна: пики обеих
                    // осциллограмм загружены, индикатор остановлен, кнопка применения
                    // доступна и в дереве есть один из финальных статусов. Отложенный
                    // колбэк прогресса может перезаписать «Осциллограммы загружены.»
                    // текстом «Пересадка [100%]: Готово» уже после установки статуса.
                    return errorText is not null
                        || (windowLocal.HasWaveformsForSelfTest
                            && !windowLocal.IsWaveformLoadingForSelfTest
                            && apply is { IsEnabled: true }
                            && finalStatus is not null);
                },
                WindowsDialogsWaveformTimeout);
            if (errorText is not null)
            {
                return $"загрузка осциллограмм завершилась ошибкой: «{errorText}»";
            }

            if (!loaded || finalStatus is null)
            {
                return $"осциллограммы не загрузились за {WindowsDialogsWaveformTimeout.TotalSeconds:F0} с: " +
                    $"статус «{status ?? "не найден"}», HasWaveforms={windowLocal.HasWaveformsForSelfTest}, " +
                    $"загрузка активна={windowLocal.IsWaveformLoadingForSelfTest}, " +
                    $"в дереве {texts.Count} непустых текстовых элементов";
            }

            if (!windowLocal.HasWaveformsForSelfTest)
            {
                return "окно сообщило о загрузке, но данные осциллограмм не содержат пиков";
            }

            if (!string.Equals(windowLocal.Title, WindowsDialogsAudioSyncWindowTitle, StringComparison.Ordinal))
            {
                return $"заголовок окна «{windowLocal.Title}», ожидался «{WindowsDialogsAudioSyncWindowTitle}»";
            }

            string expectedNetOffset =
                windowLocal.FinalCalculatedShiftMs.ToString("+0.00;-0.00;0.00", CultureInfo.CurrentCulture) + " мс";
            string[] expectedTexts =
            {
                "Визуальная синхронизация дорожек",
                "Целевое видео (Оригинал)",
                "Пересаживаемая дорожка (Сдвигаемая)",
                expectedNetOffset,
            };
            List<string> missing = expectedTexts
                .Where(expected => !texts.Contains(expected, StringComparer.Ordinal))
                .ToList();
            if (missing.Count > 0)
            {
                return $"в окне нет ожидаемых текстов: {string.Join("; ", missing)}";
            }

            Button? applyButton = FindVisualButton(windowLocal.Content, "Применить сдвиг");
            if (applyButton is null)
            {
                return "не найдена кнопка «Применить сдвиг»";
            }

            if (!applyButton.IsEnabled)
            {
                return "кнопка «Применить сдвиг» осталась недоступной после загрузки осциллограмм";
            }

            outcome.AudioSyncSummary =
                $"статус «{status}», фактический сдвиг «{expectedNetOffset}», кнопка применения доступна";

            windowLocal.Close();
            bool closedInTime = await WaitUntilAsync(() => closed, WindowsDialogsCloseTimeout);
            if (!closedInTime)
            {
                return "окно не закрылось после Close() за отведённое время";
            }

            return null;
        }
        finally
        {
            if (syncWindow is not null && !closed)
            {
                syncWindow.Close();
            }

            DeleteTempFiles(wavPaths);
        }
    }

    /// <summary>
    /// Проверяет диалог «Что нового»: собирает синтетические заметки релиза
    /// (выжимка и две секции), сверяет шапку с версией и подвал до показа,
    /// показывает диалог через XamlRoot главной страницы, после открытия проверяет
    /// выжимку, заголовки секций и флажок «Больше не показывать» (не отмечен),
    /// закрывает кнопкой «Закрыть» через ButtonAutomationPeer и ждёт завершения
    /// ShowAsync. Настройки не затрагиваются: отказ от автопоказа пишется только
    /// при отмеченном флажке.
    /// </summary>
    private static async Task<string?> CheckWhatsNewDialogAsync(MainPage mainPage, WindowsDialogsOutcome outcome)
    {
        const string highlight = "Проверка окна «Что нового» в самотесте";
        const string addedItem = "Первый пункт добавленного";
        var notes = new ReleaseNotes(
            WindowsDialogsWhatsNewVersion,
            $"Версия {WindowsDialogsWhatsNewVersion}",
            new[] { highlight },
            new[]
            {
                new ReleaseNotesSection("Добавлено", new[] { addedItem }),
                new ReleaseNotesSection("Исправлено", new[] { "Первый пункт исправленного", "Второй пункт исправленного" }),
            },
            artPieceName: string.Empty);

        WhatsNewDialog? dialog = null;
        bool opened = false;
        bool closed = false;
        try
        {
            var whatsNewDialog = new WhatsNewDialog(notes, PageContext.SettingsViewModel, PageContext.LogService);
            dialog = whatsNewDialog;
            whatsNewDialog.Opened += (_, _) => opened = true;
            whatsNewDialog.Closed += (_, _) => closed = true;

            // До показа проверяем, что конструктор собрал содержание диалога:
            // шапку с версией и подвал с кнопкой закрытия (штатный Title
            // у диалога не задаётся — версия показана бейджем в шапке).
            List<string> initialTexts = CollectVisualTexts(whatsNewDialog.Content);
            if (!initialTexts.Contains(WindowsDialogsWhatsNewVersionTitle, StringComparer.Ordinal))
            {
                return $"в шапке нет заголовка версии «{WindowsDialogsWhatsNewVersionTitle}»: " +
                    $"первые тексты: {string.Join(" | ", initialTexts.Take(5))}";
            }

            if (FindVisualButton(whatsNewDialog.Content, "Закрыть") is null)
            {
                return "в подвале диалога не найдена кнопка «Закрыть»";
            }

            XamlRoot? xamlRoot = mainPage.XamlRoot;
            if (xamlRoot is null)
            {
                return "у главной страницы нет XamlRoot для показа диалога";
            }

            whatsNewDialog.XamlRoot = xamlRoot;
            Task<ContentDialogResult> showTask = AwaitContentDialogAsync(whatsNewDialog.ShowAsync());

            bool shown = await WaitUntilAsync(() => opened, WindowsDialogsContentTimeout);
            if (!shown)
            {
                return $"диалог не открылся за {WindowsDialogsContentTimeout.TotalSeconds:F0} с";
            }

            // После открытия шаблоны раскрыты: проверяем выжимку и секции целиком.
            var openTexts = new List<string>();
            var expanders = new List<SettingsExpander>();
            bool bodyReady = await WaitUntilAsync(
                () =>
                {
                    openTexts = CollectVisualTexts(whatsNewDialog.Content);
                    expanders = CollectVisualElements<SettingsExpander>(whatsNewDialog.Content);
                    return openTexts.Any(text => text.Contains(highlight, StringComparison.Ordinal))
                        && expanders.Count >= 2;
                },
                WindowsDialogsContentTimeout);
            if (!bodyReady && !openTexts.Any(text => text.Contains(highlight, StringComparison.Ordinal)))
            {
                return $"выжимка не отобразилась: текстов {openTexts.Count}, секций {expanders.Count}";
            }

            List<string> expanderHeaders = expanders
                .Select(expander => expander.Header as string ?? string.Empty)
                .ToList();
            if (!expanderHeaders.Contains("Добавлено (1)", StringComparer.Ordinal)
                || !expanderHeaders.Contains("Исправлено (2)", StringComparer.Ordinal))
            {
                return $"заголовки секций «{string.Join(", ", expanderHeaders)}», " +
                    "ожидались «Добавлено (1)» и «Исправлено (2)»";
            }

            CheckBox? optOutCheckBox = CollectVisualElements<CheckBox>(whatsNewDialog.Content)
                .FirstOrDefault(box => box.Content is string content && content == "Больше не показывать");
            if (optOutCheckBox is null)
            {
                return "не найден флажок «Больше не показывать»";
            }

            if (optOutCheckBox.IsChecked == true)
            {
                return "флажок «Больше не показывать» оказался установленным";
            }

            Button? closeButton = FindVisualButton(whatsNewDialog.Content, "Закрыть");
            if (closeButton is null)
            {
                return "кнопка «Закрыть» диалога не найдена";
            }

            if (!closeButton.IsEnabled)
            {
                return "кнопка «Закрыть» диалога недоступна";
            }

            new ButtonAutomationPeer(closeButton).Invoke();

            ContentDialogResult result;
            try
            {
                result = await showTask.WaitAsync(WindowsDialogsCloseTimeout);
            }
            catch (TimeoutException)
            {
                return $"показ диалога не завершился после нажатия «Закрыть» за {WindowsDialogsCloseTimeout.TotalSeconds:F0} с";
            }

            if (!closed)
            {
                return "событие Closed не пришло после закрытия диалога";
            }

            outcome.WhatsNewSummary =
                $"версия «{WindowsDialogsWhatsNewVersionTitle}», секции {notes.Sections.Count}, " +
                $"закрыт кнопкой «Закрыть» (результат {result})";
            return null;
        }
        finally
        {
            if (dialog is not null && opened && !closed)
            {
                dialog.Hide();
            }
        }
    }

    /// <summary>
    /// Оборачивает операцию показа ContentDialog в обычную задачу, чтобы её
    /// завершение можно было ждать вместе с тайм-аутом.
    /// </summary>
    private static async Task<ContentDialogResult> AwaitContentDialogAsync(
        Windows.Foundation.IAsyncOperation<ContentDialogResult> operation)
        => await operation;

    /// <summary>
    /// Собирает тексты всех TextBlock визуального дерева: проверка опирается на то,
    /// что реально показано пользователю, а не на приватные поля окон.
    /// </summary>
    private static List<string> CollectVisualTexts(object? root)
        => CollectVisualElements<TextBlock>(root)
            .Select(block => block.Text ?? string.Empty)
            .Where(text => !string.IsNullOrWhiteSpace(text))
            .ToList();

    /// <summary>
    /// Собирает все элементы указанного типа в визуальном дереве.
    /// </summary>
    private static List<T> CollectVisualElements<T>(object? root)
        where T : DependencyObject
    {
        var result = new List<T>();
        CollectVisualElements(root, result);
        return result;
    }

    /// <summary>
    /// Рекурсивно обходит визуальное дерево и собирает элементы указанного типа.
    /// </summary>
    private static void CollectVisualElements<T>(object? root, List<T> result)
        where T : DependencyObject
    {
        if (root is not DependencyObject node)
        {
            return;
        }

        if (node is T match)
        {
            result.Add(match);
        }

        int children = VisualTreeHelper.GetChildrenCount(node);
        for (int index = 0; index < children; index++)
        {
            CollectVisualElements(VisualTreeHelper.GetChild(node, index), result);
        }
    }

    /// <summary>
    /// Находит в визуальном дереве кнопку с указанной строковой надписью.
    /// </summary>
    private static Button? FindVisualButton(object? root, string content)
    {
        return CollectVisualElements<Button>(root).FirstOrDefault(button =>
            button.Content is string text && string.Equals(text, content, StringComparison.Ordinal));
    }
}

/// <summary>Наблюдаемые результаты шага windows-dialogs для строки отчёта.</summary>
internal sealed class WindowsDialogsOutcome
{
    /// <summary>Что показано и проверено в окне анализа битрейта.</summary>
    public string BitrateSummary { get; set; } = string.Empty;

    /// <summary>Что показано и проверено в окне визуальной синхронизации аудиодорожек.</summary>
    public string AudioSyncSummary { get; set; } = string.Empty;

    /// <summary>Что проверено в диалоге «Что нового» и как он закрыт.</summary>
    public string WhatsNewSummary { get; set; } = string.Empty;

    /// <summary>Краткая сводка наблюдаемых результатов для отчёта.</summary>
    public string Summary =>
        $"битрейт: {BitrateSummary}; аудио-синхронизация: {AudioSyncSummary}; что нового: {WhatsNewSummary}";
}
