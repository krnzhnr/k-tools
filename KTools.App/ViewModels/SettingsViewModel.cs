// -*- coding: utf-8 -*-
using System;

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;

using KTools_App.Core;
using KTools_App.Diagnostics;
using KTools_App.Services.Contracts;

namespace KTools_App.ViewModels;

/// <summary>
/// Сообщение для уведомления о том, что видимость вкладки логов была изменена.
/// </summary>
public sealed class LogsTabVisibilityChangedMessage
{
    /// <summary>Указывает, должна ли быть видима вкладка логов.</summary>
    public bool IsVisible { get; }

    /// <summary>
    /// Инициализирует новый экземпляр сообщения.
    /// </summary>
    public LogsTabVisibilityChangedMessage(bool isVisible)
    {
        IsVisible = isVisible;
    }
}

/// <summary>
/// Сообщение для уведомления об изменении темы оформления приложения.
/// </summary>
public sealed class ThemeChangedMessage
{
    /// <summary>Новая выбранная тема ("Light" или "Dark").</summary>
    public string NewTheme { get; }

    /// <summary>
    /// Инициализирует новый экземпляр сообщения.
    /// </summary>
    public ThemeChangedMessage(string newTheme)
    {
        NewTheme = newTheme;
    }
}

/// <summary>
/// Сообщение для уведомления об изменении типа фона (Mica/Acrylic/None) приложения.
/// </summary>
public sealed class BackdropChangedMessage
{
    /// <summary>Новый выбранный тип фона ("Mica", "Acrylic" или "None").</summary>
    public string NewBackdrop { get; }

    /// <summary>
    /// Инициализирует новый экземпляр сообщения.
    /// </summary>
    public BackdropChangedMessage(string newBackdrop)
    {
        NewBackdrop = newBackdrop;
    }
}

/// <summary>
/// Сообщение для уведомления об изменении видимости пилюль очереди (FPS, CFR/VFR).
/// Открытые списки файлов обновляют бейджики без перезахода на вкладку.
/// </summary>
public sealed class QueueBadgeVisibilityChangedMessage
{
}

/// <summary>
/// Сообщение об изменении переключателя «Запоминать выходные пути».
/// Открытая панель работы сразу сбрасывает путь при выключении, чтобы
/// результаты пошли в папки исходных файлов, а не в ранее запомненную.
/// </summary>
public sealed class OutputPathRememberingChangedMessage
{
    /// <summary>Новое состояние переключателя.</summary>
    public bool IsEnabled { get; }

    /// <summary>
    /// Инициализирует новый экземпляр сообщения.
    /// </summary>
    public OutputPathRememberingChangedMessage(bool isEnabled)
    {
        IsEnabled = isEnabled;
    }
}

/// <summary>
/// Пункт контекстного меню Проводника с отдельным переключателем (ишью #18).
/// Top-level тип для компилируемых привязок x:Bind в шаблонах.
/// Выбор пользователя хранится в группе Shell и применяется при регистрации.
/// </summary>
public sealed partial class ContextMenuScriptItem : ObservableObject
{
    /// <summary>Отображаемое имя скрипта.</summary>
    public string Name { get; }

    /// <summary>Код подпункта меню в реестре.</summary>
    public string Code { get; }

    /// <summary>Включён ли пункт в контекстное меню.</summary>
    [ObservableProperty]
    public partial bool IsEnabled { get; set; }

    /// <summary>
    /// Инициализирует пункт меню.
    /// </summary>
    public ContextMenuScriptItem(string name, string code, bool isEnabled)
    {
        Name = name;
        Code = code;
        IsEnabled = isEnabled;
    }
}

/// <summary>
/// Модель представления страницы настроек приложения.
/// Управляет всеми пользовательскими конфигурациями и синхронизирует их с SettingsManager.
/// </summary>
public partial class SettingsViewModel : ThreadSafeViewModel
{
    private const string SourceName = nameof(SettingsViewModel);

    /// <summary>Группа настроек интеграции с Проводником.</summary>
    private const string ShellSettingsGroup = "Shell";

    /// <summary>Ключ мастер-переключателя контекстного меню.</summary>
    private const string ContextMenuEnabledKey = "IsContextMenuEnabled";

    /// <summary>Ключ выбранных пунктов меню (список кодов; пусто — все пункты).</summary>
    private const string ContextMenuScriptsKey = "ContextMenuScripts";
    private readonly ISettingsManager _settingsManager;
    private readonly IDialogService _dialogService;
    private readonly IUpdateService _updateService;
    private readonly ILogService _logService;
    private readonly IPathManager _pathManager;
    private readonly IScriptRegistry _scriptRegistry;
    private readonly IInstallLocationService _installLocationService;

    /// <summary>
    /// Строка версии приложения для отображения в блоке "О программе".
    /// </summary>
    public string CurrentVersionText { get; }

    /// <summary>
    /// Путь к папке логов по умолчанию.
    /// </summary>
    public string DefaultLogDir { get; }

    /// <summary>
    /// Флаг процесса проверки обновлений.
    /// </summary>
    [ObservableProperty]
    public partial bool IsChecking { get; set; }

    /// <summary>
    /// Текст статуса проверки обновлений.
    /// </summary>
    [ObservableProperty]
    public partial string UpdateStatusText { get; set; }

    /// <summary>
    /// Указывает, доступно ли обновление.
    /// </summary>
    [ObservableProperty]
    public partial bool IsUpdateAvailable { get; set; }

    /// <summary>
    /// Метаданные доступного обновления.
    /// </summary>
    [ObservableProperty]
    public partial UpdateInfo? NewUpdateInfo { get; set; }

    /// <summary>
    /// Флаг процесса скачивания файла обновления.
    /// </summary>
    [ObservableProperty]
    public partial bool IsDownloading { get; set; }

    /// <summary>
    /// Прогресс скачивания обновления (от 0 до 100).
    /// </summary>
    [ObservableProperty]
    public partial int DownloadProgress { get; set; }

    /// <summary>
    /// Флаг перезаписи существующих файлов результатов обработки.
    /// </summary>
    [ObservableProperty]
    public partial bool OverwriteExisting { get; set; }

    /// <summary>
    /// Флаг имитации старой версии (1.0.0) для проверки обновлений.
    /// </summary>
    [ObservableProperty]
    public partial bool DebugSimulateOldVersion { get; set; }

    /// <summary>
    /// Флаг имитации доступности обновлений зависимостей для проверки UI.
    /// </summary>
    [ObservableProperty]
    public partial bool DebugSimulateDepUpdate { get; set; }

