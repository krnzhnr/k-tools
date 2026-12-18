// -*- coding: utf-8 -*-
using System.Collections.Concurrent;
using System.Text.Json;

using KTools_App.Diagnostics;
using KTools_App.Services.Contracts;

namespace KTools_App.Core;

/// <summary>
/// Синглтон-сервис для асинхронного сбора метаданных и зондирования структуры
/// медиафайлов (видео, аудио, дорожек субтитров и вложений).
/// Использует mkvmerge для MKV/MKA и ffprobe для остальных контейнеров.
/// Все комментарии и логирование выполнены исключительно на русском языке.
/// </summary>
public sealed class MediaProbeService : IMediaProbeService
{
    private const string SourceName = nameof(MediaProbeService);
    private readonly ILogService _logService;
    private readonly IMkvmergeRunner _mkvmergeRunner;
    private readonly IFFmpegRunner _ffmpegRunner;
    private readonly ISettingsManager? _settingsManager;

    private readonly object _semaphoreLock = new();
    private System.Threading.SemaphoreSlim? _probeSemaphore;
    private int _currentMaxParallel = -1;
    private readonly ConcurrentDictionary<string, (DateTime LastWriteUtc, long Length, MediaStructure Structure)> _probeCache = new();

    /// <summary>
    /// Активные зонды по файлам: элемент → его per-item источник отмены (ишью #124).
    /// Удаление элемента из очереди отменяет только его зонд через <see cref="CancelProbe"/>,
    /// остальные зонды продолжают работу. Все обращения потокобезопасны.
    /// </summary>
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _activeProbeSources = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Ограничение числа одновременных анализов файлов (следует настройке параллельной обработки).
    /// </summary>
    private const int MaxProbeCacheEntries = 512;

    /// <summary>
    /// Выделенный лимит одновременно живых проб: зондирование ограничивается
    /// единицами процессов, а не общей параллельностью кодирования.
    /// </summary>
    private const int MaxProbeParallelism = 4;

    /// <summary>
    /// Инициализирует новый экземпляр класса MediaProbeService с внедрением зависимостей.
    /// </summary>
    public MediaProbeService(
        ILogService logService,
        IMkvmergeRunner mkvmergeRunner,
        IFFmpegRunner ffmpegRunner,
        ISettingsManager? settingsManager = null)
    {
        _logService = logService ?? throw new ArgumentNullException(nameof(logService));
        _mkvmergeRunner = mkvmergeRunner ?? throw new ArgumentNullException(nameof(mkvmergeRunner));
        _ffmpegRunner = ffmpegRunner ?? throw new ArgumentNullException(nameof(ffmpegRunner));
        _settingsManager = settingsManager;
    }

    /// <summary>
    /// Возвращает ограничитель параллелизма, соответствующий текущим настройкам.
    /// Старый экземпляр намеренно не освобождается: на нём могут ожидать запущенные проверки.
    /// </summary>
    private System.Threading.SemaphoreSlim GetProbeSemaphore()
    {
        int targetParallel = 1;
        if (_settingsManager != null && _settingsManager.EnableParallel)
        {
            targetParallel = Math.Max(1, _settingsManager.MaxParallelTasks);
        }

        // Пробы ограничиваем выделенным лимитом: дроп сотни файлов не должен
        // плодить столько же живых процессов ffprobe/mkvmerge.
        targetParallel = Math.Min(targetParallel, MaxProbeParallelism);

        lock (_semaphoreLock)
        {
            if (_probeSemaphore == null || _currentMaxParallel != targetParallel)
            {
                _probeSemaphore = new System.Threading.SemaphoreSlim(targetParallel, targetParallel);
                _currentMaxParallel = targetParallel;
            }

            return _probeSemaphore;
        }
    }

