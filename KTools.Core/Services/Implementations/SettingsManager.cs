// -*- coding: utf-8 -*-
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

using KTools_App.Diagnostics;
using KTools_App.Services.Contracts;

namespace KTools_App.Core;

/// <summary>
/// Менеджер пользовательских настроек приложения KTools.
/// Сохраняет все параметры программы и настроек скриптов в локальный файл JSON.
/// Полностью потокобезопасен, поддерживает горячую синхронизацию и атомарную запись
/// с типизированным результатом операции (см. <see cref="PersistenceResult"/>).
/// </summary>
public sealed partial class SettingsManager : ISettingsManager
{
    private const int SaveDebounceMilliseconds = 300;
    private const int MaxSettingsFileBytes = 8 * 1024 * 1024;
    private const string SettingsFileName = "settings.json";
    private const string TempFileSuffix = ".tmp";

    private static readonly UTF8Encoding FileEncoding = new(encoderShouldEmitUTF8Identifier: false);

    private readonly ILogService _logService;
    private readonly IPathManager _pathManager;
    private readonly ReaderWriterLockSlim _lock = new(LockRecursionPolicy.NoRecursion);
    private readonly object _saveTimerLock = new();

    /// <summary>
    /// Путь к файлу настроек вычисляется при каждом обращении из актуального
    /// каталога IPathManager (ишью 142): смена базового каталога после создания
    /// менеджера (миграция, откат) не оставляет запись в устаревшем месте.
    /// </summary>
    private string SettingsFilePath => Path.Combine(_pathManager.GetSettingsDirectory(), SettingsFileName);

    // Единая политика регистра ключей: OrdinalIgnoreCase во всём кэше, в схеме
    // (SettingsSchemaComparer) и в очереди отложенных изменений, чтобы «CRF» и «crf»
    // были одним слотом, а не дублями (ишью 136): композитный ключ «группа/ключ»
    // в _pendingChanges обязан совпадать с политикой кэша, иначе правки одного
    // параметра в разном регистре дают две отложенные записи вместо одной.
    private readonly Dictionary<string, Dictionary<string, object>> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _pendingChanges = new(StringComparer.OrdinalIgnoreCase);

    private bool _pendingBatchReported;
    private long _lastDiskSaveTick;
    private int _disposed;
    private int _degradedLoad;
    private int _resetWriteAuthorized;
    private int _failedBatchRetries;
    private int _initialized;
    private long _cacheVersion;
    private long _persistedVersion;

    /// <summary>
    /// Инициализирует новый экземпляр класса SettingsManager с внедрением зависимостей.
    /// Конструктор выполняет только сторожевые проверки и не имеет побочек
    /// (ишью 142): ни чтения диска, ни разрешения путей, ни перенастройки журнала.
    /// Вся инициализация — в <see cref="InitializeAsync"/>, который вызывается
    /// после миграции данных.
    /// </summary>
    public SettingsManager(ILogService logService, IPathManager pathManager)
    {
        _logService = logService ?? throw new ArgumentNullException(nameof(logService));
        _pathManager = pathManager ?? throw new ArgumentNullException(nameof(pathManager));
        _lastDiskSaveTick = Environment.TickCount64 - SaveDebounceMilliseconds;
    }