    partial void OnDebugSimulateDepUpdateChanged(bool value)
    {
        _dependencyManager.SetSimulatedUpdateAvailable("ffmpeg", value);
        _dependencyManager.SetSimulatedUpdateAvailable("mkvtoolnix", value);
        _dependencyManager.SetSimulatedUpdateAvailable("yt-dlp", value);
        _logService.Write("settings.debug.dependency_simulation", LogLevel.Debug, LogStatus.Changed, $"Имитация обновления зависимостей установлена: {value}", source: SourceName, properties: LogProps.Create("Changed", value).With("Group", "Debug"));
    }

    /// <summary>
    /// Флаг отключения действия кнопок обновления и скачивания (имитация пустышек).
    /// </summary>
    [ObservableProperty]
    public partial bool DebugDisableUpdateAction { get; set; }

    /// <summary>
    /// Видим ли раздел настроек отладки.
    /// </summary>
    [ObservableProperty]
    public partial bool IsDebugSettingsVisible { get; set; }

    /// <summary>
    /// Флаг очистки списка файлов перед добавлением новых.
    /// </summary>
    [ObservableProperty]
    public partial bool ClearListOnAdd { get; set; }

    /// <summary>
    /// Запоминать ли выходной путь между перезапусками приложения.
    /// По умолчанию включено.
    /// </summary>
    [ObservableProperty]
    public partial bool RememberOutputPaths { get; set; } = true;

    /// <summary>
    /// Количество параллельно выполняемых задач обработки медиа.
    /// </summary>
    [ObservableProperty]
    public partial int MaxParallelTasks { get; set; }

    /// <summary>
    /// Разрешить ли параллельное выполнение задач обработки.
    /// </summary>
    [ObservableProperty]
    public partial bool EnableParallel { get; set; }

    /// <summary>
    /// Количество одновременных потоков разборки контейнера.
    /// </summary>
    [ObservableProperty]
    public partial int MaxParallelDemuxTasks { get; set; }

    /// <summary>
    /// Разрешить ли параллельную разборку контейнеров очереди (по умолчанию выкл).
    /// </summary>
    [ObservableProperty]
    public partial bool EnableParallelDemux { get; set; }

    /// <summary>
    /// Максимально допустимый лимит потоков разборки, основанный на количестве ядер процессора.
    /// </summary>
    [ObservableProperty]
    public partial int MaxParallelDemuxLimit { get; set; }

    /// <summary>
    /// Максимально допустимый лимит параллельных задач обработки, основанный на количестве ядер процессора.
    /// </summary>
    [ObservableProperty]
    public partial int MaxParallelLimit { get; set; }

    /// <summary>
    /// Имя папки по умолчанию для сохранения выходных файлов.
    /// </summary>
    [ObservableProperty]
    public partial string DefaultOutputSubfolder { get; set; }

    /// <summary>
    /// Флаг автоматического создания и использования вложенных папок для вывода.
    /// </summary>
    [ObservableProperty]
    public partial bool UseAutoSubfolder { get; set; }

    /// <summary>
    /// Индекс выбранной темы оформления (0 - Темная, 1 - Светлая).
    /// </summary>
    [ObservableProperty]
    public partial int SelectedThemeIndex { get; set; }

    /// <summary>
    /// Индекс выбранного типа фона окон (0 - Mica, 1 - Acrylic, 2 - Обычный без эффектов).
    /// </summary>
    [ObservableProperty]
    public partial int SelectedBackdropIndex { get; set; }

    /// <summary>
    /// Флаг отображения вкладки логов в основном меню навигации.
    /// </summary>
    [ObservableProperty]
    public partial bool ShowLogsTab { get; set; }

    /// <summary>
    /// Показывать ли в очереди пилюлю частоты кадров.
    /// </summary>
    [ObservableProperty]
    public partial bool ShowFrameRateBadge { get; set; }

    /// <summary>
    /// Показывать ли в очереди пилюлю типа развёртки (CFR/VFR).
    /// </summary>
    [ObservableProperty]
    public partial bool ShowFrameModeBadge { get; set; }

    /// <summary>
    /// Режим отображения FPS и CFR/VFR в строке очереди:
    /// 0 — скрыто, 1 — пилюли, 2 — текстовой строкой.
    /// </summary>
    [ObservableProperty]
    public partial int QueueBadgeMode { get; set; }

    /// <summary>
    /// Активны ли тумблеры состава (FPS/режим): во всех режимах, кроме «Скрыто».
    /// Пилюли при этом видны только в режиме «Пилюли», в остальных скрыто всё.
    /// </summary>
    [ObservableProperty]
    public partial bool IsQueueBadgeTogglesEnabled { get; set; }

    /// <summary>
    /// Путь к пользовательской директории хранения файлов журналов (логов).
    /// </summary>
    [ObservableProperty]
    public partial string LogDir { get; set; }

    /// <summary>
    /// Флаг автоматической проверки доступных обновлений приложения при запуске.
    /// </summary>
    [ObservableProperty]
    public partial bool AutoCheckUpdates { get; set; }

    /// <summary>
    /// Показывать ли окно «Что нового» после обновления.
    /// </summary>
    [ObservableProperty]
    public partial bool ShowWhatsNewAfterUpdate { get; set; }

    /// <summary>
    /// Флаг включения предварительных версий (Pre-Releases) в проверку обновлений.
    /// </summary>
    [ObservableProperty]
    public partial bool IncludePreReleases { get; set; }

    /// <summary>
    /// Флаг включения переименования выходных файлов по регулярным выражениям (Regex).
    /// </summary>
    [ObservableProperty]
    public partial bool RenameEnableRegex { get; set; }

    /// <summary>
    /// Шаблон поиска (регулярное выражение) для переименования выходных файлов.
    /// </summary>
    [ObservableProperty]
    public partial string RenameRegexSearch { get; set; }

    /// <summary>
    /// Строка замены для переименования выходных файлов.
    /// </summary>
    [ObservableProperty]
    public partial string RenameRegexReplace { get; set; }

    /// <summary>
    /// Использовать ли регулярные выражения для переименования выходных файлов.
    /// </summary>
    [ObservableProperty]
    public partial bool RenameUseRegex { get; set; }

    /// <summary>
    /// Учитывать ли регистр при переименовании выходных файлов.
    /// </summary>
    [ObservableProperty]
    public partial bool RenameCaseSensitive { get; set; }

    /// <summary>
    /// Флаг включения интеграции с контекстным меню Проводника Windows.
    /// </summary>
    [ObservableProperty]
    public partial bool IsContextMenuEnabled { get; set; }

    /// <summary>
    /// Выбираемые пункты контекстного меню Проводника (ишью #18).
    /// </summary>
    public System.Collections.ObjectModel.ObservableCollection<ContextMenuScriptItem> ContextMenuScripts { get; } = new();

