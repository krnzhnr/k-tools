// -*- coding: utf-8 -*-
using System.ComponentModel;

using KTools_App.Core;
using KTools_App.Diagnostics;
using KTools_App.Scripts;
using KTools_App.Services.Contracts;
using KTools_App.UI.Controls;
using KTools_App.ViewModels;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Navigation;

namespace KTools_App.UI.Pages;

/// <summary>
/// Класс логики (Code-Behind) универсальной рабочей панели для выполнения скриптов медиаобработки.
/// Управляет динамическим переключением вкладок (Файлы, Дорожки, Настройки),
/// считывает параметры из UI-компонентов и передает их во ViewModel.
/// </summary>
public sealed partial class WorkPanel : Page
{
    private const string SourceName = nameof(WorkPanel);

    private ISettingsManager _settingsManager = null!;
    private ILogService _logService = null!;
    private UiPageContext? _uiContext;
    private bool _dependenciesInitialized;

    private AbstractScript? _script;
    private bool _isScriptInitialized;

    // Контейнеры контента для горизонтального NavigationView
    private Grid _filesContainer = null!;
    private TrackSelectionControl _tracksControl = null!;
    private StreamReplaceControl? _streamReplaceControl;
    private AudioTransplantControl? _audioTransplantControl;
    private ScriptSettingsControl _settingsControl = null!;

    // Динамический элемент навигации для вкладки "Дорожки"
    private NavigationViewItem? _tracksPageItem;

    // Ссылки на элементы управления для совместимости
    private FileListControl FileList = null!;
    private Expander LogExpander = null!;
    private TextBox LogTextBox = null!;
    private ScriptSettingsControl ScriptSettings = null!;
    private bool _isLandscape;
    private bool _layoutDeferred;

    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _logSyncTimer;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _rightPanelWidthTimer;
    private ScrollViewer? _logScrollViewer;
    private bool _isApplyingLayout;
    private Storyboard? _scriptSwitchStoryboard;
    private DoubleAnimation? _scriptSwitchFade;
    private DoubleAnimation? _scriptSwitchSlide;
    private double _pendingRightPanelWidth;
    private bool _rightPanelWidthDirty;

    private WorkPanelViewModel? _viewModel;

    /// <summary>
    /// Предоставляет доступ к модели представления рабочей панели.
    /// </summary>
    public WorkPanelViewModel ViewModel
    {
        get => _viewModel!;
        private set => _viewModel = value;
    }

    /// <summary>
    /// Признак того, что зависимости и модель представления уже применены
    /// (до <see cref="OnNavigatedTo"/> страница создана, но ещё не готова).
    /// </summary>
    internal bool HasViewModel => _viewModel is not null;

    /// <summary>
    /// Смоук-проба (tools/smoke.py): готов ли список файлов панели к добавлению.
    /// </summary>
    internal bool IsFileListReadyForSelfTest => FileList is not null;

    /// <summary>
    /// Смоук-проба: добавляет файлы тем же путём, что и дроп, — через FileListControl.AddFiles.
    /// </summary>
    /// <param name="paths">Пути добавляемых файлов.</param>
    /// <returns>Признак того, что список файлов уже создан и принял пути.</returns>
    internal bool TryAddFilesForSelfTest(IReadOnlyList<string> paths)
    {
        if (FileList is null)
        {
            return false;
        }

        FileList.AddFiles(paths);
        return true;
    }

    /// <summary>
    /// Смоук-проба (tools/smoke.py, шаг settings-roundtrip): доступ к контролу настроек
    /// для проверки живого пути изменения значений и восстановления снапшота.
    /// </summary>
    internal ScriptSettingsControl SettingsControlForSelfTest => _settingsControl;

    /// <summary>
    /// Смоук-проба (tools/smoke.py, шаг output-dir-persist): поле ввода выходной
    /// директории. Прогон печатает в него тем же путём, что и пользователь, —
    /// через текстовое поле, а не свойство модели.
    /// </summary>
    internal TextBox? OutputPathBoxForSelfTest => OutputPathTextBox;

    /// <summary>
    /// Смоук-проба: очищает очередь тем же путём, что и кнопка очистки списка, —
    /// через FileListControl.Clear.
    /// </summary>
    internal void ClearFilesForSelfTest()
    {
        if (FileList is null)
        {
            return;
        }

        FileList.Clear();
    }

    /// <summary>
    /// Перф-проба (tools/perf/Measure-Ui.py, шаг queue.add200): число элементов,
    /// реально привязанных к списку файлов (ItemsSource живого ListView панели).
    /// </summary>
    internal int FileListItemsCountForSelfTest
        => FileList is null ? 0 : FileList.ItemsSourceCountForSelfTest;

    /// <summary>
    /// Смоук-проба (tools/smoke.py, шаг workpanel-controls): единая кнопка действия
    /// «Выполнить/Остановить» для нажатия штатным путём автоматизации.
    /// </summary>
    internal Button ActionButtonForSelfTest => ActionButton;

    /// <summary>
    /// Смоук-проба (шаг workpanel-controls): текстовый блок статуса в нижней панели.
    /// </summary>
    internal TextBlock StatusTextBlockForSelfTest => StatusTextBlock;

    /// <summary>
    /// Смоук-проба (шаг workpanel-controls): баннер недостающих зависимостей.
    /// </summary>
    internal InfoBar DependencyWarningBarForSelfTest => DependencyWarningBar;

    /// <summary>
    /// Смоук-проба (шаг workpanel-controls): кнопка «Установить» в баннере зависимостей.
    /// </summary>
    internal Button? InstallDependenciesButtonForSelfTest => DependencyWarningBar.ActionButton as Button;

    /// <summary>
    /// Смоук-проба (шаг workpanel-controls): вызывает обработчик кнопки «Установить»,
    /// когда баннер скрыт (все зависимости установлены и кнопка пользователю не видна).
    /// </summary>
    internal void InvokeInstallDependenciesForSelfTest()
        => InstallDependencies_Click(this, new RoutedEventArgs());

    /// <summary>
    /// Смоук-проба (шаг workpanel-controls): кнопка предпросмотра субтитров.
    /// </summary>
    internal Button PreviewButtonForSelfTest => PreviewButton;

    /// <summary>
    /// Смоук-проба (шаг workpanel-controls): вызывает обработчик кнопки предпросмотра
    /// (для скрипта не-субтитров обязан сработать ранний выход по типу скрипта).
    /// </summary>
    internal void InvokePreviewButtonForSelfTest()
        => PreviewButton_Click(PreviewButton, new RoutedEventArgs());

    /// <summary>
    /// Смоук-проба (шаг workpanel-controls): фрейм контента левой области вкладок.
    /// </summary>
    internal Frame ContentFrameForSelfTest => contentFrame;

    /// <summary>
    /// Смоук-проба (шаг workpanel-controls): правый фрейм закреплённых настроек.
    /// </summary>
    internal Frame RightSettingsFrameForSelfTest => rightSettingsFrame;

    /// <summary>
    /// Смоук-проба (шаг workpanel-controls): видима ли правая область закреплённых настроек.
    /// </summary>
    internal bool RightSettingsAreaVisibleForSelfTest => RightAreaGrid.Visibility == Visibility.Visible;

    /// <summary>
    /// Смоук-проба (шаг workpanel-controls): есть ли вкладка «Настройки» в меню вкладок.
    /// </summary>
    internal bool SettingsTabAvailableForSelfTest => nvSample.MenuItems.Contains(SamplePage2Item);

