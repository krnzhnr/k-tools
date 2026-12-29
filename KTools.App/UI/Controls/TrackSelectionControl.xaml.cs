// -*- coding: utf-8 -*-
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;

using CommunityToolkit.Mvvm.Messaging;

using KTools_App.Core;
using KTools_App.Diagnostics;
using KTools_App.Scripts;
using KTools_App.Services.Contracts;
using KTools_App.ViewModels;

using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

using Windows.UI.Text;

namespace KTools_App.UI.Controls;

/// <summary>
/// Представляет отдельный логический узел внутри дерева дорожек.
/// Используется в качестве контекста данных для элементов TreeViewNode.
/// Все свойства и комментарии выполнены на русском языке.
/// </summary>
public sealed class TrackNodeItem
{
    /// <summary>
    /// Текст для отображения в дереве.
    /// </summary>
    public string Text { get; set; } = string.Empty;

    /// <summary>
    /// Глиф иконки из шрифта Segoe MDL2 Assets.
    /// </summary>
    public string IconGlyph { get; set; } = string.Empty;

    /// <summary>
    /// Абсолютный путь к файлу на диске.
    /// </summary>
    public string FilePath { get; set; } = string.Empty;

    /// <summary>
    /// Идентификатор дорожки (null для файлов и шрифтов).
    /// </summary>
    public int? TrackId { get; set; }

    /// <summary>
    /// Идентификатор встроенного вложения (null для файлов и дорожек).
    /// </summary>
    public int? AttachmentId { get; set; }

    /// <summary>
    /// Определяет, является ли данный узел встроенным шрифтом.
    /// </summary>
    public bool IsFont { get; set; }

    /// <summary>
    /// Определяет, является ли данный узел корневым элементом файла.
    /// </summary>
    public bool IsFile { get; set; }

    /// <summary>
    /// Данные видео-, аудио- или субтитров (null для файлов и шрифтов).
    /// </summary>
    public MediaTrack? Track { get; set; }

    /// <summary>
    /// Данные встроенного вложения (null для файлов и дорожек).
    /// </summary>
    public MediaAttachment? Attachment { get; set; }

    public FontWeight Weight => IsFile ? FontWeights.SemiBold : FontWeights.Normal;

    /// <summary>
    /// Возвращает отрицательный отступ слева для дочерних узлов (дорожек),
    /// чтобы скрыть пустое пространство, зарезервированное под стрелку раскрытия.
    /// </summary>
    public Thickness NodeMargin => IsFile
        ? new Thickness(0, 0, 0, 0)
        : new Thickness(-24, 0, 0, 0);
}

/// <summary>
/// Персистентное состояние одноразовой подсказки о горизонтальной прокрутке фильтров.
/// Факт показа хранится в настройках («General»/«DemuxScrollTipShown») и переживает
/// пересоздание элемента управления и перезапуск приложения (ишью #77).
/// </summary>
public sealed class DemuxScrollTipTracker
{
    /// <summary>
    /// Группа настройки с флагом показа подсказки.
    /// Совпадает с группой, используемой «Сбросить настройки» для общих параметров.
    /// </summary>
    public const string SettingsGroup = "General";

    /// <summary>
    /// Ключ настройки с флагом показа подсказки.
    /// Для сброса флага вместе с остальными настройками достаточно записи
    /// «General/DemuxScrollTipShown» со значением false в набор сброса.
    /// </summary>
    public const string SettingsKey = "DemuxScrollTipShown";

    private readonly ISettingsManager _settingsManager;

    /// <summary>
    /// Инициализирует трекер факта показа подсказки.
    /// </summary>
    /// <param name="settingsManager">Менеджер настроек для чтения и записи флага.</param>
    public DemuxScrollTipTracker(ISettingsManager settingsManager)
    {
        _settingsManager = settingsManager ?? throw new ArgumentNullException(nameof(settingsManager));
    }

    /// <summary>
    /// Проверяет, показывалась ли подсказка ранее.
    /// </summary>
    /// <returns>True, если факт показа уже сохранён в настройках.</returns>
    public bool HasBeenShown()
    {
        return _settingsManager.GetSetting(SettingsGroup, SettingsKey, false);
    }

    /// <summary>
    /// Запоминает факт показа подсказки в настройках.
    /// </summary>
    public void MarkAsShown()
    {
        _settingsManager.SetSetting(SettingsGroup, SettingsKey, true);
    }
}

/// <summary>
/// Пользовательский элемент управления для наглядного выбора извлекаемых дорожек
/// и шрифтов на базе WinUI 3 TreeView в режиме множественного выбора.
/// Все комментарии и логирование выполнены исключительно на русском языке.
/// </summary>
public sealed partial class TrackSelectionControl : UserControl
{
    private const string SourceName = nameof(TrackSelectionControl);
    public TrackSelectionViewModel ViewModel { get; }
    private readonly ILogService _logService;

    private readonly Microsoft.UI.Dispatching.DispatcherQueue _dispatcherQueue =
        Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
    private ObservableCollection<FileQueueItem>? _files;
    private readonly HashSet<FileQueueItem> _subscribedItems = new();

    private AbstractScript? _activeScript;

    /// <summary>
    /// Текущий активный скрипт обработки для сохранения выбора.
    /// </summary>
    public AbstractScript? ActiveScript
    {
        get => _activeScript;
        set
        {
            if (_activeScript != value)
            {
                _activeScript = value;
                ViewModel.ActiveScript = value;
                UpdateHeaderAndDescription();
            }
        }
    }

    private bool _isUpdatingSelectAll;
    private bool _isResettingFilters;
    private bool _isUpdatingSelection;
    private bool _hasShownScrollTip;
    private readonly DemuxScrollTipTracker _scrollTipTracker;
    private bool _isUnloaded;
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _rebuildTreeTimer;

    /// <summary>
    /// Инициализирует контрол выбора дорожек зависимостями, переданными рабочей панелью.
    /// </summary>
    /// <param name="viewModel">Модель представления выбора дорожек.</param>
    /// <param name="logService">Журнал приложения.</param>
    /// <param name="settingsManager">Менеджер настроек приложения.</param>
    public TrackSelectionControl(
        TrackSelectionViewModel viewModel,
        ILogService logService,
        ISettingsManager settingsManager)
    {
        ViewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        _logService = logService ?? throw new ArgumentNullException(nameof(logService));
        _scrollTipTracker = new DemuxScrollTipTracker(
            settingsManager ?? throw new ArgumentNullException(nameof(settingsManager)));

        InitializeComponent();
        Loaded += TrackSelectionControl_Loaded;
        Unloaded += TrackSelectionControl_Unloaded;

        _rebuildTreeTimer = _dispatcherQueue.CreateTimer();
        _rebuildTreeTimer.Interval = TimeSpan.FromMilliseconds(100);
        _rebuildTreeTimer.IsRepeating = false;
        _rebuildTreeTimer.Tick += (s, e) => RebuildTreeCore();
    }

    /// <summary>
    /// Динамически обновляет заголовок и описание панели выбора дорожек в зависимости от активного скрипта.
    /// </summary>
    private void UpdateHeaderAndDescription()
    {
        if (TitleTextBlock == null || DescriptionTextBlock == null)
        {
            return;
        }

        if (_activeScript is StreamManagementScript)
        {
            TitleTextBlock.Text = "Управление потоками медиа";
            DescriptionTextBlock.Text = "Отметьте галочками аудио, видео или субтитры, которые вы хотите сохранить или удалить.";
        }
        else
        {
            // По умолчанию (для скрипта "Разборка контейнера" и др.)
            TitleTextBlock.Text = "Выбор дорожек и встроенных шрифтов";
            DescriptionTextBlock.Text = "Отметьте галочками аудио, видео, субтитры или шрифты, которые вы хотите извлечь из контейнеров.";
        }
    }

    /// <summary>
    /// Восстанавливает подписки на события при загрузке элемента управления в визуальное дерево
    /// и запускает перестроение дерева дорожек для отражения актуального состояния файлов.
    /// </summary>
    private void TrackSelectionControl_Loaded(object sender, RoutedEventArgs e)
    {
        _isUnloaded = false;
        UpdateHeaderAndDescription();
        _logService.Write(
            "ui.track_selection.loaded",
            LogLevel.Debug,
            LogStatus.Succeeded,
            "Панель выбора дорожек загружена, подписки восстановлены",
            source: SourceName);

        if (_files != null)
        {
            _files.CollectionChanged -= OnFilesCollectionChanged;
            _files.CollectionChanged += OnFilesCollectionChanged;
            ViewModel.Files = _files;

            // Восстанавливаем индивидуальные подписки на файлы
            UnsubscribeFromItems();
            SubscribeToItems();

            RebuildTree();
        }
    }

