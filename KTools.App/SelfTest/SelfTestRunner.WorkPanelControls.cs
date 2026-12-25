// -*- coding: utf-8 -*-
using System.Runtime.InteropServices;

using KTools_App.Core;
using KTools_App.Scripts;
using KTools_App.Services.Contracts;
using KTools_App.UI.Controls;
using KTools_App.UI.Pages;
using KTools_App.ViewModels;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;

namespace KTools_App.SelfTest;

internal static partial class SelfTestRunner
{
    /// <summary>
    /// Имя временного каталога, который вводится в поле выходного пути.
    /// </summary>
    private const string WorkPanelControlsTempDirectoryName = "ktools-selftest-out";

    /// <summary>
    /// Пауза после нажатия по кнопкам панели: обработчик пустой очереди и ранний
    /// выход предпросмотра выполняются синхронно, пауза нужна только чтобы
    /// отловленное регрессией окно или запуск обработки успели проявиться.
    /// </summary>
    private static readonly TimeSpan WorkPanelControlsSettleDelay = TimeSpan.FromMilliseconds(300);

    /// <summary>
    /// Делегат обратного вызова перечисления окон (возврат 1 — продолжать обход).
    /// </summary>
    private delegate int EnumWindowsCallback(IntPtr hWnd, IntPtr lParam);

