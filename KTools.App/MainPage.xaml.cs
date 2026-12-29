// -*- coding: utf-8 -*-
using CommunityToolkit.Mvvm.Messaging;

using KTools_App.Core;
using KTools_App.Diagnostics;
using KTools_App.Services.Contracts;
using KTools_App.Services.Implementations;
using KTools_App.UI.Pages;
using KTools_App.ViewModels;

using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace KTools_App;

/// <summary>
/// Класс логики (Code-Behind) для главной страницы приложения MainPage.
/// Выполняет исключительно роль связующего звена между представлением и MainViewModel.
/// </summary>
public sealed partial class MainPage : Page
{
    private const string SourceName = nameof(MainPage);

    private readonly INavigationService _navigationService;
    private readonly ILogService _logService;
    private readonly IScriptRegistry _scriptRegistry;
    private readonly ISettingsManager _settingsManager;
    private string? _pendingScriptTag;
    private bool _isSyncingNavigation;
    private string? _expectedSelectionTag;
    private string? _workPanelTargetTag;

    /// <summary>
    /// Предоставляет доступ к модели представления главной страницы.
    /// </summary>
    public MainViewModel ViewModel { get; }

    /// <summary>
    /// Инициализирует новый экземпляр MainPage с зависимостями из корня композиции.
    /// </summary>
    /// <param name="viewModel">Модель представления главной страницы.</param>
    /// <param name="navigationService">Служба навигации.</param>
    /// <param name="logService">Журнал приложения.</param>
    /// <param name="scriptRegistry">Реестр скриптов для наполнения бокового меню.</param>
    /// <param name="settingsManager">Менеджер настроек приложения.</param>
    public MainPage(
        MainViewModel viewModel,
        INavigationService navigationService,
        ILogService logService,
        IScriptRegistry scriptRegistry,
        ISettingsManager settingsManager)
    {
        ViewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        _navigationService = navigationService ?? throw new ArgumentNullException(nameof(navigationService));
        _logService = logService ?? throw new ArgumentNullException(nameof(logService));
        _scriptRegistry = scriptRegistry ?? throw new ArgumentNullException(nameof(scriptRegistry));
        _settingsManager = settingsManager ?? throw new ArgumentNullException(nameof(settingsManager));

        InitializeComponent();

        // Настраиваем фрейм для службы навигации
        if (_navigationService is NavigationService service)
        {
            service.Frame = ContentFrame;
        }

        // Подписываемся на событие навигации для синхронизации состояния бокового меню
        _navigationService.Navigated += OnNavigationServiceNavigated;

        // Подписываемся на сообщение об изменении активного скрипта для синхронизации бокового меню
        var messenger = CommunityToolkit.Mvvm.Messaging.WeakReferenceMessenger.Default;
        messenger.Register<MainPage, ActiveScriptChangedMessage>(
            this,
            (r, m) => r.OnActiveScriptChanged(m.Script));

        // В режиме «Обычный» гасим фон контентной области NavigationView в прозрачный,
        // чтобы окно было единым пятном подложки; в Mica/Acrylic возвращаем как было.
        messenger.Register<MainPage, BackdropChangedMessage>(
            this,
            (r, m) => r.OnBackdropChanged(m.NewBackdrop));
        ApplyContentBackgroundOverride(ReadSavedBackdropType());

        // Кнопка панели живёт в TitleBar главного окна: переключаем панель по сообщению.
        messenger.Register<MainPage, ToggleNavigationPaneMessage>(
            this,
            (r, m) => r.OnToggleNavigationPane());

        // Регистрируем глобальный обработчик Enter для снятия фокуса с текстовых полей ввода
        AddHandler(UIElement.KeyDownEvent, new Microsoft.UI.Xaml.Input.KeyEventHandler(OnGlobalKeyDown), handledEventsToo: true);

        // Боковые кнопки мыши ловим поверх дочерних контролов (handledEventsToo):
        // кнопки и поля помечают PointerPressed как handled ради своего Click,
        // без этого «назад» срабатывал бы только на пустых местах.
        RootGrid.AddHandler(
            UIElement.PointerPressedEvent,
            new Microsoft.UI.Xaml.Input.PointerEventHandler(RootGrid_PointerPressed),
            handledEventsToo: true);
    }