    /// <summary>
    /// Состояние последней фиксации пользовательской настройки.
    /// </summary>
    [ObservableProperty]
    public partial SettingCommitState LastCommitState { get; set; } = SettingCommitState.None;

    /// <summary>
    /// Типизированный код ошибки последней фиксации (PersistenceErrorCodes.None при успехе).
    /// </summary>
    [ObservableProperty]
    public partial string LastCommitErrorCode { get; set; } = PersistenceErrorCodes.None;

    private readonly IDependencyManager _dependencyManager;
    private bool _isApplyingManagerState;

    /// <summary>
    /// Инициализирует новый экземпляр SettingsViewModel с внедрением зависимостей.
    /// </summary>
    public SettingsViewModel(
        ISettingsManager settingsManager,
        IDialogService dialogService,
        IUpdateService updateService,
        ILogService logService,
        IPathManager pathManager,
        IScriptRegistry scriptRegistry,
        IDependencyManager dependencyManager,
        IInstallLocationService installLocationService)
    {
        _settingsManager = settingsManager ?? throw new ArgumentNullException(nameof(settingsManager));
        _dialogService = dialogService ?? throw new ArgumentNullException(nameof(dialogService));
        _updateService = updateService ?? throw new ArgumentNullException(nameof(updateService));
        _logService = logService ?? throw new ArgumentNullException(nameof(logService));
        _pathManager = pathManager ?? throw new ArgumentNullException(nameof(pathManager));
        _scriptRegistry = scriptRegistry ?? throw new ArgumentNullException(nameof(scriptRegistry));
        _dependencyManager = dependencyManager ?? throw new ArgumentNullException(nameof(dependencyManager));
        _installLocationService = installLocationService ?? throw new ArgumentNullException(nameof(installLocationService));

        UpdateStatusText = "Обновления не проверялись";
        DefaultOutputSubfolder = "KTools_Result";
        LogDir = string.Empty;
        RenameRegexSearch = string.Empty;
        RenameRegexReplace = string.Empty;

        CurrentVersionText = $"Версия {AppVersion.Resolve()} (WinAppSDK / WinUI 3)";
        DefaultLogDir = System.IO.Path.Combine(_pathManager.GetSettingsDirectory(), "logs");

        MaxParallelLimit = Environment.ProcessorCount;
        MaxParallelDemuxLimit = Environment.ProcessorCount;
        LoadCurrentSettings();
    }

    /// <summary>
    /// Загружает текущие значения настроек из SettingsManager в свойства ViewModel.
    /// Загрузка не является пользовательским изменением, поэтому фиксация в менеджере
    /// подавляется: чтение состояния никогда не порождает запись и не меняет кэш.
    /// </summary>
    private void LoadCurrentSettings()
    {
        _isApplyingManagerState = true;
        try
        {
            OverwriteExisting = _settingsManager.OverwriteExisting;
            ClearListOnAdd = _settingsManager.ClearListOnAdd;
            RememberOutputPaths = _settingsManager.RememberOutputPaths;
            EnableParallel = _settingsManager.EnableParallel;
            MaxParallelTasks = Math.Max(1, _settingsManager.MaxParallelTasks);
            EnableParallelDemux = _settingsManager.EnableParallelDemux;
            MaxParallelDemuxTasks = Math.Max(1, _settingsManager.MaxParallelDemuxTasks);
            DefaultOutputSubfolder = _settingsManager.DefaultOutputSubfolder;
            UseAutoSubfolder = _settingsManager.UseAutoSubfolder;

            SelectedThemeIndex = _settingsManager.Theme.ToLowerInvariant() switch
            {
                "dark" => 1,
                "light" => 2,
                _ => 0
            };

            SelectedBackdropIndex = _settingsManager.BackdropType.ToLowerInvariant() switch
            {
                "acrylic" => 1,
                "none" or "solid" => 2,
                _ => 0
            };

            ShowLogsTab = _settingsManager.ShowLogsTab;
            LogDir = _settingsManager.LogDir;
            ShowFrameRateBadge = _settingsManager.ShowFrameRateBadge;
            ShowFrameModeBadge = _settingsManager.ShowFrameModeBadge;
            QueueBadgeMode = Math.Clamp(_settingsManager.QueueBadgeMode, 0, 2);
            IsQueueBadgeTogglesEnabled = QueueBadgeMode != (int)QueueBadgeDisplayMode.Hidden;

            AutoCheckUpdates = _settingsManager.AutoCheckUpdates;
            ShowWhatsNewAfterUpdate = _settingsManager.ShowWhatsNewAfterUpdate;
            IncludePreReleases = _settingsManager.IncludePreReleases;
            RenameEnableRegex = _settingsManager.RenameEnableRegex;
            RenameRegexSearch = _settingsManager.RenameRegexSearch;
            RenameRegexReplace = _settingsManager.RenameRegexReplace;
            RenameUseRegex = _settingsManager.RenameUseRegex;
            RenameCaseSensitive = _settingsManager.RenameCaseSensitive;
            DebugSimulateOldVersion = _settingsManager.DebugSimulateOldVersion;
            DebugDisableUpdateAction = _settingsManager.DebugDisableUpdateAction;
            IsContextMenuEnabled = _settingsManager.GetSetting(ShellSettingsGroup, ContextMenuEnabledKey, false);
            RebuildContextMenuScripts(LoadEnabledContextMenuCodes());
        }
        finally
        {
            _isApplyingManagerState = false;
        }
    }

    partial void OnDebugDisableUpdateActionChanged(bool value)
    {
        CommitSetting("Debug", "DebugDisableUpdateAction", value, "Отключение действия кнопок обновления");
    }

    partial void OnOverwriteExistingChanged(bool value)
    {
        CommitSetting("General", "OverwriteExisting", value, "Перезапись существующих файлов");
    }

    partial void OnClearListOnAddChanged(bool value)
    {
        CommitSetting("General", "ClearListOnAdd", value, "Очистка списка файлов");
    }

    partial void OnRememberOutputPathsChanged(bool value)
    {
        if (_isApplyingManagerState)
        {
            return;
        }

        CommitSetting("General", "RememberOutputPaths", value, "Запоминание выходного пути");

        // Открытая панель работы сбрасывает текущий путь сразу после выключения
        // запоминания: иначе до перезапуска файлы уйдут в старую папку.
        WeakReferenceMessenger.Default.Send(new OutputPathRememberingChangedMessage(value));
    }

