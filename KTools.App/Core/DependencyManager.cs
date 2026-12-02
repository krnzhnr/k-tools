// -*- coding: utf-8 -*-
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using KTools_App.Diagnostics;
using KTools_App.Encoders;
using KTools_App.Services.Contracts;

using CommunityToolkit.Mvvm.Messaging;

using SharpCompress.Common;
using SharpCompress.Compressors.Xz;
using SharpCompress.Readers;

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
public class DependencyManager : IDependencyManager
{
    private const string SourceName = nameof(DependencyManager);

    private readonly ILogService _logService;
    private readonly IPathManager _pathManager;
    private readonly ISettingsManager _settingsManager;
    private readonly IHardwareCapabilityCache _hardwareCache;

    private const string DepsReleaseTag = "deps-v1";
    // Стабильный канал зависимостей: тег обновляется только сборкой с main
    // (см. .github/workflows/upload-dependencies.yml), пуш в develop его не трогает.
    private const string DepsBaseUrl = $"https://github.com/krnzhnr/k-tools/releases/download/{DepsReleaseTag}";

    /// <summary>
    /// Короткий таймаут фоновых сетевых проверок обновлений. Общий _httpClient
    /// не перенастраивается, чтобы не ломать длинные скачивания архивов.
    /// </summary>
    private const int UpdateCheckHttpTimeoutSeconds = 10;

    /// <summary>
    /// Минимальный интервал между событиями прогресса скачивания одной зависимости (ишью 141).
    /// Дополняет дедупликацию и временное окно в DependencySetupViewModel: шторм событий
    /// на каждый 8-КБ чанк не уходит дальше очереди диспетчера.
    /// </summary>
    private const int ProgressEventThrottleMs = 100;

    /// <summary>
    /// Общий бюджет времени на версионные пробы (запуски процессов) внутри одной
    /// проверки обновлений. Закэшированные ответы почти бесплатны и в бюджет не упираются.
    /// </summary>
    private static readonly TimeSpan VersionProbeBudget = TimeSpan.FromSeconds(12);