    /// <summary>
    /// Асинхронно анализирует медиафайл и возвращает его полную структуру.
    /// Автоматически выбирает оптимальную стратегию в зависимости от контейнера.
    /// Отмена через токен возвращает null: новые процессы не запускаются,
    /// уже запущенные получают шанс завершиться на ближайшей контрольной точке.
    /// </summary>
    /// <param name="filePath">Абсолютный путь к файлу.</param>
    /// <param name="cancellationToken">Токен отмены анализа.</param>
    /// <returns>Объект MediaStructure с дорожками и вложениями, или null при сбоях и отмене.</returns>
    public async Task<MediaStructure?> ProbeAsync(string filePath, CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            _logService.Write(
                "media.probe.cancelled",
                LogLevel.Debug,
                LogStatus.Cancelled,
                "Анализ структуры файла отменён до запуска",
                null,
                "MediaProbeService",
                properties: new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["InputName"] = SafeFileName(filePath)
                });
            return null;
        }

        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            _logService.Write(
                "media_probe.input_missing",
                LogLevel.Error,
                LogStatus.Failed,
                "Файл для анализа не найден или путь пуст",
                null,
                "MediaProbeService",
                properties: new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["ErrorCode"] = "input-missing",
                    ["InputName"] = SafeFileName(filePath)
                });
            return null;
        }

        string cacheKey = Path.GetFullPath(filePath);
        try
        {
            var lastWriteUtc = File.GetLastWriteTimeUtc(cacheKey);
            long length = new FileInfo(cacheKey).Length;

            if (_probeCache.TryGetValue(cacheKey, out var cachedEntry) &&
                cachedEntry.LastWriteUtc == lastWriteUtc &&
                cachedEntry.Length == length)
            {
                return cachedEntry.Structure;
            }

            // Если файл исчез, освобождаем кэш, чтобы структуры удаленных файлов не накапливались.
            if (!File.Exists(cacheKey))
            {
                _probeCache.TryRemove(cacheKey, out _);
                return null;
            }

            var fresh = await ProbeInternalAsync(cacheKey, cancellationToken).ConfigureAwait(false);

            // Кэшируем только если файл не изменился во время анализа,
            // иначе результат соответствовал бы устаревшей версии файла.
            if (fresh != null)
            {
                var postWriteUtc = File.GetLastWriteTimeUtc(cacheKey);
                long postLength = new FileInfo(cacheKey).Length;
                if (postWriteUtc == lastWriteUtc && postLength == length)
                {
                    if (_probeCache.Count >= MaxProbeCacheEntries)
                    {
                        foreach (var key in _probeCache.Keys.Take(MaxProbeCacheEntries / 2))
                        {
                            _probeCache.TryRemove(key, out _);
                        }
                    }

                    _probeCache[cacheKey] = (lastWriteUtc, length, fresh);
                }
            }

            return fresh;
        }
        catch (System.IO.IOException ex)
        {
            _logService.Write(
                "media_probe.io_failed",
                LogLevel.Error,
                LogStatus.Failed,
                "Ошибка доступа к файлу при анализе структуры",
                ex,
                "MediaProbeService",
                properties: new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["ErrorCode"] = "io-failed",
                    ["InputName"] = SafeFileName(filePath)
                });
            return null;
        }
    }

    /// <summary>
    /// Отменяет активный зонд указанного файла, не затрагивая остальные (ишью #124).
    /// Вызывается при удалении элемента из очереди: зонд не добегает до конца,
    /// а слот семафора освобождается в finally метода ProbeInternalAsync.
    /// Если активного зонда нет, метод ничего не делает.
    /// </summary>
    /// <param name="filePath">Абсолютный путь к файлу, чей зонд нужно отменить.</param>
    public void CancelProbe(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return;
        }

        string key = NormalizeProbeKey(filePath);
        if (_activeProbeSources.TryRemove(key, out CancellationTokenSource? source))
        {
            try
            {
                source.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Зонд уже завершился и освободил свой источник: отмена не требуется.
            }

            source.Dispose();
        }
    }

    /// <summary>
    /// Нормализует путь файла в ключ реестра активных зондов.
    /// Некорректные пути не роняют отмену: используется обрезанная исходная строка.
    /// </summary>
    private static string NormalizeProbeKey(string filePath)
    {
        try
        {
            return Path.GetFullPath(filePath.Trim());
        }
        catch (Exception)
        {
            return filePath.Trim();
        }
    }

    /// <summary>
    /// Асинхронно анализирует медиафайл и возвращает его полную структуру.
    /// Автоматически выбирает оптимальную стратегию в зависимости от контейнера.
    /// Отмена через токен возвращает null без выброса исключений.
    /// </summary>
    /// <param name="filePath">Абсолютный путь к файлу.</param>
    /// <param name="cancellationToken">Токен отмены анализа.</param>
    /// <returns>Объект MediaStructure с дорожками и вложениями, или null при сбоях и отмене.</returns>
    private async Task<MediaStructure?> ProbeInternalAsync(string filePath, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            LogProbeInputMissing(filePath);
            return null;
        }

        var semaphore = GetProbeSemaphore();

        // Per-item связанный источник (ишью #124): отмена отдельного элемента
        // через CancelProbe гасит его ожидание и зонд, остальные продолжают работу.
        CancellationTokenSource linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        string probeKey = NormalizeProbeKey(filePath);
        _activeProbeSources[probeKey] = linkedCts;
        CancellationToken probeToken = linkedCts.Token;

        try
        {
            return await RunProbeWithSemaphoreAsync(semaphore, filePath, probeToken).ConfigureAwait(false);
        }
        finally
        {
            // Снимаем регистрацию только своего источника: чужой зонд того же файла не трогаем.
            ((System.Collections.Generic.ICollection<System.Collections.Generic.KeyValuePair<string, CancellationTokenSource>>)_activeProbeSources).Remove(new System.Collections.Generic.KeyValuePair<string, CancellationTokenSource>(probeKey, linkedCts));
            linkedCts.Dispose();
        }
    }

    /// <summary>
    /// Ожидает слот ограничителя параллельности и выполняет зонд файла,
    /// освобождая слот при любом исходе.
    /// </summary>
    private async Task<MediaStructure?> RunProbeWithSemaphoreAsync(System.Threading.SemaphoreSlim semaphore, string filePath, CancellationToken probeToken)
    {
        try
        {
            await semaphore.WaitAsync(probeToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return null;
        }

        try
        {
            if (probeToken.IsCancellationRequested)
            {
                return null;
            }

            return await ProbeMediaByContainerAsync(filePath, probeToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex)
        {
            LogUnexpectedProbeFailure(filePath, ex);
            return null;
        }
        finally
        {
            // Слот семафора освобождается при любом исходе, включая отмену (ишью #124).
            semaphore.Release();
        }
    }

    /// <summary>
    /// Выбирает стратегию анализа по расширению контейнера и уточняет длительность
    /// альтернативным зондом и заголовочным выводом FFmpeg, если она не определена.
    /// </summary>
    private async Task<MediaStructure?> ProbeMediaByContainerAsync(string filePath, CancellationToken probeToken)
    {
        string extension = Path.GetExtension(filePath).ToLowerInvariant();
        _logService.Write("media.probe.started", LogLevel.Debug, LogStatus.Running, $"Начат фоновый анализ структуры файла '{LogProps.FileName(filePath)}'", source: SourceName, properties: LogProps.Create("InputName", LogProps.FileName(filePath)));

        // Определяем, является ли файл MKV-контейнером
        bool isMkv = extension == ".mkv" || extension == ".mka";
        MediaStructure? result = isMkv
            ? await ProbeMkvAsync(filePath, probeToken).ConfigureAwait(false)
            : await ProbeGenericAsync(filePath, probeToken).ConfigureAwait(false);

        // Если первичный метод анализа не смог извлечь длительность (например, сырые потоки DTS/AC3 в ffprobe),
        // выполняем перекрестную проверку через mkvmerge --identify (и наоборот), так как mkvmerge считывает длительность сырых потоков
        if (!probeToken.IsCancellationRequested && result != null && result.Duration <= 0)
        {
            await RefineDurationWithAlternateProbeAsync(result, filePath, isMkv, probeToken).ConfigureAwait(false);
        }

        // Дополнительный ультранадежный фоллбэк: если длительность всё ещё не определена (сырые потоки AC3, EAC3, DTS, MP3 VBR без Xing),
        // запускаем быстрый анализ через заголовочный вывод FFmpeg (Duration: HH:MM:SS.ms)
        if (!probeToken.IsCancellationRequested && result != null && result.Duration <= 0)
        {
            await RefineDurationWithFfmpegHeaderAsync(result, filePath, probeToken).ConfigureAwait(false);
        }

        return probeToken.IsCancellationRequested ? null : result;
    }

    /// <summary>
    /// Перекрестно уточняет длительность альтернативным зондом (ffprobe вместо mkvmerge и наоборот).
    /// </summary>
    private async Task RefineDurationWithAlternateProbeAsync(MediaStructure result, string filePath, bool isMkv, CancellationToken probeToken)
    {
        var altResult = isMkv
            ? await ProbeGenericAsync(filePath, probeToken).ConfigureAwait(false)
            : await ProbeMkvAsync(filePath, probeToken).ConfigureAwait(false);

        if (altResult != null && altResult.Duration > 0)
        {
            result.Duration = altResult.Duration;
            _logService.Write("media.duration.alternate_probe", LogLevel.Debug, LogStatus.Succeeded, $"Длительность для '{LogProps.FileName(filePath)}' уточнена альтернативным зондом", source: SourceName, properties: LogProps.Create("InputName", LogProps.FileName(filePath)).With("DurationMs", result.Duration * 1000d).With("Tool", "ffprobe"));
        }
    }

    /// <summary>
    /// Уточняет длительность по заголовочному выводу FFmpeg (Duration: HH:MM:SS.ms).
    /// </summary>
    private async Task RefineDurationWithFfmpegHeaderAsync(MediaStructure result, string filePath, CancellationToken probeToken)
    {
        double ffmpegHeaderDuration = await _ffmpegRunner.ProbeDurationViaFfmpegAsync(filePath, probeToken).ConfigureAwait(false);
        if (ffmpegHeaderDuration > 0)
        {
            result.Duration = ffmpegHeaderDuration;
            _logService.Write("media.duration.header_probe", LogLevel.Debug, LogStatus.Succeeded, $"Длительность для '{LogProps.FileName(filePath)}' определена заголовочным зондом FFmpeg", source: SourceName, properties: LogProps.Create("InputName", LogProps.FileName(filePath)).With("DurationMs", result.Duration * 1000d).With("Tool", "ffmpeg"));
        }
    }

    /// <summary>
    /// Журналирует отсутствие входного файла для зондирования.
    /// </summary>
    private void LogProbeInputMissing(string filePath)
    {
        _logService.Write(
            "media_probe.input_missing",
            LogLevel.Error,
            LogStatus.Failed,
            "Файл для анализа не найден или путь пуст",
            null,
            "MediaProbeService",
            properties: new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["ErrorCode"] = "input-missing",
                ["InputName"] = SafeFileName(filePath)
            });
    }

    /// <summary>
    /// Журналирует непредвиденную ошибку зондирования структуры файла.
    /// </summary>
    private void LogUnexpectedProbeFailure(string filePath, Exception ex)
    {
        _logService.Write(
            "media_probe.unexpected_failure",
            LogLevel.Error,
            LogStatus.Failed,
            "Непредвиденная ошибка при зондировании структуры файла",
            ex,
            "MediaProbeService",
            properties: new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["ErrorCode"] = "probe-failed",
                ["InputName"] = SafeFileName(filePath)
            });
    }

    /// <summary>
    /// Анализирует MKV/MKA-контейнеры через mkvmerge --identify с обогащением пустых заголовков через ffprobe.
    /// Токен проверяется до запуска процесса, после него и перед обогащением (ишью #122):
    /// отменённый зонд не запускает новые процессы и возвращает null.
    /// </summary>
    private async Task<MediaStructure?> ProbeMkvAsync(string filePath, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return null;
        }

        using var jsonDoc = await _mkvmergeRunner.IdentifyAsync(filePath, cancellationToken: cancellationToken);
        if (cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        if (jsonDoc == null)
        {
            LogMkvIdentifyFailed(filePath);
            return null;
        }

        var structure = new MediaStructure { FilePath = filePath };
        var root = jsonDoc.RootElement;

        // 1. Извлекаем длительность контейнера (в наносекундах)
        ParseMkvDuration(structure, root);

        // 2. Парсим дорожки
        ParseMkvTracks(structure, root);

        // 3. Парсим встроенные вложения (attachments)
        ParseMkvAttachments(structure, root);

        // Обогащение частоты кадров MKV через ffprobe: avg/r/nb уточняют фолбэк из default_duration.
        // При отмене пропускаем: лишний процесс ffprobe отменённому зонду не нужен (ишью #122).
        if (!cancellationToken.IsCancellationRequested)
        {
            await EnrichFrameRateFromFfprobeAsync(structure, cancellationToken);
        }

        LogFrameRate(structure, "mkvmerge");

        LogMkvProbeCompleted(structure, filePath);
        return structure;
    }

    /// <summary>
    /// Журналирует сбой mkvmerge --identify.
    /// </summary>
    private void LogMkvIdentifyFailed(string filePath)
    {
        _logService.Write(
            "media_probe.mkv_identify_failed",
            LogLevel.Error,
            LogStatus.Failed,
            "Не удалось выполнить mkvmerge --identify для файла",
            null,
            "MediaProbeService",
            properties: new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["ErrorCode"] = "identify-failed",
                ["InputName"] = SafeFileName(filePath)
            });
    }

    /// <summary>
    /// Журналирует успешное завершение анализа MKV.
    /// </summary>
    private void LogMkvProbeCompleted(MediaStructure structure, string filePath)
    {
        _logService.Write(
            "media_probe.mkv_completed",
            LogLevel.Info,
            LogStatus.Succeeded,
            $"Анализ MKV завершен: '{Path.GetFileName(filePath)}'",
            null,
            "MediaProbeService",
            properties: new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["Count"] = structure.Tracks.Count,
                ["Total"] = structure.Attachments.Count,
                ["InputName"] = Path.GetFileName(filePath)
            });
    }

    /// <summary>
    /// Извлекает длительность MKV из контейнера, а при её отсутствии — из свойств дорожек mkvmerge.
    /// </summary>
    private static void ParseMkvDuration(MediaStructure structure, JsonElement root)
    {
        if (root.TryGetProperty("container", out var containerProp) &&
            containerProp.TryGetProperty("properties", out var containerPropsProp) &&
            containerPropsProp.TryGetProperty("duration", out var durationProp))
        {
            if (durationProp.ValueKind == JsonValueKind.Number)
            {
                if (durationProp.TryGetInt64(out long durationNs))
                {
                    structure.Duration = durationNs / 1_000_000_000.0;
                }
                else if (durationProp.TryGetDouble(out double durationNsDouble))
                {
                    structure.Duration = durationNsDouble / 1_000_000_000.0;
                }
            }
            else if (durationProp.ValueKind == JsonValueKind.String &&
                     double.TryParse(durationProp.GetString(), System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out double durNsStr))
            {
                structure.Duration = durNsStr / 1_000_000_000.0;
            }
        }

        // Если длительность контейнера отсутствует, ищем длительность в свойствах дорожек mkvmerge
        if (structure.Duration <= 0 && root.TryGetProperty("tracks", out var tracksPropMkv) && tracksPropMkv.ValueKind == JsonValueKind.Array)
        {
            foreach (var trProp in tracksPropMkv.EnumerateArray())
            {
                if (trProp.TryGetProperty("properties", out var trProps) &&
                    trProps.TryGetProperty("duration", out var trDurProp))
                {
                    if (trDurProp.ValueKind == JsonValueKind.Number)
                    {
                        if (trDurProp.TryGetInt64(out long dNs))
                        {
                            structure.Duration = dNs / 1_000_000_000.0;
                            break;
                        }
                        else if (trDurProp.TryGetDouble(out double dNsDbl))
                        {
                            structure.Duration = dNsDbl / 1_000_000_000.0;
                            break;
                        }
                    }
                }
            }
        }
    }

    /// <summary>
    /// Разбирает дорожки MKV из ответа mkvmerge --identify.
    /// </summary>
    private static void ParseMkvTracks(MediaStructure structure, JsonElement root)
    {
        if (root.TryGetProperty("tracks", out var tracksProp) && tracksProp.ValueKind == JsonValueKind.Array)
        {
            foreach (var rawTrack in tracksProp.EnumerateArray())
            {
                var track = new MediaTrack();

                if (rawTrack.TryGetProperty("id", out var idProp))
                {
                    track.TrackId = idProp.GetInt32();
                }

                if (rawTrack.TryGetProperty("type", out var typeProp))
                {
                    track.TrackType = typeProp.GetString() ?? string.Empty;
                }

                if (rawTrack.TryGetProperty("codec", out var codecProp))
                {
                    track.Codec = codecProp.GetString() ?? string.Empty;
                }

                if (rawTrack.TryGetProperty("properties", out var props))
                {
                    ApplyMkvTrackProperties(track, props);
                }

                structure.Tracks.Add(track);
            }
        }
    }

    /// <summary>
    /// Заполняет свойства дорожки MKV (язык, заголовок, разрешение, каналы, флаги) и фолбэк FPS.
    /// </summary>
    private static void ApplyMkvTrackProperties(MediaTrack track, JsonElement props)
    {
        // Определяем и нормализуем язык
        string langRaw = "und";
        if (props.TryGetProperty("language_ietf", out var langIetf))
        {
            langRaw = langIetf.GetString() ?? "und";
        }
        else if (props.TryGetProperty("language", out var langIso))
        {
            langRaw = langIso.GetString() ?? "und";
        }
        track.Language = AppConstants.NormalizeLanguage(langRaw);

        // Извлекаем заголовок
        if (props.TryGetProperty("track_name", out var nameProp))
        {
            track.Name = nameProp.GetString() ?? string.Empty;
        }

        // Разрешение видео
        string resolution = string.Empty;
        if (props.TryGetProperty("display_dimensions", out var dispDim))
        {
            resolution = dispDim.GetString() ?? string.Empty;
        }
        else if (props.TryGetProperty("pixel_dimensions", out var pixDim))
        {
            resolution = pixDim.GetString() ?? string.Empty;
        }
        track.Resolution = resolution;

        // Аудиоканалы
        if (props.TryGetProperty("audio_channels", out var chanProp))
        {
            track.Channels = chanProp.GetInt32();
        }

        // Флаги disposition
        if (props.TryGetProperty("default_track", out var defProp))
        {
            track.IsDefault = defProp.GetBoolean();
        }
        if (props.TryGetProperty("forced_track", out var forceProp))
        {
            track.IsForced = forceProp.GetBoolean();
        }
        if (props.TryGetProperty("hearing_impaired_track", out var hearProp))
        {
            track.IsHearingImpaired = hearProp.GetBoolean();
        }
        if (props.TryGetProperty("commentary_track", out var commProp))
        {
            track.IsCommentary = commProp.GetBoolean();
        }
        if (props.TryGetProperty("flag_original", out var origProp))
        {
            track.IsOriginal = origProp.GetBoolean();
        }
        if (props.TryGetProperty("visual_impaired_track", out var visProp))
        {
            track.IsVisualImpaired = visProp.GetBoolean();
        }

        // Фолбэк FPS из default_duration mkvmerge (нс/кадр): FPS = 1e9 / default_duration.
        if (track.TrackType.Equals("video", StringComparison.OrdinalIgnoreCase) && !track.FrameRate.HasValue)
        {
            double? fallbackFps = TryParseDefaultDuration(props);
            if (fallbackFps.HasValue)
            {
                track.FrameRate = fallbackFps.Value;
            }
        }
    }

    /// <summary>
    /// Разбирает встроенные вложения (attachments) MKV из ответа mkvmerge --identify.
    /// </summary>
    private static void ParseMkvAttachments(MediaStructure structure, JsonElement root)
    {
        if (root.TryGetProperty("attachments", out var attachsProp) && attachsProp.ValueKind == JsonValueKind.Array)
        {
            foreach (var rawAttach in attachsProp.EnumerateArray())
            {
                var attach = new MediaAttachment();

                if (rawAttach.TryGetProperty("id", out var idProp))
                {
                    attach.AttachmentId = idProp.GetInt32();
                }

                if (rawAttach.TryGetProperty("file_name", out var nameProp))
                {
                    attach.FileName = nameProp.GetString() ?? string.Empty;
                }

                if (rawAttach.TryGetProperty("content_type", out var typeProp))
                {
                    attach.MimeType = typeProp.GetString() ?? string.Empty;
                }

                if (rawAttach.TryGetProperty("size", out var sizeProp))
                {
                    attach.Size = sizeProp.GetInt64();
                }

                structure.Attachments.Add(attach);
            }
        }
    }

    /// <summary>
    /// Анализирует MP4/M2TS/TS/другие контейнеры через ffprobe.
    /// Токен проверяется до запуска процесса и после него (ишью #122):
    /// отменённый зонд не запускает новые процессы и возвращает null.
    /// </summary>
    private async Task<MediaStructure?> ProbeGenericAsync(string filePath, CancellationToken cancellationToken)
    {
        using var jsonDoc = await GetFfprobeDocumentAsync(filePath, cancellationToken);
        if (jsonDoc == null)
        {
            return null;
        }

        var structure = new MediaStructure { FilePath = filePath };
        var root = jsonDoc.RootElement;

        // 1. Извлекаем длительность из формата
        ParseGenericFormatDuration(structure, root);

        // 2. Если длительность в формате отсутствует, ищем длительность в свойствах или тегах потоков streams
        ParseGenericStreamsDuration(structure, root);

        // 3. Парсим дорожки и вложения
        ParseGenericStreams(structure, root);

        LogFrameRate(structure, "ffprobe");

        LogGenericProbeCompleted(structure, filePath);
        return structure;
    }

    /// <summary>
    /// Запрашивает у ffprobe сведения о файле с учётом отмены и журналирует сбой запуска.
    /// Возвращает null при отмене или сбое; документ освобождает вызывающий код.
    /// </summary>
    private async Task<JsonDocument?> GetFfprobeDocumentAsync(string filePath, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return null;
        }

        var jsonDoc = await _ffmpegRunner.GetVideoInfoAsync(filePath, cancellationToken: cancellationToken);
        if (cancellationToken.IsCancellationRequested)
        {
            jsonDoc?.Dispose();
            return null;
        }
        if (jsonDoc == null)
        {
            LogFfprobeFailed(filePath);
            return null;
        }

        return jsonDoc;
    }

    /// <summary>
    /// Журналирует сбой ffprobe.
    /// </summary>
    private void LogFfprobeFailed(string filePath)
    {
        _logService.Write(
            "media_probe.ffprobe_failed",
            LogLevel.Error,
            LogStatus.Failed,
            "Не удалось выполнить ffprobe для файла",
            null,
            "MediaProbeService",
            properties: new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["ErrorCode"] = "ffprobe-failed",
                ["InputName"] = SafeFileName(filePath)
            });
    }

    /// <summary>
    /// Извлекает длительность из секции format ответа ffprobe.
    /// </summary>
    private static void ParseGenericFormatDuration(MediaStructure structure, JsonElement root)
    {
        if (root.TryGetProperty("format", out var formatProp))
        {
            if (formatProp.TryGetProperty("duration", out var durationProp))
            {
                if (durationProp.ValueKind == JsonValueKind.Number && durationProp.TryGetDouble(out double durVal))
                {
                    structure.Duration = durVal;
                }
                else if (durationProp.ValueKind == JsonValueKind.String)
                {
                    string durStr = durationProp.GetString() ?? "0";
                    if (double.TryParse(durStr, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out double durValStr))
                    {
                        structure.Duration = durValStr;
                    }
                }
            }
        }
    }

    /// <summary>
    /// Ищет длительность в свойствах или тегах потоков streams, если в формате её нет.
    /// </summary>
    private static void ParseGenericStreamsDuration(MediaStructure structure, JsonElement root)
    {
        if (structure.Duration <= 0 && root.TryGetProperty("streams", out var streamsPropDuration) && streamsPropDuration.ValueKind == JsonValueKind.Array)
        {
            foreach (var stProp in streamsPropDuration.EnumerateArray())
            {
                if (stProp.TryGetProperty("duration", out var stDurProp))
                {
                    if (stDurProp.ValueKind == JsonValueKind.Number && stDurProp.TryGetDouble(out double stDur))
                    {
                        if (stDur > 0)
                        {
                            structure.Duration = stDur;
                            break;
                        }
                    }
                    else if (stDurProp.ValueKind == JsonValueKind.String)
                    {
                        string stDurStr = stDurProp.GetString() ?? string.Empty;
                        if (double.TryParse(stDurStr, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out double stDurVal) && stDurVal > 0)
                        {
                            structure.Duration = stDurVal;
                            break;
                        }
                    }
                }

                if (stProp.TryGetProperty("tags", out var tagsProp) && tagsProp.ValueKind == JsonValueKind.Object)
                {
                    foreach (var tag in tagsProp.EnumerateObject())
                    {
                        if (tag.Name.Equals("DURATION", StringComparison.OrdinalIgnoreCase) ||
                            tag.Name.StartsWith("DURATION-", StringComparison.OrdinalIgnoreCase))
                        {
                            string tagVal = tag.Value.GetString() ?? string.Empty;
                            if (TimeSpan.TryParse(tagVal, System.Globalization.CultureInfo.InvariantCulture, out var ts) && ts.TotalSeconds > 0)
                            {
                                structure.Duration = ts.TotalSeconds;
                                break;
                            }
                        }
                    }
                    if (structure.Duration > 0) break;
                }
            }
        }
    }

    /// <summary>
    /// Разбирает потоки ffprobe: вложения и дорожки видео, аудио, субтитров.
    /// </summary>
    private static void ParseGenericStreams(MediaStructure structure, JsonElement root)
    {
        if (root.TryGetProperty("streams", out var streamsProp) && streamsProp.ValueKind == JsonValueKind.Array)
        {
            foreach (var stream in streamsProp.EnumerateArray())
            {
                string codecType = string.Empty;
                if (stream.TryGetProperty("codec_type", out var codecTypeProp))
                {
                    codecType = codecTypeProp.GetString() ?? string.Empty;
                }

                // Вложения в ffprobe идут как отдельный тип потока "attachment"
                if (codecType.Equals("attachment", StringComparison.OrdinalIgnoreCase))
                {
                    ParseGenericAttachment(structure, stream);
                    continue;
                }

                // Преобразуем codec_type ffprobe во внутренний формат ("subtitle" -> "subtitles")
                string trackType = codecType.ToLowerInvariant();
                if (trackType == "subtitle")
                {
                    trackType = "subtitles";
                }

                // Парсим стандартную аудио/видео/субтитр дорожку
                if (trackType == "video" || trackType == "audio" || trackType == "subtitles")
                {
                    ParseGenericTrack(structure, stream, trackType);
                }
            }
        }
    }

    /// <summary>
    /// Разбирает вложение потока ffprobe (тип "attachment").
    /// </summary>
    private static void ParseGenericAttachment(MediaStructure structure, JsonElement stream)
    {
        var attach = new MediaAttachment();
        if (stream.TryGetProperty("index", out var idxProp))
        {
            attach.AttachmentId = idxProp.GetInt32();
        }

        if (stream.TryGetProperty("tags", out var tags))
        {
            if (tags.TryGetProperty("filename", out var fileProp))
            {
                attach.FileName = fileProp.GetString() ?? string.Empty;
            }
            if (tags.TryGetProperty("mimetype", out var mimeProp))
            {
                attach.MimeType = mimeProp.GetString() ?? string.Empty;
            }
        }

        structure.Attachments.Add(attach);
    }

    /// <summary>
    /// Разбирает стандартную дорожку ffprobe (видео, аудио, субтитры) и добавляет её в структуру.
    /// </summary>
    private static void ParseGenericTrack(MediaStructure structure, JsonElement stream, string trackType)
    {
        var track = new MediaTrack { TrackType = trackType };

        if (stream.TryGetProperty("index", out var indexProp))
        {
            track.TrackId = indexProp.GetInt32();
        }

        if (stream.TryGetProperty("codec_name", out var codecProp))
        {
            track.Codec = codecProp.GetString() ?? string.Empty;
        }

        // Разрешение для видео
        if (trackType == "video")
        {
            ApplyGenericVideoResolution(track, stream);
        }

        // Частота кадров видео: FPS = avg_frame_rate, VFR-эвристика по r_frame_rate и nb_frames.
        if (trackType == "video")
        {
            ApplyGenericVideoFrameRate(track, stream, structure);
        }

        // Каналы для аудио
        if (trackType == "audio" && stream.TryGetProperty("channels", out var chanProp))
        {
            track.Channels = chanProp.GetInt32();
        }

        // Парсим тэги (язык и название)
        ApplyGenericTrackTags(track, stream);

        // Парсим disposition
        ApplyGenericTrackDisposition(track, stream);

        structure.Tracks.Add(track);
    }

    /// <summary>
    /// Заполняет разрешение видеодорожки ffprobe по ширине и высоте.
    /// </summary>
    private static void ApplyGenericVideoResolution(MediaTrack track, JsonElement stream)
    {
        int w = 0, h = 0;
        if (stream.TryGetProperty("width", out var wProp)) w = wProp.GetInt32();
        if (stream.TryGetProperty("height", out var hProp)) h = hProp.GetInt32();
        if (w > 0 && h > 0)
        {
            track.Resolution = $"{w}x{h}";
        }
    }

    /// <summary>
    /// Заполняет частоту кадров, число кадров и признак VFR видеодорожки ffprobe.
    /// </summary>
    private static void ApplyGenericVideoFrameRate(MediaTrack track, JsonElement stream, MediaStructure structure)
    {
        double? avgFps = TryParseFrameRate(GetStreamField(stream, "avg_frame_rate"));
        double? rFps = TryParseFrameRate(GetStreamField(stream, "r_frame_rate"));
        long? nbFrames = TryParseFrameCount(stream);
        if (avgFps.HasValue)
        {
            track.FrameRate = avgFps.Value;
            track.FrameCount = nbFrames;
            track.IsVariableFrameRate = ResolveVariableFrameRate(avgFps.Value, rFps, nbFrames, structure.Duration);
        }
    }

    /// <summary>
    /// Парсит тэги потока ffprobe: язык и название дорожки.
    /// </summary>
    private static void ApplyGenericTrackTags(MediaTrack track, JsonElement stream)
    {
        if (stream.TryGetProperty("tags", out var tags))
        {
            string langRaw = "und";
            if (tags.TryGetProperty("language", out var langProp))
            {
                langRaw = langProp.GetString() ?? "und";
            }
            track.Language = AppConstants.NormalizeLanguage(langRaw);

            if (tags.TryGetProperty("title", out var titleProp))
            {
                track.Name = titleProp.GetString() ?? string.Empty;
            }
        }
    }

    /// <summary>
    /// Парсит disposition потока ffprobe (default, forced, hearing_impaired, comment, original).
    /// </summary>
    private static void ApplyGenericTrackDisposition(MediaTrack track, JsonElement stream)
    {
        if (stream.TryGetProperty("disposition", out var disp))
        {
            if (disp.TryGetProperty("default", out var defProp))
            {
                track.IsDefault = defProp.GetInt32() == 1;
            }
            if (disp.TryGetProperty("forced", out var forceProp))
            {
                track.IsForced = forceProp.GetInt32() == 1;
            }
            if (disp.TryGetProperty("hearing_impaired", out var hearProp))
            {
                track.IsHearingImpaired = hearProp.GetInt32() == 1;
            }
            if (disp.TryGetProperty("comment", out var commProp))
            {
                track.IsCommentary = commProp.GetInt32() == 1;
            }
            if (disp.TryGetProperty("original", out var origProp))
            {
                track.IsOriginal = origProp.GetInt32() == 1;
            }
        }
    }

    /// <summary>
    /// Журналирует успешное завершение анализа ffprobe.
    /// </summary>
    private void LogGenericProbeCompleted(MediaStructure structure, string filePath)
    {
        _logService.Write(
            "media_probe.ffprobe_completed",
            LogLevel.Info,
            LogStatus.Succeeded,
            $"Анализ ffprobe завершен: '{Path.GetFileName(filePath)}'",
            null,
            "MediaProbeService",
            properties: new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["Count"] = structure.Tracks.Count,
                ["Total"] = structure.Attachments.Count,
                ["InputName"] = Path.GetFileName(filePath)
            });
    }

    /// <summary>
    /// Обогащает пустые заголовки дорожек MKV данными из ffprobe.
    /// Сопоставление дорожек производится по типу и относительному индексу.
    /// Токен отмены пробрасывается в ffprobe (ишью #122).
    /// </summary>
    public async Task EnrichTrackNamesAsync(MediaStructure structure, CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return;
        }

        try
        {
            using var probeDoc = await _ffmpegRunner.GetVideoInfoAsync(structure.FilePath, cancellationToken: cancellationToken);
            if (probeDoc == null) return;

            var streams = probeDoc.RootElement.GetProperty("streams");
            if (streams.ValueKind != JsonValueKind.Array) return;

            // Группируем дорожки ffprobe по типам
            var probeAudio = new List<string>();
            var probeSubs = new List<string>();
            var probeVideo = new List<string>();

            foreach (var stream in streams.EnumerateArray())
            {
                string codecType = stream.GetProperty("codec_type").GetString()?.ToLowerInvariant() ?? string.Empty;
                string title = string.Empty;

                if (stream.TryGetProperty("tags", out var tags) && tags.TryGetProperty("title", out var titleProp))
                {
                    title = titleProp.GetString() ?? string.Empty;
                }

                if (codecType == "audio") probeAudio.Add(title);
                else if (codecType == "subtitle") probeSubs.Add(title);
                else if (codecType == "video") probeVideo.Add(title);
            }

            // Группируем дорожки структуры mkvmerge
            var mkvAudio = structure.Tracks.Where(t => t.TrackType == "audio").ToList();
            var mkvSubs = structure.Tracks.Where(t => t.TrackType == "subtitles").ToList();
            var mkvVideo = structure.Tracks.Where(t => t.TrackType == "video").ToList();

            // Сопоставляем аудио
            for (int i = 0; i < mkvAudio.Count && i < probeAudio.Count; i++)
            {
                if (string.IsNullOrWhiteSpace(mkvAudio[i].Name) && !string.IsNullOrWhiteSpace(probeAudio[i]))
                {
                    mkvAudio[i].Name = probeAudio[i];
                    _logService.Write("media.track.title_enriched", LogLevel.Debug, LogStatus.Changed, $"Дорожка аудио #{mkvAudio[i].TrackId} дополнена заголовком из ffprobe", source: SourceName, properties: LogProps.Create("Index", mkvAudio[i].TrackId).With("Tool", "ffprobe").With("Stage", "audio"));
                }
            }

            // Сопоставляем субтитры
            for (int i = 0; i < mkvSubs.Count && i < probeSubs.Count; i++)
            {
                if (string.IsNullOrWhiteSpace(mkvSubs[i].Name) && !string.IsNullOrWhiteSpace(probeSubs[i]))
                {
                    mkvSubs[i].Name = probeSubs[i];
                    _logService.Write("media.track.title_enriched", LogLevel.Debug, LogStatus.Changed, $"Дорожка субтитров #{mkvSubs[i].TrackId} дополнена заголовком из ffprobe", source: SourceName, properties: LogProps.Create("Index", mkvSubs[i].TrackId).With("Tool", "ffprobe").With("Stage", "subtitles"));
                }
            }

            // Сопоставляем видео
            for (int i = 0; i < mkvVideo.Count && i < probeVideo.Count; i++)
            {
                if (string.IsNullOrWhiteSpace(mkvVideo[i].Name) && !string.IsNullOrWhiteSpace(probeVideo[i]))
                {
                    mkvVideo[i].Name = probeVideo[i];
                    _logService.Write("media.track.title_enriched", LogLevel.Debug, LogStatus.Changed, $"Дорожка видео #{mkvVideo[i].TrackId} дополнена заголовком из ffprobe", source: SourceName, properties: LogProps.Create("Index", mkvVideo[i].TrackId).With("Tool", "ffprobe").With("Stage", "video"));
                }
            }
        }
        catch (Exception ex)
        {
            _logService.Write(
                "media_probe.enrichment_failed",
                LogLevel.Warning,
                LogStatus.PartiallySucceeded,
                "Не удалось обогатить пустые заголовки дорожек через ffprobe",
                ex,
                "MediaProbeService",
                properties: new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["Stage"] = "enrich_titles",
                    ["ErrorCode"] = "enrichment-failed"
                });
        }
    }

    /// <summary>
    /// Читает строковое поле потока ffprobe (строка или число).
    /// </summary>
    private static string? GetStreamField(System.Text.Json.JsonElement stream, string name)
    {
        if (!stream.TryGetProperty(name, out var prop))
        {
            return null;
        }

        return prop.ValueKind switch
        {
            System.Text.Json.JsonValueKind.String => prop.GetString(),
            System.Text.Json.JsonValueKind.Number => prop.GetRawText(),
            _ => null,
        };
    }

    /// <summary>
    /// Разбирает частоту кадров ffprobe: дробь вида "30000/1001" считается как дробь,
    /// иначе — десятичное число в инвариантной культуре. "0/0" и мусор дают null.
    /// </summary>
    private static double? TryParseFrameRate(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        string value = raw.Trim();
        int slash = value.IndexOf('/');
        if (slash >= 0)
        {
            string numPart = value[..slash].Trim();
            string denPart = value[(slash + 1)..].Trim();
            if (double.TryParse(numPart, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out double num) &&
                double.TryParse(denPart, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out double den) &&
                den != 0 && num > 0)
            {
                double result = num / den;
                return double.IsFinite(result) && result > 0 ? result : null;
            }

            return null;
        }

        if (double.TryParse(value, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out double parsed) &&
            double.IsFinite(parsed) && parsed > 0)
        {
            return parsed;
        }

        return null;
    }

    /// <summary>
    /// Разбирает число кадров nb_frames (строка или число). Мусор даёт null.
    /// </summary>
    private static long? TryParseFrameCount(System.Text.Json.JsonElement stream)
    {
        if (!stream.TryGetProperty("nb_frames", out var prop))
        {
            return null;
        }

        if (prop.ValueKind == System.Text.Json.JsonValueKind.Number && prop.TryGetInt64(out long num))
        {
            return num > 0 ? num : null;
        }

        if (prop.ValueKind == System.Text.Json.JsonValueKind.String &&
            long.TryParse(prop.GetString()?.Trim(), System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out long parsed) &&
            parsed > 0)
        {
            return parsed;
        }

        return null;
    }

    /// <summary>
    /// Разбирает default_duration mkvmerge (нс/кадр, число или строка) в FPS = 1e9 / default_duration.
    /// </summary>
    private static double? TryParseDefaultDuration(System.Text.Json.JsonElement props)
    {
        if (!props.TryGetProperty("default_duration", out var prop))
        {
            return null;
        }

        double nanoseconds = 0;
        if (prop.ValueKind == System.Text.Json.JsonValueKind.Number)
        {
            if (prop.TryGetInt64(out long nsLong))
            {
                nanoseconds = nsLong;
            }
            else if (prop.TryGetDouble(out double nsDouble))
            {
                nanoseconds = nsDouble;
            }
        }
        else if (prop.ValueKind == System.Text.Json.JsonValueKind.String &&
            !double.TryParse(prop.GetString()?.Trim(), System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out nanoseconds))
        {
            return null;
        }

        if (nanoseconds <= 0 || !double.IsFinite(nanoseconds))
        {
            return null;
        }

        double fps = 1_000_000_000.0 / nanoseconds;
        return double.IsFinite(fps) && fps > 0 ? fps : null;
    }

    /// <summary>
    /// Эвристика VFR: avg_frame_rate отличается от r_frame_rate beyond допуска на дроби
    /// (0,01 кадр/с) либо число кадров заметно расходится с duration * avg (допуск 2%).
    /// Нет данных для решения — null, ничего не выдумываем.
    /// </summary>
    private static bool? ResolveVariableFrameRate(double avgFps, double? rFps, long? nbFrames, double duration)
    {
        if (rFps.HasValue && rFps.Value > 0 && System.Math.Abs(avgFps - rFps.Value) > 0.01)
        {
            return true;
        }

        if (nbFrames.HasValue && nbFrames.Value > 0 && duration > 0 && avgFps > 0)
        {
            double expected = duration * avgFps;
            if (expected > 0 && double.IsFinite(expected))
            {
                double deviation = System.Math.Abs(nbFrames.Value - expected) / expected;
                if (deviation > 0.02)
                {
                    return true;
                }

                return false;
            }
        }

        if (rFps.HasValue && rFps.Value > 0)
        {
            return false;
        }

        return null;
    }

    /// <summary>
    /// Уточняет частоту кадров видеодорожек MKV данными ffprobe (avg/r/nb).
    /// Фолбэк из default_duration сохраняется, если ffprobe данных не дал.
    /// При отмене до запуска возвращается сразу, новых процессов нет (ишью #122).
    /// </summary>
    private async Task EnrichFrameRateFromFfprobeAsync(MediaStructure structure, CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return;
        }

        try
        {
            var videoTracks = structure.Tracks.Where(t => t.TrackType.Equals("video", StringComparison.OrdinalIgnoreCase)).ToList();
            if (videoTracks.Count == 0)
            {
                return;
            }

            using var probeDoc = await _ffmpegRunner.GetVideoInfoAsync(structure.FilePath, cancellationToken: cancellationToken);
            if (probeDoc == null)
            {
                return;
            }

            if (!probeDoc.RootElement.TryGetProperty("streams", out var streams) ||
                streams.ValueKind != System.Text.Json.JsonValueKind.Array)
            {
                return;
            }

            var probeVideo = streams.EnumerateArray()
                .Where(s => s.TryGetProperty("codec_type", out var ct) &&
                    string.Equals(ct.GetString(), "video", StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (probeVideo.Count == 0)
            {
                return;
            }

            double duration = structure.Duration;
            if (duration <= 0 && probeDoc.RootElement.TryGetProperty("format", out var format) &&
                format.TryGetProperty("duration", out var durProp))
            {
                string? durRaw = durProp.ValueKind == System.Text.Json.JsonValueKind.String ? durProp.GetString() : durProp.GetRawText();
                if (double.TryParse(durRaw?.Trim(), System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out double parsedDur) && parsedDur > 0)
                {
                    duration = parsedDur;
                }
            }

            for (int i = 0; i < videoTracks.Count && i < probeVideo.Count; i++)
            {
                double? avgFps = TryParseFrameRate(GetStreamField(probeVideo[i], "avg_frame_rate"));
                if (!avgFps.HasValue)
                {
                    continue;
                }

                double? rFps = TryParseFrameRate(GetStreamField(probeVideo[i], "r_frame_rate"));
                long? nbFrames = TryParseFrameCount(probeVideo[i]);
                videoTracks[i].FrameRate = avgFps.Value;
                videoTracks[i].FrameCount = nbFrames;
                videoTracks[i].IsVariableFrameRate = ResolveVariableFrameRate(avgFps.Value, rFps, nbFrames, duration);
            }
        }
        catch (Exception ex)
        {
            _logService.Write(
                "media_probe.framerate_enrichment_failed",
                LogLevel.Warning,
                LogStatus.PartiallySucceeded,
                "Не удалось уточнить частоту кадров MKV через ffprobe",
                ex,
                "MediaProbeService",
                properties: new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["Stage"] = "framerate",
                    ["ErrorCode"] = "enrichment-failed",
                    ["InputName"] = SafeFileName(structure.FilePath)
                });
        }
    }

    /// <summary>
    /// Журналирует итог определения частоты кадров: успех или пропуск при отсутствии данных.
    /// </summary>
    private void LogFrameRate(MediaStructure structure, string tool)
    {
        var video = structure.Tracks.FirstOrDefault(t => t.TrackType.Equals("video", StringComparison.OrdinalIgnoreCase));
        if (video?.FrameRate is { } fps && fps > 0 && double.IsFinite(fps))
        {
            _logService.Write(
                "media.probe.framerate",
                LogLevel.Debug,
                LogStatus.Succeeded,
                $"Частота кадров определена для '{LogProps.FileName(structure.FilePath)}'",
                null,
                SourceName,
                properties: LogProps.Create("InputName", LogProps.FileName(structure.FilePath)).With("FrameRate", video.FrameRate).With("Fps", video.FrameRate).With("Tool", tool));
        }
        else
        {
            _logService.Write(
                "media.probe.framerate.unknown",
                LogLevel.Debug,
                LogStatus.Skipped,
                $"Частота кадров не определена для '{LogProps.FileName(structure.FilePath)}'",
                null,
                SourceName,
                properties: LogProps.Create("InputName", LogProps.FileName(structure.FilePath)).With("Tool", tool));
        }
    }

    private static string SafeFileName(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return "unknown";
        }

        try
        {
            string name = Path.GetFileName(filePath.Trim());
            return string.IsNullOrEmpty(name) ? "unknown" : name;
        }
        catch (Exception)
        {
            return "unknown";
        }
    }
}