    /// <summary>
    /// Привязать виджет к коллекции импортированных файлов.
    /// Подписывается на события добавления, удаления и фонового анализа файлов.
    /// </summary>
    /// <param name="files">Наблюдаемая коллекция импортированных файлов.</param>
    public void Populate(ObservableCollection<FileQueueItem> files)
    {
        _logService.Write(
            "ui.track_selection.queue_bound",
            LogLevel.Debug,
            LogStatus.Changed,
            "Панель выбора дорожек привязана к очереди файлов",
            source: SourceName);
        // Новая привязка — новый контекст (смена скрипта): фильтры сбрасываем.
        // Переключение вкладок идёт через Loaded/RebuildTree без Populate и фильтры сохраняет.
        ViewModel.ClearAllRules();
        if (_files != null)
        {
            _files.CollectionChanged -= OnFilesCollectionChanged;
            UnsubscribeFromItems();
        }
        _files = files;
        ViewModel.Files = files;
        if (_files != null)
        {
            _files.CollectionChanged += OnFilesCollectionChanged;
            SubscribeToItems();
        }
        RebuildTree();
    }

    /// <summary>
    /// Собрать результаты выбора дорожек и вложений пользователем.
    /// </summary>
    /// <param name="selectedTracks">Словарь (путь к файлу -> список ID выбранных дорожек).</param>
    /// <param name="selectedAttachments">Словарь (путь к файлу -> список ID выбранных шрифтов).</param>
    public void GetSelectedTracksAndAttachments(
        out Dictionary<string, List<int>> selectedTracks,
        out Dictionary<string, List<int>> selectedAttachments)
    {
        selectedTracks = new Dictionary<string, List<int>>();
        selectedAttachments = new Dictionary<string, List<int>>();

        try
        {
            var selectedNodes = TracksTreeView.SelectedNodes;

            foreach (var fileNode in TracksTreeView.RootNodes)
            {
                foreach (var trackNode in fileNode.Children)
                {
                    if (selectedNodes.Contains(trackNode) && trackNode.Content is TrackNodeItem item)
                    {
                        if (item.TrackId.HasValue)
                        {
                            if (!selectedTracks.TryGetValue(item.FilePath, out var list))
                            {
                                list = new List<int>();
                                selectedTracks[item.FilePath] = list;
                            }
                            if (!list.Contains(item.TrackId.Value))
                            {
                                list.Add(item.TrackId.Value);
                            }
                        }
                        else if (item.AttachmentId.HasValue && item.IsFont)
                        {
                            if (!selectedAttachments.TryGetValue(item.FilePath, out var list))
                            {
                                list = new List<int>();
                                selectedAttachments[item.FilePath] = list;
                            }
                            if (!list.Contains(item.AttachmentId.Value))
                            {
                                list.Add(item.AttachmentId.Value);
                            }
                        }
                    }
                }
            }

            int tracksCount = selectedTracks.Values.Sum(l => l.Count);
            int attachCount = selectedAttachments.Values.Sum(l => l.Count);
            _logService.Write(
                "ui.track_selection.collected",
                LogLevel.Debug,
                LogStatus.Succeeded,
                $"Выбор в панели дорожек собран: дорожек {tracksCount}, вложений {attachCount}",
                source: SourceName,
                properties: LogProps
                    .Create("Count", tracksCount)
                    .With("Total", attachCount));
        }
        catch (Exception ex)
        {
            _logService.Write(
                "ui.track_selection.collect_failed",
                LogLevel.Error,
                LogStatus.Failed,
                "Выбор дорожек и вложений не собран",
                ex,
                SourceName,
                properties: LogProps.Create("ErrorCode", "TRACK_SELECTION_COLLECT_FAILED"));
        }
    }

    /// <summary>
    /// Подписаться на события PropertyChanged элементов очереди файлов.
    /// </summary>
    private void SubscribeToItems()
    {
        if (_files == null) return;

        foreach (var item in _files)
        {
            if (_subscribedItems.Add(item))
            {
                item.PropertyChanged += OnItemPropertyChanged;
            }
        }
    }

    /// <summary>
    /// Отписаться от событий PropertyChanged элементов очереди файлов.
    /// </summary>
    private void UnsubscribeFromItems()
    {
        foreach (var item in _subscribedItems)
        {
            item.PropertyChanged -= OnItemPropertyChanged;
        }
        _subscribedItems.Clear();
    }