    partial void OnMaxParallelTasksChanged(int value)
    {
        // Если значение меньше 1 (например, слайдер перетащили в крайнее левое положение 0),
        // принудительно возвращаем его к 1 для предотвращения некорректной настройки.
        if (value < 1)
        {
            MaxParallelTasks = 1;
            return;
        }

        CommitSetting("General", "MaxParallelTasks", value, "Число параллельных задач");
    }

    partial void OnEnableParallelChanged(bool value)
    {
        CommitSetting("General", "EnableParallel", value, "Параллельное выполнение задач");
    }

    partial void OnMaxParallelDemuxTasksChanged(int value)
    {
        // Если значение меньше 1 (например, слайдер перетащили в крайнее левое положение 0),
        // принудительно возвращаем его к 1 для предотвращения некорректной настройки.
        if (value < 1)
        {
            MaxParallelDemuxTasks = 1;
            return;
        }

        CommitSetting("General", "MaxParallelDemuxTasks", value, "Число потоков разборки");
    }

    partial void OnEnableParallelDemuxChanged(bool value)
    {
        CommitSetting("General", "EnableParallelDemux", value, "Параллельная разборка контейнера");
    }

    partial void OnDefaultOutputSubfolderChanged(string value)
    {
        string subfolder = string.IsNullOrEmpty(value)
            ? "KTools_Result"
            : value;
        CommitSetting("General", "DefaultOutputSubfolder", subfolder, "Имя папки результатов");
    }

    partial void OnUseAutoSubfolderChanged(bool value)
    {
        CommitSetting("General", "UseAutoSubfolder", value, "Автопапка результатов");
    }

    partial void OnSelectedThemeIndexChanged(int value)
    {
        string newTheme = value switch
        {
            1 => "Dark",
            2 => "Light",
            _ => "System"
        };

        if (!_isApplyingManagerState)
        {
            CommitSetting("General", "Theme", newTheme, "Тема оформления");
        }

        WeakReferenceMessenger.Default.Send(new ThemeChangedMessage(newTheme));
    }

    partial void OnSelectedBackdropIndexChanged(int value)
    {
        string newBackdrop = value switch
        {
            1 => "Acrylic",
            2 => "None",
            _ => "Mica"
        };

        if (!_isApplyingManagerState)
        {
            CommitSetting("General", "BackdropType", newBackdrop, "Тип фона окон");
        }

        WeakReferenceMessenger.Default.Send(new BackdropChangedMessage(newBackdrop));
    }

    partial void OnShowLogsTabChanged(bool value)
    {
        if (!_isApplyingManagerState)
        {
            CommitSetting("Logging", "ShowLogsTab", value, "Вкладка журнала");
        }

        WeakReferenceMessenger.Default.Send(
            new LogsTabVisibilityChangedMessage(value));
    }

    partial void OnShowFrameRateBadgeChanged(bool value)
    {
        if (!_isApplyingManagerState)
        {
            CommitSetting("General", "ShowFrameRateBadge", value, "Пилюля частоты кадров");
        }

        WeakReferenceMessenger.Default.Send(new QueueBadgeVisibilityChangedMessage());
    }

    partial void OnShowFrameModeBadgeChanged(bool value)
    {
        if (!_isApplyingManagerState)
        {
            CommitSetting("General", "ShowFrameModeBadge", value, "Пилюля типа развёртки");
        }

        WeakReferenceMessenger.Default.Send(new QueueBadgeVisibilityChangedMessage());
    }

    partial void OnQueueBadgeModeChanged(int value)
    {
        // Защита от повреждённых значений: допустимы только 0 (скрыто), 1 (пилюли), 2 (текст).
        if (value < 0 || value > 2)
        {
            QueueBadgeMode = Math.Clamp(value, 0, 2);
            return;
        }

        IsQueueBadgeTogglesEnabled = value != (int)QueueBadgeDisplayMode.Hidden;

        if (!_isApplyingManagerState)
        {
            CommitSetting("General", "QueueBadgeMode", value, "Режим отображения очереди");
        }

        WeakReferenceMessenger.Default.Send(new QueueBadgeVisibilityChangedMessage());
    }

    partial void OnAutoCheckUpdatesChanged(bool value)
    {
        CommitSetting("Updates", "AutoCheckUpdates", value, "Проверка обновлений при запуске");
    }

    partial void OnShowWhatsNewAfterUpdateChanged(bool value)
    {
        CommitSetting("Updates", "ShowWhatsNewAfterUpdate", value, "Окно изменений после обновления");
    }

    /// <summary>
    /// Меняет флаг автопоказа без строки статуса: вызывается из окна
    /// «Что нового», где подтверждение сохранения неуместно.
    /// </summary>
    internal void SetShowWhatsNewAfterUpdateSilent(bool value)
    {
        _settingsManager.ShowWhatsNewAfterUpdate = value;
        _isApplyingManagerState = true;
        try
        {
            ShowWhatsNewAfterUpdate = value;
        }
        finally
        {
            _isApplyingManagerState = false;
        }
    }

    partial void OnIncludePreReleasesChanged(bool value)
    {
        CommitSetting("Updates", "IncludePreReleases", value, "Предварительные версии");
    }

    partial void OnDebugSimulateOldVersionChanged(bool value)
    {
        CommitSetting("Debug", "DebugSimulateOldVersion", value, "Имитация старой версии");
    }

    partial void OnRenameEnableRegexChanged(bool value)
    {
        CommitSetting("General", "RenameEnableRegex", value, "Переименование по регулярным выражениям");
    }

    partial void OnRenameRegexSearchChanged(string value)
    {
        CommitSetting("General", "RenameRegexSearch", value, "Шаблон поиска при переименовании");
    }

    partial void OnRenameRegexReplaceChanged(string value)
    {
        CommitSetting("General", "RenameRegexReplace", value, "Шаблон замены при переименовании");
    }

    partial void OnRenameUseRegexChanged(bool value)
    {
        CommitSetting("General", "RenameUseRegex", value, "Использование регулярных выражений");
    }

    partial void OnRenameCaseSensitiveChanged(bool value)
    {
        CommitSetting("General", "RenameCaseSensitive", value, "Учёт регистра при переименовании");
    }

    partial void OnIsContextMenuEnabledChanged(bool value)
    {
        if (!_isApplyingManagerState)
        {
            ApplySettingCommit(
                "Интеграция с контекстным меню Проводника",
                PersistenceResult.Normalize(
                    _settingsManager.SetSetting(ShellSettingsGroup, ContextMenuEnabledKey, value)));
        }

        RefreshShellRegistration();
    }

