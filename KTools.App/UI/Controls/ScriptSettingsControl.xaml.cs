// -*- coding: utf-8 -*-
using CommunityToolkit.Mvvm.Messaging;
using CommunityToolkit.WinUI.Controls;

using KTools_App.Core;
using KTools_App.Encoders;
using KTools_App.Services.Contracts;
using KTools_App.ViewModels;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace KTools_App.UI.Controls;

/// <summary>
/// Класс автогенерации элементов управления параметрами скриптов на основе декларативной схемы настроек.
/// Полностью динамически выстраивает Fluent-интерфейс параметров и связывает их с SettingsManager.
/// Поддерживает горизонтальные вкладки (NavigationView) и раздельные карточки для подгрупп параметров.
/// </summary>
public sealed partial class ScriptSettingsControl : UserControl
{
    private readonly List<(SettingField Field, FrameworkElement Element)> _generatedElements = new();

    /// <summary>
    /// Индекс сгенерированных элементов по ключу поля: заменяет линейный поиск по
    /// _generatedElements на каждом обновлении видимости. При дублях ключей сохраняется
    /// первый добавленный элемент — как возвращал FirstOrDefault.
    /// </summary>
    private readonly Dictionary<string, (SettingField Field, FrameworkElement Element)> _elementsByKey = new(StringComparer.Ordinal);

    /// <summary>
    /// Кэш найденных дочерних контролов динамического поля по контейнеру.
    /// Обход визуального дерева создаёт COM-обёртки WinRT, поэтому для каждого
    /// контейнера он выполняется один раз до пересборки дерева настроек.
    /// </summary>
    private readonly Dictionary<FrameworkElement, DynamicFieldTargets> _dynamicFieldTargetsCache = new(ReferenceEqualityComparer.Instance);

    /// <summary>
    /// Дочерние контролы динамического поля, найденные обходом контейнера.
    /// Каждый вид контрола разрешается один раз и только тогда, когда он реально нужен.
    /// </summary>
    private sealed class DynamicFieldTargets
    {
        public TextBlock? Comment { get; set; }
        public ComboBox? Combo { get; set; }
        public NumberBox? NumberBox { get; set; }
        public bool Resolved { get; set; }
        public bool ComboResolved { get; set; }
        public bool NumberBoxResolved { get; set; }
    }

    private readonly Dictionary<string, string> _childFieldToParentExpanderKey = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, FrameworkElement> _groupContainers = new();
    private AbstractScript? _activeScript;
    private StackPanel? _previewPanel;
    private bool _isPreviewExpanded;

    public ScriptSettingsViewModel ViewModel { get; }
    private readonly ISettingsManager _settingsManager;
    private readonly IDialogService _dialogService;
    private readonly IWhisperModelManager? _whisperModelManager;
    private readonly IHardwareCapabilityCache? _hardwareCache;

    /// <summary>
    /// Поколение результатов пробы, при котором построено текущее дерево настроек.
    /// Расхождение с кэшем означает, что схема устарела и её нужно собрать заново.
    /// </summary>
    private int _builtCapabilityGeneration = -1;

    /// <summary>
    /// Признак, что проба аппаратных возможностей уже запрошена этим контролом:
    /// повторные запросы при каждой пересборке схемы не нужны.
    /// </summary>
    private bool _hardwareProbeRequested;

    private class GroupVisual
    {
        public StackPanel? GroupPanel { get; set; }
        public Border CardBorder { get; set; } = null!;
        public List<FrameworkElement> Elements { get; set; } = new();
    }
    private readonly List<GroupVisual> _groups = new();
    private bool _isInternalCheckBoxUpdate;
    private bool _isInternalNumberBoxUpdate;
    private static readonly Dictionary<string, string> _lastActiveTabs = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (Button ActionBtn, ProgressRing Ring, TextBlock PText, Button CancelBtn)> _whisperActionControls = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Источники отмены загрузок моделей Whisper по ключам (ишью #122).
    /// Токен пробрасывается в менеджер загрузки; кнопка отмены гасит его вместе с менеджером.
    /// </summary>
    private readonly Dictionary<string, CancellationTokenSource> _whisperDownloadSources = new(StringComparer.OrdinalIgnoreCase);
    private AbstractScript? _pendingBuildScript;
    private AbstractScript? _builtScript;

    /// <summary>
    /// Счётчик построений дерева настроек: растёт при каждой пересборке
    /// (смена энкодера, завершение пробы аппаратных возможностей).
    /// </summary>
    private int _settingsBuildCount;

    /// <summary>
    /// Страховка от повторной перестройки схемы внутри одного прохода обновления видимости.
    /// </summary>
    private bool _isSchemaRebuilding;

    /// <summary>
    /// Инициализирует контрол настроек скрипта зависимостями, переданными рабочей панелью.
    /// </summary>
    /// <param name="viewModel">Модель представления настроек скрипта.</param>
    /// <param name="settingsManager">Менеджер настроек приложения.</param>
    /// <param name="dialogService">Служба диалоговых окон.</param>
    /// <param name="whisperModelManager">Менеджер моделей распознавания речи (может отсутствовать).</param>
    /// <param name="hardwareCapabilityCache">Кэш аппаратных возможностей кодирования (может отсутствовать).</param>
    public ScriptSettingsControl(
        ScriptSettingsViewModel viewModel,
        ISettingsManager settingsManager,
        IDialogService dialogService,
        IWhisperModelManager? whisperModelManager,
        IHardwareCapabilityCache? hardwareCapabilityCache)
    {
        ViewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        _settingsManager = settingsManager ?? throw new ArgumentNullException(nameof(settingsManager));
        _dialogService = dialogService ?? throw new ArgumentNullException(nameof(dialogService));
        _whisperModelManager = whisperModelManager;
        _hardwareCache = hardwareCapabilityCache;

        InitializeComponent();

        if (_whisperModelManager != null)
        {
            _whisperModelManager.DownloadProgressChanged += OnWhisperDownloadProgressChanged;
            _whisperModelManager.DownloadCompleted += OnWhisperDownloadCompleted;
        }

        // Проба NVENC завершается в фоне уже после построения схемы настроек:
        // ранняя схема содержит только CPU и скрывает чужие поля. По сообщению
        // пересобираем интерфейс через штатный механизм смены набора ключей.
        RegisterMessenger();

        // Сброс фокуса только при клике по свободной области формы.
        // OriginalSource клика в поле ввода — внутренний элемент шаблона TextBox,
        // поэтому проверяем всё визуальное дерево вверх: иначе поле шаблона имени
        // сразу теряло бы фокус и печатать в нём было бы невозможно.
        this.PointerPressed += (s, e) =>
        {
            if (FocusHelper.IsInsideTextInputElement(e.OriginalSource as DependencyObject))
            {
                return;
            }

            this.IsTabStop = true;
            this.Focus(FocusState.Programmatic);
        };

        this.Unloaded += (s, e) =>
        {
            if (_activeScript != null)
            {
                _activeScript.FilesQueue.CollectionChanged -= OnFilesQueueCollectionChanged;
            }

            if (_whisperModelManager != null)
            {
                _whisperModelManager.DownloadProgressChanged -= OnWhisperDownloadProgressChanged;
                _whisperModelManager.DownloadCompleted -= OnWhisperDownloadCompleted;
            }

            // Без детерминированной отписки контрол оставался получателем
            // сообщений до сборки мусора (ишью #125).
            UnregisterMessenger();

            // Несохранённые правки фиксируются одним проходом при уходе со вкладки.
            ViewModel.FlushStaged();
        };

        // Страница может кэшироваться навигационным фреймом, поэтому после выгрузки
        // подписки восстанавливаются, а визуальное состояние кнопок синхронизируется заново.
        this.Loaded += (s, e) => RestoreSubscriptions();
    }

    /// <summary>
    /// Подписывается на сообщения мессенджера. Идемпотентно:
    /// перед подпиской снимает прежние, чтобы повторный Loaded не дублировал получателя.
    /// </summary>
    private void RegisterMessenger()
    {
        WeakReferenceMessenger.Default.UnregisterAll(this);
        WeakReferenceMessenger.Default.Register<ScriptSettingsControl, HardwareCapabilitiesChangedMessage>(
            this,
            (r, m) => r.OnHardwareCapabilitiesChanged());
    }

    /// <summary>
    /// Детерминированно снимает подписки мессенджера при выгрузке контрола (ишью #125).
    /// </summary>
    private void UnregisterMessenger()
    {
        WeakReferenceMessenger.Default.UnregisterAll(this);
    }

    /// <summary>
    /// Восстанавливает подписки после выгрузки страницы и актуализирует состояние
    /// элементов управления моделями Whisper (загрузка могла завершиться, пока вкладка была скрыта).
    /// </summary>
    private void RestoreSubscriptions()
    {
        // Мессенджер отписан в Unloaded: восстанавливаем приём сообщений (ишью #125).
        RegisterMessenger();

        // Сообщение о завершении пробы могло прийти, пока вкладка была выгружена:
        // сверяем поколение и при расхождении пересобираем дерево сразу.
        RebuildIfCapabilitiesChanged();

        if (_activeScript != null)
        {
            _activeScript.FilesQueue.CollectionChanged -= OnFilesQueueCollectionChanged;
            _activeScript.FilesQueue.CollectionChanged += OnFilesQueueCollectionChanged;
            // Вкладка могла быть закрыта в момент замены файлов: подписки молчали
            // и панель осталась со старым содержимым. Обновляем принудительно
            // по текущему составу очереди.
            UpdatePreview();
        }

        if (_whisperModelManager != null)
        {
            _whisperModelManager.DownloadProgressChanged -= OnWhisperDownloadProgressChanged;
            _whisperModelManager.DownloadProgressChanged += OnWhisperDownloadProgressChanged;
            _whisperModelManager.DownloadCompleted -= OnWhisperDownloadCompleted;
            _whisperModelManager.DownloadCompleted += OnWhisperDownloadCompleted;

            foreach (var (modelKey, ctrl) in _whisperActionControls)
            {
                ctrl.ActionBtn.IsEnabled = true;
                ctrl.Ring.Visibility = Visibility.Collapsed;
                ctrl.Ring.IsActive = false;
                ctrl.PText.Visibility = Visibility.Collapsed;
                ctrl.PText.Text = string.Empty;
                ctrl.CancelBtn.Visibility = Visibility.Collapsed;
                UpdateWhisperButtonVisuals(ctrl.ActionBtn, _whisperModelManager.IsModelDownloaded(modelKey));
            }
        }
    }

    private void OnWhisperDownloadProgressChanged(string modelKey, int percent)
    {
        App.CurrentMainWindow?.DispatcherQueue?.TryEnqueue(() =>
        {
            if (_whisperActionControls.TryGetValue(modelKey, out var ctrl))
            {
                ctrl.ActionBtn.IsEnabled = false;
                ctrl.Ring.Visibility = Visibility.Visible;
                ctrl.Ring.IsActive = true;
                ctrl.PText.Visibility = Visibility.Visible;
                ctrl.PText.Text = $"{percent}%";
                ctrl.CancelBtn.Visibility = Visibility.Visible;
            }
        });
    }

    /// <summary>
    /// Обновляет интерфейс после завершения фоновой пробы NVENC.
    /// Отложенное построение не трогаем: оно само возьмёт свежую схему.
    /// Штатный проход видимости пересоберёт дерево, только если набор ключей изменился.
    /// Все проверки состояния выполняются в очереди диспетчера: сообщение
    /// может прийти с фонового потока (переустановка FFmpeg).
    /// </summary>
    private void OnHardwareCapabilitiesChanged()
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_pendingBuildScript != null || _activeScript == null || _builtScript == null || _isSchemaRebuilding)
            {
                return;
            }

