// -*- coding: utf-8 -*-
using KTools_App.Core;
using KTools_App.Diagnostics;
using KTools_App.Services.Contracts;
using KTools_App.ViewModels;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace KTools_App.UI.Pages;

/// <summary>
/// Класс логики (Code-Behind) для страницы настроек SettingsPage.
/// Инициализирует биндинги к SettingsViewModel и обрабатывает выбор папки логов.
/// </summary>
public partial class SettingsPage : Page
{
    private const string SourceName = nameof(SettingsPage);
    private static readonly TimeSpan HelpFlyoutRebuildDelay = TimeSpan.FromMilliseconds(400);

    private ISettingsManager _settingsManager = null!;
    private IDialogService _dialogService = null!;
    private ILogService _logService = null!;

    private List<TemplateItem> _searchTemplates = new();
    private List<TemplateItem> _replaceTemplates = new();
    private DispatcherTimer? _helpFlyoutRebuildTimer;
    private bool _scrollToUpdatesPending;
    private bool _templatesRefreshQueued;

    /// <summary>
    /// Предоставляет доступ к модели представления страницы настроек.
    /// </summary>
    public SettingsViewModel ViewModel { get; private set; } = null!;

    /// <summary>
    /// Инициализирует новый экземпляр SettingsPage. Зависимости и модель
    /// представления приходят из параметра навигации в <see cref="OnNavigatedTo"/>:
    /// страница создаётся фреймом WinUI без конструктора с параметрами.
    /// </summary>
    public SettingsPage()
    {
        InitializeComponent();
        this.Loaded += SettingsPage_Loaded;

        // Сброс фокуса только при клике по свободной области страницы.
        // OriginalSource клика в поле ввода — внутренний элемент шаблона TextBox,
        // поэтому проверяем всё визуальное дерево вверх, иначе поле сразу теряло бы фокус.
        this.PointerPressed += (s, e) =>
        {
            if (FocusHelper.IsInsideTextInputElement(e.OriginalSource as DependencyObject))
            {
                return;
            }

            this.IsTabStop = true;
            this.Focus(FocusState.Programmatic);
        };
    }

    private void SettingsPage_Loaded(object sender, RoutedEventArgs e)
    {
        if (_scrollToUpdatesPending)
        {
            _scrollToUpdatesPending = false;
            UpdatesSection.StartBringIntoView(new BringIntoViewOptions
            {
                VerticalAlignmentRatio = 0.0
            });
        }

        QueueTemplatesRefresh();
    }

    /// <summary>
    /// Откладывает построение строк шаблонов за пределы перехода навигации:
    /// Frame.Navigate завершается и анимация стартует до тяжёлой работы,
    /// поэтому затуп между кликом и появлением страницы исчезает.
    /// </summary>
    private void QueueTemplatesRefresh()
    {
        if (_templatesRefreshQueued)
        {
            return;
        }

        _templatesRefreshQueued = true;
        bool enqueued = DispatcherQueue.TryEnqueue(
            Microsoft.UI.Dispatching.DispatcherQueuePriority.Low,
            () =>
            {
                _templatesRefreshQueued = false;
                if (!IsLoaded)
                {
                    return;
                }

                LoadTemplatesUI();
            });

        if (!enqueued)
        {
            _templatesRefreshQueued = false;
            LoadTemplatesUI();
        }
    }

    /// <summary>
    /// Вызывается при навигации на страницу настроек.
    /// Запоминает запрос скролла к блоку обновлений: сам скролл выполняется
    /// в Loaded, поэтому одноразовая подписка не накапливается при кэшировании.
    /// </summary>
    protected override void OnNavigatedTo(Microsoft.UI.Xaml.Navigation.NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (e.Parameter is PageNavigationParameter navigation)
        {
            ViewModel = navigation.Context.SettingsViewModel;
            _settingsManager = navigation.Context.SettingsManager;
            _dialogService = navigation.Context.DialogService;
            _logService = navigation.Context.LogService;
            if (navigation.Payload is string action && action == "scroll_to_updates")
            {
                _scrollToUpdatesPending = true;
            }
        }
    }