    /// <summary>
    /// Читает выбранные коды пунктов меню из группы Shell (ишью #18).
    /// Null означает отсутствие выбора — все пункты; пустой список —
    /// «не выбран ни один пункт», он хранится как есть, а не сводится к null.
    /// </summary>
    private List<string>? LoadEnabledContextMenuCodes()
    {
        return _settingsManager.GetSetting(ShellSettingsGroup, ContextMenuScriptsKey, (List<string>?)null);
    }

    /// <summary>
    /// Собирает коды включённых пунктов для регистрации (ишью #18).
    /// Пустой список означает «ни один пункт не выбран».
    /// </summary>
    private List<string> CollectEnabledContextMenuCodes()
    {
        var codes = new List<string>(ContextMenuScripts.Count);
        foreach (ContextMenuScriptItem item in ContextMenuScripts)
        {
            if (item.IsEnabled)
            {
                codes.Add(item.Code);
            }
        }

        return codes;
    }

    /// <summary>
    /// Перестраивает список выбираемых пунктов меню из реестра скриптов (ишью #18).
    /// Подписки старых элементов снимаются, начальные значения выставляются до подписки,
    /// поэтому перестроение не порождает запись и не трогает реестр.
    /// </summary>
    /// <param name="enabledCodes">Выбранные коды; null — все пункты включены, пусто — все выключены.</param>
    private void RebuildContextMenuScripts(List<string>? enabledCodes)
    {
        foreach (ContextMenuScriptItem oldItem in ContextMenuScripts)
        {
            oldItem.PropertyChanged -= OnContextMenuScriptItemChanged;
        }

        ContextMenuScripts.Clear();

        var enabled = enabledCodes is null
            ? null
            : new HashSet<string>(enabledCodes, StringComparer.Ordinal);

        foreach (AbstractScript script in _scriptRegistry.Scripts ?? Enumerable.Empty<AbstractScript>())
        {
            var item = new ContextMenuScriptItem(
                script.Name,
                ShellIntegration.GetScriptCode(script.Name),
                enabled is null || enabled.Contains(ShellIntegration.GetScriptCode(script.Name)));
            item.PropertyChanged += OnContextMenuScriptItemChanged;
            ContextMenuScripts.Add(item);
        }
    }

    /// <summary>
    /// Фиксирует смену отдельного пункта меню: сохраняет выбор в группе Shell
    /// и перерегистрирует интеграцию с новым набором (ишью #18).
    /// </summary>
    private void OnContextMenuScriptItemChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (_isApplyingManagerState)
        {
            return;
        }

        if (!string.Equals(e.PropertyName, nameof(ContextMenuScriptItem.IsEnabled), StringComparison.Ordinal))
        {
            return;
        }