    /// <summary>
    /// Глобальный обработчик нажатия клавиш на уровне страницы.
    /// Автоматически снимает фокус с однострочных полей ввода при нажатии клавиши Enter.
    /// </summary>
    private void OnGlobalKeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Enter)
        {
            var focused = Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(this.XamlRoot) as UIElement;
            if (FocusHelper.IsTextInputElement(focused))
            {
                FocusHelper.ClearFocus(this.XamlRoot, RootGrid, _logService);
            }
        }
    }

    /// <summary>
    /// Глобальный обработчик нажатия указки (мыши/тача) на корневой контейнер приложения.
    /// Боковая кнопка «назад» (XButton1) работает как кнопка «Назад» в TitleBar
    /// и не зависит от фокуса полей ввода. Остальные нажатия снимают фокус
    /// с текстовых полей ввода при клике на свободную область.
    /// </summary>
    private void RootGrid_PointerPressed(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        PointerUpdateKind updateKind = e.GetCurrentPoint(RootGrid).Properties.PointerUpdateKind;
        if (ShouldNavigateBackOnPointerUpdate(updateKind, _navigationService.CanGoBack))
        {
            e.Handled = true;
            _logService.Write(
                "ui.navigation.mouse_back_pressed",
                LogLevel.Debug,
                LogStatus.Changed,
                "Нажата боковая кнопка мыши «назад», выполнен возврат по истории навигации",
                source: SourceName,
                properties: LogProps
                    .Create("Control", "Mouse")
                    .With("Reason", "XButton1"));
            _navigationService.GoBack();
            return;
        }

        var originalSource = e.OriginalSource as DependencyObject;
        if (!FocusHelper.IsInsideTextInputElement(originalSource))
        {
            FocusHelper.ClearFocus(this.XamlRoot, RootGrid, _logService);
        }
    }

    /// <summary>
    /// Чистое решение о навигации назад по кнопкам указки.
    /// Возврат — только по нажатию XButton1 при непустой истории навигации;
    /// отпускание и остальные кнопки указателя навигацию не запускают.
    /// Вперёд (XButton2) не поддерживается: в INavigationService нет стека вперёд.
    /// </summary>
    private static bool ShouldNavigateBackOnPointerUpdate(PointerUpdateKind updateKind, bool canGoBack)
    {
        return updateKind == PointerUpdateKind.XButton1Pressed && canGoBack;
    }

    /// <summary>
    /// Вызывается при загрузке боковой панели навигации.
    /// Переводит стандартную кнопку настроек и инициализирует ViewModel.
    /// </summary>
    private void NavView_Loaded(object sender, RoutedEventArgs e)
    {
        if (NavView.SettingsItem is NavigationViewItem settingsItem)
        {
            settingsItem.Content = "Настройки";
            var autoName = "Настройки";
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(
                settingsItem, autoName);
            ToolTipService.SetToolTip(settingsItem, "Настройки");
        }

        PopulateDynamicNavItems();

        if (ViewModel.InitializeCommand.CanExecute(null))
        {
            ViewModel.InitializeCommand.Execute(null);
        }

        // Устанавливаем начальное состояние видимости разделителя на основе состояния панели
        HomeSeparator.Visibility = NavView.IsPaneOpen ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>
    /// Динамическое наполнение подменю боковой панели всеми зарегистрированными скриптами из реестра ScriptRegistry.
    /// </summary>
    private void PopulateDynamicNavItems()
    {
        var scripts = _scriptRegistry.Scripts;

        PopulateCategoryGroup(NavItemVideo, AppConstants.ScriptCategory.Video, scripts);
        PopulateCategoryGroup(NavItemAudio, AppConstants.ScriptCategory.Audio, scripts);
        PopulateCategoryGroup(NavItemContainers, AppConstants.ScriptCategory.Containers, scripts);
        PopulateCategoryGroup(NavItemSubtitles, AppConstants.ScriptCategory.Subtitles, scripts);
        PopulateCategoryGroup(NavItemNetwork, AppConstants.ScriptCategory.Network, scripts);

        if (NavItemTools != null)
        {
            NavItemTools.MenuItems.Clear();

            var timingCalcItem = new NavigationViewItem
            {
                Content = "Калькулятор сдвига",
                Tag = "tool:timing_calculator",
                Icon = new FontIcon
                {
                    Glyph = AppConstants.ScriptIcons.Calculator,
                    FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Segoe Fluent Icons")
                }
            };
            NavItemTools.MenuItems.Add(timingCalcItem);

            var toolScripts = scripts.Where(s => s.Category.Equals(AppConstants.ScriptCategory.Tools, StringComparison.OrdinalIgnoreCase));
            foreach (var script in toolScripts)
            {
                var item = new NavigationViewItem
                {
                    Content = script.Name,
                    Tag = $"script:{script.Name}",
                    Icon = new FontIcon
                    {
                        Glyph = script.IconName,
                        FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Segoe Fluent Icons")
                    }
                };
                NavItemTools.MenuItems.Add(item);
            }
        }
    }

    private static void PopulateCategoryGroup(NavigationViewItem? categoryNavHost, string categoryName, List<AbstractScript> scripts)
    {
        if (categoryNavHost == null) return;

        var categoryScripts = scripts.Where(s => s.Category.Equals(categoryName, StringComparison.OrdinalIgnoreCase)).ToList();

        categoryNavHost.MenuItems.Clear();

        foreach (var script in categoryScripts)
        {
            var item = new NavigationViewItem
            {
                Content = script.Name,
                Tag = $"script:{script.Name}",
                Icon = new FontIcon
                {
                    Glyph = script.IconName,
                    FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Segoe Fluent Icons")
                }
            };

            categoryNavHost.MenuItems.Add(item);
        }
    }

    /// <summary>
    /// Обработчик переключения элементов меню боковой панели.
    /// Транслирует UI-событие выбора в команду навигации во ViewModel.
    /// </summary>
    private void NavView_SelectionChanged(
        NavigationView sender,
        NavigationViewSelectionChangedEventArgs args)
    {
        if (_isSyncingNavigation) return;

        if (args.IsSettingsSelected)
        {
            if (ViewModel.NavigateCommand.CanExecute("settings"))
            {
                ViewModel.NavigateCommand.Execute("settings");
            }
            return;
        }

        if (args.SelectedItemContainer is NavigationViewItem selectedItem)
        {
            string? tag = selectedItem.Tag?.ToString();

            // NavigationView может доставить событие выделения уже после снятия флага
            // синхронизации. Если это наше собственное программное выделение, навигацию
            // повторять нельзя: иначе возникает цикл переходов между WorkPanel и меню.
            if (tag != null && string.Equals(tag, _expectedSelectionTag, StringComparison.Ordinal))
            {
                _expectedSelectionTag = null;
                return;
            }

            _expectedSelectionTag = null;

            if (tag != null)
            {
                // Запоминаем целевой скрипт: событие Navigated приходит раньше,
                // чем страница применяет новый скрипт, и читать состояние страницы там рано.
                _workPanelTargetTag = tag.StartsWith("script:", StringComparison.Ordinal)
                    ? tag
                    : null;

                if (ViewModel.NavigateCommand.CanExecute(tag))
                {
                    ViewModel.NavigateCommand.Execute(tag);
                }
            }
        }
    }

    /// <summary>
    /// Синхронизирует выбранный пункт в NavigationView при навигации через INavigationService.
    /// Предотвращает рассинхронизацию меню при программных редиректах.
    /// </summary>
    private void OnNavigationServiceNavigated(
        object? sender,
        string pageTypeName)
    {
        bool isWorkPanel = pageTypeName == nameof(WorkPanel);

        string? targetTag = pageTypeName switch
        {
            nameof(HomePage) => "home",
            nameof(TimingCalculatorPage) => "tool:timing_calculator",
            nameof(SettingsPage) => "settings",
            nameof(LogPage) => "logs",
            nameof(DependencySetupPage) => "dependencies",
            // Для рабочей панели используем целевой тег выбранного пункта меню:
            // состояние страницы в момент события еще не применено.
            nameof(WorkPanel) => _workPanelTargetTag ?? GetActiveScriptTag(),
            _ => null
        };

        if (!isWorkPanel)
        {
            _workPanelTargetTag = null;
        }

        _logService.Write(
            "ui.navigation.changed",
            LogLevel.Debug,
            LogStatus.Changed,
            $"Открыта страница {ResolvePageTitle(pageTypeName)}",
            source: SourceName,
            properties: LogProps
                .Create("Page", LogRedactor.ReadableMachineValue(pageTypeName))
                .With("TargetTag", targetTag is null ? null : LogRedactor.ReadableMachineValue(targetTag)));

        // Если целевой тег известен (переход из меню), синхронизируем выделение сразу.
        // При переходе с домашней страницы выделение выставит событие активного
        // скрипта уже с применённым состоянием страницы.
        if (targetTag == null)
        {
            return;
        }

        if (!isWorkPanel || _workPanelTargetTag != null)
        {
            SyncNavigationSelection(targetTag);
        }

        UpdateHeader(targetTag);
    }

    /// <summary>
    /// Возвращает пользовательское название страницы вместо внутреннего имени типа.
    /// В журнал попадает читаемое название, а машинное имя типа остаётся в свойстве Page.
    /// </summary>
    /// <param name="pageTypeName">Имя типа страницы, полученное от INavigationService.</param>
    private static string ResolvePageTitle(string pageTypeName)
    {
        return pageTypeName switch
        {
            nameof(HomePage) => "Главная",
            nameof(LogPage) => "Журнал",
            nameof(SettingsPage) => "Настройки",
            nameof(DependencySetupPage) => "Компоненты",
            nameof(WorkPanel) => "Панель обработки",
            nameof(TimingCalculatorPage) => "Калькулятор сдвига",
            _ => pageTypeName
        };
    }

    /// <summary>
    /// Возвращает навигационный тег для активного в данный момент скрипта.
    /// </summary>
    private string? GetActiveScriptTag()
    {
        if (ContentFrame.Content is WorkPanel workPanel)
        {
            if (workPanel.HasViewModel)
            {
                var script = workPanel.ViewModel.ActiveScript;
                if (script != null)
                {
                    return ViewModel.GetTagForScriptName(script.Name);
                }
            }
        }
        else if (ContentFrame.Content is not null)
        {
            _logService.Write(
                "ui.navigation.unexpected_content",
                LogLevel.Warning,
                LogStatus.Skipped,
                "Содержимое рабочей области не является панелью обработки, пункт меню не синхронизирован",
                source: SourceName,
                properties: LogProps
                    .Create("Page", LogRedactor.ReadableMachineValue(ContentFrame.Content.GetType().Name))
                    .With("ErrorCode", "UNEXPECTED_NAV_CONTENT"));
        }

        return null;
    }

    /// <summary>
    /// Обновляет текстовый заголовок и подзаголовок в верхней панели.
    /// </summary>
    private void UpdateHeader(string targetTag)
    {
        if (targetTag == "home")
        {
            ViewModel.HeaderTitle = "KTools";
            ViewModel.HeaderSubtitle =
                "Ваш персональный набор инструментов для обработки медиа";
        }
        else if (targetTag == "tool:timing_calculator")
        {
            ViewModel.HeaderTitle = "Калькулятор сдвига";
            ViewModel.HeaderSubtitle =
                "Расчет разницы во времени между двумя таймингами для корректировки сдвига аудио и субтитров";
        }
        else if (targetTag == "settings")
        {
            ViewModel.HeaderTitle = "Настройки";
            ViewModel.HeaderSubtitle =
                "Общие параметры и конфигурация приложения";
        }
        else if (targetTag == "logs")
        {
            ViewModel.HeaderTitle = "Логи";
            ViewModel.HeaderSubtitle =
                "Просмотр журналов выполнения и сообщений в реальном времени";
        }
        else if (targetTag == "dependencies")
        {
            ViewModel.HeaderTitle = "Компоненты";
            ViewModel.HeaderSubtitle =
                "Установка, обновление и удаление внешних бинарных утилит";
        }
        else if (targetTag.StartsWith("script:"))
        {
            if (ContentFrame.Content is WorkPanel workPanel && workPanel.HasViewModel)
            {
                var script = workPanel.ViewModel.ActiveScript;
                if (script != null)
                {
                    ViewModel.HeaderTitle = script.Name;
                    ViewModel.HeaderSubtitle = script.Description;
                }
            }
        }
    }

    /// <summary>
    /// Рекурсивно ищет элемент NavigationViewItem по строковому тегу.
    /// </summary>
    private NavigationViewItem? FindNavItemByTag(System.Collections.IEnumerable items, string tag)
    {
        foreach (var obj in items)
        {
            if (obj is NavigationViewItem item)
            {
                if (item.Tag?.ToString() == tag)
                {
                    return item;
                }

                var subItem = FindNavItemByTag(item.MenuItems, tag);
                if (subItem != null)
                {
                    if (NavView.IsPaneOpen)
                    {
                        item.IsExpanded = true; // Раскрываем только если панель открыта
                    }
                    return subItem;
                }
            }
        }
        return null;
    }

    /// <summary>
    /// Вызывается при получении сообщения об инициализации активного скрипта.
    /// Выполняет синхронизацию выделенного элемента в NavigationView.
    /// </summary>
    private void OnActiveScriptChanged(AbstractScript script)
    {
        string? targetTag = ViewModel.GetTagForScriptName(script.Name);
        if (targetTag != null)
        {
            SyncNavigationSelection(targetTag);
        }
    }

    /// <summary>
    /// Применяет переопределение фона контентной области под режим backdrop.
    /// </summary>
    private void OnBackdropChanged(string backdropType)
    {
        DispatcherQueue.TryEnqueue(() => ApplyContentBackgroundOverride(backdropType));
    }

    /// <summary>
    /// Считывает сохранённый тип фона из настроек.
    /// </summary>
    private string ReadSavedBackdropType()
    {
        try
        {
            return _settingsManager.BackdropType;
        }
        catch (Exception ex)
        {
            _logService.Write(
                "ui.backdrop.read_failed",
                LogLevel.Warning,
                LogStatus.PartiallySucceeded,
                "Сохранённый тип фона не прочитан, переопределение контентной области не применено",
                ex,
                SourceName,
                properties: LogProps
                    .Create("Stage", "backdrop")
                    .With("ErrorCode", "BACKDROP_READ_FAILED"));
            return "Mica";
        }
    }

    /// <summary>
    /// В режиме «Обычный» задаёт контентной области NavigationView прозрачный фон,
    /// чтобы панель, тайтлбар и контент были единым пятном подложки окна.
    /// В режимах Mica/Acrylic переопределение снимается и действует шаблон по умолчанию.
    /// </summary>
    private void ApplyContentBackgroundOverride(string? backdropType)
    {
        if (NavView == null)
        {
            return;
        }

        if (Core.SolidBackdropTheme.RequiresContentBackgroundOverride(backdropType))
        {
            NavView.Resources["NavigationViewContentBackground"] =
                new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent);
        }
        else
        {
            NavView.Resources.Remove("NavigationViewContentBackground");
        }
    }

    /// <summary>
    /// Синхронизирует выделенный элемент в NavigationView с указанным тегом.
    /// Учитывает состояние открытости панели для предотвращения
    /// нежелательных Flyout.
    /// </summary>
    private void SyncNavigationSelection(string? targetTag)
    {
        if (targetTag == null) return;

        // Если это тег скрипта, сохраняем его как ожидающий
        if (targetTag.StartsWith("script:"))
        {
            _pendingScriptTag = targetTag;
        }
        else
        {
            _pendingScriptTag = null;
        }

        _isSyncingNavigation = true;
        try
        {
            if (targetTag == "settings")
            {
                NavView.SelectedItem = NavView.SettingsItem;
                _expectedSelectionTag = null;
            }
            else
            {
                var item = FindNavItemByTag(NavView.MenuItems, targetTag)
                    ?? FindNavItemByTag(NavView.FooterMenuItems, targetTag);

                if (item != null)
                {
                    var parentItem = FindParentItemForChildTag(
                        NavView.MenuItems,
                        targetTag);

                    if (parentItem != null && NavView.IsPaneOpen)
                    {
                        parentItem.IsExpanded = true;
                    }

                    // Помечаем тег, чтобы событие выделения, пришедшее уже после
                    // снятия флага синхронизации, не запускало повторную навигацию.
                    _expectedSelectionTag = targetTag;
                    NavView.SelectedItem = item;
                }
            }
        }
        finally
        {
            _isSyncingNavigation = false;
        }
    }

    /// <summary>
    /// Рекурсивно находит родительский элемент NavigationViewItem 
    /// для дочернего тега.
    /// </summary>
    private NavigationViewItem? FindParentItemForChildTag(
        System.Collections.IEnumerable items,
        string childTag)
    {
        foreach (var obj in items)
        {
            if (obj is NavigationViewItem item)
            {
                // Проверяем непосредственных детей
                foreach (var subObj in item.MenuItems)
                {
                    if (subObj is NavigationViewItem subItem &&
                        subItem.Tag?.ToString() == childTag)
                    {
                        return item;
                    }
                }

                // Рекурсивно проверяем более глубокие уровни
                var parent = FindParentItemForChildTag(
                    item.MenuItems,
                    childTag);
                if (parent != null)
                {
                    return parent;
                }
            }
        }
        return null;
    }

    /// <summary>
    /// Вызывается перед началом открытия боковой панели.
    /// Синхронизирует выделение и раскрывает категорию, если был выбран скрипт.
    /// </summary>
    private void NavView_PaneOpened(NavigationView sender, object args)
    {
        if (_pendingScriptTag != null)
        {
            var parentItem = FindParentItemForChildTag(
                NavView.MenuItems,
                _pendingScriptTag);

            if (parentItem != null)
            {
                _isSyncingNavigation = true;
                try
                {
                    parentItem.IsExpanded = true;
                }
                finally
                {
                    _isSyncingNavigation = false;
                }
            }
        }
    }

    /// <summary>
    /// Вызывается после полного закрытия боковой панели.
    /// </summary>
    private void NavView_PaneClosed(NavigationView sender, object args)
    {
        // В свернутом режиме не требуется программно менять SelectedItem, 
        // так как NavigationView автоматически проецирует выделение дочернего
        // элемента на родительскую категорию.
    }

    /// <summary>
    /// Вызывается в самом начале процесса открытия боковой панели (до начала анимации).
    /// Мгновенно скрывает разделитель под иконкой домашней страницы.
    /// </summary>
    private void NavView_PaneOpening(NavigationView sender, object args)
    {
        HomeSeparator.Visibility = Visibility.Collapsed;
    }

    /// <summary>
    /// Вызывается в самом начале процесса закрытия боковой панели (до начала анимации).
    /// Мгновенно показывает разделитель под иконкой домашней страницы.
    /// </summary>
    private void NavView_PaneClosing(NavigationView sender, object args)
    {
        HomeSeparator.Visibility = Visibility.Visible;
    }

    /// <summary>
    /// Переключает боковую панель по запросу кнопки панели в TitleBar главного окна.
    /// Маршалится в UI-поток: сообщение может прийти вне потока интерфейса.
    /// </summary>
    private void OnToggleNavigationPane()
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            NavView.IsPaneOpen = !NavView.IsPaneOpen;
        });
    }

    /// <summary>
    /// Смоук-проба (tools/smoke.py, шаг home-nav): выбирает пункт бокового меню по тегу
    /// так же, как клик пользователя, — через штатное выделение NavigationView,
    /// которое поднимает NavView_SelectionChanged.
    /// </summary>
    /// <param name="tag">Тег пункта: home, logs, dependencies, tool:timing_calculator или script:&lt;имя&gt;.</param>
    /// <returns>True — пункт найден и выделен.</returns>
    internal bool SelectNavItemForSelfTest(string tag)
    {
        if (string.IsNullOrEmpty(tag))
        {
            return false;
        }

        NavigationViewItem? item = FindNavItemByTag(NavView.MenuItems, tag)
            ?? FindNavItemByTag(NavView.FooterMenuItems, tag);
        if (item is null)
        {
            return false;
        }

        NavigationViewItem? parentItem = FindParentItemForChildTag(NavView.MenuItems, tag);
        if (parentItem is not null && NavView.IsPaneOpen)
        {
            parentItem.IsExpanded = true;
        }

        NavView.SelectedItem = item;
        return true;
    }

    /// <summary>
    /// Смоук-проба (шаг home-nav): фактический текст видимого заголовка шапки.
    /// </summary>
    internal string HeaderTitleTextForSelfTest => HeaderTitle.Text;

    /// <summary>
    /// Смоук-проба (шаг home-nav): имя типа страницы, открытой в области содержимого.
    /// </summary>
    internal string ContentPageNameForSelfTest =>
        ContentFrame.Content?.GetType().Name ?? "нет страницы";

    /// <summary>
    /// Смоук-хук (tools/smoke.py, шаг settings-page): выбирает встроенный пункт
    /// «Настройки» в NavigationView тем же путём, что и пользователь, — выделением,
    /// которое поднимает NavView_SelectionChanged с признаком выбора настроек.
    /// </summary>
    /// <returns>True — пункт настроек найден и выделен.</returns>
    internal bool SelectSettingsForSelfTest()
    {
        if (NavView.SettingsItem is not NavigationViewItem)
        {
            return false;
        }

        NavView.SelectedItem = NavView.SettingsItem;
        return true;
    }

    /// <summary>
    /// Публичный метод для внешней навигации к домашней странице (для совместимости).
    /// </summary>
    public void NavigateToHomeExternally()
    {
        NavView.SelectedItem = NavItemHome;
    }

    /// <summary>
    /// Публичный метод для внешней навигации к странице зависимостей (для совместимости).
    /// </summary>
    public void NavigateToDependenciesExternally()
    {
        NavView.SelectedItem = NavItemDependencies;
    }
}