    /// <summary>
    /// Группа настроек для персистентного кэша версий зависимостей.
    /// </summary>
    private const string VersionCacheGroup = "DependencyVersions";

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
    /// Пины SHA-256 (ишью 84) заданы только для неизменяемых сторонних артефактов
    /// (node, whisper): их содержимое фиксировано релизом апстрима и сверено с
    /// официальными источниками. Архивы deps-v1 пересобираются каждым пушем в main
    /// и nightly-сборка yt-dlp — мутабельные каналы: статический пин невозможен,
    /// пропуск сверки для них фиксируется событием dependency.hash.skipped.
    /// </summary>
    private void InitializeRegistry()
    {
        // Ишью 54: FFmpeg и QAAC — отдельные записи реестра. QAAC поставляется
        // в составе архива FFmpeg (тот же tar.xz в ту же подпапку), но карточка,
        // статус установки, версия и обновления у него свои.
        _registry.Add(new DependencyInfo
        {
            Key = "ffmpeg",
            DisplayName = "FFmpeg",
            Description = "Кодирование аудио и видеодорожек",
            IconName = "video",
            Subfolder = "ffmpeg",
            SizeMb = 471.4,
            ArchiveSizeMb = 122.0,
            ArchiveName = "ffmpeg.tar.xz",
            VerifyBinary = "kt-ffmpeg.exe",
            IsRequired = true
        });

        _registry.Add(new DependencyInfo
        {
            Key = "qaac",
            DisplayName = "QAAC",
            Description = "Кодирование Apple AAC через qaac64 (рантайм Apple Application Support, поставляется в архиве FFmpeg)",
            IconName = "audio",
            Subfolder = "ffmpeg",
            SizeMb = 471.4,
            ArchiveSizeMb = 122.0,
            ArchiveName = "ffmpeg.tar.xz",
            VerifyBinary = "qaac64.exe",
            IsRequired = false
        });

        _registry.Add(new DependencyInfo
        {
            Key = "mkvtoolnix",
            DisplayName = "MKVToolNix",
            Description = "Слияние, сборка и парсинг контейнеров MKV",
            IconName = "share",
            Subfolder = "mkvtoolnix",
            SizeMb = 20.6,
            ArchiveSizeMb = 5.68,
            ArchiveName = "mkvtoolnix.tar.xz",
            VerifyBinary = "mkvmerge.exe",
            IsRequired = true
        });

        _registry.Add(new DependencyInfo
        {
            Key = "eac3to",
            DisplayName = "eac3to",
            Description = "Изменение скорости аудио (PAL NTSC)",
            IconName = "music",
            Subfolder = "eac3to",
            SizeMb = 11.4,
            ArchiveSizeMb = 3.89,
            ArchiveName = "eac3to.tar.xz",
            VerifyBinary = "eac3to.exe",
            IsRequired = false
        });

        _registry.Add(new DependencyInfo
        {
            Key = "dee",
            DisplayName = "Dolby Encoding Engine",
            Description = "Профессиональный даунмикс аудио в Stereo 2.0",
            IconName = "headphone",
            Subfolder = "DEE",
            SizeMb = 185.8,
            ArchiveSizeMb = 48.1,
            ArchiveName = "dee.tar.xz",
            VerifyBinary = "dee.exe",
            IsRequired = false
        });

        _registry.Add(new DependencyInfo
        {
            Key = "eac3to_decoders",
            DisplayName = "Декодеры eac3to",
            Description = "Декодеры Nero для поддержки AAC/DTS",
            IconName = "music",
            Subfolder = "eac3to_decoders",
            SizeMb = 5.0,
            ArchiveSizeMb = 4.8,
            ArchiveName = "eac3to_decoders.tar.xz",
            VerifyBinary = "eac3to Decoder Pack 1.4.exe",
            IsRequired = false
        });

        _registry.Add(new DependencyInfo
        {
            Key = "yt-dlp",
            DisplayName = "yt-dlp (Nightly)",
            Description = "Загрузка медиа-контента из сети (nightly-сборка)",
            IconName = "globe",
            Subfolder = "yt-dlp",
            SizeMb = 50.0,
            ArchiveSizeMb = 50.0,
            ArchiveName = "yt-dlp.exe",
            VerifyBinary = "yt-dlp.exe",
            IsRequired = false,
            // Ишью 84: nightly-канал осознанно мутабельный (rolling): статический пин невозможен.
            // Эффективная фиксация версии — в настройках (Updates/YtDlpInstalledVersion после
            // установки) с фоновой проверкой и автообновлением; пропуск сверки логируется.
            CustomDownloadUrl = "https://github.com/yt-dlp/yt-dlp-nightly-builds/releases/latest/download/yt-dlp.exe",
            IsRawExecutable = true
        });

        _registry.Add(new DependencyInfo
        {
            Key = "node",
            DisplayName = "Node.js (Portable)",
            Description = "Локальное окружение выполнения JavaScript",
            IconName = "globe",
            Subfolder = "node",
            SizeMb = 70.0,
            ArchiveSizeMb = 35.0,
            ArchiveName = "node-v22.11.0-win-x64.zip",
            VerifyBinary = "node.exe",
            IsRequired = false,
            CustomDownloadUrl = "https://nodejs.org/dist/v22.11.0/node-v22.11.0-win-x64.zip",
            StripTopLevelFolder = true,
            // Ишью 84: неизменяемый апстрим-артефакт, хеш из официального SHASUMS256.txt (nodejs.org/dist).
            Sha256 = "905373a059aecaf7f48c1ce10ffbd5334457ca00f678747f19db5ea7d256c236"
        });

        _registry.Add(new DependencyInfo
        {
            Key = "whisper_cpu",
            DisplayName = "Whisper (CPU)",
            Description = "Распознавание речи на процессоре (AVX2)",
            IconName = "audio",
            Subfolder = "whisper-cpu",
            SizeMb = 18.0,
            ArchiveSizeMb = 8.5,
            ArchiveName = "whisper-bin-x64.zip",
            VerifyBinary = "whisper-cli.exe",
            IsRequired = false,
            CustomDownloadUrl = "https://github.com/ggml-org/whisper.cpp/releases/download/b5130/whisper-bin-x64.zip",
            StripTopLevelFolder = true,
            // Ишью 84: неизменяемый ассет релиза b5130, хеш из digest официального GitHub API.
            Sha256 = "f9ec6c52a2e949b62ab51fa21d0d497958f9e41c3010c157c4e42932d5316f3c"
        });

        _registry.Add(new DependencyInfo
        {
            Key = "whisper_cuda",
            DisplayName = "Whisper (NVIDIA CUDA)",
            Description = "Распознавание речи на GPU NVIDIA (CUDA)",
            IconName = "audio",
            Subfolder = "whisper-cuda",
            SizeMb = 675.0,
            ArchiveSizeMb = 675.0,
            ArchiveName = "whisper-cublas-12.4.0-bin-x64.zip",
            VerifyBinary = "whisper-cli.exe",
            IsRequired = false,
            CustomDownloadUrl = "https://github.com/ggml-org/whisper.cpp/releases/download/b5130/whisper-cublas-12.4.0-bin-x64.zip",
            StripTopLevelFolder = true,
            // Ишью 84: неизменяемый ассет релиза b5130, хеш из digest официального GitHub API.
            Sha256 = "af520ddd034d985b55dfeea3e465ed93653ba2aee1a55e865033edc548c272a7"
        });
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
    /// Сбрасывает закэшированную версию зависимости (память и диск):
    /// смена бинарника обязана инвалидировать прошлый опрос версии.
    /// </summary>
    /// <param name="key">Уникальный ключ зависимости.</param>
    private void InvalidateVersionCache(string key)
    {
        lock (_cachedVersions)
        {
            _cachedVersions.Remove(key);
            if (key.Equals("ffmpeg", StringComparison.OrdinalIgnoreCase))
            {
                _cachedVersions.Remove("qaac");
            }
        }

        InvalidatePersistentCachedVersion(key);
        if (key.Equals("ffmpeg", StringComparison.OrdinalIgnoreCase))
        {
            InvalidatePersistentCachedVersion("qaac");
        }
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
    private readonly Dictionary<string, string> _installedVersionsCache = new(StringComparer.OrdinalIgnoreCase);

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

    /// <summary>
    /// Определяет и возвращает строку версии установленной зависимости.
    /// </summary>
    public async Task<string> GetInstalledVersionAsync(string key)
    {
        bool isQaac = key.Equals("qaac", StringComparison.OrdinalIgnoreCase);
        if (!isQaac && !IsInstalled(key)) return string.Empty;

        lock (_cachedVersions)
        {
            if (_cachedVersions.TryGetValue(key, out var cached) && !string.IsNullOrEmpty(cached))
            {
                return cached;
            }
        }

        var dep = _registry.FirstOrDefault(d => d.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
        if (dep == null && !isQaac) return string.Empty;

        string binaryPath = dep != null ? _pathManager.GetBinaryPath(dep.VerifyBinary) : string.Empty;
        if (!isQaac && !File.Exists(binaryPath)) return string.Empty;

        // Персистентный кэш версий: без запуска процессов, с инвалидацией при смене бинарника.
        // Закэшированное в памяти (_cachedVersions) проверено выше и не перезапрашивается.
        if (!isQaac && TryGetPersistentCachedVersion(key, binaryPath, out string persistedVersion))
        {
            lock (_cachedVersions) { _cachedVersions[key] = persistedVersion; }
            return persistedVersion;
        }

        return await QueryBinaryVersionAsync(key, binaryPath).ConfigureAwait(false);
    }

    /// <summary>
    /// Ключи инструментов с известным форматом вывода версии: для них проверка
    /// миграции требует непустой извлечённой версии, остальные достаточно
    /// подтвердить наличием файла по новому пути.
    /// </summary>
    private static readonly HashSet<string> VersionExpectedKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "ffmpeg", "mkvtoolnix", "eac3to", "node", "yt-dlp", "qaac"
    };

    /// <summary>
    /// Опрашивает версии всех зарегистрированных бинарных зависимостей по текущим путям,
    /// в обход кэшей версий. Используется проверкой миграции (ишью 46): доказывает, что
    /// запросы версий идут по новым путям, а не по остаткам в каталоге установки.
    /// Процессы запускаются с тем же жёстким таймаутом, что и в обычном опросе версий.
    /// </summary>
    /// <param name="cancellationToken">Токен отмены (проверяется между опросами).</param>
    /// <returns>Результат опроса по каждой записи реестра.</returns>
    public async Task<IReadOnlyList<BinaryProbeResult>> ProbeInstalledBinariesAsync(CancellationToken cancellationToken = default)
    {
        List<BinaryProbeResult> results = new(_registry.Count);
        string binDir = BinDir;
        foreach (DependencyInfo dep in _registry)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Декодеры eac3to — системный DirectShow-фильтр без исполняемого файла: пропускаем.
            if (dep.Key.Equals("eac3to_decoders", StringComparison.OrdinalIgnoreCase))
            {
                results.Add(BinaryProbeResult.Skipped(dep.Key, "системный компонент без исполняемого файла"));
                continue;
            }

            bool versionExpected = VersionExpectedKeys.Contains(dep.Key);
            string binaryPath = string.Empty;
            bool exists = false;
            try
            {
                binaryPath = _pathManager.GetBinaryPath(dep.VerifyBinary);
                exists = !string.IsNullOrEmpty(binaryPath) && File.Exists(binaryPath);
            }
            catch (Exception ex)
            {
                results.Add(new BinaryProbeResult(dep.Key, dep.Subfolder, dep.VerifyBinary, binaryPath, false, string.Empty, versionExpected, false, ex.GetType().Name));
                continue;
            }

            string version = string.Empty;
            string error = string.Empty;
            if (exists && versionExpected)
            {
                try
                {
                    // Тот же опрос, что показывает вкладка «Компоненты», но мимо всех кэшей:
                    // персистентный кэш мог остаться валидным после перемещения (метки времени
                    // файла сохраняются), и только живой опрос доказывает новый путь.
                    // Инструменты без известного формата версии (dee, whisper) не запускаем:
                    // запускать неизвестный бинарник без аргументов ради проверки нельзя,
                    // для них достаточно наличия файла по новому пути.
                    version = await QueryBinaryVersionAsync(dep.Key, binaryPath).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    // QueryBinaryVersionAsync исключений не бросает (гасит внутри),
                    // ветка — страховка от будущих изменений.
                    error = ex.GetType().Name;
                }
            }
            else if (exists)
            {
                error = "опрос версии не выполняется для этого инструмента";
            }

            bool underBin = exists && IsUnderDirectory(binaryPath, binDir);
            results.Add(new BinaryProbeResult(dep.Key, dep.Subfolder, dep.VerifyBinary, binaryPath, exists, version, versionExpected, underBin, error));
        }

        return results;
    }

    /// <summary>
    /// Проверяет, лежит ли путь внутри указанного каталога (регистр не важен).
    /// </summary>
    /// <param name="path">Проверяемый путь.</param>
    /// <param name="directory">Каталог-контейнер.</param>
    /// <returns>True, если путь находится внутри каталога.</returns>
    private static bool IsUnderDirectory(string path, string directory)
    {
        try
        {
            string fullPath = Path.GetFullPath(path);
            string fullDir = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;
            return fullPath.StartsWith(fullDir, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// Сравнивает два пути после нормализации (регистр и концевые разделители не важны).
    /// </summary>
    /// <returns>True, если пути указывают на один каталог.</returns>
    private static bool PathsEqual(string first, string second)
    {
        try
        {
            return string.Equals(
                Path.GetFullPath(first).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                Path.GetFullPath(second).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception)
        {
            return string.Equals(first, second, StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>
    /// Проверяет, что каждый файл исходного дерева имеет побайтово идентичную копию
    /// по тому же относительному пути в целевом дереве. Несовпадение размера —
    /// гарантированное различие без чтения содержимого; совпадение размера
    /// подтверждается только хэшем (метки времени доказательством не являются).
    /// </summary>
    /// <returns>True, если всё содержимое источника идентично есть в назначении.</returns>
    private static bool TreesIdentical(string sourceRoot, string destRoot)
    {
        try
        {
            foreach (string sourceFile in Directory.EnumerateFiles(sourceRoot, "*", SearchOption.AllDirectories))
            {
                string relative = Path.GetRelativePath(sourceRoot, sourceFile);
                string destFile = Path.Combine(destRoot, relative);

                FileInfo a = new(sourceFile);
                FileInfo b = new(destFile);
                if (!b.Exists || a.Length != b.Length || !FilesContentEqual(sourceFile, destFile))
                {
                    return false;
                }
            }

            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// Побайтовое сравнение двух файлов по SHA256.
    /// </summary>
    private static bool FilesContentEqual(string first, string second)
    {
        try
        {
            using var hasher = SHA256.Create();
            using var a = new FileStream(first, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1 << 20);
            byte[] hashA = hasher.ComputeHash(a);
            using var b = new FileStream(second, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1 << 20);
            byte[] hashB = SHA256.HashData(b);
            return CryptographicOperations.FixedTimeEquals(hashA, hashB);
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// Запрашивает версию зависимости у её исполняемого файла (живой опрос без кэшей).
    /// Общая логика с GetInstalledVersionAsync: те же ветки и аргументы запуска.
    /// При сбое возвращает "Установлено" (как и обычный опрос); вызывающий код
    /// проверки миграции трактует такое значение как непройденную пробу.
    /// </summary>
    /// <param name="key">Ключ зависимости.</param>
    /// <param name="binaryPath">Разрешённый путь к исполняемому файлу.</param>
    /// <returns>Строка версии или "Установлено" при сбое извлечения.</returns>
    private async Task<string> QueryBinaryVersionAsync(string key, string binaryPath)
    {
        bool isQaac = key.Equals("qaac", StringComparison.OrdinalIgnoreCase);
        try
        {
            if (key.Equals("yt-dlp", StringComparison.OrdinalIgnoreCase))
            {
                string ver = _settingsManager.GetSetting("Updates", "YtDlpInstalledVersion", "Nightly") ?? "Nightly";
                lock (_cachedVersions) { _cachedVersions[key] = ver; }
                return ver;
            }

            if (key.Equals("node", StringComparison.OrdinalIgnoreCase))
            {
                var vi = FileVersionInfo.GetVersionInfo(binaryPath);
                string ver = string.IsNullOrEmpty(vi.FileVersion) ? "v22.11.0" : $"v{vi.FileVersion}";
                lock (_cachedVersions) { _cachedVersions[key] = ver; }
                SavePersistentCachedVersion(key, binaryPath, ver);
                // Ленивая проверка актуальности (раньше была в IsBinaryPresent и утяжеляла конструктор):
                // устаревшая версия помечается как неустановленная, чтобы страница «Компоненты» предложила обновление.
                if (vi.FileMajorPart < 22)
                {
                    _logService.Write(
                        "dependency.node.outdated",
                        LogLevel.Warning,
                        LogStatus.Skipped,
                        $"Обнаружена устаревшая версия Node.js ({LogRedactor.CompactSafeToken(vi.FileVersion)}), требуется обновление до v22",
                        source: SourceName,
                        properties: LogProps
                            .Create("Tool", "node")
                            .With("Version", LogRedactor.CompactSafeToken(vi.FileVersion))
                            .With("ErrorCode", "DEPENDENCY_OUTDATED"));
                    SetStatus(key, DependencyStatus.NotInstalled);
                }
                return ver;
            }

            // Для qaac вызываем qaac64.exe --check
            if (isQaac)
            {
                string qaacPath = _pathManager.GetBinaryPath("qaac64.exe");
                if (!File.Exists(qaacPath)) return string.Empty;

                if (TryGetPersistentCachedVersion(key, qaacPath, out string persistedQaac))
                {
                    lock (_cachedVersions) { _cachedVersions[key] = persistedQaac; }
                    return persistedQaac;
                }

                string qLine = await ReadFirstOutputLineAsync(qaacPath, "--check");

                var qMatch = System.Text.RegularExpressions.Regex.Match(qLine, @"qaac\s+(\d+\.\d+(\.\d+)?)");
                string qResult = qMatch.Success ? qMatch.Groups[1].Value : (qLine.Length > 20 ? qLine.Substring(0, 20) : qLine);
                if (!string.IsNullOrEmpty(qResult))
                {
                    lock (_cachedVersions) { _cachedVersions[key] = qResult; }
                    SavePersistentCachedVersion(key, qaacPath, qResult);
                }
                return qResult;
            }

            // Для FFmpeg, MKVToolNix, eac3to вызываем исполняемый файл и извлекаем версию из первой строки вывода
            // Для eac3to обязательно передаем -log=nul для подавления создания eac3to.log
            string args = key switch
            {
                "ffmpeg" => "-version",
                "mkvtoolnix" => "-V",
                "eac3to" => "-log=nul",
                _ => string.Empty
            };

            string line = await ReadFirstOutputLineAsync(binaryPath, args);

            var match = System.Text.RegularExpressions.Regex.Match(line, @"v?(\d+(\.\d+)+)");
            string result = match.Success ? match.Groups[1].Value : (line.Length > 20 ? line.Substring(0, 20) : line);
            result = result.TrimStart('v', 'V').Trim();
            if (!string.IsNullOrEmpty(result))
            {
                lock (_cachedVersions) { _cachedVersions[key] = result; }
                SavePersistentCachedVersion(key, binaryPath, result);
            }
            return result;
        }
        catch (Exception ex)
        {
            _logService.Write("dependency.version_extract_failed", LogLevel.Warning, LogStatus.Skipped, $"Не удалось извлечь версию зависимости '{key}'", ex, "DependencyManager");
            return BinaryProbeResult.VersionUnknownMarker;
        }
    }

    /// <summary>
    /// Возвращает версию зависимости, если общий бюджет версионных проб не исчерпан.
    /// При исчерпании бюджета тихо возвращает пустую строку без запуска процессов.
    /// Вызывающий код уже трактует пустую версию как «сравнение невозможно»,
    /// поэтому ложных флагов обновления не возникает.
    /// </summary>
    private async Task<string> GetInstalledVersionWithinBudgetAsync(string key, Stopwatch versionProbeWatch)
    {
        if (versionProbeWatch.Elapsed >= VersionProbeBudget)
        {
            _logService.Write(
                "dependency.update_check.skipped",
                LogLevel.Debug,
                LogStatus.Skipped,
                "Версионная проба пропущена: исчерпан общий бюджет времени на проверки",
                source: SourceName,
                properties: LogProps
                    .Create("Key", LogRedactor.CompactSafeToken(key))
                    .With("Reason", "VersionBudgetExceeded"));
            return string.Empty;
        }

        return await GetInstalledVersionAsync(key);
    }

    /// <summary>
    /// Нормализует ключ зависимости для персистентного кэша версий.
    /// </summary>
    private static string NormalizeVersionCacheKey(string key) =>
        key.Trim().ToLowerInvariant();

    /// <summary>
    /// Пытается взять версию из персистентного кэша без запуска процессов.
    /// Запись считается действительной, только если бинарник на месте, а его размер
    /// и время изменения совпадают с сохранёнными (инвалидация при смене бинарника).
    /// </summary>
    private bool TryGetPersistentCachedVersion(string key, string binaryPath, out string version)
    {
        version = string.Empty;
        try
        {
            if (string.IsNullOrEmpty(binaryPath) || !File.Exists(binaryPath))
            {
                return false;
            }

            string raw = _settingsManager.GetSetting(VersionCacheGroup, NormalizeVersionCacheKey(key), string.Empty) ?? string.Empty;
            if (string.IsNullOrEmpty(raw))
            {
                return false;
            }

            string[] parts = raw.Split('|');
            if (parts.Length != 3 || string.IsNullOrEmpty(parts[0]))
            {
                return false;
            }

            var info = new FileInfo(binaryPath);
            if (!parts[1].Equals(info.Length.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal))
            {
                return false;
            }

            if (!parts[2].Equals(info.LastWriteTimeUtc.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal))
            {
                return false;
            }

            version = parts[0];
            return true;
        }
        catch (Exception ex)
        {
            _logService.Write(
                "dependency.version_cache.read_failed",
                LogLevel.Debug,
                LogStatus.Skipped,
                "Не удалось прочитать версию зависимости из персистентного кэша",
                ex,
                SourceName,
                properties: LogProps
                    .Create("Key", LogRedactor.CompactSafeToken(key))
                    .With("ErrorCode", "VERSION_CACHE_READ_FAILED"));
            return false;
        }
    }

    /// <summary>
    /// Сохраняет версию в персистентный кэш вместе со слепком бинарника
    /// (размер и время изменения) для последующей инвалидации при его смене.
    /// Запись на диск не дёргается, если значение не изменилось.
    /// </summary>
    private void SavePersistentCachedVersion(string key, string binaryPath, string version)
    {
        try
        {
            if (string.IsNullOrEmpty(binaryPath) || !File.Exists(binaryPath) || string.IsNullOrEmpty(version))
            {
                return;
            }

            string cacheKey = NormalizeVersionCacheKey(key);
            var info = new FileInfo(binaryPath);
            string raw = version + "|" +
                info.Length.ToString(System.Globalization.CultureInfo.InvariantCulture) + "|" +
                info.LastWriteTimeUtc.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture);

            string current = _settingsManager.GetSetting(VersionCacheGroup, cacheKey, string.Empty) ?? string.Empty;
            if (current.Equals(raw, StringComparison.Ordinal))
            {
                return;
            }

            _settingsManager.SetSetting(VersionCacheGroup, cacheKey, raw);
        }
        catch (Exception ex)
        {
            _logService.Write(
                "dependency.version_cache.store_failed",
                LogLevel.Debug,
                LogStatus.Skipped,
                "Не удалось сохранить версию зависимости в персистентный кэш",
                ex,
                SourceName,
                properties: LogProps
                    .Create("Key", LogRedactor.CompactSafeToken(key))
                    .With("ErrorCode", "VERSION_CACHE_STORE_FAILED"));
        }
    }

    /// <summary>
    /// Сбрасывает персистентную запись версии (после установки или удаления зависимости).
    /// </summary>
    private void InvalidatePersistentCachedVersion(string key)
    {
        try
        {
            _settingsManager.SetSetting(VersionCacheGroup, NormalizeVersionCacheKey(key), string.Empty);
        }
        catch
        {
            // Игнорируем: слепок бинарника всё равно инвалидирует устаревшую запись.
        }
    }

    /// <summary>
    /// Запускает процесс, параллельно читает stdout и stderr и возвращает первую строку вывода
    /// (stdout либо stderr, если stdout пуст). При зависании процесс снимается по таймауту.
    /// </summary>
    private static async Task<string> ReadFirstOutputLineAsync(string fileName, string arguments)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            }
        };
        process.Start();

        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();

        try
        {
            await process.WaitForExitAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
        }

        if (!process.HasExited)
        {
            try { process.Kill(true); }
            catch { /* Игнорируем ошибки Kill */ }
        }

        // Чтение потоков также ограничиваем по времени: после Kill процесс-потомок
        // может удерживать дескриптор, и ожидание ReadToEndAsync длилось бы вечно.
        string stdout = await ReadToEndWithTimeoutAsync(stdoutTask);
        string stderr = await ReadToEndWithTimeoutAsync(stderrTask);

        string line = stdout.Length > 0 ? stdout.Split('\n')[0].TrimEnd('\r') : string.Empty;
        if (string.IsNullOrWhiteSpace(line) && stderr.Length > 0)
        {
            line = stderr.Split('\n')[0].TrimEnd('\r');
        }
        return line;
    }

    /// <summary>
    /// Ожидает завершения асинхронного чтения потока с жестким таймаутом,
    /// не блокируя вызывающий поток.
    /// </summary>
    private static async Task<string> ReadToEndWithTimeoutAsync(Task<string> readTask)
    {
        if (readTask.IsCompleted)
        {
            try { return await readTask; }
            catch { return string.Empty; }
        }

        try
        {
            // WaitAsync вместо WhenAny+Delay: таймер не продолжает жить после завершения операции (CA2027).
            return await readTask.WaitAsync(TimeSpan.FromSeconds(2));
        }
        catch
        {
            // Игнорируем: возвращаем пустой вывод
        }

        return string.Empty;
    }

    /// <summary>
    /// Проверяет, установлены ли все обязательные зависимости приложения.
    /// </summary>
    public bool AreRequiredDependenciesInstalled()
    {
        return _registry.Where(d => d.IsRequired).All(IsBinaryPresent);
    }

    /// <summary>
    /// Запускает асинхронный процесс скачивания и установки зависимости.
    /// </summary>
    /// <param name="key">Уникальный ключ зависимости.</param>
    public async Task InstallDependencyAsync(string key)
    {
        var dep = _registry.FirstOrDefault(d => d.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
        if (dep == null)
        {
            _logService.Write(
                "dependency.install.unknown_key",
                LogLevel.Error,
                LogStatus.Failed,
                $"Запрошена установка неизвестной зависимости '{LogRedactor.CompactSafeToken(key)}'",
                source: SourceName,
                properties: LogProps
                    .Create("Key", LogRedactor.CompactSafeToken(key))
                    .With("ErrorCode", "DEPENDENCY_NOT_IN_MANIFEST"));
            InstallFinished?.Invoke(key, false, "Зависимость не найдена в реестре манифеста.");
            return;
        }

        if (GetBinarySource(key) != BinarySource.Builtin)
        {
            _logService.Write(
                "dependency.install.skipped",
                LogLevel.Info,
                LogStatus.Skipped,
                $"Установка зависимости '{dep.DisplayName}' пропущена: задан свой источник бинарника",
                source: SourceName,
                properties: LogProps
                    .Create("Key", LogRedactor.CompactSafeToken(dep.Key))
                    .With("ErrorCode", "BINARY_SOURCE_CUSTOM"));
            InstallFinished?.Invoke(key, false, "Для зависимости задан свой путь или поиск в PATH: сначала сбросьте источник к встроенным.");
            return;
        }

        lock (_activeDownloads)
        {
            if (_activeDownloads.ContainsKey(key))
            {
                return; // Процесс уже запущен
            }
            var cts = new CancellationTokenSource();
            _activeDownloads[key] = cts;
        }

        _logService.Write(
            "dependency.install.started",
            LogLevel.Info,
            LogStatus.Running,
            $"Начата установка зависимости '{dep.DisplayName}'",
            source: SourceName,
            properties: LogProps
                .Create("Key", LogRedactor.CompactSafeToken(dep.Key))
                .With("Group", dep.DisplayName));

        // Предварительная проверка доступности бинарных файлов на запись (не заняты ли они другими процессами)
        string verifyPath = Path.Combine(BinDir, dep.Subfolder, dep.VerifyBinary);
        if (File.Exists(verifyPath))
        {
            try
            {
                using (var testStream = new FileStream(verifyPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                {
                    // Файл свободно доступен для перезаписи
                }
            }
            catch (IOException ex)
            {
                _logService.Write("dependency.binary_locked", LogLevel.Warning, LogStatus.Skipped, $"Исполняемый файл зависимости '{key}' заблокирован другим процессом", ex, "DependencyManager");
                InstallFinished?.Invoke(key, false, $"Файл '{dep.VerifyBinary}' заблокирован. Остановите активные задачи кодирования/загрузки в KTools или сторонний процесс, использующий этот файл, и повторите попытку.");
                lock (_activeDownloads)
                {
                    if (_activeDownloads.TryGetValue(key, out var cts))
                    {
                        cts.Dispose();
                        _activeDownloads.Remove(key);
                    }
                }
                return;
            }
        }

        SetStatus(key, DependencyStatus.Downloading);
        string tempArchivePath = Path.Combine(Path.GetTempPath(), dep.ArchiveName);

        try
        {
            // 1. Асинхронное скачивание архива
            string downloadUrl = !string.IsNullOrEmpty(dep.CustomDownloadUrl)
                ? dep.CustomDownloadUrl
                : $"{DepsBaseUrl}/{dep.ArchiveName}";

            // Для компонентов Whisper без пина хеша динамически получаем актуальный URL
            // релиза с бинарными сборками, если доступен. Записи с заданным Sha256 качают
            // строго pinned-URL из реестра (ишью 84: детерминизм и проверяемость поставки).
            if (key.StartsWith("whisper_", StringComparison.OrdinalIgnoreCase) && string.IsNullOrWhiteSpace(dep.Sha256))
            {
                string resolvedUrl = await ResolveWhisperDownloadUrlAsync(key, dep.ArchiveName, downloadUrl);
                if (!string.IsNullOrEmpty(resolvedUrl))
                {
                    downloadUrl = resolvedUrl;
                }
            }

            _logService.Write(
                "dependency.download_started",
                LogLevel.Info,
                LogStatus.Running,
                $"Начало скачивания архива зависимости '{key}'",
                null,
                "DependencyManager",
                properties: new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["Key"] = key,
                    ["Stage"] = "download",
                    ["HostLabel"] = SafeHostLabel(downloadUrl),
                    ["FileName"] = dep.ArchiveName
                });
            var downloadToken = _activeDownloads[key].Token;
            using (var response = await _httpClient.GetAsync(downloadUrl, HttpCompletionOption.ResponseHeadersRead, downloadToken))
            {
                response.EnsureSuccessStatusCode();
                long? totalBytes = response.Content.Headers.ContentLength;

                using (var contentStream = await response.Content.ReadAsStreamAsync(downloadToken))
                using (var fileStream = new FileStream(tempArchivePath, FileMode.Create, FileAccess.Write, FileShare.None, 8192, true))
                {
                    var buffer = new byte[8192];
                    long totalRead = 0;
                    int bytesRead;
                    var stopwatch = Stopwatch.StartNew();
                    long lastBytesRead = 0;
                    var lastSpeedUpdate = DateTime.UtcNow;
                    // Троттлинг источника прогресса (ишью 141): событие уходит только при смене
                    // процента и не чаще окна; кэш _downloadProgress обновляется всегда.
                    int lastFiredProgressPercent = -1;
                    int lastFiredProgressTick = Environment.TickCount;

                    var token = downloadToken;

                    while ((bytesRead = await contentStream.ReadAsync(buffer, token)) != 0)
                    {
                        token.ThrowIfCancellationRequested();

                        await fileStream.WriteAsync(buffer.AsMemory(0, bytesRead), token);
                        totalRead += bytesRead;

                        // Расчет и отправка прогресса скачивания
                        if (totalBytes.HasValue && totalBytes.Value > 0)
                        {
                            int pct = (int)((totalRead * 100) / totalBytes.Value);
                            lock (_downloadProgress)
                            {
                                _downloadProgress[key] = pct;
                            }

                            // Временное окно поверх дедупликации: событие при смене процента
                            // и не чаще раза в 100 мс; финальные 100% уходят всегда.
                            // Дедупликация и второе окно живут в DependencySetupViewModel.
                            if (pct != lastFiredProgressPercent
                                && (pct >= 100 || unchecked(Environment.TickCount - lastFiredProgressTick) >= ProgressEventThrottleMs))
                            {
                                lastFiredProgressPercent = pct;
                                lastFiredProgressTick = Environment.TickCount;
                                ProgressChanged?.Invoke(key, pct);
                            }
                        }

                        // Расчет и отправка скорости скачивания раз в секунду
                        var now = DateTime.UtcNow;
                        double elapsedSeconds = (now - lastSpeedUpdate).TotalSeconds;
                        if (elapsedSeconds >= 1.0)
                        {
                            long bytesDelta = totalRead - lastBytesRead;
                            double speedBytesPerSec = bytesDelta / elapsedSeconds;
                            string formattedSpeed = FormatSpeed(speedBytesPerSec);
                            lock (_downloadSpeed)
                            {
                                _downloadSpeed[key] = formattedSpeed;
                            }
                            SpeedUpdated?.Invoke(key, formattedSpeed);

                            lastBytesRead = totalRead;
                            lastSpeedUpdate = now;
                        }
                    }
                }
            }

            _logService.Write(
                "dependency.download_completed",
                LogLevel.Info,
                LogStatus.Succeeded,
                $"Файл/архив '{dep.ArchiveName}' успешно скачан на диск",
                null,
                "DependencyManager",
                properties: new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["Key"] = key,
                    ["Stage"] = "download",
                    ["FileName"] = dep.ArchiveName
                });

            // Сверка целостности до распаковки и запуска: подмена детектируется здесь,
            // отбракованный файл удаляется и установка прерывается с понятной ошибкой.
            if (!string.IsNullOrWhiteSpace(dep.Sha256))
            {
                try
                {
                    FileIntegrity.VerifySha256(tempArchivePath, dep.Sha256);
                    _logService.Write(
                        "dependency.hash.verified",
                        LogLevel.Debug,
                        LogStatus.Succeeded,
                        "Контрольная сумма скачанного файла совпала с ожидаемой",
                        source: SourceName,
                        properties: LogProps
                            .Create("Key", LogRedactor.CompactSafeToken(dep.Key))
                            .With("FileName", LogProps.FileName(dep.ArchiveName))
                            .With("Fingerprint", LogProps.Fingerprint(dep.Sha256)));
                }
                catch (Exception ex) when (ex is InvalidDataException || ex is FileNotFoundException || ex is IOException || ex is UnauthorizedAccessException)
                {
                    try
                    {
                        if (File.Exists(tempArchivePath))
                        {
                            File.Delete(tempArchivePath);
                        }
                    }
                    catch { /* Игнорируем ошибки удаления отбракованного файла */ }
                    SetStatus(key, DependencyStatus.Error);
                    _logService.Write(
                        "dependency.hash.mismatch",
                        LogLevel.Error,
                        LogStatus.Failed,
                        "Скачанный файл не прошёл проверку целостности и удалён, установка прервана",
                        ex,
                        SourceName,
                        properties: LogProps
                            .Create("Key", LogRedactor.CompactSafeToken(dep.Key))
                            .With("FileName", LogProps.FileName(dep.ArchiveName))
                            .With("ErrorCode", "DEPENDENCY_HASH_MISMATCH"));
                    InstallFinished?.Invoke(key, false, "Скачанный файл не прошёл проверку целостности (хеш SHA-256 не совпал). Файл удалён, повторите попытку позже.");
                    return;
                }
            }
            else
            {
                _logService.Write(
                    "dependency.hash.skipped",
                    LogLevel.Warning,
                    LogStatus.Skipped,
                    "Для зависимости не задан ожидаемый хеш, проверка целостности пропущена",
                    source: SourceName,
                    properties: LogProps
                        .Create("Key", LogRedactor.CompactSafeToken(dep.Key))
                        .With("FileName", LogProps.FileName(dep.ArchiveName))
                        .With("Reason", "HashNotPinned"));
            }

            string destinationFolder = Path.Combine(BinDir, dep.Subfolder);

            // Гарантируем наличие целевых папок и очистку от старых файлов перед новой распаковкой
            try
            {
                if (Directory.Exists(destinationFolder))
                {
                    // Если папка уже существовала, очищаем её содержимое перед установкой/обновлением,
                    // чтобы исключить дублирование и накопление устаревших файлов
                    try
                    {
                        var di = new DirectoryInfo(destinationFolder);
                        foreach (var file in di.GetFiles())
                        {
                            try { file.Delete(); } catch { /* Игнорируем заблокированные файлы */ }
                        }
                        foreach (var dir in di.GetDirectories())
                        {
                            try { dir.Delete(true); } catch { /* Игнорируем вложенные каталоги с блокировками */ }
                        }
                    }
                    catch (Exception ex)
                    {
                        _logService.Write(
                            "dependency.precleanup_failed",
                            LogLevel.Warning,
                            LogStatus.PartiallySucceeded,
                            "Предупреждение при предварительной очистке папки установки зависимости",
                            ex,
                            "DependencyManager",
                            properties: new Dictionary<string, object?>(StringComparer.Ordinal)
                            {
                                ["Key"] = key,
                                ["Stage"] = "precleanup",
                                ["ErrorCode"] = "precleanup-failed"
                            });
                    }
                }
                else
                {
                    Directory.CreateDirectory(destinationFolder);
                }
            }
            catch (UnauthorizedAccessException ex)
            {
                SetStatus(key, DependencyStatus.Error);
                string errMsg = $"Нет прав доступа для создания папки установки зависимости '{dep.DisplayName}'. " +
                    "Это может быть связано с ограничениями MSIX или прав пользователя. " +
                    "Убедитесь, что приложение запущено от правильного пользователя.";
                _logService.Write(
                    "dependency.access_denied",
                    LogLevel.Error,
                    LogStatus.Failed,
                    $"Ошибка доступа при распаковке/установке '{dep.DisplayName}'",
                    ex,
                    "DependencyManager",
                    properties: LogProps
                        .Create("Key", LogRedactor.CompactSafeToken(key))
                        .With("Group", dep.DisplayName)
                        .With("ErrorCode", "DEPENDENCY_INSTALL_ACCESS_DENIED"));
                InstallFinished?.Invoke(key, false, errMsg);
                return;
            }

            var cancellationToken = _activeDownloads[key].Token;

            if (dep.IsRawExecutable)
            {
                _logService.Write(
                    "dependency.install.binary_copy_started",
                    LogLevel.Debug,
                    LogStatus.Running,
                    "Исполняемый файл зависимости копируется в целевую папку",
                    source: SourceName,
                    properties: LogProps
                        .Create("Key", LogRedactor.CompactSafeToken(dep.Key))
                        .With("FileName", LogProps.FileName(destinationFolder)));
                string targetPath = Path.Combine(destinationFolder, dep.VerifyBinary);
                if (File.Exists(targetPath))
                {
                    try { File.Delete(targetPath); } catch { /* Игнорируем ошибки удаления старого файла */ }
                }
                File.Move(tempArchivePath, targetPath, true);
                _logService.Write(
                    "dependency.install.binary_copied",
                    LogLevel.Debug,
                    LogStatus.Succeeded,
                    "Исполняемый файл зависимости скопирован в целевую папку",
                    source: SourceName,
                    properties: LogProps
                        .Create("Key", LogRedactor.CompactSafeToken(dep.Key))
                        .With("FileName", dep.VerifyBinary));
            }
            else
            {
                // 2. Распаковка архива
                SetStatus(key, DependencyStatus.Extracting);
                _logService.Write(
                    "dependency.install.archive_extract_started",
                    LogLevel.Debug,
                    LogStatus.Running,
                    "Начата распаковка архива зависимости",
                    source: SourceName,
                    properties: LogProps
                        .Create("Key", LogRedactor.CompactSafeToken(dep.Key))
                        .With("FileName", LogProps.FileName(dep.ArchiveName)));
                await ExtractArchiveAsync(dep, tempArchivePath, destinationFolder, cancellationToken);
                _logService.Write(
                    "dependency.install.archive_extract_completed",
                    LogLevel.Debug,
                    LogStatus.Succeeded,
                    "Архив зависимости распакован",
                    source: SourceName,
                    properties: LogProps
                        .Create("Key", LogRedactor.CompactSafeToken(dep.Key))
                        .With("FileName", LogProps.FileName(dep.ArchiveName)));
            }

            // Если устанавливаем декодеры eac3to, нужно запустить тихую установку с повышением прав
            if (key.Equals("eac3to_decoders", StringComparison.OrdinalIgnoreCase))
            {
                string setupPath = Path.Combine(destinationFolder, dep.VerifyBinary);
                if (File.Exists(setupPath))
                {
                    _logService.Write(
                        "dependency.eac3to_decoders.setup_started",
                        LogLevel.Debug,
                        LogStatus.Running,
                        "Запущен тихий установщик декодеров eac3to с повышением прав",
                        source: SourceName,
                        properties: LogProps
                            .Create("Key", LogRedactor.CompactSafeToken(dep.Key))
                            .With("FileName", LogProps.FileName(setupPath))
                            .With("IsAdmin", true));
                    // Ишью 84: повышение прав здесь обосновано и сохранено осознанно.
                    // Официальный установщик декодеров пишет DirectShow-фильтры в System32/SysWOW64
                    // и разделы HKLM — без администратора установка невозможна. Запуск строго
                    // по явному действию пользователя на странице «Компоненты», событие логируется
                    // с IsAdmin. Целостность архива перед запуском уже сверена по Sha256 выше.
                    var startInfo = new ProcessStartInfo
                    {
                        FileName = setupPath,
                        Arguments = "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART",
                        UseShellExecute = true,
                        Verb = "runas"
                    };

                    try
                    {
                        using var process = Process.Start(startInfo);
                        if (process != null)
                        {
                            _logService.Write(
                                "dependency.eac3to_decoders.setup_waiting",
                                LogLevel.Debug,
                                LogStatus.Running,
                                "Ожидание завершения установщика декодеров eac3to",
                                source: SourceName,
                                properties: LogProps.Create("Key", LogRedactor.CompactSafeToken(dep.Key)));
                            await process.WaitForExitAsync(cancellationToken);
                            _logService.Write(
                                "dependency.eac3to_decoders.setup_completed",
                                LogLevel.Debug,
                                LogStatus.Succeeded,
                                "Установщик декодеров eac3to завершил работу",
                                source: SourceName,
                                properties: LogProps
                                    .Create("Key", LogRedactor.CompactSafeToken(dep.Key))
                                    .With("ExitCode", process.ExitCode));
                        }
                        else
                        {
                            throw new InvalidOperationException("Не удалось инициализировать процесс установщика декодеров.");
                        }
                    }
                    catch (Exception ex)
                    {
                        _logService.Write(
                            "dependency.eac3to_installer_failed",
                            LogLevel.Error,
                            LogStatus.Failed,
                            "Ошибка при выполнении тихого установщика декодеров eac3to",
                            ex,
                            "DependencyManager",
                            properties: LogProps
                                .Create("Key", LogRedactor.CompactSafeToken(dep.Key))
                                .With("Tool", "eac3to_decoders")
                                .With("ErrorCode", "EAC3TO_SETUP_FAILED"));
                        throw new InvalidOperationException("Не удалось выполнить тихий установщик декодеров eac3to.", ex);
                    }
                }
                else
                {
                    string missingSetupErr = $"Файл установщика декодеров '{setupPath}' не найден после распаковки архива.";
                    _logService.Write(
                        "dependency.eac3to_decoders.setup_missing",
                        LogLevel.Error,
                        LogStatus.Failed,
                        "Файл установщика декодеров eac3to не найден",
                        source: SourceName,
                        properties: LogProps
                            .Create("Key", LogRedactor.CompactSafeToken(dep.Key))
                            .With("FileName", LogProps.FileName(setupPath))
                            .With("ErrorCode", "EAC3TO_SETUP_MISSING"));
                    throw new FileNotFoundException(missingSetupErr);
                }
            }

            // 3. Верификация установки
            RefreshAllStatuses();
            if (IsInstalled(key))
            {
                lock (_cachedVersions)
                {
                    _cachedVersions.Remove(key);
                    if (key.Equals("ffmpeg", StringComparison.OrdinalIgnoreCase))
                    {
                        _cachedVersions.Remove("qaac");
                    }
                }
                InvalidatePersistentCachedVersion(key);
                if (key.Equals("ffmpeg", StringComparison.OrdinalIgnoreCase))
                {
                    InvalidatePersistentCachedVersion("qaac");
                }
                lock (_updatesAvailable)
                {
                    _updatesAvailable[key] = false;
                }
                SetStatus(key, DependencyStatus.Installed);
                _logService.Write(
                    "dependency.install.verified",
                    LogLevel.Info,
                    LogStatus.Succeeded,
                    $"Зависимость '{dep.DisplayName}' установлена и проверена",
                    source: SourceName,
                    properties: LogProps
                        .Create("Key", LogRedactor.CompactSafeToken(dep.Key))
                        .With("Group", dep.DisplayName)
                        .With("Verified", true));
                InstallFinished?.Invoke(key, true, string.Empty);

                // После установки FFmpeg повторно определяем аппаратные возможности (NVENC):
                // кэш мог быть инициализирован, когда бинарник ещё отсутствовал.
                if (key.Equals("ffmpeg", StringComparison.OrdinalIgnoreCase))
                {
                    _hardwareCache.Invalidate();
                    await _hardwareCache.InitializeAsync();
                    // Схема видео-скрипта могла быть построена до пробы: просим интерфейс пересобраться.
                    try
                    {
                        WeakReferenceMessenger.Default.Send(new HardwareCapabilitiesChangedMessage());
                    }
                    catch (Exception)
                    {
                    }
                }
            }
            else
            {
                SetStatus(key, DependencyStatus.Error);
                string err = $"Файл-маркер '{dep.VerifyBinary}' отсутствует на диске после распаковки.";
                _logService.Write(
                    "dependency.install.verify_failed",
                    LogLevel.Error,
                    LogStatus.Failed,
                    $"Зависимость '{dep.DisplayName}' не прошла проверку после установки",
                    source: SourceName,
                    properties: LogProps
                        .Create("Key", LogRedactor.CompactSafeToken(dep.Key))
                        .With("Group", dep.DisplayName)
                        .With("Verified", false)
                        .With("ErrorCode", "DEPENDENCY_VERIFY_FAILED"));
                InstallFinished?.Invoke(key, false, err);
            }
        }
        catch (OperationCanceledException)
        {
            SetStatus(key, DependencyStatus.NotInstalled);
            _logService.Write(
                "dependency.install_cancelled",
                LogLevel.Info,
                LogStatus.Cancelled,
                $"Установка зависимости '{dep.DisplayName}' отменена по запросу пользователя",
                null,
                "DependencyManager",
                properties: new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["Key"] = key,
                    ["ErrorCode"] = "cancelled"
                });
            InstallFinished?.Invoke(key, false, "Установка отменена пользователем.");
        }
        catch (Exception ex)
        {
            SetStatus(key, DependencyStatus.Error);
            _logService.Write(
                "dependency.install_failed",
                LogLevel.Error,
                LogStatus.Failed,
                $"Критический сбой в процессе загрузки, верификации или распаковки зависимости '{dep.DisplayName}' (ключ: {dep.Key})",
                ex,
                "DependencyManager",
                properties: new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["Key"] = key,
                    ["Stage"] = "install",
                    ["ErrorCode"] = "install-failed",
                    ["Retryable"] = true
                });
            InstallFinished?.Invoke(key, false, "Не удалось установить зависимость. Подробности в журнале приложения.");
        }
        finally
        {
            // Безопасное удаление временного архива
            if (File.Exists(tempArchivePath))
            {
                try { File.Delete(tempArchivePath); } catch { /* Игнорируем ошибки удаления временных файлов */ }
            }

            lock (_activeDownloads)
            {
                if (_activeDownloads.TryGetValue(key, out var cts))
                {
                    cts.Dispose();
                    _activeDownloads.Remove(key);
                }
            }

            lock (_downloadProgress)
            {
                _downloadProgress.Remove(key);
            }

            lock (_downloadSpeed)
            {
                _downloadSpeed.Remove(key);
            }
        }
    }

    /// <summary>
    /// Отменяет активную задачу загрузки/установки указанной зависимости.
    /// </summary>
    public void CancelInstallation(string key)
    {
        lock (_activeDownloads)
        {
            if (_activeDownloads.TryGetValue(key, out var cts))
            {
                cts.Cancel();
            }
        }
    }

    /// <summary>
    /// Асинхронно распаковывает архив (.tar.xz или .zip) в целевую папку, используя стороннюю библиотеку SharpCompress.
    /// Выполняется в фоновом режиме на пуле потоков без блокировки основного UI-потока.
    /// </summary>
    /// <param name="dep">Информация о зависимости.</param>
    /// <param name="archivePath">Абсолютный путь к исходному архиву на диске.</param>
    /// <param name="destinationDir">Абсолютный путь к целевой директории распаковки.</param>
    /// <param name="cancellationToken">Токен отмены для прерывания процесса распаковки по требованию пользователя.</param>
    /// <exception cref="ArgumentNullException">Инициируется, если один из входных путей равен null.</exception>
    /// <exception cref="OperationCanceledException">Инициируется, если процесс был отменен через token.</exception>
    private async Task ExtractArchiveAsync(DependencyInfo dep, string archivePath, string destinationDir, CancellationToken cancellationToken)
    {
        if (archivePath == null)
        {
            throw new ArgumentNullException(nameof(archivePath), "Путь к архиву не может быть пустым (null).");
        }

        if (destinationDir == null)
        {
            throw new ArgumentNullException(nameof(destinationDir), "Путь к целевой папке не может быть пустым (null).");
        }

        _logService.Write(
            "dependency.archive.extract_started",
            LogLevel.Debug,
            LogStatus.Running,
            "Начата асинхронная распаковка архива зависимости",
            source: SourceName,
            properties: LogProps
                .Create("FileName", LogProps.FileName(archivePath))
                .With("WorkingDirLabel", LogProps.FileName(destinationDir)));

        await Task.Run(async () =>
        {
            cancellationToken.ThrowIfCancellationRequested();

            bool isZip = archivePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);
            int extractedEntries = 0;
            int skippedEntries = 0;

            // Канонический путь назначения: все извлекаемые файлы обязаны оставаться внутри него.
            string destinationFull = Path.GetFullPath(destinationDir);
            string destinationPrefix = destinationFull.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;

            using var fileStream = File.OpenRead(archivePath);
            using var xzStream = isZip ? null : new XZStream(fileStream);
            using var reader = ReaderFactory.OpenReader(xzStream ?? (Stream)fileStream);

            while (reader.MoveToNextEntry())
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (!reader.Entry.IsDirectory)
                {
                    string? entryKey = reader.Entry.Key;
                    if (string.IsNullOrEmpty(entryKey)) continue;

                    // Отбрасываем абсолютные пути до срезки верхней папки.
                    if (IsUnsafeEntryKey(entryKey))
                    {
                        skippedEntries++;
                        LogSkippedEntry(archivePath, entryKey);
                        continue;
                    }

                    if (dep.StripTopLevelFolder)
                    {
                        int slashIndex = entryKey.IndexOf('/');
                        if (slashIndex == -1) slashIndex = entryKey.IndexOf('\\');
                        if (slashIndex != -1 && slashIndex < entryKey.Length - 1)
                        {
                            entryKey = entryKey.Substring(slashIndex + 1);
                        }

                        if (string.IsNullOrEmpty(entryKey)) continue;

                        // Срезка могла оголить абсолютный путь или выход наверх — проверяем повторно.
                        if (IsUnsafeEntryKey(entryKey))
                        {
                            skippedEntries++;
                            LogSkippedEntry(archivePath, entryKey);
                            continue;
                        }
                    }

                    // Отбрасываем записи с выходом наверх: ни один сегмент не должен быть "..".
                    if (ContainsParentSegment(entryKey))
                    {
                        skippedEntries++;
                        LogSkippedEntry(archivePath, entryKey);
                        continue;
                    }

                    // Канонизация итогового пути и проверка префикса назначения.
                    string targetPath;
                    try
                    {
                        targetPath = Path.GetFullPath(Path.Combine(destinationFull, entryKey));
                    }
                    catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException || ex is PathTooLongException)
                    {
                        skippedEntries++;
                        LogSkippedEntry(archivePath, entryKey);
                        continue;
                    }

                    if (!targetPath.StartsWith(destinationPrefix, StringComparison.OrdinalIgnoreCase))
                    {
                        skippedEntries++;
                        LogSkippedEntry(archivePath, entryKey);
                        continue;
                    }

                    extractedEntries++;
                    string? dir = Path.GetDirectoryName(targetPath);
                    if (dir != null && !Directory.Exists(dir))
                    {
                        Directory.CreateDirectory(dir);
                    }

                    using var entryStream = reader.OpenEntryStream();
                    using var targetFileStream = new FileStream(targetPath, FileMode.Create, FileAccess.Write, FileShare.None, 8192, true);
                    await entryStream.CopyToAsync(targetFileStream, cancellationToken);
                }
            }

            _logService.Write(
                "dependency.archive.extract_completed",
                LogLevel.Debug,
                LogStatus.Succeeded,
                $"Архив зависимости распакован, извлечено элементов: {extractedEntries}",
                source: SourceName,
                properties: LogProps
                    .Create("FileName", LogProps.FileName(archivePath))
                    .With("Count", extractedEntries)
                    .With("Skipped", skippedEntries));
        }, cancellationToken);
    }

    /// <summary>
    /// Определяет, является ли имя записи архива заведомо опасным: абсолютный путь
    /// или путь с ведущим разделителем каталога.
    /// </summary>
    private static bool IsUnsafeEntryKey(string entryKey)
    {
        return entryKey.Length == 0
            || Path.IsPathRooted(entryKey)
            || entryKey[0] == '/'
            || entryKey[0] == '\\';
    }

    /// <summary>
    /// Проверяет, содержит ли имя записи сегмент выхода наверх ("..").
    /// </summary>
    private static bool ContainsParentSegment(string entryKey)
    {
        string[] segments = entryKey.Split(new[] { '/', '\\' }, StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
        {
            return true;
        }

        foreach (string segment in segments)
        {
            if (segment == "..")
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Фиксирует в журнале пропуск опасной записи архива, выходящей за пределы папки назначения.
    /// </summary>
    private void LogSkippedEntry(string archivePath, string entryKey)
    {
        _logService.Write(
            "dependency.archive.entry_skipped",
            LogLevel.Warning,
            LogStatus.Skipped,
            "Пропущена опасная запись архива: путь выходит за пределы папки назначения",
            source: SourceName,
            properties: LogProps
                .Create("FileName", LogProps.FileName(archivePath))
                .With("Value", LogProps.FileName(entryKey))
                .With("ErrorCode", "PATH_TRAVERSAL_BLOCKED"));
    }

    /// <summary>
    /// Физически удаляет папку зависимости с диска и сбрасывает статус.
    /// </summary>
    public async Task<bool> RemoveDependencyAsync(string key)
    {
        var dep = _registry.FirstOrDefault(d => d.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
        if (dep == null)
        {
            _logService.Write(
                "dependency.remove.unknown_key",
                LogLevel.Error,
                LogStatus.Failed,
                $"Запрошено удаление неизвестной зависимости '{LogRedactor.CompactSafeToken(key)}'",
                source: SourceName,
                properties: LogProps
                    .Create("Key", LogRedactor.CompactSafeToken(key))
                    .With("ErrorCode", "DEPENDENCY_NOT_IN_MANIFEST"));
            return false;
        }

        if (GetBinarySource(key) != BinarySource.Builtin)
        {
            // Свой файл пользователя никогда не удаляется: встроенной папки
            // может не быть, статус пересчитывается по фактическому наличию файла.
            _logService.Write(
                "dependency.remove.custom_source_skipped",
                LogLevel.Info,
                LogStatus.Skipped,
                $"Удаление зависимости '{dep.DisplayName}' пропущено: задан свой источник бинарника",
                source: SourceName,
                properties: LogProps
                    .Create("Key", LogRedactor.CompactSafeToken(dep.Key))
                    .With("ErrorCode", "BINARY_SOURCE_CUSTOM"));
            RefreshAllStatuses();
            return true;
        }

        _logService.Write(
            "dependency.remove.started",
            LogLevel.Info,
            LogStatus.Running,
            $"Начато удаление зависимости '{dep.DisplayName}'",
            source: SourceName,
            properties: LogProps
                .Create("Key", LogRedactor.CompactSafeToken(dep.Key))
                .With("Group", dep.DisplayName));

        if (key.Equals("eac3to_decoders", StringComparison.OrdinalIgnoreCase))
        {
            _logService.Write(
                "dependency.eac3to_decoders.uninstall_started",
                LogLevel.Info,
                LogStatus.Running,
                "Удаление декодеров eac3to: используется оригинальный деинсталлятор из реестра",
                source: SourceName,
                properties: LogProps.Create("Key", LogRedactor.CompactSafeToken(dep.Key)));
            bool uninstalledViaSetup = false;
            try
            {
                string? uninstallStr = GetEac3toDecodersUninstallString();
                if (!string.IsNullOrEmpty(uninstallStr))
                {
                    string exePath = uninstallStr.Trim().Trim('"');
                    if (File.Exists(exePath))
                    {
                        _logService.Write(
                            "dependency.eac3to_decoders.uninstaller_started",
                            LogLevel.Debug,
                            LogStatus.Running,
                            "Запущен оригинальный деинсталлятор декодеров eac3to в тихом режиме",
                            source: SourceName,
                            properties: LogProps
                                .Create("Key", LogRedactor.CompactSafeToken(dep.Key))
                                .With("FileName", LogProps.FileName(exePath))
                                .With("IsAdmin", true));
                        // Ишью 84: повышение прав обосновано — официальный деинсталлятор чистит
                        // системные фильтры и реестр HKLM. Запуск только по явному действию
                        // пользователя (удаление компонента), событие логируется с IsAdmin.
                        var startInfo = new ProcessStartInfo
                        {
                            FileName = exePath,
                            Arguments = "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART",
                            UseShellExecute = true,
                            Verb = "runas"
                        };
                        using var process = Process.Start(startInfo);
                        if (process != null)
                        {
                            await process.WaitForExitAsync();
                            _logService.Write(
                                "dependency.eac3to_decoders.uninstaller_completed",
                                LogLevel.Debug,
                                LogStatus.Succeeded,
                                "Деинсталлятор декодеров eac3to завершил работу",
                                source: SourceName,
                                properties: LogProps
                                    .Create("Key", LogRedactor.CompactSafeToken(dep.Key))
                                    .With("ExitCode", process.ExitCode));
                            uninstalledViaSetup = true;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                _logService.Write(
                    "dependency.eac3to_uninstall_failed",
                    LogLevel.Error,
                    LogStatus.Failed,
                    "Ошибка при вызове официального деинсталлятора eac3to",
                    ex,
                    "DependencyManager",
                    properties: LogProps
                        .Create("Key", LogRedactor.CompactSafeToken(dep.Key))
                        .With("Tool", "eac3to_decoders")
                        .With("ErrorCode", "EAC3TO_UNINSTALLER_FAILED"));
            }

            if (!uninstalledViaSetup)
            {
                _logService.Write(
                    "dependency.eac3to_decoders.uninstaller_fallback",
                    LogLevel.Warning,
                    LogStatus.RetryScheduled,
                    "Официальный деинсталлятор декодеров eac3to недоступен, применяется резервная ручная деинсталляция",
                    source: SourceName,
                    properties: LogProps
                        .Create("Key", LogRedactor.CompactSafeToken(dep.Key))
                        .With("ErrorCode", "EAC3TO_UNINSTALLER_UNAVAILABLE")
                        .With("Retryable", true));
                string tempBatPath = Path.Combine(Path.GetTempPath(), $"uninstall_eac3to_decoders_{Guid.NewGuid():N}.bat");
                try
                {
                    var commands = new List<string>
                    {
                        "@echo off",
                        "chcp 65001 > nul",
                        "",
                        ":: Разрегистрация DirectShow-фильтров из SysWOW64",
                        "if exist \"%SystemRoot%\\SysWOW64\\NeAudio2.ax\" \"%SystemRoot%\\SysWOW64\\regsvr32.exe\" /u /s \"%SystemRoot%\\SysWOW64\\NeAudio2.ax\"",
                        "if exist \"%SystemRoot%\\SysWOW64\\ASAudioHD.ax\" \"%SystemRoot%\\SysWOW64\\regsvr32.exe\" /u /s \"%SystemRoot%\\SysWOW64\\ASAudioHD.ax\"",
                        "if exist \"%SystemRoot%\\SysWOW64\\CinemasterAudio.dll\" \"%SystemRoot%\\SysWOW64\\regsvr32.exe\" /u /s \"%SystemRoot%\\SysWOW64\\CinemasterAudio.dll\"",
                        "",
                        ":: Разрегистрация DirectShow-фильтров из System32",
                        "if exist \"%SystemRoot%\\System32\\NeAudio2.ax\" \"%SystemRoot%\\System32\\regsvr32.exe\" /u /s \"%SystemRoot%\\System32\\NeAudio2.ax\"",
                        "if exist \"%SystemRoot%\\System32\\ASAudioHD.ax\" \"%SystemRoot%\\System32\\regsvr32.exe\" /u /s \"%SystemRoot%\\System32\\ASAudioHD.ax\"",
                        "if exist \"%SystemRoot%\\System32\\CinemasterAudio.dll\" \"%SystemRoot%\\System32\\regsvr32.exe\" /u /s \"%SystemRoot%\\System32\\CinemasterAudio.dll\"",
                        "",
                        ":: Удаление специфичных файлов декодеров из SysWOW64",
                        "if exist \"%SystemRoot%\\SysWOW64\\NeAudio2.ax\" del /f /q \"%SystemRoot%\\SysWOW64\\NeAudio2.ax\"",
                        "if exist \"%SystemRoot%\\SysWOW64\\NeDtsDec.dll\" del /f /q \"%SystemRoot%\\SysWOW64\\NeDtsDec.dll\"",
                        "if exist \"%SystemRoot%\\SysWOW64\\NeEacDec.dll\" del /f /q \"%SystemRoot%\\SysWOW64\\NeEacDec.dll\"",
                        "if exist \"%SystemRoot%\\SysWOW64\\AdvrCntr2.dll\" del /f /q \"%SystemRoot%\\SysWOW64\\AdvrCntr2.dll\"",
                        "if exist \"%SystemRoot%\\SysWOW64\\ASAudioHD.ax\" del /f /q \"%SystemRoot%\\SysWOW64\\ASAudioHD.ax\"",
                        "if exist \"%SystemRoot%\\SysWOW64\\checkactivate.dll\" del /f /q \"%SystemRoot%\\SysWOW64\\checkactivate.dll\"",
                        "if exist \"%SystemRoot%\\SysWOW64\\MagCore.dll\" del /f /q \"%SystemRoot%\\SysWOW64\\MagCore.dll\"",
                        "if exist \"%SystemRoot%\\SysWOW64\\MagPCMac.dll\" del /f /q \"%SystemRoot%\\SysWOW64\\MagPCMac.dll\"",
                        "if exist \"%SystemRoot%\\SysWOW64\\MagUIEngine.dll\" del /f /q \"%SystemRoot%\\SysWOW64\\MagUIEngine.dll\"",
                        "if exist \"%SystemRoot%\\SysWOW64\\MagUIInter.dll\" del /f /q \"%SystemRoot%\\SysWOW64\\MagUIInter.dll\"",
                        "if exist \"%SystemRoot%\\SysWOW64\\dtsdecoderdll.dll\" del /f /q \"%SystemRoot%\\SysWOW64\\dtsdecoderdll.dll\"",
                        "if exist \"%SystemRoot%\\SysWOW64\\CinemasterAudio.dll\" del /f /q \"%SystemRoot%\\SysWOW64\\CinemasterAudio.dll\"",
                        "",
                        ":: Удаление специфичных файлов декодеров из System32",
                        "if exist \"%SystemRoot%\\System32\\NeAudio2.ax\" del /f /q \"%SystemRoot%\\System32\\NeAudio2.ax\"",
                        "if exist \"%SystemRoot%\\System32\\NeDtsDec.dll\" del /f /q \"%SystemRoot%\\System32\\NeDtsDec.dll\"",
                        "if exist \"%SystemRoot%\\System32\\NeEacDec.dll\" del /f /q \"%SystemRoot%\\System32\\NeEacDec.dll\"",
                        "if exist \"%SystemRoot%\\System32\\AdvrCntr2.dll\" del /f /q \"%SystemRoot%\\System32\\AdvrCntr2.dll\"",
                        "if exist \"%SystemRoot%\\System32\\ASAudioHD.ax\" del /f /q \"%SystemRoot%\\System32\\ASAudioHD.ax\"",
                        "if exist \"%SystemRoot%\\System32\\checkactivate.dll\" del /f /q \"%SystemRoot%\\System32\\checkactivate.dll\"",
                        "if exist \"%SystemRoot%\\System32\\MagCore.dll\" del /f /q \"%SystemRoot%\\System32\\MagCore.dll\"",
                        "if exist \"%SystemRoot%\\System32\\MagPCMac.dll\" del /f /q \"%SystemRoot%\\System32\\MagPCMac.dll\"",
                        "if exist \"%SystemRoot%\\System32\\MagUIEngine.dll\" del /f /q \"%SystemRoot%\\System32\\MagUIEngine.dll\"",
                        "if exist \"%SystemRoot%\\System32\\MagUIInter.dll\" del /f /q \"%SystemRoot%\\System32\\MagUIInter.dll\"",
                        "if exist \"%SystemRoot%\\System32\\dtsdecoderdll.dll\" del /f /q \"%SystemRoot%\\System32\\dtsdecoderdll.dll\"",
                        "if exist \"%SystemRoot%\\System32\\CinemasterAudio.dll\" del /f /q \"%SystemRoot%\\System32\\CinemasterAudio.dll\"",
                        "",
                        ":: Удаление файлов из директории Windows",
                        "if exist \"%SystemRoot%\\neroAacEnc.exe\" del /f /q \"%SystemRoot%\\neroAacEnc.exe\"",
                        "if exist \"%SystemRoot%\\surcode\" rd /s /q \"%SystemRoot%\\surcode\"",
                        "",
                        ":: Очистка разделов реестра",
                        "reg delete \"HKLM\\SOFTWARE\\Ahead\\Installation\\Families\\Nero 7\" /f >nul 2>&1",
                        "reg delete \"HKLM\\SOFTWARE\\Ahead\\Installation\\Families\\Plugins\" /f >nul 2>&1",
                        "reg delete \"HKLM\\SOFTWARE\\Sonic\\CommonMPEGDecoders\\4.2\\AudioDecoder\" /f >nul 2>&1",
                        "reg delete \"HKLM\\SOFTWARE\\Minnetonka Audio Software\\SurCode DVD-DTS\" /f >nul 2>&1",
                        "reg delete \"HKLM\\SOFTWARE\\WOW6432Node\\Microsoft\\Windows\\CurrentVersion\\Uninstall\\{167887DA-6C4F-4265-8139-8750A543FD52}_is1\" /f >nul 2>&1",
                        "reg delete \"HKLM\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Uninstall\\{167887DA-6C4F-4265-8139-8750A543FD52}_is1\" /f >nul 2>&1"
                    };

                    File.WriteAllLines(tempBatPath, commands, System.Text.Encoding.ASCII);

                    _logService.Write(
                        "dependency.eac3to_decoders.manual_uninstall_started",
                        LogLevel.Debug,
                        LogStatus.Running,
                        "Запущен резервный сценарий удаления декодеров eac3to с повышением прав",
                        source: SourceName,
                        properties: LogProps
                            .Create("Key", LogRedactor.CompactSafeToken(dep.Key))
                            .With("FileName", LogProps.FileName(tempBatPath))
                            .With("IsAdmin", true));
                    // Ишью 84: повышение прав обосновано — резервная чистка системных фильтров
                    // (System32/SysWOW64) и веток HKLM без официального деинсталлятора.
                    // Запуск только по явному действию пользователя, скрипт генерируется
                    // локально (не скачивается), событие логируется с IsAdmin.
                    var startInfo = new ProcessStartInfo
                    {
                        FileName = "cmd.exe",
                        Arguments = $"/c \"{tempBatPath}\"",
                        UseShellExecute = true,
                        Verb = "runas",
                        CreateNoWindow = true,
                        WindowStyle = ProcessWindowStyle.Hidden
                    };

                    using var process = Process.Start(startInfo);
                    if (process != null)
                    {
                        await process.WaitForExitAsync();
                        _logService.Write(
                            "dependency.eac3to_decoders.manual_uninstall_completed",
                            LogLevel.Debug,
                            LogStatus.Succeeded,
                            "Резервное удаление декодеров eac3to завершено",
                            source: SourceName,
                            properties: LogProps
                                .Create("Key", LogRedactor.CompactSafeToken(dep.Key))
                                .With("ExitCode", process.ExitCode));
                    }
                    else
                    {
                        throw new InvalidOperationException("Не удалось запустить процесс удаления.");
                    }
                }
                catch (Exception ex)
                {
                    _logService.Write(
                        "dependency.nero_fallback_removal_failed",
                        LogLevel.Error,
                        LogStatus.Failed,
                        "Ошибка при резервном удалении декодеров Nero",
                        ex,
                        "DependencyManager",
                        properties: LogProps
                            .Create("Key", LogRedactor.CompactSafeToken(dep.Key))
                            .With("Tool", "eac3to_decoders")
                            .With("ErrorCode", "NERO_FALLBACK_REMOVAL_FAILED"));
                }
                finally
                {
                    if (File.Exists(tempBatPath))
                    {
                        try { File.Delete(tempBatPath); } catch { /* Игнорируем ошибки удаления временного файла */ }
                    }
                }
            }
        }

        string folderPath = Path.Combine(BinDir, dep.Subfolder);
        // Переходный период миграции (ишью 46): файлы могли остаться в каталоге
        // установки (<exe>\bin), пока канонический каталог уже используется.
        // Удаляем обе папки, чтобы статус «Компонентов» не расходился с диском
        // («показывает установлено, а удалить не даёт»).
        string legacyFolderPath = Path.Combine(_pathManager.GetBaseDirectory(), "bin", dep.Subfolder);
        bool legacyDiffers = !PathsEqual(folderPath, legacyFolderPath);
        lock (_cachedVersions)
        {
            _cachedVersions.Remove(key);
            if (key.Equals("ffmpeg", StringComparison.OrdinalIgnoreCase))
            {
                _cachedVersions.Remove("qaac");
            }
        }
        InvalidatePersistentCachedVersion(key);
        if (key.Equals("ffmpeg", StringComparison.OrdinalIgnoreCase))
        {
            InvalidatePersistentCachedVersion("qaac");
        }
        lock (_updatesAvailable)
        {
            _updatesAvailable[key] = false;
        }

        bool canonicalExists = Directory.Exists(folderPath);
        bool legacyExists = legacyDiffers && Directory.Exists(legacyFolderPath);
        if (!canonicalExists && !legacyExists)
        {
            _logService.Write(
                "dependency.folder_missing",
                LogLevel.Warning,
                LogStatus.Skipped,
                $"Папка зависимости '{dep.DisplayName}' не обнаружена на диске, статус сброшен в NotInstalled",
                null,
                "DependencyManager",
                properties: new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["Key"] = key,
                    ["ErrorCode"] = "folder-missing"
                });
            SetStatus(key, DependencyStatus.NotInstalled);
            return true;
        }

        // Legacy-остаток удаляем только при побайтовой идентичности дереву назначения:
        // расходящиеся файлы (например, конфликт после миграции) молча не трём —
        // это скачанные данные пользователя, а не мусор.
        bool legacyMatches = canonicalExists && legacyExists && TreesIdentical(legacyFolderPath, folderPath);
        if (canonicalExists && legacyExists && !legacyMatches)
        {
            _logService.Write(
                "dependency.remove.legacy_diverged",
                LogLevel.Warning,
                LogStatus.Skipped,
                $"В каталоге установки остались отличающиеся файлы зависимости '{dep.DisplayName}', удалена только копия из LocalAppData",
                null,
                "DependencyManager",
                properties: LogProps
                    .Create("Key", LogRedactor.CompactSafeToken(dep.Key))
                    .With("Group", dep.DisplayName)
                    .With("Retryable", true));
        }

        try
        {
            if (canonicalExists)
            {
                Directory.Delete(folderPath, true);
            }

            if (legacyExists && (!canonicalExists || legacyMatches))
            {
                Directory.Delete(legacyFolderPath, true);
                _logService.Write(
                    "dependency.remove.legacy_cleaned",
                    LogLevel.Info,
                    LogStatus.Succeeded,
                    $"Удалён остаток зависимости '{dep.DisplayName}' из каталога установки",
                    source: SourceName,
                    properties: LogProps
                        .Create("Key", LogRedactor.CompactSafeToken(dep.Key))
                        .With("Group", dep.DisplayName));
            }

            if (legacyExists && canonicalExists && !legacyMatches)
            {
                _logService.Write(
                    "dependency.folder_removal_failed",
                    LogLevel.Warning,
                    LogStatus.Skipped,
                    $"Не удалось полностью удалить зависимость '{dep.DisplayName}': в каталоге установки остались отличающиеся файлы",
                    null,
                    "DependencyManager",
                    properties: LogProps
                        .Create("Key", LogRedactor.CompactSafeToken(dep.Key))
                        .With("Group", dep.DisplayName)
                        .With("ErrorCode", "DEPENDENCY_LEGACY_DIVERGED"));
                RefreshAllStatuses();
                return false;
            }

            _logService.Write(
                "dependency.remove.completed",
                LogLevel.Info,
                LogStatus.Succeeded,
                $"Папка зависимости '{dep.DisplayName}' удалена с диска",
                source: SourceName,
                properties: LogProps
                    .Create("Key", LogRedactor.CompactSafeToken(dep.Key))
                    .With("Group", dep.DisplayName)
                    .With("Verified", true));
            SetStatus(key, DependencyStatus.NotInstalled);
            return true;
        }
        catch (Exception ex)
        {
            _logService.Write(
                "dependency.folder_removal_failed",
                LogLevel.Error,
                LogStatus.Failed,
                $"Не удалось удалить папку зависимости '{dep.DisplayName}'",
                ex,
                "DependencyManager",
                properties: LogProps
                    .Create("Key", LogRedactor.CompactSafeToken(dep.Key))
                    .With("Group", dep.DisplayName)
                    .With("ErrorCode", "DEPENDENCY_FOLDER_REMOVAL_FAILED"));
            SetStatus(key, DependencyStatus.Error);
            return false;
        }
    }

    /// <summary>
    /// Вспомогательный метод для форматирования скорости скачивания в человекочитаемый вид.
    /// </summary>
    private static string FormatSpeed(double bytesPerSec)
    {
        if (bytesPerSec >= 1048576)
        {
            return $"{bytesPerSec / 1048576:F1} МБ/с";
        }
        if (bytesPerSec >= 1024)
        {
            return $"{bytesPerSec / 1024:F1} КБ/с";
        }
        return $"{bytesPerSec:F0} Б/с";
    }

    /// <summary>
    /// Ищет строку деинсталляции eac3to Decoder Pack в реестре Windows.
    /// </summary>
    private static string? GetEac3toDecodersUninstallString()
    {
        string[] registryPaths = new[]
        {
            @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall",
            @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall"
        };

        foreach (var path in registryPaths)
        {
            try
            {
                using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(path);
                if (key == null) continue;

                // Сначала пробуем прямой поиск по известному GUID инсталлятора
                using var subKeyGuid = key.OpenSubKey("{167887DA-6C4F-4265-8139-8750A543FD52}_is1");
                if (subKeyGuid != null)
                {
                    var val = subKeyGuid.GetValue("UninstallString")?.ToString();
                    if (!string.IsNullOrEmpty(val)) return val;
                }

                // Резервный поиск по DisplayName в цикле
                foreach (var subKeyName in key.GetSubKeyNames())
                {
                    try
                    {
                        using var subKey = key.OpenSubKey(subKeyName);
                        if (subKey == null) continue;

                        var displayName = subKey.GetValue("DisplayName")?.ToString();
                        if (displayName != null && displayName.Contains("eac3to Decoder Pack", StringComparison.OrdinalIgnoreCase))
                        {
                            var val = subKey.GetValue("UninstallString")?.ToString();
                            if (!string.IsNullOrEmpty(val)) return val;
                        }
                    }
                    catch { /* Игнорируем ошибки доступа к отдельным разделам */ }
                }
            }
            catch { /* Игнорируем ошибки доступа к ветке реестра */ }
        }
        return null;
    }

    /// <summary>
    /// Выполняет фоновую проверку обновлений всех зависимостей (yt-dlp, FFmpeg, MKVToolNix, eac3to) раз в сутки.
    /// </summary>
    public async Task CheckAllDependencyUpdatesAsync(bool force = false)
    {
        try
        {
            string lastCheckStr = _settingsManager.GetSetting("Updates", "LastDepsCheckTime", string.Empty) ?? string.Empty;
            if (!force && DateTime.TryParse(lastCheckStr, out DateTime lastCheckTime))
            {
                if (DateTime.UtcNow - lastCheckTime < TimeSpan.FromDays(1))
                {
                    _logService.Write(
                        "dependency.update_check.throttled",
                        LogLevel.Debug,
                        LogStatus.Skipped,
                        "Проверка обновлений всех зависимостей выполнялась менее 24 часов назад, проверка пропущена",
                        source: SourceName,
                        properties: LogProps
                            .Create("ElapsedMs", 24.0 * 60.0 * 60.0 * 1000.0)
                            .With("Group", "AllDependencies"));
                    return;
                }
            }

            _logService.Write(
                "dependency.update_check.started",
                LogLevel.Debug,
                LogStatus.Running,
                "Запущена фоновая проверка обновлений всех зависимостей",
                source: SourceName,
                properties: LogProps.Create("Group", "AllDependencies"));

            // Проверки yt-dlp и Whisper уважают собственный 24-часовой троттлинг:
            // force:true сюда приходит только при ручной проверке со страницы «Компоненты».
            // 1. Проверяем обновления yt-dlp
            await CheckAndUpdateYtDlpAsync(force: force);

            // 1.1. Проверяем обновления Whisper
            await CheckAndUpdateWhisperAsync(force: force);

            // 2. Проверяем остальной набор зависимостей из релиза deps-v1 на GitHub.
            // Короткий таймаут на запрос: общий _httpClient не трогаем, чтобы не ломать скачивания.
            using var updateCheckTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(UpdateCheckHttpTimeoutSeconds));
            using var request = new HttpRequestMessage(HttpMethod.Get, "https://api.github.com/repos/krnzhnr/k-tools/releases/tags/deps-v1");
            request.Headers.UserAgent.Clear();
            request.Headers.UserAgent.ParseAdd("KTools-DependencyManager-WinUI3");

            using var response = await TrySendUpdateCheckAsync(request, updateCheckTimeout.Token, "deps");
            if (response == null)
            {
                // Тихий пропуск при офлайне, таймауте или ограничении частоты:
                // метка времени не обновляется, повторная попытка будет при следующем запуске.
                return;
            }

            if (response.IsSuccessStatusCode)
            {
                string json = await response.Content.ReadAsStringAsync();
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("body", out var bodyProp))
                {
                    string body = bodyProp.GetString() ?? string.Empty;
                    var match = System.Text.RegularExpressions.Regex.Match(body, @"```json:versions\s*(\{[\s\S]*?\})\s*```");
                    if (match.Success)
                    {
                        string jsonVersions = match.Groups[1].Value;
                        using var verDoc = JsonDocument.Parse(jsonVersions);
                        var remoteVersions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                        foreach (var prop in verDoc.RootElement.EnumerateObject())
                        {
                            string key = prop.Name;
                            string remoteVersion = string.Empty;

                            if (prop.Value.ValueKind == JsonValueKind.String)
                            {
                                remoteVersion = prop.Value.GetString() ?? string.Empty;
                            }
                            else if (prop.Value.ValueKind == JsonValueKind.Array)
                            {
                                foreach (var item in prop.Value.EnumerateArray())
                                {
                                    if (item.ValueKind == JsonValueKind.String)
                                    {
                                        remoteVersion = item.GetString() ?? string.Empty;
                                        break;
                                    }
                                }
                            }

                            if (!string.IsNullOrEmpty(remoteVersion))
                            {
                                remoteVersions[key] = remoteVersion;
                            }
                        }

                        // Версионные пробы идут строго последовательно (без веера процессов),
                        // с общим бюджетом времени; закэшированное не перезапрашивается.
                        var versionProbeWatch = Stopwatch.StartNew();

                        // Проверяем FFmpeg и QAAC раздельно (ишью 54): обновление доступно,
                        // если отличается версия соответствующего компонента
                        bool ffmpegInstalled = IsInstalled("ffmpeg");
                        bool qaacInstalled = IsInstalled("qaac");
                        if (ffmpegInstalled || qaacInstalled)
                        {
                            bool ffmpegUpdate = false;
                            if (ffmpegInstalled)
                            {
                                string localFfmpegVer = (await GetInstalledVersionWithinBudgetAsync("ffmpeg", versionProbeWatch)).TrimStart('v', 'V').Trim();
                                if (remoteVersions.TryGetValue("ffmpeg", out var remoteFfmpeg) &&
                                    !string.IsNullOrEmpty(localFfmpegVer))
                                {
                                    string cleanRemoteFfmpeg = remoteFfmpeg.TrimStart('v', 'V').Trim();
                                    if (!cleanRemoteFfmpeg.Equals(localFfmpegVer, StringComparison.OrdinalIgnoreCase))
                                    {
                                        ffmpegUpdate = true;
                                        _logService.Write(
                                        "dependency.update.available",
                                        LogLevel.Info,
                                        LogStatus.Changed,
                                        $"Обнаружена новая версия FFmpeg: удалённая {LogRedactor.CompactSafeToken(remoteFfmpeg)}, локальная {LogRedactor.CompactSafeToken(localFfmpegVer)}",
                                        source: SourceName,
                                        properties: LogProps
                                            .Create("Key", "ffmpeg")
                                            .With("Version", LogRedactor.CompactSafeToken(remoteFfmpeg)));
                                    }
                                }
                            }

                            bool qaacUpdate = false;
                            if (qaacInstalled)
                            {
                                string localQaacVer = (await GetInstalledVersionWithinBudgetAsync("qaac", versionProbeWatch)).TrimStart('v', 'V').Trim();
                                if (remoteVersions.TryGetValue("qaac", out var remoteQaac) &&
                                    !string.IsNullOrEmpty(localQaacVer))
                                {
                                    string cleanRemoteQaac = remoteQaac.TrimStart('v', 'V').Trim();
                                    if (!cleanRemoteQaac.Equals(localQaacVer, StringComparison.OrdinalIgnoreCase))
                                    {
                                        qaacUpdate = true;
                                        _logService.Write(
                                            "dependency.update.available",
                                            LogLevel.Info,
                                            LogStatus.Changed,
                                            $"Обнаружена новая версия QAAC: удалённая {LogRedactor.CompactSafeToken(remoteQaac)}, локальная {LogRedactor.CompactSafeToken(localQaacVer)}",
                                            source: SourceName,
                                            properties: LogProps
                                                .Create("Key", "qaac")
                                                .With("Version", LogRedactor.CompactSafeToken(remoteQaac)));
                                    }
                                }
                            }

                            lock (_updatesAvailable)
                            {
                                _updatesAvailable["ffmpeg"] = ffmpegUpdate;
                                _updatesAvailable["qaac"] = qaacUpdate;
                            }
                            StatusChanged?.Invoke("ffmpeg", GetStatus("ffmpeg"));
                            StatusChanged?.Invoke("qaac", GetStatus("qaac"));
                        }

                        // Проверяем остальные зависимости из манифеста
                        foreach (var kvp in remoteVersions)
                        {
                            string depKey = kvp.Key;
                            if (depKey.Equals("ffmpeg", StringComparison.OrdinalIgnoreCase) ||
                                depKey.Equals("qaac", StringComparison.OrdinalIgnoreCase))
                            {
                                continue;
                            }

                            if (!IsInstalled(depKey))
                            {
                                continue;
                            }

                            string localVer = (await GetInstalledVersionWithinBudgetAsync(depKey, versionProbeWatch)).TrimStart('v', 'V').Trim();
                            string remoteVer = kvp.Value.TrimStart('v', 'V').Trim();
                            bool hasUpdate = !string.IsNullOrEmpty(localVer) &&
                                !remoteVer.Equals(localVer, StringComparison.OrdinalIgnoreCase);

                            lock (_updatesAvailable)
                            {
                                _updatesAvailable[depKey] = hasUpdate;
                            }

                            if (hasUpdate)
                            {
                                _logService.Write(
                                "dependency.update.available",
                                LogLevel.Info,
                                LogStatus.Changed,
                                $"Для зависимости '{depKey}' доступна новая версия: удалённая {LogRedactor.CompactSafeToken(kvp.Value)}, локальная {LogRedactor.CompactSafeToken(localVer)}",
                                source: SourceName,
                                properties: LogProps
                                    .Create("Key", LogRedactor.CompactSafeToken(depKey))
                                    .With("Version", LogRedactor.CompactSafeToken(kvp.Value)));
                            }
                            StatusChanged?.Invoke(depKey, GetStatus(depKey));
                        }
                    }
                }
            }

            _settingsManager.SetSetting("Updates", "LastDepsCheckTime", DateTime.UtcNow.ToString("o"));
        }
        catch (Exception ex)
        {
            _logService.Write(
                "dependency.update_check_failed",
                LogLevel.Error,
                LogStatus.Failed,
                "Ошибка при фоновой проверке обновлений зависимостей",
                ex,
                "DependencyManager",
                properties: LogProps
                    .Create("Stage", "dependency_update_check")
                    .With("ErrorCode", "DEPENDENCY_UPDATE_CHECK_FAILED")
                    .With("Retryable", true));
        }
    }

    /// <summary>
    /// Отправляет фоновый запрос проверки обновлений с коротким таймаутом.
    /// При офлайне, таймауте или ограничении частоты тихо возвращает null без ретраев
    /// (повторные попытки остаются на политике Polly у HttpClient и следующем запуске).
    /// Неуспешные ответы, не связанные с доступностью сети, возвращаются вызывающему
    /// коду для штатной обработки.
    /// </summary>
    /// <returns>Ответ сервиса либо null, если запрос тихо пропущен.</returns>
    private async Task<HttpResponseMessage?> TrySendUpdateCheckAsync(
        HttpRequestMessage request,
        CancellationToken timeoutToken,
        string key)
    {
        HttpResponseMessage response;
        try
        {
            response = await _httpClient.SendAsync(request, timeoutToken);
        }
        catch (OperationCanceledException ex) when (timeoutToken.IsCancellationRequested)
        {
            _logService.Write(
                "dependency.update_check.skipped",
                LogLevel.Debug,
                LogStatus.Skipped,
                "Проверка обновлений пропущена: превышен короткий таймаут сетевого запроса",
                ex,
                SourceName,
                properties: LogProps
                    .Create("Key", LogRedactor.CompactSafeToken(key))
                    .With("Reason", "Timeout"));
            return null;
        }
        catch (HttpRequestException ex)
        {
            _logService.Write(
                "dependency.update_check.skipped",
                LogLevel.Debug,
                LogStatus.Skipped,
                "Проверка обновлений пропущена: сеть недоступна",
                ex,
                SourceName,
                properties: LogProps
                    .Create("Key", LogRedactor.CompactSafeToken(key))
                    .With("Reason", "Offline"));
            return null;
        }
        catch (Exception ex)
        {
            _logService.Write(
                "dependency.update_check_failed",
                LogLevel.Error,
                LogStatus.Failed,
                "Ошибка при фоновой проверке обновлений зависимостей",
                ex,
                "DependencyManager",
                properties: LogProps
                    .Create("Stage", "dependency_update_check")
                    .With("ErrorCode", "DEPENDENCY_UPDATE_CHECK_FAILED")
                    .With("Retryable", true));
            return null;
        }

        if (response.StatusCode == (System.Net.HttpStatusCode)429 || IsUpdateCheckRateLimited(response))
        {
            _logService.Write(
                "dependency.update_check.skipped",
                LogLevel.Debug,
                LogStatus.Skipped,
                "Проверка обновлений пропущена: сервис ограничил частоту запросов",
                source: SourceName,
                properties: LogProps
                    .Create("Key", LogRedactor.CompactSafeToken(key))
                    .With("StatusCode", ((int)response.StatusCode).ToString(System.Globalization.CultureInfo.InvariantCulture))
                    .With("Reason", "RateLimited"));
            response.Dispose();
            return null;
        }

        return response;
    }

    /// <summary>
    /// Проверяет, ответил ли сервис признаком исчерпания лимита частоты запросов GitHub API.
    /// </summary>
    private static bool IsUpdateCheckRateLimited(HttpResponseMessage response)
    {
        if (response.StatusCode != System.Net.HttpStatusCode.Forbidden)
        {
            return false;
        }

        if (!response.Headers.TryGetValues("X-RateLimit-Remaining", out var values))
        {
            return false;
        }

        return values.Any(v => v.Trim() == "0");
    }

    /// <summary>
    /// Выполняет проверку обновлений для утилиты yt-dlp раз в сутки и обновляет её при необходимости.
    /// </summary>
    public async Task CheckAndUpdateYtDlpAsync(bool force = false)
    {
        // Если утилита yt-dlp не установлена, автообновление не требуется
        if (!IsInstalled("yt-dlp"))
        {
            _logService.Write(
                "dependency.update_check.skipped",
                LogLevel.Debug,
                LogStatus.Skipped,
                "Проверка обновлений yt-dlp пропущена: утилита не установлена",
                source: SourceName,
                properties: LogProps
                    .Create("Key", "yt-dlp")
                    .With("Reason", "NotInstalled"));
            return;
        }

        try
        {
            // Проверяем время последней успешной проверки
            string lastCheckStr = _settingsManager.GetSetting("Updates", "LastYtDlpCheckTime", string.Empty) ?? string.Empty;
            if (!force && DateTime.TryParse(lastCheckStr, out DateTime lastCheckTime))
            {
                if (DateTime.UtcNow - lastCheckTime < TimeSpan.FromDays(1))
                {
                    _logService.Write(
                        "dependency.update_check.throttled",
                        LogLevel.Debug,
                        LogStatus.Skipped,
                        "Проверка обновлений yt-dlp выполнялась менее 24 часов назад, проверка пропущена",
                        source: SourceName,
                        properties: LogProps
                            .Create("Key", "yt-dlp")
                            .With("ElapsedMs", 24.0 * 60.0 * 60.0 * 1000.0));
                    return;
                }
            }

            _logService.Write(
                "dependency.update_check.started",
                LogLevel.Debug,
                LogStatus.Running,
                "Запущена фоновая проверка обновлений yt-dlp",
                source: SourceName,
                properties: LogProps
                    .Create("Key", "yt-dlp")
                    .With("HostLabel", "api.github.com"));

            // Выполняем GET-запрос к GitHub API для получения последнего релиза.
            // Короткий таймаут: при офлайне, таймауте или ограничении частоты запрос тихо пропускается.
            using var ytdlpTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(UpdateCheckHttpTimeoutSeconds));
            using var request = new HttpRequestMessage(HttpMethod.Get, "https://api.github.com/repos/yt-dlp/yt-dlp-nightly-builds/releases/latest");
            // GitHub API требует User-Agent
            request.Headers.UserAgent.Clear();
            request.Headers.UserAgent.ParseAdd("KTools-DependencyManager-WinUI3");

            using var response = await TrySendUpdateCheckAsync(request, ytdlpTimeout.Token, "yt-dlp");
            if (response == null)
            {
                // Тихий пропуск: метка времени не обновляется, повтор будет при следующем запуске.
                return;
            }

            if (!response.IsSuccessStatusCode)
            {
                _logService.Write(
                    "dependency.update_check.http_failed",
                    LogLevel.Warning,
                    LogStatus.Failed,
                    "Данные о релизе yt-dlp не получены",
                    source: SourceName,
                    properties: LogProps
                        .Create("Key", "yt-dlp")
                        .With("StatusCode", ((int)response.StatusCode).ToString(System.Globalization.CultureInfo.InvariantCulture))
                        .With("HostLabel", "api.github.com")
                        .With("ErrorCode", "UPDATE_CHECK_HTTP_FAILED"));
                return;
            }

            string json = await response.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("tag_name", out var tagProp))
            {
                _logService.Write(
                    "dependency.update_check.malformed_response",
                    LogLevel.Warning,
                    LogStatus.Failed,
                    "В ответе сервиса релизов yt-dlp отсутствует идентификатор версии",
                    source: SourceName,
                    properties: LogProps
                        .Create("Key", "yt-dlp")
                        .With("ErrorCode", "UPDATE_CHECK_MALFORMED"));
                return;
            }

            string latestTag = tagProp.GetString() ?? string.Empty;
            if (string.IsNullOrEmpty(latestTag))
            {
                _logService.Write(
                    "dependency.update_check.empty_tag",
                    LogLevel.Warning,
                    LogStatus.Failed,
                    "Идентификатор последней версии yt-dlp пуст",
                    source: SourceName,
                    properties: LogProps
                        .Create("Key", "yt-dlp")
                        .With("ErrorCode", "UPDATE_CHECK_EMPTY_TAG"));
                return;
            }

            // Запоминаем время текущей проверки
            _settingsManager.SetSetting("Updates", "LastYtDlpCheckTime", DateTime.UtcNow.ToString("o"));

            string localVersion = _settingsManager.GetSetting("Updates", "YtDlpInstalledVersion", string.Empty) ?? string.Empty;
            _logService.Write(
                "dependency.update_check.completed",
                LogLevel.Debug,
                LogStatus.Succeeded,
                $"Проверка обновлений yt-dlp завершена: доступна {LogRedactor.CompactSafeToken(latestTag)}, установлена {LogRedactor.CompactSafeToken(localVersion)}",
                source: SourceName,
                properties: LogProps
                    .Create("Key", "yt-dlp")
                    .With("Version", LogRedactor.CompactSafeToken(latestTag)));

            if (latestTag.Equals(localVersion, StringComparison.OrdinalIgnoreCase))
            {
                lock (_updatesAvailable) { _updatesAvailable["yt-dlp"] = false; }
                _logService.Write(
                    "dependency.update.up_to_date",
                    LogLevel.Debug,
                    LogStatus.Skipped,
                    "Установлена актуальная версия yt-dlp, обновление не требуется",
                    source: SourceName,
                    properties: LogProps.Create("Key", "yt-dlp"));
                return;
            }

            // Если версии не совпадают, фиксируем наличие обновления и запускаем установку/обновление
            lock (_updatesAvailable) { _updatesAvailable["yt-dlp"] = true; }
            _logService.Write(
                "dependency.update.install_started",
                LogLevel.Info,
                LogStatus.Running,
                $"Запущено автоматическое обновление yt-dlp до версии {LogRedactor.CompactSafeToken(latestTag)}",
                source: SourceName,
                properties: LogProps
                    .Create("Key", "yt-dlp")
                    .With("Version", LogRedactor.CompactSafeToken(latestTag)));

            // Запускаем асинхронную установку
            await InstallDependencyAsync("yt-dlp");

            // Если установка завершилась успехом, сохраняем новую версию в настройки
            if (IsInstalled("yt-dlp"))
            {
                lock (_updatesAvailable) { _updatesAvailable["yt-dlp"] = false; }
                _settingsManager.SetSetting("Updates", "YtDlpInstalledVersion", latestTag);
                _logService.Write(
                    "dependency.update.completed",
                    LogLevel.Info,
                    LogStatus.Succeeded,
                    $"yt-dlp обновлён до версии {LogRedactor.CompactSafeToken(latestTag)}",
                    source: SourceName,
                    properties: LogProps
                        .Create("Key", "yt-dlp")
                        .With("Version", LogRedactor.CompactSafeToken(latestTag))
                        .With("Verified", true));
            }
        }
        catch (Exception ex)
        {
            _logService.Write(
                "dependency.ytdlp_update_check_failed",
                LogLevel.Error,
                LogStatus.Failed,
                "Исключение при проверке обновлений yt-dlp",
                ex,
                "DependencyManager",
                properties: LogProps
                    .Create("Key", "yt-dlp")
                    .With("HostLabel", "api.github.com")
                    .With("ErrorCode", "YT_DLP_UPDATE_CHECK_FAILED"));
        }
    }

    /// <summary>
    /// Выполняет фоновую проверку обновлений whisper.cpp и обновляет установленные рантаймы при обнаружении новой версии на GitHub.
    /// </summary>
    /// <param name="force">Принудительно запустить проверку без учёта 24-часового интервала.</param>
    public async Task CheckAndUpdateWhisperAsync(bool force = false)
    {
        // Проверяем, установлен ли хотя бы один рантайм Whisper
        bool anyWhisperInstalled = IsInstalled("whisper_cpu") || IsInstalled("whisper_cuda");
        if (!anyWhisperInstalled)
        {
            _logService.Write(
                "dependency.update_check.skipped",
                LogLevel.Debug,
                LogStatus.Skipped,
                "Проверка обновлений Whisper пропущена: ни один рантайм не установлен",
                source: SourceName,
                properties: LogProps
                    .Create("Key", "whisper")
                    .With("Reason", "NotInstalled"));
            return;
        }

        try
        {
            string lastCheckStr = _settingsManager.GetSetting("Updates", "LastWhisperCheckTime", string.Empty) ?? string.Empty;
            if (!force && DateTime.TryParse(lastCheckStr, out DateTime lastCheckTime))
            {
                if (DateTime.UtcNow - lastCheckTime < TimeSpan.FromDays(1))
                {
                    _logService.Write(
                        "dependency.update_check.throttled",
                        LogLevel.Debug,
                        LogStatus.Skipped,
                        "Проверка обновлений Whisper выполнялась менее 24 часов назад, проверка пропущена",
                        source: SourceName,
                        properties: LogProps
                            .Create("Key", "whisper")
                            .With("ElapsedMs", 24.0 * 60.0 * 60.0 * 1000.0));
                    return;
                }
            }

            _logService.Write(
                "dependency.update_check.started",
                LogLevel.Debug,
                LogStatus.Running,
                "Запущена проверка обновлений Whisper",
                source: SourceName,
                properties: LogProps
                    .Create("Key", "whisper")
                    .With("HostLabel", "api.github.com"));

            // Ищем последний релиз в ggml-org/whisper.cpp, содержащий бинарные сборки
            var (latestTag, latestAssets) = await FindLatestWhisperReleaseWithAssetsAsync();
            if (string.IsNullOrEmpty(latestTag))
            {
                _logService.Write(
                    "dependency.update_check.no_assets",
                    LogLevel.Warning,
                    LogStatus.Failed,
                    "Релиз Whisper с доступными бинарными сборками не определён",
                    source: SourceName,
                    properties: LogProps
                        .Create("Key", "whisper")
                        .With("ErrorCode", "UPDATE_CHECK_NO_ASSETS"));
                return;
            }

            _settingsManager.SetSetting("Updates", "LastWhisperCheckTime", DateTime.UtcNow.ToString("o"));
            string localVersion = _settingsManager.GetSetting("Updates", "WhisperInstalledVersion", string.Empty) ?? string.Empty;
            _logService.Write(
                "dependency.update_check.completed",
                LogLevel.Debug,
                LogStatus.Succeeded,
                $"Проверка обновлений Whisper завершена: доступна {LogRedactor.CompactSafeToken(latestTag)}, установлена {LogRedactor.CompactSafeToken(localVersion)}",
                source: SourceName,
                properties: LogProps
                    .Create("Key", "whisper")
                    .With("Version", LogRedactor.CompactSafeToken(latestTag)));

            if (latestTag.Equals(localVersion, StringComparison.OrdinalIgnoreCase))
            {
                lock (_updatesAvailable)
                {
                    _updatesAvailable["whisper_cpu"] = false;
                    _updatesAvailable["whisper_cuda"] = false;
                }
                _logService.Write(
                    "dependency.update.up_to_date",
                    LogLevel.Debug,
                    LogStatus.Skipped,
                    "Установлена актуальная версия Whisper, обновление не требуется",
                    source: SourceName,
                    properties: LogProps.Create("Key", "whisper"));
                return;
            }

            // Обновляем те рантаймы, которые установлены
            string[] whisperKeys = new[] { "whisper_cpu", "whisper_cuda" };
            foreach (var wKey in whisperKeys)
            {
                if (IsInstalled(wKey))
                {
                    // Ишью 84: перед скачиванием освежаем пин хеша из digest свежего релиза,
                    // чтобы сверка проверяла именно новое содержимое, а не старый релиз.
                    RefreshRegistrySha256FromAssets(wKey, latestAssets);
                    lock (_updatesAvailable) { _updatesAvailable[wKey] = true; }
                    _logService.Write(
                        "dependency.update.install_started",
                        LogLevel.Info,
                        LogStatus.Running,
                        $"Запущено обновление рантайма Whisper '{wKey}' до версии {LogRedactor.CompactSafeToken(latestTag)}",
                        source: SourceName,
                        properties: LogProps
                            .Create("Key", LogRedactor.CompactSafeToken(wKey))
                            .With("Version", LogRedactor.CompactSafeToken(latestTag)));
                    await InstallDependencyAsync(wKey);
                    lock (_updatesAvailable) { _updatesAvailable[wKey] = false; }
                }
            }

            _settingsManager.SetSetting("Updates", "WhisperInstalledVersion", latestTag);
            _logService.Write(
                "dependency.update.completed",
                LogLevel.Info,
                LogStatus.Succeeded,
                $"Рантаймы Whisper обновлены до версии {LogRedactor.CompactSafeToken(latestTag)}",
                source: SourceName,
                properties: LogProps
                    .Create("Key", "whisper")
                    .With("Version", LogRedactor.CompactSafeToken(latestTag))
                    .With("Verified", true));
        }
        catch (Exception ex)
        {
            _logService.Write(
                "dependency.whisper_update_check_failed",
                LogLevel.Error,
                LogStatus.Failed,
                "Исключение при проверке обновлений Whisper",
                ex,
                "DependencyManager",
                properties: LogProps
                    .Create("Key", "whisper")
                    .With("HostLabel", "api.github.com")
                    .With("ErrorCode", "WHISPER_UPDATE_CHECK_FAILED"));
        }
    }

    /// <summary>
    /// Динамически находит релиз Whisper на GitHub, в котором прикреплены скомпилированные бинарные архивы.
    /// </summary>
    private async Task<(string Tag, JsonElement? AssetsArray)> FindLatestWhisperReleaseWithAssetsAsync()
    {
        try
        {
            using var whisperTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(UpdateCheckHttpTimeoutSeconds));
            using var request = new HttpRequestMessage(HttpMethod.Get, "https://api.github.com/repos/ggml-org/whisper.cpp/releases?per_page=10");
            request.Headers.UserAgent.Clear();
            request.Headers.UserAgent.ParseAdd("KTools-DependencyManager-WinUI3");

            using var response = await TrySendUpdateCheckAsync(request, whisperTimeout.Token, "whisper");
            if (response == null)
            {
                // Тихий пропуск при офлайне, таймауте или ограничении частоты.
                return (string.Empty, null);
            }

            if (!response.IsSuccessStatusCode)
            {
                _logService.Write(
                    "dependency.update_check.http_failed",
                    LogLevel.Warning,
                    LogStatus.Failed,
                    "Список релизов Whisper не получен",
                    source: SourceName,
                    properties: LogProps
                        .Create("Key", "whisper")
                        .With("StatusCode", ((int)response.StatusCode).ToString(System.Globalization.CultureInfo.InvariantCulture))
                        .With("HostLabel", "api.github.com")
                        .With("ErrorCode", "UPDATE_CHECK_HTTP_FAILED"));
                return (string.Empty, null);
            }

            string json = await response.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                return (string.Empty, null);
            }

            foreach (var releaseEl in doc.RootElement.EnumerateArray())
            {
                if (releaseEl.TryGetProperty("assets", out var assetsProp) &&
                    assetsProp.ValueKind == JsonValueKind.Array &&
                    assetsProp.GetArrayLength() > 0)
                {
                    string tag = releaseEl.TryGetProperty("tag_name", out var tProp) ? (tProp.GetString() ?? string.Empty) : string.Empty;
                    if (!string.IsNullOrEmpty(tag))
                    {
                        // Клонируем элемент ассетов для безопасного возврата из using-блока JsonDocument
                        return (tag, assetsProp.Clone());
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _logService.Write(
                "dependency.update_check.releases_failed",
                LogLevel.Warning,
                LogStatus.Failed,
                "Список релизов Whisper с бинарными сборками получить не удалось",
                ex,
                SourceName,
                properties: LogProps
                    .Create("Key", "whisper")
                    .With("HostLabel", "api.github.com")
                    .With("ErrorCode", "WHISPER_RELEASE_LOOKUP_FAILED"));
        }

        return (string.Empty, null);
    }

    /// <summary>
    /// Освежает пин SHA-256 записи реестра из digest свежего релиза апстрима (ишью 84).
    /// Имя ассета обязано совпадать с <see cref="DependencyInfo.ArchiveName"/>, иначе пин не трогается.
    /// </summary>
    /// <param name="key">Ключ зависимости в реестре.</param>
    /// <param name="assets">Клонированный массив ассетов релиза GitHub (может быть null).</param>
    private void RefreshRegistrySha256FromAssets(string key, JsonElement? assets)
    {
        if (assets is not { ValueKind: JsonValueKind.Array } assetsArray)
        {
            return;
        }

        var dep = _registry.FirstOrDefault(d => d.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
        if (dep == null || string.IsNullOrWhiteSpace(dep.ArchiveName))
        {
            return;
        }

        foreach (var asset in assetsArray.EnumerateArray())
        {
            string name = asset.TryGetProperty("name", out var nameProp)
                ? (nameProp.GetString() ?? string.Empty)
                : string.Empty;
            if (!string.Equals(name, dep.ArchiveName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string digest = asset.TryGetProperty("digest", out var digestProp)
                ? (digestProp.GetString() ?? string.Empty)
                : string.Empty;
            const string prefix = "sha256:";
            if (digest.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                digest = digest[prefix.Length..];
            }

            digest = digest.Trim();
            if (string.IsNullOrWhiteSpace(digest))
            {
                return;
            }

            dep.Sha256 = digest;
            _logService.Write(
                "dependency.hash.repinned",
                LogLevel.Debug,
                LogStatus.Changed,
                $"Пин хеша зависимости '{dep.Key}' освежён из свежего релиза апстрима",
                source: SourceName,
                properties: LogProps
                    .Create("Key", LogRedactor.CompactSafeToken(dep.Key))
                    .With("FileName", LogProps.FileName(dep.ArchiveName))
                    .With("Fingerprint", LogProps.Fingerprint(digest)));
            return;
        }
    }

    /// <summary>
    /// Разрешает прямую ссылку на скачивание архива Whisper из самого свежего подходящего релиза.
    /// Если запрос завершается ошибкой или ассет не найден, возвращает исходный fallbackUrl.
    /// </summary>
    private async Task<string> ResolveWhisperDownloadUrlAsync(string key, string archiveName, string fallbackUrl)
    {
        try
        {
            var (tag, assets) = await FindLatestWhisperReleaseWithAssetsAsync();
            if (assets.HasValue && assets.Value.ValueKind == JsonValueKind.Array)
            {
                foreach (var asset in assets.Value.EnumerateArray())
                {
                    string name = asset.TryGetProperty("name", out var nProp) ? (nProp.GetString() ?? string.Empty) : string.Empty;
                    if (string.Equals(name, archiveName, StringComparison.OrdinalIgnoreCase))
                    {
                        if (asset.TryGetProperty("browser_download_url", out var urlProp))
                        {
                            string resolved = urlProp.GetString() ?? string.Empty;
                            if (!string.IsNullOrEmpty(resolved))
                            {
                                _logService.Write(
                                    "dependency.archive_url.resolved",
                                    LogLevel.Debug,
                                    LogStatus.Succeeded,
                                    $"Адрес загрузки архива зависимости '{LogRedactor.CompactSafeToken(key)}' определён для релиза {LogRedactor.CompactSafeToken(tag)}",
                                    source: SourceName,
                                    properties: LogProps
                                        .Create("Key", LogRedactor.CompactSafeToken(key))
                                        .With("FileName", LogProps.FileName(archiveName))
                                        .With("Version", LogRedactor.CompactSafeToken(tag))
                                        .With("HostLabel", SafeHostLabel(resolved)));
                                return resolved;
                            }
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _logService.Write("dependency.url_resolve_failed", LogLevel.Warning, LogStatus.Skipped, $"Не удалось динамически разрешить адрес загрузки для '{key}', используется значение по умолчанию", ex, "DependencyManager");
        }

        return fallbackUrl;
    }

    private static string SafeHostLabel(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return "unknown";
        }

        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) || string.IsNullOrEmpty(uri.Host))
        {
            return "unknown";
        }

        return LogRedactor.CompactSafeToken(uri.Host);
    }
}
