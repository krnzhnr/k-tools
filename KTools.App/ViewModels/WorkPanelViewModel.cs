// -*- coding: utf-8 -*-
using System.Collections.ObjectModel;
using System.Collections.Specialized;

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;

using KTools_App.Core;
using KTools_App.Diagnostics;
using KTools_App.Models;
using KTools_App.Services.Contracts;

using ExecutionContext = KTools_App.Models.ExecutionContext;

namespace KTools_App.ViewModels;

/// <summary>
/// Модель представления универсальной рабочей панели для выполнения скриптов обработки медиа.
/// Полностью изолирована от UI-элементов, управляет ходом асинхронного выполнения CLI-процессов.
/// </summary>
public partial class WorkPanelViewModel : ThreadSafeViewModel, IDisposable
{
    private const string SourceName = nameof(WorkPanelViewModel);

    /// <summary>
    /// Группа настроек для запоминаемых выходных путей (ишью #42).
    /// Хранение напрямую через ISettingsManager без типизированных свойств.
    /// Пути лежат в общей группе: нормализация в SettingsManager удаляет
    /// лишние ключи из групп Script_*, там хранить нельзя.
    /// </summary>
    public const string DefaultOutputPathSettingsGroup = "General";

    /// <summary>
    /// Legacy-ключ общего выходного пути по умолчанию в настройках.
    /// Используется только для миграции существующих установок:
    /// старое общее значение подхватывается каждым скриптом,
    /// дальше пути живут независимо по ключам <see cref="GetScriptOutputPathKey"/>.
    /// </summary>
    public const string DefaultOutputPathSettingsKey = "DefaultOutputPath";

    /// <summary>
    /// Возвращает ключ запоминаемого выходного пути для скрипта.
    /// Пустое имя — legacy-ключ (миграция); иначе "DefaultOutputPath_" + имя
    /// с заменами "/", "\", " ", "→" на "_" (как в SettingsManager.GetSafeGroupName,
    /// но без префикса Script_). Хранение — в группе General, см. выше.
    /// </summary>
    public static string GetScriptOutputPathKey(string? scriptName)
    {
        if (string.IsNullOrWhiteSpace(scriptName))
        {
            return DefaultOutputPathSettingsKey;
        }

        return "DefaultOutputPath_" + scriptName
            .Replace("/", "_")
            .Replace("\\", "_")
            .Replace(" ", "_")
            .Replace("→", "_");
    }

    /// <summary>
    /// Возвращает ключ закрепления выходного пути для скрипта.
    /// Пустое имя — legacy-ключ (миграция); иначе "DefaultOutputPathPinned_" + имя
    /// с заменами "/", "\", " ", "→" на "_" (как в SettingsManager.GetSafeGroupName,
    /// но без префикса Script_). Хранение — в группе General, см. выше.
    /// Значение true означает: выходной путь скрипта закреплён кнопкой-иголкой
    /// у поля ввода и переживает перезапуски приложения.
    /// </summary>
    public static string GetScriptOutputPathPinnedKey(string? scriptName)
    {
        if (string.IsNullOrWhiteSpace(scriptName))
        {
            return "DefaultOutputPathPinned";
        }

        return "DefaultOutputPathPinned_" + scriptName
            .Replace("/", "_")
            .Replace("\\", "_")
            .Replace(" ", "_")
            .Replace("→", "_");
    }

    /// <summary>
    /// Legacy-ключ глобального переключателя «Запоминать выходные пути».
    /// Нужен только миграции на закрепление по скриптам: явное значение ключа
    /// (включено/выключено на старой установке) определяет начальное состояние
    /// пина скриптов; отсутствие ключа означает «не задавали».
    /// </summary>
    public const string LegacyRememberOutputPathsSettingsKey = "RememberOutputPaths";

    private bool _isRestoringOutputPath;
    private readonly INavigationService _navigationService;
    private readonly IDialogService _dialogService;
    private readonly ISettingsManager _settingsManager;
    private readonly ILogService _logService;
    private readonly IDependencyManager _dependencyManager;
    private readonly IMediaProbeService _mediaProbeService;
    private readonly IQueueExecutionService _queueExecution;

    private ObservableCollection<FileQueueItem> _files = new();