    /// <summary>
    /// Явная инициализация после миграции данных (ишью 142): читает settings.json
    /// из актуального каталога, настраивает каталог журнала и сообщает итоги загрузки.
    /// Вызывается один раз после IUserDataMigrator.EnsureMigrated; повторные вызовы
    /// безопасны и ничего не меняют. До вызова кэш пуст и возвращаются значения
    /// по умолчанию.
    /// </summary>
    public Task InitializeAsync()
    {
        if (Interlocked.CompareExchange(ref _initialized, 1, 0) != 0)
        {
            return Task.CompletedTask;
        }

        TryDeleteTempFile();

        // События загрузки буферизуются: ни одна запись в журнал не выполняется
        // до выбора каталога журналирования, иначе часть события ушла бы в каталог
        // по умолчанию вместо каталога, выбранного пользователем.
        PersistenceResult loadResult = LoadSettingsCore(out bool corruptBackupCreated);

        string configuredLogDir = LogDir;
        _logService.InitializeLogFile(configuredLogDir);
        ReportDirectoryConfigured(configuredLogDir);
        ReportCorruptBackup(corruptBackupCreated);
        ReportLoadOutcome(loadResult);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Перезаписывать ли существующие файлы.
    /// </summary>
    public bool OverwriteExisting
    {
        get => GetSetting("General", "OverwriteExisting", false);
        set => SetSetting("General", "OverwriteExisting", value);
    }

    /// <summary>
    /// Имя подпапки для результатов по умолчанию.
    /// </summary>
    public string DefaultOutputSubfolder
    {
        get => GetSetting("General", "DefaultOutputSubfolder", "KTools_Result");
        set => SetSetting("General", "DefaultOutputSubfolder", value);
    }

    /// <summary>
    /// Использовать ли автоматическое создание подпапки.
    /// </summary>
    public bool UseAutoSubfolder
    {
        get => GetSetting("General", "UseAutoSubfolder", false);
        set => SetSetting("General", "UseAutoSubfolder", value);
    }

    /// <summary>
    /// Тема оформления интерфейса.
    /// </summary>
    public string Theme
    {
        get => GetSetting("General", "Theme", "Dark");
        set => SetSetting("General", "Theme", value);
    }

    /// <summary>
    /// Тип фона окон приложения (Mica, Acrylic или Обычный без эффектов).
    /// Неизвестные значения из старых конфигураций нормализуются к Mica.
    /// </summary>
    public string BackdropType
    {
        get => NormalizeBackdropType(GetSetting("General", "BackdropType", "Mica"));
        set => SetSetting("General", "BackdropType", NormalizeBackdropType(value));
    }

    /// <summary>
    /// Нормализует строковое значение типа фона к допустимому набору.
    /// Каноническое имя обычного фона без эффектов — None, также принимается
    /// псевдоним Solid. Неизвестные и пустые значения отображаются на Mica.
    /// </summary>
    private static string NormalizeBackdropType(string? value)
    {
        if (string.Equals(value, "Acrylic", StringComparison.OrdinalIgnoreCase))
        {
            return "Acrylic";
        }

        if (string.Equals(value, "None", StringComparison.OrdinalIgnoreCase)
            || string.Equals(value, "Solid", StringComparison.OrdinalIgnoreCase))
        {
            return "None";
        }

        return "Mica";
    }

    /// <summary>
    /// Максимальное количество параллельных задач обработки.
    /// </summary>
    public int MaxParallelTasks
    {
        get => GetSetting("General", "MaxParallelTasks", Math.Max(1, Environment.ProcessorCount / 2));
        set => SetSetting("General", "MaxParallelTasks", value);
    }

    /// <summary>
    /// Разрешить ли параллельное выполнение задач обработки.
    /// </summary>
    public bool EnableParallel
    {
        get => GetSetting("General", "EnableParallel", true);
        set => SetSetting("General", "EnableParallel", value);
    }

    /// <summary>
    /// Максимальное количество одновременных потоков разборки контейнера.
    /// </summary>
    public int MaxParallelDemuxTasks
    {
        get => GetSetting("General", "MaxParallelDemuxTasks", Math.Max(1, Environment.ProcessorCount / 2));
        set => SetSetting("General", "MaxParallelDemuxTasks", value);
    }

    /// <summary>
    /// Разрешить ли параллельную разборку контейнеров очереди.
    /// По умолчанию выключена: параллельный demux — опция для быстрых дисков.
    /// </summary>
    public bool EnableParallelDemux
    {
        get => GetSetting("General", "EnableParallelDemux", false);
        set => SetSetting("General", "EnableParallelDemux", value);
    }

    /// <summary>
    /// Очищать ли очередь перед добавлением новых файлов.
    /// </summary>
    public bool ClearListOnAdd
    {
        get => GetSetting("General", "ClearListOnAdd", false);
        set => SetSetting("General", "ClearListOnAdd", value);
    }

    /// <summary>
    /// Запоминать ли выходной путь между перезапусками приложения.
    /// По умолчанию включено: глобальный путь пишется в настройки и восстанавливается.
    /// </summary>
    public bool RememberOutputPaths
    {
        get => GetSetting("General", "RememberOutputPaths", true);
        set => SetSetting("General", "RememberOutputPaths", value);
    }

    /// <summary>
    /// Показывать ли в очереди пилюлю частоты кадров.
    /// </summary>
    public bool ShowFrameRateBadge
    {
        get => GetSetting("General", "ShowFrameRateBadge", false);
        set => SetSetting("General", "ShowFrameRateBadge", value);
    }

    /// <summary>
    /// Показывать ли в очереди пилюлю типа развёртки (CFR/VFR).
    /// </summary>
    public bool ShowFrameModeBadge
    {
        get => GetSetting("General", "ShowFrameModeBadge", false);
        set => SetSetting("General", "ShowFrameModeBadge", value);
    }

    /// <summary>
    /// Режим отображения FPS и CFR/VFR в строке очереди:
    /// 0 — скрыто, 1 — пилюли, 2 — текстовой строкой.
    /// </summary>
    public int QueueBadgeMode
    {
        get => GetSetting("General", "QueueBadgeMode", 0);
        set => SetSetting("General", "QueueBadgeMode", value);
    }

    /// <summary>
    /// Отображать ли монитор логов (вкладку).
    /// </summary>
    public bool ShowLogsTab
    {
        get => GetSetting("Logging", "ShowLogsTab", false);
        set => SetSetting("Logging", "ShowLogsTab", value);
    }

    /// <summary>
    /// Пользовательский путь к директории хранения логов.
    /// Установка значения только меняет настройку: уже запущенная сессия
    /// журналирования не переинициализируется.
    /// </summary>
    public string LogDir
    {
        get => GetSetting("Logging", "LogDir", string.Empty);
        set => SetLogDirectory(value);
    }

    /// <summary>
    /// Автоматически проверять обновления при старте.
    /// </summary>
    public bool AutoCheckUpdates
    {
        get => GetSetting("Updates", "AutoCheckUpdates", true);
        set => SetSetting("Updates", "AutoCheckUpdates", value);
    }

    /// <summary>
    /// Версия, для которой уже показывалось окно «Что нового».
    /// </summary>
    public string LastSeenWhatsNewVersion
    {
        get => GetSetting("Updates", "LastSeenWhatsNewVersion", string.Empty);
        set => SetSetting("Updates", "LastSeenWhatsNewVersion", value);
    }

    /// <summary>
    /// Показывать ли окно «Что нового» после обновления.
    /// </summary>
    public bool ShowWhatsNewAfterUpdate
    {
        get => GetSetting("Updates", "ShowWhatsNewAfterUpdate", true);
        set => SetSetting("Updates", "ShowWhatsNewAfterUpdate", value);
    }

    /// <summary>
    /// Определяет, является ли текущая сборка пре-релизом (Preview/Alpha/Beta/RC).
    /// </summary>
    public static bool IsPreviewBuild
    {
        get
        {
            var infoVer = typeof(SettingsManager).Assembly
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? string.Empty;

            return infoVer.Contains("-preview", StringComparison.OrdinalIgnoreCase) ||
                   infoVer.Contains("-alpha", StringComparison.OrdinalIgnoreCase) ||
                   infoVer.Contains("-beta", StringComparison.OrdinalIgnoreCase) ||
                   infoVer.Contains("-rc", StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>
    /// Включать ли бета-версии при поиске обновлений.
    /// </summary>
    public bool IncludePreReleases
    {
        get => GetSetting("Updates", "IncludePreReleases", IsPreviewBuild);
        set => SetSetting("Updates", "IncludePreReleases", value);
    }

    /// <summary>
    /// Имитировать ли старую версию при проверке обновлений.
    /// </summary>
    public bool DebugSimulateOldVersion
    {
        get => GetSetting("Debug", "DebugSimulateOldVersion", false);
        set => SetSetting("Debug", "DebugSimulateOldVersion", value);
    }

    /// <summary>
    /// Отключать ли действие кнопок обновления и скачивания (имитация пустышек).
    /// </summary>
    public bool DebugDisableUpdateAction
    {
        get => GetSetting("Debug", "DebugDisableUpdateAction", false);
        set => SetSetting("Debug", "DebugDisableUpdateAction", value);
    }

    /// <summary>
    /// Флаг включения переименования выходных файлов по регулярным выражениям (Regex).
    /// </summary>
    public bool RenameEnableRegex
    {
        get => GetSetting("General", "RenameEnableRegex", false);
        set => SetSetting("General", "RenameEnableRegex", value);
    }

    /// <summary>
    /// Шаблон поиска (регулярное выражение) для переименования выходных файлов.
    /// </summary>
    public string RenameRegexSearch
    {
        get => GetSetting("General", "RenameRegexSearch", string.Empty);
        set => SetSetting("General", "RenameRegexSearch", value);
    }

    /// <summary>
    /// Строка замены для переименования выходных файлов.
    /// </summary>
    public string RenameRegexReplace
    {
        get => GetSetting("General", "RenameRegexReplace", string.Empty);
        set => SetSetting("General", "RenameRegexReplace", value);
    }

    /// <summary>
    /// Пользовательские шаблоны для поиска.
    /// </summary>
    public List<TemplateItem> SearchTemplates
    {
        get => GetSetting("General", "SearchTemplates", SettingsDefaults.GetDefaultSearchTemplates());
        set => SetSetting("General", "SearchTemplates", value);
    }

    /// <summary>
    /// Пользовательские шаблоны для замены.
    /// </summary>
    public List<TemplateItem> ReplaceTemplates
    {
        get => GetSetting("General", "ReplaceTemplates", SettingsDefaults.GetDefaultReplaceTemplates());
        set => SetSetting("General", "ReplaceTemplates", value);
    }

    /// <summary>
    /// Использовать ли регулярные выражения при глобальном переименовании.
    /// </summary>
    public bool RenameUseRegex
    {
        get => GetSetting("General", "RenameUseRegex", true);
        set => SetSetting("General", "RenameUseRegex", value);
    }

    /// <summary>
    /// Учитывать ли регистр при глобальном переименовании.
    /// </summary>
    public bool RenameCaseSensitive
    {
        get => GetSetting("General", "RenameCaseSensitive", false);
        set => SetSetting("General", "RenameCaseSensitive", value);
    }

    /// <summary>
    /// Загрузить настройки из JSON-файла на диске в кэш.
    /// Ошибка чтения или разбора не скрывается: возвращается типизированная
    /// ошибка с признаком деградации, повреждённый файл предварительно
    /// сохраняется в резервную копию, а кэш переводится в состояние по умолчанию.
    /// </summary>
    /// <returns>Результат загрузки настроек.</returns>
    public PersistenceResult LoadSettings()
    {
        CancelPendingSave();
        int discarded = DiscardPendingChanges();
        PersistenceResult result = LoadSettingsCore(out bool corruptBackupCreated);
        if (result.IsSuccess)
        {
            ReportPendingDiscarded(discarded);
        }

        ReportCorruptBackup(corruptBackupCreated);
        ReportLoadOutcome(result);
        return result;
    }

    /// <summary>
    /// Сохранить текущее состояние настроек на диск атомарно.
    /// </summary>
    /// <returns>Результат операции сохранения.</returns>
    public PersistenceResult SaveSettings()
    {
        if (IsDisposed)
        {
            return PersistenceResult.Cancelled(
                PersistenceSummaries.Disposed,
                PersistenceErrorCodes.Disposed);
        }

        CancelPendingSave();
        return PersistNow();
    }

    /// <summary>
    /// Изменить пользовательский путь к директории хранения логов.
    /// Меняется только настройка: активная сессия журналирования не переинициализируется,
    /// поэтому новый каталог используется со следующего запуска приложения.
    /// </summary>
    /// <param name="logDirectory">Новый путь или пустая строка для пути по умолчанию.</param>
    /// <returns>Результат операции сохранения настройки.</returns>
    public PersistenceResult SetLogDirectory(string? logDirectory)
    {
        return SetSetting("Logging", "LogDir", logDirectory ?? string.Empty);
    }

    /// <summary>
    /// Получить значение настройки.
    /// Возвращается глубокая копия: изменение полученной коллекции или объекта
    /// не влияет на кэш, файл настроек и систему обнаружения изменений.
    /// </summary>
    public T GetSetting<T>(string group, string key, T defaultValue)
    {
        _lock.EnterReadLock();
        try
        {
            if (_cache.TryGetValue(group, out var groupDict))
            {
                if (groupDict.TryGetValue(key, out var val))
                {
                    try
                    {
                        if (val is JsonElement jsonElem)
                        {
                            // Конвертация типов JsonElement в нативные типы C#
                            if (typeof(T) == typeof(bool))
                            {
                                // Строковые значения ("false"/"true") разбираются через канонический
                                // хелпер: прямой GetBoolean бросает исключение на строках и молча
                                // возвращает дефолт, инвертируя смысл настройки.
                                bool fallback = (bool)(object)defaultValue!;
                                return (T)(object)SettingValue.AsBool(jsonElem, fallback);
                            }
                            if (typeof(T) == typeof(int))
                            {
                                // Строковые числа ("23") разбираются через канонический хелпер:
                                // прямой GetInt32 бросает исключение на строках и молча
                                // возвращает дефолт вместо сохранённого значения.
                                int fallback = (int)(object)defaultValue!;
                                return (T)(object)SettingValue.AsInt(jsonElem, fallback);
                            }
                            if (typeof(T) == typeof(string))
                            {
                                // Если элемент является строкой, возвращаем её значение.
                                if (jsonElem.ValueKind == JsonValueKind.String)
                                {
                                    return (T)(object)jsonElem.GetString()!;
                                }
                                // Если элемент является логическим значением, возвращаем строковое представление ("True"/"False").
                                if (jsonElem.ValueKind == JsonValueKind.True || jsonElem.ValueKind == JsonValueKind.False)
                                {
                                    return (T)(object)jsonElem.GetBoolean().ToString();
                                }
                                // Если элемент является числом, возвращаем его сырое текстовое представление.
                                if (jsonElem.ValueKind == JsonValueKind.Number)
                                {
                                    return (T)(object)jsonElem.GetRawText();
                                }
                                // Для всех прочих типов используем стандартный ToString().
                                return (T)(object)jsonElem.ToString();
                            }

                            // fallback-десериализация для сложных типов
                            var deserialized = jsonElem.Deserialize<T>(SettingsValueSnapshot.CloneOptions);
                            if (deserialized != null)
                            {
                                object? copied = SettingsValueSnapshot.Clone(deserialized);
                                return (T)copied!;
                            }
                        }
                        else if (val is T typedVal)
                        {
                            return (T)SettingsValueSnapshot.Clone(typedVal)!;
                        }
                        else
                        {
                            object? converted = SettingsValueSnapshot.Clone(
                                Convert.ChangeType(val, typeof(T)));
                            return (T)converted!;
                        }
                    }
                    catch (Exception)
                    {
                        // При ошибке приведения возвращаем дефолт
                    }
                }
            }
            return defaultValue;
        }
        finally
        {
            _lock.ExitReadLock();
        }
    }

    /// <summary>
    /// Записать значение настройки в кэш и запустить (или запланировать) сохранение на диск.
    /// В кэш попадает глубокая копия значения, поэтому последующие изменения
    /// исходного объекта вызывающей стороны не обходят систему обнаружения изменений.
    /// Сырое значение никогда не попадает в журнал: используется только безопасный хэш.
    /// </summary>
    /// <typeparam name="T">Тип значения настройки.</typeparam>
    /// <param name="group">Группа настройки.</param>
    /// <param name="key">Ключ настройки.</param>
    /// <param name="value">Новое значение.</param>
    /// <returns>Результат операции: Succeeded, Pending или Failed.</returns>
    public PersistenceResult SetSetting<T>(string group, string key, T value)
    {
        if (string.IsNullOrEmpty(group) || string.IsNullOrEmpty(key))
        {
            return PersistenceResult.Failed(
                PersistenceErrorCodes.InvalidArgument,
                PersistenceSummaries.NotApplied,
                null);
        }

        if (IsDisposed)
        {
            return PersistenceResult.Cancelled(
                PersistenceSummaries.Disposed,
                PersistenceErrorCodes.Disposed);
        }

        CacheApplyOutcome outcome = ApplyToCache(group, key, value);
        if (outcome == CacheApplyOutcome.Rejected)
        {
            return PersistenceResult.Failed(
                PersistenceErrorCodes.NoResult,
                PersistenceSummaries.NotApplied,
                null);
        }

        if (outcome == CacheApplyOutcome.Unchanged)
        {
            return PersistenceResult.Unchanged(group, key);
        }

        RecordPendingChange(group, key, value);

        string compositeKey = group + "/" + key;
        if (Environment.TickCount64 - Interlocked.Read(ref _lastDiskSaveTick) >= SaveDebounceMilliseconds)
        {
            CancelPendingSave();
            return PersistNow();
        }

        if (!ScheduleDeferredSave())
        {
            // Таймер не взведён: обещанная отложенная запись не произойдёт,
            // поэтому Pending был бы ложью — фиксируем честную отмену.
            return PersistenceResult.Cancelled(
                PersistenceSummaries.Disposed,
                PersistenceErrorCodes.Disposed,
                new[] { compositeKey });
        }

        return PersistenceResult.Pending(new[] { compositeKey });
    }

    /// <summary>
    /// Получить все сохраненные настройки определенной группы.
    /// Значения возвращаются глубокими копиями и не позволяют изменять кэш извне.
    /// </summary>
    public Dictionary<string, object> GetAllSettingsInGroup(string group)
    {
        _lock.EnterReadLock();
        try
        {
            var result = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            if (_cache.TryGetValue(group, out var groupDict))
            {
                foreach (var kvp in groupDict)
                {
                    object? cloned = SettingsValueSnapshot.Clone(kvp.Value);
                    if (cloned != null)
                    {
                        result[kvp.Key] = cloned;
                    }
                }
            }
            return result;
        }
        finally
        {
            _lock.ExitReadLock();
        }
    }

    /// <summary>
    /// Инициализировать настройки по умолчанию на основе схемы скриптов.
    /// Схемы поступают через поставщика поверх реестра скриптов, поэтому уровень
    /// настроек не зависит от конкретных скриптов. Успех возвращается только после
    /// подтверждённой записи на диск.
    /// Если предыдущая загрузка была деградированной, значения по умолчанию применяются
    /// только в памяти и никогда не записываются поверх повреждённого файла:
    /// для этого существует явный <see cref="ResetToDefaults"/>.
    /// Секции, не связанные с зарегистрированными скриптами, не удаляются,
    /// а фиксируются в журнале событием mismatch.
    /// </summary>
    /// <param name="defaultsProvider">Поставщик значений по умолчанию зарегистрированных скриптов.</param>
    /// <returns>Результат операции сохранения.</returns>
    public PersistenceResult InitializeDefaults(ISettingsDefaultsProvider defaultsProvider)
    {
        ArgumentNullException.ThrowIfNull(defaultsProvider);

        if (IsDisposed)
        {
            return PersistenceResult.Cancelled(
                PersistenceSummaries.Disposed,
                PersistenceErrorCodes.Disposed);
        }

        List<string> removedKeys;
        List<string> unknownGroups;
        int appliedCount = ApplyDefaultsNoLock(defaultsProvider, out removedKeys, out unknownGroups);
        ReportNormalized(removedKeys);
        ReportProviderMismatch(unknownGroups);

        if (IsDegradedLoad)
        {
            return ReportDefaultsDeferred(appliedCount + removedKeys.Count, removedKeys);
        }

        if (appliedCount == 0 && removedKeys.Count == 0)
        {
            if (IsCacheDirty)
            {
                // Кэш содержит несохранённые или отложенные изменения: состояние диска
                // не совпадает с кэшем, поэтому persisted=true был бы ложью.
                return PersistenceResult.Pending(SnapshotPendingKeys());
            }

            return PersistenceResult.Succeeded(
                Array.Empty<string>(),
                PersistenceSource.Disk,
                persisted: true);
        }

        CancelPendingSave();
        PersistenceResult saveResult = PersistNow();
        if (!saveResult.IsSuccess || !saveResult.Persisted)
        {
            return saveResult;
        }

        var properties = new Dictionary<string, object?>(4, StringComparer.Ordinal)
        {
            ["Count"] = appliedCount + removedKeys.Count,
            ["Changed"] = true,
            ["Persisted"] = true,
            ["Status"] = saveResult.Status.ToString()
        };

        _logService.Write(
            SettingsEventIds.DefaultsPersisted,
            LogLevel.Info,
            LogStatus.Changed,
            "Настройки по умолчанию записаны на диск",
            null,
            SettingsEventIds.Source,
            null,
            properties);

        return saveResult;
    }

    /// <summary>
    /// Явный сброс настроек по значениям по умолчанию.
    /// Только этот сценарий разрешает запись поверх деградированной (повреждённой) загрузки,
    /// потому что он инициирован пользователем.
    /// </summary>
    /// <param name="defaultsProvider">Поставщик значений по умолчанию зарегистрированных скриптов.</param>
    /// <param name="applicationDefaults">
    /// Явные значения в формате «группа/ключ» — «значение».
    /// Ключи без разделителя игнорируются.
    /// </param>
    /// <returns>Результат операции сохранения.</returns>
    public PersistenceResult ResetToDefaults(
        ISettingsDefaultsProvider defaultsProvider,
        IReadOnlyList<KeyValuePair<string, object?>>? applicationDefaults)
    {
        ArgumentNullException.ThrowIfNull(defaultsProvider);

        if (IsDisposed)
        {
            return PersistenceResult.Cancelled(
                PersistenceSummaries.Disposed,
                PersistenceErrorCodes.Disposed);
        }

        // Разрешение на запись поверх деградированного файла действует только внутри
        // этого метода и снимается в finally: флаг очищается исключительно после
        // подтверждённой записи, поэтому неудачный сброс не снимает защиту.
        Interlocked.Exchange(ref _resetWriteAuthorized, 1);
        try
        {
            List<string> appliedKeys = new();
            if (applicationDefaults != null)
            {
                foreach (KeyValuePair<string, object?> entry in applicationDefaults)
                {
                    SplitCompositeKey(entry.Key, out string group, out string key);
                    if (string.IsNullOrEmpty(group) || string.IsNullOrEmpty(key))
                    {
                        continue;
                    }

                    if (ApplyToCache(group, key, entry.Value) == CacheApplyOutcome.Changed)
                    {
                        appliedKeys.Add(group + "/" + key);
                    }
                }
            }

            List<string> removedKeys;
            List<string> unknownGroups;
            ApplyDefaultsNoLock(defaultsProvider, out removedKeys, out unknownGroups);
            ReportNormalized(removedKeys);
            ReportProviderMismatch(unknownGroups);
            appliedKeys.AddRange(removedKeys);

            CancelPendingSave();
            PersistenceResult saveResult = PersistNow();
            if (!saveResult.IsSuccess || !saveResult.Persisted)
            {
                Interlocked.Exchange(ref _degradedLoad, 1);
                return saveResult;
            }

            Interlocked.Exchange(ref _degradedLoad, 0);
            Interlocked.Exchange(ref _failedBatchRetries, 0);

            var properties = new Dictionary<string, object?>(4, StringComparer.Ordinal)
            {
                ["Count"] = appliedKeys.Count,
                ["Changed"] = appliedKeys.Count > 0,
                ["Persisted"] = true,
                ["Status"] = saveResult.Status.ToString()
            };

            _logService.Write(
                SettingsEventIds.DefaultsPersisted,
                LogLevel.Info,
                LogStatus.Changed,
                "Настройки сброшены к значениям по умолчанию и записаны на диск",
                null,
                SettingsEventIds.Source,
                null,
                properties);

            return saveResult;
        }
        finally
        {
            Interlocked.Exchange(ref _resetWriteAuthorized, 0);
        }
    }

    /// <summary>
    /// Нормализовать имя скрипта для использования в качестве имени секции (группы) JSON.
    /// Имена со структурными разделителями («A/B», «A\B») и без них («A_B») дают разные секции:
    /// при наличии «/» или «\» добавляется детерминированный суффикс стабильного
    /// хэша исходного имени, иначе значения скриптов затирали бы друг друга.
    /// Имена без этих символов сохраняют прежнее отображение для совместимости
    /// существующих файлов settings.json.
    /// </summary>
    public string GetSafeGroupName(string scriptName)
    {
        ArgumentException.ThrowIfNullOrEmpty(scriptName);

        // Нормализация имени группы: пробел, неразрывный пробел (U+00A0), стрелка
        // и невидимые форматтеры (U+200B–U+200D, U+FEFF) сводятся к подчёркиванию,
        // чтобы в ключах JSON не оставалось неразличимых глазом символов (ишью 135).
        string baseName = "Script_" + scriptName
            .Replace("/", "_")
            .Replace("\\", "_")
            .Replace(" ", "_")
            .Replace("→", "_")
            .Replace("\u00A0", "_")
            .Replace("\u200B", "_")
            .Replace("\u200C", "_")
            .Replace("\u200D", "_")
            .Replace("\uFEFF", "_");

        // Разрешение коллизии: суффикс детерминирован (SHA-256 исходного имени),
        // поэтому одинаков во всех запусках и на всех машинах.
        // Суффикс ставится только для структурных разделителей «/» и «\» (ишью 135):
        // «/» — разделитель композитного ключа очереди изменений («группа/ключ»,
        // см. SplitCompositeKey), «\» — разделитель путей Windows. Без суффикса
        // секции «A/B» и «A_B» затирали бы друг друга и ломали маршрутизацию.
        // Пробел, неразрывный пробел, «→» и невидимые символы НЕ получают суффикс
        // осознанно: все зарегистрированные скрипты содержат пробелы, и их секции
        // («Script_Кодирование_аудио») уже хранятся в settings.json пользователей —
        // суффикс для отображаемых символов осиротил бы существующие секции
        // и молча сбросил бы настройки. Коллизия отображаемых символов требует двух
        // зарегистрированных скриптов, чьи имена различаются только пробелом
        // и подчёркиванием, такой пары в ScriptMetadata нет (покрыто тестом
        // GetSafeGroupNameCollisionIssue135Tests), а неизвестные секции
        // дополнительно фиксируются событием settings.defaults.mismatch.
        if (scriptName.Contains('/') || scriptName.Contains('\\'))
        {
            baseName += "_" + GetStableNameHash(scriptName);
        }

        return baseName;
    }

    /// <summary>
    /// Вычислить короткий стабильный хэш имени (8 hex-символов SHA-256 в UTF-8).
    /// В отличие от string.GetHashCode не зависит от запуска процесса.
    /// </summary>
    private static string GetStableNameHash(string value)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(hash, 0, 4).ToLowerInvariant();
    }

    /// <summary>
    /// Отменить отложенное сохранение, дождаться завершения текущей записи,
    /// удалить временный файл и освободить блокировки.
    /// </summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        CancelPendingSave();
        WaitForPersistQuiescence();
        TryDeleteTempFile();

        lock (_saveTimerLock)
        {
            _pendingChanges.Clear();
            _pendingBatchReported = false;
        }

        ReleaseCacheLock();
    }

    private bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    private bool IsDegradedLoad => Volatile.Read(ref _degradedLoad) != 0;

    private bool IsResetWriteAuthorized => Volatile.Read(ref _resetWriteAuthorized) != 0;

    private bool IsCacheDirty =>
        Interlocked.Read(ref _cacheVersion) != Interlocked.Read(ref _persistedVersion);

    private CacheApplyOutcome ApplyToCache<T>(string group, string key, T value)
    {
        _lock.EnterWriteLock();
        try
        {
            if (!_cache.TryGetValue(group, out var groupDict))
            {
                if (value is null)
                {
                    return CacheApplyOutcome.Rejected;
                }

                // Единая политика регистра: слот группы регистронезависимый, как схема.
                groupDict = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
                _cache[group] = groupDict;
            }

            if (groupDict.TryGetValue(key, out var existingValue))
            {
                if (SettingsValueSnapshot.AreEqual(existingValue, value))
                {
                    return CacheApplyOutcome.Unchanged;
                }

                if (value is null)
                {
                    groupDict.Remove(key);
                    MarkCacheDirty();
                    return CacheApplyOutcome.Changed;
                }

                groupDict[key] = SettingsValueSnapshot.Clone(value)!;
                MarkCacheDirty();
                return CacheApplyOutcome.Changed;
            }

            if (value is null)
            {
                return CacheApplyOutcome.Rejected;
            }

            groupDict[key] = SettingsValueSnapshot.Clone(value)!;
            MarkCacheDirty();
            return CacheApplyOutcome.Changed;
        }
        finally
        {
            _lock.ExitWriteLock();
        }
    }

    private enum CacheApplyOutcome
    {
        Unchanged = 0,
        Changed = 1,
        Rejected = 2
    }
}
