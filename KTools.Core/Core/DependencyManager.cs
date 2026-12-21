// -*- coding: utf-8 -*-

using KTools_App.Diagnostics;
using KTools_App.Encoders;
using KTools_App.Services.Contracts;

namespace KTools_App.Core;

/// <summary>
/// Перечисление, представляющее текущий статус внешней бинарной зависимости.
/// </summary>
public enum DependencyStatus
{
    /// <summary>Зависимость успешно установлена и верифицирована.</summary>
    Installed,
    /// <summary>Зависимость отсутствует на диске.</summary>
    NotInstalled,
    /// <summary>Выполняется асинхронное скачивание архива.</summary>
    Downloading,
    /// <summary>Выполняется распаковка архивных файлов.</summary>
    Extracting,
    /// <summary>Произошла ошибка при скачивании, распаковке или верификации.</summary>
    Error
}

/// <summary>
/// Потокобезопасный синглтон-менеджер для проверки, скачивания, верификации и удаления внешних зависимостей.
/// Инкапсулирует логику сетевого взаимодействия и интеграции с системным декомпрессором.
/// </summary>
public partial class DependencyManager : IDependencyManager
{
    private const string SourceName = nameof(DependencyManager);

    private readonly ILogService _logService;
    private readonly IPathManager _pathManager;
    private readonly ISettingsManager _settingsManager;
    private readonly IHardwareCapabilityCache _hardwareCache;

    /// <summary>
    /// Группа настроек для источника бинарников зависимостей (ишью 54).
    /// Ключи: «&lt;ключ зависимости&gt;.Path» (строка) и «&lt;ключ зависимости&gt;.UseSystemPath» (флаг).
    /// </summary>
    public const string BinarySourceSettingsGroup = "BinarySources";

    /// <summary>
    /// Текущий каталог bin. Запрашивается через IPathManager при каждом обращении,
    /// а не фиксируется в конструкторе: смена базового каталога (например, после
    /// миграции данных в LocalAppData) не оставляет устаревшего пути.
    /// </summary>
    private string BinDir => _pathManager.GetBinDirectory();

    private readonly Dictionary<string, DependencyStatus> _statuses = new();
    private readonly List<DependencyInfo> _registry = new();
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly HttpClient _httpClient;
    private readonly Dictionary<string, CancellationTokenSource> _activeDownloads = new();
    private readonly Dictionary<string, int> _downloadProgress = new();
    private readonly Dictionary<string, string> _downloadSpeed = new();
    private readonly DependencyArchiveExtractor _archiveExtractor;

    /// <summary>Событие, возникающее при изменении статуса любой из зависимостей.</summary>
    public event Action<string, DependencyStatus>? StatusChanged;

    /// <summary>Событие прогресса скачивания зависимости (ключ, процент выполнения от 0 до 100).</summary>
    public event Action<string, int>? ProgressChanged;

    /// <summary>Событие обновления скорости скачивания зависимости (ключ, форматированная строка скорости).</summary>
    public event Action<string, string>? SpeedUpdated;

    /// <summary>Событие завершения процесса установки зависимости (ключ, признак успеха, сообщение об ошибке).</summary>
    public event Action<string, bool, string>? InstallFinished;

    /// <summary>
    /// Инициализирует новый экземпляр класса DependencyManager с внедрением зависимостей.
    /// </summary>
    public DependencyManager(
        ILogService logService,
        IPathManager pathManager,
        IHttpClientFactory httpClientFactory,
        ISettingsManager settingsManager,
        IHardwareCapabilityCache hardwareCache)
    {
        _logService = logService ?? throw new ArgumentNullException(nameof(logService));
        _pathManager = pathManager ?? throw new ArgumentNullException(nameof(pathManager));
        _httpClientFactory = httpClientFactory ?? throw new ArgumentNullException(nameof(httpClientFactory));
        _settingsManager = settingsManager ?? throw new ArgumentNullException(nameof(settingsManager));
        _hardwareCache = hardwareCache ?? throw new ArgumentNullException(nameof(hardwareCache));
        _archiveExtractor = new DependencyArchiveExtractor(_logService);
        _httpClient = _httpClientFactory.CreateClient("DefaultClient");
        _httpClient.Timeout = TimeSpan.FromMinutes(10);

        if (_httpClient.DefaultRequestHeaders.UserAgent.Count == 0)
        {
            _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("KTools-DependencyManager-WinUI3");
        }

        InitializeRegistry();
        LoadBinarySourceOverrides();
        RefreshAllStatuses();
    }