    /// <summary>
    /// Смоук-проба (шаг workpanel-controls): тег выбранной вкладки меню панели.
    /// </summary>
    internal string SelectedTabTagForSelfTest
        => (nvSample.SelectedItem as NavigationViewItem)?.Tag?.ToString() ?? string.Empty;

    /// <summary>
    /// Инициализирует новый экземпляр WorkPanel. Зависимости и модель представления
    /// приходят из параметра навигации в <see cref="OnNavigatedTo"/>: страница
    /// создаётся фреймом WinUI без конструктора с параметрами.
    /// </summary>
    public WorkPanel()
    {
        InitializeComponent();
        bool isHolidayActive = HolidayOverlayControl.IsActiveNow();
        ActionButtonSnowCap.Visibility = isHolidayActive ? Visibility.Visible : Visibility.Collapsed;
        if (isHolidayActive)
        {
            foreach (KeyValuePair<string, LinearGradientBrush> entry in HolidayOverlayControl.CreateHolidayActionBrushes())
            {
                Resources[entry.Key] = entry.Value;
            }

            ActionButton.Style = (Style)Resources["HolidayAccentButtonStyle"];
            OutputPathPinToggle.Style = (Style)Resources["HolidayPinToggleStyle"];
        }

        // Страница кэшируется навигационным фреймом: тяжелое дерево элементов
        // (список файлов, дерево дорожек, настройки) создается один раз,
        // а переходы между скриптами больше не пересоздают его заново.
        NavigationCacheMode = NavigationCacheMode.Required;

        SizeChanged += WorkPanel_SizeChanged;
        Unloaded += WorkPanel_Unloaded;
        Loaded += WorkPanel_Loaded;
    }

    /// <summary>
    /// Применяет сервисы UI-слоя из параметра навигации один раз за время жизни
    /// кэшированной страницы: создаёт дочерние контролы с явными зависимостями.
    /// </summary>
    private void InitializeDependencies(UiPageContext context)
    {
        _uiContext = context;
        _settingsManager = context.SettingsManager;
        _logService = context.LogService;
        ViewModel = context.CreateWorkPanelViewModel();
        InitializeTabs();
        _dependenciesInitialized = true;
    }