    /// <summary>
    /// Обработчик добавления/удаления файлов на первой вкладке.
    /// </summary>
    private void OnFilesCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        _dispatcherQueue.TryEnqueue(() =>
        {
            _logService.Write(
                "ui.track_selection.files_synced",
                LogLevel.Debug,
                LogStatus.Changed,
                "Список файлов панели дорожек синхронизирован",
                source: SourceName,
                properties: LogProps.Create("Count", _files.Count));

            // Обновляем подписки на элементы
            UnsubscribeFromItems();
            SubscribeToItems();

            RebuildTree();
        });
    }

    /// <summary>
    /// Обработчик изменения свойств файлов (в частности, завершения фонового анализа структуры).
    /// </summary>
    private void OnItemPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(FileQueueItem.MediaInfo))
        {
            _dispatcherQueue.TryEnqueue(() =>
            {
                if (sender is FileQueueItem item)
                {
                    _logService.Write(
                        "ui.track_selection.analysis_completed",
                        LogLevel.Debug,
                        LogStatus.Changed,
                        $"Анализ файла '{item.FileName}' завершён, дерево дорожек перестраивается",
                        source: SourceName,
                        properties: LogProps
                            .Create("FileName", item.FileName)
                            .With("Count", 1));
                    RebuildTree();
                }
            });
        }
    }

    /// <summary>
    /// Асинхронно перестраивает дерево дорожек на основе текущего списка файлов.
    /// Гарантирует сохранение пользовательского выбора при асинхронных обновлениях.
    /// </summary>
    private void RebuildTree()
    {
        _rebuildTreeTimer.Stop();
        _rebuildTreeTimer.Start();
    }

    /// <summary>
    /// Отложенная перестройка дерева (не более одного запланированного прохода на интервал).
    /// </summary>
    private void RebuildTreeCore()
    {
        _dispatcherQueue.TryEnqueue(() =>
        {
            try
            {
                // 1. Восстанавливаем выбор из текущего активного скрипта для предотвращения утечки выбора между скриптами
                var (savedTracks, savedAttachments) = CaptureSavedSelection();

                // Принудительно очищаем выбор и дерево. Активные правила фильтров
                // сохраняем: переключение вкладок Файлы/Дорожки дёргает Loaded,
                // а сброс фильтров нужен только при смене контекста (см. Populate)
                // и пустой очереди (ветка ниже).
                TracksTreeView.SelectedNodes.Clear();
                TracksTreeView.RootNodes.Clear();
                FiltersBorder.Visibility = Visibility.Collapsed;

                if (_files == null || _files.Count == 0)
                {
                    // Очереди нет — фильтровать нечего, активные правила сбрасываем.
                    ShowEmptyQueueState();
                    return;
                }

                // Включаем отображение загрузки, если идет анализ
                bool isAnyAnalyzing = _files.Any(f => f.MediaInfo == null);
                EmptyStatePanel.Visibility = isAnyAnalyzing ? Visibility.Visible : Visibility.Collapsed;

                if (isAnyAnalyzing)
                {
                    ShowAnalysisInProgressState();
                    return;
                }

                TracksTreeView.Visibility = Visibility.Visible;
                var nodesToSelect = new List<TreeViewNode>();

                foreach (var fileItem in _files)
                {
                    TracksTreeView.RootNodes.Add(BuildFileNode(fileItem, savedTracks, savedAttachments, nodesToSelect));
                }

                // Выполняем автовыбор узлов по умолчанию
                _isUpdatingSelection = true;
                foreach (var node in nodesToSelect)
                {
                    TracksTreeView.SelectedNodes.Add(node);
                }
                _isUpdatingSelection = false;

                // Собираем динамические опции для фильтрации и строим UI фильтров
                ViewModel.CollectDynamicOptions();

                // Показываем панель фильтров
                FiltersBorder.Visibility = Visibility.Visible;

                // Устанавливаем активную вкладку по умолчанию
                if (FilterNavigationView.SelectedItem == null)
                {
                    FilterNavigationView.SelectedItem = VideoFilterTab;
                }
                else
                {
                    string? currentCategory = GetCurrentCategory();
                    if (currentCategory != null)
                    {
                        UpdateFiltersPanel(currentCategory);
                        UpdateButtonLabels(currentCategory);
                    }
                }

                UpdateSelectAllCheckBoxState();
                UpdateTabCounts();

                // Синхронизируем начальное или восстановленное состояние выбора с ActiveScript и моделью представления
                SyncActiveScriptSelectionAndNotify();

                _logService.Write(
                    "ui.track_selection.tree_rebuilt",
                    LogLevel.Debug,
                    LogStatus.Succeeded,
                    $"Дерево дорожек перестроено для файлов: {_files.Count}, дорожек выбрано: {nodesToSelect.Count}",
                    source: SourceName,
                    properties: LogProps
                        .Create("Count", _files.Count)
                        .With("Total", nodesToSelect.Count));
            }
            catch (Exception ex)
            {
                _logService.Write(
                    "ui.track_selection.tree_rebuild_failed",
                    LogLevel.Error,
                    LogStatus.Failed,
                    "Дерево дорожек не перестроено",
                    ex,
                    SourceName,
                    properties: LogProps.Create("ErrorCode", "TRACK_TREE_REBUILD_FAILED"));
            }
        });
    }

    /// <summary>
    /// Снимает текущий выбор дорожек и вложений активного скрипта.
    /// </summary>
    /// <returns>Сохранённые выборы дорожек и вложений по путям файлов.</returns>
    private (Dictionary<string, List<int>> Tracks, Dictionary<string, List<int>> Attachments) CaptureSavedSelection()
    {
        var savedTracks = new Dictionary<string, List<int>>();
        var savedAttachments = new Dictionary<string, List<int>>();

        if (ActiveScript != null)
        {
            foreach (var kvp in ActiveScript.SelectedTrackIds)
            {
                savedTracks[kvp.Key] = new List<int>(kvp.Value);
            }
            foreach (var kvp in ActiveScript.SelectedAttachmentIds)
            {
                savedAttachments[kvp.Key] = new List<int>(kvp.Value);
            }
        }

        return (savedTracks, savedAttachments);
    }

    /// <summary>
    /// Показывает пустое состояние дерева, когда очередь файлов пуста.
    /// </summary>
    private void ShowEmptyQueueState()
    {
        // Очереди нет — фильтровать нечего, активные правила сбрасываем.
        ViewModel.ClearAllRules();
        // Показываем пустое состояние
        EmptyStatePanel.Visibility = Visibility.Visible;
        TracksTreeView.Visibility = Visibility.Collapsed;

        // Отключаем кольцо прогресса и меняем текст
        if (EmptyStatePanel.Children.FirstOrDefault(c => c is ProgressRing) is ProgressRing ring)
        {
            ring.IsActive = false;
            ring.Visibility = Visibility.Collapsed;
        }
        if (EmptyStatePanel.Children.FirstOrDefault(c => c is TextBlock) is TextBlock textBlock)
        {
            textBlock.Text = "Очередь файлов пуста. Пожалуйста, добавьте медиафайлы на вкладке «Файлы».";
        }

        _logService.Write(
            "ui.track_selection.tree_cleared",
            LogLevel.Debug,
            LogStatus.Skipped,
            "Дерево дорожек очищено: очередь файлов пуста",
            source: SourceName,
            properties: LogProps.Create("Count", 0));
    }

    /// <summary>
    /// Показывает ожидание фонового анализа медиафайлов.
    /// </summary>
    private void ShowAnalysisInProgressState()
    {
        if (EmptyStatePanel.Children.FirstOrDefault(c => c is ProgressRing) is ProgressRing ring)
        {
            ring.IsActive = true;
            ring.Visibility = Visibility.Visible;
        }
        if (EmptyStatePanel.Children.FirstOrDefault(c => c is TextBlock) is TextBlock textBlock)
        {
            textBlock.Text = "Выполняется фоновый анализ технических свойств медиафайлов...";
        }
    }

    /// <summary>
    /// Строит корневой узел дерева для одного файла со всеми дорожками, шрифтами и восстановлением выбора.
    /// </summary>
    /// <param name="fileItem">Элемент очереди файлов.</param>
    /// <param name="savedTracks">Сохранённые выборы дорожек по путям файлов.</param>
    /// <param name="savedAttachments">Сохранённые выборы вложений по путям файлов.</param>
    /// <param name="nodesToSelect">Список узлов, которые нужно выбрать после перестройки.</param>
    /// <returns>Корневой узел файла.</returns>
    private TreeViewNode BuildFileNode(
        FileQueueItem fileItem,
        Dictionary<string, List<int>> savedTracks,
        Dictionary<string, List<int>> savedAttachments,
        List<TreeViewNode> nodesToSelect)
    {
        // 1. Создаем корневой узел для файла
        var fileNodeItem = new TrackNodeItem
        {
            Text = $"{fileItem.FileName} ({fileItem.FileSizeStr})",
            IconGlyph = "\uE7C3", // Иконка документа/видеоролика
            FilePath = fileItem.FilePath,
            IsFile = true
        };

        var fileNode = new TreeViewNode
        {
            Content = fileNodeItem,
            IsExpanded = true
        };

        var structure = fileItem.MediaInfo!;

        // Определяем, есть ли уже сохраненный выбор для ДАННОГО конкретного файла
        bool hasSavedForThisFile = savedTracks.ContainsKey(fileItem.FilePath) || savedAttachments.ContainsKey(fileItem.FilePath);

        bool isMp4Container = false;
        if (ActiveScript is MkvAssemblyScript assemblyScript)
        {
            string groupName = ViewModel.SettingsManager.GetSafeGroupName(assemblyScript.Name);
            string containerChoice = ViewModel.SettingsManager.GetSetting(groupName, "output_container", "MKV");
            isMp4Container = containerChoice.Equals("MP4", StringComparison.OrdinalIgnoreCase);
        }

        // 2. Видеодорожки
        var videoTracks = structure.GetVideoTracks();
        AddVideoTrackNodes(fileNode, fileItem, videoTracks, savedTracks, nodesToSelect);

        // 3. Аудиодорожки
        var audioTracks = structure.GetAudioTracks();
        AddAudioTrackNodes(fileNode, fileItem, audioTracks, isMp4Container, savedTracks, nodesToSelect);

        // 4. Дорожки субтитров
        var subtitleTracks = structure.GetSubtitleTracks();
        AddSubtitleTrackNodes(fileNode, fileItem, subtitleTracks, isMp4Container, savedTracks, nodesToSelect);

        // 5. Встроенные вложения (шрифты)
        var fonts = structure.GetFontAttachments();
        AddFontAttachmentNodes(fileNode, fileItem, fonts, isMp4Container, savedAttachments, nodesToSelect);

        if (videoTracks.Count == 0 && audioTracks.Count == 0 && subtitleTracks.Count == 0 && fonts.Count == 0)
        {
            var emptyNode = new TreeViewNode
            {
                Content = new TrackNodeItem
                {
                    Text = "Дорожки и шрифты не обнаружены",
                    IconGlyph = "\uE7BA", // Иконка предупреждения
                    FilePath = fileItem.FilePath
                }
            };
            fileNode.Children.Add(emptyNode);
        }

        return fileNode;
    }

    /// <summary>
    /// Добавляет в узел файла узлы видеодорожек и отмечает ранее выбранные.
    /// </summary>
    /// <param name="fileNode">Корневой узел файла.</param>
    /// <param name="fileItem">Элемент очереди файлов.</param>
    /// <param name="tracks">Видеодорожки файла.</param>
    /// <param name="savedTracks">Сохранённые выборы дорожек по путям файлов.</param>
    /// <param name="nodesToSelect">Список узлов, которые нужно выбрать после перестройки.</param>
    private static void AddVideoTrackNodes(
        TreeViewNode fileNode,
        FileQueueItem fileItem,
        IReadOnlyList<MediaTrack> tracks,
        Dictionary<string, List<int>> savedTracks,
        List<TreeViewNode> nodesToSelect)
    {
        foreach (var track in tracks)
        {
            var trackItem = new TrackNodeItem
            {
                Text = $"Видео #{track.TrackId} • {track.Codec.ToUpperInvariant()} • {track.Resolution}{(!string.IsNullOrEmpty(track.Name) ? $" • \"{track.Name}\"" : "")}",
                IconGlyph = "\uE714", // Иконка видеопленки
                FilePath = fileItem.FilePath,
                TrackId = track.TrackId,
                Track = track
            };
            var trackNode = new TreeViewNode { Content = trackItem };
            fileNode.Children.Add(trackNode);

            // Выбираем только если узел был выбран пользователем ранее
            if (savedTracks.TryGetValue(
                fileItem.FilePath,
                out var list) &&
                list.Contains(track.TrackId))
            {
                nodesToSelect.Add(trackNode);
            }
        }
    }

    /// <summary>
    /// Добавляет в узел файла узлы аудиодорожек, помечает неподдерживаемые в MP4 и отмечает ранее выбранные.
    /// </summary>
    /// <param name="fileNode">Корневой узел файла.</param>
    /// <param name="fileItem">Элемент очереди файлов.</param>
    /// <param name="tracks">Аудиодорожки файла.</param>
    /// <param name="isMp4Container">Признак выходного контейнера MP4.</param>
    /// <param name="savedTracks">Сохранённые выборы дорожек по путям файлов.</param>
    /// <param name="nodesToSelect">Список узлов, которые нужно выбрать после перестройки.</param>
    private static void AddAudioTrackNodes(
        TreeViewNode fileNode,
        FileQueueItem fileItem,
        IReadOnlyList<MediaTrack> tracks,
        bool isMp4Container,
        Dictionary<string, List<int>> savedTracks,
        List<TreeViewNode> nodesToSelect)
    {
        foreach (var track in tracks)
        {
            bool isMp4Unsupp = isMp4Container && (
                track.Codec.Equals("flac", StringComparison.OrdinalIgnoreCase) ||
                track.Codec.Equals("truehd", StringComparison.OrdinalIgnoreCase) ||
                track.Codec.Contains("dts", StringComparison.OrdinalIgnoreCase) ||
                track.Codec.Contains("dca", StringComparison.OrdinalIgnoreCase));
            string mp4Tag = isMp4Unsupp ? " • ⚠️ [Не поддерживается в MP4]" : "";

            string langStr = !string.IsNullOrEmpty(track.Language) && track.Language != "und" ? track.Language.ToUpperInvariant() : "UND";
            var trackItem = new TrackNodeItem
            {
                Text = $"Аудио #{track.TrackId} • {track.Codec.ToUpperInvariant()} • {langStr} • {track.Channels} ch{(!string.IsNullOrEmpty(track.Name) ? $" • \"{track.Name}\"" : "")}{mp4Tag}",
                IconGlyph = "\uE7F6", // Иконка динамика/аудио
                FilePath = fileItem.FilePath,
                TrackId = track.TrackId,
                Track = track
            };
            var trackNode = new TreeViewNode { Content = trackItem };
            fileNode.Children.Add(trackNode);

            if (!isMp4Unsupp && savedTracks.TryGetValue(
                fileItem.FilePath,
                out var list) &&
                list.Contains(track.TrackId))
            {
                nodesToSelect.Add(trackNode);
            }
        }
    }

    /// <summary>
    /// Добавляет в узел файла узлы дорожек субтитров, помечает неподдерживаемые в MP4 и отмечает ранее выбранные.
    /// </summary>
    /// <param name="fileNode">Корневой узел файла.</param>
    /// <param name="fileItem">Элемент очереди файлов.</param>
    /// <param name="tracks">Дорожки субтитров файла.</param>
    /// <param name="isMp4Container">Признак выходного контейнера MP4.</param>
    /// <param name="savedTracks">Сохранённые выборы дорожек по путям файлов.</param>
    /// <param name="nodesToSelect">Список узлов, которые нужно выбрать после перестройки.</param>
    private static void AddSubtitleTrackNodes(
        TreeViewNode fileNode,
        FileQueueItem fileItem,
        IReadOnlyList<MediaTrack> tracks,
        bool isMp4Container,
        Dictionary<string, List<int>> savedTracks,
        List<TreeViewNode> nodesToSelect)
    {
        foreach (var track in tracks)
        {
            bool isMp4Unsupp = isMp4Container && (
                track.Codec.Equals("ass", StringComparison.OrdinalIgnoreCase) ||
                track.Codec.Equals("ssa", StringComparison.OrdinalIgnoreCase));
            string mp4Tag = isMp4Unsupp ? " • ⚠️ [Не поддерживается в MP4]" : "";

            string langStr = !string.IsNullOrEmpty(track.Language) && track.Language != "und" ? track.Language.ToUpperInvariant() : "UND";
            var trackItem = new TrackNodeItem
            {
                Text = $"Субтитры #{track.TrackId} • {track.Codec.ToUpperInvariant()} • {langStr}{(!string.IsNullOrEmpty(track.Name) ? $" • \"{track.Name}\"" : "")}{mp4Tag}",
                IconGlyph = "\uE8D2", // Иконка субтитров/текста
                FilePath = fileItem.FilePath,
                TrackId = track.TrackId,
                Track = track
            };
            var trackNode = new TreeViewNode { Content = trackItem };
            fileNode.Children.Add(trackNode);

            if (!isMp4Unsupp && savedTracks.TryGetValue(
                fileItem.FilePath,
                out var list) &&
                list.Contains(track.TrackId))
            {
                nodesToSelect.Add(trackNode);
            }
        }
    }

    /// <summary>
    /// Добавляет в узел файла узлы встроенных шрифтов и отмечает ранее выбранные.
    /// </summary>
    /// <param name="fileNode">Корневой узел файла.</param>
    /// <param name="fileItem">Элемент очереди файлов.</param>
    /// <param name="fonts">Встроенные вложения файла.</param>
    /// <param name="isMp4Container">Признак выходного контейнера MP4.</param>
    /// <param name="savedAttachments">Сохранённые выборы вложений по путям файлов.</param>
    /// <param name="nodesToSelect">Список узлов, которые нужно выбрать после перестройки.</param>
    private static void AddFontAttachmentNodes(
        TreeViewNode fileNode,
        FileQueueItem fileItem,
        IReadOnlyList<MediaAttachment> fonts,
        bool isMp4Container,
        Dictionary<string, List<int>> savedAttachments,
        List<TreeViewNode> nodesToSelect)
    {
        foreach (var font in fonts)
        {
            string mp4Tag = isMp4Container ? " • ⚠️ [Не поддерживается в MP4]" : "";
            var trackItem = new TrackNodeItem
            {
                Text = $"Шрифт • {font.FileName} • {font.Size / 1024.0:F1} КБ{mp4Tag}",
                IconGlyph = "\uE723", // Иконка шрифта/символа A
                FilePath = fileItem.FilePath,
                AttachmentId = font.AttachmentId,
                IsFont = true,
                Attachment = font
            };
            var trackNode = new TreeViewNode { Content = trackItem };
            fileNode.Children.Add(trackNode);

            if (!isMp4Container && savedAttachments.TryGetValue(
                fileItem.FilePath,
                out var list) &&
                list.Contains(font.AttachmentId))
            {
                nodesToSelect.Add(trackNode);
            }
        }
    }



    /// <summary>
    /// Обновляет видимость кнопок фильтров и заполняет их Flyouts
    /// уникальными параметрами для выбранной категории.
    /// </summary>
    /// <param name="category">Текущая активная категория.</param>
    private void UpdateFiltersPanel(string category)
    {
        try
        {
            _logService.Write(
                "ui.track_filter.panel_updated",
                LogLevel.Debug,
                LogStatus.Changed,
                $"Панель фильтров дорожек обновлена для категории: {category}",
                source: SourceName,
                properties: LogProps.Create("Group", category));

            // Для аудио/видео настраиваем отображение специальной кнопки деталей
            // Текст кнопки идентификаторов един для всех категорий.
            IdFilterText.Text = "ID ▼";
            if (category == "video")
            {
                DetailFilterText.Text = "Разрешение ▼";
            }
            else if (category == "audio")
            {
                DetailFilterText.Text = "Каналы ▼";
            }
            else if (category == "attachments")
            {
                DetailFilterText.Text = "Расширение ▼";
                NameFilterText.Text = "Имя файла ▼";
            }
            else
            {
                NameFilterText.Text = "Название ▼";
            }

            // Наполняем группы фильтров
            if (category == "attachments")
            {
                LanguageFilterButton.Visibility = Visibility.Collapsed;
                CodecFilterButton.Visibility = Visibility.Collapsed;

                PopulateFilterGroup(
                    category,
                    "extension",
                    DetailFilterContainer,
                    DetailFilterButton);

                // Для вложений фильтр идентификаторов не строится и кнопка скрывается.
                // Для video/audio/subtitles группа «id» остаётся первой слева (ветка ниже).
                IdFilterButton.Visibility = Visibility.Collapsed;
                IdInfoBadge.Visibility = Visibility.Collapsed;
                _logService.Write(
                    "ui.track_filter.group_absent",
                    LogLevel.Debug,
                    LogStatus.Skipped,
                    "Фильтр идентификаторов для вложений скрыт, группа не строится",
                    source: SourceName,
                    properties: LogProps
                        .Create("Group", category)
                        .With("Key", "id"));

                PopulateFilterGroup(
                    category,
                    "name",
                    NameFilterContainer,
                    NameFilterButton);
            }
            else
            {
                PopulateFilterGroup(
                    category,
                    "language",
                    LanguageFilterContainer,
                    LanguageFilterButton);

                PopulateFilterGroup(
                    category,
                    "codec",
                    CodecFilterContainer,
                    CodecFilterButton);

                if (category == "subtitles")
                {
                    DetailFilterButton.Visibility = Visibility.Collapsed;
                }
                else
                {
                    string propKey = category == "video"
                        ? "resolution"
                        : "channels";

                    PopulateFilterGroup(
                        category,
                        propKey,
                        DetailFilterContainer,
                        DetailFilterButton);
                }

                PopulateFilterGroup(
                    category,
                    "id",
                    IdFilterContainer,
                    IdFilterButton);

                PopulateFilterGroup(
                    category,
                    "name",
                    NameFilterContainer,
                    NameFilterButton);
            }
        }
        catch (Exception ex)
        {
            _logService.Write(
                "ui.track_filter.panel_update_failed",
                LogLevel.Warning,
                LogStatus.Failed,
                "Панель фильтров дорожек не обновлена",
                ex,
                SourceName,
                properties: LogProps.Create("ErrorCode", "TRACK_FILTER_PANEL_FAILED"));
        }
    }

    /// <summary>
    /// Заполняет контейнер Flyout-а чекбоксами.
    /// Если уникальных параметров нет, кнопка-фильтр скрывается.
    /// </summary>
    /// <param name="category">Категория дорожек.</param>
    /// <param name="propKey">Идентификатор свойства.</param>
    /// <param name="container">Контейнер StackPanel внутри Flyout.</param>
    /// <param name="parentButton">Родительская кнопка фильтра.</param>
    private void PopulateFilterGroup(
        string category,
        string propKey,
        StackPanel container,
        Button parentButton)
    {
        container.Children.Clear();

        if (!ViewModel.DynamicOptions.TryGetValue(category, out var catDict) ||
            !catDict.TryGetValue(propKey, out var values) ||
            values.Count == 0)
        {
            parentButton.Visibility = Visibility.Collapsed;
            _logService.Write(
                "ui.track_filter.group_absent",
                LogLevel.Debug,
                LogStatus.Skipped,
                $"Свойства «{propKey}» для категории «{category}» отсутствуют, фильтр скрыт",
                source: SourceName,
                properties: LogProps
                    .Create("Group", category)
                    .With("Key", LogRedactor.CompactSafeToken(propKey)));
            return;
        }

        parentButton.Visibility = Visibility.Visible;
        // Идентификаторы сортируем численно, иначе строковая сортировка даст «10» раньше «2».
        List<string> sortedValues;
        if (propKey == "id")
        {
            sortedValues = values
                .OrderBy(v => int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out int n) ? n : int.MaxValue)
                .ThenBy(v => v, StringComparer.Ordinal)
                .ToList();
        }
        else
        {
            sortedValues = values.OrderBy(v => v).ToList();
        }

        foreach (var val in sortedValues)
        {
            var cb = new CheckBox
            {
                Content = val,
                Margin = new Thickness(4, 2, 4, 2),
                HorizontalAlignment = HorizontalAlignment.Left
            };

            // Восстанавливаем состояние выбора из активных правил
            if (ViewModel.ActiveRules.TryGetValue(category, out var activeCat) &&
                activeCat.TryGetValue(propKey, out var activeVals) &&
                activeVals.Contains(val))
            {
                cb.IsChecked = true;
            }

            cb.Checked += (s, e) =>
                OnRuleCheckboxChanged(category, propKey, val, true);
            cb.Unchecked += (s, e) =>
                OnRuleCheckboxChanged(category, propKey, val, false);

            container.Children.Add(cb);
        }

        _logService.Write(
            "ui.track_filter.group_filled",
            LogLevel.Debug,
            LogStatus.Succeeded,
            $"Группа фильтров «{category}» / «{propKey}» заполнена, значений: {sortedValues.Count}",
            source: SourceName,
            properties: LogProps
                .Create("Group", category)
                .With("Key", LogRedactor.CompactSafeToken(propKey))
                .With("Count", sortedValues.Count));
    }

    /// <summary>
    /// Обновляет текстовые метки кнопок, отображая выбранные правила.
    /// </summary>
    /// <param name="category">Текущая активная категория.</param>
    private void UpdateButtonLabels(string category)
    {
        try
        {
            if (!ViewModel.ActiveRules.TryGetValue(category, out var rules)) return;

            // 1. Фильтр по языку
            if (rules.TryGetValue("language", out var langRules) &&
                langRules.Count > 0)
            {
                // Фиксируем текст кнопки и отображаем количество выбранных языков в бейдже
                LanguageFilterText.Text = "Язык ▼";
                LanguageInfoBadge.Value = langRules.Count;
                LanguageInfoBadge.Visibility = Visibility.Visible;
                _logService.Write(
                    "ui.track_filter.badge_updated",
                    LogLevel.Debug,
                    LogStatus.Changed,
                    $"Бейдж языка обновлён, правил: {langRules.Count}",
                    source: SourceName,
                    properties: LogProps
                        .Create("Group", "language")
                        .With("Count", langRules.Count));
            }
            else
            {
                // Скрываем бейдж, так как правила фильтрации по языку не выбраны
                LanguageFilterText.Text = "Язык ▼";
                LanguageInfoBadge.Visibility = Visibility.Collapsed;
            }

            // 2. Фильтр по кодеку
            if (rules.TryGetValue("codec", out var codecRules) &&
                codecRules.Count > 0)
            {
                // Фиксируем текст кнопки и отображаем количество выбранных кодеков в бейдже
                CodecFilterText.Text = "Кодек ▼";
                CodecInfoBadge.Value = codecRules.Count;
                CodecInfoBadge.Visibility = Visibility.Visible;
                _logService.Write(
                    "ui.track_filter.badge_updated",
                    LogLevel.Debug,
                    LogStatus.Changed,
                    $"Бейдж кодека обновлён, правил: {codecRules.Count}",
                    source: SourceName,
                    properties: LogProps
                        .Create("Group", "codec")
                        .With("Count", codecRules.Count));
            }
            else
            {
                // Скрываем бейдж, так как правила фильтрации по кодекам не выбраны
                CodecFilterText.Text = "Кодек ▼";
                CodecInfoBadge.Visibility = Visibility.Collapsed;
            }

            // 3. Детали (Разрешение, Каналы или Расширение)
            string detailLabelBase = category switch
            {
                "video" => "Разрешение",
                "audio" => "Каналы",
                "attachments" => "Расширение",
                _ => "Детали"
            };

            string detailPropKey = category switch
            {
                "video" => "resolution",
                "audio" => "channels",
                "attachments" => "extension",
                _ => "detail"
            };

            if (rules.TryGetValue(detailPropKey, out var detailRules) &&
                detailRules.Count > 0)
            {
                // Устанавливаем базовое название параметра и отображаем количество выбранных деталей в бейдже
                DetailFilterText.Text = $"{detailLabelBase} ▼";
                DetailInfoBadge.Value = detailRules.Count;
                DetailInfoBadge.Visibility = Visibility.Visible;
                _logService.Write(
                    "ui.track_filter.badge_updated",
                    LogLevel.Debug,
                    LogStatus.Changed,
                    $"Бейдж деталей обновлён, правил: {detailRules.Count}",
                    source: SourceName,
                    properties: LogProps
                        .Create("Group", "details")
                        .With("Count", detailRules.Count));
            }
            else
            {
                // Скрываем бейдж, так как правила фильтрации деталей не выбраны
                DetailFilterText.Text = $"{detailLabelBase} ▼";
                DetailInfoBadge.Visibility = Visibility.Collapsed;
            }

            // 4. Название (Имя файла)
            string nameLabelBase = category == "attachments"
                ? "Имя файла"
                : "Название";

            if (rules.TryGetValue("name", out var nameRules) &&
                nameRules.Count > 0)
            {
                // Устанавливаем базовое название и отображаем количество выбранных названий в бейдже
                NameFilterText.Text = $"{nameLabelBase} ▼";
                NameInfoBadge.Value = nameRules.Count;
                NameInfoBadge.Visibility = Visibility.Visible;
                _logService.Write(
                    "ui.track_filter.badge_updated",
                    LogLevel.Debug,
                    LogStatus.Changed,
                    $"Бейдж названия дорожки обновлён, правил: {nameRules.Count}",
                    source: SourceName,
                    properties: LogProps
                        .Create("Group", "name")
                        .With("Count", nameRules.Count));
            }
            else
            {
                // Скрываем бейдж, так как правила фильтрации названий не выбраны
                NameFilterText.Text = $"{nameLabelBase} ▼";
                NameInfoBadge.Visibility = Visibility.Collapsed;
            }

            // 5. Идентификатор дорожки или вложения
            if (rules.TryGetValue("id", out var idRules) &&
                idRules.Count > 0)
            {
                // Фиксируем текст кнопки и отображаем количество выбранных идентификаторов в бейдже
                IdFilterText.Text = "ID ▼";
                IdInfoBadge.Value = idRules.Count;
                IdInfoBadge.Visibility = Visibility.Visible;
                _logService.Write(
                    "ui.track_filter.badge_updated",
                    LogLevel.Debug,
                    LogStatus.Changed,
                    $"Бейдж идентификаторов обновлён, правил: {idRules.Count}",
                    source: SourceName,
                    properties: LogProps
                        .Create("Group", "id")
                        .With("Count", idRules.Count));
            }
            else
            {
                // Скрываем бейдж, так как правила фильтрации по идентификаторам не выбраны
                IdFilterText.Text = "ID ▼";
                IdInfoBadge.Visibility = Visibility.Collapsed;
            }

            _logService.Write(
                "ui.track_filter.labels_updated",
                LogLevel.Debug,
                LogStatus.Changed,
                $"Метки кнопок и бейджи фильтров обновлены для категории: {category}",
                source: SourceName,
                properties: LogProps.Create("Group", category));
        }
        catch (Exception ex)
        {
            _logService.Write(
                "ui.track_filter.labels_update_failed",
                LogLevel.Warning,
                LogStatus.Failed,
                "Метки кнопок и бейджи фильтров не обновлены",
                ex,
                SourceName,
                properties: LogProps.Create("ErrorCode", "TRACK_FILTER_LABELS_FAILED"));
        }
    }

    /// <summary>
    /// Обработчик клика по чекбоксу конкретного правила фильтрации.
    /// </summary>
    private void OnRuleCheckboxChanged(
        string category,
        string propKey,
        string value,
        bool isChecked)
    {
        if (_isResettingFilters) return;

        try
        {
            if (ViewModel.ActiveRules.TryGetValue(category, out var catDict) &&
                catDict.TryGetValue(propKey, out var activeVals))
            {
                if (isChecked)
                {
                    activeVals.Add(value);
                }
                else
                {
                    activeVals.Remove(value);
                }
            }

            _logService.Write(
                "ui.track_filter.rule_changed",
                LogLevel.Debug,
                LogStatus.Changed,
                $"Правило фильтрации «{category}» / «{propKey}» изменено: {value} -> {isChecked}",
                source: SourceName,
                properties: LogProps
                    .Create("Group", category)
                    .With("Key", LogRedactor.CompactSafeToken(propKey))
                    .With("Changed", isChecked));

            // Сбрасываем чекбокс "Выбрать все" для текущей категории
            _isUpdatingSelectAll = true;
            SelectAllCheckBox.IsChecked = false;
            _isUpdatingSelectAll = false;

            ApplyRules(category);
            UpdateButtonLabels(category);
        }
        catch (Exception ex)
        {
            _logService.Write(
                "ui.track_filter.rule_change_failed",
                LogLevel.Warning,
                LogStatus.Failed,
                "Изменение правила фильтрации не применено",
                ex,
                SourceName,
                properties: LogProps.Create("ErrorCode", "TRACK_FILTER_RULE_FAILED"));
        }
    }

    /// <summary>
    /// Снимает выделение со всех чекбоксов во всплывающих меню (Flyouts).
    /// </summary>
    /// <param name="category">Категория дорожек.</param>
    private void ResetCategoryFilterCheckboxes(string category)
    {
        _isResettingFilters = true;
        try
        {
            _logService.Write(
                "ui.track_filter.rules_reset",
                LogLevel.Debug,
                LogStatus.Changed,
                $"Фильтры дорожек сброшены для категории: {category}",
                source: SourceName,
                properties: LogProps.Create("Group", category));

            var containers = new List<StackPanel>
            {
                LanguageFilterContainer,
                CodecFilterContainer,
                DetailFilterContainer,
                IdFilterContainer,
                NameFilterContainer
            };

            foreach (var container in containers)
            {
                if (container == null) continue;

                foreach (var cb in container.Children.OfType<CheckBox>())
                {
                    cb.IsChecked = false;
                }
            }
        }
        catch (Exception ex)
        {
            _logService.Write(
                "ui.track_filter.reset_failed",
                LogLevel.Warning,
                LogStatus.Failed,
                "Фильтры дорожек не сброшены",
                ex,
                SourceName,
                properties: LogProps.Create("ErrorCode", "TRACK_FILTER_RESET_FAILED"));
        }
        finally
        {
            _isResettingFilters = false;
        }
    }

    /// <summary>
    /// Применяет все активные правила фильтрации для выбранной категории к дереву дорожек.
    /// </summary>
    private void ApplyRules(string? targetCategory = null)
    {
        try
        {
            _logService.Write(
            "ui.track_filter.applied",
            LogLevel.Debug,
            LogStatus.Succeeded,
            $"Правила фильтрации применены для категории: {targetCategory ?? "все"}",
            source: SourceName,
            properties: LogProps.Create("Group", targetCategory ?? "all"));

            // Копируем текущий набор выбранных узлов
            var selectedNodes = new HashSet<TreeViewNode>(TracksTreeView.SelectedNodes);

            foreach (var fileNode in TracksTreeView.RootNodes)
            {
                foreach (var trackNode in fileNode.Children)
                {
                    if (trackNode.Content is not TrackNodeItem item || item.IsFile)
                    {
                        continue;
                    }

                    string category = string.Empty;
                    if (item.IsFont)
                    {
                        category = "attachments";
                    }
                    else if (item.Track != null)
                    {
                        category = item.Track.TrackType.ToLowerInvariant();
                    }

                    // Обновляем только указанную категорию, если задано
                    if (targetCategory != null && category != targetCategory)
                    {
                        continue;
                    }

                    bool matches = ViewModel.MatchesFilterRules(item);

                    if (matches)
                    {
                        selectedNodes.Add(trackNode);
                    }
                    else
                    {
                        selectedNodes.Remove(trackNode);
                    }
                }
            }

            // Корректируем состояние родительских узлов в selectedNodes перед записью в дерево
            foreach (var fileNode in TracksTreeView.RootNodes)
            {
                int totalChildren = fileNode.Children.Count;
                int selectedChildren = fileNode.Children.Count(
                    c => selectedNodes.Contains(c));

                if (totalChildren > 0)
                {
                    if (selectedChildren == totalChildren)
                    {
                        selectedNodes.Add(fileNode);
                    }
                    else
                    {
                        selectedNodes.Remove(fileNode);
                    }
                }
            }

            _isUpdatingSelection = true;
            TracksTreeView.SelectedNodes.Clear();
            foreach (var node in selectedNodes)
            {
                TracksTreeView.SelectedNodes.Add(node);
            }
            _isUpdatingSelection = false;

            // Явно сохраняем измененное состояние выбора в ActiveScript и рассылаем сообщение
            SyncActiveScriptSelectionAndNotify();

            UpdateSelectAllCheckBoxState();
            UpdateTabCounts();
        }
        catch (Exception ex)
        {
            _logService.Write(
                "ui.track_filter.apply_failed",
                LogLevel.Warning,
                LogStatus.Failed,
                "Правила фильтрации не применены к дереву дорожек",
                ex,
                SourceName,
                properties: LogProps.Create("ErrorCode", "TRACK_FILTER_APPLY_FAILED"));
        }
    }



    /// <summary>
    /// Возвращает текстовый идентификатор текущей активной вкладки категорий.
    /// </summary>
    private string? GetCurrentCategory()
    {
        if (FilterNavigationView.SelectedItem is NavigationViewItem selectedItem &&
            selectedItem.Tag is string tag)
        {
            return tag;
        }
        return null;
    }

    /// <summary>
    /// Обновляет состояние чекбокса "Выбрать все" на основе текущего выделения.
    /// </summary>
    private void UpdateSelectAllCheckBoxState()
    {
        try
        {
            string? currentCategory = GetCurrentCategory();
            if (currentCategory == null) return;

            int total = 0;
            int selected = 0;

            var selectedNodes = TracksTreeView.SelectedNodes;

            foreach (var fileNode in TracksTreeView.RootNodes)
            {
                foreach (var trackNode in fileNode.Children)
                {
                    if (trackNode.Content is TrackNodeItem item && !item.IsFile)
                    {
                        string category = string.Empty;
                        if (item.IsFont)
                        {
                            category = "attachments";
                        }
                        else if (item.Track != null)
                        {
                            category = item.Track.TrackType.ToLowerInvariant();
                        }

                        if (category == currentCategory)
                        {
                            total++;
                            if (selectedNodes.Contains(trackNode))
                            {
                                selected++;
                            }
                        }
                    }
                }
            }

            _isUpdatingSelectAll = true;
            if (total > 0 && selected == total)
            {
                SelectAllCheckBox.IsChecked = true;
            }
            else if (selected > 0 && selected < total)
            {
                SelectAllCheckBox.IsChecked = null; // Частично выбран
            }
            else
            {
                SelectAllCheckBox.IsChecked = false;
            }
            _isUpdatingSelectAll = false;
        }
        catch (Exception ex)
        {
            _logService.Write(
                "ui.track_filter.select_all_state_failed",
                LogLevel.Warning,
                LogStatus.Failed,
                "Состояние кнопки «Выбрать все» не обновлено",
                ex,
                SourceName,
                properties: LogProps.Create("ErrorCode", "TRACK_SELECT_ALL_STATE_FAILED"));
        }
    }

    /// <summary>
    /// Обновляет текстовые названия вкладок с отображением количества выделенных элементов.
    /// </summary>
    private void UpdateTabCounts()
    {
        try
        {
            int videoCount = 0;
            int audioCount = 0;
            int subtitleCount = 0;
            int attachmentCount = 0;

            var selectedNodes = TracksTreeView.SelectedNodes;

            foreach (var fileNode in TracksTreeView.RootNodes)
            {
                foreach (var trackNode in fileNode.Children)
                {
                    if (selectedNodes.Contains(trackNode) && trackNode.Content is TrackNodeItem item && !item.IsFile)
                    {
                        if (item.IsFont)
                        {
                            attachmentCount++;
                        }
                        else if (item.Track != null)
                        {
                            string category = item.Track.TrackType.ToLowerInvariant();
                            if (category == "video") videoCount++;
                            else if (category == "audio") audioCount++;
                            else if (category == "subtitles") subtitleCount++;
                        }
                    }
                }
            }

            // Обновление бейджей для NavigationViewItem
            VideoInfoBadge.Value = videoCount;
            VideoInfoBadge.Visibility = videoCount > 0
                ? Visibility.Visible
                : Visibility.Collapsed;

            AudioInfoBadge.Value = audioCount;
            AudioInfoBadge.Visibility = audioCount > 0
                ? Visibility.Visible
                : Visibility.Collapsed;

            SubtitleInfoBadge.Value = subtitleCount;
            SubtitleInfoBadge.Visibility = subtitleCount > 0
                ? Visibility.Visible
                : Visibility.Collapsed;

            AttachmentInfoBadge.Value = attachmentCount;
            AttachmentInfoBadge.Visibility = attachmentCount > 0
                ? Visibility.Visible
                : Visibility.Collapsed;
        }
        catch (Exception ex)
        {
            _logService.Write(
                "ui.track_filter.counters_failed",
                LogLevel.Warning,
                LogStatus.Failed,
                "Счётчики вкладок фильтрации не обновлены",
                ex,
                SourceName,
                properties: LogProps.Create("ErrorCode", "TRACK_FILTER_COUNTERS_FAILED"));
        }
    }

    /// <summary>
    /// Обработчик переключения вкладок фильтрации.
    /// </summary>
    private void FilterNavigationView_SelectionChanged(
        NavigationView sender,
        NavigationViewSelectionChangedEventArgs args)
    {
        try
        {
            if (args.SelectedItemContainer is NavigationViewItem selectedItem &&
                selectedItem.Tag is string tag)
            {
                _logService.Write(
                    "ui.track_filter.tab_changed",
                    LogLevel.Debug,
                    LogStatus.Changed,
                    $"Вкладка фильтра дорожек переключена на: {tag}",
                    source: SourceName,
                    properties: LogProps.Create("Group", tag));

                UpdateFiltersPanel(tag);
                UpdateButtonLabels(tag);
                UpdateSelectAllCheckBoxState();
            }
        }
        catch (Exception ex)
        {
            _logService.Write(
                "ui.track_filter.tab_change_failed",
                LogLevel.Warning,
                LogStatus.Failed,
                "Вкладка фильтра дорожек не переключена",
                ex,
                SourceName,
                properties: LogProps.Create("ErrorCode", "TRACK_FILTER_TAB_FAILED"));
        }
    }

    /// <summary>
    /// Обработчик изменения выбора в дереве TreeView (для синхронизации чекбокса "Выбрать все" и счетчиков).
    /// </summary>
    private void TracksTreeView_SelectionChanged(TreeView sender, TreeViewSelectionChangedEventArgs args)
    {
        if (_isUpdatingSelection || _isUnloaded || !IsLoaded) return;

        _isUpdatingSelection = true;
        try
        {
            // Каскадное выделение детей при выборе родителя
            foreach (var node in args.AddedItems.Cast<TreeViewNode>())
            {
                if (node.Content is TrackNodeItem item && item.IsFile)
                {
                    foreach (var child in node.Children)
                    {
                        if (!sender.SelectedNodes.Contains(child))
                        {
                            sender.SelectedNodes.Add(child);
                        }
                    }
                }
            }

            // Каскадное снятие выделения при снятии с родителя
            foreach (var node in args.RemovedItems.Cast<TreeViewNode>())
            {
                if (node.Content is TrackNodeItem item && item.IsFile)
                {
                    int totalChildren = node.Children.Count;
                    int selectedChildren = node.Children.Count(
                        c => sender.SelectedNodes.Contains(c));

                    // Снимаем выбор с детей только если родитель был снят
                    // вручную (т.е. на момент снятия все его дети выделены)
                    if (selectedChildren == totalChildren)
                    {
                        foreach (var child in node.Children)
                        {
                            if (sender.SelectedNodes.Contains(child))
                            {
                                sender.SelectedNodes.Remove(child);
                            }
                        }
                    }
                }
            }

            // Корректировка выбора родителя на основе детей
            foreach (var fileNode in sender.RootNodes)
            {
                int totalChildren = fileNode.Children.Count;
                int selectedChildren = fileNode.Children.Count(c => sender.SelectedNodes.Contains(c));

                if (totalChildren > 0)
                {
                    if (selectedChildren == totalChildren)
                    {
                        if (!sender.SelectedNodes.Contains(fileNode))
                        {
                            sender.SelectedNodes.Add(fileNode);
                        }
                    }
                    else
                    {
                        if (sender.SelectedNodes.Contains(fileNode))
                        {
                            sender.SelectedNodes.Remove(fileNode);
                        }
                    }
                }
            }

            UpdateSelectAllCheckBoxState();
            UpdateTabCounts();

            SyncActiveScriptSelectionAndNotify();
        }
        catch (Exception ex)
        {
            _logService.Write(
                "ui.track_selection.selection_sync_failed",
                LogLevel.Warning,
                LogStatus.Failed,
                "Изменение выделения в дереве дорожек не синхронизировано",
                ex,
                SourceName,
                properties: LogProps.Create("ErrorCode", "TRACK_SELECTION_SYNC_FAILED"));
        }
        finally
        {
            _isUpdatingSelection = false;
        }
    }

    /// <summary>
    /// Синхронизирует текущее выделение дерева дорожек с ActiveScript и рассылает сообщение об изменении выбора.
    /// </summary>
    private void SyncActiveScriptSelectionAndNotify()
    {
        try
        {
            if (ActiveScript != null)
            {
                _logService.Write(
                "ui.track_selection.sync_started",
                LogLevel.Debug,
                LogStatus.Running,
                "Выбор дорожек из интерфейса синхронизируется с моделью скрипта",
                source: SourceName);
                GetSelectedTracksAndAttachments(
                    out var currentTracks,
                    out var currentAttachments);

                ActiveScript.SelectedTrackIds.Clear();
                foreach (var kvp in currentTracks)
                {
                    ActiveScript.SelectedTrackIds[kvp.Key] = kvp.Value;
                }

                ActiveScript.SelectedAttachmentIds.Clear();
                foreach (var kvp in currentAttachments)
                {
                    ActiveScript.SelectedAttachmentIds[kvp.Key] = kvp.Value;
                }

                _logService.Write(
                    "ui.track_selection.sync_completed",
                    LogLevel.Debug,
                    LogStatus.Succeeded,
                    $"Выбор дорожек синхронизирован с моделью скрипта: дорожек {currentTracks.Values.Sum(v => v.Count)}, вложений {currentAttachments.Values.Sum(v => v.Count)}",
                    source: SourceName,
                    properties: LogProps
                        .Create("Count", currentTracks.Values.Sum(v => v.Count))
                        .With("Total", currentAttachments.Values.Sum(v => v.Count)));

                CommunityToolkit.Mvvm.Messaging.WeakReferenceMessenger.Default.Send(
                    new KTools_App.ViewModels.Messages.TrackSelectedMessage(currentTracks, currentAttachments));
            }
        }
        catch (Exception ex)
        {
            _logService.Write(
                "ui.track_selection.broadcast_failed",
                LogLevel.Warning,
                LogStatus.Failed,
                "Выбор дорожек не передан в модель скрипта",
                ex,
                SourceName,
                properties: LogProps.Create("ErrorCode", "TRACK_SELECTION_BROADCAST_FAILED"));
        }
    }

    /// <summary>
    /// Обработчик клика по чекбоксу "Выбрать все".
    /// </summary>
    private void SelectAllCheckBox_Click(object sender, RoutedEventArgs e)
    {
        if (_isUpdatingSelectAll) return;

        try
        {
            string? currentCategory = GetCurrentCategory();
            if (currentCategory == null) return;

            bool isChecked = SelectAllCheckBox.IsChecked == true;
            _logService.Write(
                "ui.track_selection.select_all_toggled",
                LogLevel.Debug,
                LogStatus.Changed,
                $"Кнопка «Выбрать все» для категории «{currentCategory}»: {isChecked}",
                source: SourceName,
                properties: LogProps
                    .Create("Group", currentCategory)
                    .With("Changed", isChecked));

            ViewModel.ClearRules(currentCategory);

            ResetCategoryFilterCheckboxes(currentCategory);

            var selectedNodes = new HashSet<TreeViewNode>(TracksTreeView.SelectedNodes);

            foreach (var fileNode in TracksTreeView.RootNodes)
            {
                foreach (var trackNode in fileNode.Children)
                {
                    if (trackNode.Content is TrackNodeItem item && !item.IsFile)
                    {
                        string category = string.Empty;
                        if (item.IsFont)
                        {
                            category = "attachments";
                        }
                        else if (item.Track != null)
                        {
                            category = item.Track.TrackType.ToLowerInvariant();
                        }

                        if (category == currentCategory)
                        {
                            if (isChecked)
                            {
                                selectedNodes.Add(trackNode);
                            }
                            else
                            {
                                selectedNodes.Remove(trackNode);
                            }
                        }
                    }
                }
            }

            // Корректируем состояние родительских узлов в selectedNodes перед записью в дерево
            foreach (var fileNode in TracksTreeView.RootNodes)
            {
                int totalChildren = fileNode.Children.Count;
                int selectedChildren = fileNode.Children.Count(
                    c => selectedNodes.Contains(c));

                if (totalChildren > 0)
                {
                    if (selectedChildren == totalChildren)
                    {
                        selectedNodes.Add(fileNode);
                    }
                    else
                    {
                        selectedNodes.Remove(fileNode);
                    }
                }
            }

            _isUpdatingSelection = true;
            TracksTreeView.SelectedNodes.Clear();
            foreach (var node in selectedNodes)
            {
                TracksTreeView.SelectedNodes.Add(node);
            }
            _isUpdatingSelection = false;

            SyncActiveScriptSelectionAndNotify();

            UpdateButtonLabels(currentCategory);
            UpdateSelectAllCheckBoxState();
            UpdateTabCounts();
        }
        catch (Exception ex)
        {
            _logService.Write(
                "ui.track_selection.select_all_failed",
                LogLevel.Warning,
                LogStatus.Failed,
                "Операция «Выбрать все» не выполнена",
                ex,
                SourceName,
                properties: LogProps.Create("ErrorCode", "TRACK_SELECT_ALL_FAILED"));
        }
    }

    /// <summary>
    /// Обработчик изменения размера панели кнопок-фильтров.
    /// </summary>
    private void FilterButtonsStackPanel_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        CheckForFilterOverflow();
    }

    /// <summary>
    /// Обработчик изменения размера скроллера кнопок-фильтров.
    /// </summary>
    private void FilterScrollViewer_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        CheckForFilterOverflow();
    }

    /// <summary>
    /// Проверяет наличие переполнения панели фильтров и при необходимости показывает подсказку.
    /// Подсказка показывается максимум один раз: факт показа сохраняется в настройках
    /// и переживает пересоздание элемента управления и перезапуск приложения (ишью #77).
    /// </summary>
    private void CheckForFilterOverflow()
    {
        try
        {
            if (_hasShownScrollTip) return;

            // Персистентный флаг: подсказка уже показывалась в прошлых запусках.
            if (_scrollTipTracker.HasBeenShown())
            {
                _hasShownScrollTip = true;
                return;
            }

            // Если панель видима и ширина кнопок превышает видимую ширину скроллера
            if (FiltersBorder.Visibility == Visibility.Visible &&
                FilterButtonsStackPanel.ActualWidth > FilterScrollViewer.ActualWidth &&
                FilterScrollViewer.ActualWidth > 0)
            {
                // Флаг выставляется до показа, чтобы повторные события изменения
                // размера не открывали подсказку дважды в текущем сеансе.
                _hasShownScrollTip = true;
                _scrollTipTracker.MarkAsShown();
                FilterScrollTeachingTip.IsOpen = true;
                _logService.Write(
                    "ui.track_filter.scroll_hint_shown",
                    LogLevel.Debug,
                    LogStatus.Succeeded,
                    "Показана подсказка о горизонтальной прокрутке панели фильтров",
                    source: SourceName);
            }
        }
        catch (Exception ex)
        {
            _logService.Write(
                "ui.track_filter.scroll_hint_failed",
                LogLevel.Debug,
                LogStatus.Failed,
                "Проверка переполнения панели фильтров не выполнена",
                ex,
                SourceName,
                properties: LogProps.Create("ErrorCode", "TRACK_FILTER_OVERFLOW_CHECK_FAILED"));
        }
    }

    /// <summary>
    /// Освобождает ресурсы при выгрузке элемента управления из дерева.
    /// </summary>
    private void TrackSelectionControl_Unloaded(
        object sender,
        RoutedEventArgs e)
    {
        _isUnloaded = true;
        _logService.Write(
            "ui.track_selection.unloaded",
            LogLevel.Debug,
            LogStatus.Succeeded,
            "Панель выбора дорожек выгружена, подписки освобождены",
            source: SourceName);

        // Отложенное перестроение не должно срабатывать на отсоединенном элементе:
        // актуальное состояние будет построено заново при следующей загрузке.
        _rebuildTreeTimer.Stop();

        if (_files != null)
        {
            _files.CollectionChanged -= OnFilesCollectionChanged;
        }
        UnsubscribeFromItems();
    }
}