    /// <summary>
    /// Инициализирует внутренний реестр зависимостей KTools.
    /// </summary>
    private void InitializeRegistry()
    {
        _registry.AddRange(DependencyRegistryCatalog.CreateDefault());
    }

    /// <summary>
    /// Возвращает список всех зарегистрированных зависимостей.
    /// </summary>
    public IReadOnlyList<DependencyInfo> GetRegistry() => _registry;

    /// <summary>
    /// Сканирует диск и обновляет статусы всех зависимостей.
    /// </summary>
    public void RefreshAllStatuses()
    {
        lock (_statuses)
        {
            foreach (var dep in _registry)
            {
                // Не сбрасываем статус, если в данный момент для зависимости выполняется скачивание или распаковка
                if (_statuses.TryGetValue(dep.Key, out var currentStatus) &&
                    (currentStatus == DependencyStatus.Downloading || currentStatus == DependencyStatus.Extracting))
                {
                    continue;
                }

                lock (_activeDownloads)
                {
                    if (_activeDownloads.ContainsKey(dep.Key))
                    {
                        continue;
                    }
                }

                bool present = IsBinaryPresent(dep);
                _statuses[dep.Key] = present ? DependencyStatus.Installed : DependencyStatus.NotInstalled;
            }
        }
    }

    /// <summary>
    /// Проверяет физическое наличие исполняемого файла-маркера для указанной зависимости.
    /// Только дешёвые проверки File.Exists: версионные пробы здесь запрещены,
    /// чтобы конструктор и RefreshAllStatuses оставались лёгкими.
    /// </summary>
    private bool IsBinaryPresent(DependencyInfo dep)
    {
        // Для декодеров eac3to проверяем наличие системных DirectShow-фильтров Nero в Windows
        if (dep.Key.Equals("eac3to_decoders", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                // Проверяем как SysWOW64 (для 32-битного фильтра на 64-битной ОС), так и System32
                string sysWow64Path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.SystemX86), "NeAudio2.ax");
                string system32Path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "NeAudio2.ax");
                return File.Exists(sysWow64Path) || File.Exists(system32Path);
            }
            catch (Exception ex)
            {
                _logService.Write(
                    "dependency.nero_probe_failed",
                    LogLevel.Error,
                    LogStatus.Failed,
                    "Ошибка при проверке установленных декодеров Nero",
                    ex,
                    "DependencyManager",
                    properties: LogProps
                        .Create("Tool", "eac3to_decoders")
                        .With("ErrorCode", "NERO_DECODER_PROBE_FAILED"));
                return false;
            }
        }

        // Проверяем только наличие файлов (дёшево): проверка версии Node.js через
        // FileVersionInfo выполняется лениво при первом запросе версии, а не здесь.
        // 1. Проверяем локальный путь релиза
        string localPath = Path.Combine(BinDir, dep.Subfolder, dep.VerifyBinary);
        if (File.Exists(localPath))
        {
            return true;
        }

        // 2. Проверяем режим разработки (через PathManager)
        string resolvedPath = _pathManager.GetBinaryPath(dep.VerifyBinary);
        if (File.Exists(resolvedPath) && !resolvedPath.Equals(dep.VerifyBinary, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    /// <summary>
    /// Возвращает текущий статус указанной зависимости.
    /// </summary>
    public DependencyStatus GetStatus(string key)
    {
        lock (_statuses)
        {
            return _statuses.TryGetValue(key, out var status) ? status : DependencyStatus.NotInstalled;
        }
    }

    /// <summary>
    /// Устанавливает и сообщает статус зависимости.
    /// </summary>
    private void SetStatus(string key, DependencyStatus status)
    {
        lock (_statuses)
        {
            _statuses[key] = status;
        }
        StatusChanged?.Invoke(key, status);
    }

    /// <summary>
    /// Возвращает признак того, установлена ли зависимость.
    /// </summary>
    public bool IsInstalled(string key)
    {
        var dep = _registry.FirstOrDefault(d => d.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
        return dep != null && IsBinaryPresent(dep);
    }

    /// <summary>
    /// Возвращает источник исполняемого файла зависимости (ишью 54).
    /// Неизвестный ключ считается встроенным: поведение не меняется.
    /// </summary>
    /// <param name="key">Уникальный ключ зависимости.</param>
    /// <returns>Текущий источник бинарника.</returns>
    public BinarySource GetBinarySource(string key)
    {
        var dep = _registry.FirstOrDefault(d => d.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
        if (dep == null)
        {
            return BinarySource.Builtin;
        }

        string custom = _settingsManager.GetSetting(BinarySourceSettingsGroup, dep.Key + ".Path", string.Empty) ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(custom))
        {
            return BinarySource.Custom;
        }

        bool useSystemPath = _settingsManager.GetSetting(BinarySourceSettingsGroup, dep.Key + ".UseSystemPath", false);
        return useSystemPath ? BinarySource.SystemPath : BinarySource.Builtin;
    }

    /// <summary>
    /// Возвращает путь к исполняемому файлу, указанный вручную, или null.
    /// </summary>
    /// <param name="key">Уникальный ключ зависимости.</param>
    /// <returns>Сохранённый путь или null, если свой путь не задан.</returns>
    public string? GetCustomBinaryPath(string key)
    {
        var dep = _registry.FirstOrDefault(d => d.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
        if (dep == null)
        {
            return null;
        }

        string custom = _settingsManager.GetSetting(BinarySourceSettingsGroup, dep.Key + ".Path", string.Empty) ?? string.Empty;
        return string.IsNullOrWhiteSpace(custom) ? null : custom;
    }

    /// <summary>
    /// Возвращает текущий эффективный путь к исполняемому файлу зависимости
    /// с учётом источника: свой путь, резолв PATH или встроенный bin/.
    /// Для системного компонента без бинарника и неизвестного ключа — пустая строка.
    /// </summary>
    /// <param name="key">Уникальный ключ зависимости.</param>
    /// <returns>Эффективный путь или пустая строка.</returns>
    public string GetEffectiveBinaryPath(string key)
    {
        var dep = _registry.FirstOrDefault(d => d.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
        if (dep == null || IsSystemComponentWithoutBinary(dep))
        {
            return string.Empty;
        }

        if (GetBinarySource(key) == BinarySource.Custom)
        {
            return GetCustomBinaryPath(key) ?? string.Empty;
        }

        string resolved = _pathManager.GetBinaryPath(dep.VerifyBinary);
        if (GetBinarySource(key) == BinarySource.SystemPath && !File.Exists(resolved))
        {
            return string.Empty;
        }

        return resolved;
    }

    /// <summary>
    /// Задаёт путь к исполняемому файлу зависимости вручную (ишью 54).
    /// Путь сохраняется в настройках и переживает перезапуск, переопределение
    /// применяется к PathManager, кэши версий и резолва инвалидируются.
    /// </summary>
    /// <param name="key">Уникальный ключ зависимости.</param>
    /// <param name="fullPath">Абсолютный путь к исполняемому файлу.</param>
    /// <returns>Результат операции сохранения.</returns>
    public PersistenceResult SetCustomBinaryPath(string key, string fullPath)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            throw new ArgumentException("Ключ зависимости не задан.", nameof(key));
        }

        var dep = _registry.FirstOrDefault(d => d.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
        if (dep == null)
        {
            _logService.Write(
                "dependency.binary_source.unknown_key",
                LogLevel.Error,
                LogStatus.Failed,
                $"Не удалось задать свой путь: зависимость '{LogRedactor.CompactSafeToken(key)}' не найдена в реестре",
                source: SourceName,
                properties: LogProps
                    .Create("Key", LogRedactor.CompactSafeToken(key))
                    .With("ErrorCode", "DEPENDENCY_NOT_IN_MANIFEST"));
            return PersistenceResult.Failed(
                PersistenceErrorCodes.NotApplied,
                "Зависимость не найдена в реестре компонентов.",
                null);
        }

        if (IsSystemComponentWithoutBinary(dep))
        {
            _logService.Write(
                "dependency.binary_source.unsupported",
                LogLevel.Warning,
                LogStatus.Skipped,
                $"Для системного компонента '{dep.DisplayName}' свой путь не задаётся",
                source: SourceName,
                properties: LogProps
                    .Create("Key", LogRedactor.CompactSafeToken(dep.Key))
                    .With("ErrorCode", "BINARY_SOURCE_UNSUPPORTED"));
            return PersistenceResult.Failed(
                PersistenceErrorCodes.NotApplied,
                "Для системного компонента свой путь не задаётся.",
                null);
        }

        if (string.IsNullOrWhiteSpace(fullPath))
        {
            return PersistenceResult.Failed(
                PersistenceErrorCodes.InvalidPath,
                "Путь к исполняемому файлу не задан.",
                null);
        }

        string normalized;
        try
        {
            normalized = Path.GetFullPath(fullPath);
        }
        catch (Exception ex)
        {
            _logService.Write(
                "dependency.binary_source.invalid_path",
                LogLevel.Warning,
                LogStatus.Failed,
                $"Указанный путь зависимости '{dep.DisplayName}' некорректен",
                ex,
                SourceName,
                properties: LogProps
                    .Create("Key", LogRedactor.CompactSafeToken(dep.Key))
                    .With("ErrorCode", "BINARY_SOURCE_INVALID_PATH"));
            return PersistenceResult.Failed(
                PersistenceErrorCodes.InvalidPath,
                "Указанный путь некорректен.",
                ex);
        }

        if (!File.Exists(normalized))
        {
            _logService.Write(
                "dependency.binary_source.missing_file",
                LogLevel.Warning,
                LogStatus.Skipped,
                $"Указанный файл зависимости '{dep.DisplayName}' отсутствует на диске, статус — «Не установлено»",
                source: SourceName,
                properties: LogProps
                    .Create("Key", LogRedactor.CompactSafeToken(dep.Key))
                    .With("FileName", LogProps.FileName(normalized)));
        }

        // Ишью 54: валидация комплекта QAAC при ручном пути. QAAC не работает без
        // рантайма Apple Application Support рядом с qaac64.exe — неполный комплект
        // отклоняется с понятной ошибкой, настройка не сохраняется.
        string? bundleError = ValidateQaacBundle(dep.Key, normalized);
        if (bundleError != null)
        {
            _logService.Write(
                "dependency.binary_source.incomplete_bundle",
                LogLevel.Warning,
                LogStatus.Failed,
                $"Свой путь для '{dep.DisplayName}' отклонён: комплект рантайма неполный",
                source: SourceName,
                properties: LogProps
                    .Create("Key", LogRedactor.CompactSafeToken(dep.Key))
                    .With("FileName", LogProps.FileName(normalized))
                    .With("ErrorCode", "BINARY_SOURCE_INCOMPLETE"));
            return PersistenceResult.Failed(
                PersistenceErrorCodes.InvalidPath,
                bundleError,
                null);
        }

        PersistenceResult stored = PersistenceResult.Normalize(
            _settingsManager.SetSetting(BinarySourceSettingsGroup, dep.Key + ".Path", normalized));
        if (stored.IsFailure)
        {
            return stored;
        }

        // Свой путь имеет высший приоритет: флаг PATH гасится, чтобы после
        // сброса к встроенным не всплывал неожиданный источник.
        _settingsManager.SetSetting(BinarySourceSettingsGroup, dep.Key + ".UseSystemPath", false);
        _pathManager.SetCustomBinaryPath(dep.VerifyBinary, normalized);
        InvalidateVersionCache(dep.Key);

        _logService.Write(
            SettingsEventIds.Changed,
            LogLevel.Info,
            LogStatus.Changed,
            $"Источник зависимости '{dep.DisplayName}' переключён на путь, указанный вручную",
            source: SourceName,
            properties: LogProps
                .Create("Key", LogRedactor.CompactSafeToken(dep.Key))
                .With("Value", LogProps.FileName(normalized)));

        RefreshAllStatuses();
        StatusChanged?.Invoke(key, GetStatus(key));
        return stored;
    }

    /// <summary>
    /// Проверяет полноту комплекта QAAC для пути, указанного вручную (ишью 54).
    /// Для остальных зависимостей всегда возвращает null (валидация не требуется).
    /// </summary>
    /// <param name="key">Ключ зависимости в реестре.</param>
    /// <param name="normalizedPath">Нормализованный абсолютный путь к исполняемому файлу.</param>
    /// <returns>Текст ошибки для пользователя или null, если комплект полный.</returns>
    private static string? ValidateQaacBundle(string key, string normalizedPath)
    {
        if (!key.Equals("qaac", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        string fileName = Path.GetFileName(normalizedPath);
        if (!fileName.StartsWith("qaac", StringComparison.OrdinalIgnoreCase))
        {
            return "Выбранный файл не похож на QAAC: ожидается qaac64.exe из комплекта с рантаймом Apple Application Support.";
        }

        string? directory = Path.GetDirectoryName(normalizedPath);
        if (string.IsNullOrEmpty(directory))
        {
            return "Неполный комплект QAAC: рядом с qaac64.exe отсутствует рантайм Apple Application Support (QTfiles64/CoreAudioToolbox.dll).";
        }

        // Рантайм Apple лежит в подпапке QTfiles64 (варианты регистра) либо рядом с exe.
        string[] runtimeFolders = { "QTfiles64", "QTFiles64", "QTFiles", "QTfiles" };
        foreach (string folder in runtimeFolders)
        {
            if (File.Exists(Path.Combine(directory, folder, "CoreAudioToolbox.dll")))
            {
                return null;
            }
        }

        if (File.Exists(Path.Combine(directory, "CoreAudioToolbox.dll")))
        {
            return null;
        }

        return "Неполный комплект QAAC: рядом с qaac64.exe отсутствует рантайм Apple Application Support (QTfiles64/CoreAudioToolbox.dll).";
    }

    /// <summary>
    /// Включает или выключает поиск исполняемого файла в системном PATH (ишью 54).
    /// Настройка сохраняется, кэши версий и резолва инвалидируются.
    /// </summary>
    /// <param name="key">Уникальный ключ зависимости.</param>
    /// <param name="enabled">True — искать в системном PATH.</param>
    /// <returns>Результат операции сохранения.</returns>
    public PersistenceResult SetBinaryUseSystemPath(string key, bool enabled)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            throw new ArgumentException("Ключ зависимости не задан.", nameof(key));
        }

        var dep = _registry.FirstOrDefault(d => d.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
        if (dep == null)
        {
            return PersistenceResult.Failed(
                PersistenceErrorCodes.NotApplied,
                "Зависимость не найдена в реестре компонентов.",
                null);
        }

        if (IsSystemComponentWithoutBinary(dep))
        {
            return PersistenceResult.Failed(
                PersistenceErrorCodes.NotApplied,
                "Для системного компонента поиск в PATH не задаётся.",
                null);
        }

        PersistenceResult stored = PersistenceResult.Normalize(
            _settingsManager.SetSetting(BinarySourceSettingsGroup, dep.Key + ".UseSystemPath", enabled));
        if (stored.IsFailure)
        {
            return stored;
        }

        _pathManager.SetUseSystemPath(dep.VerifyBinary, enabled);
        InvalidateVersionCache(dep.Key);

        _logService.Write(
            SettingsEventIds.Changed,
            LogLevel.Info,
            LogStatus.Changed,
            enabled
                ? $"Источник зависимости '{dep.DisplayName}' переключён на системный PATH"
                : $"Источник зависимости '{dep.DisplayName}' сброшен к встроенным из bin/",
            source: SourceName,
            properties: LogProps
                .Create("Key", LogRedactor.CompactSafeToken(dep.Key))
                .With("Mode", enabled ? "system" : "builtin"));

        RefreshAllStatuses();
        StatusChanged?.Invoke(key, GetStatus(key));
        return stored;
    }

    /// <summary>
    /// Сбрасывает источник зависимости к встроенным бинарникам (ишью 54):
    /// свой путь и флаг PATH очищаются, кэши инвалидируются.
    /// </summary>
    /// <param name="key">Уникальный ключ зависимости.</param>
    /// <returns>Результат операции сохранения.</returns>
    public PersistenceResult ClearBinarySource(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            throw new ArgumentException("Ключ зависимости не задан.", nameof(key));
        }

        var dep = _registry.FirstOrDefault(d => d.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
        if (dep == null)
        {
            return PersistenceResult.Failed(
                PersistenceErrorCodes.NotApplied,
                "Зависимость не найдена в реестре компонентов.",
                null);
        }

        PersistenceResult stored = PersistenceResult.Normalize(
            _settingsManager.SetSetting(BinarySourceSettingsGroup, dep.Key + ".Path", string.Empty));
        if (stored.IsFailure)
        {
            return stored;
        }

        _settingsManager.SetSetting(BinarySourceSettingsGroup, dep.Key + ".UseSystemPath", false);
        _pathManager.SetCustomBinaryPath(dep.VerifyBinary, null);
        _pathManager.SetUseSystemPath(dep.VerifyBinary, false);
        InvalidateVersionCache(dep.Key);

        _logService.Write(
            SettingsEventIds.Changed,
            LogLevel.Info,
            LogStatus.Changed,
            $"Источник зависимости '{dep.DisplayName}' сброшен к встроенным из bin/",
            source: SourceName,
            properties: LogProps
                .Create("Key", LogRedactor.CompactSafeToken(dep.Key))
                .With("Mode", "builtin"));

        RefreshAllStatuses();
        StatusChanged?.Invoke(key, GetStatus(key));
        return stored;
    }

    /// <summary>
    /// Восстанавливает сохранённые источники бинарников в PathManager (ишью 54):
    /// пути переживают перезапуск приложения.
    /// </summary>
    private void LoadBinarySourceOverrides()
    {
        foreach (var dep in _registry)
        {
            try
            {
                if (IsSystemComponentWithoutBinary(dep))
                {
                    continue;
                }

                string custom = _settingsManager.GetSetting(BinarySourceSettingsGroup, dep.Key + ".Path", string.Empty) ?? string.Empty;
                if (!string.IsNullOrWhiteSpace(custom))
                {
                    _pathManager.SetCustomBinaryPath(dep.VerifyBinary, custom);
                }

                bool useSystemPath = _settingsManager.GetSetting(BinarySourceSettingsGroup, dep.Key + ".UseSystemPath", false);
                if (useSystemPath)
                {
                    _pathManager.SetUseSystemPath(dep.VerifyBinary, true);
                }
            }
            catch (Exception ex)
            {
                _logService.Write(
                    "dependency.binary_source.load_failed",
                    LogLevel.Warning,
                    LogStatus.Skipped,
                    $"Не удалось восстановить источник бинарника зависимости '{dep.DisplayName}'",
                    ex,
                    SourceName,
                    properties: LogProps
                        .Create("Key", LogRedactor.CompactSafeToken(dep.Key))
                        .With("ErrorCode", "BINARY_SOURCE_LOAD_FAILED"));
            }
        }
    }

    /// <summary>
    /// Проверяет, является ли зависимость системным компонентом без исполняемого
    /// файла (декодеры eac3to — DirectShow-фильтры): свой источник для неё бессмысленен.
    /// </summary>
    /// <param name="dep">Запись реестра зависимости.</param>
    /// <returns>True для системного компонента без бинарника.</returns>
    private static bool IsSystemComponentWithoutBinary(DependencyInfo dep)
    {
        return dep.Key.Equals("eac3to_decoders", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Проверяет, выполняются ли в данный момент какие-либо активные операции скачивания или распаковки зависимостей.
    /// </summary>
    public bool HasActiveOperations
    {
        get
        {
            lock (_activeDownloads)
            {
                if (_activeDownloads.Count > 0) return true;
            }

            lock (_statuses)
            {
                return _statuses.Values.Any(s => s == DependencyStatus.Downloading || s == DependencyStatus.Extracting);
            }
        }
    }

    /// <summary>
    /// Получить сохранённый процент скачивания для указанной зависимости (от 0 до 100).
    /// </summary>
    public int GetDownloadProgress(string key)
    {
        lock (_downloadProgress)
        {
            return _downloadProgress.TryGetValue(key, out int prog) ? prog : 0;
        }
    }

    /// <summary>
    /// Получить сохранённую форматированную скорость скачивания для указанной зависимости.
    /// </summary>
    public string GetDownloadSpeed(string key)
    {
        lock (_downloadSpeed)
        {
            return _downloadSpeed.TryGetValue(key, out string? speed) ? (speed ?? string.Empty) : string.Empty;
        }
    }

    /// <summary>
    /// Проверить, находится ли указанная зависимость в процессе активного скачивания.
    /// </summary>
    public bool IsDownloading(string key)
    {
        lock (_activeDownloads)
        {
            return _activeDownloads.ContainsKey(key);
        }
    }

    private readonly Dictionary<string, bool> _updatesAvailable = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Проверяет, доступно ли обновление для указанной зависимости.
    /// </summary>
    public bool IsUpdateAvailable(string key)
    {
        lock (_updatesAvailable)
        {
            return _updatesAvailable.TryGetValue(key, out bool available) && available;
        }
    }

    /// <summary>
    /// Устанавливает имитацию доступности обновления для отладки и тестирования UI.
    /// </summary>
    public void SetSimulatedUpdateAvailable(string key, bool available)
    {
        lock (_updatesAvailable)
        {
            _updatesAvailable[key] = available;
        }
        StatusChanged?.Invoke(key, GetStatus(key));
    }

    private readonly Dictionary<string, string> _cachedVersions = new();

}