    /// <summary>
    /// Источник отмены фоновых зондов очереди (ишью #122).
    /// Пересоздаётся только при смене контекста панели (другой скрипт или другая
    /// коллекция файлов): возврат на экран с другой вкладки анализ не прерывает.
    /// </summary>
    // CA2213: страница WorkPanel кэшируется фреймом, поэтому Dispose() вызывается на
    // каждом Unloaded, а ViewModel продолжает жить и принимает файлы снова.
    // Освобождать источник здесь нельзя: при повторном входе StartAsyncAnalysis взял бы
    // Token у погашенного CTS, получил ObjectDisposedException, и анализ дорожек вставал
    // бы навсегда. Источник пересоздаётся в ResetProbeCts и живёт столько же, сколько
    // приложение, поэтому утечкой это не является.
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Usage",
        "CA2213:Disposable fields should be disposed",
        Justification = "Кэшированная страница: Dispose() не финал жизни ViewModel; освобождённый CTS ломает повторный вход.")]
    private CancellationTokenSource _probeCts = new();

    /// <summary>
    /// Защита <see cref="_probeCts"/> и <see cref="_pendingProbes"/>.
    /// </summary>
    private readonly object _probeLock = new();

    /// <summary>
    /// Зонды, которые уже идут: элемент → источник отмены их контекста.
    /// Повторная инициализация панели не должна запускать второй зонд на тот же
    /// файл, но зонд отменённого контекста не мешает новому: иначе файл,
    /// переживший смену скрипта, остался бы без структуры навсегда.
    /// </summary>
    private readonly Dictionary<FileQueueItem, CancellationTokenSource> _pendingProbes = new();

    /// <summary>
    /// Элементы, чей зонд завершился без структуры (файл недоступен, утилита не ответила).
    /// Повторный вход на экран пробует анализ снова: разовый сбой не должен навсегда
    /// оставлять файл без дорожек. Защищается <see cref="_probeLock"/>.
    /// </summary>
    private readonly HashSet<FileQueueItem> _failedProbes = new();

    private QueueExecutionSession? ActiveSession
    {
        get
        {
            AbstractScript? active = ActiveScript;
            if (active is null)
            {
                return null;
            }

            return _queueExecution.TryGetSession(active, out QueueExecutionSession? session) ? session : null;
        }
    }

    private Dictionary<string, List<int>> _selectedTracks = new();
    private Dictionary<string, List<int>> _selectedAttachments = new();

    public string? CurrentOperationId => ActiveSession?.BatchContext.OperationId;

    public ExecutionResult? LastQueueResult
    {
        get
        {
            QueueExecutionSession? session = ActiveSession;
            if (session is null)
            {
                return null;
            }

            lock (session.ResultLock)
            {
                return session.LastQueueResult;
            }
        }
    }

    public IReadOnlyList<ExecutionResult> TypedItemResults
    {
        get
        {
            QueueExecutionSession? session = ActiveSession;
            if (session is null)
            {
                return Array.Empty<ExecutionResult>();
            }

            lock (session.ResultLock)
            {
                return session.ItemResults.Values
                    .OrderBy(result => result.Context.ItemIndex)
                    .ToArray();
            }
        }
    }

    public int SucceededCount
    {
        get
        {
            QueueExecutionSession? session = ActiveSession;
            if (session is null)
            {
                return 0;
            }

            lock (session.ResultLock)
            {
                return session.SucceededCount;
            }
        }
    }

    public int FailedCount
    {
        get
        {
            QueueExecutionSession? session = ActiveSession;
            if (session is null)
            {
                return 0;
            }

            lock (session.ResultLock)
            {
                return session.FailedCount;
            }
        }
    }

    public int CancelledCount
    {
        get
        {
            QueueExecutionSession? session = ActiveSession;
            if (session is null)
            {
                return 0;
            }

            lock (session.ResultLock)
            {
                return session.CancelledCount;
            }
        }
    }

    public int SkippedCount
    {
        get
        {
            QueueExecutionSession? session = ActiveSession;
            if (session is null)
            {
                return 0;
            }

            lock (session.ResultLock)
            {
                return session.SkippedCount;
            }
        }
    }

    public int PartiallySucceededCount
    {
        get
        {
            QueueExecutionSession? session = ActiveSession;
            if (session is null)
            {
                return 0;
            }

            lock (session.ResultLock)
            {
                return session.PartiallySucceededCount;
            }
        }
    }

    /// <summary>
    /// Активный исполняемый скрипт обработки медиаданных.
    /// </summary>
    [ObservableProperty]
    public partial AbstractScript? ActiveScript { get; set; }

    /// <summary>
    /// Указывает, запущен ли в данный момент процесс обработки файлов.
    /// </summary>
    [ObservableProperty]
    public partial bool IsProcessing { get; set; }

    /// <summary>
    /// Пользовательский путь для сохранения обработанных файлов.
    /// Смена значения (обзор, перетаскивание, ручной ввод) сохраняется в настройки,
    /// очистка поля затирает сохранённое значение.
    /// </summary>
    [ObservableProperty]
    public partial string OutputPath { get; set; } = string.Empty;

    /// <summary>
    /// Сохраняет смену выходного пути в настройки скрипта.
    /// В настройках путь живёт только при включённом закреплении
    /// (<see cref="IsOutputPathPinned"/>): без пина смена пути не пишется и не
    /// восстанавливается после перезапуска, внутри сессии работает всегда.
    /// Во время восстановления из настроек запись пропускается, чтобы временная
    /// недоступность папки (сеть, отключённый диск) не стирала сохранённое значение.
    /// Очистка поля снимает закрепление и затирает сохранённый путь.
    /// Пустая запись в настройках — маркер «явно очищено»: восстановление
    /// не воскрешает путь из памяти сессии.
    /// </summary>
    partial void OnOutputPathChanged(string value)
    {
        string path = value ?? string.Empty;
        if (ActiveScript != null)
        {
            ActiveScript.SavedOutputPath = path;
        }

        if (_isRestoringOutputPath)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(path))
        {
            // Очистка поля: сначала затираем закреплённый путь пустой записью
            // (маркер «явно очищено» для восстановления), затем снимаем пин.
            if (IsOutputPathPinned)
            {
                PersistOutputPath(path, ActiveScript?.Name);
                IsOutputPathPinned = false;
            }
            else
            {
                PersistOutputPathPinned(false, ActiveScript?.Name);
            }

            return;
        }

        PersistOutputPath(path, ActiveScript?.Name);
        OnPropertyChanged(new System.ComponentModel.PropertyChangedEventArgs(nameof(IsOutputPathPinEnabled)));
    }

    /// <summary>
    /// Закреплён ли выходной путь активного скрипта между перезапусками.
    /// Включается кнопкой-иголкой у поля ввода: текущий путь сразу пишется
    /// в настройки. Снятие пина прекращает запись на диск и восстановление при
    /// следующем запуске; путь в поле и внутрисессионная память не трогаются.
    /// </summary>
    [ObservableProperty]
    public partial bool IsOutputPathPinned { get; set; }

    /// <summary>
    /// Доступна ли кнопка закрепления выходного пути: путь в поле задан и
    /// обработка не идёт. Свойство только для чтения — уведомления шлёт смена
    /// <see cref="OutputPath"/> и <see cref="IsProcessing"/>.
    /// </summary>
    public bool IsOutputPathPinEnabled =>
        !IsProcessing && !string.IsNullOrWhiteSpace(OutputPath);

    partial void OnIsOutputPathPinnedChanged(bool value)
    {
        if (_isRestoringOutputPath)
        {
            return;
        }

        PersistOutputPathPinned(value, ActiveScript?.Name);
        if (value)
        {
            PersistOutputPath(OutputPath, ActiveScript?.Name);
        }
    }

    partial void OnIsProcessingChanged(bool value)
    {
        OnPropertyChanged(new System.ComponentModel.PropertyChangedEventArgs(nameof(IsOutputPathPinEnabled)));
    }

    /// <summary>
    /// Записывает флаг закрепления выходного пути скрипта в настройки.
    /// При выключенном флаге значение сохраняется явно (false), а не удалением
    /// ключа: иначе миграция со старого глобального переключателя могла бы
    /// снова включить закрепление при следующем входе.
    /// </summary>
    private void PersistOutputPathPinned(bool pinned, string? scriptName)
    {
        _settingsManager.SetSetting(
            DefaultOutputPathSettingsGroup,
            GetScriptOutputPathPinnedKey(scriptName),
            pinned);
    }

    /// <summary>
    /// Читает начальное состояние закрепления скрипта из настроек.
    /// Явное значение per-script ключа — ответ. Отсутствие ключа — миграция
    /// со старого глобального переключателя: явно записанное значение
    /// (включено/выключено) переносится на скрипт; если глобальный ключ
    /// никогда не задавали — закреплён только скрипт с уже сохранённым путём
    /// (статус-кво старых установок, у новых пины выключены).
    /// </summary>
    private bool ResolveInitialOutputPathPinned(string? scriptName, bool hasPersistedPath)
    {
        string? pinned = _settingsManager.GetSetting<string?>(
            DefaultOutputPathSettingsGroup,
            GetScriptOutputPathPinnedKey(scriptName),
            null);
        if (pinned is not null)
        {
            return bool.TryParse(pinned, out bool value) && value;
        }

        string? legacy = _settingsManager.GetSetting<string?>(
            DefaultOutputPathSettingsGroup,
            LegacyRememberOutputPathsSettingsKey,
            null);
        if (legacy is not null)
        {
            return bool.TryParse(legacy, out bool value) && value;
        }

        return hasPersistedPath;
    }

    /// <summary>
    /// Записывает выходной путь скрипта в настройки напрямую через ISettingsManager.
    /// Пишет только при включённом закреплении; пустое значение затирает сохранённое.
    /// Несуществующие пути на записи не отбрасываются: проверка существования
    /// выполняется только при восстановлении.
    /// </summary>
    private void PersistOutputPath(string? value, string? scriptName)
    {
        if (!IsOutputPathPinned)
        {
            return;
        }

        string normalized = string.IsNullOrWhiteSpace(value) ? string.Empty : value.Trim();
        _settingsManager.SetSetting(DefaultOutputPathSettingsGroup, GetScriptOutputPathKey(scriptName), normalized);
    }

    /// <summary>
    /// Динамический текст плейсхолдера для поля выбора выходного пути.
    /// </summary>
    [ObservableProperty]
    public partial string OutputPathPlaceholder { get; set; } = "По умолчанию (в папку с исходными файлами)";

    /// <summary>
    /// Информационный текст текущего статуса выполнения скрипта.
    /// </summary>
    [ObservableProperty]
    public partial string StatusText { get; set; } = "Ожидание запуска...";

    /// <summary>
    /// Значение общего (глобального) прогресса выполнения очереди задач (в процентах).
    /// </summary>
    [ObservableProperty]
    public partial double GlobalProgressValue { get; set; }

    /// <summary>
    /// Накопленный текст системного журнала (логов) для вывода в консоль интерфейса.
    /// </summary>
    [ObservableProperty]
    public partial string LogText { get; set; } = string.Empty;

    /// <summary>
    /// Флаг развернутого состояния панели системного журнала (логов).
    /// </summary>
    [ObservableProperty]
    public partial bool IsLogExpanded { get; set; }

    /// <summary>
    /// Указывает, должна ли быть видима вкладка со звуковыми дорожками (актуально для скриптов с кастомным виджетом).
    /// </summary>
    [ObservableProperty]
    public partial bool IsTracksTabVisible { get; set; }

    /// <summary>
    /// Указывает, должна ли быть видима вкладка с дополнительными параметрами настроек скрипта.
    /// </summary>
    [ObservableProperty]
    public partial bool IsSettingsTabVisible { get; set; }

    /// <summary>
    /// Указывает, доступна ли кнопка запуска обработки скрипта.
    /// </summary>
    [ObservableProperty]
    public partial bool IsStartButtonEnabled { get; set; } = true;

    /// <summary>
    /// Текст предупреждения о нехватке необходимых бинарных зависимостей для скрипта.
    /// </summary>
    [ObservableProperty]
    public partial string DependencyWarningText { get; set; } = string.Empty;

    /// <summary>
    /// Указывает, открыто ли предупреждение об отсутствующих бинарных зависимостях скрипта.
    /// </summary>
    [ObservableProperty]
    public partial bool IsDependencyWarningOpen { get; set; }

    /// <summary>
    /// Коллекция файлов, находящихся в очереди на обработку.
    /// </summary>
    public ObservableCollection<FileQueueItem> Files
    {
        get => _files;
        private set => SetProperty(ref _files, value);
    }

    private readonly ITaskbarProgressService? _taskbarProgress;

    /// <summary>
    /// Владельцы индикатора панели задач по идентификаторам операций (ишью #123).
    /// Параллельные сессии делят один значок окна: каждая регистрируется первым
    /// отчётом о прогрессе и снимается при финише (счётчик по
    /// BatchContext.OperationId). Индикатор ведёт самая ранняя живая сессия,
    /// чужая сессия не сбрасывает и не перекрашивает чужой прогресс.
    /// Доступ синхронизирован: отчёты идут из фоновых задач.
    /// </summary>
    private readonly Dictionary<string, int> _taskbarRefCounts = new(StringComparer.Ordinal);

    private readonly Dictionary<string, double> _taskbarPercents = new(StringComparer.Ordinal);

    private readonly List<string> _taskbarOrder = new();

    private string? _taskbarOwnerId;

    private readonly object _taskbarLock = new();

    /// <summary>
    /// Инициализирует новый экземпляр WorkPanelViewModel с внедрением зависимостей.
    /// </summary>
    public WorkPanelViewModel(
        INavigationService navigationService,
        IDialogService dialogService,
        ISettingsManager settingsManager,
        ILogService logService,
        IDependencyManager dependencyManager,
        IMediaProbeService mediaProbeService,
        IQueueExecutionService queueExecutionService,
        ITaskbarProgressService? taskbarProgressService = null)
    {
        _navigationService = navigationService ?? throw new ArgumentNullException(nameof(navigationService));
        _dialogService = dialogService ?? throw new ArgumentNullException(nameof(dialogService));
        _settingsManager = settingsManager ?? throw new ArgumentNullException(nameof(settingsManager));
        _logService = logService ?? throw new ArgumentNullException(nameof(logService));
        _dependencyManager = dependencyManager ?? throw new ArgumentNullException(nameof(dependencyManager));
        _mediaProbeService = mediaProbeService ?? throw new ArgumentNullException(nameof(mediaProbeService));
        _queueExecution = queueExecutionService ?? throw new ArgumentNullException(nameof(queueExecutionService));
        _taskbarProgress = taskbarProgressService;

        RegisterMessengerSubscriptions();
    }

    /// <summary>
    /// Подписывает ViewModel на сообщения WeakReferenceMessenger (ишью #125).
    /// Вызывается из конструктора и повторно из
    /// <see cref="Initialize(KTools_App.Core.AbstractScript, System.Collections.ObjectModel.ObservableCollection{KTools_App.Core.FileQueueItem})"/> после
    /// <see cref="Dispose()"/>: страница кэшируется фреймом, поэтому выгрузка
    /// (Unloaded) снимает подписки, а следующий вход их восстанавливает.
    /// </summary>
    private void RegisterMessengerSubscriptions()
    {
        // Регистрация подписки на сообщение изменения выбора дорожек
        CommunityToolkit.Mvvm.Messaging.WeakReferenceMessenger.Default.Register<Messages.TrackSelectedMessage>(this, (r, m) =>
        {
            _selectedTracks = m.SelectedTracks;
            _selectedAttachments = m.SelectedAttachments;
        });

        // Закрепление пути перенесено на кнопку-иголку у поля ввода (per-script
        // ключ DefaultOutputPathPinned_<Script>), глобальный переключатель упразднён.
    }

    /// <summary>
    /// Связывает активный скрипт и коллекцию файлов
    /// с моделью представления.
    /// </summary>
    public void Initialize(
        AbstractScript script,
        ObservableCollection<FileQueueItem> files)
    {
        // Кэшированная страница входит повторно после Unloaded/Dispose:
        // подписки мессенджера восстанавливаются, флаг снятия блокировки сброшен.
        if (_disposed)
        {
            _disposed = false;
            RegisterMessengerSubscriptions();
        }

        if (ActiveScript != null)
        {
            ActiveScript.StateChanged -= OnScriptStateChanged;
        }

        if (Files != null)
        {
            Files.CollectionChanged -= OnFilesCollectionChanged;
        }

        // Тот же скрипт и та же очередь означают возврат на экран с другой вкладки:
        // уже идущие зонды продолжают работать, иначе отмена теряет их результаты.
        bool isSameContext = ReferenceEquals(ActiveScript, script) && ReferenceEquals(Files, files);

        ActiveScript = script;
        Files = files;

        // Возврат на экран снимает отметку отсоединения с живых элементов (ишью #121).
        _queueExecution.PruneDetached(files);

        if (!isSameContext)
        {
            ResetProbeCts();
        }

        if (Files != null)
        {
            Files.CollectionChanged += OnFilesCollectionChanged;
        }

        IsTracksTabVisible = script.UseCustomWidget;
        var fullSchema = script.GetFullSettingsSchema();
        IsSettingsTabVisible = fullSchema != null &&
                               fullSchema.Count > 0;

        RestoreState();
        CheckDependencies();
        UpdateOutputPathPlaceholder();

        ActiveScript.StateChanged += OnScriptStateChanged;

        // Отправляем сообщение об изменении активного скрипта
        CommunityToolkit.Mvvm.Messaging.WeakReferenceMessenger.Default.Send(
            new ActiveScriptChangedMessage(script));
    }

    /// <summary>
    /// Выполняет проверку установленных бинарных зависимостей,
    /// необходимых для текущего скрипта.
    /// </summary>
    public bool CheckDependencies()
    {
        if (ActiveScript == null) return false;

        bool allInstalled = true;
        var missingDeps = new List<string>();

        foreach (var depKey in ActiveScript.RequiredDependencies)
        {
            if (!_dependencyManager.IsInstalled(depKey))
            {
                allInstalled = false;
                missingDeps.Add(depKey.ToUpperInvariant());
            }
        }

        if (!allInstalled)
        {
            DependencyWarningText =
                "Для работы требуются отсутствующие компоненты: " +
                string.Join(", ", missingDeps);
            IsDependencyWarningOpen = true;
            IsStartButtonEnabled = false;
        }
        else
        {
            IsDependencyWarningOpen = false;
            IsStartButtonEnabled = !IsProcessing;
        }

        return allInstalled;
    }

    /// <summary>
    /// Восстанавливает сохраненное ранее состояние скрипта
    /// (очередь файлов, логи, прогресс).
    /// </summary>
    public void RestoreState()
    {
        if (ActiveScript == null) return;

        // Поскольку файлы в FilesQueue (ссылающемся на Files)
        // сохраняются на протяжении всей жизни скрипта,
        // нам не нужно очищать и наполнять коллекцию заново.
        // Запускаем анализ для файлов, у которых он не выполнялся,
        // не завершился или завершился без структуры (разовый сбой).
        foreach (var item in Files)
        {
            if (item.MediaInfo == null || IsProbeFailed(item))
            {
                StartAsyncAnalysis(item);
            }
        }

        LogText = ActiveScript.SavedLogText ?? string.Empty;
        RestoreScriptOutputPath(ActiveScript);

        ProjectExecutionState(ActiveScript);
        IsStartButtonEnabled = !IsProcessing && CheckDependencies();
    }

    /// <summary>
    /// Собирает текущие настройки активного скрипта из SettingsManager на основе схемы (ишью #121).
    /// Единственная точка чтения настроек очереди: Code-Behind делегирует сюда,
    /// чтобы знание о схеме настроек не дублировалось между View и ViewModel.
    /// Возвращает пустой словарь, если активный скрипт не задан.
    /// </summary>
    public Dictionary<string, object> ReadCurrentSettings()
    {
        var settings = new Dictionary<string, object>();
        AbstractScript? script = ActiveScript;
        if (script is null)
        {
            return settings;
        }

        string settingsGroup = _settingsManager.GetSafeGroupName(script.Name);

        // 1. Считываем все сохранённые на диске/в памяти настройки текущей группы скрипта.
        var allGroupSettings = _settingsManager.GetAllSettingsInGroup(settingsGroup);
        foreach (var kvp in allGroupSettings)
        {
            settings[kvp.Key] = kvp.Value;
        }

        // 2. Дополняем/уточняем значениями по умолчанию из схемы.
        foreach (var field in script.GetFullSettingsSchema())
        {
            if (field.Type != SettingType.Subtitle && !settings.ContainsKey(field.Key))
            {
                object val = _settingsManager.GetSetting(settingsGroup, field.Key, field.DefaultValue);
                settings[field.Key] = val;
            }

            if (field.ChildFields != null && field.ChildFields.Count > 0)
            {
                foreach (var child in field.ChildFields)
                {
                    if (child.Type != SettingType.Subtitle && !settings.ContainsKey(child.Key))
                    {
                        object childVal = _settingsManager.GetSetting(settingsGroup, child.Key, child.DefaultValue);
                        settings[child.Key] = childVal;
                    }
                }
            }
        }

        return settings;
    }

    /// <summary>
    /// Восстанавливает выходной путь скрипта: закреплённый — из настроек,
    /// незакреплённый — из памяти скрипта текущей сессии (ишью #42).
    /// Сохранённой папки больше нет — молча откат к дефолту без подстановки битого пути.
    /// Per-script запись отсутствует (первый запуск, новый скрипт) — откат к legacy-ключу
    /// (миграция существующих установок); legacy тоже нет — прежнее поведение в памяти скрипта.
    /// Явная очистка (пустая строка) — дефолт без воскрешения из памяти.
    /// </summary>
    private void RestoreScriptOutputPath(AbstractScript script)
    {
        string? persisted = _settingsManager.GetSetting<string?>(
            DefaultOutputPathSettingsGroup,
            GetScriptOutputPathKey(script.Name),
            null);

        if (persisted is null)
        {
            // Per-script ключа нет: миграция — подхватить старое общее значение.
            persisted = _settingsManager.GetSetting<string?>(
                DefaultOutputPathSettingsGroup,
                DefaultOutputPathSettingsKey,
                null);
        }

        bool hasPersistedPath = !string.IsNullOrWhiteSpace(persisted);
        bool pinned = ResolveInitialOutputPathPinned(script.Name, hasPersistedPath);

        string restored;
        if (!pinned)
        {
            // Пин выключен: путь не читается из настроек и не пишется на диск,
            // но обязан жить внутри сессии — смена скрипта и возврат сохраняют
            // его в памяти скрипта. Исключение — явная пустая запись в настройках
            // (маркер «явно очищено» после очистки поля при включённом пине):
            // путь намеренно очищен, из памяти не воскрешаем.
            restored = persisted is not null && !hasPersistedPath
                ? string.Empty
                : script.SavedOutputPath ?? string.Empty;
        }
        else if (hasPersistedPath)
        {
            restored = Directory.Exists(persisted) ? persisted : string.Empty;
        }
        else if (persisted is null)
        {
            restored = script.SavedOutputPath ?? string.Empty;
        }
        else
        {
            // Явная пустая запись в настройках при включённом пине: путь
            // намеренно очищен — не воскрешаем из памяти скрипта.
            restored = string.Empty;
        }

        _isRestoringOutputPath = true;
        try
        {
            IsOutputPathPinned = pinned;
            OutputPath = restored;
        }
        finally
        {
            _isRestoringOutputPath = false;
        }

        script.SavedOutputPath = restored;
    }

    /// <summary>
    /// Сохраняет текущее состояние логов и прогресса скрипта
    /// перед уходом со страницы.
    /// Прогресс и статус принадлежат живой сессии очереди (ишью #123):
    /// их ведёт сессия по своему OperationId (UpdateProgressState/FinalizeExecution),
    /// а общий ProgressValue панели — лишь проекция. Пока сессия жива
    /// (нет терминального LastQueueResult), SaveState не перезаписывает Saved
    /// чужим (устаревшим) значением UI — иначе фоновая сессия (например, окно
    /// между отменой и финализацией) потеряла бы свой прогресс.
    /// Завершённая сессия итог уже зафиксировала, панель отражает его же —
    /// запись обратно безопасна. Путь сохраняется всегда.
    /// </summary>
    public void SaveState()
    {
        if (ActiveScript == null) return;

        AbstractScript script = ActiveScript;
        script.StateChanged -= OnScriptStateChanged;

        try
        {
            QueueExecutionSession? session = ActiveSession;
            bool liveSession = session is not null && session.LastQueueResult is null;
            if (!script.IsProcessing && !liveSession)
            {
                script.SavedStatusText = StatusText;
                script.SavedGlobalProgress = GlobalProgressValue;
            }

            script.SavedOutputPath = OutputPath;
            PersistOutputPath(OutputPath, script.Name);
            PersistOutputPathPinned(IsOutputPathPinned, script.Name);
        }
        finally
        {
            script.StateChanged += OnScriptStateChanged;
        }
    }

    /// <summary>
    /// Команда отмены выполнения активного скрипта.
    /// Гасит батч-токен очереди (убийство процессов) и флаг скрипта.
    /// </summary>
    [RelayCommand]
    private void CancelExecution()
    {
        if (ActiveScript != null && IsProcessing)
        {
            if (_queueExecution.TryGetSession(ActiveScript, out QueueExecutionSession? session) && session is not null)
            {
                try
                {
                    session.BatchCts.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }
            }

            ActiveScript.SavedStatusText = "Отмена выполнения...";
            ActiveScript.RaiseStateChanged();
            ActiveScript.Cancel();
        }
    }

    /// <summary>
    /// Асинхронная команда запуска обработки файлов.
    /// </summary>
    /// <summary>
    /// Асинхронная команда запуска обработки файлов.
    /// Параллельные запуски разрешены: каждый скрипт ведёт собственную сессию
    /// очереди, повторный старт того же скрипта блокируется его флагом IsProcessing.
    /// </summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task StartExecutionAsync(
        Dictionary<string, object>? settings)
    {
        AbstractScript? script = ActiveScript;
        if (script == null || script.IsProcessing) return;

        var filesList = new List<FileQueueItem>();
        QueueExecutionSession? session = null;
        try
        {
            filesList = script.GetProcessableFiles(Files.ToList());
            if (filesList.Count == 0)
            {
                HandleEmptyQueue(script);
                return;
            }

            session = PrepareExecutionState(script, filesList);

            var activeSettings = settings ?? new Dictionary<string, object>();
            if (!activeSettings.ContainsKey("selected_tracks_per_file") && _selectedTracks.Count > 0)
            {
                activeSettings["selected_tracks_per_file"] = _selectedTracks;
            }
            if (!activeSettings.ContainsKey("selected_attachments_per_file") && _selectedAttachments.Count > 0)
            {
                activeSettings["selected_attachments_per_file"] = _selectedAttachments;
            }

            string? outPath = string.IsNullOrEmpty(OutputPath)
                ? null
                : OutputPath;

            await Task.Run(async () =>
            {
                await ProcessQueueAsync(
                    session,
                    activeSettings,
                    outPath);
            });
        }
        catch (Exception ex)
        {
            if (session is not null)
            {
                HandleBatchException(session, ex);
            }
            else
            {
                HandleQueueStartFailure(script, filesList, ex);
            }
        }
    }

    /// <summary>
    /// Инициализирует изолированную сессию очереди перед началом обработки.
    /// Сессия регистрируется по скрипту, поэтому параллельные запуски
    /// разных скриптов не затирают прогресс и счётчики друг друга.
    /// </summary>
    private QueueExecutionSession PrepareExecutionState(AbstractScript script, List<FileQueueItem> filesList)
    {
        QueueExecutionSession session = _queueExecution.CreateSession(script, filesList);

        if (ReferenceEquals(ActiveScript, script))
        {
            IsLogExpanded = false;
            IsProcessing = true;
        }

        foreach (var item in filesList)
        {
            item.ResetStateForRetry();
            item.IsProcessing = true;
        }

        script.IsProcessing = true;
        script.ClearSavedLog();
        script.SavedGlobalProgress = 0;
        script.SavedStatusText = "Подготовка к обработке...";

        script.PrepareBatch(filesList.Select(f => f.FilePath));
        script.ResetCancellation();
        script.RaiseStateChanged();
        ReportTaskbarProgress(0.0, session.BatchContext.OperationId);

        AppendJournalText(
            script,
            $"Начало обработки: {filesList.Count} файлов.");
        AppendJournalText(
            script,
            $"🚀 Запуск скрипта '{script.Name}' для {filesList.Count} файлов.");
        WriteQueueEvent(
            "exec.queue.started",
            LogLevel.Info,
            LogStatus.Running,
            "Очередь обработки запущена",
            session.BatchContext,
            new Dictionary<string, object?>
            {
                ["Total"] = filesList.Count,
                ["ScriptId"] = session.BatchContext.ScriptId
            });
        return session;
    }

    /// <summary>
    /// Чистое планирование параллельности очереди: сколько файлов гнать одновременно.
    /// Скрипты с лимитом разборки (разборка контейнера) читают свой тумблер,
    /// остальные параллельные — общий. Возвращает 1 для последовательной обработки.
    /// </summary>
    public static int ResolveMaxParallelism(
        bool supportsParallel,
        bool usesDemuxLimit,
        bool enableParallel,
        int maxParallelTasks,
        bool enableParallelDemux,
        int maxParallelDemuxTasks)
    {
        if (!supportsParallel)
        {
            return 1;
        }

        if (usesDemuxLimit)
        {
            return enableParallelDemux ? Math.Max(1, maxParallelDemuxTasks) : 1;
        }

        return enableParallel ? Math.Max(1, maxParallelTasks) : 1;
    }


    private async Task ProcessQueueAsync(
        QueueExecutionSession session,
        Dictionary<string, object> settings,
        string? outPath)
    {
        AbstractScript script = session.Script;
        List<FileQueueItem> filesList = session.Files;
        int total = filesList.Count;
        int maxParallel = ResolveMaxParallelism(
            script.SupportsParallel,
            script.UsesDemuxParallelLimit,
            _settingsManager.EnableParallel,
            _settingsManager.MaxParallelTasks,
            _settingsManager.EnableParallelDemux,
            _settingsManager.MaxParallelDemuxTasks);
        CancellationToken batchToken = session.BatchCts.Token;

        try
        {
            if (maxParallel > 1 && total > 1)
            {
                using var semaphore = new System.Threading.SemaphoreSlim(maxParallel);
                var tasks = new List<Task>(total);

                for (int i = 0; i < total; i++)
                {
                    batchToken.ThrowIfCancellationRequested();

                    await semaphore.WaitAsync(batchToken).ConfigureAwait(false);

                    if (script.IsCancelled || batchToken.IsCancellationRequested)
                    {
                        semaphore.Release();
                        break;
                    }

                    int index = i;
                    FileQueueItem fileItem = filesList[index];
                    ExecutionContext context = session.ItemContexts[index];
                    CancellationTokenSource itemCts = CancellationTokenSource.CreateLinkedTokenSource(batchToken);
                    lock (session.ItemSources)
                    {
                        session.ItemSources[index] = itemCts;
                    }
                    tasks.Add(Task.Run(async () =>
                    {
                        try
                        {
                            await ProcessQueueItemAsync(
                                session,
                                fileItem,
                                settings,
                                outPath,
                                index,
                                total,
                                context,
                                itemCts.Token).ConfigureAwait(false);
                        }
                        finally
                        {
                            semaphore.Release();
                            lock (session.ItemSources)
                            {
                                session.ItemSources.Remove(index);
                            }
                            itemCts.Dispose();
                        }
                    }));
                }

                await Task.WhenAll(tasks).ConfigureAwait(false);
            }
            else
            {
                for (int i = 0; i < total; i++)
                {
                    batchToken.ThrowIfCancellationRequested();

                    using var itemCts = CancellationTokenSource.CreateLinkedTokenSource(batchToken);
                    lock (session.ItemSources)
                    {
                        session.ItemSources[i] = itemCts;
                    }

                    try
                    {
                        await ProcessQueueItemAsync(
                            session,
                            filesList[i],
                            settings,
                            outPath,
                            i,
                            total,
                            session.ItemContexts[i],
                            itemCts.Token).ConfigureAwait(false);
                    }
                    finally
                    {
                        lock (session.ItemSources)
                        {
                            session.ItemSources.Remove(i);
                        }
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Батч отменён: незапущенные элементы помечаются отменой ниже.
        }

        MarkUnprocessedItems(session);
        FinalizeExecution(session);
    }

    private async Task ProcessQueueItemAsync(
        QueueExecutionSession session,
        FileQueueItem fileItem,
        Dictionary<string, object> settings,
        string? outPath,
        int index,
        int total,
        ExecutionContext context,
        CancellationToken itemToken)
    {
        AbstractScript script = session.Script;

        if (itemToken.IsCancellationRequested || script.IsCancelled)
        {
            ExecutionResult preCancelled = ExecutionResult.Cancelled(
                context,
                new[] { "Обработка отменена до запуска элемента." },
                errorCode: "cancelled-before-start",
                cleanupState: CleanupState.NotStarted);
            RecordTerminalResult(session, fileItem, index, total, context, preCancelled);
            return;
        }

        if (!IsItemDetached(fileItem))
        {
            UpdateFileStatus(fileItem, "Обработка...", 0.0, FileProcessingState.Processing, null);
        }
        UpdateProgressState(
            session,
            index,
            total,
            0.0);
        WriteItemEvent(
            fileItem,
            context,
            "exec.item.started",
            LogLevel.Info,
            LogStatus.Running,
            "Элемент очереди запущен",
            null,
            0);

        try
        {
            long startedTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();

            ScriptProgressCallback progressCallback =
                (currIdx, totCount, msg, percent, fps, bitrate) =>
                {
                    double percentValue = percent ?? 0.0;
                    if (percentValue < 100.0 && !ShouldEmitProgress(session, index, percentValue, msg, fps, bitrate))
                    {
                        return;
                    }

                    if (!IsItemDetached(fileItem))
                    {
                        UpdateFileStatus(
                            fileItem,
                            msg,
                            percentValue,
                            FileProcessingState.Processing,
                            null);
                    }
                    UpdateProgressState(
                        session,
                        index,
                        total,
                        percentValue,
                        fps,
                        bitrate);
                };

            ExecutionResult? result = await script.ExecuteSingleAsync(
                fileItem.FilePath,
                settings,
                outPath,
                progressCallback,
                index,
                total,
                context,
                itemToken).ConfigureAwait(false);

            double measuredMs = System.Diagnostics.Stopwatch.GetElapsedTime(startedTimestamp).TotalMilliseconds;
            result = NormalizeResult(result, context, script);
            result = WithMeasuredDuration(result, context, measuredMs);
            RecordTerminalResult(session, fileItem, index, total, context, result);
        }
        catch (OperationCanceledException)
        {
            ExecutionResult cancelled = ExecutionResult.Cancelled(
                context,
                new[] { "Обработка элемента отменена." },
                errorCode: "cancelled",
                cleanupState: CleanupState.Partial);
            RecordTerminalResult(session, fileItem, index, total, context, cancelled);
        }
        catch (Exception ex)
        {
            _logService.Write(
                "exec.item.exception",
                LogLevel.Error,
                LogStatus.Failed,
                $"Элемент очереди '{LogProps.FileName(fileItem.FilePath)}' не обработан",
                ex,
                SourceName,
                context: context.ToLogContext(),
                properties: LogProps
                    .Create("ErrorCode", "ITEM_EXECUTION_FAILED")
                    .With("FileName", LogProps.FileName(fileItem.FilePath)));
            ExecutionResult result = ExecutionResult.FromException(
                context,
                ex,
                new[] { "Критическая ошибка выполнения." },
                errorCode: "execution-exception",
                cleanupState: CleanupState.Unknown);
            RecordTerminalResult(session, fileItem, index, total, context, result);
        }
    }

    /// <summary>
    /// Дополняет результат измеренной длительностью выполнения элемента очереди,
    /// если скрипт не сообщил её самостоятельно.
    /// </summary>
    private static ExecutionResult WithMeasuredDuration(
        ExecutionResult result,
        ExecutionContext context,
        double measuredMs)
    {
        if (result.DurationMs > 0 || !double.IsFinite(measuredMs) || measuredMs <= 0)
        {
            return result;
        }

        ItemResult measured = ItemResult.Create(
            result.ItemId,
            result.Status,
            result.Messages,
            result.ErrorCode,
            result.ExitCode,
            result.OutputFile,
            result.OutputExists,
            result.ExceptionInfo,
            result.Exception,
            result.Retryable,
            result.CleanupState,
            measuredMs,
            result.OperationId);

        return ExecutionResult.FromItemResult(context, measured);
    }

    private void MarkUnprocessedItems(QueueExecutionSession session)
    {
        List<FileQueueItem> filesList = session.Files;
        for (int index = 0; index < filesList.Count; index++)
        {
            ExecutionContext context = session.ItemContexts[index];
            bool hasResult;
            lock (session.ResultLock)
            {
                hasResult = session.ItemResults.ContainsKey(context.ItemId);
            }

            if (!hasResult)
            {
                ExecutionResult result = ExecutionResult.Cancelled(
                    context,
                    new[] { "Обработка отменена до запуска элемента." },
                    errorCode: "cancelled-before-start",
                    cleanupState: CleanupState.NotStarted);
                RecordTerminalResult(session, filesList[index], index, filesList.Count, context, result);
            }
        }
    }

    private void RecordTerminalResult(
        QueueExecutionSession session,
        FileQueueItem fileItem,
        int index,
        int total,
        ExecutionContext context,
        ExecutionResult result)
    {
        bool added;
        lock (session.ResultLock)
        {
            added = session.ItemResults.TryAdd(context.ItemId, result);
            if (added)
            {
                switch (result.Status)
                {
                    case ExecutionStatus.Succeeded:
                        session.SucceededCount++;
                        break;
                    case ExecutionStatus.Failed:
                        session.FailedCount++;
                        break;
                    case ExecutionStatus.Cancelled:
                        session.CancelledCount++;
                        break;
                    case ExecutionStatus.Skipped:
                        session.SkippedCount++;
                        break;
                    case ExecutionStatus.PartiallySucceeded:
                        session.PartiallySucceededCount++;
                        break;
                }
            }
        }

        if (!added)
        {
            return;
        }

        AppendJournalMessages(session.Script, result);
        WriteItemEvent(fileItem, context, ItemEventId(result.Status), ItemLevel(result.Status), result.LogStatus, "Элемент очереди завершён", result, result.DurationMs);
        if (!IsItemDetached(fileItem))
        {
            RunOnUi(() =>
            {
                if (!IsItemDetached(fileItem))
                {
                    fileItem.ApplyExecutionResult(result);
                }
            });
        }
        UpdateProgressState(
            session,
            index,
            total,
            100.0);
    }

    private ExecutionResult NormalizeResult(
        ExecutionResult? result,
        ExecutionContext context,
        AbstractScript script)
    {
        if (result is null)
        {
            return ExecutionResult.Failed(
                context,
                new[] { "Скрипт вернул пустой результат." },
                errorCode: "null-result",
                retryable: true,
                cleanupState: CleanupState.NotStarted);
        }

        if (script.IsCancelled && result.Status != ExecutionStatus.Cancelled)
        {
            return RecreateResult(
                result,
                context,
                ExecutionStatus.Cancelled,
                PreferErrorCode(result.ErrorCode, "cancelled"));
        }

        if (result.Status == ExecutionStatus.Succeeded &&
            result.OutputFile is not null &&
            !result.OutputExists)
        {
            return RecreateResult(
                result,
                context,
                ExecutionStatus.Failed,
                PreferErrorCode(result.ErrorCode, "output-missing"),
                outputExists: false,
                retryable: true);
        }

        return result;
    }

    private static string PreferErrorCode(string? current, string fallback)
    {
        return string.IsNullOrWhiteSpace(current) ||
            string.Equals(current, "execution-failed", StringComparison.Ordinal)
            ? fallback
            : current!;
    }

    /// <summary>
    /// Создаёт производный результат с новым статусом, сохраняя диагностические данные
    /// исходного результата (ExceptionInfo, Exception, Retryable, CleanupState, ExitCode, DurationMs).
    /// </summary>
    private static ExecutionResult RecreateResult(
        ExecutionResult source,
        ExecutionContext context,
        ExecutionStatus status,
        string? errorCode,
        bool? outputExists = null,
        bool? retryable = null)
    {
        ItemResult recreated = ItemResult.Create(
            source.ItemId,
            status,
            source.Messages,
            errorCode,
            source.ExitCode,
            source.OutputFile,
            outputExists ?? source.OutputExists,
            source.ExceptionInfo,
            source.Exception,
            retryable ?? source.Retryable,
            source.CleanupState,
            source.DurationMs,
            source.OperationId);

        return ExecutionResult.FromItemResult(context, recreated);
    }

    private void FinalizeExecution(QueueExecutionSession session)
    {
        AbstractScript script = session.Script;
        List<FileQueueItem> filesList = session.Files;
        int total = filesList.Count;

        (int Succeeded, int Failed, int Cancelled, int Skipped, int Partial, int Terminal) counters =
            ReadSessionCounters(session);
        int succeeded = counters.Succeeded;
        int failed = counters.Failed;
        int cancelled = counters.Cancelled;
        int skipped = counters.Skipped;
        int partial = counters.Partial;
        int terminal = counters.Terminal;

        bool allTerminal = total > 0 && terminal == total;
        bool hasProblems = failed > 0 || cancelled > 0 || partial > 0;
        ExecutionStatus aggregateStatus = ResolveAggregateStatus(
            total,
            succeeded,
            failed,
            cancelled,
            skipped,
            partial,
            allTerminal,
            out string finalStatus);

        ApplyFinalScriptState(script, allTerminal, finalStatus);
        PublishQueueCompletion(
            session,
            script,
            aggregateStatus,
            finalStatus,
            total,
            succeeded,
            failed,
            cancelled,
            skipped,
            partial,
            hasProblems);
        UpdateUiAfterFinalize(filesList, script, aggregateStatus, hasProblems);
        ReportTaskbarFinished(failed > 0 || partial > 0, allTerminal ? 100.0 : 0.0, session.BatchContext.OperationId);
        script.RaiseStateChanged();
        ReleaseSessionResources(session);
    }

    private static (int Succeeded, int Failed, int Cancelled, int Skipped, int Partial, int Terminal) ReadSessionCounters(
        QueueExecutionSession session)
    {
        lock (session.ResultLock)
        {
            return (
                session.SucceededCount,
                session.FailedCount,
                session.CancelledCount,
                session.SkippedCount,
                session.PartiallySucceededCount,
                session.ItemResults.Count);
        }
    }

    private static ExecutionStatus ResolveAggregateStatus(
        int total,
        int succeeded,
        int failed,
        int cancelled,
        int skipped,
        int partial,
        bool allTerminal,
        out string finalStatus)
    {
        bool anyTerminalOutcome = succeeded > 0 || failed > 0 || cancelled > 0 || skipped > 0 || partial > 0;
        ExecutionStatus aggregateStatus;
        if (allTerminal && succeeded == total)
        {
            aggregateStatus = ExecutionStatus.Succeeded;
            finalStatus = "Все файлы успешно обработаны";
        }
        else if (allTerminal && failed == total)
        {
            aggregateStatus = ExecutionStatus.Failed;
            finalStatus = "Обработка завершилась ошибкой";
        }
        else if (cancelled > 0 && cancelled == total)
        {
            aggregateStatus = ExecutionStatus.Cancelled;
            finalStatus = $"Обработка отменена: {cancelled} из {total}";
        }
        else if (anyTerminalOutcome)
        {
            aggregateStatus = ExecutionStatus.PartiallySucceeded;
            finalStatus =
                $"Завершено частично: успешно {succeeded}, с ошибкой {failed + partial}, отменено {cancelled}, пропущено {skipped} из {total}";
        }
        else
        {
            aggregateStatus = ExecutionStatus.Cancelled;
            finalStatus = $"Обработка отменена: {cancelled} из {total}";
        }

        return aggregateStatus;
    }

    private static void ApplyFinalScriptState(AbstractScript script, bool allTerminal, string finalStatus)
    {
        if (allTerminal)
        {
            script.SavedGlobalProgress = 100;
        }
        else
        {
            script.SavedGlobalProgress = 0;
        }
        script.SavedStatusText = finalStatus;
        script.IsProcessing = false;
    }

    private void PublishQueueCompletion(
        QueueExecutionSession session,
        AbstractScript script,
        ExecutionStatus aggregateStatus,
        string finalStatus,
        int total,
        int succeeded,
        int failed,
        int cancelled,
        int skipped,
        int partial,
        bool hasProblems)
    {
        ExecutionContext batch = session.BatchContext;
        // При Succeeded ErrorCode обязан быть пустым: потребитель, ищущий отказы
        // по errorCode != null, иначе получал бы ложное срабатывание на успехе.
        // Диагностика успеха остаётся в отдельном свойстве Status.
        string? queueErrorCode = aggregateStatus == ExecutionStatus.Succeeded
            ? null
            : aggregateStatus == ExecutionStatus.Cancelled
                ? "queue-cancelled"
                : hasProblems ? "queue-partial" : "queue-incomplete";
        CleanupState queueCleanupState = aggregateStatus switch
        {
            ExecutionStatus.Succeeded => CleanupState.Completed,
            ExecutionStatus.Cancelled => CleanupState.Partial,
            _ => CleanupState.Partial
        };
        ExecutionResult queueResult = ExecutionResult.Create(
            batch,
            aggregateStatus,
            new[] { finalStatus },
            errorCode: queueErrorCode,
            cleanupState: queueCleanupState,
            durationMs: (DateTime.UtcNow - session.StartTime).TotalMilliseconds);
        lock (session.ResultLock)
        {
            session.LastQueueResult = queueResult;
        }
        AppendJournalText(script, finalStatus);
        if (aggregateStatus == ExecutionStatus.Succeeded)
        {
            AppendJournalText(script, "🎉 Все файлы успешно обработаны.");
        }
        WriteQueueEvent(
            "exec.queue.ended",
            QueueEventLevel(aggregateStatus),
            queueResult.LogStatus,
            finalStatus,
            batch,
            new Dictionary<string, object?>
            {
                ["Total"] = total,
                ["Succeeded"] = succeeded,
                ["Failed"] = failed,
                ["Cancelled"] = cancelled,
                ["Skipped"] = skipped,
                ["PartiallySucceeded"] = partial,
                ["Status"] = aggregateStatus.ToString(),
                ["CleanupState"] = queueCleanupState.ToString(),
                ["DurationMs"] = queueResult.DurationMs
            },
            queueErrorCode);
    }

    private void UpdateUiAfterFinalize(
        List<FileQueueItem> filesList,
        AbstractScript script,
        ExecutionStatus aggregateStatus,
        bool hasProblems)
    {
        bool isActive = ReferenceEquals(ActiveScript, script);
        RunOnUi(() =>
        {
            foreach (FileQueueItem item in filesList)
            {
                item.IsProcessing = false;
            }
            if (isActive)
            {
                IsProcessing = false;
                IsLogExpanded = hasProblems || aggregateStatus != ExecutionStatus.Succeeded;
                ProjectExecutionState(script);
            }
        });
    }

    private void ReleaseSessionResources(QueueExecutionSession session)
    {
        lock (session.ItemSources)
        {
            foreach (CancellationTokenSource source in session.ItemSources.Values)
            {
                try
                {
                    source.Dispose();
                }
                catch (ObjectDisposedException)
                {
                }
            }

            session.ItemSources.Clear();
        }

        try
        {
            session.BatchCts.Dispose();
        }
        catch (ObjectDisposedException)
        {
        }

        _queueExecution.ClearSessionDetached(session);
    }

    private static LogLevel QueueEventLevel(ExecutionStatus status)
    {
        return status switch
        {
            ExecutionStatus.Failed => LogLevel.Error,
            ExecutionStatus.PartiallySucceeded => LogLevel.Warning,
            ExecutionStatus.Cancelled => LogLevel.Warning,
            _ => LogLevel.Info
        };
    }

    private void HandleEmptyQueue(AbstractScript script)
    {
        QueueExecutionSession session = _queueExecution.CreateSession(script, new List<FileQueueItem>());

        ExecutionResult queueResult = ExecutionResult.Create(
            session.BatchContext,
            ExecutionStatus.Failed,
            new[] { "Очередь не содержит файлов для обработки." },
            errorCode: "queue-empty",
            cleanupState: CleanupState.Completed);
        lock (session.ResultLock)
        {
            session.LastQueueResult = queueResult;
        }

        AppendJournalText(script, queueResult.Messages[0]);
        WriteQueueEvent(
            "exec.queue.empty",
            LogLevel.Error,
            LogStatus.Failed,
            "Очередь не содержит файлов для обработки",
            session.BatchContext,
            new Dictionary<string, object?>
            {
                ["Total"] = 0,
                ["Status"] = ExecutionStatus.Failed.ToString(),
                ["ErrorCode"] = "queue-empty"
            },
            "queue-empty");

        script.IsProcessing = false;
        script.SavedStatusText = "Очередь пуста";
        script.SavedGlobalProgress = 0;
        ReportTaskbarFinished(hasErrors: false, finalPercent: 0.0, session.BatchContext.OperationId);
        script.RaiseStateChanged();
        if (ReferenceEquals(ActiveScript, script))
        {
            RunOnUi(() =>
            {
                IsProcessing = false;
                IsLogExpanded = true;
                ProjectExecutionState(script);
            });
        }
    }

    private void HandleBatchException(QueueExecutionSession session, Exception exception)
    {
        AbstractScript script = session.Script;
        List<FileQueueItem> filesList = session.Files;
        _logService.Write(
            "exec.queue.failed",
            LogLevel.Error,
            LogStatus.Failed,
            "Очередь обработки прервана непредвиденной ошибкой",
            exception,
            SourceName,
            context: session.BatchContext.ToLogContext(),
            properties: LogProps
                .Create("ErrorCode", "QUEUE_EXECUTION_FAILED")
                .With("Retryable", true));

        int total = filesList.Count;
        for (int index = 0; index < session.ItemContexts.Count; index++)
        {
            ExecutionContext context = session.ItemContexts[index];
            bool hasResult;
            lock (session.ResultLock)
            {
                hasResult = session.ItemResults.ContainsKey(context.ItemId);
            }

            if (!hasResult && index < total)
            {
                ExecutionResult result = ExecutionResult.FromException(
                    context,
                    exception,
                    new[] { "Критическая ошибка выполнения очереди." },
                    errorCode: "queue-exception",
                    cleanupState: CleanupState.Unknown);
                RecordTerminalResult(session, filesList[index], index, total, context, result);
            }
        }

        FinalizeExecution(session);
    }

    private void HandleQueueStartFailure(
        AbstractScript script,
        List<FileQueueItem> filesList,
        Exception exception)
    {
        List<FileQueueItem> items = filesList.Count > 0 ? filesList : Files.ToList();
        QueueExecutionSession session = EnsureQueueSession(script, items);

        ExecutionContext batch = session.BatchContext;
        _logService.Write(
            "exec.queue.start_failed",
            LogLevel.Error,
            LogStatus.Failed,
            "Запуск очереди обработки не выполнен",
            exception,
            SourceName,
            context: batch.ToLogContext(),
            properties: LogProps
                .Create("ErrorCode", "QUEUE_START_FAILED")
                .With("Retryable", true)
                .With("Total", items.Count));

        int total = items.Count;
        for (int index = 0; index < total; index++)
        {
            ExecutionContext context = session.ItemContexts[index];
            bool hasResult;
            lock (session.ResultLock)
            {
                hasResult = session.ItemResults.ContainsKey(context.ItemId);
            }

            if (!hasResult)
            {
                ExecutionResult result = ExecutionResult.Failed(
                    context,
                    "Очередь не запущена из-за критической ошибки подготовки.",
                    errorCode: "queue-start-failed",
                    retryable: true,
                    cleanupState: CleanupState.NotStarted);
                RecordTerminalResult(session, items[index], index, total, context, result);
            }
        }

        FinalizeExecution(session);
        script.SavedGlobalProgress = 0;
        RunOnUi(() => ProjectExecutionState(script));
    }

    /// <summary>
    /// Гарантирует наличие изолированной сессии для отчётности о сбое запуска,
    /// чтобы терминальные события не потеряли корреляцию.
    /// </summary>
    private QueueExecutionSession EnsureQueueSession(AbstractScript script, List<FileQueueItem> items)
    {
        return _queueExecution.EnsureSession(script, items);
    }

    private void AppendJournalText(AbstractScript script, string message)
    {
        script.AppendToLog($"{message}{Environment.NewLine}");
        script.RaiseStateChanged();
    }

    private void AppendJournalMessages(AbstractScript script, ExecutionResult result)
    {
        if (result.Messages.Count == 0)
        {
            AppendJournalText(
                script,
                result.Status == ExecutionStatus.Succeeded ? "Элемент завершён." : "Элемент не завершён.");
            return;
        }

        foreach (string message in result.Messages)
        {
            AppendJournalText(script, message);
        }
    }

    private void WriteQueueEvent(
        string eventId,
        LogLevel level,
        LogStatus status,
        string message,
        ExecutionContext context,
        IReadOnlyDictionary<string, object?>? properties,
        string? errorCode = null)
    {
        Dictionary<string, object?> merged = new(StringComparer.Ordinal);
        foreach (KeyValuePair<string, object?> pair in context.ToLogProperties())
        {
            merged[pair.Key] = pair.Value;
        }
        if (properties is not null)
        {
            foreach (KeyValuePair<string, object?> pair in properties)
            {
                merged[pair.Key] = pair.Value;
            }
        }

        if (!string.IsNullOrEmpty(errorCode))
        {
            merged["ErrorCode"] = errorCode;
        }

        _logService.Write(new LogEvent
        {
            EventId = eventId,
            Level = level,
            Status = status,
            Source = "WorkPanel",
            OperationId = context.OperationId,
            Message = message,
            ErrorCode = string.IsNullOrEmpty(errorCode) ? null : errorCode,
            Properties = merged
        });
    }

    private void WriteItemEvent(
        FileQueueItem fileItem,
        ExecutionContext context,
        string eventId,
        LogLevel level,
        LogStatus status,
        string message,
        ExecutionResult? result,
        double durationMs)
    {
        Dictionary<string, object?> properties = new(StringComparer.Ordinal);
        foreach (KeyValuePair<string, object?> pair in context.ToLogProperties())
        {
            properties[pair.Key] = pair.Value;
        }

        properties["FileName"] = SafeFileName(fileItem.FilePath);

        string? errorCode = null;
        double resolvedDuration = durationMs;
        if (result is not null)
        {
            errorCode = result.Status == ExecutionStatus.Succeeded ? null : result.ErrorCode;
            resolvedDuration = durationMs > 0 ? durationMs : result.DurationMs;

            properties["Status"] = result.Status.ToString();
            properties["OutputExists"] = result.OutputExists;
            properties["Retryable"] = result.Retryable;
            properties["CleanupState"] = result.CleanupState.ToString();
            properties["MessageCount"] = result.Messages.Count;
            properties["DurationMs"] = resolvedDuration;
            if (!string.IsNullOrEmpty(errorCode))
            {
                properties["ErrorCode"] = errorCode;
            }

            if (result.ExitCode is not null)
            {
                properties["ExitCode"] = result.ExitCode.Value;
            }
        }

        LogEvent logEvent = new LogEvent
        {
            EventId = eventId,
            Level = level,
            Status = status,
            Source = "WorkPanel",
            OperationId = context.OperationId,
            ItemId = context.ItemId,
            Message = message,
            DurationMs = resolvedDuration > 0 ? resolvedDuration : null,
            ErrorCode = errorCode,
            ExitCode = result?.ExitCode,
            Properties = properties,
            Exception = result?.ExceptionInfo
        };
        _logService.Write(logEvent);
    }

    private static string ItemEventId(ExecutionStatus status)
    {
        return status switch
        {
            ExecutionStatus.Succeeded => "exec.item.succeeded",
            ExecutionStatus.Failed => "exec.item.failed",
            ExecutionStatus.Cancelled => "exec.item.cancelled",
            ExecutionStatus.Skipped => "exec.item.skipped",
            ExecutionStatus.PartiallySucceeded => "exec.item.partial",
            _ => "exec.item.failed"
        };
    }

    private static LogLevel ItemLevel(ExecutionStatus status)
    {
        return status switch
        {
            ExecutionStatus.Failed => LogLevel.Error,
            ExecutionStatus.PartiallySucceeded => LogLevel.Warning,
            _ => LogLevel.Info
        };
    }

    private static string SafeFileName(string path)
    {
        if (Uri.TryCreate(path, UriKind.Absolute, out Uri? uri) &&
            (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
        {
            return "media";
        }

        string name = Path.GetFileName(path);
        return string.IsNullOrWhiteSpace(name) ? "item" : name;
    }

    private void RunOnUi(Action action)
    {
        var dispatcher = App.CurrentMainWindow?.DispatcherQueue;
        if (dispatcher is null || dispatcher.HasThreadAccess)
        {
            action();
            return;
        }

        if (!dispatcher.TryEnqueue(() => action()))
        {
            action();
        }
    }

    /// <summary>
    /// Проецирует сохранённое состояние прогресса скрипта на свойства ViewModel (ишью #121).
    /// Единственная точка записи StatusText/GlobalProgressValue/IsProcessing из состояния
    /// скрипта: завершения очереди, восстановление и обработчик StateChanged идут через неё,
    /// поэтому переключение вкладок и параллельные сессии не рассинхронизируют UI.
    /// Вызывать только в UI-потоке (внутри RunOnUi или синхронных обработчиков).
    /// Для чужого (неактивного) скрипта ничего не делает.
    /// </summary>
    private void ProjectExecutionState(AbstractScript script)
    {
        if (!ReferenceEquals(ActiveScript, script))
        {
            return;
        }

        StatusText = script.SavedStatusText;
        GlobalProgressValue = script.SavedGlobalProgress;
        IsProcessing = script.IsProcessing;
    }

    private void OnScriptStateChanged(object? sender, EventArgs e)
    {
        RunOnUi(() =>
        {
            if (ActiveScript == null) return;
            if (sender is AbstractScript source && !ReferenceEquals(source, ActiveScript)) return;

            string savedLogText = ActiveScript.SavedLogText;
            if (!string.Equals(LogText, savedLogText, StringComparison.Ordinal))
            {
                LogText = savedLogText;
            }
            ProjectExecutionState(ActiveScript);
            IsStartButtonEnabled = !IsProcessing && CheckDependencies();
        });
    }

    /// <summary>
    /// Определяет, нужно ли отправлять промежуточное обновление прогресса в UI.
    /// Ограничивает частоту обновлений (~6 Гц), сохраняя первое и изменившие смысл обновления.
    /// Метрики (FPS, битрейт) тоже участвуют в решении, иначе их обновления терялись бы.
    /// </summary>
    private bool ShouldEmitProgress(
        QueueExecutionSession session,
        int fileIndex,
        double percent,
        string msg,
        double? fps = null,
        string? bitrate = null)
    {
        lock (session.ProgressLock)
        {
            int now = Environment.TickCount;
            bool isFirst = !session.LastProgressEmit.TryGetValue(fileIndex, out var last);
            bool changed = isFirst ||
                Math.Abs(percent - last.Percent) > 0.0001 ||
                !string.Equals(last.Msg, msg ?? "", StringComparison.Ordinal) ||
                (fps.HasValue && Math.Abs(fps.Value - last.Fps) > 0.0001) ||
                !string.Equals(last.Bitrate ?? "", bitrate ?? "", StringComparison.Ordinal);
            bool elapsed = isFirst || (uint)(now - last.Tick) > 150;
            bool heartbeat = isFirst || (uint)(now - last.Tick) > 1000;

            if ((changed && (isFirst || elapsed)) || heartbeat)
            {
                session.LastProgressEmit[fileIndex] = (now, percent, msg ?? "", fps ?? 0.0, bitrate ?? "");
                return true;
            }

            return false;
        }
    }

    private void UpdateFileStatus(
        FileQueueItem fileItem,
        string status,
        double progress,
        FileProcessingState? state = null,
        AbstractScript? notifyScript = null)
    {
        if (IsItemDetached(fileItem))
        {
            return;
        }

        RunOnUi(() =>
        {
            if (IsItemDetached(fileItem))
            {
                return;
            }

            fileItem.Status = status;
            fileItem.Progress = progress;
            if (state.HasValue)
            {
                fileItem.State = state.Value;
            }
        });

        notifyScript?.RaiseStateChanged();
    }

    /// <summary>
    /// Обновляет инкрементальный прогресс сессии, публикует итог в сохранённое
    /// состояние скрипта и оповещает подписчиков единственным вызовом RaiseStateChanged,
    /// через который ViewModel проецирует прогресс в UI (ишью #121).
    /// </summary>
    private void UpdateProgressState(
        QueueExecutionSession session,
        int fileIndex,
        int totalCount,
        double filePercent,
        double? fps = null,
        string? bitrate = null)
    {
        AbstractScript script = session.Script;
        if (totalCount <= 0) return;
        if (fileIndex >= 0 && fileIndex < session.ItemContexts.Count)
        {
            lock (session.ResultLock)
            {
                if (session.ItemResults.ContainsKey(session.ItemContexts[fileIndex].ItemId))
                {
                    return;
                }
            }
        }

        double overallPercent;
        int finishedCount;
        string etaStr;
        string metricsText;

        lock (session.ProgressLock)
        {
            UpdateFileProgressLocked(session, fileIndex, filePercent, fps, bitrate);

            overallPercent = CalculateOverallPercent(session, totalCount);
            etaStr = CalculateEta(session, overallPercent);
            finishedCount = session.FinishedCountIndex;
            metricsText = BuildMetricsText(session);

            // Публикуем состояние под тем же lock: при параллельной обработке
            // более старый поток иначе мог бы записать данные после более новых.
            script.SavedStatusText =
                $"Выполнение: готово {finishedCount} из {totalCount} ({overallPercent:F1}%){metricsText} | Осталось: {etaStr}";
            script.SavedGlobalProgress = overallPercent;
        }

        ReportTaskbarProgress(overallPercent, session.BatchContext.OperationId);

        script.RaiseStateChanged();
    }

    /// <summary>
    /// Обновляет индивидуальный прогресс файла в словарях сессии.
    /// Вызывается под захваченным <see cref="QueueExecutionSession.ProgressLock"/>.
    /// </summary>
    private static void UpdateFileProgressLocked(
        QueueExecutionSession session,
        int fileIndex,
        double filePercent,
        double? fps,
        string? bitrate)
    {
        // 1. Обновляем индивидуальный прогресс файла в словаре (инкрементально)
        double oldPercent = session.FilesProgress.TryGetValue(fileIndex, out var oldVal) ? oldVal : 0.0;
        session.FilesProgress[fileIndex] = filePercent;
        session.ProgressSumTotal += filePercent - oldPercent;

        if (filePercent >= 100.0)
        {
            if (session.FinishedIndices.Add(fileIndex))
            {
                session.FinishedCountIndex++;
            }
            session.ActiveFps.Remove(fileIndex);
            session.ActiveBitrates.Remove(fileIndex);
        }
        else
        {
            if (fps.HasValue)
            {
                session.ActiveFps[fileIndex] = fps.Value;
            }
            if (!string.IsNullOrEmpty(bitrate))
            {
                session.ActiveBitrates[fileIndex] = bitrate;
            }
        }
    }

    /// <summary>
    /// Рассчитывает общий процент очереди (0-100%) по сумме прогресса файлов.
    /// Вызывается под захваченным <see cref="QueueExecutionSession.ProgressLock"/>.
    /// </summary>
    private static double CalculateOverallPercent(QueueExecutionSession session, int totalCount)
    {
        // 2. Рассчитываем общий процент очереди (0-100%)
        double overallPercent = (session.ProgressSumTotal / (totalCount * 100.0)) * 100.0;
        return Math.Min(Math.Max(overallPercent, 0.0), 100.0);
    }

    /// <summary>
    /// Формирует строку оставшегося времени (ETA) очереди.
    /// Вызывается под захваченным <see cref="QueueExecutionSession.ProgressLock"/>.
    /// </summary>
    private static string CalculateEta(QueueExecutionSession session, double overallPercent)
    {
        // 3. Рассчитываем общее оставшееся время (ETA) для очереди
        double elapsedSeconds = (DateTime.UtcNow - session.StartTime).TotalSeconds;
        string etaStr = "-";

        if (overallPercent > 1.0) // Начинаем расчет после 1% для стабильности
        {
            double totalEstSeconds = elapsedSeconds / (overallPercent / 100.0);
            double remainingSeconds = totalEstSeconds - elapsedSeconds;
            if (remainingSeconds > 0)
            {
                int remM = (int)(remainingSeconds / 60);
                int remS = (int)(remainingSeconds % 60);
                if (remM > 60)
                {
                    int remH = remM / 60;
                    remM = remM % 60;
                    etaStr = $"{remH:D2}:{remM:D2}:{remS:D2}";
                }
                else
                {
                    etaStr = $"{remM:D2}:{remS:D2}";
                }
            }
        }

        return etaStr;
    }

    /// <summary>
    /// Собирает текстовые метрики (FPS, битрейт) первого активного файла.
    /// Вызывается под захваченным <see cref="QueueExecutionSession.ProgressLock"/>.
    /// </summary>
    private static string BuildMetricsText(QueueExecutionSession session)
    {
        double? displayFps = null;
        string? displayBitrate = null;

        // Находим первый активный файл для отображения его метрик
        int? targetIndex = null;
        foreach (var idx in session.FilesProgress.Keys)
        {
            if (!session.FinishedIndices.Contains(idx) && session.FilesProgress[idx] < 100.0)
            {
                if (targetIndex == null || idx < targetIndex.Value)
                {
                    targetIndex = idx;
                }
            }
        }

        if (targetIndex.HasValue)
        {
            if (session.ActiveFps.TryGetValue(targetIndex.Value, out double f)) displayFps = f;
            if (session.ActiveBitrates.TryGetValue(targetIndex.Value, out string? b)) displayBitrate = b;
        }

        string metricsText = "";
        if (displayFps.HasValue)
        {
            metricsText += $" | {displayFps.Value:F0} FPS";
        }
        if (!string.IsNullOrEmpty(displayBitrate))
        {
            metricsText += $" | {displayBitrate}";
        }

        return metricsText;
    }

    /// <summary>
    /// Дублирует общий прогресс очереди в иконку панели задач (зелёное состояние).
    /// Служба сама троттлит вызовы и молча пропускает их без окна.
    /// При параллельных сессиях индикатор ведёт самая ранняя живая сессия
    /// (ишью #123): отчёты чужой операции запоминаются, но значок не трогают.
    /// </summary>
    private void ReportTaskbarProgress(double overallPercent, string operationId)
    {
        bool forward;
        lock (_taskbarLock)
        {
            if (!_taskbarRefCounts.ContainsKey(operationId))
            {
                _taskbarRefCounts[operationId] = 1;
                _taskbarOrder.Add(operationId);
            }

            _taskbarPercents[operationId] = overallPercent;
            if (_taskbarOwnerId is null || !_taskbarRefCounts.ContainsKey(_taskbarOwnerId))
            {
                _taskbarOwnerId = operationId;
            }

            forward = string.Equals(_taskbarOwnerId, operationId, StringComparison.Ordinal);
        }

        if (forward)
        {
            _taskbarProgress?.SetProgress(overallPercent);
        }
    }

    /// <summary>
    /// Синхронизирует иконку панели задач с итогом очереди:
    /// красное состояние только при ошибках элементов, иначе сброс индикатора
    /// (успех, отмена и пропуск без отказов не являются ошибкой).
    /// Снятие владельца по идентификатору операции (ишью #123): пока жива хоть
    /// одна сессия, индикатор не сбрасывается — владение переходит следующей
    /// сессии с повторной публикацией её последнего процента.
    /// </summary>
    private void ReportTaskbarFinished(bool hasErrors, double finalPercent, string operationId)
    {
        double? adoptedPercent = null;
        bool forwardError = false;
        bool forwardClear = false;
        lock (_taskbarLock)
        {
            if (_taskbarRefCounts.TryGetValue(operationId, out int refs))
            {
                refs--;
                if (refs > 0)
                {
                    _taskbarRefCounts[operationId] = refs;
                    return;
                }

                _taskbarRefCounts.Remove(operationId);
                _taskbarPercents.Remove(operationId);
                _taskbarOrder.Remove(operationId);
            }
            else if (_taskbarOrder.Count > 0)
            {
                // Чужой финиш без регистрации при живых владельцах: значок не трогаем.
                return;
            }

            if (_taskbarOrder.Count == 0)
            {
                _taskbarOwnerId = null;
                if (hasErrors)
                {
                    forwardError = true;
                }
                else
                {
                    forwardClear = true;
                }
            }
            else if (string.Equals(_taskbarOwnerId, operationId, StringComparison.Ordinal))
            {
                _taskbarOwnerId = _taskbarOrder[0];
                adoptedPercent = _taskbarPercents.TryGetValue(_taskbarOwnerId, out double percent)
                    ? percent
                    : 0.0;
            }
        }

        if (adoptedPercent.HasValue)
        {
            _taskbarProgress?.SetProgress(adoptedPercent.Value);
        }
        else if (forwardError)
        {
            if (_taskbarProgress is null)
            {
                return;
            }

            _taskbarProgress.SetError(finalPercent);
        }
        else if (forwardClear)
        {
            _taskbarProgress?.Clear();
        }
    }

    /// <summary>
    /// Проверяет, отсоединён ли элемент от очереди (удалён во время обработки).
    /// </summary>
    private bool IsItemDetached(FileQueueItem item) => _queueExecution.IsDetached(item);

    /// <summary>
    /// Проверяет, завершился ли зонд элемента без структуры (разовый сбой).
    /// </summary>
    private bool IsProbeFailed(FileQueueItem item)
    {
        lock (_probeLock)
        {
            return _failedProbes.Contains(item);
        }
    }

    /// <summary>
    /// Смоук-проба (tools/smoke.py): доступ к признаку «зонд завершился без структуры».
    /// </summary>
    /// <param name="item">Элемент очереди.</param>
    internal bool IsProbeFailedForSelfTest(FileQueueItem item) => IsProbeFailed(item);

    /// <summary>
    /// Запоминает или снимает признак «зонд завершился без структуры».
    /// </summary>
    private void SetProbeFailed(FileQueueItem item, bool failed)
    {
        lock (_probeLock)
        {
            if (failed)
            {
                _failedProbes.Add(item);
            }
            else
            {
                _failedProbes.Remove(item);
            }
        }
    }

    /// <summary>
    /// Пересоздаёт источник отмены фоновых зондов, гася зонды прежнего контекста.
    /// Вызывается только при смене скрипта или коллекции файлов.
    /// </summary>
    private void ResetProbeCts()
    {
        CancellationTokenSource previous;
        lock (_probeLock)
        {
            previous = _probeCts;
            _probeCts = new CancellationTokenSource();
        }

        try
        {
            previous.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        try
        {
            previous.Dispose();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    /// <summary>
    /// Помечает элемент отсоединённым через сервис очереди (ишью #121):
    /// гасится per-item токен (ишью #122), отменяется активный зонд (ишью #124).
    /// </summary>
    private void DetachQueueItem(FileQueueItem item)
    {
        _queueExecution.DetachItem(item);
    }

    /// <summary>
    /// Запускает фоновый асинхронный технический анализ медиафайла,
    /// если он ещё не выполнен и не выполняется.
    /// Результат не записывается в отсоединённые элементы.
    /// </summary>
    private void StartAsyncAnalysis(FileQueueItem item)
    {
        // Ссылки скачивания зондировать нечем: локального файла ещё нет.
        if (item.FilePath.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            item.FilePath.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        CancellationTokenSource source;
        CancellationToken token;
        lock (_probeLock)
        {
            if (_pendingProbes.TryGetValue(item, out CancellationTokenSource? started) &&
                ReferenceEquals(started, _probeCts))
            {
                return;
            }

            source = _probeCts;
            try
            {
                token = source.Token;
            }
            catch (ObjectDisposedException)
            {
                // Источник погашен (страница выгружена, контекст сменён): поднимаем новый,
                // иначе добавление файла падало бы исключением из CollectionChanged
                // и очередь не получала бы анализ вовсе.
                source = new CancellationTokenSource();
                _probeCts = source;
                token = source.Token;
            }

            _pendingProbes[item] = source;
        }

        _ = Task.Run(async () =>
        {
            MediaStructure? structure = null;
            try
            {
                structure = await _mediaProbeService
                    .ProbeAsync(item.FilePath, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                // Отмена при смене скрипта или очереди: неполный результат не нужен.
            }
            catch (Exception ex)
            {
                _logService.Write("media.probe.background_failed", LogLevel.Warning, LogStatus.Failed, $"Фоновый анализ файла '{LogProps.FileName(item.FilePath)}' не выполнен", ex, SourceName, properties: LogProps.Create("FileName", LogProps.FileName(item.FilePath)).With("ErrorCode", "BACKGROUND_PROBE_FAILED"));
            }
            finally
            {
                lock (_probeLock)
                {
                    if (_pendingProbes.TryGetValue(item, out CancellationTokenSource? current) &&
                        ReferenceEquals(current, source))
                    {
                        _pendingProbes.Remove(item);
                    }
                }
            }

            if (token.IsCancellationRequested)
            {
                // Зонд прерван сменой контекста: неполный результат в очередь не пишем.
                return;
            }

            if (structure != null)
            {
                SetProbeFailed(item, false);
                RunOnUi(() =>
                {
                    if (!IsItemDetached(item))
                    {
                        item.MediaInfo = structure;
                    }
                });
                return;
            }

            // Пустой результат (файл недоступен, утилита не ответила) тоже завершает
            // анализ, иначе панель «Дорожки» ждёт структуру бесконечно. Уже полученную
            // чужим зондом структуру заглушка не затирает, а признак сбоя остаётся:
            // следующий вход на экран пробует анализ снова, пока он не удастся.
            SetProbeFailed(item, true);
            RunOnUi(() =>
            {
                if (!IsItemDetached(item) && item.MediaInfo == null)
                {
                    item.MediaInfo = new MediaStructure { FilePath = item.FilePath };
                }
            });
        });
    }

    private void OnFilesCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Remove && e.OldItems != null)
        {
            foreach (FileQueueItem item in e.OldItems)
            {
                DetachQueueItem(item);
                SetProbeFailed(item, false);
            }
        }
        else if (e.Action == NotifyCollectionChangedAction.Replace)
        {
            if (e.OldItems != null)
            {
                foreach (FileQueueItem item in e.OldItems)
                {
                    DetachQueueItem(item);
                    SetProbeFailed(item, false);
                }
            }

            if (e.NewItems != null)
            {
                foreach (FileQueueItem item in e.NewItems)
                {
                    _queueExecution.Reattach(item);
                }
            }
        }
        else if (e.Action == NotifyCollectionChangedAction.Reset)
        {
            CancelActiveBatchOnClear();

            // Очередь очищена: признаки сбоев зондов её элементов больше не нужны.
            lock (_probeLock)
            {
                _failedProbes.Clear();
            }
        }
        else if (e.Action == NotifyCollectionChangedAction.Add && e.NewItems != null)
        {
            foreach (FileQueueItem item in e.NewItems)
            {
                _queueExecution.Reattach(item);
            }

            // Добавленный файл сразу уходит в анализ: панель «Дорожки» ждёт MediaInfo,
            // а список файлов может быть скрыт переключением вкладки в этот момент.
            foreach (FileQueueItem item in e.NewItems)
            {
                if (item.MediaInfo == null)
                {
                    StartAsyncAnalysis(item);
                }
            }
        }

        UpdateOutputPathPlaceholder();
    }

    /// <summary>
    /// Гасит батч активной очереди при очистке списка файлов:
    /// нечему дописывать результаты, процессы останавливаются сразу.
    /// </summary>
    private void CancelActiveBatchOnClear()
    {
        AbstractScript? active = ActiveScript;
        if (active is null)
        {
            return;
        }

        if (_queueExecution.TryGetSession(active, out QueueExecutionSession? session) && session is not null)
        {
            foreach (FileQueueItem item in session.Files)
            {
                _queueExecution.DetachItem(item);
            }

            try
            {
                session.BatchCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    public void UpdateOutputPathPlaceholder()
    {
        if (ActiveScript == null)
        {
            OutputPathPlaceholder = "По умолчанию (в папку с исходными файлами)";
            return;
        }

        string baseDir = "";
        if (ActiveScript is Scripts.MediaDownloaderScript)
        {
            baseDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        }
        else if (Files != null && Files.Count > 0)
        {
            try
            {
                var firstFile = Files[0].FilePath;
                if (!string.IsNullOrEmpty(firstFile))
                {
                    if (firstFile.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                        firstFile.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                    {
                        baseDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
                    }
                    else
                    {
                        baseDir = Path.GetDirectoryName(Path.GetFullPath(firstFile)) ?? "";
                    }
                }
            }
            catch
            {
                // Игнорируем
            }
        }

        if (string.IsNullOrEmpty(baseDir))
        {
            OutputPathPlaceholder = "По умолчанию (в папку с исходными файлами)";
            return;
        }

        if (_settingsManager.UseAutoSubfolder)
        {
            string subfolderName = _settingsManager.DefaultOutputSubfolder;
            if (string.IsNullOrWhiteSpace(subfolderName))
            {
                subfolderName = "KTools_Result";
            }
            baseDir = Path.Combine(baseDir, subfolderName);
        }

        OutputPathPlaceholder = $"По умолчанию: {baseDir}";
    }

    private bool _disposed;

    /// <summary>
    /// Детерминированно снимает подписки WeakReferenceMessenger (ишью #125).
    /// Без вызова Transient-VM оставалась получателем сообщений до сборки мусора.
    /// Повторный вход кэшированной страницы восстанавливает подписки через
    /// <see cref="Initialize(KTools_App.Core.AbstractScript, System.Collections.ObjectModel.ObservableCollection{KTools_App.Core.FileQueueItem})"/>, поэтому вызов из Unloaded безопасен.
    /// </summary>
    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Освобождает подписки мессенджера. Повторные вызовы безопасны.
    /// </summary>
    /// <param name="disposing">Признак явного освобождения управляемых ресурсов.</param>
    protected virtual void Dispose(bool disposing)
    {
        if (_disposed)
        {
            return;
        }

        if (disposing)
        {
            WeakReferenceMessenger.Default.UnregisterAll(this);
            _probeCts.Dispose();
        }

        _disposed = true;
    }
}

/// <summary>
/// Сообщение для уведомления об изменении активного скрипта на WorkPanel.
/// </summary>
public sealed class ActiveScriptChangedMessage
{
    /// <summary>Активный исполняемый скрипт.</summary>
    public AbstractScript Script { get; }

    /// <summary>
    /// Инициализирует новый экземпляр ActiveScriptChangedMessage.
    /// </summary>
    public ActiveScriptChangedMessage(AbstractScript script)
    {
        Script = script;
    }
}