    /// <summary>
    /// Обработчик клика по кнопке выбора директории для логов.
    /// Диалог создаётся внутри процесса приложения по WindowId главного окна.
    /// </summary>
    private void BrowseLogDirButton_Click(object sender, RoutedEventArgs e)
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
                var folderPicker = new Microsoft.Windows.Storage.Pickers.FolderPicker(windowId)
                {
                    SuggestedStartLocation = Microsoft.Windows.Storage.Pickers.PickerLocationId.ComputerFolder
                };

                var folder = await folderPicker.PickSingleFolderAsync();
                if (folder != null)
                {
                    PersistenceResult result = ViewModel.SetLogDirectory(folder.Path);
                    if (result.IsSuccess && result.Persisted)
                    {
                        await _dialogService.ShowMessageAsync(
                            "Каталог сохранён",
                            PersistenceSummaries.NextLaunchOnly);
                        return;
                    }

                    await _dialogService.ShowMessageAsync(
                        "Каталог не сохранён",
                        $"{PersistenceSummaries.NextLaunchLost} Код ошибки: {result.ErrorCode}. {result.UserSummary}");
                }
            }
            catch (Exception ex)
            {
                _logService.Write("ui.settings.log_directory_picker_failed", LogLevel.Warning, LogStatus.Failed, "Каталог журналирования не выбран", ex, nameof(SettingsPage), properties: LogProps.Create("ErrorCode", "LOG_DIRECTORY_PICKER_FAILED"));
                await _dialogService.ShowMessageAsync(
                    "Ошибка выбора директории",
                    "Не удалось открыть окно выбора папки. Подробности записаны в журнал.");
            }
        });
    }

    private static string CleanDescription(string desc)
    {
        if (string.IsNullOrEmpty(desc)) return string.Empty;
        var result = desc.Trim();
        if (result.StartsWith("—"))
        {
            result = result.Substring(1).Trim();
        }
        else if (result.StartsWith("-"))
        {
            result = result.Substring(1).Trim();
        }
        return result;
    }

    private void LoadTemplatesUI()
    {
        // Менеджер отдаёт глубокую копию: правки идут в локальный рабочий список,
        // а в настройки попадают только явной фиксацией с проверкой PersistenceResult.
        _searchTemplates = _settingsManager.SearchTemplates;
        _replaceTemplates = _settingsManager.ReplaceTemplates;

        SearchTemplatesContainer.Children.Clear();
        foreach (TemplateItem item in _searchTemplates)
        {
            item.Description = CleanDescription(item.Description);
            SearchTemplatesContainer.Children.Add(CreateTemplateRow(item, true));
        }

        ReplaceTemplatesContainer.Children.Clear();
        foreach (TemplateItem item in _replaceTemplates)
        {
            item.Description = CleanDescription(item.Description);
            ReplaceTemplatesContainer.Children.Add(CreateTemplateRow(item, false));
        }

        UpdateHelpFlyouts();
    }

    /// <summary>
    /// Фиксирует отложенные правки шаблонов одной записью и проверяет подтверждение диска.
    /// Вызывается при потере фокуса полем шаблона, а не на каждый keystroke.
    /// Дополнительный SaveSettings не выполняется: SetSetting сам фиксирует на диск
    /// (или планирует одну отложенную запись), поэтому правка не вызывает двойной fsync.
    /// </summary>
    /// <param name="isSearch">Шаблоны поиска (true) или шаблоны замены (false).</param>
    private void PersistTemplates(bool isSearch)
    {
        string key = isSearch ? "SearchTemplates" : "ReplaceTemplates";
        List<TemplateItem> working = isSearch ? _searchTemplates : _replaceTemplates;

        PersistenceResult result = PersistenceResult.Normalize(
            _settingsManager.SetSetting("General", key, working));

        // Пользовательской обратной связи на странице нет: успешная и отложенная
        // запись молчат, о несохранении сообщает только журнал.
        if (result.IsSuccess && result.Persisted)
        {
            return;
        }

        if (result.IsPending)
        {
            return;
        }

        ReportTemplateCommitFailure(key, result);
    }

    private void ReportTemplateCommitFailure(string key, PersistenceResult result)
    {
        _logService.Write(SettingsEventIds.DefaultsDeferred, LogLevel.Warning, LogStatus.Changed, $"Шаблон применён только в текущем сеансе: настройка {LogRedactor.CompactSafeToken(key)} не сохранена", source: SourceName, properties: LogProps.Create("Key", LogRedactor.CompactSafeToken(key)).With("Persisted", false).With("ErrorCode", result.ErrorCode));
    }

    private FrameworkElement CreateTemplateRow(TemplateItem item, bool isSearch)
    {
        var rowGrid = new Grid { HorizontalAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(0, 2, 0, 2) };
        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(250) }); // Шаблон
        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) }); // Описание
        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); // Кнопка удаления

        var patternBox = new TextBox
        {
            Text = item.Pattern,
            PlaceholderText = isSearch ? "Шаблон (например, \\d+)" : "Шаблон (например, $1 или ${num})",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Height = 32,
            Margin = new Thickness(0, 0, 8, 0)
        };
        patternBox.TextChanged += (s, e) =>
        {
            item.Pattern = patternBox.Text;
            ScheduleHelpFlyoutRebuild();
        };
        patternBox.LostFocus += (s, e) => PersistTemplates(isSearch);
        Grid.SetColumn(patternBox, 0);
        rowGrid.Children.Add(patternBox);

        var descBox = new TextBox
        {
            Text = item.Description,
            PlaceholderText = "Описание (например, поиск серии)",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Height = 32,
            Margin = new Thickness(0, 0, 8, 0)
        };
        descBox.TextChanged += (s, e) =>
        {
            item.Description = CleanDescription(descBox.Text);
            ScheduleHelpFlyoutRebuild();
        };
        descBox.LostFocus += (s, e) => PersistTemplates(isSearch);
        Grid.SetColumn(descBox, 1);
        rowGrid.Children.Add(descBox);

        var deleteBtn = new Button
        {
            Content = new FontIcon { Glyph = "\uE74D", FontSize = 12 },
            Style = (Style)Application.Current.Resources["DefaultButtonStyle"],
            Width = 32,
            Height = 32,
            Padding = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center
        };
        deleteBtn.Click += (s, e) =>
        {
            if (isSearch)
            {
                _searchTemplates.Remove(item);
            }
            else
            {
                _replaceTemplates.Remove(item);
            }

            PersistTemplates(isSearch);
            LoadTemplatesUI();
        };
        Grid.SetColumn(deleteBtn, 2);
        rowGrid.Children.Add(deleteBtn);

        return rowGrid;
    }

    private void AddSearchTemplate_Click(object sender, RoutedEventArgs e)
    {
        _searchTemplates.Add(new TemplateItem { Pattern = "", Description = "" });
        PersistTemplates(true);
        LoadTemplatesUI();
    }

    private void AddReplaceTemplate_Click(object sender, RoutedEventArgs e)
    {
        _replaceTemplates.Add(new TemplateItem { Pattern = "", Description = "" });
        PersistTemplates(false);
        LoadTemplatesUI();
    }

    /// <summary>
    /// Откладывает перестроение всплывающих подсказок: полное дерево кнопок
    /// пересобирается один раз после паузы в наборе, а не на каждый keystroke.
    /// </summary>
    private void ScheduleHelpFlyoutRebuild()
    {
        if (_helpFlyoutRebuildTimer == null)
        {
            _helpFlyoutRebuildTimer = new DispatcherTimer { Interval = HelpFlyoutRebuildDelay };
            _helpFlyoutRebuildTimer.Tick += (s, e) =>
            {
                _helpFlyoutRebuildTimer.Stop();
                UpdateHelpFlyouts();
            };
        }

        _helpFlyoutRebuildTimer.Stop();
        _helpFlyoutRebuildTimer.Start();
    }

    private void UpdateHelpFlyouts()
    {
        if (SearchHelpButton != null) AttachSearchHelpFlyout(SearchHelpButton);
        if (ReplaceHelpButton != null) AttachReplaceHelpFlyout(ReplaceHelpButton);
    }

    /// <summary>
    /// Назначает кнопке лёгкую оболочку подсказки без содержимого: тяжёлое дерево
    /// кнопок шаблонов строится только при открытии подсказки, а не при каждой
    /// навигации на страницу.
    /// </summary>
    private void AttachSearchHelpFlyout(Button button)
    {
        var flyout = new Flyout { Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.BottomEdgeAlignedRight };
        flyout.Opening += (s, e) =>
        {
            flyout.Content = BuildHelpFlyoutContent(isSearch: true);
        };
        button.Flyout = flyout;
    }

    private void AttachReplaceHelpFlyout(Button button)
    {
        var flyout = new Flyout { Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.BottomEdgeAlignedRight };
        flyout.Opening += (s, e) =>
        {
            flyout.Content = BuildHelpFlyoutContent(isSearch: false);
        };
        button.Flyout = flyout;
    }

    /// <summary>
    /// Строит содержимое подсказки со списком шаблонов для копирования и вставки.
    /// Вызывается лениво при открытии подсказки.
    /// </summary>
    /// <param name="isSearch">Шаблоны поиска (true) или шаблоны замены (false).</param>
    private StackPanel BuildHelpFlyoutContent(bool isSearch)
    {
        var mainStack = new StackPanel { Spacing = 6, Width = 280 };

        // Безопасное получение ресурсов темы с проверкой типа
        Application.Current.Resources.TryGetValue("AccentTextFillColorPrimaryBrush", out var accentBrushObj);
        var accentBrush = accentBrushObj as Microsoft.UI.Xaml.Media.Brush;
        Application.Current.Resources.TryGetValue("TextFillColorSecondaryBrush", out var secondaryBrushObj);
        var secondaryBrush = secondaryBrushObj as Microsoft.UI.Xaml.Media.Brush;

        var title = new TextBlock
        {
            Text = isSearch ? "Шаблоны поиска" : "Переменные замены",
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            FontSize = 14,
            Margin = new Thickness(0, 0, 0, 4)
        };
        var desc = new TextBlock
        {
            Text = "Нажмите на шаблон, чтобы скопировать:",
            FontSize = 12,
            Margin = new Thickness(0, 0, 0, 8)
        };
        if (secondaryBrush != null) desc.Foreground = secondaryBrush;

        mainStack.Children.Add(title);
        mainStack.Children.Add(desc);

        List<TemplateItem> templates = isSearch ? _searchTemplates : _replaceTemplates;
        TextBox targetBox = isSearch ? RenameRegexSearchTextBox : RenameRegexReplaceTextBox;

        foreach (TemplateItem item in templates)
        {
            if (string.IsNullOrEmpty(item.Pattern)) continue;

            var rowGrid = new Grid { HorizontalAlignment = HorizontalAlignment.Stretch };
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var insertBtn = new Button
            {
                Content = new FontIcon { Glyph = "\uE710", FontSize = 10 },
                Width = 32,
                Height = 32,
                Margin = new Thickness(0, 0, 6, 0),
                Padding = new Thickness(0),
                VerticalAlignment = VerticalAlignment.Center
            };
            insertBtn.Click += (s, e) =>
            {
                targetBox.Text += item.Pattern;
                targetBox.Focus(FocusState.Programmatic);
            };
            Grid.SetColumn(insertBtn, 0);
            rowGrid.Children.Add(insertBtn);

            var btn = new Button
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Height = 32,
                VerticalAlignment = VerticalAlignment.Center
            };

            var btnGrid = new Grid { HorizontalAlignment = HorizontalAlignment.Stretch };
            var rowStack = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            var patternText = new TextBlock
            {
                Text = item.Pattern,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
            };
            if (accentBrush != null) patternText.Foreground = accentBrush;
            rowStack.Children.Add(patternText);
            rowStack.Children.Add(new TextBlock { Text = string.IsNullOrEmpty(item.Description) ? "" : $"— {CleanDescription(item.Description)}", FontSize = 12 });

            var copiedText = new TextBlock
            {
                Text = "Скопировано!",
                FontSize = 12,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Visibility = Visibility.Collapsed
            };
            if (accentBrush != null) copiedText.Foreground = accentBrush;

            btnGrid.Children.Add(rowStack);
            btnGrid.Children.Add(copiedText);
            btn.Content = btnGrid;

            btn.Click += (s, e) =>
            {
                var dataPackage = new Windows.ApplicationModel.DataTransfer.DataPackage();
                dataPackage.SetText(item.Pattern);
                Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(dataPackage);

                rowStack.Opacity = 0;
                copiedText.Visibility = Visibility.Visible;

                var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
                timer.Tick += (s2, ev) =>
                {
                    copiedText.Visibility = Visibility.Collapsed;
                    rowStack.Opacity = 1;
                    timer.Stop();
                };
                timer.Start();
            };

            Grid.SetColumn(btn, 1);
            rowGrid.Children.Add(btn);

            mainStack.Children.Add(rowGrid);
        }

        return mainStack;
    }

    /// <summary>
    /// Смоук-хук (tools/smoke.py, шаг settings-page): находит тумблер страницы
    /// по имени элемента из XAML, чтобы прогон мог переключить его как пользователь.
    /// </summary>
    /// <param name="name">Имя элемента x:Name.</param>
    /// <returns>Тумблер или null, если имя не относится к проверяемым контролам.</returns>
    internal ToggleSwitch? FindToggleSwitchForSelfTest(string name) => name switch
    {
        nameof(OverwriteToggle) => OverwriteToggle,
        nameof(ClearListToggle) => ClearListToggle,
        nameof(ContextMenuToggle) => ContextMenuToggle,
        nameof(EnableParallelToggle) => EnableParallelToggle,
        nameof(EnableParallelDemuxToggle) => EnableParallelDemuxToggle,
        nameof(AutoSubfolderToggle) => AutoSubfolderToggle,
        nameof(RenameRegexToggle) => RenameRegexToggle,
        nameof(RenameUseRegexToggle) => RenameUseRegexToggle,
        nameof(ShowFrameRateBadgeToggle) => ShowFrameRateBadgeToggle,
        nameof(ShowFrameModeBadgeToggle) => ShowFrameModeBadgeToggle,
        nameof(ShowLogsTabToggle) => ShowLogsTabToggle,
        nameof(AutoCheckUpdatesToggle) => AutoCheckUpdatesToggle,
        nameof(IncludePreReleasesToggle) => IncludePreReleasesToggle,
        nameof(ShowWhatsNewToggle) => ShowWhatsNewToggle,
        _ => null
    };

    /// <summary>
    /// Смоук-хук (tools/smoke.py, шаг settings-page): находит слайдер страницы
    /// по имени элемента из XAML, чтобы прогон мог изменить его значение как пользователь.
    /// </summary>
    /// <param name="name">Имя элемента x:Name.</param>
    /// <returns>Слайдер или null, если имя не относится к проверяемым контролам.</returns>
    internal Slider? FindSliderForSelfTest(string name) => name switch
    {
        nameof(ParallelSlider) => ParallelSlider,
        nameof(ParallelDemuxSlider) => ParallelDemuxSlider,
        _ => null
    };

    /// <summary>
    /// Смоук-хук (шаг settings-fields): находит текстовое поле страницы
    /// по имени элемента из XAML, чтобы прогон мог ввести значение как пользователь.
    /// </summary>
    /// <param name="name">Имя элемента x:Name.</param>
    /// <returns>Поле ввода или null, если имя не относится к проверяемым полям.</returns>
    internal TextBox? FindTextBoxForSelfTest(string name) => name switch
    {
        nameof(SubfolderNameTextBox) => SubfolderNameTextBox,
        nameof(RenameRegexSearchTextBox) => RenameRegexSearchTextBox,
        nameof(RenameRegexReplaceTextBox) => RenameRegexReplaceTextBox,
        _ => null
    };

    /// <summary>
    /// Смоук-хук (шаг settings-fields): находит кнопку страницы по имени элемента
    /// из XAML, чтобы прогон мог нажать её штатным путём автоматизации.
    /// </summary>
    /// <param name="name">Имя элемента x:Name.</param>
    /// <returns>Кнопка или null, если имя не относится к проверяемым кнопкам.</returns>
    internal Button? FindButtonForSelfTest(string name) => name switch
    {
        nameof(AddSearchTemplateButton) => AddSearchTemplateButton,
        nameof(AddReplaceTemplateButton) => AddReplaceTemplateButton,
        _ => null
    };

    /// <summary>
    /// Смоук-хук (шаг settings-fields): контейнер строк шаблонов поиска или замены.
    /// </summary>
    /// <param name="isSearch">Шаблоны поиска (true) или шаблоны замены (false).</param>
    /// <returns>Панель строк шаблонов.</returns>
    internal StackPanel FindTemplateContainerForSelfTest(bool isSearch)
        => isSearch ? SearchTemplatesContainer : ReplaceTemplatesContainer;

    /// <summary>
    /// Смоук-хук (шаг settings-fields): проверяет, что строки обоих списков
    /// шаблонов уже построены отложенным LoadTemplatesUI и совпадают по числу
    /// с рабочими списками страницы и списками в настройках. До этой готовности
    /// кнопки добавления могли бы перезаписать настройку усечённым списком.
    /// </summary>
    /// <returns>Признак готовности обоих списков шаблонов.</returns>
    internal bool AreTemplatesReadyForSelfTest()
    {
        ISettingsManager settings = _settingsManager;
        return SearchTemplatesContainer.Children.Count == _searchTemplates.Count
            && _searchTemplates.Count == settings.SearchTemplates.Count
            && ReplaceTemplatesContainer.Children.Count == _replaceTemplates.Count
            && _replaceTemplates.Count == settings.ReplaceTemplates.Count;
    }

    /// <summary>
    /// Смоук-хук (шаг settings-fields): перестраивает строки шаблонов из настроек.
    /// Вызывается после восстановления содержимого списков в менеджере напрямую,
    /// чтобы локальные списки страницы соответствовали восстановленным настройкам.
    /// </summary>
    internal void ReloadTemplatesForSelfTest()
    {
        LoadTemplatesUI();
    }

    /// <summary>
    /// Смоук-хук (шаг settings-fields): ставит фокус в поле ввода страницы.
    /// </summary>
    /// <param name="name">Имя элемента x:Name.</param>
    /// <returns>Признак того, что поле найдено и приняло фокус.</returns>
    internal bool FocusSettingTextBoxForSelfTest(string name)
    {
        TextBox? textBox = FindTextBoxForSelfTest(name);
        return textBox is not null && textBox.Focus(FocusState.Programmatic);
    }

    /// <summary>
    /// Смоук-хук (шаг settings-fields): уводит фокус с поля ввода на саму страницу,
    /// поднимая настоящее событие потери фокуса с фиксацией значения привязкой.
    /// </summary>
    /// <returns>Признак того, что фокус принят.</returns>
    internal bool BlurSettingTextBoxForSelfTest()
    {
        IsTabStop = true;
        return Focus(FocusState.Programmatic);
    }

    /// <summary>
    /// Смоук-хук (шаг settings-fields): фиксирует текст поля тем же изменением
    /// свойства модели представления, что и двусторонняя привязка. Запасной путь,
    /// если окно прогона не принимает фокус.
    /// </summary>
    /// <param name="name">Имя элемента x:Name.</param>
    internal void CommitSettingTextBoxForSelfTest(string name)
    {
        switch (name)
        {
            case nameof(SubfolderNameTextBox):
                ViewModel.DefaultOutputSubfolder = SubfolderNameTextBox.Text;
                break;
            case nameof(RenameRegexSearchTextBox):
                ViewModel.RenameRegexSearch = RenameRegexSearchTextBox.Text;
                break;
            case nameof(RenameRegexReplaceTextBox):
                ViewModel.RenameRegexReplace = RenameRegexReplaceTextBox.Text;
                break;
        }
    }
}