    /// <summary>
    /// Перечисляет верхнеуровневые окна рабочего стола.
    /// </summary>
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("user32.dll", EntryPoint = "EnumWindows", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(EnumWindowsCallback callback, IntPtr lParam);

    /// <summary>
    /// Возвращает идентификатор процесса, владеющего окном.
    /// </summary>
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("user32.dll", EntryPoint = "GetWindowThreadProcessId", ExactSpelling = true)]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    /// <summary>
    /// Шаг workpanel-controls: живые действия на рабочей панели скрипта без запуска
    /// кодирования. Пустая очередь + кнопка действия (обработка не началась, текст
    /// кнопки не сменился на «Остановить»), кнопка установки зависимостей в баннере
    /// (клик по видимой кнопке или хук обработчика, когда баннер скрыт при
    /// установленных зависимостях; ожидается DependencySetupPage «Компоненты» с
    /// возвратом на панель), поле выходного каталога (ввод пути как пользователем,
    /// запись в настройки при включённом запоминании, отображение в поле и возврат
    /// исходного значения), вкладки панели (files/settings и правая панель настроек
    /// в альбомной раскладке) и кнопка предпросмотра (для скрипта не-субтитров
    /// скрыта, обработчик выходит по типу скрипта и окно не открывается). В конце
    /// приложение возвращается на главную, очередь и настройки возвращаются в
    /// исходное состояние.
    /// </summary>
    private static async Task<string?> CheckWorkPanelControlsAsync(
        Window window,
        MainPage mainPage,
        INavigationService navigation,
        ISettingsManager settingsManager,
        AbstractScript script,
        WorkPanelControlsOutcome outcome)
    {
        string? checksError = null;
        string? homeError = null;
        try
        {
            checksError = await RunWorkPanelControlsScenarioAsync(window, mainPage, navigation, settingsManager, script, outcome);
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
    /// Сценарий шага по порядку: открывает рабочую панель, выполняет проверки
    /// кнопок, поля пути, вкладок и предпросмотра и в finally возвращает
    /// настройки, очередь и состояние скрипта в исходный вид.
    /// </summary>
    private static async Task<string?> RunWorkPanelControlsScenarioAsync(
        Window window,
        MainPage mainPage,
        INavigationService navigation,
        ISettingsManager settingsManager,
        AbstractScript script,
        WorkPanelControlsOutcome outcome)
    {
        WorkPanel? panel = await OpenWorkPanelAsync(window, navigation, script);
        if (panel is null)
        {
            return $"панель скрипта '{script.Name}' не открылась за отведённое время";
        }

        bool loaded = await WaitUntilAsync(
            () => panel.IsLoaded && ReferenceEquals(panel.ViewModel.ActiveScript, script),
            NavigationTimeout);
        if (!loaded)
        {
            return $"панель скрипта '{script.Name}' не догрузилась за отведённое время";
        }

        string group = WorkPanelViewModel.DefaultOutputPathSettingsGroup;
        string outputKey = WorkPanelViewModel.GetScriptOutputPathKey(script.Name);
        string? savedOutputSetting = settingsManager.GetSetting<string?>(group, outputKey, null);
        string originalStatus = script.SavedStatusText;
        string originalLog = script.SavedLogText;
        string originalOutput = script.SavedOutputPath;
        double originalProgress = script.SavedGlobalProgress;
        bool originalLogExpanded = panel.ViewModel.IsLogExpanded;
        string originalVmPath = panel.ViewModel.OutputPath ?? string.Empty;
        string tempDirectory = Path.Combine(Path.GetTempPath(), WorkPanelControlsTempDirectoryName);

        try
        {
            Directory.CreateDirectory(tempDirectory);

            // 1. Пустая очередь и кнопка действия.
            string? error = await CheckEmptyQueueActionAsync(panel, script, outcome);

            // 2. Кнопка установки зависимостей в баннере (с навигацией и возвратом на панель).
            if (error is null)
            {
                (error, panel) = await CheckInstallDependenciesAsync(
                    window, mainPage, navigation, panel, script, outcome);
                if (error is null && panel is not null)
                {
                    bool reopenedLoaded = await WaitUntilAsync(
                        () => panel.IsLoaded && ReferenceEquals(panel.ViewModel.ActiveScript, script),
                        NavigationTimeout);
                    if (!reopenedLoaded)
                    {
                        error = $"после возврата с DependencySetupPage панель скрипта '{script.Name}' не догрузилась";
                    }
                }
            }

            // 3. Поле выходного каталога.
            if (error is null && panel is not null)
            {
                error = await CheckOutputPathFieldAsync(panel, settingsManager, script, tempDirectory, outcome);
            }

            // 4. Вкладки панели.
            if (error is null && panel is not null)
            {
                error = await CheckPanelTabsAsync(panel, script, outcome);
            }

            // 5. Кнопка предпросмотра субтитров.
            if (error is null && panel is not null)
            {
                error = await CheckPreviewButtonAsync(window, panel, script, outcome);
            }

            return error;
        }
        finally
        {
            RestoreWorkPanelControlsState(
                window,
                settingsManager,
                script,
                group,
                outputKey,
                savedOutputSetting,
                originalVmPath,
                originalStatus,
                originalLog,
                originalOutput,
                originalProgress,
                originalLogExpanded);

            try
            {
                if (Directory.Exists(tempDirectory))
                {
                    Directory.Delete(tempDirectory, true);
                }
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
    /// Проверка 1: при пустой очереди кнопка действия нажимается штатным путём
    /// автоматизации; обработка не должна начаться, текст кнопки не меняется,
    /// статус панели обновляется и отображается в текстовом блоке.
    /// </summary>
    private static async Task<string?> CheckEmptyQueueActionAsync(
        WorkPanel panel,
        AbstractScript script,
        WorkPanelControlsOutcome outcome)
    {
        panel.ClearFilesForSelfTest();
        bool cleared = await WaitUntilAsync(
            () => panel.ViewModel.Files.Count == 0,
            SettingsFieldTimeout);
        if (!cleared)
        {
            return $"очередь не очистилась перед нажатием кнопки действия: осталось {panel.ViewModel.Files.Count} файл(ов)";
        }

        if (panel.ViewModel.IsProcessing || script.IsProcessing)
        {
            return "до нажатия кнопки действия уже идёт обработка";
        }

        Button actionButton = panel.ActionButtonForSelfTest;
        string beforeContent = ReadButtonContent(actionButton);
        outcome.ActionButtonBefore = beforeContent;
        if (!actionButton.IsEnabled)
        {
            return $"кнопка действия «{beforeContent}» недоступна при пустой очереди: " +
                $"IsStartButtonEnabled = {panel.ViewModel.IsStartButtonEnabled}";
        }

        string beforeStatus = panel.ViewModel.StatusText;
        new ButtonAutomationPeer(actionButton).Invoke();

        bool handled = await WaitUntilAsync(
            () => panel.ViewModel.IsProcessing
                || (!string.Equals(panel.ViewModel.StatusText, beforeStatus, StringComparison.Ordinal)
                    && string.Equals(
                        panel.StatusTextBlockForSelfTest.Text,
                        panel.ViewModel.StatusText,
                        StringComparison.Ordinal)),
            SettingsFieldTimeout);

        string afterContent = ReadButtonContent(actionButton);
        outcome.ActionButtonAfter = afterContent;
        outcome.StatusAfterEmptyQueue = panel.ViewModel.StatusText;

        if (panel.ViewModel.IsProcessing || script.IsProcessing)
        {
            return $"нажатие кнопки «{beforeContent}» при пустой очереди запустило обработку: " +
                $"IsProcessing = {panel.ViewModel.IsProcessing}, скрипт {script.IsProcessing}";
        }

        if (!string.Equals(afterContent, beforeContent, StringComparison.Ordinal))
        {
            return $"текст кнопки действия изменился после нажатия по пустой очереди: «{beforeContent}» → «{afterContent}»";
        }

        if (!actionButton.IsEnabled)
        {
            return "кнопка действия стала недоступна после нажатия по пустой очереди";
        }

        if (panel.ViewModel.Files.Count != 0)
        {
            return $"после нажатия по пустой очереди в очереди появилось файлов: {panel.ViewModel.Files.Count}";
        }

        if (!handled)
        {
            return $"нажатие по пустой очереди не отразилось в статусе панели: остался «{beforeStatus}»";
        }

        return null;
    }

    /// <summary>
    /// Проверка 2: баннер недостающих зависимостей и кнопка «Установить».
    /// Если баннер открыт (зависимостей не хватает), кнопка нажимается штатной
    /// автоматизацией; если закрыт (все обязательные зависимости скрипта
    /// установлены и кнопка скрыта), нажатие идёт через хук обработчика. В обоих
    /// случаях ожидается навигация на DependencySetupPage с заголовком «Компоненты»
    /// и возврат на рабочую панель через OpenWorkPanelAsync.
    /// </summary>
    private static async Task<(string? Error, WorkPanel? Panel)> CheckInstallDependenciesAsync(
        Window window,
        MainPage mainPage,
        INavigationService navigation,
        WorkPanel panel,
        AbstractScript script,
        WorkPanelControlsOutcome outcome)
    {
        InfoBar warningBar = panel.DependencyWarningBarForSelfTest;
        if (warningBar.IsOpen != panel.ViewModel.IsDependencyWarningOpen)
        {
            return ($"баннер зависимостей: IsOpen = {warningBar.IsOpen}, модель IsDependencyWarningOpen = {panel.ViewModel.IsDependencyWarningOpen}", panel);
        }

        Button? installButton = panel.InstallDependenciesButtonForSelfTest;
        if (installButton is null)
        {
            return ("кнопка «Установить» в баннере недостающих зависимостей не найдена", panel);
        }

        string installContent = ReadButtonContent(installButton);
        if (string.IsNullOrWhiteSpace(installContent))
        {
            return ("кнопка установки зависимостей в баннере пуста", panel);
        }

        bool warningOpen = warningBar.IsOpen;
        outcome.DependencyBarOpen = warningOpen;
        if (warningOpen)
        {
            if (!installButton.IsEnabled)
            {
                return ($"баннер зависимостей открыт, но кнопка «{installContent}» недоступна", panel);
            }

            outcome.InstallInvocation = $"клик по кнопке «{installContent}»";
            new ButtonAutomationPeer(installButton).Invoke();
        }
        else
        {
            // Баннер скрыт, когда все обязательные зависимости скрипта установлены:
            // настоящую кнопку пользователь не видит, поэтому нажатие идёт через
            // хук того же обработчика InstallDependencies_Click.
            outcome.InstallInvocation = $"хук обработчика (баннер скрыт: зависимости установлены, кнопка «{installContent}»)";
            panel.InvokeInstallDependenciesForSelfTest();
        }

        DependencySetupPage? dependenciesPage = null;
        bool navigated = await WaitUntilAsync(
            () =>
            {
                dependenciesPage = FindDescendant<DependencySetupPage>(window.Content);
                return dependenciesPage is not null && IsHeaderTitle(mainPage, DependenciesHeaderTitle);
            },
            NavigationTimeout);
        if (!navigated || dependenciesPage is null)
        {
            return ($"нажатие кнопки установки зависимостей не открыло DependencySetupPage с заголовком " +
                $"«{DependenciesHeaderTitle}»: фактически {ReadCurrentPageName(mainPage)} с заголовком «{ReadHeaderTitle(mainPage)}»", panel);
        }

        WorkPanel? reopened = await OpenWorkPanelAsync(window, navigation, script);
        if (reopened is null)
        {
            return ($"после возврата с DependencySetupPage панель скрипта '{script.Name}' не открылась за отведённое время", panel);
        }

        return (null, reopened);
    }

    /// <summary>
    /// Проверка 3: ввод временного пути в поле выходного каталога тем же путём, что
    /// у пользователя (фокус в поле, текст, увод фокуса на кнопку действия).
    /// Отдельных обработчиков LostFocus/KeyDown у поля нет: привязка TextBox.Text
    /// с UpdateSourceTrigger=PropertyChanged публикует значение в модель сразу.
    /// Ожидается путь в модели, в поле и (при включённом закреплении) в настройках
    /// скрипта, затем возврат исходного значения тем же путём и его восстановление.
    /// </summary>
    private static async Task<string?> CheckOutputPathFieldAsync(
        WorkPanel panel,
        ISettingsManager settingsManager,
        AbstractScript script,
        string tempDirectory,
        WorkPanelControlsOutcome outcome)
    {
        TextBox? box = panel.OutputPathBoxForSelfTest;
        if (box is null)
        {
            return $"панель скрипта '{script.Name}': поле выходного каталога не построено";
        }

        string group = WorkPanelViewModel.DefaultOutputPathSettingsGroup;
        string outputKey = WorkPanelViewModel.GetScriptOutputPathKey(script.Name);
        string originalVm = panel.ViewModel.OutputPath ?? string.Empty;
        string originalText = box.Text ?? string.Empty;
        if (!string.Equals(originalVm, originalText, StringComparison.Ordinal))
        {
            return $"поле выходного каталога расходится с моделью до ввода: в поле «{originalText}», в модели «{originalVm}»";
        }

        if (!box.IsEnabled)
        {
            return "поле выходного каталога недоступно для ввода";
        }

        box.Focus(FocusState.Programmatic);
        box.Text = tempDirectory;
        LeaveOutputPathField(panel);

        bool applied = await WaitUntilAsync(
            () => string.Equals(panel.ViewModel.OutputPath, tempDirectory, StringComparison.Ordinal)
                && string.Equals(box.Text, tempDirectory, StringComparison.Ordinal),
            SettingsFieldTimeout);
        if (!applied)
        {
            return $"введённый выходной путь «{tempDirectory}» не дошёл до модели: в поле «{box.Text}», в модели «{panel.ViewModel.OutputPath}»";
        }

        // Закрепление читаем после ввода: смена пути может снять пин
        // (очистка поля), и проверка обязана следовать фактическому состоянию.
        if (panel.ViewModel.IsOutputPathPinned)
        {
            bool persisted = await WaitUntilAsync(
                () => string.Equals(
                    settingsManager.GetSetting<string?>(group, outputKey, null) ?? string.Empty,
                    tempDirectory,
                    StringComparison.Ordinal),
                SettingsFieldTimeout);
            if (!persisted)
            {
                return $"введённый выходной путь «{tempDirectory}» не сохранён в настройках скрипта '{script.Name}'";
            }
        }

        outcome.OutputPathRemembered = panel.ViewModel.IsOutputPathPinned;

        // Возврат исходного значения тем же путём — набором текста в поле.
        box.Focus(FocusState.Programmatic);
        box.Text = originalText;
        LeaveOutputPathField(panel);

        bool restored = await WaitUntilAsync(
            () => string.Equals(panel.ViewModel.OutputPath, originalVm, StringComparison.Ordinal)
                && string.Equals(box.Text, originalVm, StringComparison.Ordinal),
            SettingsFieldTimeout);
        if (!restored)
        {
            return $"исходный выходной путь «{originalVm}» не восстановлен: в поле «{box.Text}», в модели «{panel.ViewModel.OutputPath}»";
        }

        if (panel.ViewModel.IsOutputPathPinned)
        {
            bool settingRestored = await WaitUntilAsync(
                () => string.Equals(
                    settingsManager.GetSetting<string?>(group, outputKey, null) ?? string.Empty,
                    originalVm,
                    StringComparison.Ordinal),
                SettingsFieldTimeout);
            if (!settingRestored)
            {
                return $"исходный выходной путь «{originalVm}» не восстановлен в настройках скрипта '{script.Name}': " +
                    $"«{settingsManager.GetSetting<string?>(group, outputKey, null)}»";
            }
        }

        return null;
    }

    /// <summary>
    /// Проверка 4: переключение вкладок панели. В портретной раскладке вкладка
    /// «settings» меняет содержимое contentFrame (файлы ↔ настройки) и вкладка
    /// возвращается на первую; в альбомной раскладке вкладка настроек убрана из
    /// меню, настройки закреплены в rightSettingsFrame и правая область видима.
    /// </summary>
    private static async Task<string?> CheckPanelTabsAsync(
        WorkPanel panel,
        AbstractScript script,
        WorkPanelControlsOutcome outcome)
    {
        ScriptSettingsControl settingsControl = panel.SettingsControlForSelfTest;
        Frame contentFrame = panel.ContentFrameForSelfTest;

        panel.SelectTab("files");
        bool filesActive = await WaitUntilAsync(
            () => string.Equals(panel.SelectedTabTagForSelfTest, "files", StringComparison.Ordinal)
                && contentFrame.Content is not null
                && !ReferenceEquals(contentFrame.Content, settingsControl),
            SettingsFieldTimeout);
        if (!filesActive)
        {
            return $"вкладка «files» не стала активной: выбран «{panel.SelectedTabTagForSelfTest}», " +
                $"в contentFrame {(contentFrame.Content is null ? "пусто" : contentFrame.Content.GetType().Name)}";
        }

        object? filesContent = contentFrame.Content;
        bool settingsPinnedRight = ReferenceEquals(panel.RightSettingsFrameForSelfTest.Content, settingsControl);
        if (settingsPinnedRight)
        {
            if (!panel.RightSettingsAreaVisibleForSelfTest)
            {
                return "настройки закреплены в правом фрейме, но правая область скрыта";
            }

            if (panel.SettingsTabAvailableForSelfTest)
            {
                return "настройки закреплены справа, но вкладка «settings» осталась в меню";
            }

            outcome.TabsMode = "альбомная (настройки закреплены в rightSettingsFrame, активна «files»)";
            return null;
        }

        if (!panel.SettingsTabAvailableForSelfTest)
        {
            if (script.GetFullSettingsSchema().Count == 0)
            {
                outcome.TabsMode = "у скрипта нет схемы настроек, активна «files»";
                return null;
            }

            return $"вкладка «settings» отсутствует в меню панели скрипта '{script.Name}'";
        }

        panel.SelectTab("settings");
        bool settingsActive = await WaitUntilAsync(
            () => string.Equals(panel.SelectedTabTagForSelfTest, "settings", StringComparison.Ordinal)
                && ReferenceEquals(contentFrame.Content, settingsControl),
            SettingsFieldTimeout);
        if (!settingsActive)
        {
            return $"вкладка «settings» не переключила содержимое: выбран «{panel.SelectedTabTagForSelfTest}», " +
                $"в contentFrame {(contentFrame.Content is null ? "пусто" : contentFrame.Content.GetType().Name)}";
        }

        if (panel.RightSettingsFrameForSelfTest.Content is not null)
        {
            return "при выбранной вкладке «settings» правый фрейм настроек не пуст";
        }

        panel.SelectTab("files");
        bool filesBack = await WaitUntilAsync(
            () => string.Equals(panel.SelectedTabTagForSelfTest, "files", StringComparison.Ordinal)
                && ReferenceEquals(contentFrame.Content, filesContent),
            SettingsFieldTimeout);
        if (!filesBack)
        {
            return $"возврат на вкладку «files» не восстановил содержимое: выбран «{panel.SelectedTabTagForSelfTest}», " +
                $"в contentFrame {(contentFrame.Content is null ? "пусто" : contentFrame.Content.GetType().Name)}";
        }

        outcome.TabsMode = "вкладки files ↔ settings меняют contentFrame";
        return null;
    }

    /// <summary>
    /// Проверка 5: кнопка предпросмотра для скрипта не-субтитров скрыта; вызов её
    /// обработчика (ранний выход по типу скрипта) не открывает новое окно процесса
    /// и не меняет состояние панели/кнопки.
    /// </summary>
    private static async Task<string?> CheckPreviewButtonAsync(
        Window window,
        WorkPanel panel,
        AbstractScript script,
        WorkPanelControlsOutcome outcome)
    {
        Button previewButton = panel.PreviewButtonForSelfTest;
        outcome.PreviewVisibility = previewButton.Visibility.ToString();

        if (script is SubtitlesConvertScript)
        {
            outcome.PreviewVisibility = $"{previewButton.Visibility} (скрипт субтитров, проверка не-субтитров неприменима)";
            return null;
        }

        if (previewButton.Visibility != Visibility.Collapsed)
        {
            return $"кнопка предпросмотра для скрипта '{script.Name}' не скрыта: Visibility = {previewButton.Visibility}";
        }

        int windowsBefore = CountProcessTopLevelWindows();
        panel.InvokePreviewButtonForSelfTest();
        await Task.Delay(WorkPanelControlsSettleDelay);
        int windowsAfter = CountProcessTopLevelWindows();

        if (windowsAfter > windowsBefore)
        {
            return $"нажатие кнопки предпросмотра для скрипта '{script.Name}' открыло окно: " +
                $"окон процесса было {windowsBefore}, стало {windowsAfter}";
        }

        if (!previewButton.IsEnabled)
        {
            return "после нажатия кнопка предпросмотра стала недоступна (ранний выход по типу скрипта не сработал)";
        }

        if (previewButton.Visibility != Visibility.Collapsed)
        {
            return $"после нажатия кнопка предпросмотра изменила видимость: {previewButton.Visibility}";
        }

        if (panel.ViewModel.IsProcessing)
        {
            return "после нажатия кнопки предпросмотра панель перешла в обработку";
        }

        WorkPanel? current = FindDescendant<WorkPanel>(window.Content);
        if (!ReferenceEquals(current, panel))
        {
            return "после нажатия кнопки предпросмотра рабочая панель перестала быть текущей страницей";
        }

        return null;
    }

    /// <summary>
    /// Уводит фокус из поля выходного каталога тем же путём, что пользователь, —
    /// на доступную кнопку действия панели (LostFocus/Enter у поля своих
    /// обработчиков не имеют, значение публикует привязка TextBox.Text).
    /// </summary>
    private static void LeaveOutputPathField(WorkPanel panel)
    {
        Button actionButton = panel.ActionButtonForSelfTest;
        if (actionButton.IsEnabled)
        {
            actionButton.Focus(FocusState.Programmatic);
        }
    }

    /// <summary>
    /// Возвращает состояние панели, скрипта и настроек, снятое до шага:
    /// выходной путь в настройках скрипта, статус, журнал и прогресс скрипта,
    /// поле/модель пути и раскрытие журнала на активной панели.
    /// </summary>
    private static void RestoreWorkPanelControlsState(
        Window window,
        ISettingsManager settingsManager,
        AbstractScript script,
        string group,
        string outputKey,
        string? savedOutputSetting,
        string originalVmPath,
        string originalStatus,
        string originalLog,
        string originalOutput,
        double originalProgress,
        bool originalLogExpanded)
    {
        WorkPanel? current = FindDescendant<WorkPanel>(window.Content);
        bool active = current is not null && ReferenceEquals(current.ViewModel.ActiveScript, script);
        if (current is not null && active)
        {
            if (!string.Equals(current.ViewModel.OutputPath, originalVmPath, StringComparison.Ordinal))
            {
                current.ViewModel.OutputPath = originalVmPath;
            }
        }

        script.SavedLogText = originalLog;
        script.SavedStatusText = originalStatus;
        script.SavedGlobalProgress = originalProgress;
        script.SavedOutputPath = originalOutput;

        if (current is not null && active)
        {
            script.RaiseStateChanged();
            current.ViewModel.IsLogExpanded = originalLogExpanded;
        }

        settingsManager.SetSetting(group, outputKey, savedOutputSetting);
    }

    /// <summary>
    /// Текст кнопки для диагностических сообщений шага.
    /// </summary>
    private static string ReadButtonContent(Button button)
        => button.Content?.ToString() ?? string.Empty;

    /// <summary>
    /// Считает верхнеуровневые окна текущего процесса: позволяет убедиться, что
    /// нажатие скрытой кнопки предпросмотра не открыло новое окно.
    /// </summary>
    private static int CountProcessTopLevelWindows()
    {
        int count = 0;
        uint currentProcessId = (uint)Environment.ProcessId;
        EnumWindows(
            (hWnd, lParam) =>
            {
                _ = GetWindowThreadProcessId(hWnd, out uint processId);
                if (processId == currentProcessId)
                {
                    count++;
                }

                return 1;
            },
            IntPtr.Zero);
        return count;
    }
}

/// <summary>
/// Наблюдаемые свойства шага workpanel-controls для итоговой строки отчёта смоука.
/// </summary>
internal sealed class WorkPanelControlsOutcome
{
    /// <summary>Текст кнопки действия до нажатия по пустой очереди.</summary>
    public string ActionButtonBefore { get; set; } = string.Empty;

    /// <summary>Текст кнопки действия после нажатия по пустой очереди.</summary>
    public string ActionButtonAfter { get; set; } = string.Empty;

    /// <summary>Текст статуса панели после нажатия по пустой очереди.</summary>
    public string StatusAfterEmptyQueue { get; set; } = string.Empty;

    /// <summary>Признак открытого баннера недостающих зависимостей.</summary>
    public bool DependencyBarOpen { get; set; }

    /// <summary>Способ нажатия кнопки установки зависимостей.</summary>
    public string InstallInvocation { get; set; } = string.Empty;

    /// <summary>Наблюдаемый режим переключения вкладок панели.</summary>
    public string TabsMode { get; set; } = string.Empty;

    /// <summary>Признак записи введённого выходного пути в настройки скрипта.</summary>
    public bool OutputPathRemembered { get; set; }

    /// <summary>Наблюдаемая видимость кнопки предпросмотра.</summary>
    public string PreviewVisibility { get; set; } = string.Empty;

    /// <summary>Краткая сводка наблюдаемых свойств для отчёта.</summary>
    public string Summary =>
        $"кнопка действия «{ActionButtonBefore}»→«{ActionButtonAfter}», статус «{StatusAfterEmptyQueue}», " +
        $"баннер зависимостей {(DependencyBarOpen ? "открыт" : "скрыт")} ({InstallInvocation}), " +
        $"вкладки: {TabsMode}, выходной путь {(OutputPathRemembered ? "записан в настройки" : "без записи в настройки")}, " +
        $"предпросмотр: {PreviewVisibility}";
}