    /// <summary>
    /// Программное создание и разметка контента вкладок для предотвращения наложений и повышения скорости работы.
    /// </summary>
    private void InitializeTabs()
    {
        // 1. Создаем контейнер Файлов (Grid с двумя строками)
        _filesContainer = new Grid();
        _filesContainer.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        _filesContainer.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        FileList = new FileListControl(
            _uiContext!.LogService,
            _uiContext.SettingsManager,
            _uiContext.PathManager,
            _uiContext.DialogService)
        {
            Margin = new Thickness(0, 0, 0, 12),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch
        };
        Grid.SetRow(FileList, 0);
        _filesContainer.Children.Add(FileList);

        LogExpander = new Expander
        {
            Header = "Журнал выполнения",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            IsExpanded = false,
            Margin = new Thickness(0, 0, 0, 4)
        };
        Grid.SetRow(LogExpander, 1);

        LogTextBox = new TextBox
        {
            IsReadOnly = true,
            TextWrapping = TextWrapping.Wrap,
            AcceptsReturn = true,
            Height = 140,
            FontFamily = new FontFamily("Consolas"),
            FontSize = 11,
            Background = (Brush)Application.Current.Resources["CardBackgroundFillColorSecondaryBrush"],
            Foreground = (Brush)Application.Current.Resources["TextFillColorPrimaryBrush"],
            PlaceholderText = "Здесь будет отображаться лог работы утилит...",
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        ScrollViewer.SetVerticalScrollBarVisibility(LogTextBox, ScrollBarVisibility.Auto);
        LogExpander.Content = LogTextBox;
        _filesContainer.Children.Add(LogExpander);

        // 2. Создаем виджет выбора дорожек
        _tracksControl = new TrackSelectionControl(
            _uiContext.CreateTrackSelectionViewModel(),
            _uiContext.LogService,
            _uiContext.SettingsManager)
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch
        };

        // 3. Создаем контейнер настроек
        _settingsControl = new ScriptSettingsControl(
            _uiContext.CreateScriptSettingsViewModel(),
            _uiContext.SettingsManager,
            _uiContext.DialogService,
            _uiContext.CreateWhisperModelManager(),
            _uiContext.CreateHardwareCapabilityCache())
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch
        };
        ScriptSettings = _settingsControl;
    }

    private Grid? _urlInputBar;
    private AutoSuggestBox? _urlInputBox;
    private readonly List<string> _urlHistory = new();

    private Grid CreateUrlInputBar()
    {
        var grid = new Grid
        {
            Margin = new Thickness(0, 0, 0, 12),
            ColumnSpacing = 8
        };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _urlInputBox = new AutoSuggestBox
        {
            PlaceholderText = "Введите или выберите из истории URL-адрес (YouTube, SoundCloud, Rutube)...",
            Height = 36,
            VerticalAlignment = VerticalAlignment.Center,
            ItemsSource = _urlHistory
        };

        _urlInputBox.QuerySubmitted += (s, e) =>
        {
            AddUrlFromInput();
        };

        _urlInputBox.SuggestionChosen += (s, e) =>
        {
            if (e.SelectedItem is string selectedUrl)
            {
                _urlInputBox.Text = selectedUrl;
            }
        };

        _urlInputBox.KeyDown += (s, e) =>
        {
            if (e.Key == Windows.System.VirtualKey.Enter)
            {
                AddUrlFromInput();
            }
        };
        Grid.SetColumn(_urlInputBox, 0);
        grid.Children.Add(_urlInputBox);

        var pasteBtn = new Button
        {
            Content = new SymbolIcon(Symbol.Paste),
            Height = 36,
            Width = 36,
            Padding = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center
        };
        ToolTipService.SetToolTip(pasteBtn, "Вставить из буфера");
        pasteBtn.Click += async (s, e) =>
        {
            try
            {
                var dataPackageView = Windows.ApplicationModel.DataTransfer.Clipboard.GetContent();
                if (dataPackageView.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.Text))
                {
                    string text = await dataPackageView.GetTextAsync();
                    _urlInputBox.Text = text.Trim();
                }
            }
            catch (Exception ex)
            {
                _logService.Write(
                    "ui.url_input.paste_failed",
                    LogLevel.Warning,
                    LogStatus.Failed,
                    "Значение из буфера обмена не вставлено в поле адреса",
                    ex,
                    SourceName,
                    properties: LogProps
                        .Create("ErrorCode", "CLIPBOARD_READ_FAILED")
                        .With("Control", "UrlPasteButton"));
            }
        };
        Grid.SetColumn(pasteBtn, 1);
        grid.Children.Add(pasteBtn);

        var addBtn = new Button
        {
            Content = new SymbolIcon(Symbol.Add),
            Height = 36,
            Width = 36,
            Padding = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center
        };
        ToolTipService.SetToolTip(addBtn, "Добавить в очередь");
        addBtn.Click += (s, e) => AddUrlFromInput();
        Grid.SetColumn(addBtn, 2);
        grid.Children.Add(addBtn);

        return grid;
    }

    private void AddUrlFromInput()
    {
        if (_urlInputBox == null) return;
        string url = _urlInputBox.Text.Trim();
        if (!string.IsNullOrEmpty(url))
        {
            FileList.AddUrl(url);

            // Сохраняем в истории последних введенных ссылок (до 15 записей)
            if (!_urlHistory.Contains(url, StringComparer.OrdinalIgnoreCase))
            {
                _urlHistory.Insert(0, url);
                if (_urlHistory.Count > 15)
                {
                    _urlHistory.RemoveAt(_urlHistory.Count - 1);
                }
                _urlInputBox.ItemsSource = null;
                _urlInputBox.ItemsSource = _urlHistory;
            }

            // Не затираем ссылку полностью, чтобы пользователю не приходилось копировать её заново
            // Фокусируем элемент для удобного редактирования или вставки поверх
            _urlInputBox.Focus(FocusState.Programmatic);
        }
    }

    /// <summary>
    /// Проигрывает короткий переход (затухание и небольшой сдвиг) рабочей области
    /// при переключении между скриптами. Анимация выполняется композитором,
    /// не блокирует поток интерфейса и не влияет на состояние элементов.
    /// </summary>
    private void PlayScriptSwitchTransition()
    {
        if (contentFrame == null)
        {
            return;
        }

        if (_scriptSwitchStoryboard == null)
        {
            var transform = new TranslateTransform();
            contentFrame.RenderTransform = transform;

            _scriptSwitchFade = new DoubleAnimation
            {
                From = 0.0,
                To = 1.0,
                Duration = new Duration(TimeSpan.FromMilliseconds(180))
            };
            Storyboard.SetTarget(_scriptSwitchFade, contentFrame);
            Storyboard.SetTargetProperty(_scriptSwitchFade, "Opacity");

            _scriptSwitchSlide = new DoubleAnimation
            {
                From = 14.0,
                To = 0.0,
                Duration = new Duration(TimeSpan.FromMilliseconds(180))
            };
            Storyboard.SetTarget(_scriptSwitchSlide, contentFrame);
            Storyboard.SetTargetProperty(
                _scriptSwitchSlide,
                "(UIElement.RenderTransform).(TranslateTransform.Y)");

            _scriptSwitchStoryboard = new Storyboard();
            _scriptSwitchStoryboard.Children.Add(_scriptSwitchFade);
            _scriptSwitchStoryboard.Children.Add(_scriptSwitchSlide);
            _scriptSwitchStoryboard.Completed += (s, args) => ResetScriptSwitchVisualState();
        }

        try
        {
            _scriptSwitchStoryboard.Stop();
            _scriptSwitchStoryboard.Begin();
        }
        catch (Exception ex)
        {
            // Переход purely косметический: при любой ошибке показываем содержимое без анимации.
            _logService.Write(
                "ui.script_switch.animation_failed",
                LogLevel.Debug,
                LogStatus.Skipped,
                "Анимация переключения скрипта не воспроизведена, состояние восстановлено без анимации",
                ex,
                SourceName,
                properties: LogProps
                    .Create("ErrorCode", "SCRIPT_SWITCH_ANIMATION_FAILED")
                    .With("Control", "ScriptSwitchStoryboard"));
            ResetScriptSwitchVisualState();
        }
    }

    /// <summary>
    /// Гарантирует финальное состояние рабочей области после анимации перехода
    /// (не остается частично прозрачной панель при быстрых переключениях).
    /// </summary>
    private void ResetScriptSwitchVisualState()
    {
        if (contentFrame == null)
        {
            return;
        }

        contentFrame.Opacity = 1.0;

        if (contentFrame.RenderTransform is TranslateTransform translate)
        {
            translate.Y = 0.0;
        }
    }

    /// <summary>
    /// Метод жизненного цикла страницы, вызываемый при навигации на нее.
    /// </summary>
    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);

        PageNavigationParameter? navigation = e.Parameter as PageNavigationParameter;
        if (!_dependenciesInitialized && navigation is not null)
        {
            InitializeDependencies(navigation.Context);
        }

        ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
        ViewModel.PropertyChanged += OnViewModelPropertyChanged;

        if (navigation?.Payload is AbstractScript script)
        {
            // Файлы, сброшенные на карточку скрипта на главном экране, забираются один раз
            // при любом входе на экран: и при смене скрипта, и при возврате на тот же.
            IReadOnlyList<string>? pendingCardDrop = CardDropHandoff.Take(script.Name);

            if (_isScriptInitialized && ReferenceEquals(_script, script))
            {
                // Повторный вход на тот же скрипт: дерево элементов уже построено,
                // достаточно переподписать ViewModel и синхронизировать видимое состояние.
                ViewModel.Initialize(_script!, FileList.Files);
                AddPendingCardDrop(pendingCardDrop);
                SelectTab("files");

                if (ActualWidth < 1 || ActualHeight < 1)
                {
                    _layoutDeferred = true;
                }
                else
                {
                    _isLandscape = IsLandscapeOrientation(ActualWidth, ActualHeight);
                    ApplyLayoutOrientation();
                }

                UpdateActionButtonState(ViewModel.IsProcessing);
                FileList.IsProcessing = ViewModel.IsProcessing;
                ScriptSettings.SetProcessingMode(ViewModel.IsProcessing);
                return;
            }

            _script = script;
            _isScriptInitialized = true;

            // Связываем скрипт со списком файлов и готовим его параметры настроек
            // (визуальное дерево настроек строится лениво при открытии вкладки)
            FileList.ActiveScript = _script;
            FileList.SetFiles(_script.FilesQueue);

            // Подхватываем файлы, сброшенные на карточку домашнего экрана (ишью #47):
            // HomePage отфильтровала их по расширениям скрипта и запомнила до навигации.
            AddPendingCardDrop(pendingCardDrop);

            ScriptSettings.EnsureSettingsUI(_script);

            // Если скрипт — Пересадка аудио, подменяем стандартный файл-лист на карточный DubSwap контрол
            if (_script is AudioTransplantScript)
            {
                if (_audioTransplantControl == null)
                {
                    _audioTransplantControl = new AudioTransplantControl(
                        _uiContext!.MediaProbeService,
                        _uiContext.SettingsManager,
                        _uiContext.LogService,
                        _uiContext.DialogService,
                        _uiContext.CreateAudioWaveformService())
                    {
                        HorizontalAlignment = HorizontalAlignment.Stretch,
                        VerticalAlignment = VerticalAlignment.Stretch
                    };
                }
                _audioTransplantControl.ActiveScript = _script;

                _filesContainer.Children.Clear();
                _filesContainer.RowDefinitions.Clear();
                _filesContainer.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
                _filesContainer.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

                Grid.SetRow(_audioTransplantControl, 0);
                Grid.SetRow(LogExpander, 1);

                _filesContainer.Children.Add(_audioTransplantControl);
                _filesContainer.Children.Add(LogExpander);
            }
            else
            {
                _filesContainer.Children.Clear();
                _filesContainer.RowDefinitions.Clear();
                _filesContainer.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
                _filesContainer.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

                Grid.SetRow(FileList, 0);
                Grid.SetRow(LogExpander, 1);

                _filesContainer.Children.Add(FileList);
                _filesContainer.Children.Add(LogExpander);
            }

            // Инициализируем ViewModel активным скриптом и коллекцией файлов
            ViewModel.Initialize(_script, FileList.Files);



            // Динамически управляем вкладкой "Дорожки"
            if (_script.UseCustomWidget)
            {
                if (_tracksPageItem == null)
                {
                    _tracksPageItem = new NavigationViewItem
                    {
                        Content = "Дорожки",
                        Icon = new SymbolIcon(Symbol.SelectAll),
                        Tag = "tracks"
                    };
                }

                if (!nvSample.MenuItems.Contains(_tracksPageItem))
                {
                    nvSample.MenuItems.Insert(1, _tracksPageItem);
                }

                if (_script is StreamReplacementScript)
                {
                    if (_streamReplaceControl == null)
                    {
                        _streamReplaceControl = new StreamReplaceControl(
                            _uiContext!.LogService,
                            _uiContext.MediaProbeService,
                            _uiContext.SettingsManager)
                        {
                            HorizontalAlignment = HorizontalAlignment.Stretch,
                            VerticalAlignment = VerticalAlignment.Stretch
                        };
                    }
                    _streamReplaceControl.ActiveScript = _script;
                    _streamReplaceControl.Populate(FileList.Files);
                }
                else
                {
                    _tracksControl.ActiveScript = _script;
                    _tracksControl.Populate(FileList.Files);
                }
            }
            else
            {
                if (_tracksPageItem != null && nvSample.MenuItems.Contains(_tracksPageItem))
                {
                    nvSample.MenuItems.Remove(_tracksPageItem);
                }
            }

            // Динамически управляем кнопкой предпросмотра для скрипта субтитров
            if (_script is SubtitlesConvertScript)
            {
                PreviewButton.Visibility = Visibility.Visible;
            }
            else
            {
                PreviewButton.Visibility = Visibility.Collapsed;
            }



            // Настройка имени первой вкладки и отображения URL-панели
            SamplePage1Item.Content = _script.FirstTabHeader;

            if (_script.ShowUrlInputBar)
            {
                if (_urlInputBar == null)
                {
                    _urlInputBar = CreateUrlInputBar();
                }

                if (!_filesContainer.Children.Contains(_urlInputBar))
                {
                    _filesContainer.RowDefinitions.Clear();
                    _filesContainer.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // URL
                    _filesContainer.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) }); // FileList
                    _filesContainer.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // LogExpander

                    Grid.SetRow(_urlInputBar, 0);
                    Grid.SetRow(FileList, 1);
                    Grid.SetRow(LogExpander, 2);

                    _filesContainer.Children.Add(_urlInputBar);
                }
                _urlInputBar.Visibility = Visibility.Visible;
            }
            else
            {
                if (_urlInputBar != null)
                {
                    _urlInputBar.Visibility = Visibility.Collapsed;
                }

                _filesContainer.RowDefinitions.Clear();
                _filesContainer.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
                _filesContainer.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

                Grid.SetRow(FileList, 0);
                Grid.SetRow(LogExpander, 1);
            }

            // По умолчанию выбираем первую вкладку «Файлы» (или «Загрузка»)
            nvSample.SelectedItem = SamplePage1Item;

            // Применяем актуальную ориентацию разметки для нового скрипта при его загрузке
            if (ActualWidth < 1 || ActualHeight < 1)
            {
                _layoutDeferred = true;
            }
            else
            {
                _isLandscape = IsLandscapeOrientation(ActualWidth, ActualHeight);
                ApplyLayoutOrientation();
            }

            // Плавное появление содержимого при смене скрипта: страница кэшируется
            // фреймом, поэтому переход на уровне Frame не срабатывает.
            PlayScriptSwitchTransition();

            // Инициализируем состояние кнопки запуска/отмены в соответствии с текущим состоянием обработки
            UpdateActionButtonState(ViewModel.IsProcessing);
            ScriptSettings.SetProcessingMode(ViewModel.IsProcessing);

            // Инициализируем режим блокировки списка файлов
            FileList.IsProcessing = ViewModel.IsProcessing;
        }
    }

    /// <summary>
    /// Добавляет в очередь файлы, сброшенные на карточку скрипта на главном экране.
    /// Вызывается при каждом входе на экран, включая возврат на уже открытый скрипт:
    /// иначе сброшенные файлы теряются молча.
    /// </summary>
    /// <param name="paths">Отфильтрованные домашним экраном пути или null, если дропа не было.</param>
    private void AddPendingCardDrop(IReadOnlyList<string>? paths)
    {
        if (paths is not { Count: > 0 })
        {
            return;
        }

        FileList.AddFiles(paths);
        _logService.Write(
            "ui.files.card_drop.applied",
            LogLevel.Debug,
            LogStatus.Succeeded,
            $"Файлы с карточки скрипта добавлены в очередь: {paths.Count}",
            source: SourceName,
            properties: LogProps.Create("Count", paths.Count).With("ScriptId", LogRedactor.CompactSafeToken(_script?.Name ?? string.Empty)));
    }

    /// <summary>
    /// Обработчик изменения свойств ViewModel в Code-Behind.
    /// Синхронизирует UI-специфичные элементы (Expander, TextBox, скроллинг),
    /// которые не поддерживают прямое связывание данных WinUI.
    /// </summary>
    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(WorkPanelViewModel.LogText))
        {
            if (_logSyncTimer == null)
            {
                _logSyncTimer = DispatcherQueue.CreateTimer();
                _logSyncTimer.Interval = TimeSpan.FromMilliseconds(200);
                _logSyncTimer.IsRepeating = false;
                _logSyncTimer.Tick += (s, ev) => ApplyLogText();
            }

            _logSyncTimer.Stop();
            _logSyncTimer.Start();
        }
        else if (e.PropertyName == nameof(WorkPanelViewModel.IsLogExpanded))
        {
            LogExpander.IsExpanded = ViewModel.IsLogExpanded;
            if (ViewModel.IsLogExpanded)
            {
                DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
                {
                    ScrollLogToBottom();
                });
            }
        }
        else if (e.PropertyName == nameof(WorkPanelViewModel.IsProcessing))
        {
            // Блокируем контролы во время обработки
            bool isProcessing = ViewModel.IsProcessing;
            FileList.IsProcessing = isProcessing;
            ScriptSettings.SetProcessingMode(isProcessing);

            if (isProcessing)
            {
                // Перекидываем пользователя на вкладку Файлы
                SelectTab("files");
            }

            // Синхронизируем состояние кнопки запуска/отмены при изменении статуса обработки
            UpdateActionButtonState(isProcessing);
        }
        else if (e.PropertyName == nameof(WorkPanelViewModel.IsStartButtonEnabled))
        {
            // Обновляем доступность кнопки запуска в режиме ожидания
            if (!ViewModel.IsProcessing)
            {
                ActionButton.IsEnabled = ViewModel.IsStartButtonEnabled;
            }
        }
    }

    /// <summary>
    /// Программно активирует вкладку с указанным тегом и гарантированно переключает содержимое фрейма.
    /// Решает проблему WinUI 3, когда программное назначение SelectedItem не заполняет SelectedItemContainer.
    /// </summary>
    /// <param name="tag">Тег целевой вкладки (files, tracks, settings).</param>
    public void SelectTab(string tag)
    {
        NavigationViewItem? targetItem = tag switch
        {
            "files" => SamplePage1Item,
            "tracks" => _tracksPageItem,
            "settings" => SamplePage2Item,
            _ => null
        };

        if (targetItem != null && !ReferenceEquals(nvSample.SelectedItem, targetItem))
        {
            nvSample.SelectedItem = targetItem;
        }

        SwitchContentToTab(tag);
    }

    /// <summary>
    /// Переключает контент рабочей области в соответствии с тегом вкладки.
    /// </summary>
    /// <param name="tag">Тег выбранной вкладки.</param>
    private void SwitchContentToTab(string tag)
    {
        if (tag == "files")
        {
            contentFrame.Content = _filesContainer;
            FileList.NotifySubtitlesSettingChanged();
            FileList.NotifyBadgeSettingsChanged();
        }
        else if (tag == "tracks")
        {
            if (_script is StreamReplacementScript)
            {
                contentFrame.Content = _streamReplaceControl;
            }
            else
            {
                contentFrame.Content = _tracksControl;
            }
        }
        else if (tag == "settings")
        {
            ScriptSettings.GenerateSettingsUIIfPending();
            contentFrame.Content = _settingsControl;
        }
    }

    /// <summary>
    /// Обработчик переключения горизонтальных вкладок верхнего NavigationView.
    /// Подменяет контент фрейма без пересоздания виджетов.
    /// Корректно извлекает элемент как из контейнера, так и из SelectedItem при программном переключении.
    /// </summary>
    private void nvSample_SelectionChanged(
        NavigationView sender,
        NavigationViewSelectionChangedEventArgs args)
    {
        var selectedItem = (args.SelectedItemContainer as NavigationViewItem)
            ?? (args.SelectedItem as NavigationViewItem)
            ?? (sender.SelectedItem as NavigationViewItem);

        if (selectedItem != null)
        {
            string tag = selectedItem.Tag?.ToString() ?? string.Empty;
            SwitchContentToTab(tag);
        }
    }

    /// <summary>
    /// Обработчик перетаскивания файлов над рабочей панелью.
    /// При наведении мышью с файлами на любой вкладке, кроме "Файлы", мгновенно переключает вкладку на "Файлы".
    /// </summary>
    private void WorkPanel_DragOver(object sender, DragEventArgs e)
    {
        if (ViewModel.IsProcessing || e.Handled)
        {
            return;
        }

        if (e.DataView.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.StorageItems))
        {
            e.AcceptedOperation = Windows.ApplicationModel.DataTransfer.DataPackageOperation.Copy;
            e.DragUIOverride.IsCaptionVisible = false;

            // Переключаем вкладку на "Файлы" только если пользователь не находится на вкладке специального инструмента (_tracksPageItem), 
            // где доступны собственные специализированные зоны сброса файлов (Замена потоков, Пересадка аудио).
            if (!ReferenceEquals(nvSample.SelectedItem, SamplePage1Item) &&
                (_tracksPageItem == null || !ReferenceEquals(nvSample.SelectedItem, _tracksPageItem)))
            {
                nvSample.SelectedItem = SamplePage1Item;
            }
        }

        e.Handled = true;
    }

    /// <summary>
    /// Обработчик отпускания файлов над рабочей панелью.
    /// Передает сброшенные файлы в очередь обработки FileList.
    /// </summary>
    private void WorkPanel_Drop(object sender, DragEventArgs e)
    {
        UiEventGuard.Run(_logService, SourceName, async () =>
        {
            if (ViewModel.IsProcessing || e.Handled) return;
            e.Handled = true;

            try
            {
                if (e.DataView.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.StorageItems))
                {
                    var items = await e.DataView.GetStorageItemsAsync();
                    var paths = new List<string>();

                    foreach (var item in items)
                    {
                        if (item is Windows.Storage.StorageFile file)
                        {
                            paths.Add(file.Path);
                        }
                        else if (item is Windows.Storage.StorageFolder folder)
                        {
                            paths.Add(folder.Path);
                        }
                    }

                    if (paths.Count > 0)
                    {
                        FileList.AddFiles(paths);
                        _logService.Write(
                            "ui.files.dropped",
                            LogLevel.Debug,
                            LogStatus.Succeeded,
                            $"В очередь добавлено элементов перетаскиванием: {paths.Count}",
                            source: SourceName,
                            properties: LogProps
                                .Create("Count", paths.Count)
                                .With("Page", nameof(WorkPanel)));
                    }
                }
            }
            catch (Exception ex)
            {
                _logService.Write(
                    "ui.files.drop_failed",
                    LogLevel.Warning,
                    LogStatus.Failed,
                    "Не удалось обработать перетащенные файлы",
                    ex,
                    SourceName,
                    properties: LogProps.Create("ErrorCode", "FILE_DROP_FAILED"));
            }
        });
    }

    private void InstallDependencies_Click(object sender, RoutedEventArgs e)
    {
        var mainPage = FindParentPage<MainPage>(this);
        if (mainPage != null)
        {
            mainPage.NavigateToDependenciesExternally();
        }
    }

    /// <summary>
    /// Обработчик выбора директории сохранения результатов.
    /// </summary>
    private void BrowseFolder_Click(object sender, RoutedEventArgs e)
    {
        UiEventGuard.Run(_logService, SourceName, async () =>
        {
            try
            {
                var window = App.CurrentMainWindow;
                if (window == null)
                {
                    return;
                }

                var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window);
                var windowId = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(hwnd);
                var picker = new Microsoft.Windows.Storage.Pickers.FolderPicker(windowId)
                {
                    SuggestedStartLocation = Microsoft.Windows.Storage.Pickers.PickerLocationId.ComputerFolder
                };

                var folder = await picker.PickSingleFolderAsync();
                if (folder != null)
                {
                    ViewModel.OutputPath = folder.Path;
                }
            }
            catch (Exception ex)
            {
                _logService.Write(
                    "ui.output.folder_picker_failed",
                    LogLevel.Warning,
                    LogStatus.Failed,
                    "Не удалось открыть системный диалог выбора папки",
                    ex,
                    SourceName,
                    properties: LogProps.Create("ErrorCode", "FOLDER_PICKER_FAILED"));
            }
        });
    }

    /// <summary>
    /// Обработчик клика по кнопке-переключателю (Выполнить/Отменить).
    /// </summary>
    private void ActionButton_Click(object sender, RoutedEventArgs e)
    {
        if (_script == null) return;

        if (ViewModel.IsProcessing)
        {
            // Если процесс запущен, выполняем его отмену
            if (ViewModel.CancelExecutionCommand.CanExecute(null))
            {
                ViewModel.CancelExecutionCommand.Execute(null);
            }
        }
        else
        {
            // Если процесс не запущен, собираем настройки из ViewModel и запускаем команду ViewModel на выполнение.
            // ViewModel — единственная точка чтения схемы настроек (ишью #121);
            // Code-Behind добавляет лишь значения из UI-контролов (подмены дорожек).
            var settings = ViewModel.ReadCurrentSettings();
            if (_script.UseCustomWidget)
            {
                if (_script is StreamReplacementScript)
                {
                    if (_streamReplaceControl != null)
                    {
                        _streamReplaceControl.GetReplacements(out var replacements);
                        settings["replacements"] = replacements;
                    }
                }
                else
                {
                    // Выбор дорожек передается во ViewModel автоматически через WeakReferenceMessenger
                }
            }

            if (ViewModel.StartExecutionCommand.CanExecute(settings))
            {
                SelectTab("files");
                ViewModel.StartExecutionCommand.Execute(settings);
            }
        }
    }

    /// <summary>
    /// Обновляет текстовое содержимое, стиль оформления и доступность кнопки-переключателя
    /// в зависимости от того, запущена ли в данный момент обработка.
    /// </summary>
    private void UpdateActionButtonState(bool isProcessing)
    {
        if (isProcessing)
        {
            ActionButton.Content = "Остановить";
            ActionButton.Style = (Style)Application.Current.Resources["DefaultButtonStyle"];
            ActionButton.IsEnabled = true;
        }
        else
        {
            ActionButton.Content = "Выполнить";
            ActionButton.Style = HolidayOverlayControl.IsActiveNow()
                ? (Style)Resources["HolidayAccentButtonStyle"]
                : (Style)Application.Current.Resources["AccentButtonStyle"];
            ActionButton.IsEnabled = ViewModel.IsStartButtonEnabled;
        }
    }

    private T? FindParentPage<T>(DependencyObject child) where T : DependencyObject
    {
        DependencyObject parentObject = VisualTreeHelper.GetParent(child);
        if (parentObject == null) return null;

        if (parentObject is T parent)
        {
            return parent;
        }

        return FindParentPage<T>(parentObject);
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);

        // Страница остается в кэше фрейма, поэтому принудительно перезаписывать
        // текст журнала и прокручивать его здесь не нужно: актуальный текст уже
        // отображен, а ViewModel переподпишется и обновит его при следующем входе.
        FlushPendingRightPanelWidth();

        // Привязка поля выходного пути коммитит по потере фокуса: набранный текст
        // мог не дойти до модели, если фокус не уходил из поля до навигации.
        // Сбрасываем текст в модель здесь, иначе уход на другой скрипт сохранит
        // пустое значение, а поздний коммит при демонтаже ляжет на чужой скрипт.
        if (OutputPathTextBox is not null && !string.Equals(ViewModel.OutputPath, OutputPathTextBox.Text, StringComparison.Ordinal))
        {
            ViewModel.OutputPath = OutputPathTextBox.Text;
        }

        ViewModel.SaveState();
    }

    /// <summary>
    /// Освобождает ресурсы при выгрузке страницы.
    /// </summary>
    private void WorkPanel_Unloaded(object sender, RoutedEventArgs e)
    {
        SizeChanged -= WorkPanel_SizeChanged;
        ViewModel.PropertyChanged -= OnViewModelPropertyChanged;

        // Журнал не сбрасываем при выгрузке: страница остается в кэше фрейма,
        // а актуальный текст подтянется при следующем входе через RestoreState.
        FlushPendingRightPanelWidth();

        // Ишью #125: Transient-VM снимает подписки мессенджера детерминированно,
        // иначе оставалась бы получателем сообщений до сборки мусора.
        // Вызов идемпотентен; следующий вход (Initialize) подписки восстановит.
        ViewModel.Dispose();
    }

    private void ApplyLogText()
    {
        string text = ViewModel.LogText ?? string.Empty;

        // Не трогаем TextBox, если текст не изменился: присваивание того же значения
        // вызывает полную переверстку блока текста и заметно тормозит навигацию.
        if (!string.Equals(LogTextBox.Text, text, StringComparison.Ordinal))
        {
            LogTextBox.Text = text;
            LogTextBox.SelectionStart = LogTextBox.Text.Length;
            LogTextBox.SelectionLength = 0;
        }

        ScrollLogToBottom();
    }

    /// <summary>
    /// Обработчик события Loaded — инициализирует Composition Visual оверлея нижней панели
    /// после полного подключения элемента к визуальному дереву и Composition-слою.
    /// </summary>
    private void WorkPanel_Loaded(object sender, RoutedEventArgs e)
    {
        // Страница кэшируется фреймом и может многократно выгружаться/загружаться,
        // поэтому подписки восстанавливаем идемпотентно (без дублей).
        ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
        ViewModel.PropertyChanged += OnViewModelPropertyChanged;
        SizeChanged -= WorkPanel_SizeChanged;
        SizeChanged += WorkPanel_SizeChanged;
        Unloaded -= WorkPanel_Unloaded;
        Unloaded += WorkPanel_Unloaded;

        // OnNavigatedTo выполняется до Loaded, когда изменения ViewModel еще не
        // доходили до UI: синхронизируем состояние, обновленное между уходом и возвратом.
        if (_script != null)
        {
            ApplyLogText();
            LogExpander.IsExpanded = ViewModel.IsLogExpanded;
            UpdateActionButtonState(ViewModel.IsProcessing);
            FileList.IsProcessing = ViewModel.IsProcessing;
            ScriptSettings.SetProcessingMode(ViewModel.IsProcessing);
        }

        // Раскладка, отложенная в OnNavigatedTo из-за нулевого размера страницы
        // в кэше навигации, пересчитывается здесь по фактическому размеру.
        if (_script != null)
        {
            if (ActualWidth < 1 || ActualHeight < 1)
            {
                _layoutDeferred = true;
            }
            else
            {
                bool currentIsLandscape = IsLandscapeOrientation(ActualWidth, ActualHeight);
                if (_layoutDeferred || currentIsLandscape != _isLandscape)
                {
                    _isLandscape = currentIsLandscape;
                    ApplyLayoutOrientation();
                }
                _layoutDeferred = false;
            }
        }

        // Переход мог прерваться выгрузкой страницы: рабочая область должна быть полностью видима.
        ResetScriptSwitchVisualState();

        InitializeOutputOverlayVisual();
    }

    /// <summary>
    /// Кешированная ссылка на Composition Visual оверлея нижней панели.
    /// </summary>
    private Microsoft.UI.Composition.Visual? _outputOverlayVisual;

    /// <summary>
    /// Инициализирует и кеширует Composition Visual для OutputPathDropOverlayGrid,
    /// устанавливая начальную прозрачность через Visual API.
    /// </summary>
    private void InitializeOutputOverlayVisual()
    {
        if (OutputPathDropOverlayGrid == null) return;
        if (_outputOverlayVisual != null) return;

        _outputOverlayVisual = ElementCompositionPreview.GetElementVisual(OutputPathDropOverlayGrid);
        _outputOverlayVisual.Opacity = 0.0f;
    }



    /// <summary>
    /// Обработчик клика по кнопке "Предпросмотр...".
    /// Выполняет фоновый парсинг файлов и открывает окно предпросмотра с интерактивными фильтрами.
    /// </summary>
    private void PreviewButton_Click(object sender, RoutedEventArgs e)
    {
        UiEventGuard.Run(_logService, SourceName, async () =>
        {
            if (_script is not SubtitlesConvertScript subScript) return;

            var filePaths = FileList.Files.Select(f => f.FilePath).ToList();
            if (filePaths.Count == 0)
            {
                _logService.Write("ui.subtitle_preview.no_input", LogLevel.Debug, LogStatus.Skipped, "Предпросмотр субтитров не открыт: файлы субтитров не добавлены", source: SourceName, properties: LogProps.Create("Count", 0));
                return;
            }

            PreviewButton.IsEnabled = false;

            try
            {
                // Синхронизируем FilterState с текущими настройками из SettingsManager перед открытием
                var settingsManager = _settingsManager;
                string settingsGroup = settingsManager.GetSafeGroupName(subScript.Name);
                subScript.FilterState.StripFormatting = settingsManager.GetSetting(settingsGroup, "strip_formatting", true);
                subScript.FilterState.StripCaps = settingsManager.GetSetting(settingsGroup, "strip_caps", false);

                subScript.FilterState.TextPatterns.Clear();
                var rawPatterns = settingsManager.GetSetting<List<Dictionary<string, object>>?>(settingsGroup, "text_patterns", null);
                if (rawPatterns != null)
                {
                    subScript.FilterState.TextPatterns.AddRange(rawPatterns);
                }

                var assParser = _uiContext!.CreateAssParser();
                var viewModel = new SubtitlePreviewViewModel(
                    subScript.FilterState,
                    settingsGroup,
                    assParser,
                    settingsManager,
                    _logService);
                await viewModel.LoadDataAsync(filePaths);

                var previewWindow = new SubtitlePreviewWindow(viewModel, assParser, settingsManager, _logService);
                previewWindow.Closed += (s, ev) =>
                {
                    // При закрытии окна предпросмотра принудительно перерисовываем UI настроек,
                    // чтобы актуализировать чекбоксы очистки форматирования и капса на вкладке параметров.
                    App.CurrentMainWindow?.DispatcherQueue?.TryEnqueue(() =>
                    {
                        if (_script != null)
                        {
                            ScriptSettings.GenerateSettingsUI(_script);
                        }
                    });
                };
                previewWindow.Activate();
            }
            catch (Exception ex)
            {
                _logService.Write(
                    "ui.subtitle_preview.open_failed",
                    LogLevel.Error,
                    LogStatus.Failed,
                    "Окно предпросмотра субтитров не инициализировано или не открыто",
                    ex,
                    SourceName,
                    properties: LogProps.Create("ErrorCode", "SUBTITLE_PREVIEW_OPEN_FAILED"));
            }
            finally
            {
                PreviewButton.IsEnabled = true;
            }
        });
    }

    private void WorkPanel_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_script == null) return;

        bool newIsLandscape = IsLandscapeOrientation(e.NewSize.Width, e.NewSize.Height);

        if (_layoutDeferred || newIsLandscape != _isLandscape)
        {
            _isLandscape = newIsLandscape;
            ApplyLayoutOrientation();
            _layoutDeferred = false;
        }
    }

    /// <summary>
    /// Проверяет, соответствует ли размер страницы выраженной альбомной ориентации.
    /// Для активации двухколоночной разметки требуется достаточная ширина (от 900px)
    /// и выраженное соотношение сторон (ширина больше высоты минимум в 1.25 раза).
    /// </summary>
    private static bool IsLandscapeOrientation(double width, double height)
    {
        return width >= 900 && height > 0 && (width / height) >= 1.25;
    }

    /// <summary>
    /// Перестраивает разметку интерфейса в зависимости от ориентации окна (альбомная/портретная).
    /// </summary>
    private void ApplyLayoutOrientation()
    {
        if (_script == null) return;

        _isApplyingLayout = true;
        try
        {
            ApplyLayoutOrientationCore();
        }
        finally
        {
            _isApplyingLayout = false;
        }
    }

    private void ApplyLayoutOrientationCore()
    {
        var schemaList = _script!.GetFullSettingsSchema();
        bool hasSettings = schemaList != null && schemaList.Count > 0;

        if (_isLandscape && hasSettings)
        {
            // --- Альбомная ориентация (настройки прикреплены справа) ---

            // 1. Убираем вкладку "Настройки" из меню NavigationView
            if (nvSample.MenuItems.Contains(SamplePage2Item))
            {
                nvSample.MenuItems.Remove(SamplePage2Item);
            }

            // 2. Если настройки были выбраны на левой панели, переключаем на "Файлы"
            if (nvSample.SelectedItem == (object)SamplePage2Item)
            {
                nvSample.SelectedItem = SamplePage1Item;
            }

            // 3. Вынимаем настройки из левого фрейма и переносим в правый фрейм
            if (contentFrame.Content == (object)_settingsControl)
            {
                contentFrame.Content = null;
                nvSample.SelectedItem = SamplePage1Item;
            }

            // В альбомной ориентации панель настроек показывается справа без вкладки,
            // поэтому строим отложенное дерево параметров здесь.
            ScriptSettings.GenerateSettingsUIIfPending();
            rightSettingsFrame.Content = _settingsControl;

            // 4. Показываем разделитель GridSplitter и правую панель
            VerticalSeparator.Visibility = Visibility.Visible;
            RightAreaGrid.Visibility = Visibility.Visible;

            // 5. Устанавливаем ограничения и пропорции колонок: минимальная ширина левой области 400, правой — 300
            LeftColumn.MinWidth = 400;
            RightColumn.MinWidth = 300;
            LeftColumn.Width = new GridLength(8, GridUnitType.Star);
            SeparatorColumn.Width = GridLength.Auto;

            double savedWidth = _settingsManager.GetSetting("Window", "RightPanelWidth", -1.0);
            if (savedWidth >= 300)
            {
                RightColumn.Width = new GridLength(savedWidth, GridUnitType.Pixel);
            }
            else
            {
                RightColumn.Width = new GridLength(2, GridUnitType.Star);
            }
        }
        else
        {
            // --- Портретная ориентация (настройки во вкладках) ---

            // 1. Убираем настройки из правой панели
            rightSettingsFrame.Content = null;

            // 2. Скрываем разделитель GridSplitter и правую панель
            VerticalSeparator.Visibility = Visibility.Collapsed;
            RightAreaGrid.Visibility = Visibility.Collapsed;

            // 3. Сбрасываем ограничения и ширину колонок разделителя и правой панели в 0
            LeftColumn.MinWidth = 0;
            RightColumn.MinWidth = 0;
            LeftColumn.Width = new GridLength(1, GridUnitType.Star);
            SeparatorColumn.Width = new GridLength(0);
            RightColumn.Width = new GridLength(0);

            // 4. Возвращаем вкладку "Настройки" в меню NavigationView
            if (hasSettings)
            {
                if (!nvSample.MenuItems.Contains(SamplePage2Item))
                {
                    nvSample.MenuItems.Add(SamplePage2Item);
                }
            }
            else
            {
                if (nvSample.MenuItems.Contains(SamplePage2Item))
                {
                    nvSample.MenuItems.Remove(SamplePage2Item);
                }
            }
        }
    }

    /// <summary>
    /// Обработчик изменения размеров правой панели настроек. Сохраняет пользовательскую ширину в файл настроек.
    /// </summary>
    private void RightAreaGrid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_script == null) return;

        // Ширина, которую мы сами задали при программной раскладке, не является
        // пользовательской настройкой: сохранение таких значений вызывало лишние
        // записи в файл настроек при каждом переходе между скриптами.
        if (_isApplyingLayout) return;

        // Сохраняем ширину только в альбомном режиме, когда правая панель действительно отображается
        if (_isLandscape && RightAreaGrid.Visibility == Visibility.Visible && e.NewSize.Width > 0)
        {
            _pendingRightPanelWidth = e.NewSize.Width;
            _rightPanelWidthDirty = true;

            if (_rightPanelWidthTimer == null)
            {
                _rightPanelWidthTimer = DispatcherQueue.CreateTimer();
                _rightPanelWidthTimer.Interval = TimeSpan.FromMilliseconds(300);
                _rightPanelWidthTimer.IsRepeating = false;
                _rightPanelWidthTimer.Tick += (s, ev) => ApplyRightPanelWidth();
            }

            _rightPanelWidthTimer.Stop();
            _rightPanelWidthTimer.Start();
        }
    }

    private void ApplyRightPanelWidth()
    {
        _rightPanelWidthTimer?.Stop();
        if (!_rightPanelWidthDirty) return;

        _rightPanelWidthDirty = false;
        _settingsManager.SetSetting("Window", "RightPanelWidth", _pendingRightPanelWidth);
        _settingsManager.SaveSettings();
    }

    private void FlushPendingRightPanelWidth()
    {
        if (_rightPanelWidthTimer == null)
        {
            if (_rightPanelWidthDirty) ApplyRightPanelWidth();
            return;
        }

        if (_rightPanelWidthDirty)
        {
            ApplyRightPanelWidth();
        }
        else
        {
            _rightPanelWidthTimer.Stop();
        }
    }

    /// <summary>
    /// Прокручивает текстовое поле лога к самому концу.
    /// </summary>
    private void ScrollLogToBottom()
    {
        if (LogTextBox == null) return;
        if (_logScrollViewer == null)
        {
            _logScrollViewer = FindVisualChild<ScrollViewer>(LogTextBox);
        }
        var scrollViewer = _logScrollViewer;
        if (scrollViewer != null)
        {
            scrollViewer.ChangeView(null, scrollViewer.ScrollableHeight, null);
        }
    }

    private static T? FindVisualChild<T>(DependencyObject parent) where T : DependencyObject
    {
        int count = VisualTreeHelper.GetChildrenCount(parent);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T t)
            {
                return t;
            }
            var result = FindVisualChild<T>(child);
            if (result != null)
            {
                return result;
            }
        }
        return null;
    }

    #region Bottom Action Panel Output Path Drag and Drop

    private bool _isOutputPathDropHighlighted = false;
    private bool _isExtractingDropPathName = false;

    private void SetOutputPathDropHighlight(bool isHighlighted)
    {
        if (OutputPathDropOverlayGrid == null) return;
        if (_isOutputPathDropHighlighted == isHighlighted) return;

        _isOutputPathDropHighlighted = isHighlighted;

        float targetOpacity = isHighlighted ? 0.95f : 0.0f;

        // Гарантируем наличие кешированного Visual
        if (_outputOverlayVisual == null)
        {
            InitializeOutputOverlayVisual();
        }

        var visual = _outputOverlayVisual;
        if (visual == null) return;

        var compositor = visual.Compositor;

        if (isHighlighted)
        {
            OutputPathDropOverlayGrid.Visibility = Visibility.Visible;
            visual.Opacity = 0.0f;
            OutputPathDropOverlay?.SetHighlighted(true);
        }
        else
        {
            _isExtractingDropPathName = false;
            OutputPathDropOverlay?.SetHighlighted(false);
            if (OutputPathDropText != null)
            {
                OutputPathDropText.Text = "Папка будет установлена как выходная директория";
            }
        }

        // Аппаратно-ускоренная GPU Composition анимация плавного проявления и затухания затемнения
        var animation = compositor.CreateScalarKeyFrameAnimation();
        animation.InsertKeyFrame(1.0f, targetOpacity);
        animation.Duration = TimeSpan.FromMilliseconds(150);

        if (!isHighlighted)
        {
            var batch = compositor.CreateScopedBatch(Microsoft.UI.Composition.CompositionBatchTypes.Animation);
            batch.Completed += (s, e) =>
            {
                if (!_isOutputPathDropHighlighted)
                {
                    OutputPathDropOverlayGrid.Visibility = Visibility.Collapsed;
                }
            };
            visual.StartAnimation("Opacity", animation);
            batch.End();
        }
        else
        {
            visual.StartAnimation("Opacity", animation);
        }
    }

    private void BottomActionPanel_DragOver(object sender, DragEventArgs e)
    {
        if (ViewModel.IsProcessing)
        {
            e.AcceptedOperation = Windows.ApplicationModel.DataTransfer.DataPackageOperation.None;
            e.Handled = true;
            return;
        }

        if (e.DataView.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.StorageItems))
        {
            e.AcceptedOperation = Windows.ApplicationModel.DataTransfer.DataPackageOperation.Copy;
            e.DragUIOverride.Caption = "Назначить выходную папку";
            e.DragUIOverride.IsCaptionVisible = true;
            e.DragUIOverride.IsContentVisible = true;

            SetOutputPathDropHighlight(true);

            if (!_isExtractingDropPathName)
            {
                _isExtractingDropPathName = true;
                _ = ExtractDropFolderNameBackgroundAsync(e.DataView);
            }
        }
        else
        {
            e.AcceptedOperation = Windows.ApplicationModel.DataTransfer.DataPackageOperation.None;
        }

        e.Handled = true;
    }

    private async Task ExtractDropFolderNameBackgroundAsync(Windows.ApplicationModel.DataTransfer.DataPackageView dataView)
    {
        try
        {
            var items = await dataView.GetStorageItemsAsync();
            if (items != null && items.Count > 0 && _isOutputPathDropHighlighted)
            {
                var firstItem = items[0];
                string folderName = firstItem is Windows.Storage.StorageFolder folder
                    ? folder.Name
                    : Path.GetFileName(Path.GetDirectoryName(firstItem.Path) ?? string.Empty);

                if (!string.IsNullOrWhiteSpace(folderName) && OutputPathDropText != null)
                {
                    OutputPathDropText.Text = $"Папка «{folderName}» будет установлена как выходная";
                }
            }
        }
        catch
        {
            // Игнорируем фоновые исключения OLE предпросмотра
        }
    }

    private void BottomActionPanel_DragLeave(object sender, DragEventArgs e)
    {
        SetOutputPathDropHighlight(false);
        e.Handled = true;
    }

    private void BottomActionPanel_Drop(object sender, DragEventArgs e)
    {
        UiEventGuard.Run(_logService, SourceName, async () =>
        {
            e.Handled = true;
            SetOutputPathDropHighlight(false);

            if (ViewModel.IsProcessing) return;

            try
            {
                if (e.DataView.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.StorageItems))
                {
                    var items = await e.DataView.GetStorageItemsAsync();
                    if (items != null && items.Count > 0)
                    {
                        var firstItem = items[0];
                        string targetFolderPath = string.Empty;

                        if (firstItem is Windows.Storage.StorageFolder folder)
                        {
                            targetFolderPath = folder.Path;
                        }
                        else if (firstItem is Windows.Storage.StorageFile file)
                        {
                            targetFolderPath = Path.GetDirectoryName(file.Path) ?? string.Empty;
                        }

                        if (!string.IsNullOrWhiteSpace(targetFolderPath) && Directory.Exists(targetFolderPath))
                        {
                            ViewModel.OutputPath = targetFolderPath;
                            _logService.Write(
                                "ui.output.folder_dropped",
                                LogLevel.Debug,
                                LogStatus.Changed,
                                "Папка сохранения результата выбрана перетаскиванием",
                                source: SourceName,
                                properties: LogProps.Create("FileName", LogProps.FileName(targetFolderPath)));
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                _logService.Write(
                    "ui.output.folder_drop_failed",
                    LogLevel.Warning,
                    LogStatus.Failed,
                    "Не удалось применить перетащенную папку как папку сохранения результата",
                    ex,
                    SourceName,
                    properties: LogProps.Create("ErrorCode", "OUTPUT_FOLDER_DROP_FAILED"));
            }
        });
    }

    #endregion
}