            RebuildIfCapabilitiesChanged();
        });
    }

    /// <summary>
    /// Пересобирает дерево настроек, если результаты пробы сменились после построения.
    /// Раньше перестройка зависела только от смены набора ключей схемы: у полей, не
    /// привязанных к кодеку, ключи не менялись, поэтому форма видео-кодирования оставалась
    /// без полей энкодера до ручного переключения энкодера. Поколение пробы снимает
    /// эту зависимость: любая завершённая проба делает построенную схему устаревшей.
    /// </summary>
    private void RebuildIfCapabilitiesChanged()
    {
        // Дерево ещё не построено (отложенная сборка): свежая схема возьмёт актуальные
        // возможности при первом открытии вкладки, пересобирать нечего.
        if (_activeScript == null || _builtScript == null || _pendingBuildScript != null)
        {
            return;
        }

        if (_hardwareCache == null || _hardwareCache.CapabilityGeneration == _builtCapabilityGeneration)
        {
            return;
        }

        _isSchemaRebuilding = true;
        try
        {
            BuildSettingsUi(_activeScript);
        }
        finally
        {
            _isSchemaRebuilding = false;
        }
    }

    /// <summary>
    /// Поднимает пробу аппаратных возможностей, если она ещё не выполнялась.
    /// Набор полей видео-кодирования зависит от поддержки NVENC, а отложенная на старте
    /// проба иначе оставляет форму без полей энкодера до десяти секунд. Проба идемпотентна:
    /// при дисковом кэше она занимает миллисекунды и не создаёт процессов.
    /// </summary>
    private void EnsureHardwareCapabilitiesProbe()
    {
        IHardwareCapabilityCache? cache = _hardwareCache;
        if (cache == null || _hardwareProbeRequested || cache.IsInitialized)
        {
            return;
        }

        _hardwareProbeRequested = true;

        _ = Task.Run(async () =>
        {
            try
            {
                await cache.InitializeAsync().ConfigureAwait(false);
            }
            catch
            {
                // Сбой опроса уже залогирован внутри кэша: форма остаётся в состоянии «только CPU».
            }
        });
    }

    private void OnWhisperDownloadCompleted(string modelKey, bool isSuccess, string? failureReason)
    {
        App.CurrentMainWindow?.DispatcherQueue?.TryEnqueue(() =>
        {
            if (_whisperActionControls.TryGetValue(modelKey, out var ctrl))
            {
                ctrl.ActionBtn.IsEnabled = true;
                ctrl.Ring.IsActive = false;
                ctrl.Ring.Visibility = Visibility.Collapsed;
                ctrl.PText.Visibility = Visibility.Collapsed;
                ctrl.CancelBtn.Visibility = Visibility.Collapsed;

                bool downloaded = _whisperModelManager?.IsModelDownloaded(modelKey) ?? false;
                UpdateWhisperButtonVisuals(ctrl.ActionBtn, downloaded);
            }

            if (_activeScript != null)
            {
                string settingsGroup = _settingsManager.GetSafeGroupName(_activeScript.Name);
                if (isSuccess)
                {
                    string currentModel = _settingsManager.GetSetting(settingsGroup, "whisper_model", string.Empty);
                    if (string.IsNullOrWhiteSpace(currentModel) || currentModel.Contains("Нет загруженных", StringComparison.OrdinalIgnoreCase))
                    {
                        ViewModel.CommitSetting("whisper_model", modelKey);
                    }
                }
                UpdateVisibility(settingsGroup);
            }
        });
    }

    /// <summary>
    /// Генерирует пользовательский интерфейс параметров для указанного скрипта.
    /// </summary>
    public void GenerateSettingsUI(AbstractScript script)
    {
        _pendingBuildScript = null;
        PrepareSettingsState(script);
        BuildSettingsUi(script);
    }

    /// <summary>
    /// Подготавливает состояние настроек скрипта без построения визуального дерева.
    /// Тяжелое построение карточек откладывается до первого открытия вкладки «Настройки»
    /// (метод <see cref="GenerateSettingsUIIfPending"/>), что убирает задержку при
    /// переходе на скрипт. Значения настроек при этом полностью готовы к чтению
    /// через ReadCurrentSettings, как и раньше.
    /// </summary>
    public void EnsureSettingsUI(AbstractScript script)
    {
        if (ReferenceEquals(_activeScript, script) && ReferenceEquals(_builtScript, script))
        {
            return;
        }

        PrepareSettingsState(script);
        _pendingBuildScript = script;
    }

    /// <summary>
    /// Строит отложенное визуальное дерево настроек, если скрипт сменился.
    /// </summary>
    public void GenerateSettingsUIIfPending()
    {
        if (_pendingBuildScript == null)
        {
            return;
        }

        AbstractScript script = _pendingBuildScript;
        _pendingBuildScript = null;
        BuildSettingsUi(script);
    }

    /// <summary>
    /// Смоук-хук: признак того, что дерево настроек построено для активного скрипта
    /// и отложенная сборка завершена. Только поиск и чтение, видимых изменений
    /// в интерфейс не вносит.
    /// </summary>
    internal bool IsSettingsUIBuiltForSelfTest
        => _pendingBuildScript is null && _builtScript is not null && ReferenceEquals(_builtScript, _activeScript);

    /// <summary>
    /// Смоук-хук: поколение построения дерева настроек.
    /// Прогон замечает пересборку (смена энкодера) и перечитывает схему,
    /// иначе держался бы за устаревшие контролы.
    /// </summary>
    internal int SettingsBuildGenerationForSelfTest => _settingsBuildCount;

    /// <summary>
    /// Смоук-хук: число записей построенной схемы (верхнеуровневые поля и дочерние
    /// карточки экспандеров считаются отдельно). Ноль означает пустую вкладку.
    /// </summary>
    internal int SettingsControlCountForSelfTest => _generatedElements.Count;

    /// <summary>
    /// Смоук-хук: число построенных элементов с указанным ключом схемы.
    /// Больше одного означает задвоение записей (пересборка без очистки).
    /// </summary>
    /// <param name="key">Ключ пункта схемы.</param>
    internal int CountSettingElementsForSelfTest(string key)
    {
        int count = 0;
        foreach ((SettingField field, _) in _generatedElements)
        {
            if (field.Key.Equals(key, StringComparison.OrdinalIgnoreCase))
            {
                count++;
            }
        }

        return count;
    }

    /// <summary>
    /// Смоук-хук: ключ родительского экспандера дочернего пункта схемы.
    /// Дочерние карточки материализуются лениво: без раскрытого экспандера
    /// их нет в живом дереве, хотя запись в схеме существует.
    /// </summary>
    /// <param name="key">Ключ дочернего пункта схемы.</param>
    internal string? FindParentExpanderKeyForSelfTest(string key)
    {
        return _childFieldToParentExpanderKey.TryGetValue(key, out string? parentKey)
            ? parentKey
            : null;
    }

    /// <summary>
    /// Смоук-хук: находит корневой элемент построенного пункта схемы по ключу
    /// (верхнеуровневое поле или дочернее поле экспандера).
    /// </summary>
    /// <param name="key">Ключ пункта схемы.</param>
    /// <returns>Корневой элемент пункта или null, если пункт не построен.</returns>
    internal FrameworkElement? FindSettingElementForSelfTest(string key)
    {
        foreach ((SettingField field, FrameworkElement element) in _generatedElements)
        {
            if (field.Key.Equals(key, StringComparison.OrdinalIgnoreCase))
            {
                return element;
            }
        }

        return null;
    }

    /// <summary>
    /// Смоук-хук: находит внутренний контрол ввода пункта схемы внутри его корневого
    /// элемента (переключатель, список, поле ввода). Верхнеуровневый флажок сам
    /// является контролом и возвращается напрямую.
    /// </summary>
    /// <typeparam name="T">Тип искомого контрола.</typeparam>
    /// <param name="key">Ключ пункта схемы.</param>
    /// <returns>Контрол ввода или null, если пункт не построен.</returns>
    internal T? FindSettingInputForSelfTest<T>(string key)
        where T : DependencyObject
    {
        FrameworkElement? element = FindSettingElementForSelfTest(key);
        if (element is null)
        {
            return null;
        }

        if (element is T direct)
        {
            return direct;
        }

        return FindChildElement<T>(element);
    }

    /// <summary>
    /// Смоук-хук: возвращает тумблер экспандера напрямую из его содержимого.
    /// Обход дерева его не находит без применённого шаблона, а свойство доступно всегда.
    /// </summary>
    /// <param name="key">Ключ пункта-экспандера.</param>
    /// <returns>Тумблер или null, если пункт не построен или без тумблера.</returns>
    internal ToggleSwitch? FindExpanderToggleForSelfTest(string key)
    {
        if (FindSettingElementForSelfTest(key) is SettingsExpander expander)
        {
            return expander.Content as ToggleSwitch;
        }

        return null;
    }

    /// <summary>
    /// Смоук-хук: раскрывает экспандер пункта схемы.
    /// Тумблер включает карточки, но не раскрывает содержимое: ввод пользователя
    /// идёт в раскрытый экспандер, прогон повторяет тот же путь.
    /// </summary>
    /// <param name="key">Ключ пункта-экспандера.</param>
    /// <returns>Признак того, что экспандер найден и раскрыт.</returns>
    internal bool ExpandSettingExpanderForSelfTest(string key)
    {
        if (FindSettingElementForSelfTest(key) is SettingsExpander expander)
        {
            expander.IsExpanded = true;
            return true;
        }

        return false;
    }

    /// <summary>
    /// Смоук-хук: прокручивает вид к последней материализованной карточке
    /// раскрытого экспандера. Дети лежат в виртуализованном ItemsRepeater:
    /// карточки за пределами области просмотра выгружены из дерева, а
    /// BringIntoView отцепленного элемента не работает. Подталкивание самой
    /// дальней живой карточки к нижнему краю заставляет репитер достраивать
    /// следующие — «лестницей», как при скролле колесом.
    /// </summary>
    /// <param name="key">Ключ пункта-экспандера.</param>
    /// <returns>Признак того, что найден элемент для прокрутки.</returns>
    internal bool ScrollExpanderContentForSelfTest(string key)
    {
        if (FindSettingElementForSelfTest(key) is not SettingsExpander expander)
        {
            return false;
        }

        double deepest = double.NegativeInfinity;
        FrameworkElement? anchor = null;
        CollectDeepestRealizedCard(expander, expander, ref anchor, ref deepest);
        if (anchor is null)
        {
            return false;
        }

        // Нижний край: после прокрутки репитер материализует карточки ниже опорной.
        var options = new BringIntoViewOptions
        {
            VerticalAlignmentRatio = 1.0,
            AnimationDesired = false
        };
        anchor.StartBringIntoView(options);
        return true;
    }

    /// <summary>
    /// Смоук-хук (вспомогательный): рекурсивно ищет самую нижнюю по вертикали
    /// живую карточку внутри экспандера. Отцепленные узлы пропускаются.
    /// </summary>
    private void CollectDeepestRealizedCard(
        DependencyObject node,
        DependencyObject root,
        ref FrameworkElement? anchor,
        ref double deepest)
    {
        if (node is FrameworkElement frameworkNode && frameworkNode.IsLoaded)
        {
            try
            {
                double y = frameworkNode.TransformToVisual((FrameworkElement)root).TransformPoint(default).Y;
                if (y > deepest)
                {
                    deepest = y;
                    anchor = frameworkNode;
                }
            }
            catch (ArgumentException)
            {
                // Отцепленный узел без координат: пропускаем.
            }
        }

        int count;
        try
        {
            count = VisualTreeHelper.GetChildrenCount(node);
        }
        catch (ArgumentException)
        {
            return;
        }

        for (int i = 0; i < count; i++)
        {
            DependencyObject child;
            try
            {
                child = VisualTreeHelper.GetChild(node, i);
            }
            catch (ArgumentException)
            {
                continue;
            }

            CollectDeepestRealizedCard(child, root, ref anchor, ref deepest);
        }
    }

    /// <summary>
    /// Смоук-хук: возвращает живые варианты выпадающего списка пункта схемы.
    /// </summary>
    /// <param name="key">Ключ пункта схемы.</param>
    /// <returns>Тексты вариантов или пустой список, если список не построен.</returns>
    internal IReadOnlyList<string> GetSettingOptionsForSelfTest(string key)
    {
        ComboBox? combo = FindSettingInputForSelfTest<ComboBox>(key);
        if (combo is null)
        {
            return Array.Empty<string>();
        }

        var options = new List<string>(combo.Items.Count);
        foreach (object item in combo.Items)
        {
            options.Add(item?.ToString() ?? string.Empty);
        }

        return options;
    }

    /// <summary>
    /// Смоук-хук: группа настроек активного скрипта в модели представления.
    /// Прогон сверяет её с группой менеджера: правки обязаны сохраняться
    /// в ту же секцию, которую читает проверка.
    /// </summary>
    internal string SettingsGroupForSelfTest => ViewModel.SettingsGroup;

    /// <summary>
    /// Смоук-хук: ставит фокус в поле ввода пункта схемы.
    /// Прогон идёт путём потери фокуса: программная установка текста событие
    /// изменения не поднимает, а обработчик потери фокуса читает текст напрямую.
    /// </summary>
    /// <param name="key">Ключ пункта схемы.</param>
    /// <returns>Признак того, что фокус принят.</returns>
    internal bool FocusSettingTextForSelfTest(string key)
    {
        TextBox? textBox = FindSettingInputForSelfTest<TextBox>(key);
        if (textBox is null)
        {
            return false;
        }

        return textBox.Focus(FocusState.Programmatic);
    }

    /// <summary>
    /// Смоук-хук: уводит фокус из поля ввода на корень контрола, поднимая
    /// настоящее событие потери фокуса с фиксацией значения.
    /// </summary>
    /// <returns>Признак того, что фокус принят.</returns>
    internal bool BlurSettingInputForSelfTest()
    {
        IsTabStop = true;
        return Focus(FocusState.Programmatic);
    }

    /// <summary>
    /// Смоук-хук: фиксирует текст поля тем же вызовом сохранения, что и обработчик
    /// потери фокуса. Запасной путь, если окно прогона не принимает фокус.
    /// </summary>
    /// <param name="key">Ключ пункта схемы.</param>
    internal void CommitTextSettingForSelfTest(string key)
    {
        TextBox? textBox = FindSettingInputForSelfTest<TextBox>(key);
        if (textBox is not null)
        {
            ViewModel.CommitSetting(key, textBox.Text);
        }
    }

    /// <summary>
    /// Смоук-хук: показывает вкладку группы настроек по её имени (как клик
    /// пользователя): поля невыбранной вкладки скрыты предком и не принимают ввод.
    /// </summary>
    /// <param name="mainGroup">Имя главной группы вкладки.</param>
    /// <returns>Признак того, что вкладка найдена и выбрана.</returns>
    internal bool ShowSettingsGroupForSelfTest(string mainGroup)
    {
        foreach (NavigationViewItem item in SettingsNavigationView.MenuItems.OfType<NavigationViewItem>())
        {
            if (string.Equals(item.Tag?.ToString(), mainGroup, StringComparison.OrdinalIgnoreCase))
            {
                SettingsNavigationView.SelectedItem = item;
                foreach (KeyValuePair<string, FrameworkElement> pair in _groupContainers)
                {
                    pair.Value.Visibility = pair.Key.Equals(mainGroup, StringComparison.OrdinalIgnoreCase)
                        ? Visibility.Visible
                        : Visibility.Collapsed;
                }

                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Смоук-хук: фиксирует staged-правки текстовых полей тем же вызовом слоя
    /// сохранения, что и обработчик потери фокуса. Прогон проверяет путь
    /// сохранения значения, а не подписку фокуса.
    /// </summary>
    internal void FlushStagedForSelfTest() => ViewModel.FlushStaged();

    /// <summary>
    /// Смоук-хук: нажимает кнопку добавления строки списка ключевых слов настоящим
    /// путём автоматизации (поднимается событие Click и выполняется сохранение списка).
    /// </summary>
    /// <param name="key">Ключ пункта схемы.</param>
    /// <returns>Признак того, что кнопка найдена и нажата.</returns>
    internal bool AddKeywordRowForSelfTest(string key)
    {
        FrameworkElement? element = FindSettingElementForSelfTest(key);
        if (element is null)
        {
            return false;
        }

        Button? addButton = FindChildElement<Button>(
            element,
            static button => button.Content is StackPanel);
        if (addButton is null)
        {
            return false;
        }

        new ButtonAutomationPeer(addButton).Invoke();
        return true;
    }

    /// <summary>
    /// Смоук-хук: нажимает кнопку удаления последней строки списка ключевых слов
    /// настоящим путём автоматизации (поднимается событие Click и выполняется
    /// сохранение списка).
    /// </summary>
    /// <param name="key">Ключ пункта схемы.</param>
    /// <returns>Признак того, что кнопка найдена и нажата.</returns>
    internal bool RemoveLastKeywordRowForSelfTest(string key)
    {
        FrameworkElement? element = FindSettingElementForSelfTest(key);
        if (element is null)
        {
            return false;
        }

        List<Button> deleteButtons = FindChildElements<Button>(
            element,
            static button => button.Content is FontIcon);
        if (deleteButtons.Count == 0)
        {
            return false;
        }

        new ButtonAutomationPeer(deleteButtons[^1]).Invoke();
        return true;
    }

    /// <summary>
    /// Переключает подписку на очередь файлов и модель представления настроек на новый скрипт,
    /// применяя побочные настройки (пресеты lossless). Не строит визуальное дерево.
    /// </summary>
    private void PrepareSettingsState(AbstractScript script)
    {
        if (_activeScript != null)
        {
            _activeScript.FilesQueue.CollectionChanged -= OnFilesQueueCollectionChanged;
        }
        _activeScript = script;
        ViewModel.InitializeScript(script);
        _activeScript.FilesQueue.CollectionChanged += OnFilesQueueCollectionChanged;
        _isPreviewExpanded = false;

        string settingsGroup = _settingsManager.GetSafeGroupName(script.Name);
        if (_settingsManager.GetSetting(settingsGroup, "lossless", false))
        {
            ApplyFastestPresetOnLossless();
        }
    }

    /// <summary>
    /// Считывает живые значения настроек строковой нормализацией: именно в таком виде
    /// их ожидают диспетчеры кодеков (сравнение селекторов, флаг lossless), а типизированное
    /// чтение JsonElement со старых конфигураций здесь не требуется.
    /// </summary>
    private Dictionary<string, object> ReadLiveSettingsSnapshot(AbstractScript script, string settingsGroup)
    {
        var probeSchema = script.GetFullSettingsSchema(null);
        var snapshot = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        if (probeSchema == null)
        {
            return snapshot;
        }

        foreach (var field in probeSchema)
        {
            snapshot[field.Key] = _settingsManager.GetSetting(
                settingsGroup,
                field.Key,
                field.DefaultValue?.ToString() ?? string.Empty);
            foreach (var child in field.ChildFields)
            {
                snapshot[child.Key] = _settingsManager.GetSetting(
                    settingsGroup,
                    child.Key,
                    child.DefaultValue?.ToString() ?? string.Empty);
            }
        }

        return snapshot;
    }

    /// <summary>
    /// Строит визуальное дерево параметров скрипта (карточки, группы, вкладки).
    /// </summary>
    private void BuildSettingsUi(AbstractScript script)
    {
        _settingsBuildCount++;
        _whisperActionControls.Clear();
        SettingsContainer.Children.Clear();
        _generatedElements.Clear();
        _elementsByKey.Clear();
        _dynamicFieldTargetsCache.Clear();
        _childFieldToParentExpanderKey.Clear();
        _groups.Clear();
        _groupContainers.Clear();
        SettingsNavigationView.MenuItems.Clear();

        // Набор полей зависит от пробы аппаратных возможностей (NVENC): просим её до чтения схемы.
        EnsureHardwareCapabilitiesProbe();

        // Поколение снимаем ДО чтения схемы: если проба завершится между этими шагами,
        // дерево соберётся по старой схеме, а записанное поколение окажется старее
        // фактического — и пересборка гарантированно произойдёт.
        int generationBeforeBuild = _hardwareCache?.CapabilityGeneration ?? -1;

        string earlySettingsGroup = _settingsManager.GetSafeGroupName(script.Name);

        // Схему строим от живых настроек, а не от дефолтов: иначе после смены кодека
        // (cpu_codec / nvenc_codec) покажутся поля прежнего кодека, а новый будет
        // кодироваться дефолтами. Ключи-селекторы присутствуют в схеме всегда,
        // поэтому одного прохода достаточно для верного разрешения.
        var fullSchema = script.GetFullSettingsSchema(ReadLiveSettingsSnapshot(script, earlySettingsGroup));

        _builtCapabilityGeneration = generationBeforeBuild;

        if (fullSchema == null ||
            fullSchema.Count == 0)
        {
            SettingsNavigationView.Visibility = Visibility.Collapsed;
            var noSettingsText = new TextBlock
            {
                Text = "У этого скрипта нет настраиваемых параметров.",
                FontSize = 14,
                Style = (Style)Application.Current.Resources["SettingsSecondaryTextBlockStyle"],
                Margin = new Thickness(0, 24, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Center
            };
            SettingsContainer.Children.Add(noSettingsText);
            _builtScript = script;
            return;
        }

        string settingsGroup = _settingsManager
            .GetSafeGroupName(script.Name);

        // Группируем поля по иерархии: { "ГлавнаяГруппа": { "Подгруппа": [Поля] } }
        var hierarchicalGroups = new Dictionary<string, Dictionary<string, List<SettingField>>>(StringComparer.OrdinalIgnoreCase);

        foreach (var field in fullSchema)
        {
            var parts = field.Group.Split(':', 2);
            string mainGroup = parts[0];
            string subGroup = parts.Length > 1 ? parts[1] : "";

            if (!hierarchicalGroups.ContainsKey(mainGroup))
            {
                hierarchicalGroups[mainGroup] = new Dictionary<string, List<SettingField>>(StringComparer.OrdinalIgnoreCase);
            }
            if (!hierarchicalGroups[mainGroup].ContainsKey(subGroup))
            {
                hierarchicalGroups[mainGroup][subGroup] = new List<SettingField>();
            }
            hierarchicalGroups[mainGroup][subGroup].Add(field);
        }

        if (hierarchicalGroups.Count <= 1)
        {
            // Скрываем вкладки, если основная группа всего одна
            SettingsNavigationView.Visibility = Visibility.Collapsed;

            string mainName = hierarchicalGroups.Keys.FirstOrDefault() ?? "Настройки";
            var subs = hierarchicalGroups[mainName];

            foreach (var subPair in subs)
            {
                string cardTitle = string.IsNullOrEmpty(subPair.Key) ? mainName : subPair.Key;
                var card = CreateSettingsGroupCard(cardTitle, subPair.Value, settingsGroup);
                SettingsContainer.Children.Add(card);
            }
        }
        else
        {
            // Показываем вкладки при наличии нескольких основных групп
            SettingsNavigationView.Visibility = Visibility.Visible;

            foreach (var mainGroupPair in hierarchicalGroups)
            {
                string mainGroup = mainGroupPair.Key;
                var subs = mainGroupPair.Value;

                // Создаем StackPanel в качестве контейнера для карточек текущей основной группы
                var mainGroupPanel = new StackPanel
                {
                    Spacing = 12,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    Visibility = Visibility.Collapsed // По умолчанию скрываем
                };

                foreach (var subPair in subs)
                {
                    string cardTitle = string.IsNullOrEmpty(subPair.Key) ? mainGroup : subPair.Key;
                    var card = CreateSettingsGroupCard(cardTitle, subPair.Value, settingsGroup);
                    mainGroupPanel.Children.Add(card);
                }

                SettingsContainer.Children.Add(mainGroupPanel);
                _groupContainers[mainGroup] = mainGroupPanel;

                // Создаем элемент вкладки NavigationViewItem
                var navItem = new NavigationViewItem
                {
                    Content = mainGroup,
                    Tag = mainGroup
                };

                // Присваиваем нативные иконки в соответствии с Microsoft гайдлайнами
                string mainGroupLower = mainGroup.ToLowerInvariant();
                if (mainGroupLower == "видео") navItem.Icon = new SymbolIcon(Symbol.Play);
                else if (mainGroupLower == "аудио") navItem.Icon = new SymbolIcon(Symbol.Audio);
                else if (mainGroupLower == "субтитры") navItem.Icon = new SymbolIcon(Symbol.Message);
                else if (mainGroupLower == "общие") navItem.Icon = new SymbolIcon(Symbol.Setting);
                else navItem.Icon = new SymbolIcon(Symbol.Folder);

                SettingsNavigationView.MenuItems.Add(navItem);
            }

            // Восстанавливаем ранее активную вкладку для этого скрипта или выбираем первую по умолчанию
            if (SettingsNavigationView.MenuItems.Count > 0)
            {
                NavigationViewItem? targetItem = null;
                if (_lastActiveTabs.TryGetValue(script.Name, out string? lastTab) && !string.IsNullOrEmpty(lastTab))
                {
                    targetItem = SettingsNavigationView.MenuItems
                        .OfType<NavigationViewItem>()
                        .FirstOrDefault(i => string.Equals(i.Tag?.ToString(), lastTab, StringComparison.OrdinalIgnoreCase));
                }

                targetItem ??= (NavigationViewItem)SettingsNavigationView.MenuItems[0];
                SettingsNavigationView.SelectedItem = targetItem;
                string activeTag = targetItem.Tag?.ToString() ?? "";
                foreach (var pair in _groupContainers)
                {
                    pair.Value.Visibility = pair.Key.Equals(activeTag, StringComparison.OrdinalIgnoreCase)
                        ? Visibility.Visible
                        : Visibility.Collapsed;
                }
            }
        }

        // Индекс ключей строится до первого обновления видимости: всё обновление
        // опирается на него вместо линейного поиска по списку сгенерированных элементов.
        RebuildElementsIndex();

        UpdateVisibility(settingsGroup);

        if (_settingsManager.GetSetting(settingsGroup, "lossless", false))
        {
            ApplyFastestPresetOnLossless();
        }

        _builtScript = script;
    }

    /// <summary>
    /// Перестраивает индекс сгенерированных элементов по ключу поля.
    /// При дублях ключей сохраняется первый элемент — как возвращал FirstOrDefault.
    /// </summary>
    private void RebuildElementsIndex()
    {
        _elementsByKey.Clear();
        foreach ((SettingField field, FrameworkElement element) in _generatedElements)
        {
            _elementsByKey.TryAdd(field.Key, (field, element));
        }
    }

    /// <summary>
    /// Возвращает элемент по ключу поля или значение по умолчанию (Field = null, Element = null),
    /// если ключ не сгенерирован, — та же семантика, что у прежнего FirstOrDefault.
    /// </summary>
    /// <param name="key">Ключ поля схемы.</param>
    private (SettingField Field, FrameworkElement Element) FindElementByKey(string key)
    {
        return _elementsByKey.TryGetValue(key, out (SettingField Field, FrameworkElement Element) item)
            ? item
            : default;
    }

    /// <summary>
    /// Возвращает значение по умолчанию поля схемы по ключу без линейного поиска.
    /// Отсутствующий ключ даёт null — как у прежнего FirstOrDefault по умолчанию.
    /// </summary>
    /// <param name="key">Ключ поля схемы.</param>
    private object? GetFieldDefaultValueByKey(string key)
    {
        return _elementsByKey.TryGetValue(key, out (SettingField Field, FrameworkElement Element) item)
            ? item.Field?.DefaultValue
            : null;
    }

    /// <summary>
    /// Переключает режим выполнения, блокируя редактирование параметров при сохранении навигации.
    /// </summary>
    /// <param name="isProcessing">Указывает, запущена ли обработка в данный момент.</param>
    public void SetProcessingMode(bool isProcessing)
    {
        SettingsContentControl.IsEnabled = !isProcessing;
    }

    /// <summary>
    /// Обработчик переключения горизонтальных вкладок настроек.
    /// </summary>
    private void SettingsNavigationView_SelectionChanged(
        NavigationView sender,
        NavigationViewSelectionChangedEventArgs args)
    {
        if (args.SelectedItemContainer is NavigationViewItem selectedItem)
        {
            string tag = selectedItem.Tag?.ToString() ?? string.Empty;

            if (_activeScript != null && !string.IsNullOrEmpty(tag))
            {
                _lastActiveTabs[_activeScript.Name] = tag;
            }

            foreach (var pair in _groupContainers)
            {
                pair.Value.Visibility = pair.Key.Equals(tag, StringComparison.OrdinalIgnoreCase)
                    ? Visibility.Visible
                    : Visibility.Collapsed;
            }
        }
    }

    /// <summary>
    /// Создает нативную карточку параметров подгруппы с вертикальной структурой полей.
    /// </summary>
    private Border CreateSettingsGroupCard(string title, List<SettingField> fields, string settingsGroup)
    {
        Border cardBorder = CreateGroupCardShell(title, out StackPanel cardContentStack);

        var groupVisual = new GroupVisual
        {
            CardBorder = cardBorder
        };

        foreach (var field in fields)
        {
            if (field.Type == SettingType.Subtitle)
            {
                var subtitle = new TextBlock
                {
                    Text = field.Label,
                    FontSize = 13,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    Style = (Style)Application.Current.Resources["SettingsSecondaryTextBlockStyle"],
                    Margin = new Thickness(0, 8, 0, 4)
                };
                cardContentStack.Children.Add(subtitle);
                continue;
            }

            if (field.Key == "name_format")
            {
                var nameFormatContainer = CreateNameFormatDesignerContainer(settingsGroup, field);
                cardContentStack.Children.Add(nameFormatContainer);
                _generatedElements.Add((field, nameFormatContainer));
                groupVisual.Elements.Add(nameFormatContainer);
                continue;
            }

            if (field.Type == SettingType.KeywordList)
            {
                var keywordListContainer = CreateKeywordListContainer(settingsGroup, field);
                cardContentStack.Children.Add(keywordListContainer);
                _generatedElements.Add((field, keywordListContainer));
                groupVisual.Elements.Add(keywordListContainer);
                continue;
            }

            if (field.Type == SettingType.Checkbox)
            {
                AddCheckboxField(cardContentStack, groupVisual, field, settingsGroup);
                continue;
            }

            if (field.Type == SettingType.Expander)
            {
                AddExpanderField(cardContentStack, groupVisual, field, settingsGroup);
                continue;
            }

            AddFieldRow(cardContentStack, groupVisual, field, settingsGroup);
        }

        if (title.Equals("Переименование", StringComparison.OrdinalIgnoreCase))
        {
            AddRenamePreview(cardContentStack);
        }

        _groups.Add(groupVisual);
        return cardBorder;
    }

    /// <summary>
    /// Создаёт рамку карточки группы с заголовком и возвращает её вертикальный контейнер.
    /// </summary>
    /// <param name="title">Заголовок карточки.</param>
    /// <param name="cardContentStack">Контейнер, в который добавляются поля карточки.</param>
    /// <returns>Рамка карточки группы.</returns>
    private Border CreateGroupCardShell(string title, out StackPanel cardContentStack)
    {
        var cardBorder = new Border
        {
            Style = (Style)Application.Current.Resources["SettingsGroupCardBorderStyle"],
            Padding = new Thickness(16),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Margin = new Thickness(0)
        };

        cardContentStack = new StackPanel
        {
            Spacing = 16,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        cardBorder.Child = cardContentStack;

        // Заголовок карточки
        var cardTitle = new TextBlock
        {
            Text = title,
            FontSize = 14,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Style = (Style)Application.Current.Resources["SettingsPrimaryTextBlockStyle"],
            Margin = new Thickness(0, 0, 0, 4)
        };
        cardContentStack.Children.Add(cardTitle);

        return cardBorder;
    }

    /// <summary>
    /// Добавляет в карточку группы поле-флажок вместе с подписями и обработчиками изменения.
    /// </summary>
    /// <param name="cardContentStack">Контейнер карточки группы.</param>
    /// <param name="groupVisual">Описание группы для управления видимостью.</param>
    /// <param name="field">Поле настройки.</param>
    /// <param name="settingsGroup">Группа настроек скрипта.</param>
    private void AddCheckboxField(StackPanel cardContentStack, GroupVisual groupVisual, SettingField field, string settingsGroup)
    {
            var checkContent = new StackPanel { Spacing = 2 };

            checkContent.Children.Add(new TextBlock
            {
                Text = field.Label,
                FontSize = 14,
                Style = (Style)Application.Current.Resources["SettingsPrimaryTextBlockStyle"],
                TextWrapping = TextWrapping.Wrap
            });

            checkContent.Children.Add(new TextBlock
            {
                Tag = "FieldComment",
                Text = field.Comment ?? string.Empty,
                FontSize = 12,
                Style = (Style)Application.Current.Resources["SettingsSecondaryTextBlockStyle"],
                TextWrapping = TextWrapping.Wrap,
                Visibility = string.IsNullOrEmpty(field.Comment) ? Visibility.Collapsed : Visibility.Visible
            });

            var checkBox = new CheckBox
            {
                Content = checkContent,
                IsChecked = _settingsManager.GetSetting(
                    settingsGroup,
                    field.Key,
                    field.DefaultValue is bool b && b),
                VerticalAlignment = VerticalAlignment.Center
            };

            checkBox.Checked += (s, e) =>
            {
                if (_isInternalCheckBoxUpdate) return;
                ViewModel.CommitSetting(field.Key, true);
                UpdateVisibility(settingsGroup);
                if (BitrateAutoMode.IsAutoBitrateController(field.Key))
                {
                    RecalculateAutoBitrate(settingsGroup, field.Key);
                }
                else if (field.Key == "lossless")
                {
                    ApplyFastestPresetOnLossless();
                }
                UpdatePreview();
            };

            checkBox.Unchecked += async (s, e) =>
            {
                if (_isInternalCheckBoxUpdate) return;

                if (field.RequiresWarning)
                {
                    var confirmed = await _dialogService.ShowConfirmationAsync(
                        field.WarningTitle ?? "Предупреждение",
                        field.WarningText ?? "Вы действительно хотите отключить этот параметр?",
                        "Я понимаю",
                        "Отмена");

                    if (!confirmed)
                    {
                        _isInternalCheckBoxUpdate = true;
                        checkBox.IsChecked = true;
                        _isInternalCheckBoxUpdate = false;
                        return;
                    }
                }

                ViewModel.CommitSetting(field.Key, false);
                UpdateVisibility(settingsGroup);

                UpdatePreview();
            };

            cardContentStack.Children.Add(checkBox);
            _generatedElements.Add((field, checkBox));
            groupVisual.Elements.Add(checkBox);
    }

    /// <summary>
    /// Добавляет в карточку группы экспандер с дочерними карточками полей и тумблером включения.
    /// </summary>
    /// <param name="cardContentStack">Контейнер карточки группы.</param>
    /// <param name="groupVisual">Описание группы для управления видимостью.</param>
    /// <param name="field">Поле настройки типа «экспандер».</param>
    /// <param name="settingsGroup">Группа настроек скрипта.</param>
    private void AddExpanderField(StackPanel cardContentStack, GroupVisual groupVisual, SettingField field, string settingsGroup)
    {
            var expander = new SettingsExpander
            {
                Header = field.Label,
                Description = field.Comment ?? string.Empty,
                IsExpanded = false,
                Padding = new Thickness(16, 12, 16, 12),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Margin = new Thickness(0)
            };

            if (!string.IsNullOrEmpty(field.HeaderIconGlyph))
            {
                expander.HeaderIcon = new FontIcon { Glyph = field.HeaderIconGlyph };
            }

            bool hasToggleSwitch = field.HasToggleSwitch;
            bool isExpanderOn = hasToggleSwitch
                ? _settingsManager.GetSetting(settingsGroup, field.Key, field.DefaultValue is bool b && b)
                : true;

            var childCards = new List<SettingsCard>();

            if (hasToggleSwitch)
            {
                var toggleSwitch = new ToggleSwitch
                {
                    OffContent = "Выкл",
                    OnContent = "Вкл",
                    IsOn = isExpanderOn,
                    VerticalAlignment = VerticalAlignment.Center
                };

                expander.Content = toggleSwitch;

                toggleSwitch.Toggled += (s, e) =>
                {
                    bool isOn = toggleSwitch.IsOn;
                    ViewModel.CommitSetting(field.Key, isOn);

                    // Переключаем активность дочерних карточек напрямую — это единственное,
                    // что реально нужно при переключении тумблера экспандера.
                    // UpdateVisibility и UpdatePreview здесь не вызываются намеренно:
                    // — UpdateVisibility пересоздаёт всю динамическую схему энкодера и рекурсивно
                    //   обходит визуальное дерево, хотя ни одно поле не зависит от ключа экспандера
                    //   для VisibleIf / DisableConditions;
                    // — UpdatePreview обновляет предпросмотр переименования файлов, к которому
                    //   тумблер экспандера фильтров не имеет отношения.
                    // IsHitTestVisible восстанавливаем обязательно: UpdateVisibility сбрасывает
                    // его в false при выключенном тумблере, без этого включённые карточки
                    // выглядят активными, но не реагируют на клики.
                    foreach (var card in childCards)
                    {
                        card.IsEnabled = isOn;
                        card.IsHitTestVisible = isOn;
                        card.Opacity = 1.0;
                    }

                    // Тумблер намеренно не вызывает UpdateVisibility, поэтому сообщаем скрипту
                    // об изменении отдельно: скрипты с фоновыми превью пересчитают своё состояние.
                    _activeScript?.NotifySettingsChanged();
                };
            }

            foreach (var childField in field.ChildFields)
            {
                var childInputControl = CreateSettingInputControl(childField, settingsGroup);

                var childCard = new SettingsCard
                {
                    Header = childField.Label,
                    Description = childField.Comment ?? string.Empty,
                    IsEnabled = isExpanderOn,
                    Padding = new Thickness(16, 12, 16, 12),
                    Content = childInputControl
                };

                expander.Items.Add(childCard);
                childCards.Add(childCard);
                if (hasToggleSwitch)
                {
                    _childFieldToParentExpanderKey[childField.Key] = field.Key;
                }
                _generatedElements.Add((childField, childCard));

                // В карточку группы дочерние элементы экспандера не добавляем: их видимостью
                // управляет сам экспандер, а принудительно выставленный Visible держал
                // карточку с одним заголовком даже когда все её поля были скрыты.
            }

            cardContentStack.Children.Add(expander);
            _generatedElements.Add((field, expander));
            groupVisual.Elements.Add(expander);
    }

    /// <summary>
    /// Добавляет в карточку группы строку параметра: подпись с подсказкой слева, контрол ввода справа.
    /// </summary>
    /// <param name="cardContentStack">Контейнер карточки группы.</param>
    /// <param name="groupVisual">Описание группы для управления видимостью.</param>
    /// <param name="field">Поле настройки.</param>
    /// <param name="settingsGroup">Группа настроек скрипта.</param>
    private void AddFieldRow(StackPanel cardContentStack, GroupVisual groupVisual, SettingField field, string settingsGroup)
    {
        // Нативная строка параметра (метка слева, контрол справа)
        var rowGrid = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Center
        };

        bool isRenameField = field.Key == "LocalRenameSearch" || field.Key == "LocalRenameReplace";

        rowGrid.ColumnDefinitions.Add(new ColumnDefinition
        { Width = isRenameField ? GridLength.Auto : new GridLength(1, GridUnitType.Star) });
        rowGrid.ColumnDefinitions.Add(new ColumnDefinition
        { Width = isRenameField ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });

        var textStack = new StackPanel
        {
            Spacing = 2,
            Margin = new Thickness(0, 0, 16, 0),
            VerticalAlignment = VerticalAlignment.Center
        };

        textStack.Children.Add(new TextBlock
        {
            Text = field.Label,
            FontSize = 14,
            Style = (Style)Application.Current.Resources["SettingsPrimaryTextBlockStyle"],
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap
        });

        textStack.Children.Add(new TextBlock
        {
            Tag = "FieldComment",
            Text = field.Comment ?? string.Empty,
            FontSize = 12,
            Style = (Style)Application.Current.Resources["SettingsSecondaryTextBlockStyle"],
            TextWrapping = TextWrapping.Wrap,
            Visibility = string.IsNullOrEmpty(field.Comment) ? Visibility.Collapsed : Visibility.Visible
        });

        Grid.SetColumn(textStack, 0);
        rowGrid.Children.Add(textStack);

        FrameworkElement? inputControl = CreateSettingInputControl(field, settingsGroup);

        if (inputControl != null)
        {
            Grid.SetColumn(inputControl, 1);
            rowGrid.Children.Add(inputControl);
            cardContentStack.Children.Add(rowGrid);
            _generatedElements.Add((field, rowGrid));
            groupVisual.Elements.Add(rowGrid);
        }
    }

    /// <summary>
    /// Добавляет в карточку «Переименование» разделитель, заголовок и панель предпросмотра имён файлов.
    /// </summary>
    /// <param name="cardContentStack">Контейнер карточки группы.</param>
    private void AddRenamePreview(StackPanel cardContentStack)
    {
        var separator = new MenuFlyoutSeparator { Margin = new Thickness(0, 8, 0, 8) };
        cardContentStack.Children.Add(separator);

        var previewTitle = new TextBlock
        {
            Text = "Предпросмотр переименования",
            FontSize = 13,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Style = (Style)Application.Current.Resources["SettingsPrimaryTextBlockStyle"],
            Margin = new Thickness(0, 0, 0, 4)
        };
        cardContentStack.Children.Add(previewTitle);

        _previewPanel = new StackPanel
        {
            Spacing = 6,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        cardContentStack.Children.Add(_previewPanel);

        UpdatePreview();
    }

    /// <summary>
    /// Создает и возвращает соответствующий элемент ввода для заданного поля настройки (TextBox, NumberBox, ComboBox, ToggleSwitch).
    /// </summary>
    private FrameworkElement? CreateSettingInputControl(SettingField field, string settingsGroup)
    {
        bool isRenameField = field.Key == "LocalRenameSearch" || field.Key == "LocalRenameReplace";
        FrameworkElement? inputControl = null;

        switch (field.Type)
        {
            case SettingType.Text:
                var textBox = new TextBox
                {
                    Text = _settingsManager.GetSetting(
                        settingsGroup,
                        field.Key,
                        field.DefaultValue?.ToString() ?? string.Empty),
                    PlaceholderText = field.PlaceholderText ?? string.Empty,
                    Width = 250,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Center
                };
                textBox.TextChanged += (s, e) =>
                {
                    // На каждый keystroke только обновляется in-memory значение без записи и журнала.
                    ViewModel.StageSetting(field.Key, textBox.Text);
                    if (isRenameField)
                    {
                        UpdatePreview();
                    }
                };
                textBox.LostFocus += (s, e) =>
                {
                    ViewModel.CommitSetting(field.Key, textBox.Text);
                    UpdateVisibility(settingsGroup);
                    if (isRenameField)
                    {
                        UpdatePreview();
                    }
                };

                if (isRenameField)
                {
                    var containerGrid = new Grid { HorizontalAlignment = HorizontalAlignment.Right };
                    containerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                    containerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                    Grid.SetColumn(textBox, 0);
                    containerGrid.Children.Add(textBox);

                    var helpBtn = new Button
                    {
                        Content = "\uE946",
                        FontFamily = (Microsoft.UI.Xaml.Media.FontFamily)Application.Current.Resources["SymbolThemeFontFamily"],
                        Margin = new Thickness(8, 0, 0, 0),
                        Width = 32,
                        Height = 32,
                        Padding = new Thickness(0),
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    Grid.SetColumn(helpBtn, 1);
                    containerGrid.Children.Add(helpBtn);

                    if (field.Key == "LocalRenameSearch")
                    {
                        AttachSearchHelpFlyout(helpBtn, textBox);
                    }
                    else
                    {
                        AttachReplaceHelpFlyout(helpBtn, textBox);
                    }

                    inputControl = containerGrid;
                }
                else
                {
                    inputControl = textBox;
                }
                break;

            case SettingType.Int:
            case SettingType.Float:
                bool isFloat = field.Type == SettingType.Float;
                double defaultNum = 0;
                if (field.DefaultValue is int dInt) defaultNum = dInt;
                else if (field.DefaultValue is float dF) defaultNum = dF;
                else if (field.DefaultValue is double dD) defaultNum = dD;
                else double.TryParse(field.DefaultValue?.ToString(), out defaultNum);

                double initialVal = isFloat
                    ? _settingsManager.GetSetting(settingsGroup, field.Key, defaultNum)
                    : _settingsManager.GetSetting(settingsGroup, field.Key, (int)defaultNum);

                var numberBox = new NumberBox
                {
                    Value = Math.Round(initialVal, isFloat ? 2 : 0),
                    Width = 160,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline,
                    SmallChange = isFloat ? 0.05 : 1,
                    LargeChange = isFloat ? 0.1 : 5,
                    VerticalAlignment = VerticalAlignment.Center
                };
                if (isFloat)
                {
                    var formatter = new Windows.Globalization.NumberFormatting.DecimalFormatter
                    {
                        FractionDigits = 2
                    };
                    numberBox.NumberFormatter = formatter;
                }
                if (field.Minimum.HasValue)
                {
                    numberBox.Minimum = Math.Round(field.Minimum.Value, 4);
                }
                if (field.Maximum.HasValue)
                {
                    numberBox.Maximum = Math.Round(field.Maximum.Value, 4);
                }
                numberBox.ValueChanged += (s, e) =>
                {
                    if (!double.IsNaN(numberBox.Value))
                    {
                        if (isFloat)
                        {
                            double roundedVal = Math.Round(numberBox.Value, 2);
                            ViewModel.CommitSetting(field.Key, roundedVal);
                            UpdateVisibility(settingsGroup);
                            HandleIntSettingChanged(settingsGroup, field.Key, (int)roundedVal);
                        }
                        else
                        {
                            int valInt = (int)numberBox.Value;
                            ViewModel.CommitSetting(field.Key, valInt);
                            UpdateVisibility(settingsGroup);
                            HandleIntSettingChanged(settingsGroup, field.Key, valInt);
                        }
                    }
                };
                // Очистка поля даёт Value = NaN, а ValueChanged молчит: без восстановления
                // поле остаётся пустым, пока не пересоберётся дерево (перезапуск).
                numberBox.LostFocus += (s, e) =>
                {
                    if (double.IsNaN(numberBox.Value))
                    {
                        double restored = isFloat
                            ? _settingsManager.GetSetting(settingsGroup, field.Key, defaultNum)
                            : _settingsManager.GetSetting(settingsGroup, field.Key, (int)defaultNum);
                        numberBox.Value = Math.Round(restored, isFloat ? 2 : 0);
                    }
                };
                inputControl = numberBox;
                break;

            case SettingType.Combo:
                var comboBox = new ComboBox
                {
                    Width = 160,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Center
                };
                foreach (var opt in field.Options)
                {
                    comboBox.Items.Add(opt);
                }

                string defaultValStr = field.DefaultValue?
                    .ToString() ?? string.Empty;
                if (field.Key == "nvenc_preset" && _settingsManager.GetSetting(settingsGroup, "lossless", false))
                {
                    defaultValStr = "p1";
                }
                else if (field.Key == "x265_preset" && _settingsManager.GetSetting(settingsGroup, "lossless", false))
                {
                    defaultValStr = "ultrafast";
                }
                else if (field.Key == "x264_preset" && _settingsManager.GetSetting(settingsGroup, "lossless", false))
                {
                    defaultValStr = "ultrafast";
                }

                string currentSelection = _settingsManager
                    .GetSetting(
                        settingsGroup,
                        field.Key,
                        defaultValStr);

                string matchedOption = field.Options
                    .FirstOrDefault(opt => opt.Equals(
                        currentSelection,
                        StringComparison.OrdinalIgnoreCase))
                    ?? field.Options.FirstOrDefault()
                    ?? defaultValStr;

                comboBox.SelectedItem = matchedOption;

                if (comboBox.SelectedIndex == -1 &&
                    comboBox.Items.Count > 0)
                {
                    comboBox.SelectedIndex = 0;
                }

                comboBox.SelectionChanged += (s, e) =>
                {
                    if (comboBox.SelectedItem != null)
                    {
                        string selectedVal = comboBox.SelectedItem.ToString() ?? string.Empty;
                        ViewModel.CommitSetting(field.Key, selectedVal);
                        // AV1 (NVENC) не поддерживает Lossless: сбрасываем флаг,
                        // иначе чекбокс остаётся визуально включённым в disabled-состоянии.
                        if (field.Key == "nvenc_codec"
                            && selectedVal.Equals("AV1", StringComparison.OrdinalIgnoreCase)
                            && _settingsManager.GetSetting(settingsGroup, "lossless", false))
                        {
                            ResetLosslessToOff(settingsGroup);
                        }

                        UpdateVisibility(settingsGroup);
                        if (field.Key == "encoder" && _settingsManager.GetSetting(settingsGroup, "lossless", false))
                        {
                            ApplyFastestPresetOnLossless();
                        }

                        UpdatePreview();
                    }
                };

                inputControl = comboBox;
                break;

            case SettingType.Checkbox:
                var toggle = new ToggleSwitch
                {
                    OffContent = "Выкл",
                    OnContent = "Вкл",
                    IsOn = _settingsManager.GetSetting(
                        settingsGroup,
                        field.Key,
                        field.DefaultValue is bool b && b),
                    VerticalAlignment = VerticalAlignment.Center
                };
                toggle.Toggled += (s, e) =>
                {
                    ViewModel.CommitSetting(field.Key, toggle.IsOn);
                    UpdateVisibility(settingsGroup);
                    UpdatePreview();
                };
                inputControl = toggle;
                break;

            case SettingType.KeywordList:
                inputControl = CreateKeywordListContainer(settingsGroup, field);
                break;

            case SettingType.WhisperModelAction:
                inputControl = CreateWhisperModelActionControl(field, settingsGroup);
                break;
        }

        return inputControl;
    }

    /// <summary>
    /// Обновляет видимость полей настроек и групп на основе управляющих условий VisibleIf.
    /// </summary>
    private void UpdateVisibility(string settingsGroup)
    {
        // 0. Динамическое обновление вариантов ComboBox, подсказок (Comment) и диапазонов от активного контекста энкодера
        if (RefreshDynamicSchema(settingsGroup))
        {
            return;
        }

        // 1. Обновляем видимость отдельных элементов настроек
        ApplyElementVisibility(settingsGroup);

        // 1.5. Обработка отключения (DisableConditions) и вложенности в экспандер
        ApplyElementEnabledState(settingsGroup);

        // 2. Обновляем видимость целых групп настроек (StackPanel) и карточек
        ApplyGroupVisibility();

        // 3. Сообщаем активному скрипту об изменении настроек, чтобы скрипты
        // с фоновыми превью (бейджи разрешений) пересчитали своё состояние.
        // Метод скрипта отвечает за подавление дребезга; базовая реализация — пустая.
        _activeScript?.NotifySettingsChanged();
    }

    /// <summary>
    /// Освежает динамическую схему настроек активного скрипта: при смене состава ключей
    /// пересобирает дерево, иначе обновляет подсказки, варианты ComboBox и диапазоны NumberBox.
    /// </summary>
    /// <param name="settingsGroup">Группа настроек скрипта.</param>
    /// <returns>true, если дерево пересобрано, — тогда обновлять видимость в этом проходе не нужно.</returns>
    private bool RefreshDynamicSchema(string settingsGroup)
    {
        if (_activeScript == null)
        {
            return false;
        }

        var currentSettings = new Dictionary<string, object>();
        foreach (var item in _generatedElements)
        {
            currentSettings[item.Field.Key] = _settingsManager.GetSetting(settingsGroup, item.Field.Key, item.Field.DefaultValue ?? string.Empty);
        }
        var dynamicSchema = _activeScript.GetFullSettingsSchema(currentSettings);

        // Состав схемы изменился (смена кодека cpu_codec / nvenc_codec): чинить варианты
        // существующих контролов бессмысленно — нужны другие поля. Перестраиваем дерево
        // целиком; сохранённые значения подтянутся из SettingsManager, вкладка — из истории.
        if (!_isSchemaRebuilding
            && dynamicSchema != null
            && !SettingsSchemaComparer.HasSameKeys(
                dynamicSchema,
                _elementsByKey.Keys))
        {
            _isSchemaRebuilding = true;
            try
            {
                BuildSettingsUi(_activeScript);
            }
            finally
            {
                _isSchemaRebuilding = false;
            }
            return true;
        }

        if (dynamicSchema != null)
        {
            // Индекс динамической схемы строится один раз на проход: сравнение с ключом
            // каждого поля раньше было линейным поиском FirstOrDefault. При дублях ключей
            // сохраняется первый элемент — как возвращал FirstOrDefault.
            var dynamicFieldsByKey = new Dictionary<string, SettingField>(StringComparer.Ordinal);
            foreach (var dynamicField in dynamicSchema)
            {
                dynamicFieldsByKey.TryAdd(dynamicField.Key, dynamicField);
            }

            foreach (var item in _generatedElements)
            {
                if (dynamicFieldsByKey.TryGetValue(item.Field.Key, out SettingField? dynamicField)
                    && item.Element is FrameworkElement container)
                {
                    UpdateDynamicFieldVisuals(container, dynamicField, settingsGroup);
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Обновляет у контрола поля динамические подсказку, варианты ComboBox и диапазон NumberBox.
    /// </summary>
    /// <param name="container">Контейнер контрола поля.</param>
    /// <param name="dynamicField">Актуальное описание поля из динамической схемы.</param>
    /// <param name="settingsGroup">Группа настроек скрипта.</param>
    private void UpdateDynamicFieldVisuals(FrameworkElement container, SettingField dynamicField, string settingsGroup)
    {
        DynamicFieldTargets targets = GetDynamicFieldTargets(container);

        // А. Динамическое обновление текста подсказки (Comment)
        TextBlock? commentBlock = targets.Comment;
        if (commentBlock != null)
        {
            commentBlock.Text = dynamicField.Comment ?? string.Empty;
            commentBlock.Visibility = string.IsNullOrEmpty(dynamicField.Comment) ? Visibility.Collapsed : Visibility.Visible;
        }
        else if (container is SettingsCard sc)
        {
            sc.Header = dynamicField.Label;
            sc.Description = dynamicField.Comment ?? string.Empty;
        }
        else if (container is SettingsExpander se)
        {
            se.Header = dynamicField.Label;
            se.Description = dynamicField.Comment ?? string.Empty;
        }

        // Б. Динамическое обновление вариантов ComboBox
        if (dynamicField.Type == SettingType.Combo && dynamicField.Options != null && dynamicField.Options.Count > 0)
        {
            ComboBox? combo = GetDynamicCombo(container, targets);
            if (combo != null)
            {
                UpdateDynamicComboOptions(combo, dynamicField, settingsGroup);
            }
        }
        // В. Динамическое обновление диапазонов NumberBox (Minimum / Maximum)
        else if (dynamicField.Type == SettingType.Int || dynamicField.Type == SettingType.Float)
        {
            NumberBox? numberBox = GetDynamicNumberBox(container, targets);
            if (numberBox != null)
            {
                if (dynamicField.Minimum.HasValue) numberBox.Minimum = dynamicField.Minimum.Value;
                if (dynamicField.Maximum.HasValue) numberBox.Maximum = dynamicField.Maximum.Value;
            }
        }
    }

    /// <summary>
    /// Возвращает кэш дочерних контролов контейнера, при первом обращении находя подсказку
    /// тем же обходом визуального дерева, что и раньше. Обходы создают COM-обёртки WinRT,
    /// поэтому повторно для того же контейнера они не выполняются до пересборки дерева.
    /// </summary>
    /// <param name="container">Контейнер контрола поля.</param>
    private DynamicFieldTargets GetDynamicFieldTargets(FrameworkElement container)
    {
        if (_dynamicFieldTargetsCache.TryGetValue(container, out DynamicFieldTargets? cached) && cached.Resolved)
        {
            return cached;
        }

        var targets = new DynamicFieldTargets
        {
            Comment = FindChildElement<TextBlock>(container, static tb => (string)tb.Tag == "FieldComment"),
            Resolved = true
        };
        _dynamicFieldTargetsCache[container] = targets;
        return targets;
    }

    /// <summary>
    /// Возвращает ComboBox контейнера, выполняя обход дерева только при первом обращении.
    /// </summary>
    /// <param name="container">Контейнер контрола поля.</param>
    /// <param name="targets">Кэш дочерних контролов контейнера.</param>
    private static ComboBox? GetDynamicCombo(FrameworkElement container, DynamicFieldTargets targets)
    {
        if (!targets.ComboResolved)
        {
            targets.Combo = FindChildElement<ComboBox>(container);
            targets.ComboResolved = true;
        }

        return targets.Combo;
    }

    /// <summary>
    /// Возвращает NumberBox контейнера, выполняя обход дерева только при первом обращении.
    /// </summary>
    /// <param name="container">Контейнер контрола поля.</param>
    /// <param name="targets">Кэш дочерних контролов контейнера.</param>
    private static NumberBox? GetDynamicNumberBox(FrameworkElement container, DynamicFieldTargets targets)
    {
        if (!targets.NumberBoxResolved)
        {
            targets.NumberBox = FindChildElement<NumberBox>(container);
            targets.NumberBoxResolved = true;
        }

        return targets.NumberBox;
    }

    /// <summary>
    /// Перестраивает варианты ComboBox поля, сохраняя выбор пользователя или значение по умолчанию.
    /// </summary>
    /// <param name="combo">Контрол выбора поля.</param>
    /// <param name="dynamicField">Актуальное описание поля из динамической схемы.</param>
    /// <param name="settingsGroup">Группа настроек скрипта.</param>
    private void UpdateDynamicComboOptions(ComboBox combo, SettingField dynamicField, string settingsGroup)
    {
        // Сверяем текущие варианты с динамическими без промежуточных LINQ-списков:
        // обновление выполняется на каждое изменение настроек для каждого поля-списка.
        bool sameOptions = combo.Items.Count == dynamicField.Options.Count;
        if (sameOptions)
        {
            int index = 0;
            foreach (object item in combo.Items)
            {
                string currentText = item?.ToString() ?? string.Empty;
                if (!string.Equals(currentText, dynamicField.Options[index], StringComparison.Ordinal))
                {
                    sameOptions = false;
                    break;
                }

                index++;
            }
        }

        if (!sameOptions)
        {
            string currSelected = combo.SelectedItem?.ToString() ?? "";
            string savedValue = _settingsManager.GetSetting(settingsGroup, dynamicField.Key, currSelected);
            combo.Items.Clear();
            foreach (var opt in dynamicField.Options)
            {
                combo.Items.Add(opt);
            }

            if (dynamicField.Options.Contains(savedValue, StringComparer.OrdinalIgnoreCase))
            {
                combo.SelectedItem = dynamicField.Options.First(o => o.Equals(savedValue, StringComparison.OrdinalIgnoreCase));
            }
            else if (dynamicField.Options.Contains(currSelected, StringComparer.OrdinalIgnoreCase))
            {
                combo.SelectedItem = dynamicField.Options.First(o => o.Equals(currSelected, StringComparison.OrdinalIgnoreCase));
            }
            else
            {
                string defVal = dynamicField.DefaultValue?.ToString() ?? "";
                string matchedDef = dynamicField.Options.FirstOrDefault(o => o.Equals(defVal, StringComparison.OrdinalIgnoreCase))
                    ?? dynamicField.Options.FirstOrDefault() ?? "";
                combo.SelectedItem = matchedDef;
                // Не перезаписываем _settingsManager принудительно, чтобы сохранить выбор пользователя,
                // если нужный элемент временно недоступен или список динамически перестраивается.
            }
        }
    }

    /// <summary>
    /// Выставляет видимость каждого сгенерированного элемента по условиям VisibleIf его поля.
    /// </summary>
    /// <param name="settingsGroup">Группа настроек скрипта.</param>
    private void ApplyElementVisibility(string settingsGroup)
    {
        foreach (var item in _generatedElements)
        {
            item.Element.Visibility = IsElementVisible(item.Field, settingsGroup) ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    /// <summary>
    /// Проверяет, должно ли поле быть видимым при текущих значениях настроек.
    /// </summary>
    /// <param name="field">Поле настройки.</param>
    /// <param name="settingsGroup">Группа настроек скрипта.</param>
    /// <returns>true, если поле видимо.</returns>
    private bool IsElementVisible(SettingField field, string settingsGroup)
    {
        if (field.VisibilityConditions != null && field.VisibilityConditions.Count > 0)
        {
            bool isCondVisible = true;
            foreach (var cond in field.VisibilityConditions)
            {
                object? targetDefVal = GetFieldDefaultValueByKey(cond.Key);
                string condValue = _settingsManager.GetSetting(
                    settingsGroup,
                    cond.Key,
                    targetDefVal?.ToString() ?? string.Empty);

                bool matches = false;
                foreach (var val in cond.Values)
                {
                    if (val.Equals(condValue, StringComparison.OrdinalIgnoreCase))
                    {
                        matches = true;
                        break;
                    }
                }

                if (cond.Negate)
                {
                    matches = !matches;
                }

                if (!matches)
                {
                    isCondVisible = false;
                    break;
                }
            }
            return isCondVisible;
        }

        if (string.IsNullOrEmpty(field.VisibleIfKey) || field.VisibleIfValues == null)
        {
            return true;
        }

        object? visibleIfDefVal = GetFieldDefaultValueByKey(field.VisibleIfKey);
        string controlValue = _settingsManager.GetSetting(
            settingsGroup,
            field.VisibleIfKey,
            visibleIfDefVal?.ToString() ?? string.Empty);

        bool isVisible = false;
        foreach (var val in field.VisibleIfValues)
        {
            if (val.Equals(controlValue, StringComparison.OrdinalIgnoreCase))
            {
                isVisible = true;
                break;
            }
        }

        return isVisible;
    }

    /// <summary>
    /// Выставляет активность элементов по условиям DisableConditions и тумблеру родительского экспандера.
    /// </summary>
    /// <param name="settingsGroup">Группа настроек скрипта.</param>
    private void ApplyElementEnabledState(string settingsGroup)
    {
        // Условия отключения читают значение и видимость управляющего поля по ключу:
        // индекс делает это за O(1), без линейного поиска по списку элементов на каждое поле.
        string GetCondValue(string key)
        {
            object? targetDefVal = GetFieldDefaultValueByKey(key);
            return _settingsManager.GetSetting(
                settingsGroup,
                key,
                targetDefVal?.ToString() ?? string.Empty);
        }

        bool IsControllerVisible(string key)
        {
            (SettingField Field, FrameworkElement Element) controller = FindElementByKey(key);
            // Неизвестный ключ трактуем как видимый, сохраняя прежнее поведение оценки по значению.
            return controller.Element == null || controller.Element.Visibility == Visibility.Visible;
        }

        foreach (var item in _generatedElements)
        {
            bool isParentExpanderOn = true;
            if (_childFieldToParentExpanderKey.TryGetValue(item.Field.Key, out string? parentExpanderKey))
            {
                object? parentDefVal = GetFieldDefaultValueByKey(parentExpanderKey);
                isParentExpanderOn = _settingsManager.GetSetting(
                    settingsGroup,
                    parentExpanderKey,
                    parentDefVal is bool pb && pb);
            }

            if (item.Field.DisableConditions != null && item.Field.DisableConditions.Count > 0)
            {
                // Универсальная оценка через SettingConditionEvaluator: условия, ссылающиеся
                // на скрытый управляющий параметр (настройка невыбранного энкодера), игнорируются.
                bool isDisabled = SettingConditionEvaluator.IsDisabled(item.Field, GetCondValue, IsControllerVisible);

                ApplyEnabledState(item.Element, !isDisabled && isParentExpanderOn);
            }
            else
            {
                ApplyEnabledState(item.Element, isParentExpanderOn);
            }
        }
    }

    /// <summary>
    /// Включает или выключает элемент с сохранением прозрачности содержимого.
    /// </summary>
    /// <param name="element">Элемент поля настройки.</param>
    /// <param name="enabled">Признак активности.</param>
    private static void ApplyEnabledState(FrameworkElement element, bool enabled)
    {
        if (element is Control ctrl)
        {
            ctrl.IsEnabled = enabled;
            // Для нативных Control (включая SettingsCard) WinUI 3 сам управляет визуальным
            // состоянием Disabled. Сбрасываем Opacity в 1.0, чтобы исключить наложение двойной прозрачности.
            ctrl.Opacity = 1.0;
        }
        else if (element is Grid grid)
        {
            foreach (var child in grid.Children)
            {
                if (child is Control childControl)
                {
                    childControl.IsEnabled = enabled;
                    childControl.Opacity = 1.0;
                }
            }

            grid.Opacity = enabled ? 1.0 : 0.5;
        }
        element.IsHitTestVisible = enabled;
    }

    /// <summary>
    /// Прячет группы настроек и их карточки, если внутри не осталось видимых элементов.
    /// </summary>
    private void ApplyGroupVisibility()
    {
        foreach (var group in _groups)
        {
            bool hasVisibleElements = group.Elements.Any(e => e.Visibility == Visibility.Visible);

            if (group.GroupPanel != null)
            {
                group.GroupPanel.Visibility = hasVisibleElements ? Visibility.Visible : Visibility.Collapsed;
            }

            if (group.CardBorder != null)
            {
                group.CardBorder.Visibility = hasVisibleElements ? Visibility.Visible : Visibility.Collapsed;
            }
        }
    }

    /// <summary>
    /// Создает визуальный контейнер для редактирования списков ключевых слов (KeywordList).
    /// Предоставляет пользователю полноширинную область со списком элементов, чекбоксами активности,
    /// текстовыми полями для ключевых слов и кнопками удаления, а также кнопкой добавления новых элементов.
    /// Все изменения синхронизируются в реальном времени с SettingsManager.
    /// </summary>
    private FrameworkElement CreateKeywordListContainer(string settingsGroup, SettingField field)
    {
        var mainStack = new StackPanel
        {
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Margin = new Thickness(0, 4, 0, 8)
        };

        // Заголовок и всплывающий комментарий
        var labelStack = new StackPanel { Spacing = 2 };
        labelStack.Children.Add(new TextBlock
        {
            Text = field.Label,
            FontSize = 14,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Style = (Style)Application.Current.Resources["SettingsPrimaryTextBlockStyle"]
        });

        labelStack.Children.Add(new TextBlock
        {
            Tag = "FieldComment",
            Text = field.Comment ?? string.Empty,
            FontSize = 12,
            Style = (Style)Application.Current.Resources["SettingsSecondaryTextBlockStyle"],
            TextWrapping = TextWrapping.Wrap,
            Visibility = string.IsNullOrEmpty(field.Comment) ? Visibility.Collapsed : Visibility.Visible
        });
        mainStack.Children.Add(labelStack);

        // Контейнер для списка строк ключевых слов
        var itemsStack = new StackPanel
        {
            Spacing = 6,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        mainStack.Children.Add(itemsStack);

        // Кнопка для добавления новой строки в список ключевых слов
        var addButton = new Button
        {
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                Children = {
                    new FontIcon { Glyph = "\uE710", FontSize = 12 }, // Иконка "+"
                    new TextBlock { Text = "Добавить слово", FontSize = 12 }
                }
            },
            Style = (Style)Application.Current.Resources["DefaultButtonStyle"],
            Margin = new Thickness(0, 4, 0, 0)
        };
        mainStack.Children.Add(addButton);

        // Извлекаем текущий список из кэша настроек или берем значение по умолчанию
        var defaultList = field.DefaultValue as List<Dictionary<string, object>> ?? new List<Dictionary<string, object>>();
        var currentList = _settingsManager.GetSetting(settingsGroup, field.Key, defaultList);

        // Локальная функция для сохранения списка в SettingsManager
        void SaveList()
        {
            ViewModel.CommitSetting(field.Key, CollectList());
        }

        // Набор правки без записи: используется на каждый keystroke,
        // фиксация выполняется один раз при потере фокуса или явном действии.
        void StageList()
        {
            ViewModel.StageSetting(field.Key, CollectList());
        }

        List<Dictionary<string, object>> CollectList()
        {
            var listToSave = new List<Dictionary<string, object>>();
            foreach (Grid row in itemsStack.Children.OfType<Grid>())
            {
                var checkBox = row.Children.OfType<CheckBox>().FirstOrDefault(c => c.Content == null);
                var textBox = row.Children.OfType<TextBox>().FirstOrDefault();
                var onlyPartCheckBox = row.Children.OfType<CheckBox>().FirstOrDefault(c => c.Content?.ToString() == "Только часть");
                if (checkBox != null && textBox != null)
                {
                    var itemDict = new Dictionary<string, object>
                    {
                        { "word", textBox.Text },
                        { "active", checkBox.IsChecked == true }
                    };
                    if (onlyPartCheckBox != null)
                    {
                        itemDict["only_part"] = onlyPartCheckBox.IsChecked == true;
                    }
                    listToSave.Add(itemDict);
                }
            }
            return listToSave;
        }

        // Вспомогательная локальная функция добавления строки ключевого слова в UI
        void AddKeywordRow(string word, bool isActive, bool isOnlyPart = false)
        {
            var rowGrid = new Grid
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Margin = new Thickness(0, 2, 0, 2)
            };
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(32) }); // Галочка
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) }); // Поле ввода

            bool isPatternField = field.Key == "text_patterns";
            if (isPatternField)
            {
                rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); // Только часть
            }
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); // Кнопка удаления

            var checkBox = new CheckBox
            {
                IsChecked = isActive,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(0),
                Padding = new Thickness(0),
                MinWidth = 0,
                MinHeight = 0
            };
            checkBox.Checked += (s, e) => SaveList();
            checkBox.Unchecked += (s, e) => SaveList();
            Grid.SetColumn(checkBox, 0);
            rowGrid.Children.Add(checkBox);

            var textBox = new TextBox
            {
                Text = word,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Center,
                Height = 32,
                Margin = new Thickness(0, 0, 8, 0)
            };
            textBox.TextChanged += (s, e) => StageList();
            textBox.LostFocus += (s, e) => SaveList();
            Grid.SetColumn(textBox, 1);
            rowGrid.Children.Add(textBox);

            if (isPatternField)
            {
                var onlyPartCheckBox = new CheckBox
                {
                    Content = "Только часть",
                    IsChecked = isOnlyPart,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 8, 0)
                };
                onlyPartCheckBox.Checked += (s, e) => SaveList();
                onlyPartCheckBox.Unchecked += (s, e) => SaveList();
                Grid.SetColumn(onlyPartCheckBox, 2);
                rowGrid.Children.Add(onlyPartCheckBox);
            }

            var deleteButton = new Button
            {
                Content = new FontIcon { Glyph = "\uE74D", FontSize = 12 }, // Иконка корзины
                Style = (Style)Application.Current.Resources["DefaultButtonStyle"],
                VerticalAlignment = VerticalAlignment.Center,
                Width = 32,
                Height = 32,
                Padding = new Thickness(0)
            };
            deleteButton.Click += (s, e) =>
            {
                itemsStack.Children.Remove(rowGrid);
                SaveList();
            };
            Grid.SetColumn(deleteButton, isPatternField ? 3 : 2);
            rowGrid.Children.Add(deleteButton);

            itemsStack.Children.Add(rowGrid);
        }

        // Отрисовка сохраненных элементов
        if (currentList != null)
        {
            foreach (var item in currentList)
            {
                string word = item.TryGetValue("word", out var w) ? w?.ToString() ?? "" : "";
                bool isActive = item.TryGetValue("active", out var act) && SafeGetBool(act);
                bool isOnlyPart = item.TryGetValue("only_part", out var op) && SafeGetBool(op);
                AddKeywordRow(word, isActive, isOnlyPart);
            }
        }

        // Действие при клике на кнопку добавления
        addButton.Click += (s, e) =>
        {
            AddKeywordRow("", true, false);
            SaveList();
        };

        return mainStack;
    }

    /// <summary>
    /// Создает интерактивный конструктор шаблонов имен файлов для скрипта разборки контейнера.
    /// Предоставляет текстовое поле, набор быстрых кнопок-тегов и панель живого предпросмотра.
    /// </summary>
    private FrameworkElement CreateNameFormatDesignerContainer(string settingsGroup, SettingField field)
    {
        var mainStack = new StackPanel
        {
            Spacing = 10,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Margin = new Thickness(0, 4, 0, 12)
        };

        // Заголовок настройки и комментарий
        var labelStack = new StackPanel { Spacing = 2 };
        labelStack.Children.Add(new TextBlock
        {
            Text = field.Label,
            FontSize = 14,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Style = (Style)Application.Current.Resources["SettingsPrimaryTextBlockStyle"],
            TextWrapping = TextWrapping.Wrap
        });

        labelStack.Children.Add(new TextBlock
        {
            Tag = "FieldComment",
            Text = field.Comment ?? string.Empty,
            FontSize = 12,
            Style = (Style)Application.Current.Resources["SettingsSecondaryTextBlockStyle"],
            TextWrapping = TextWrapping.Wrap,
            Visibility = string.IsNullOrEmpty(field.Comment) ? Visibility.Collapsed : Visibility.Visible
        });
        mainStack.Children.Add(labelStack);

        // Поле ввода шаблона
        var textBox = new TextBox
        {
            Text = _settingsManager.GetSetting(
                settingsGroup,
                field.Key,
                field.DefaultValue?.ToString() ?? string.Empty),
            PlaceholderText = "Введите шаблон (например, {original}_{lang}_{id})",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Margin = new Thickness(0, 2, 0, 2)
        };
        mainStack.Children.Add(textBox);

        // Сетка/панель быстрых тегов (кнопок-чипсов)
        var chipsLabel = new TextBlock
        {
            Text = "Доступные теги (нажмите для добавления):",
            FontSize = 12,
            FontWeight = Microsoft.UI.Text.FontWeights.Medium,
            Style = (Style)Application.Current.Resources["SettingsSecondaryTextBlockStyle"],
            TextWrapping = TextWrapping.Wrap
        };
        mainStack.Children.Add(chipsLabel);

        var chipsPanel = new VariableSizedWrapGrid
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemWidth = 140,
            ItemHeight = 36,
            Margin = new Thickness(0, 2, 0, 2)
        };

        var tags = new[]
        {
            (Tag: "{original}", Label: "Имя файла"),
            (Tag: "{lang}", Label: "Язык"),
            (Tag: "{id}", Label: "ID дорожки"),
            (Tag: "{title}", Label: "Заголовок"),
            (Tag: "{codec}", Label: "Кодек")
        };

        foreach (var (tag, tagLabel) in tags)
        {
            var btn = new Button
            {
                Content = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 6,
                    Children = {
                        new FontIcon { Glyph = "\uE710", FontSize = 10 },
                        new TextBlock { Text = tagLabel, FontSize = 12 }
                    }
                },
                Style = (Style)Application.Current.Resources["DefaultButtonStyle"],
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch,
                Margin = new Thickness(0, 0, 4, 4),
                CornerRadius = new CornerRadius(4)
            };

            btn.Click += (s, e) =>
            {
                int selectionStart = textBox.SelectionStart;
                string currentText = textBox.Text;
                string newText = currentText.Insert(selectionStart, tag);
                textBox.Text = newText;
                textBox.SelectionStart = selectionStart + tag.Length;
                textBox.Focus(FocusState.Programmatic);
            };

            chipsPanel.Children.Add(btn);
        }
        mainStack.Children.Add(chipsPanel);

        // Панель живого предпросмотра
        var previewBorder = new Border
        {
            Style = (Style)Application.Current.Resources["SettingsSecondaryCardBorderStyle"],
            Padding = new Thickness(12, 8, 12, 8),
            Margin = new Thickness(0, 4, 0, 4)
        };

        var previewStack = new StackPanel { Spacing = 2 };
        previewStack.Children.Add(new TextBlock
        {
            Text = "Предпросмотр имени файла:",
            FontSize = 12,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Style = (Style)Application.Current.Resources["SettingsSecondaryTextBlockStyle"],
            TextWrapping = TextWrapping.Wrap
        });

        var previewTextBlock = new TextBlock
        {
            Text = string.Empty,
            FontSize = 13,
            FontFamily = new FontFamily("Consolas"),
            Style = (Style)Application.Current.Resources["SettingsAccentTextBlockStyle"],
            TextWrapping = TextWrapping.Wrap
        };
        previewStack.Children.Add(previewTextBlock);
        previewBorder.Child = previewStack;
        mainStack.Children.Add(previewBorder);

        // Функция обновления предпросмотра
        void UpdateLocalPreview()
        {
            string pattern = textBox.Text;

            // Тестовые данные для отображения примера
            string originalStem = "Overlord - 01";
            string trackIdStr = "track03";
            string lang = "rus";
            string trackTitle = "TrackTitle";
            string trackCodec = "dts";

            // Симулируем логику FormatFilename
            string name = pattern;
            name = ReplacePlaceholderLocal(name, new[] { "{original}", "{original_name}", "{file_name}" }, originalStem);
            name = ReplacePlaceholderLocal(name, new[] { "{id}", "{track_id}" }, trackIdStr);
            name = ReplacePlaceholderLocal(name, new[] { "{title}", "{track_title}", "{name}" }, trackTitle);
            name = ReplacePlaceholderLocal(name, new[] { "{codec}", "{track_codec}" }, trackCodec);
            name = ReplacePlaceholderLocal(name, new[] { "{lang}", "{language}" }, lang);

            name = CleanSeparatorsLocal(name);
            if (string.IsNullOrWhiteSpace(name))
            {
                name = $"{originalStem}_{trackIdStr}";
            }

            previewTextBlock.Text = $"{name}.{trackCodec}";
        }

        // Подписываемся на события изменения текста
        textBox.TextChanged += (s, e) =>
        {
            ViewModel.StageSetting(field.Key, textBox.Text);
            UpdateLocalPreview();
        };

        textBox.LostFocus += (s, e) =>
        {
            ViewModel.CommitSetting(field.Key, textBox.Text);
        };

        // Первоначальное обновление предпросмотра
        UpdateLocalPreview();

        return mainStack;
    }

    private static string ReplacePlaceholderLocal(string template, string[] placeholders, string value)
    {
        foreach (var placeholder in placeholders)
        {
            if (template.Contains(placeholder, StringComparison.OrdinalIgnoreCase))
            {
                if (!string.IsNullOrEmpty(value))
                {
                    template = System.Text.RegularExpressions.Regex.Replace(template, System.Text.RegularExpressions.Regex.Escape(placeholder), value, System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                }
                else
                {
                    template = System.Text.RegularExpressions.Regex.Replace(template, "_" + System.Text.RegularExpressions.Regex.Escape(placeholder), "", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                    template = System.Text.RegularExpressions.Regex.Replace(template, System.Text.RegularExpressions.Regex.Escape(placeholder) + "_", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                    template = System.Text.RegularExpressions.Regex.Replace(template, "-" + System.Text.RegularExpressions.Regex.Escape(placeholder), "", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                    template = System.Text.RegularExpressions.Regex.Replace(template, System.Text.RegularExpressions.Regex.Escape(placeholder) + "-", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                    template = System.Text.RegularExpressions.Regex.Replace(template, System.Text.RegularExpressions.Regex.Escape(placeholder), "", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                }
            }
        }
        return template;
    }

    private static string CleanSeparatorsLocal(string name)
    {
        if (string.IsNullOrEmpty(name)) return string.Empty;

        // 1. Очистка пустых скобок, оставшихся от незаполненных плейсхолдеров
        name = System.Text.RegularExpressions.Regex.Replace(name, @"\[\s*\]", "");
        name = System.Text.RegularExpressions.Regex.Replace(name, @"\(\s*\)", "");
        name = System.Text.RegularExpressions.Regex.Replace(name, @"\{\s*\}", "");

        // 2. Схлопывание дублирующихся разделителей и пробелов
        name = System.Text.RegularExpressions.Regex.Replace(name, @"_+", "_");
        name = System.Text.RegularExpressions.Regex.Replace(name, @"-+", "-");
        name = System.Text.RegularExpressions.Regex.Replace(name, @"\s+", " ");
        name = System.Text.RegularExpressions.Regex.Replace(name, @"_-", "-");
        name = System.Text.RegularExpressions.Regex.Replace(name, @"-_", "-");

        return name.Trim('_', '-', ' ');
    }

    /// <summary>
    /// Безопасно извлекает булево значение из различных типов JsonElement и других объектов.
    /// </summary>
    private static bool SafeGetBool(object? obj)
    {
        if (obj == null) return false;
        if (obj is bool b) return b;
        if (obj is System.Text.Json.JsonElement elem)
        {
            if (elem.ValueKind == System.Text.Json.JsonValueKind.True) return true;
            if (elem.ValueKind == System.Text.Json.JsonValueKind.False) return false;
            if (elem.ValueKind == System.Text.Json.JsonValueKind.String)
            {
                return bool.TryParse(elem.GetString(), out var parsed) && parsed;
            }
            if (elem.ValueKind == System.Text.Json.JsonValueKind.Number)
            {
                return elem.TryGetInt32(out var val) && val != 0;
            }
        }
        try
        {
            return Convert.ToBoolean(obj);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Вызывается при изменении целочисленного параметра в интерфейсе.
    /// Значение уже зафиксировано обработчиком NumberBox, поэтому здесь выполняется
    /// только побочная логика без повторной записи в настройки.
    /// </summary>
    private void HandleIntSettingChanged(string settingsGroup, string key, int newValue)
    {
        if (_isInternalNumberBoxUpdate) return;

        // Универсальный пересчёт границ битрейта для любого кодека: префикс выводится из ключа поля.
        string? prefix = BitrateAutoMode.TryGetPrefix(key);
        if (prefix != null)
        {
            bool controllerOn = _settingsManager.GetSetting(settingsGroup, BitrateAutoMode.WithPrefix(prefix, "auto_bitrate"), true);
            if (controllerOn)
            {
                if (key.Equals(BitrateAutoMode.TargetBitrateKey(prefix), StringComparison.OrdinalIgnoreCase))
                {
                    RecalculateAutoBitrate(settingsGroup, BitrateAutoMode.WithPrefix(prefix, "auto_bitrate"), newValue);
                }
                else if (key.Equals(BitrateAutoMode.MaxBitrateKey(prefix), StringComparison.OrdinalIgnoreCase))
                {
                    int bufSize = newValue * 2;
                    UpdateIntSettingAndUI(BitrateAutoMode.BufsizeKey(prefix), bufSize);
                }
            }
        }

        UpdateVisibility(settingsGroup);
    }

    /// <summary>
    /// Выполняет авторасчет параметров битрейта (мин/макс битрейт, размер буфера) на основе целевого битрейта.
    /// Контроллер задаётся ключом (<c>auto_bitrate</c> или <c>&lt;префикс&gt;_auto_bitrate</c>), зависимые
    /// ключи выводятся из его префикса, поэтому механизм един для всех кодеков.
    /// </summary>
    public void RecalculateAutoBitrate(string settingsGroup, string controllerKey = "auto_bitrate", int? targetBitrate = null)
    {
        string? prefix = BitrateAutoMode.TryGetPrefix(controllerKey) ?? string.Empty;
        int vBr = targetBitrate ?? _settingsManager.GetSetting(settingsGroup, BitrateAutoMode.TargetBitrateKey(prefix), 4000);
        var (minBr, maxBr, bufSize) = BitrateAutoMode.ComputeBounds(vBr);

        UpdateIntSettingAndUI(BitrateAutoMode.MinBitrateKey(prefix), minBr);
        UpdateIntSettingAndUI(BitrateAutoMode.MaxBitrateKey(prefix), maxBr);
        UpdateIntSettingAndUI(BitrateAutoMode.BufsizeKey(prefix), bufSize);
    }

    private void ApplyFastestPresetOnLossless()
    {
        var presetsToSync = new[] { ("nvenc_preset", "p1"), ("x265_preset", "ultrafast"), ("x264_preset", "ultrafast") };
        foreach (var (key, fastest) in presetsToSync)
        {
            bool uiSynced = false;
            (SettingField Field, FrameworkElement Element) targetItem = FindElementByKey(key);
            if (targetItem.Element != null)
            {
                ComboBox? combo = FindChildElement<ComboBox>(targetItem.Element);
                if (combo != null && combo.Items.Count > 0)
                {
                    string? matchedOption = combo.Items.Cast<object>()
                        .Select(o => o.ToString() ?? "")
                        .FirstOrDefault(o => o.Equals(fastest, StringComparison.OrdinalIgnoreCase));
                    if (matchedOption != null)
                    {
                        if (!object.Equals(combo.SelectedItem, matchedOption))
                        {
                            combo.SelectedItem = matchedOption;
                        }
                        uiSynced = true;
                    }
                }
            }

            if (!uiSynced)
            {
                ViewModel.CommitSetting(key, fastest);
            }
        }
    }

    /// <summary>
    /// Сбрасывает флаг Lossless при выборе AV1 (NVENC): аппаратно не поддерживается,
    /// чекбокс обязан стать визуально выключенным, а не зависнуть включённым в disabled.
    /// Все комментарии на русском языке.
    /// </summary>
    private void ResetLosslessToOff(string settingsGroup)
    {
        if (!_settingsManager.GetSetting(settingsGroup, "lossless", false))
        {
            return;
        }

        ViewModel.CommitSetting("lossless", false);
        var losslessItem = FindElementByKey("lossless");
        if (losslessItem.Element == null)
        {
            return;
        }

        CheckBox? box = losslessItem.Element as CheckBox;
        if (box == null && losslessItem.Element is Grid grid)
        {
            box = grid.Children.OfType<CheckBox>().FirstOrDefault();
        }

        if (box != null && box.IsChecked != false)
        {
            _isInternalCheckBoxUpdate = true;
            box.IsChecked = false;
            _isInternalCheckBoxUpdate = false;
        }

        ToggleSwitch? toggle = FindChildElement<ToggleSwitch>(losslessItem.Element);
        if (toggle != null && toggle.IsOn)
        {
            toggle.IsOn = false;
        }
    }

    private void UpdateIntSettingAndUI(string key, int value)
    {
        ViewModel.CommitSetting(key, value);

        var targetItem = FindElementByKey(key);
        if (targetItem.Element != null)
        {
            NumberBox? numBox = targetItem.Element as NumberBox;
            if (numBox == null && targetItem.Element is Grid grid)
            {
                numBox = grid.Children.OfType<NumberBox>().FirstOrDefault();
            }

            if (numBox != null && Math.Abs(numBox.Value - value) > 0.0001)
            {
                _isInternalNumberBoxUpdate = true;
                numBox.Value = value;
                _isInternalNumberBoxUpdate = false;
            }
        }
    }

    private void AttachSearchHelpFlyout(Button button, TextBox textBox)
    {
        var flyout = new Flyout { Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.BottomEdgeAlignedRight };

        var mainStack = new StackPanel { Spacing = 6, Width = 280 };

        var title = new TextBlock
        {
            Text = "Шаблоны поиска",
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            FontSize = 14,
            Margin = new Thickness(0, 0, 0, 4)
        };
        var desc = new TextBlock
        {
            Text = "Нажмите на шаблон, чтобы скопировать:",
            FontSize = 12,
            Style = (Style)Application.Current.Resources["SettingsSecondaryTextBlockStyle"],
            Margin = new Thickness(0, 0, 0, 8)
        };

        mainStack.Children.Add(title);
        mainStack.Children.Add(desc);

        var variables = _settingsManager.SearchTemplates;

        foreach (var item in variables)
        {
            if (string.IsNullOrEmpty(item.Pattern)) continue;

            var rowGrid = new Grid { HorizontalAlignment = HorizontalAlignment.Stretch };
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var insertBtn = new Button
            {
                Content = new FontIcon { Glyph = "\uE710", FontSize = 10 },
                Style = (Style)Application.Current.Resources["DefaultButtonStyle"],
                Width = 32,
                Height = 32,
                Margin = new Thickness(0, 0, 6, 0),
                Padding = new Thickness(0),
                VerticalAlignment = VerticalAlignment.Center
            };
            insertBtn.Click += (s, e) =>
            {
                textBox.Text += item.Pattern;
                textBox.Focus(FocusState.Programmatic);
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
            rowStack.Children.Add(new TextBlock
            {
                Text = item.Pattern,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Style = (Style)Application.Current.Resources["SettingsAccentTextBlockStyle"]
            });
            rowStack.Children.Add(new TextBlock { Text = string.IsNullOrEmpty(item.Description) ? "" : $"— {CleanDescription(item.Description)}", FontSize = 12 });

            var copiedText = new TextBlock
            {
                Text = "Скопировано!",
                FontSize = 12,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Style = (Style)Application.Current.Resources["SettingsAccentTextBlockStyle"],
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Visibility = Visibility.Collapsed
            };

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

        flyout.Content = mainStack;
        button.Flyout = flyout;
    }

    /// <summary>
    /// Создает и привязывает всплывающее меню (Flyout) с шаблонами автозамены, копируемыми при клике.
    /// </summary>
    private void AttachReplaceHelpFlyout(Button button, TextBox textBox)
    {
        var flyout = new Flyout { Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.BottomEdgeAlignedRight };

        var mainStack = new StackPanel { Spacing = 6, Width = 280 };

        var title = new TextBlock
        {
            Text = "Переменные замены",
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            FontSize = 14,
            Margin = new Thickness(0, 0, 0, 4)
        };
        var desc = new TextBlock
        {
            Text = "Нажмите на шаблон, чтобы скопировать:",
            FontSize = 12,
            Style = (Style)Application.Current.Resources["SettingsSecondaryTextBlockStyle"],
            Margin = new Thickness(0, 0, 0, 8)
        };

        mainStack.Children.Add(title);
        mainStack.Children.Add(desc);

        var variables = _settingsManager.ReplaceTemplates;

        foreach (var item in variables)
        {
            if (string.IsNullOrEmpty(item.Pattern)) continue;

            var rowGrid = new Grid { HorizontalAlignment = HorizontalAlignment.Stretch };
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var insertBtn = new Button
            {
                Content = new FontIcon { Glyph = "\uE710", FontSize = 10 },
                Style = (Style)Application.Current.Resources["DefaultButtonStyle"],
                Width = 32,
                Height = 32,
                Margin = new Thickness(0, 0, 6, 0),
                Padding = new Thickness(0),
                VerticalAlignment = VerticalAlignment.Center
            };
            insertBtn.Click += (s, e) =>
            {
                textBox.Text += item.Pattern;
                textBox.Focus(FocusState.Programmatic);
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
            rowStack.Children.Add(new TextBlock
            {
                Text = item.Pattern,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Style = (Style)Application.Current.Resources["SettingsAccentTextBlockStyle"]
            });
            rowStack.Children.Add(new TextBlock { Text = string.IsNullOrEmpty(item.Description) ? "" : $"— {CleanDescription(item.Description)}", FontSize = 12 });

            var copiedText = new TextBlock
            {
                Text = "Скопировано!",
                FontSize = 12,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Style = (Style)Application.Current.Resources["SettingsAccentTextBlockStyle"],
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Visibility = Visibility.Collapsed
            };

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

        flyout.Content = mainStack;
        button.Flyout = flyout;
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

    private static void UpdateWhisperButtonVisuals(Button actionButton, bool downloaded)
    {
        if (downloaded)
        {
            actionButton.Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                Children =
                {
                    new FontIcon { Glyph = "\uE74D", FontSize = 13 },
                    new TextBlock { Text = "Удалить" }
                }
            };
            actionButton.ClearValue(Button.StyleProperty);
        }
        else
        {
            actionButton.Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                Children =
                {
                    new FontIcon { Glyph = "\uE896", FontSize = 13 },
                    new TextBlock { Text = "Загрузить" }
                }
            };
            actionButton.Style = (Style)Application.Current.Resources["AccentButtonStyle"];
        }
    }

    /// <summary>
    /// Создает интерактивный элемент управления для модели Whisper:
    /// Кнопка «Загрузить» / «Удалить» с отображением ProgressRing, процентов прогресса и кнопкой отмены.
    /// </summary>
    private FrameworkElement CreateWhisperModelActionControl(SettingField field, string settingsGroup)
    {
        string modelKey = field.DefaultValue?.ToString() ?? field.Key.Replace("whisper_model_action_", "");
        var container = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center
        };

        if (_whisperModelManager == null)
        {
            return container;
        }

        bool isDownloaded = _whisperModelManager.IsModelDownloaded(modelKey);
        bool isDownloading = _whisperModelManager.IsModelDownloading(modelKey);
        int currentProgress = isDownloading ? _whisperModelManager.GetModelDownloadProgress(modelKey) : 0;

        var actionButton = new Button
        {
            MinWidth = 110,
            Height = 34,
            VerticalAlignment = VerticalAlignment.Center,
            IsEnabled = !isDownloading
        };

        var progressRing = new ProgressRing
        {
            Width = 18,
            Height = 18,
            IsActive = isDownloading,
            Visibility = isDownloading ? Visibility.Visible : Visibility.Collapsed,
            VerticalAlignment = VerticalAlignment.Center
        };

        var progressText = new TextBlock
        {
            Text = $"{currentProgress}%",
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = isDownloading ? Visibility.Visible : Visibility.Collapsed,
            Style = (Style)Application.Current.Resources["SettingsSecondaryTextBlockStyle"]
        };

        var cancelButton = new Button
        {
            Content = "\uE711",
            FontFamily = (Microsoft.UI.Xaml.Media.FontFamily)Application.Current.Resources["SymbolThemeFontFamily"],
            Width = 34,
            Height = 34,
            Padding = new Thickness(0),
            Visibility = isDownloading ? Visibility.Visible : Visibility.Collapsed,
            VerticalAlignment = VerticalAlignment.Center
        };
        ToolTipService.SetToolTip(cancelButton, "Отменить загрузку");

        UpdateWhisperButtonVisuals(actionButton, isDownloaded);

        // Регистрируем элементы управления модели в реестре активных контролов для получения событий прогресса
        _whisperActionControls[modelKey] = (actionButton, progressRing, progressText, cancelButton);

        cancelButton.Click += (s, e) =>
        {
            CancelWhisperDownload(modelKey);
        };

        actionButton.Click += async (s, e) =>
        {
            bool currentDownloaded = _whisperModelManager.IsModelDownloaded(modelKey);
            if (currentDownloaded)
            {
                // Подтверждение удаления
                var modelInfo = _whisperModelManager.GetModelInfo(modelKey);
                string title = "Удаление модели Whisper";
                string prompt = $"Вы действительно хотите удалить файл модели '{modelInfo?.DisplayName ?? modelKey}' с диска?";

                bool confirm = await _dialogService.ShowConfirmationAsync(title, prompt, "Удалить", "Отмена");
                if (confirm)
                {
                    _whisperModelManager.DeleteModel(modelKey);
                    UpdateWhisperButtonVisuals(actionButton, false);
                    UpdateVisibility(settingsGroup);
                }
                return;
            }

            // Запуск скачивания модели через центральный менеджер
            actionButton.IsEnabled = false;
            progressRing.Visibility = Visibility.Visible;
            progressRing.IsActive = true;
            progressText.Visibility = Visibility.Visible;
            progressText.Text = "0%";
            cancelButton.Visibility = Visibility.Visible;

            // Запуск скачивания модели через центральный менеджер.
            // Сквозной токен связывает кнопку отмены с ожидающей задачей (ишью #122).
            CancellationTokenSource downloadCts = new();
            _whisperDownloadSources[modelKey] = downloadCts;

            _ = Task.Run(async () =>
            {
                try
                {
                    await _whisperModelManager.DownloadModelAsync(modelKey, cancellationToken: downloadCts.Token).ConfigureAwait(false);
                }
                finally
                {
                    if (_whisperDownloadSources.TryGetValue(modelKey, out CancellationTokenSource? current) &&
                        ReferenceEquals(current, downloadCts))
                    {
                        _whisperDownloadSources.Remove(modelKey);
                    }

                    try
                    {
                        downloadCts.Dispose();
                    }
                    catch (ObjectDisposedException)
                    {
                    }
                }
            });
        };

        container.Children.Add(progressRing);
        container.Children.Add(progressText);
        container.Children.Add(actionButton);
        container.Children.Add(cancelButton);

        return container;
    }

    /// <summary>
    /// Отменяет загрузку модели Whisper: гасит локальный токен ожидания
    /// и просит менеджер прервать сетевую операцию (ишью #122).
    /// </summary>
    private void CancelWhisperDownload(string modelKey)
    {
        if (_whisperDownloadSources.TryGetValue(modelKey, out CancellationTokenSource? source) && source is not null)
        {
            try
            {
                source.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        _whisperModelManager?.CancelDownload(modelKey);
    }

    private void OnFilesQueueCollectionChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        App.CurrentMainWindow?.DispatcherQueue?.TryEnqueue(() =>
        {
            UpdatePreview();
        });
    }

    private void UpdatePreview()
    {
        if (_previewPanel == null || _activeScript == null) return;

        _previewPanel.Children.Clear();

        var files = _activeScript.FilesQueue;
        if (files == null || files.Count == 0)
        {
            _previewPanel.Children.Add(new TextBlock
            {
                Text = "Добавьте файлы в очередь, чтобы увидеть предпросмотр переименования",
                FontSize = 12,
                Style = (Style)Application.Current.Resources["SettingsSecondaryTextBlockStyle"],
                FontStyle = Windows.UI.Text.FontStyle.Italic,
                Margin = new Thickness(0, 4, 0, 0)
            });
            return;
        }

        // Чтение через ViewModel учитывает несохранённые правки текущего поля,
        // поэтому предпросмотр остаётся живым без записи на каждый keystroke.
        bool renameEnabled;
        string pattern;
        bool localOverride = ViewModel.GetSetting("LocalRenameOverride", false);
        if (localOverride)
        {
            pattern = ViewModel.GetSetting("LocalRenameSearch", string.Empty);
            renameEnabled = !string.IsNullOrEmpty(pattern);
        }
        else
        {
            renameEnabled = _settingsManager.RenameEnableRegex;
            pattern = _settingsManager.RenameRegexSearch;
        }

        if (!renameEnabled || string.IsNullOrEmpty(pattern))
        {
            _previewPanel.Children.Add(new TextBlock
            {
                Text = "Переименование выключено или шаблон поиска пуст",
                FontSize = 12,
                Style = (Style)Application.Current.Resources["SettingsSecondaryTextBlockStyle"],
                FontStyle = Windows.UI.Text.FontStyle.Italic,
                Margin = new Thickness(0, 4, 0, 0)
            });
            return;
        }

        int maxFiles = _isPreviewExpanded ? files.Count : 5;
        var previewStack = new StackPanel { Spacing = 6, HorizontalAlignment = HorizontalAlignment.Stretch };

        // Собираем текущие настройки для предпросмотра
        var settings = new Dictionary<string, object>();
        foreach (var field in _activeScript.GetFullSettingsSchema())
        {
            if (field.Type != SettingType.Subtitle)
            {
                settings[field.Key] = ViewModel.GetSetting(field.Key, field.DefaultValue!);
            }

            if (field.ChildFields != null && field.ChildFields.Count > 0)
            {
                foreach (var child in field.ChildFields)
                {
                    if (child.Type != SettingType.Subtitle)
                    {
                        settings[child.Key] = ViewModel.GetSetting(child.Key, child.DefaultValue!);
                    }
                }
            }
        }

        for (int i = 0; i < Math.Min(files.Count, maxFiles); i++)
        {
            var file = files[i];
            string previewOutPath = _activeScript.GetPreviewOutputPath(file.FilePath, file.FilePath, i + 1, settings);
            string newName = Path.GetFileName(previewOutPath);

            var rowGrid = new Grid { HorizontalAlignment = HorizontalAlignment.Stretch };
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var oldText = new TextBlock
            {
                Text = file.FileName,
                FontSize = 12,
                Style = (Style)Application.Current.Resources["SettingsSecondaryTextBlockStyle"],
                TextTrimming = TextTrimming.CharacterEllipsis,
                HorizontalAlignment = HorizontalAlignment.Left
            };
            Grid.SetColumn(oldText, 0);
            rowGrid.Children.Add(oldText);

            var arrow = new TextBlock
            {
                Text = " ➜ ",
                FontSize = 12,
                Style = (Style)Application.Current.Resources["SettingsTertiaryTextBlockStyle"],
                Margin = new Thickness(8, 0, 8, 0),
                HorizontalAlignment = HorizontalAlignment.Center
            };
            Grid.SetColumn(arrow, 1);
            rowGrid.Children.Add(arrow);

            var newText = new TextBlock
            {
                Text = newName,
                FontSize = 12,
                TextTrimming = TextTrimming.CharacterEllipsis,
                HorizontalAlignment = HorizontalAlignment.Left
            };

            if (newName != file.FileName)
            {
                if (Application.Current.Resources.TryGetValue("SuccessStrokeBrush", out var brushObj) && brushObj is Brush successBrush)
                {
                    newText.Foreground = successBrush;
                }
                else
                {
                    newText.Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 107, 194, 133));
                }
                newText.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
            }
            else
            {
                newText.Style = (Style)Application.Current.Resources["SettingsSecondaryTextBlockStyle"];
            }

            Grid.SetColumn(newText, 2);
            rowGrid.Children.Add(newText);

            previewStack.Children.Add(rowGrid);
        }

        if (files.Count > 5 && !_isPreviewExpanded)
        {
            // Кнопка-ссылка для разворачивания всего списка
            var expandBtn = new HyperlinkButton
            {
                Content = $"... и ещё {files.Count - 5} файлов",
                FontSize = 11,
                Padding = new Thickness(0),
                Margin = new Thickness(0, 2, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Left
            };
            expandBtn.Click += (s, e) =>
            {
                _isPreviewExpanded = true;
                UpdatePreview();
            };
            previewStack.Children.Add(expandBtn);
        }
        else if (_isPreviewExpanded && files.Count > 5)
        {
            // Кнопка сворачивания обратно
            var collapseBtn = new HyperlinkButton
            {
                Content = "Свернуть",
                FontSize = 11,
                Padding = new Thickness(0),
                Margin = new Thickness(0, 2, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Left
            };
            collapseBtn.Click += (s, e) =>
            {
                _isPreviewExpanded = false;
                UpdatePreview();
            };
            previewStack.Children.Add(collapseBtn);
        }

        _previewPanel.Children.Add(previewStack);
    }

    private static List<T> FindChildElements<T>(DependencyObject? parent, Func<T, bool>? predicate = null)
        where T : DependencyObject
    {
        var found = new List<T>();
        CollectChildElements(parent, predicate, found);
        return found;
    }

    private static void CollectChildElements<T>(DependencyObject? parent, Func<T, bool>? predicate, List<T> found)
        where T : DependencyObject
    {
        if (parent is null)
        {
            return;
        }

        if (parent is Panel panel)
        {
            foreach (DependencyObject child in panel.Children)
            {
                if (child is T typed && (predicate is null || predicate(typed)))
                {
                    found.Add(typed);
                }

                CollectChildElements(child, predicate, found);
            }

            return;
        }

        if (parent is ContentControl contentControl && contentControl.Content is DependencyObject content)
        {
            if (content is T typedContent && (predicate is null || predicate(typedContent)))
            {
                found.Add(typedContent);
            }

            CollectChildElements(content, predicate, found);
            return;
        }

        try
        {
            int count = VisualTreeHelper.GetChildrenCount(parent);
            for (int i = 0; i < count; i++)
            {
                DependencyObject child = VisualTreeHelper.GetChild(parent, i);
                if (child is T typed && (predicate is null || predicate(typed)))
                {
                    found.Add(typed);
                }

                CollectChildElements(child, predicate, found);
            }
        }
        catch (Exception)
        {
            // Дерево изменилось во время обхода: возвращаем уже найденное.
        }
    }

    private static T? FindChildElement<T>(DependencyObject parent, Func<T, bool>? predicate = null) where T : DependencyObject
    {
        if (parent == null) return null;

        if (parent is Panel panel)
        {
            foreach (var child in panel.Children)
            {
                if (child is T typedChild && (predicate == null || predicate(typedChild)))
                    return typedChild;

                var result = FindChildElement<T>(child, predicate);
                if (result != null) return result;
            }
        }
        else if (parent is ContentControl cc && cc.Content is DependencyObject contentDep)
        {
            if (contentDep is T typedContent && (predicate == null || predicate(typedContent)))
                return typedContent;

            var result = FindChildElement<T>(contentDep, predicate);
            if (result != null) return result;
        }

        try
        {
            int count = VisualTreeHelper.GetChildrenCount(parent);
            for (int i = 0; i < count; i++)
            {
                var child = VisualTreeHelper.GetChild(parent, i);
                if (child is T typedChild && (predicate == null || predicate(typedChild)))
                    return typedChild;

                var result = FindChildElement<T>(child, predicate);
                if (result != null) return result;
            }
        }
        catch { }

        return null;
    }
}