        CommitSetting(ShellSettingsGroup, ContextMenuScriptsKey, CollectEnabledContextMenuCodes(), "Пункты контекстного меню");
        RefreshShellRegistration();
    }

    /// <summary>
    /// Применяет текущее состояние интеграции к реестру (ишью #18):
    /// включённая интеграция регистрирует выбранные пункты, выключенная — снимает все.
    /// Пустой выбор при включённой интеграции снимает подразделы и удаляет корневые ключи.
    /// </summary>
    private void RefreshShellRegistration()
    {
        bool persisted = _isApplyingManagerState || LastCommitState == SettingCommitState.Persisted;

        try
        {
            if (IsContextMenuEnabled)
            {
                var exePath = Environment.ProcessPath;
                if (!string.IsNullOrEmpty(exePath))
                {
                    List<string> scriptNames = (_scriptRegistry.Scripts ?? Enumerable.Empty<AbstractScript>()).Select(s => s.Name).ToList();
                    List<string> enabledCodes = CollectEnabledContextMenuCodes();
                    if (enabledCodes.Count == 0)
                    {
                        ShellIntegration.Unregister();
                        _logService.Write(SettingsEventIds.DefaultsDeferred, persisted ? LogLevel.Info : LogLevel.Warning, persisted ? LogStatus.Succeeded : LogStatus.Changed, persisted ? "Интеграция с контекстным меню Проводника включена, но пункты не выбраны: подразделы сняты, настройка сохранена" : "Интеграция с контекстным меню Проводника включена, но пункты не выбраны: подразделы сняты только в текущем сеансе, настройка не сохранена", source: SourceName, properties: LogProps.Create("Key", "ShellIntegrationEnabled").With("Persisted", persisted).With("Count", 0));
                        return;
                    }

                    int count = enabledCodes.Count;
                    ShellIntegration.Register(exePath, scriptNames, enabledCodes);
                    _logService.Write(SettingsEventIds.DefaultsDeferred, persisted ? LogLevel.Info : LogLevel.Warning, persisted ? LogStatus.Succeeded : LogStatus.Changed, persisted ? $"Интеграция с контекстным меню Проводника включена ({count} пунктов), настройка сохранена" : $"Интеграция с контекстным меню Проводника включена ({count} пунктов) только в текущем сеансе, настройка не сохранена", source: SourceName, properties: LogProps.Create("Key", "ShellIntegrationEnabled").With("Persisted", persisted).With("Count", count));
                }
            }
            else
            {
                ShellIntegration.Unregister();
                _logService.Write(SettingsEventIds.DefaultsDeferred, persisted ? LogLevel.Info : LogLevel.Warning, persisted ? LogStatus.Succeeded : LogStatus.Changed, persisted ? "Интеграция с контекстным меню Проводника отключена, настройка сохранена" : "Интеграция с контекстным меню Проводника отключена только в текущем сеансе, настройка не сохранена", source: SourceName, properties: LogProps.Create("Key", "ShellIntegrationEnabled").With("Persisted", persisted));
            }
        }
        catch (Exception ex)
        {
            _logService.Write("settings.shell_integration.change_failed", LogLevel.Warning, LogStatus.Failed, "Состояние интеграции с контекстным меню не изменено", ex, SourceName, properties: LogProps.Create("Key", "ShellIntegrationEnabled").With("ErrorCode", "SHELL_INTEGRATION_CHANGE_FAILED").With("Persisted", false));
            _ = _dialogService.ShowMessageAsync(
                "Ошибка интеграции",
                "Не удалось изменить состояние интеграции с контекстным меню. Подробности записаны в журнал.");
        }
    }

    /// <summary>
    /// Фиксирует пользовательское изменение настройки и публикует типизированный результат.
    /// Значение параметра в журнал и в интерфейс не попадает.
    /// </summary>
    /// <typeparam name="T">Тип значения настройки.</typeparam>
    /// <param name="group">Группа настройки.</param>
    /// <param name="key">Ключ настройки.</param>
    /// <param name="value">Новое значение.</param>
    /// <param name="displayName">Понятное пользователю название настройки.</param>
    private void CommitSetting<T>(string group, string key, T value, string displayName)
    {
        if (_isApplyingManagerState)
        {
            return;
        }

        ApplySettingCommit(
            displayName,
            PersistenceResult.Normalize(_settingsManager.SetSetting(group, key, value)));
    }

    /// <summary>
    /// Переводит типизированный результат persistence в наблюдаемое состояние фиксации.
    /// </summary>
    /// <param name="displayName">Понятное пользователю название настройки.</param>
    /// <param name="result">Результат операции сохранения.</param>
    private void ApplySettingCommit(string displayName, PersistenceResult result)
    {
        LastCommitErrorCode = result.ErrorCode;

        if (result.IsFailure)
        {
            LastCommitState = SettingCommitState.Failed;
            string failureSummary = $"{displayName}: изменено только в текущем сеансе, сохранить не удалось ({result.ErrorCode}). {result.UserSummary}";
            _logService.Write("settings.persistence.deferred", LogLevel.Warning, LogStatus.Changed, failureSummary, source: SourceName, properties: LogProps.Create("Persisted", false).With("Group", "Persistence"));
            return;
        }

        if (result.IsPending)
        {
            LastCommitState = SettingCommitState.ChangedInMemory;
            return;
        }

        if (result.ChangedCount == 0)
        {
            LastCommitState = SettingCommitState.None;
            return;
        }

        LastCommitState = SettingCommitState.Persisted;
    }

    /// <summary>
    /// Устанавливает путь к директории хранения логов.
    /// Каталог активной сессии журналирования не переинициализируется:
    /// изменение применяется со следующего запуска приложения и только при
    /// подтверждённой записи настройки на диск.
    /// </summary>
    /// <param name="path">Новый путь к каталогу логов.</param>
    /// <returns>Результат сохранения настройки.</returns>
    public PersistenceResult SetLogDirectory(string path)
    {
        PersistenceResult result = PersistenceResult.Normalize(_settingsManager.SetLogDirectory(path));

        if (result.IsSuccess && result.Persisted)
        {
            LogDir = path;
            LastCommitState = SettingCommitState.Persisted;
            LastCommitErrorCode = result.ErrorCode;
            return result;
        }

        LastCommitState = SettingCommitState.Failed;
        LastCommitErrorCode = result.ErrorCode;
        string failureSummary = $"Каталог журналирования не сохранён ({result.ErrorCode}). {PersistenceSummaries.NextLaunchLost}";
        _logService.Write("settings.persistence.deferred", LogLevel.Warning, LogStatus.Changed, failureSummary, source: SourceName, properties: LogProps.Create("Persisted", false).With("Group", "Persistence"));
        return result;
    }

    /// <summary>
    /// Сбрасывает настройки приложения к исходным значениям по умолчанию.
    /// Перед сбросом запрашивает подтверждение у пользователя.
    /// </summary>
    [RelayCommand]
    private async System.Threading.Tasks.Task ResetSettingsAsync()
    {
        bool confirm = await _dialogService.ShowConfirmationAsync(
            "Сброс настроек",
            "Вы уверены, что хотите восстановить все настройки по умолчанию?",
            "Да",
            "Отмена");

        if (!confirm)
        {
            return;
        }

        PersistenceResult resetResult = PersistenceResult.Normalize(
            _settingsManager.ResetToDefaults(
                new ScriptRegistrySettingsDefaultsProvider(_scriptRegistry),
                BuildResetDefaults()));

        ApplyResetToViewModel();

        if (resetResult.IsSuccess && resetResult.Persisted)
        {
            LastCommitState = SettingCommitState.Persisted;
            LastCommitErrorCode = PersistenceErrorCodes.None;
            await _dialogService.ShowMessageAsync(
                "Настройки сброшены",
                "Все настройки сброшены к значениям по умолчанию и сохранены на диск.");
            return;
        }

        LastCommitState = SettingCommitState.Failed;
        LastCommitErrorCode = resetResult.ErrorCode;
        string resetSummary = $"Сброс настроек не сохранён на диск ({resetResult.ErrorCode}). {resetResult.UserSummary}";
        _logService.Write("settings.persistence.deferred", LogLevel.Warning, LogStatus.Changed, resetSummary, source: SourceName, properties: LogProps.Create("Persisted", false).With("Group", "Persistence"));

        await _dialogService.ShowMessageAsync(
            "Сброс не сохранён",
            $"Настройки сброшены к значениям по умолчанию, но не записаны на диск ({resetResult.ErrorCode}). {resetResult.UserSummary}");
    }

    /// <summary>
    /// Формирует явный набор значений по умолчанию для сброса.
    /// Шаблоны переименования и флаг интеграции с контекстным меню входят в набор,
    /// поэтому сброс действительно очищает их, а не только переключатели страницы.
    /// </summary>
    private static List<KeyValuePair<string, object?>> BuildResetDefaults()
    {
        return new List<KeyValuePair<string, object?>>(22)
        {
            new("General/OverwriteExisting", false),
            new("General/ClearListOnAdd", false),
            new("General/RememberOutputPaths", true),
            new("General/EnableParallel", true),
            new("General/MaxParallelTasks", Math.Max(1, Environment.ProcessorCount / 2)),
            new("General/EnableParallelDemux", false),
            new("General/MaxParallelDemuxTasks", Math.Max(1, Environment.ProcessorCount / 2)),
            new("General/DefaultOutputSubfolder", "KTools_Result"),
            new("General/UseAutoSubfolder", false),
            new("General/Theme", "Dark"),
            new("General/BackdropType", "Mica"),
            new("General/RenameEnableRegex", false),
            new("General/RenameRegexSearch", string.Empty),
            new("General/RenameRegexReplace", string.Empty),
            new("General/RenameUseRegex", true),
            new("General/RenameCaseSensitive", false),
            new("General/SearchTemplates", SettingsDefaults.GetDefaultSearchTemplates()),
            new("General/ReplaceTemplates", SettingsDefaults.GetDefaultReplaceTemplates()),
            new("General/ShowFrameRateBadge", false),
            new("General/ShowFrameModeBadge", false),
            new("General/QueueBadgeMode", 0),
            new(UI.Controls.DemuxScrollTipTracker.SettingsGroup + "/" + UI.Controls.DemuxScrollTipTracker.SettingsKey, false),
            new("Logging/ShowLogsTab", false),
            new("Logging/LogDir", string.Empty),
            new("Updates/AutoCheckUpdates", true),
            new("Updates/ShowWhatsNewAfterUpdate", true),
            new("Updates/IncludePreReleases", true),
            new("Debug/DebugSimulateOldVersion", false),
            new("Debug/DebugDisableUpdateAction", false),
            new("Shell/IsContextMenuEnabled", false),
            // Сброс выбора пунктов: null удаляет ключ, снова действуют все пункты.
            new("Shell/ContextMenuScripts", (object?)null)
        };
    }

    /// <summary>
    /// Синхронизирует свойства модели представления со сброшенным состоянием.
    /// Все изменения проходят через свойства и события, поэтому интеграция с контекстным
    /// меню снимается, а сообщения о теме и фоне отправляются подписчикам.
    /// </summary>
    private void ApplyResetToViewModel()
    {
        _isApplyingManagerState = true;
        try
        {
            OverwriteExisting = false;
            ClearListOnAdd = false;
            RememberOutputPaths = true;
            EnableParallel = true;
            MaxParallelTasks = Math.Max(1, Environment.ProcessorCount / 2);
            EnableParallelDemux = false;
            MaxParallelDemuxTasks = Math.Max(1, Environment.ProcessorCount / 2);
            DefaultOutputSubfolder = "KTools_Result";
            UseAutoSubfolder = false;
            SelectedThemeIndex = 1;
            SelectedBackdropIndex = 0;
            ShowLogsTab = false;
            LogDir = string.Empty;
            ShowFrameRateBadge = false;
            ShowFrameModeBadge = false;
            QueueBadgeMode = 0;
            IsQueueBadgeTogglesEnabled = false;
            // Флаг одноразовой подсказки разборки (DemuxScrollTipShown) отдельного свойства
            // в модели не имеет: трекер читает менеджер напрямую, а ResetToDefaults уже
            // записал false из набора выше, поэтому синхронизировать здесь нечего.
            AutoCheckUpdates = true;
            ShowWhatsNewAfterUpdate = true;
            IncludePreReleases = true;
            RenameEnableRegex = false;
            RenameRegexSearch = string.Empty;
            RenameRegexReplace = string.Empty;
            RenameUseRegex = true;
            RenameCaseSensitive = false;
            DebugSimulateOldVersion = false;
            DebugDisableUpdateAction = false;
            IsContextMenuEnabled = false;
            RebuildContextMenuScripts(null);
            IsDebugSettingsVisible = false;
        }
        finally
        {
            _isApplyingManagerState = false;
        }
    }

    /// <summary>
    /// Выполняет проверку наличия обновлений на основе текущих настроек пользователя.
    /// </summary>
    [RelayCommand]
    public async System.Threading.Tasks.Task CheckForUpdatesAsync()
    {
        if (IsChecking) return;

        if (DebugDisableUpdateAction)
        {
            _logService.Write("settings.debug.update_check_blocked", LogLevel.Debug, LogStatus.Skipped, "Проверка обновлений заблокирована отладочным переключателем", source: SourceName, properties: LogProps.Create("Reason", "DebugToggle").With("Group", "Update"));
            return;
        }

        IsChecking = true;
        UpdateStatusText = "Выполняется проверка обновлений...";
        IsUpdateAvailable = false;
        NewUpdateInfo = null;

        try
        {
            var update = await _updateService.CheckForUpdatesAsync(IncludePreReleases);
            if (update != null)
            {
                NewUpdateInfo = update;
                IsUpdateAvailable = true;
                UpdateStatusText = $"Доступна новая версия: {update.Version}";
            }
            else
            {
                UpdateStatusText = "Установлена последняя версия приложения";
            }
        }
        catch (Exception ex)
        {
            UpdateStatusText = "Не удалось выполнить проверку обновлений";
            _logService.Write("app.update.check_failed", LogLevel.Warning, LogStatus.Failed, "Ручная проверка обновлений не завершена", ex, SourceName, properties: LogProps.Create("ErrorCode", "UPDATE_CHECK_FAILED").With("Reason", "Manual").With("Retryable", true));
            await _dialogService.ShowMessageAsync(
                "Ошибка",
                "Не удалось проверить обновления. Подробности записаны в журнал.");
        }
        finally
        {
            IsChecking = false;
        }
    }

    /// <summary>
    /// Проверяет запуск из неосновной копии перед обновлением: тихая установка
    /// обновляет зарегистрированную папку, а не текущую, поэтому эта копия останется старой.
    /// Возвращает true, если обновление нужно прервать (выполнен или запрошен переход к основной копии).
    /// </summary>
    private async System.Threading.Tasks.Task<bool> TryRedirectStaleCopyBeforeUpdateAsync()
    {
        StaleCopyInfo? staleCopy;
        try
        {
            staleCopy = _installLocationService.DetectStaleCopy();
        }
        catch (Exception ex)
        {
            _logService.Write("settings.update.stale_copy_check_failed", LogLevel.Warning, LogStatus.Failed, "Проверка неосновной копии перед обновлением не выполнена, обновление продолжается", ex, SourceName, properties: LogProps.Create("ErrorCode", "UPDATE_STALE_COPY_CHECK_FAILED").With("Group", "Update").With("Retryable", true));
            return false;
        }

        if (staleCopy is null || !staleCopy.ShouldWarn)
        {
            return false;
        }

        _logService.Write("settings.update.stale_copy_warned", LogLevel.Warning, LogStatus.Changed, "Обновление запрошено из неосновной копии: установщик обновит зарегистрированную папку, а не текущую", source: SourceName, properties: LogProps.Create("Version", staleCopy.RegisteredVersion).With("Reason", "StaleCopy").With("Group", "Update"));

        bool openMain = await _dialogService.ShowConfirmationAsync(
            "Обновление установится в другую папку",
            $"Эта копия версии {staleCopy.CurrentVersion} запущена из папки:{Environment.NewLine}{staleCopy.CurrentDirectory}"
                + $"{Environment.NewLine}{Environment.NewLine}Обновление будет установлено в основную папку:{Environment.NewLine}{staleCopy.RegisteredDirectory}"
                + $"{Environment.NewLine}{Environment.NewLine}Открыть основную копию вместо обновления этой?",
            "Открыть основную",
            "Обновить всё равно");

        if (!openMain)
        {
            return false;
        }

        if (_installLocationService.TryLaunchRegisteredCopy(staleCopy))
        {
            ExitToTakeover();
            return true;
        }

        await _dialogService.ShowMessageAsync(
            "Не удалось открыть основную копию",
            $"Запустите вручную файл:{Environment.NewLine}{staleCopy.RegisteredExecutablePath}");
        return true;
    }

    /// <summary>
    /// Завершает текущую копию после запуска основной: место первичного экземпляра
    /// освобождается, и основная копия с флагом захвата занимает его.
    /// Вызывается из UI-потока команды обновления.
    /// </summary>
    private void ExitToTakeover()
    {
        try
        {
            Microsoft.UI.Xaml.Application.Current?.Exit();
        }
        catch (Exception ex)
        {
            _logService.Write("settings.update.takeover_exit_failed", LogLevel.Warning, LogStatus.PartiallySucceeded, "Основная копия запущена, но завершить текущую копию автоматически не удалось, закройте её вручную", ex, SourceName, properties: LogProps.Create("ErrorCode", "UPDATE_TAKEOVER_EXIT_FAILED").With("Group", "Update"));
        }
    }

    /// <summary>
    /// Запускает скачивание и установку найденного обновления.
    /// </summary>
    [RelayCommand]
    public async System.Threading.Tasks.Task DownloadAndInstallUpdateAsync()
    {
        if (NewUpdateInfo == null || IsDownloading) return;

        if (DebugDisableUpdateAction)
        {
            _logService.Write("settings.debug.update_install_blocked", LogLevel.Debug, LogStatus.Skipped, "Загрузка и установка обновлений заблокирована отладочным переключателем", source: SourceName, properties: LogProps.Create("Reason", "DebugToggle").With("Group", "Update"));
            return;
        }

        if (await TryRedirectStaleCopyBeforeUpdateAsync())
        {
            return;
        }

        IsDownloading = true;
        DownloadProgress = 0;

        try
        {
            await _updateService.DownloadAndInstallUpdateAsync(
                NewUpdateInfo.DownloadUrl,
                NewUpdateInfo.FileName,
                progress =>
                {
                    DownloadProgress = (int)Math.Round(progress);
                },
                cancellationToken: default,
                expectedSha256Hex: NewUpdateInfo.ExpectedSha256Hex);
        }
        catch (Exception ex)
        {
            IsDownloading = false;
            _logService.Write("app.update.download_install_failed", LogLevel.Warning, LogStatus.Failed, "Скачивание или установка обновления не завершены", ex, SourceName, properties: LogProps.Create("ErrorCode", "UPDATE_DOWNLOAD_INSTALL_FAILED").With("Retryable", true));

            // Показываем краткую причину, чтобы пользователь мог сообщить о проблеме без чтения журнала
            string reason = string.IsNullOrWhiteSpace(ex.Message)
                ? "Подробности записаны в журнал."
                : $"{ex.Message}\n\nПодробности записаны в журнал.";

            await _dialogService.ShowMessageAsync(
                "Ошибка",
                $"Не удалось загрузить или установить обновление.\n\n{reason}");
        }
    }

    /// <summary>
    /// Возвращает информационную версию текущей сборки приложения.
    /// Делегирует чтение единому источнику <see cref="AppVersion"/>.
    /// </summary>
    private static string GetAppVersion()
    {
        return AppVersion.Resolve();
    }

    /// <summary>
    /// Открывает окно «Что нового» с запечёнными данными установленной версии.
    /// </summary>
    [RelayCommand]
    private async System.Threading.Tasks.Task ShowWhatsNewAsync()
    {
        if (!ReleaseNotesLoader.TryLoadBakedNotes(out ReleaseNotes? notes) || notes == null)
        {
            await _dialogService.ShowMessageAsync(
                "Что нового",
                $"Запечённые данные версии не найдены:{Environment.NewLine}{ReleaseNotesLoader.BakedFilePath}{Environment.NewLine}Пересоберите приложение скриптом сборки.");
            return;
        }

        _logService.Write("settings.whatsnew.manual_open", LogLevel.Debug, LogStatus.Running, $"Открыто окно изменений версии {LogRedactor.CompactSafeToken(notes.Version)} из блока «О программе»", source: SourceName, properties: LogProps.Create("Version", LogRedactor.CompactSafeToken(notes.Version)).With("Group", "Update"));
        await _dialogService.ShowWhatsNewAsync(notes);
    }

    /// <summary>
    /// Открывает окно «Что нового» с демонстрационными данными для проверки вёрстки.
    /// Стартовая сцена случайная, дальше листание идёт по кругу всего списка.
    /// </summary>
    [RelayCommand]
    private async System.Threading.Tasks.Task ShowWhatsNewDebugAsync()
    {
        const string fakeBody =
            "### Главное\n"
            + "1. Демонстрационный рассвет в шапке: анимация меняется при каждом открытии.\n"
            + "2. Краткая выжимка версии вместо длинной простыни изменений.\n"
            + "3. Раскрывающиеся секции по категориям изменений.\n"
            + "### Добавлено\n"
            + "1. Окно «Что нового» с анимированной шапкой.\n"
            + "2. Случайный выбор сцены из коллекции ascii.rest.\n"
            + "3. Стрелки листания анимаций вперёд и назад прямо в шапке окна.\n"
            + "4. Заглушка-градиент при отсутствии сети.\n"
            + "### Изменено\n"
            + "1. Демонстрационный порядок секций для проверки прокрутки.\n"
            + "2. Подпись версии поверх анимации для наглядности.\n"
            + "### Исправлено\n"
            + "1. Демонстрационный пункт первой категории исправлений.\n"
            + "2. Демонстрационный пункт второй категории исправлений.\n"
            + "3. Демонстрационный пункт третьей категории исправлений.";

        var notes = ReleaseNotesParser.Parse(
            GetAppVersion(),
            "Демонстрационный просмотр окна изменений",
            fakeBody,
            WhatsNewArtCatalog.PickRandomAvailable());

        _logService.Write("settings.debug.whatsnew_preview", LogLevel.Debug, LogStatus.Running, $"Открыт демонстрационный просмотр окна изменений с анимацией {LogRedactor.CompactSafeToken(notes.ArtPieceName)}", source: SourceName, properties: LogProps.Create("Group", "Debug").With("Key", LogRedactor.CompactSafeToken(notes.ArtPieceName)));

        await _dialogService.ShowWhatsNewAsync(notes);
    }

    private int _versionClickCount = 0;

    /// <summary>
    /// Обработчик клика по версии программы. При 7 кликах активирует меню отладки.
    /// </summary>
    [RelayCommand]
    private async System.Threading.Tasks.Task VersionClickedAsync()
    {
        _versionClickCount++;
        _logService.Write("ui.version_button.clicked", LogLevel.Debug, LogStatus.Changed, $"Нажата кнопка версии {_versionClickCount} из 7", source: SourceName, properties: LogProps.Create("Count", _versionClickCount).With("Total", 7));
        if (_versionClickCount >= 7)
        {
            IsDebugSettingsVisible = true;
            _versionClickCount = 0;
            await _dialogService.ShowMessageAsync(
                "Режим разработчика",
                "Режим разработчика успешно активирован! Настройки отладки будут доступны внизу страницы до перезапуска приложения.");
        }
    }
}
