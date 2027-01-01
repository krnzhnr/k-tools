// -*- coding: utf-8 -*-
using System.Collections.Specialized;
using System.Globalization;
using System.Text;

using KTools_App.Core;
using KTools_App.Diagnostics;
using KTools_App.Encoders;
using KTools_App.Infrastructure;
using KTools_App.Models;
using KTools_App.Services.Contracts;

using ExecutionContext = KTools_App.Models.ExecutionContext;

namespace KTools_App.Scripts;

/// <summary>
/// Скрипт комплексного кодирования видео с поддержкой аппаратного ускорения NVENC (GPU) или x265 (CPU),
/// автоматического извлечения шрифтов, фильтрации и вшивания субтитров (burn-in).
/// Все комментарии и сообщения логов выполнены исключительно на русском языке с исчерпывающей полнотой.
/// </summary>
public sealed class VideoEncodingScript : AbstractScript
{
    private string? _finalOutputFileForCleanup;
    private readonly IFFmpegRunner _ffmpegRunner;
    private readonly IMediaProbeService _mediaProbeService;
    private readonly VideoEncoderRegistry _encoderRegistry;
    private readonly IDialogService? _dialogService;

    /// <summary>
    /// Результат многоточечного детектирования чёрных полос: признак применения,
    /// размеры кадра после обрезки и готовый фильтр crop=W:H:X:Y.
    /// </summary>
    private sealed record CropDetectionResult(bool Applied, int Width, int Height, string? Filter);

    /// <summary>
    /// Запись кэша фонового детектирования кропа для превью бейджей разрешений.
    /// </summary>
    private sealed class CropPreviewEntry
    {
        public string Fingerprint { get; set; } = "";
        public bool Applied { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
        public string? Filter { get; set; }
        public long FileSize { get; set; }
        public DateTime LastWriteUtc { get; set; }
    }

    private const int MaxCropPreviewEntries = 300;
    private const int PreviewDebounceMs = 400;
    private const int PreviewInterFileDelayMs = 250;

    private readonly SemaphoreSlim _previewGate = new(1, 1);
    private readonly object _previewLock = new();
    private CancellationTokenSource? _previewCts;
    private readonly Dictionary<string, CropPreviewEntry> _cropPreviewCache = new(StringComparer.OrdinalIgnoreCase);
    private string _cropPreviewFingerprint = "";
    private volatile bool _isExecuting;

    public VideoEncodingScript(
        ILogService logService,
        ISettingsManager settingsManager,
        IPathManager pathManager,
        IFFmpegRunner ffmpegRunner,
        IMediaProbeService mediaProbeService,
        VideoEncoderRegistry encoderRegistry,
        IDialogService? dialogService = null)
        : base(logService, settingsManager, pathManager)
    {
        _ffmpegRunner = ffmpegRunner ?? throw new ArgumentNullException(nameof(ffmpegRunner));
        _mediaProbeService = mediaProbeService ?? throw new ArgumentNullException(nameof(mediaProbeService));
        _encoderRegistry = encoderRegistry ?? throw new ArgumentNullException(nameof(encoderRegistry));
        _dialogService = dialogService;

        // Добавление файлов в очередь запускает тихое обновление превью разрешений.
        FilesQueue.CollectionChanged += (_, e) =>
        {
            if (e.Action == NotifyCollectionChangedAction.Add
                || e.Action == NotifyCollectionChangedAction.Reset)
            {
                RequestPreviewRefresh();
            }
        };
    }

    public override void PrepareBatch(IEnumerable<string>? inputFiles = null)
    {
        base.PrepareBatch(inputFiles);
        CancelPreviewCycle();
    }

    public override void NotifySettingsChanged()
    {
        RequestPreviewRefresh();
    }

    public override string Name => AppConstants.ScriptMetadata.VideoProcessorName;
    public override string Description => AppConstants.ScriptMetadata.VideoProcessorDesc;
    public override string Category => AppConstants.ScriptCategory.Video;
    public override string IconName => AppConstants.ScriptIcons.VideoEncoding;
    public override string[] FileExtensions => AppConstants.VideoContainers.ToArray();
    public override string[] RequiredDependencies => new[] { "ffmpeg" };

    public override List<SettingField> GetSettingsSchema(Dictionary<string, object>? currentSettings = null)
    {
        return GetSettingsSchemaInternal(currentSettings);
    }

    public override List<SettingField> SettingsSchema => GetSettingsSchemaInternal(null);

    /// <summary>
    /// Схема для нормализации настроек: включает поля всех зарегистрированных энкодеров
    /// и всех поддерживаемых ими кодеков независимо от того, завершилась ли проба оборудования.
    /// Иначе при холодном старте (NVENC ещё не подтверждён) или выбранном не дефолтном
    /// кодеке (H.264 CPU) нормализация удаляла бы сохранённые пользователем параметры.
    /// </summary>
    public override List<SettingField> GetNormalizationSettingsSchema()
    {
        List<SettingField> result = GetFullSettingsSchema(null);
        var knownKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        CollectFieldKeys(result, knownKeys);

        foreach (IVideoEncoder encoder in _encoderRegistry.RegisteredEncoders)
        {
            List<SettingField> baseFields = encoder.GetEncoderSettings(null);
            AppendMissingFields(result, knownKeys, baseFields);

            SettingField? codecField = baseFields.FirstOrDefault(field =>
                field.Key == NvencEncoder.CodecSettingKey || field.Key == CpuEncoder.CodecSettingKey);
            if (codecField?.Options == null || codecField.Options.Count == 0)
            {
                continue;
            }

            foreach (string codecOption in codecField.Options)
            {
                var variantSettings = new Dictionary<string, object>
                {
                    [codecField.Key] = codecOption
                };
                AppendMissingFields(result, knownKeys, encoder.GetEncoderSettings(variantSettings));
            }
        }

        return result;
    }

    private static void CollectFieldKeys(IReadOnlyList<SettingField> fields, HashSet<string> keys)
    {
        foreach (SettingField field in fields)
        {
            if (field is null || field.Type == SettingType.Subtitle)
            {
                continue;
            }

            keys.Add(field.Key);
            CollectFieldKeys(field.ChildFields, keys);
        }
    }

    private static void AppendMissingFields(
        List<SettingField> target,
        HashSet<string> knownKeys,
        IReadOnlyList<SettingField> candidates)
    {
        foreach (SettingField field in candidates)
        {
            if (field is null || field.Type == SettingType.Subtitle)
            {
                continue;
            }

            if (knownKeys.Add(field.Key))
            {
                target.Add(field);
            }

            CollectFieldKeys(field.ChildFields, knownKeys);
        }
    }

    private List<SettingField> GetSettingsSchemaInternal(Dictionary<string, object>? currentSettings)
    {
        var availableEncoders = _encoderRegistry.GetAvailableEncoders();
        string defaultEncoder = availableEncoders.FirstOrDefault()?.StableId ?? "cpu";

        var fields = new List<SettingField>();
        AddVideoCodingFields(fields, availableEncoders, defaultEncoder);
        AddBitrateFields(fields);
        AddEncoderSettingsFields(fields, availableEncoders, currentSettings);
        AddAutoCropFields(fields);
        AddResizeFields(fields);
        AddAudioFields(fields);
        AddSubtitleFields(fields);
        AddGeneralFields(fields);

        return fields;
    }

    /// <summary>
    /// Вкладка «Видео: Кодирование»: энкодер, контейнер и принудительный 10-бит.
    /// </summary>
    private void AddVideoCodingFields(
        List<SettingField> fields,
        IReadOnlyList<IVideoEncoder> availableEncoders,
        string defaultEncoder)
    {
        var encoderOptions = availableEncoders.Select(e => e.DisplayName).ToList();
        var encoderValues = availableEncoders.Select(e => e.StableId).ToList();

        fields.AddRange(new List<SettingField>
        {
            new SettingField(
                "encoder",
                "Энкодер",
                SettingType.Combo,
                defaultEncoder,
                "Видео:Кодирование",
                options: encoderOptions,
                column: 0,
                colSpan: 1
            ),
            new SettingField(
                "output_container",
                "Контейнер файла",
                SettingType.Combo,
                ".mkv",
                "Видео:Кодирование",
                options: new List<string> { ".mkv", ".mp4" },
                column: 1,
                colSpan: 1
            ),
            new SettingField(
                "force_10bit",
                "Принудительно 10-бит (Main10)",
                SettingType.Checkbox,
                false,
                "Видео:Кодирование",
                column: 0,
                colSpan: 2,
                disableConditions: new List<SettingDisableCondition>
                {
                    new("nvenc_codec", "AVC / H.264"),
                    new("cpu_codec", "AVC / H.264")
                }
            ),
        });
    }

    /// <summary>
    /// Вкладка «Видео: Битрейт»: режим Lossless.
    /// </summary>
    private void AddBitrateFields(List<SettingField> fields)
    {
        // Lossless отключается при кодеке AV1 (NVENC): av1_nvenc отклоняет
        // tune lossless на старте энкодера, скрытый nvenc_codec игнорируется
        // оценщиком условий для CPU.
        fields.Add(new SettingField(
            "lossless",
            "Режим Lossless",
            SettingType.Checkbox,
            false,
            "Видео:Битрейт",
            column: 0,
            colSpan: 1,
            disableConditions: new List<SettingDisableCondition>
            {
                new("nvenc_codec", "AV1")
            }
        ));
    }

    /// <summary>
    /// Дописывает настройки энкодеров с условием видимости по выбранному энкодеру.
    /// </summary>
    private void AddEncoderSettingsFields(
        List<SettingField> fields,
        IReadOnlyList<IVideoEncoder> availableEncoders,
        Dictionary<string, object>? currentSettings)
    {
        // Динамически внедряем настройки от каждого энкодера с передачей текущего контекста
        foreach (var encoder in availableEncoders)
        {
            var encoderFields = encoder.GetEncoderSettings(currentSettings);
            foreach (var settingField in encoderFields)
            {
                // Добавляем условие видимости, чтобы настройки показывались только когда выбран этот энкодер
                if (settingField.VisibilityConditions == null)
                {
                    settingField.VisibilityConditions = new List<SettingVisibilityCondition>();
                }

                settingField.VisibilityConditions.Add(new SettingVisibilityCondition("encoder", new List<string> { encoder.StableId, encoder.DisplayName }));
                fields.Add(settingField);
            }
        }
    }

    /// <summary>
    /// Вкладка «Видео: Фильтры»: автоматическая обрезка чёрных полос (AutoCrop, приоритет 10).
    /// </summary>
    private void AddAutoCropFields(List<SettingField> fields)
    {
        fields.Add(new SettingField(
            "autocrop_enabled",
            "Автоматическая обрезка черных полос",
            SettingType.Expander,
            false,
            "Видео:Фильтры",
            comment: "Автоматически определяет и удаляет черные полосы (Letterbox / Pillarbox) по краям видеокадра.",
            headerIconGlyph: "\uE7B5",
            childFields: new List<SettingField>
            {
                new SettingField(
                    "autocrop_limit",
                    "Порог черного (limit)",
                    SettingType.Float,
                    0.094,
                    "Видео:Фильтры",
                    comment: "Порог яркости (от 0.0 до 1.0), ниже которого пиксель считается черным (по умолчанию 0.094 ≈ 24/255).",
                    column: 0,
                    colSpan: 1,
                    minimum: 0.0,
                    maximum: 1.0
                ),
                new SettingField(
                    "autocrop_round",
                    "Кратность сторон (round)",
                    SettingType.Int,
                    2,
                    "Видео:Фильтры",
                    comment: "Значение, которому должны быть кратны ширина и высота после обрезки. По умолчанию 2 — только чётность для видеокодеков; большее значение округляет область детектором вниз и может срезать живой контент.",
                    column: 1,
                    colSpan: 1,
                    minimum: 2,
                    maximum: 64
                ),
                new SettingField(
                    "autocrop_mode",
                    "Режим детекции (mode)",
                    SettingType.Combo,
                    "black",
                    "Видео:Фильтры",
                    options: new List<string> { "black", "mvedges" },
                    comment: "Режим работы детектора: 'black' — поиск черных пикселей, 'mvedges' — анализ краев и векторов движения.",
                    column: 0,
                    colSpan: 1
                ),
                new SettingField(
                    "autocrop_probe_frames",
                    "Кадров для анализа",
                    SettingType.Int,
                    25,
                    "Видео:Фильтры",
                    comment: "Количество последовательных кадров видеоряда для предварительного зондирования обрезки.",
                    column: 1,
                    colSpan: 1,
                    minimum: 5,
                    maximum: 300
                ),
                new SettingField(
                    "autocrop_skip_frames",
                    "Пропуск кадров детектора (skip)",
                    SettingType.Int,
                    2,
                    "Видео:Фильтры",
                    comment: "Количество начальных кадров зондирования, пропускаемых детектором FFmpeg (по умолчанию 2).",
                    column: 0,
                    colSpan: 1,
                    minimum: 0,
                    maximum: 1000
                ),
                new SettingField(
                    "autocrop_reset_frames",
                    "Сброс детектора (reset)",
                    SettingType.Int,
                    0,
                    "Видео:Фильтры",
                    comment: "Интервал кадров для сброса/пересчета области обрезки (0 — без сброса).",
                    column: 1,
                    colSpan: 1,
                    minimum: 0,
                    maximum: 1000
                ),
                new SettingField(
                    "autocrop_probe_points",
                    "Количество точек анализа",
                    SettingType.Int,
                    3,
                    "Видео:Фильтры",
                    comment: "Количество равномерно распределенных по длительности видео контрольных точек для надежного поиска черных полос.",
                    column: 0,
                    colSpan: 1,
                    minimum: 1,
                    maximum: 10
                ),
                new SettingField(
                    "autocrop_tolerance",
                    "Порог микрообрезки (px)",
                    SettingType.Int,
                    16,
                    "Видео:Фильтры",
                    comment: "Порог допуска (в пикселях). Если с края отрезается меньше указанного значения, размер стороны сохраняется исходным для защиты от ложных срезов.",
                    column: 1,
                    colSpan: 1,
                    minimum: 0,
                    maximum: 128
                )
            }
        ));
    }

    /// <summary>
    /// Вкладка «Видео: Фильтры»: масштабирование кадра (AutoScale, приоритет 20).
    /// </summary>
    private void AddResizeFields(List<SettingField> fields)
    {
        // Применяется строго третьим в цепочке -vf после субтитров и кропа.
        // Итоговое разрешение всегда вычисляется от разрешения после кропа (если кроп применён),
        // иначе от исходного разрешения видеодорожки: база умножается на коэффициент
        // с сохранением пропорций (без анаморфирования) и приводится к стандартному ряду.
        fields.Add(new SettingField(
            "resize_enabled",
            "Изменение разрешения",
            SettingType.Expander,
            false,
            "Видео:Фильтры",
            comment: "Масштабирует кадр на выбранный коэффициент с сохранением пропорций. Расчёт ведётся от кадра после обрезки чёрных полос, итог приводится к стандартному разрешению.",
            headerIconGlyph: "\uE799",
            childFields: new List<SettingField>
            {
                new SettingField(
                    "resize_factor",
                    "Коэффициент масштаба",
                    SettingType.Combo,
                    "0.5",
                    "Видео:Фильтры",
                    options: new List<string> { "0.25", "0.5", "0.75", "1.5", "2.0" },
                    comment: "Множитель разрешения после обрезки: меньше 1 — уменьшение, больше 1 — увеличение (требует разрешения на увеличение кадра).",
                    column: 0,
                    colSpan: 1
                ),
                new SettingField(
                    "resize_algorithm",
                    "Алгоритм масштабирования",
                    SettingType.Combo,
                    "lanczos",
                    "Видео:Фильтры",
                    options: new List<string> { "lanczos", "bicubic", "bilinear", "spline" },
                    comment: "Алгоритм передискретизации FFmpeg (передаётся во флаг scale :flags=).",
                    column: 1,
                    colSpan: 1
                ),
                new SettingField(
                    "resize_allow_upscale",
                    "Разрешить увеличение кадра",
                    SettingType.Checkbox,
                    false,
                    "Видео:Фильтры",
                    comment: "Если выключено, а целевое разрешение больше текущего после обрезки, масштабирование пропускается.",
                    column: 0,
                    colSpan: 2
                )
            }
        ));
    }

    /// <summary>
    /// Вкладка «Аудио»: кодек, битрейт, каналы и приоритет языка.
    /// </summary>
    private void AddAudioFields(List<SettingField> fields)
    {
        fields.AddRange(new List<SettingField>
        {
            new SettingField(
                "audio_codec",
                "Кодек аудио",
                SettingType.Combo,
                "copy",
                "Аудио",
                options: new List<string> { "copy", "aac", "ac3", "flac" },
                column: 0,
                colSpan: 1
            ),
            new SettingField(
                "audio_bitrate",
                "Битрейт аудио",
                SettingType.Combo,
                "320k",
                "Аудио",
                options: new List<string> { "128k", "192k", "256k", "320k", "448k", "640k" },
                visibleIfKey: "audio_codec",
                visibleIfValues: new List<string> { "aac", "ac3" },
                column: 1,
                colSpan: 1
            ),
            new SettingField(
                "audio_channels",
                "Каналы",
                SettingType.Combo,
                "Original",
                "Аудио",
                options: new List<string> { "Original", "1", "2", "6" },
                column: 0,
                colSpan: 2,
                visibilityConditions: new List<SettingVisibilityCondition>
                {
                    new("audio_codec", "copy", negate: true)
                }
            ),
            new SettingField(
                "audio_lang_priority",
                "Приоритет языка аудио",
                SettingType.KeywordList,
                new List<Dictionary<string, object>>
                {
                    new() { { "word", "rus" }, { "active", true } },
                    new() { { "word", "jpn" }, { "active", false } },
                    new() { { "word", "eng" }, { "active", false } }
                },
                "Аудио",
                column: 0,
                colSpan: 2
            ),
        });
    }

    /// <summary>
    /// Вкладка «Субтитры»: вшивание надписей, поиск и очистка тегов оформления.
    /// </summary>
    private void AddSubtitleFields(List<SettingField> fields)
    {
        fields.AddRange(new List<SettingField>
        {
            new SettingField(
                "burn_in_subtitles",
                "Вшивать найденные надписи в видеоряд (Burn-in)",
                SettingType.Checkbox,
                true,
                "Субтитры",
                column: 0,
                colSpan: 2
            ),
            new SettingField(
                "sub_keywords",
                "Поиск надписей",
                SettingType.KeywordList,
                new List<Dictionary<string, object>>
                {
                    new() { { "word", "Надписи" }, { "active", true } }
                },
                "Субтитры",
                column: 0,
                colSpan: 2,
                visibilityConditions: new List<SettingVisibilityCondition>
                {
                    new("burn_in_subtitles", "True")
                }
            ),
            new SettingField(
                "sub_not_found_action",
                "Если надписи не найдены",
                SettingType.Combo,
                "Пропускать хардсаб",
                "Субтитры",
                options: new List<string>
                {
                    "Пропускать хардсаб",
                    "Спрашивать"
                },
                column: 0,
                colSpan: 2,
                visibilityConditions: new List<SettingVisibilityCondition>
                {
                    new("burn_in_subtitles", "True")
                }
            ),
            new SettingField(
                "strip_keywords",
                "Удалять теги оформления субтитров",
                SettingType.KeywordList,
                new List<Dictionary<string, object>>
                {
                    new() { { "word", @"{\fad(500,500)\b1\an3\fnTahoma\fs50\shad3\bord1.3\4c&H000000&\4a&H00&}" }, { "active", false } },
                    new() { { "word", @"{\fad(500,500)\b1\an3\fnTahoma\fs16.667\shad1\bord0.433\4c&H000000&\4a&H00&}" }, { "active", false } },
                    new() { { "word", @"{\fad(500,500)\b1\an3\fnTahoma\fs100\shad6\bord2.6\4c&H000000&\4a&H00&}" }, { "active", false } }
                },
                "Субтитры",
                column: 0,
                colSpan: 2,
                visibilityConditions: new List<SettingVisibilityCondition>
                {
                    new("burn_in_subtitles", "True")
                }
            ),
        });
    }

    /// <summary>
    /// Вкладка «Общие»: замена исходного файла результатом.
    /// </summary>
    private void AddGeneralFields(List<SettingField> fields)
    {
        fields.AddRange(new List<SettingField>
        {
            new SettingField(
                "overwrite_source",
                "Заменить исходный файл готовым результатом после успешной проверки",
                SettingType.Checkbox,
                false,
                "Общие",
                column: 0,
                colSpan: 2,
                requiresWarning: true,
                warningTitle: "Замена исходного файла",
                warningText: "Исходный файл заменяется готовым результатом только после успешной проверки. До подтверждения результата исходный файл сохраняется."
            )
        });
    }

    public override async Task<ExecutionResult> ExecuteSingleAsync(
        string filePath,
        Dictionary<string, object> settings,
        string? outputPath,
        ScriptProgressCallback progressCallback,
        int fileIndex,
        int totalCount,
        ExecutionContext context,
        CancellationToken cancellationToken = default)
    {
        if (IsCancellationRequested(cancellationToken))
        {
            return ExecutionResult.Cancelled(
                context,
                new[] { "Обработка отменена до запуска элемента." },
                errorCode: "cancelled-before-start",
                cleanupState: CleanupState.NotStarted);
        }
        var results = new List<string>();

        _logService.Write("script.video_encoding.started", LogLevel.Debug, LogStatus.Running, $"Начато кодирование видео файла '{LogProps.FileName(filePath)}'", source: Name, properties: LogProps.Create("InputName", LogProps.FileName(filePath)));

        // На время кодирования фоновое превью останавливается, чтобы не конкурировать за ресурсы.
        _isExecuting = true;
        CancelPreviewCycle();

        try
        {
            // 1. Анализируем структуру исходного файла
            (MediaStructure? structure, ExecutionResult? probeFailure) = await ProbeStructureAsync(
                filePath,
                fileIndex,
                totalCount,
                progressCallback,
                results,
                context,
                cancellationToken);

            if (structure is null)
            {
                // Сбой зондирования всегда приходит вместе с null вместо структуры.
                return probeFailure!;
            }

            // 2. Создаем временную директорию для извлечения ресурсов (шрифты, субтитры)
            (string tempDir, ExecutionResult? tempDirFailure) = CreateWorkDirectory(results, context);
            if (tempDirFailure is not null)
            {
                return tempDirFailure;
            }

            return await EncodeWithWorkDirectoryAsync(
                filePath, settings, outputPath, progressCallback, fileIndex, totalCount, context, structure, tempDir, results);
        }
        finally
        {
            // Ранние возвраты (зондирование, временная папка) не проходят через
            // EncodeWithWorkDirectoryAsync: без этого флага превью навсегда мёртво.
            _isExecuting = false;
        }
    }

    /// <summary>
    /// Выполняет этапы кодирования во временном каталоге и гарантированно убирает его за собой.
    /// </summary>
    private async Task<ExecutionResult> EncodeWithWorkDirectoryAsync(
        string filePath,
        Dictionary<string, object> settings,
        string? outputPath,
        ScriptProgressCallback progressCallback,
        int fileIndex,
        int totalCount,
        ExecutionContext context,
        MediaStructure structure,
        string tempDir,
        List<string> results)
    {
        string tempFontsDir = Path.Combine(tempDir, "fonts");
        Directory.CreateDirectory(tempFontsDir);

        (ExecutionResult? EarlyResult, bool ReplaceRequested, bool SourceReplaced, bool? ResultSucceeded, string? ResultOutputFile) outcome;
        try
        {
            outcome = await RunEncodingStagesAsync(
                filePath, settings, outputPath, progressCallback, fileIndex, totalCount, context,
                structure, tempDir, tempFontsDir, results);
        }
        catch (Exception ex)
        {
            return await BuildEncodingFailureResultAsync(filePath, results, context, ex);
        }
        finally
        {
            _isExecuting = false;
            // Очищаем временную папку
            DeleteWorkDirectory(tempDir);
        }

        if (outcome.EarlyResult is not null)
        {
            return outcome.EarlyResult;
        }

        return BuildFinalOutcome(
            filePath,
            outputPath,
            settings,
            results,
            context,
            outcome.SourceReplaced,
            outcome.ReplaceRequested,
            outcome.ResultSucceeded,
            outcome.ResultOutputFile);
    }

    /// <summary>
    /// Выполняет смысловые этапы кодирования: извлечение ресурсов, расчёт путей, сборку аргументов и запуск энкодера.
    /// </summary>
    private async Task<(
        ExecutionResult? EarlyResult,
        bool ReplaceRequested,
        bool SourceReplaced,
        bool? ResultSucceeded,
        string? ResultOutputFile)> RunEncodingStagesAsync(
        string filePath,
        Dictionary<string, object> settings,
        string? outputPath,
        ScriptProgressCallback progressCallback,
        int fileIndex,
        int totalCount,
        ExecutionContext context,
        MediaStructure structure,
        string tempDir,
        string tempFontsDir,
        List<string> results)
    {
        // 3. Извлечение шрифтов (вложений)
        await ExtractFontsAsync(filePath, structure, tempFontsDir, fileIndex, totalCount, progressCallback);

        // 4. Поиск и извлечение субтитров для вшивания (burn-in)
        (bool burnInSubtitles, string? tempSubFile) = await PrepareBurnInSubtitlesAsync(
            filePath, structure, settings, tempDir, fileIndex, totalCount, progressCallback);

        // 5. Поиск аудиодорожки на основе языковых приоритетов
        int relAudioIdx = SelectAudioTrackIndex(settings, structure);

        // 6. Вычисляем выходные пути
        (string finalOutputFile, string containerExt, bool overwrite, ExecutionResult? skippedResult) = ResolveEncodingOutput(
            filePath, outputPath, settings, context, results, progressCallback, fileIndex, totalCount);
        if (skippedResult is not null)
        {
            return (skippedResult, false, false, null, null);
        }

        // 7. Сборка параметров FFmpeg
        (List<string> ffmpegArgs, bool gpuFilterUsed, string? gpuFilter, string? gpuCpuFallbackFilter, IVideoEncoder encoderInstance, KTools_App.Encoders.EncoderSharedContext encoderContext) = await BuildEncodingArgumentsAsync(
            filePath, settings, structure, tempSubFile, tempFontsDir, burnInSubtitles, relAudioIdx, containerExt, fileIndex, totalCount, progressCallback);

        // 8. Запуск процесса кодирования
        ProcessResult? success = await RunEncoderAsync(
            filePath, finalOutputFile, ffmpegArgs, overwrite, structure, gpuFilterUsed, gpuFilter, gpuCpuFallbackFilter,
            encoderInstance, encoderContext, progressCallback, fileIndex, totalCount);

        bool? resultSucceeded = success?.IsSuccess == true;
        string? resultOutputFile = finalOutputFile;

        // 9. Обработка результатов
        if (IsCancelled)
        {
            ExecutionResult cancelledResult = await BuildCancelledEncodingResultAsync(finalOutputFile, results, context);
            return (cancelledResult, false, false, resultSucceeded, resultOutputFile);
        }

        (bool replaceSourceRequested, bool sourceReplaced) = await HandleEncodingOutcomeAsync(
            filePath, finalOutputFile, settings, outputPath, success, progressCallback, fileIndex, totalCount, results);

        return (null, replaceSourceRequested, sourceReplaced, resultSucceeded, resultOutputFile);
    }

    /// <summary>
    /// Ищет дорожку субтитров для вшивания и извлекает её во временный каталог.
    /// </summary>
    private async Task<(bool BurnInSubtitles, string? TempSubFile)> PrepareBurnInSubtitlesAsync(
        string filePath,
        MediaStructure structure,
        Dictionary<string, object> settings,
        string tempDir,
        int fileIndex,
        int totalCount,
        ScriptProgressCallback progressCallback)
    {
        string? tempSubFile = null;
        bool burnInSubtitles = GetSettingValue(settings, "burn_in_subtitles", true);
        if (burnInSubtitles)
        {
            MediaTrack? targetSubTrack = await SelectSubtitleTrackAsync(
                filePath,
                structure,
                settings,
                fileIndex,
                totalCount,
                progressCallback);

            if (targetSubTrack != null)
            {
                tempSubFile = await ExtractBurnInSubtitlesAsync(
                    filePath,
                    structure,
                    settings,
                    tempDir,
                    targetSubTrack,
                    fileIndex,
                    totalCount,
                    progressCallback);
            }
        }

        return (burnInSubtitles, tempSubFile);
    }

    /// <summary>
    /// Вычисляет выходные пути и проверяет, не существует ли уже готовый результат.
    /// </summary>
    private (string FinalOutputFile, string ContainerExt, bool Overwrite, ExecutionResult? SkippedResult) ResolveEncodingOutput(
        string filePath,
        string? outputPath,
        Dictionary<string, object> settings,
        ExecutionContext context,
        List<string> results,
        ScriptProgressCallback progressCallback,
        int fileIndex,
        int totalCount)
    {
        (string finalOutputFile, string containerExt) = ResolveFinalOutputPath(filePath, outputPath, settings);

        // Объявляем finalOutputFile на уровне выше, чтобы она была доступна в catch блоке
        _finalOutputFileForCleanup = finalOutputFile;

        bool overwrite = _settingsManager.GetSetting("General", "OverwriteExisting", false);
        if (File.Exists(finalOutputFile) && !overwrite)
        {
            string skipExist = $"⏭ ПРОПУСК (файл существует): {Path.GetFileName(finalOutputFile)}";
            _logService.Write("script.video_encoding.output_exists", LogLevel.Info, LogStatus.Skipped, skipExist, source: Name, properties: LogProps.Create("OutputName", LogProps.FileName(finalOutputFile)).With("ArtifactExists", true));
            progressCallback(fileIndex, totalCount, $"Пропущен (существует): {Path.GetFileName(finalOutputFile)}", 100.0);
            results.Add(skipExist);
            return (finalOutputFile, containerExt, overwrite, ExecutionResult.Skipped(
                context,
                results,
                errorCode: "output-exists",
                outputFile: finalOutputFile,
                outputExists: true));
        }

        return (finalOutputFile, containerExt, overwrite, null);
    }

    /// <summary>
    /// Собирает аргументы FFmpeg: видео, аудио, фильтры, GPU-конвертацию, маппинг и контейнер.
    /// Возвращает обобщённый признак GPU-фильтра, его строку и CPU-альтернативу для отката
    /// (для GPU-ресайза — фильтр scale=..., для GPU-конвертации формата — null: откат снимает -vf).
    /// </summary>
    private async Task<(
        List<string> FfmpegArgs,
        bool GpuFilterUsed,
        string? GpuFilter,
        string? GpuCpuFallbackFilter,
        IVideoEncoder EncoderInstance,
        KTools_App.Encoders.EncoderSharedContext EncoderContext)> BuildEncodingArgumentsAsync(
        string filePath,
        Dictionary<string, object> settings,
        MediaStructure structure,
        string? tempSubFile,
        string tempFontsDir,
        bool burnInSubtitles,
        int relAudioIdx,
        string containerExt,
        int fileIndex,
        int totalCount,
        ScriptProgressCallback progressCallback)
    {
        var ffmpegArgs = new List<string>();

        // А) Видеопараметры
        var (encoderInstance, encoderContext) = ResolveVideoEncoder(settings, containerExt);
        var encoderArgs = encoderInstance.BuildEncoderArguments(settings, encoderContext);
        ffmpegArgs.AddRange(encoderArgs);

        // Б) Аудиопараметры
        AddAudioArguments(ffmpegArgs, settings);

        // В) Видеофильтры (Hardsub приоритет 0, AutoCrop приоритет 10, AutoScale приоритет 20)
        (List<string> videoFilters, string? gpuResizeFilter, string? gpuResizeCpuFilter) = await BuildVideoFiltersAsync(
            filePath,
            settings,
            structure,
            tempSubFile,
            tempFontsDir,
            burnInSubtitles,
            encoderInstance,
            encoderContext,
            fileIndex,
            totalCount,
            progressCallback);

        if (videoFilters.Count > 0)
        {
            ffmpegArgs.Add("-vf");
            ffmpegArgs.Add(string.Join(",", videoFilters));
        }

        bool gpuFilterUsed;
        string? gpuFilter;
        string? gpuCpuFallbackFilter = null;
        if (gpuResizeFilter != null)
        {
            // GPU-ресайз (возможно, с format=p010le внутри фильтра): -pix_fmt убирается,
            // иначе ffmpeg добавит в конец программный format-фильтр и склейка cuda→CPU упадёт.
            // Осознанное поведение GPU-пути: 10-битный исходник без force_10bit на выходе даст
            // 10 бит вместо прежних 8; 8-битный энкодер NVENC такой кадр не примет, init упадёт
            // и сработает откат на CPU-путь (RunEncoderAsync).
            RemovePixFmtArgument(ffmpegArgs);
            gpuFilterUsed = true;
            gpuFilter = gpuResizeFilter;
            gpuCpuFallbackFilter = gpuResizeCpuFilter;
        }
        else
        {
            // ГПУ-конвертация пиксельного формата (например, 8→10 бит через scale_cuda):
            // применяется только при пустой цепочке фильтров.
            (gpuFilterUsed, gpuFilter) = ApplyGpuFormatConversion(
                ffmpegArgs,
                videoFilters,
                settings,
                encoderInstance,
                encoderContext);
        }

        // Г) Маппинг и общие флаги
        AddMappingAndContainerArguments(
            ffmpegArgs,
            relAudioIdx,
            containerExt,
            settings,
            encoderInstance,
            encoderContext);

        return (ffmpegArgs, gpuFilterUsed, gpuFilter, gpuCpuFallbackFilter, encoderInstance, encoderContext);
    }

    /// <summary>
    /// Удаляет незавершённый результат и формирует итог отмены кодирования пользователем.
    /// </summary>
    private async Task<ExecutionResult> BuildCancelledEncodingResultAsync(
        string finalOutputFile,
        List<string> results,
        ExecutionContext context)
    {
        await CleanupFailedOutputFileAsync(finalOutputFile);
        string cancelMsg = $"⚠ Обработка отменена пользователем: {Path.GetFileName(finalOutputFile)}";
        _logService.Write("script.video_encoding.cancelled", LogLevel.Info, LogStatus.Cancelled, cancelMsg, source: Name, properties: LogProps.Create("Reason", "UserRequested").With("CleanupState", "NotStarted"));
        results.Add(cancelMsg);
        return ExecutionResult.Cancelled(
            context,
            results,
            errorCode: "cancelled",
            outputFile: finalOutputFile,
            outputExists: File.Exists(finalOutputFile),
            cleanupState: CleanupState.Completed);
    }

    /// <summary>
    /// Убирает незавершённый результат и формирует итог критической ошибки кодирования.
    /// </summary>
    private async Task<ExecutionResult> BuildEncodingFailureResultAsync(
        string filePath,
        List<string> results,
        ExecutionContext context,
        Exception ex)
    {
        if (!string.IsNullOrEmpty(_finalOutputFileForCleanup))
        {
            await CleanupFailedOutputFileAsync(_finalOutputFileForCleanup);
        }
        // Ошибка конфигурации (например, Lossless + AV1) не лечится повтором:
        // InvalidOperationException из валидации кодеков помечаем как неповторяемую.
        bool retryable = ex is not InvalidOperationException;
        string runErr = $"❌ Критическая ошибка при кодировании видео для '{Path.GetFileName(filePath)}'";
        _logService.Write("script.video_encoding.failed", LogLevel.Error, LogStatus.Failed, $"Кодирование видео '{LogProps.FileName(filePath)}' не выполнено", ex, Name, properties: LogProps.Create("ErrorCode", "VIDEO_ENCODING_FAILED").With("InputName", LogProps.FileName(filePath)).With("Retryable", retryable));
        results.Add(runErr);
        return ExecutionResult.FromException(
            context,
            ex,
            results,
            errorCode: "video-encoding-exception",
            outputFile: _finalOutputFileForCleanup,
            outputExists: !string.IsNullOrEmpty(_finalOutputFileForCleanup) && File.Exists(_finalOutputFileForCleanup),
            cleanupState: CleanupState.Completed);
    }

    /// <summary>
    /// Зондирует структуру исходного файла и возвращает сбой, если анализ не удался.
    /// </summary>
    private async Task<(MediaStructure? Structure, ExecutionResult? Failure)> ProbeStructureAsync(
        string filePath,
        int fileIndex,
        int totalCount,
        ScriptProgressCallback progressCallback,
        List<string> results,
        ExecutionContext context,
        CancellationToken cancellationToken)
    {
        MediaStructure? structure;
        try
        {
            structure = await _mediaProbeService.ProbeAsync(filePath, cancellationToken);
        }
        catch (Exception ex)
        {
            string probeErr = $"❌ Ошибка анализа метаданных файла: {ex.Message}";
            _logService.Write("script.video_encoding.probe_failed", LogLevel.Warning, LogStatus.PartiallySucceeded, $"Зондирование файла '{LogProps.FileName(filePath)}' не завершено, кодирование продолжится с начальными параметрами", ex, Name, properties: LogProps.Create("ErrorCode", "PROBE_FAILED").With("InputName", LogProps.FileName(filePath)));
            progressCallback(fileIndex, totalCount, "Ошибка ffprobe", 0.0);
            results.Add(probeErr);
            return (null, ExecutionResult.FromException(
                context,
                ex,
                results,
                errorCode: "probe-failed",
                cleanupState: CleanupState.NotStarted));
        }

        if (structure == null)
        {
            string err = $"❌ ОШИБКА анализа: {Path.GetFileName(filePath)}";
            _logService.Write("script.video_encoding.failed", LogLevel.Error, LogStatus.Failed, err, source: Name, properties: LogProps.Create("ErrorCode", "VIDEO_ENCODING_FAILED").With("InputName", LogProps.FileName(filePath)).With("Retryable", true));
            progressCallback(fileIndex, totalCount, "Ошибка ffprobe", 0.0);
            results.Add(err);
            return (null, ExecutionResult.Failed(
                context,
                results,
                errorCode: "probe-empty",
                retryable: true));
        }

        return (structure, null);
    }

    /// <summary>
    /// Создаёт временный каталог для извлечения ресурсов (шрифты, субтитры).
    /// </summary>
    private (string TempDir, ExecutionResult? Failure) CreateWorkDirectory(
        List<string> results,
        ExecutionContext context)
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "vproc_" + Path.GetRandomFileName().Substring(0, 8));
        try
        {
            Directory.CreateDirectory(tempDir);
        }
        catch (Exception ex)
        {
            _logService.Write("script.video_encoding.temp_dir_failed", LogLevel.Error, LogStatus.Failed, "Временный каталог для встраивания дорожек не создан", ex, Name, properties: LogProps.Create("ErrorCode", "TEMP_DIR_FAILED").With("CleanupState", "NotStarted"));
            results.Add("Ошибка создания временной папки");
            return (tempDir, ExecutionResult.FromException(
                context,
                ex,
                results,
                errorCode: "temporary-directory-failed",
                cleanupState: CleanupState.NotStarted));
        }
        return (tempDir, null);
    }

    /// <summary>
    /// Извлекает встроенные шрифты во временный каталог.
    /// </summary>
    private async Task ExtractFontsAsync(
        string filePath,
        MediaStructure structure,
        string tempFontsDir,
        int fileIndex,
        int totalCount,
        ScriptProgressCallback progressCallback)
    {
        var fontAttachments = structure.GetFontAttachments();
        int fontCount = 0;
        if (fontAttachments.Count > 0)
        {
            progressCallback(fileIndex, totalCount, "Извлечение шрифтов...", 0.0);

            string inputExt = Path.GetExtension(filePath).ToLowerInvariant();
            bool isMkv = inputExt.Equals(".mkv", StringComparison.OrdinalIgnoreCase) || inputExt.Equals(".mka", StringComparison.OrdinalIgnoreCase);

            var fontRequests = new List<(int StreamIndex, string OutputPath)>();
            foreach (var font in fontAttachments)
            {
                int ffmpegAttachmentIndex = isMkv
                    ? structure.Tracks.Count + structure.Attachments.IndexOf(font)
                    : font.AttachmentId;

                fontRequests.Add((ffmpegAttachmentIndex, Path.Combine(tempFontsDir, font.FileName)));
            }

            var extractedSet = new HashSet<string>(
                await _ffmpegRunner.ExtractAttachmentsBatchAsync(filePath, fontRequests, CancellationToken),
                StringComparer.OrdinalIgnoreCase);

            foreach (var (ffmpegAttachmentIndex, outFontPath) in fontRequests)
            {
                if (IsCancelled) break;

                bool fSuccess = extractedSet.Contains(outFontPath) || (File.Exists(outFontPath) && new FileInfo(outFontPath).Length > 0);
                if (!fSuccess)
                {
                    ProcessResult attachResult = await _ffmpegRunner.ExtractAttachmentAsync(
                        filePath,
                        ffmpegAttachmentIndex,
                        outFontPath,
                        cancellationToken: CancellationToken);
                    fSuccess = (attachResult.IsSuccess && File.Exists(outFontPath)) || extractedSet.Contains(outFontPath);
                }

                if (fSuccess)
                {
                    fontCount++;
                }
            }
            _logService.Write("script.video_encoding.fonts_extracted", LogLevel.Debug, LogStatus.Succeeded, $"Встроенные шрифты извлечены во временный каталог, шрифтов: {fontCount}", source: Name, properties: LogProps.Create("Count", fontCount).With("InputName", LogProps.FileName(filePath)));
        }
    }

    /// <summary>
    /// Находит дорожку субтитров для вшивания: по ключевым словам, затем по настройке или вопросу пользователю.
    /// </summary>
    private async Task<MediaTrack?> SelectSubtitleTrackAsync(
        string filePath,
        MediaStructure structure,
        Dictionary<string, object> settings,
        int fileIndex,
        int totalCount,
        ScriptProgressCallback progressCallback)
    {
        var defaultSubKeywords = new List<Dictionary<string, object>>
        {
            new() { { "word", "Надписи" }, { "active", true } }
        };
        var subKeywords = GetSettingValue<List<Dictionary<string, object>>?>(settings, "sub_keywords", defaultSubKeywords) ?? defaultSubKeywords;
        var activeSubKeywords = subKeywords
            .Where(d => d.TryGetValue("active", out var act) && SafeGetBool(act))
            .Select(d => d.TryGetValue("word", out var w) ? SafeGetString(w)?.ToLowerInvariant() : null)
            .Where(w => w != null)
            .ToList();

        var subTracks = structure.GetSubtitleTracks();
        MediaTrack? targetSubTrack = null;

        // Сначала ищем по ключевым словам в названии трека
        if (activeSubKeywords.Count > 0)
        {
            foreach (var word in activeSubKeywords)
            {
                targetSubTrack = subTracks.FirstOrDefault(t => t.Name.ToLowerInvariant().Contains(word!));
                if (targetSubTrack != null) break;
            }
        }

        // Если по ключевым словам подходящих дорожек не найдено,
        // действуем строго в соответствии с выбранной настройкой sub_not_found_action.
        // Сравнение терпимо к регистру и пробелам, чтобы выбор «Спрашивать»
        // из сохранённых настроек всегда приводил к запросу.
        if (targetSubTrack == null)
        {
            string notFoundAction = GetSettingValue(settings, "sub_not_found_action", "Пропускать хардсаб");
            bool askMode = string.Equals(notFoundAction?.Trim(), "Спрашивать", StringComparison.OrdinalIgnoreCase);
            if (askMode && subTracks.Count > 0 && _dialogService != null)
            {
                _logService.Write(
                    "script.video_encoding.subtitles_prompt",
                    LogLevel.Info,
                    LogStatus.Running,
                    $"Надписи по ключевым словам не найдены для файла '{LogProps.FileName(filePath)}', запрашивается выбор дорожки у пользователя",
                    source: Name,
                    properties: LogProps.Create("InputName", LogProps.FileName(filePath)));

                progressCallback(fileIndex, totalCount, "Ожидание выбора субтитров...", 0.0);

                targetSubTrack = await _dialogService.ChooseSubtitleTrackAsync(Path.GetFileName(filePath), subTracks);

                if (targetSubTrack != null)
                {
                    _logService.Write(
                        "script.video_encoding.subtitles_chosen",
                        LogLevel.Info,
                        LogStatus.Succeeded,
                        $"Пользователь выбрал дорожку субтитров #{targetSubTrack.TrackId} для вшивания в '{LogProps.FileName(filePath)}'",
                        source: Name,
                        properties: LogProps.Create("Index", targetSubTrack.TrackId).With("InputName", LogProps.FileName(filePath)));
                }
                else
                {
                    _logService.Write(
                        "script.video_encoding.subtitles_prompt_skipped",
                        LogLevel.Info,
                        LogStatus.Skipped,
                        $"Пользователь пропустил выбор субтитров для '{LogProps.FileName(filePath)}', хардсаб не будет применен",
                        source: Name,
                        properties: LogProps.Create("InputName", LogProps.FileName(filePath)));
                }
            }
            else if (!askMode)
            {
                _logService.Write(
                    "script.video_encoding.subtitles_not_found_skipped",
                    LogLevel.Info,
                    LogStatus.Skipped,
                    $"Надписи по ключевым словам не найдены для файла '{LogProps.FileName(filePath)}', хардсаб пропущен",
                    source: Name,
                    properties: LogProps.Create("InputName", LogProps.FileName(filePath)).With("Value", notFoundAction));
            }
            else if (subTracks.Count == 0)
            {
                _logService.Write(
                    "script.video_encoding.subtitles_not_found_skipped",
                    LogLevel.Info,
                    LogStatus.Skipped,
                    $"В файле '{LogProps.FileName(filePath)}' нет дорожек субтитров, спрашивать не о чем: хардсаб пропущен",
                    source: Name,
                    properties: LogProps.Create("InputName", LogProps.FileName(filePath)).With("Count", 0).With("Value", notFoundAction));
            }
            else
            {
                _logService.Write(
                    "script.video_encoding.subtitles_prompt_unavailable",
                    LogLevel.Warning,
                    LogStatus.Skipped,
                    $"Выбор дорожки субтитров для файла '{LogProps.FileName(filePath)}' недоступен: служба диалогов не подключена, хардсаб пропущен",
                    source: Name,
                    properties: LogProps.Create("ErrorCode", "DIALOG_UNAVAILABLE").With("InputName", LogProps.FileName(filePath)).With("Value", notFoundAction));
            }
        }
        return targetSubTrack;
    }

    /// <summary>
    /// Извлекает выбранную дорожку субтитров во временный файл и чистит теги оформления.
    /// Возвращает путь к временному файлу субтитров или null, если извлечь не удалось.
    /// </summary>
    private async Task<string?> ExtractBurnInSubtitlesAsync(
        string filePath,
        MediaStructure structure,
        Dictionary<string, object> settings,
        string tempDir,
        MediaTrack targetSubTrack,
        int fileIndex,
        int totalCount,
        ScriptProgressCallback progressCallback)
    {
        var subTracks = structure.GetSubtitleTracks();
        int relSubIdx = subTracks.ToList().IndexOf(targetSubTrack);
        string? tempSubFile = Path.Combine(tempDir, $"subs_{DateTime.Now.Ticks}.ass");

        progressCallback(fileIndex, totalCount, "Извлечение субтитров...", 0.0);
        _logService.Write("script.video_encoding.subtitles_extracted", LogLevel.Debug, LogStatus.Running, $"Субтитры #{targetSubTrack.TrackId} (относительный индекс {relSubIdx}) извлекаются во временный файл", source: Name, properties: LogProps.Create("Index", targetSubTrack.TrackId).With("Tool", "ffmpeg"));
        ProcessResult subtitleResult = await _ffmpegRunner.ExtractSubtitleAsync(
            filePath,
            relSubIdx,
            tempSubFile,
            relative: true,
            cancellationToken: CancellationToken);
        bool extSubSuccess = subtitleResult.IsSuccess;

        if (extSubSuccess && File.Exists(tempSubFile))
        {
            ApplySubtitleTagCleanup(tempSubFile, settings, filePath);
        }
        else
        {
            tempSubFile = null;
            _logService.Write("script.video_encoding.subtitles_skipped", LogLevel.Warning, LogStatus.PartiallySucceeded, "Субтитры для вшивания не извлечены, кодирование продолжится без них", source: Name, properties: LogProps.Create("ErrorCode", "SUBTITLES_EXTRACT_FAILED").With("InputName", LogProps.FileName(filePath)));
        }
        return tempSubFile;
    }

    /// <summary>
    /// Удаляет из извлечённых субтитров строки с нежелательными тегами оформления.
    /// </summary>
    private void ApplySubtitleTagCleanup(
        string tempSubFile,
        Dictionary<string, object> settings,
        string filePath)
    {
        // Очистка субтитров от нежелательных тегов оформления
        var stripKeywords = GetSettingValue<List<Dictionary<string, object>>?>(settings, "strip_keywords", null);
        var activeStrip = stripKeywords?
            .Where(d => d.TryGetValue("active", out var act) && SafeGetBool(act))
            .Select(d => d.TryGetValue("word", out var w) ? SafeGetString(w) : null)
            .Where(w => w != null)
            .ToList() ?? new List<string?>();

        if (activeStrip.Count > 0)
        {
            var lines = File.ReadAllLines(tempSubFile, System.Text.Encoding.UTF8);
            var cleanLines = new List<string>();
            int removedCount = 0;

            foreach (var line in lines)
            {
                bool shouldStrip = activeStrip.Any(word => line.Contains(word!));
                if (shouldStrip)
                {
                    removedCount++;
                    continue;
                }
                cleanLines.Add(line);
            }

            if (removedCount > 0)
            {
                File.WriteAllLines(tempSubFile, cleanLines, new System.Text.UTF8Encoding(false));
                _logService.Write("subtitle.cleanup.applied", LogLevel.Debug, LogStatus.Succeeded, $"Очистка субтитров: удалено строк оформления {removedCount}", source: Name, properties: LogProps.Create("Count", removedCount).With("InputName", LogProps.FileName(filePath)));
            }
        }
    }

    /// <summary>
    /// Выбирает аудиодорожку по языковым приоритетам и возвращает её относительный индекс.
    /// </summary>
    private int SelectAudioTrackIndex(
        Dictionary<string, object> settings,
        MediaStructure structure)
    {
        var audioLangPriority = GetSettingValue<List<Dictionary<string, object>>?>(settings, "audio_lang_priority", null);
        var activeLangs = audioLangPriority?
            .Where(d => d.TryGetValue("active", out var act) && SafeGetBool(act))
            .Select(d => d.TryGetValue("word", out var w) ? SafeGetString(w)?.ToLowerInvariant().Trim() : null)
            .Where(w => w != null)
            .ToList() ?? new List<string?>();

        var audioTracks = structure.GetAudioTracks();
        MediaTrack? bestAudio = null;

        if (activeLangs.Count > 0)
        {
            foreach (var lang in activeLangs)
            {
                bestAudio = audioTracks.FirstOrDefault(t =>
                {
                    string normTrack = AppConstants.NormalizeLanguage(t.Language);
                    string normLang = AppConstants.NormalizeLanguage(lang!);
                    return normTrack.Equals(normLang, StringComparison.OrdinalIgnoreCase) ||
                           normTrack.Contains(normLang, StringComparison.OrdinalIgnoreCase) ||
                           normLang.Contains(normTrack, StringComparison.OrdinalIgnoreCase);
                });

                if (bestAudio != null) break;
            }
        }

        if (bestAudio == null)
        {
            bestAudio = audioTracks.FirstOrDefault(t => t.IsDefault || t.IsForced);
        }

        if (bestAudio == null)
        {
            bestAudio = audioTracks.FirstOrDefault();
        }

        int relAudioIdx = bestAudio != null ? audioTracks.ToList().IndexOf(bestAudio) : 0;
        if (bestAudio != null)
        {
            _logService.Write("script.video_encoding.audio_selected", LogLevel.Debug, LogStatus.Succeeded, $"Выбрана аудиодорожка #{bestAudio.TrackId} (относительный индекс {relAudioIdx}, язык {LogRedactor.CompactSafeToken(bestAudio.Language)})", source: Name, properties: LogProps.Create("Index", bestAudio.TrackId).With("Language", LogRedactor.CompactSafeToken(bestAudio.Language)));
        }
        return relAudioIdx;
    }

    /// <summary>
    /// Вычисляет итоговый путь файла и нормализует расширение контейнера.
    /// </summary>
    private (string FinalOutputFile, string ContainerExtension) ResolveFinalOutputPath(
        string filePath,
        string? outputPath,
        Dictionary<string, object> settings)
    {
        string targetDir = string.IsNullOrEmpty(outputPath)
            ? Path.GetDirectoryName(filePath) ?? AppContext.BaseDirectory
            : outputPath;

        string containerExt = GetSettingValue(settings, "output_container", ".mkv");
        if (!containerExt.StartsWith(".")) containerExt = "." + containerExt;

        string stem = Path.GetFileNameWithoutExtension(filePath);
        string targetFile = Path.Combine(targetDir, $"{stem}{containerExt}");
        string finalOutputFile = GetSafeOutputPath(filePath, targetFile, settings);

        return (finalOutputFile, containerExt);
    }

    /// <summary>
    /// Выбирает энкодер по настройке (с фолбэком NVENC → CPU) и собирает общий контекст кодирования.
    /// </summary>
    private (IVideoEncoder Encoder, KTools_App.Encoders.EncoderSharedContext Context) ResolveVideoEncoder(
        Dictionary<string, object> settings,
        string containerExt)
    {
        string encoderId = GetSettingValue(settings, "encoder", "cpu");
        // Миграция сохранённых конфигураций времён отдельного X265Encoder:
        // старый идентификатор молча трактуется как CPU с кодеком HEVC по умолчанию,
        // все прежние настройки x265_* продолжают применяться без изменений.
        if (encoderId.Equals("x265", StringComparison.OrdinalIgnoreCase))
        {
            encoderId = "cpu";
        }
        bool force10Bit = GetSettingValue(settings, "force_10bit", false);
        bool lossless = GetSettingValue(settings, "lossless", false);

        var encoderInstance = _encoderRegistry.GetEncoderById(encoderId)
            ?? _encoderRegistry.GetAvailableEncoders().FirstOrDefault(e => e.DisplayName == encoderId);

        if (encoderInstance == null)
        {
            // Фолбэк: очередь с encoder=nvenc на машине без NVENC кодируется программным CPU,
            // а не роняет задачу. Предупреждение фиксируется в журнале.
            if (encoderId.Equals("nvenc", StringComparison.OrdinalIgnoreCase))
            {
                encoderInstance = _encoderRegistry.GetEncoderById("cpu")
                    ?? _encoderRegistry.GetAvailableEncoders().FirstOrDefault(e => e.DisplayName == "CPU");
            }

            if (encoderInstance == null)
            {
                throw new InvalidOperationException($"Энкодер '{encoderId}' не найден или не поддерживается оборудованием.");
            }

            _logService.Write(
                "script.video_encoding.encoder_fallback",
                LogLevel.Warning,
                LogStatus.PartiallySucceeded,
                $"Аппаратный энкодер '{encoderId}' недоступен на текущем оборудовании, кодирование продолжится программным энкодером CPU",
                source: Name,
                properties: LogProps.Create("ErrorCode", "ENCODER_FALLBACK_CPU").With("Value", "cpu"));
        }

        // Активный кодек пробрасываем из настройки того энкодера, который реально выбран:
        // иначе NVENC всегда получал бы пустое имя и резолвился в HEVC-дефолт.
        string codecKey = encoderInstance.StableId.Equals("nvenc", StringComparison.OrdinalIgnoreCase)
            ? NvencEncoder.CodecSettingKey
            : CpuEncoder.CodecSettingKey;

        var encoderContext = new KTools_App.Encoders.EncoderSharedContext(
            IsLossless: lossless,
            Force10Bit: force10Bit,
            ContainerExtension: containerExt,
            CodecName: GetSettingValue(settings, codecKey, string.Empty)
        );
        return (encoderInstance, encoderContext);
    }

    /// <summary>
    /// Добавляет к аргументам FFmpeg параметры аудиокодека.
    /// </summary>
    private void AddAudioArguments(
        List<string> ffmpegArgs,
        Dictionary<string, object> settings)
    {
        string audioCodec = GetSettingValue(settings, "audio_codec", "copy");
        ffmpegArgs.AddRange(new[] { "-c:a", audioCodec });

        if (audioCodec != "copy")
        {
            ffmpegArgs.AddRange(new[] { "-b:a", GetSettingValue(settings, "audio_bitrate", "320k") });
            string ac = GetSettingValue(settings, "audio_channels", "Original");
            if (ac == "2")
            {
                // Даунмикс в стерео с коэффициентами HandBrake (обход rematrix_maxval)
                ffmpegArgs.AddRange(new[] { "-af", AppConstants.FFmpegAudio.StereoDownmixPanFilter });
            }
            else if (ac != "Original")
            {
                ffmpegArgs.AddRange(new[] { "-ac", ac });
            }
        }
    }

    /// <summary>
    /// Собирает цепочку видеофильтров: хардсаб, кадрирование, масштабирование.
    /// Возвращает цепочку и, если масштабирование ушло на GPU, строку GPU-фильтра
    /// и CPU-альтернативу для отката (иначе оба null).
    /// </summary>
    private async Task<(List<string> VideoFilters, string? GpuResizeFilter, string? GpuResizeCpuFilter)> BuildVideoFiltersAsync(
        string filePath,
        Dictionary<string, object> settings,
        MediaStructure structure,
        string? tempSubFile,
        string tempFontsDir,
        bool burnInSubtitles,
        IVideoEncoder encoderInstance,
        KTools_App.Encoders.EncoderSharedContext encoderContext,
        int fileIndex,
        int totalCount,
        ScriptProgressCallback progressCallback)
    {
        var videoFilters = new List<string>();
        string? gpuResizeFilter = null;
        string? gpuResizeCpuFilter = null;

        if (burnInSubtitles && tempSubFile != null && File.Exists(tempSubFile))
        {
            string escapedSubPath = EscapeFilterPath(tempSubFile);
            string escapedFontsDir = EscapeFilterPath(tempFontsDir);
            videoFilters.Add($"subtitles=filename='{escapedSubPath}':fontsdir='{escapedFontsDir}'");
        }

        // Исходное разрешение видеодорожки — общая база для кропа и скейла.
        // Все варианты выходного разрешения вычисляются от кадра после кропа, иначе от исходника.
        var videoTrackForFilters = structure.GetVideoTracks().FirstOrDefault();
        string sourceResForFilters = videoTrackForFilters?.Resolution ?? string.Empty;
        TryParseResolution(sourceResForFilters, out int baseSrcW, out int baseSrcH);
        int srcW = baseSrcW;
        int srcH = baseSrcH;
        string sourceRes = sourceResForFilters;

        (int CroppedWidth, int CroppedHeight, bool CropApplied) crop = await ApplyAutoCropAsync(
            filePath,
            settings,
            structure,
            srcW,
            srcH,
            sourceRes,
            videoFilters,
            fileIndex,
            totalCount,
            progressCallback);

        // В) Продолжение: масштабирование (AutoScale, приоритет 20) строго после кропа.
        // Базой расчёта служит разрешение после кропа, иначе исходное разрешение видеодорожки.
        // База умножается на коэффициент строго пропорционально, итог приводится к стандартному ряду.
        bool resizeEnabled = GetSettingValue(settings, "resize_enabled", false);
        if (resizeEnabled)
        {
            (gpuResizeFilter, gpuResizeCpuFilter) = ApplyAutoScale(
                filePath,
                settings,
                baseSrcW,
                baseSrcH,
                crop.CroppedWidth,
                crop.CroppedHeight,
                crop.CropApplied,
                sourceResForFilters,
                videoFilters,
                encoderInstance,
                encoderContext);
        }

        return (videoFilters, gpuResizeFilter, gpuResizeCpuFilter);
    }

    /// <summary>
    /// Применяет кадрирование по данным автокропа и возвращает итоговый размер кадра.
    /// </summary>
    private async Task<(int CroppedWidth, int CroppedHeight, bool CropApplied)> ApplyAutoCropAsync(
        string filePath,
        Dictionary<string, object> settings,
        MediaStructure structure,
        int srcW,
        int srcH,
        string sourceRes,
        List<string> videoFilters,
        int fileIndex,
        int totalCount,
        ScriptProgressCallback progressCallback)
    {
        // Итог кропа (приоритет 10) — база для скейла (приоритет 20).
        int croppedW = 0;
        int croppedH = 0;
        bool cropApplied = false;

        if (!GetSettingValue(settings, "autocrop_enabled", false))
        {
            return (croppedW, croppedH, cropApplied);
        }

        // Повторное зондирование не запускаем: пригодный кэш фонового превью переиспользуется,
        // иначе детектирование выполняется общим методом и складывается в кэш для превью.
        string cropFingerprint = BuildCropFingerprint(settings);
        CropDetectionResult cropResult;
        if (TryGetCachedCrop(filePath, cropFingerprint, out CropPreviewEntry? cachedCrop) && cachedCrop != null)
        {
            cropResult = new CropDetectionResult(cachedCrop.Applied, cachedCrop.Width, cachedCrop.Height, cachedCrop.Filter);
        }
        else
        {
            cropResult = await DetectCropMultiPointAsync(
                filePath,
                settings,
                srcW,
                srcH,
                structure.Duration,
                progressCallback,
                fileIndex,
                totalCount,
                CancellationToken);
            StoreCropCache(filePath, cropFingerprint, cropResult);
        }

        if (cropResult is { Applied: true, Filter: not null })
        {
            videoFilters.Add(cropResult.Filter);
            croppedW = cropResult.Width;
            croppedH = cropResult.Height;
            cropApplied = true;

            string cropBadgeText = !string.IsNullOrEmpty(sourceRes)
                ? $"{sourceRes} ➔ {cropResult.Width}x{cropResult.Height}"
                : $"{cropResult.Width}x{cropResult.Height}";

            var queueItem = FilesQueue.FirstOrDefault(f =>
                f.FilePath.Equals(filePath, StringComparison.OrdinalIgnoreCase));
            if (queueItem != null)
            {
                queueItem.CropBadgeText = cropBadgeText;
                _logService.Write("crop.badge.updated", LogLevel.Debug, LogStatus.Changed, $"Бейдж кадрирования обновлён для '{LogProps.FileName(filePath)}': {cropBadgeText}", source: Name, properties: LogProps.Create("InputName", LogProps.FileName(filePath)));
            }
        }

        return (croppedW, croppedH, cropApplied);
    }

    /// <summary>
    /// Добавляет фильтр масштабирования и обновляет бейдж разрешения в очереди.
    /// На пустой пре-цепочке при пройденной пробе scale_cuda и GPU-энкодере ресайз
    /// уходит на GPU; возвращает строку GPU-фильтра и CPU-альтернативу для отката
    /// (оба null, если применён CPU-фильтр или ресайз пропущен).
    /// </summary>
    private (string? GpuResizeFilter, string? CpuFallbackFilter) ApplyAutoScale(
        string filePath,
        Dictionary<string, object> settings,
        int baseSrcW,
        int baseSrcH,
        int croppedW,
        int croppedH,
        bool cropApplied,
        string sourceResForFilters,
        List<string> videoFilters,
        IVideoEncoder encoderInstance,
        KTools_App.Encoders.EncoderSharedContext encoderContext)
    {
        string resizeFactorText = GetFactorText(settings, "resize_factor", "0.5");
        string resizeAlgorithm = GetSettingValue(settings, "resize_algorithm", "lanczos") ?? "lanczos";
        bool allowUpscale = GetSettingValue(settings, "resize_allow_upscale", false);

        if (!string.Equals(resizeAlgorithm, "lanczos", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(resizeAlgorithm, "bicubic", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(resizeAlgorithm, "bilinear", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(resizeAlgorithm, "spline", StringComparison.OrdinalIgnoreCase))
        {
            resizeAlgorithm = "lanczos";
        }

        int effBaseW = cropApplied ? croppedW : baseSrcW;
        int effBaseH = cropApplied ? croppedH : baseSrcH;

        bool computed = TryComputeScaleTarget(effBaseW, effBaseH, resizeFactorText, out int targetW, out int targetH, out string skipReason);
        if (computed && !allowUpscale && (targetW > effBaseW || targetH > effBaseH))
        {
            computed = false;
            skipReason = "UpscaleDenied";
        }

        if (computed)
        {
            string cpuScaleFilter = BuildScaleFilter(targetW, targetH, resizeAlgorithm);
            // GPU-ресайз допустим только на пустой пре-цепочке: subtitles и crop — CPU-фильтры
            // и уронят cuda-кадр. Нужны пройденная проба scale_cuda и GPU-фильтр от энкодера.
            string? gpuScaleFilter = null;
            if (videoFilters.Count == 0 && _encoderRegistry.IsGpuFormatConversionSupported)
            {
                gpuScaleFilter = encoderInstance.GetGpuResizeFilter(settings, encoderContext, targetW, targetH, resizeAlgorithm);
            }

            string scaleFilter = gpuScaleFilter ?? cpuScaleFilter;
            videoFilters.Add(scaleFilter);
            if (gpuScaleFilter != null)
            {
                // Одно событие на ресайз: scale.applied при GPU-пути не пишется.
                _logService.Write("scale_cuda.resize_applied", LogLevel.Debug, LogStatus.Succeeded, $"Изменение разрешения выполняется на GPU: '{gpuScaleFilter}'", source: Name, properties: LogProps.Create("Value", gpuScaleFilter).With("Tool", "ffmpeg"));
            }
            else
            {
                _logService.Write("scale.applied", LogLevel.Info, LogStatus.Succeeded, $"Масштабирование применено: {effBaseW}x{effBaseH} ➔ {targetW}x{targetH} (алгоритм {resizeAlgorithm})", source: Name, properties: LogProps.Create("Resolution", $"{targetW}x{targetH}").With("Value", scaleFilter).With("Mode", "factor"));
            }

            var scaleQueueItem = FilesQueue.FirstOrDefault(f =>
                f.FilePath.Equals(filePath, StringComparison.OrdinalIgnoreCase));
            if (scaleQueueItem != null)
            {
                if (cropApplied && !string.IsNullOrEmpty(scaleQueueItem.CropBadgeText))
                {
                    scaleQueueItem.CropBadgeText += $" ➔ {targetW}x{targetH}";
                }
                else
                {
                    scaleQueueItem.CropBadgeText = !string.IsNullOrEmpty(sourceResForFilters)
                        ? $"{sourceResForFilters} ➔ {targetW}x{targetH}"
                        : $"{targetW}x{targetH}";
                }
            }

            return gpuScaleFilter != null ? (gpuScaleFilter, cpuScaleFilter) : (null, null);
        }
        else
        {
            string skipMessage = skipReason switch
            {
                "ResolutionUnknown" => "Масштабирование пропущено: не удалось определить разрешение исходного видео",
                "UpscaleDenied" => $"Масштабирование пропущено: целевое разрешение больше текущего {effBaseW}x{effBaseH}, а увеличение запрещено настройкой",
                "TargetEqualsSource" => "Масштабирование пропущено: целевое разрешение совпадает с текущим",
                "InvalidTarget" => "Масштабирование пропущено: задано некорректное целевое разрешение",
                "InvalidFactor" => "Масштабирование пропущено: задан некорректный коэффициент масштаба",
                _ => "Масштабирование пропущено: целевое разрешение не вычислено"
            };
            string baseResolutionText = effBaseW > 0 && effBaseH > 0 ? $"{effBaseW}x{effBaseH}" : "unknown";
            _logService.Write("scale.skipped", LogLevel.Debug, LogStatus.Skipped, skipMessage, source: Name, properties: LogProps.Create("Reason", skipReason).With("Resolution", baseResolutionText).With("Value", resizeFactorText));
            return (null, null);
        }
    }

    /// <summary>
    /// Подменяет программный -pix_fmt фильтром scale_cuda, если он поддержан и цепочка фильтров пуста.
    /// </summary>
    private (bool GpuFormatUsed, string? GpuFormatFilter) ApplyGpuFormatConversion(
        List<string> ffmpegArgs,
        List<string> videoFilters,
        Dictionary<string, object> settings,
        IVideoEncoder encoderInstance,
        KTools_App.Encoders.EncoderSharedContext encoderContext)
    {
        // ГПУ-конвертация пиксельного формата (например, 8→10 бит через scale_cuda):
        // только когда цепочка пуста — кроп, ресайз и субтитры всё равно стаскивают
        // кадр на CPU, и там конвертация уже идёт в том же проходе бесплатно.
        // Проба scale_cuda не пройдена — действует прежний CPU-путь через -pix_fmt.
        // Важно: -pix_fmt при GPU-пути убирается — иначе ffmpeg добавляет в конец
        // программный format-фильтр и склейка cuda→CPU падает на инициализации.
        // Декодеру приказывается держать кадры на GPU (-hwaccel_output_format cuda),
        // иначе вход фильтра получит уже скачанный кадр и тоже упадёт.
        bool gpuFormatUsed = false;
        string? gpuFormatFilter = null;
        if (videoFilters.Count == 0 && _encoderRegistry.IsGpuFormatConversionSupported)
        {
            gpuFormatFilter = encoderInstance.GetGpuFormatFilter(settings, encoderContext);
        }
        if (!string.IsNullOrEmpty(gpuFormatFilter))
        {
            RemovePixFmtArgument(ffmpegArgs);
            ffmpegArgs.Add("-vf");
            ffmpegArgs.Add(gpuFormatFilter);
            gpuFormatUsed = true;
            _logService.Write("scale_cuda.applied", LogLevel.Debug, LogStatus.Succeeded, $"Конвертация пиксельного формата выполняется на GPU: '{gpuFormatFilter}'", source: Name, properties: LogProps.Create("Value", gpuFormatFilter).With("Tool", "ffmpeg"));
        }
        return (gpuFormatUsed, gpuFormatFilter);
    }

    /// <summary>
    /// Убирает явный -pix_fmt из аргументов FFmpeg при GPU-пути:
    /// иначе ffmpeg добавит хвостовой программный format-фильтр и склейка cuda→CPU упадёт.
    /// </summary>
    private static void RemovePixFmtArgument(List<string> ffmpegArgs)
    {
        int pixFmtIndex = ffmpegArgs.IndexOf("-pix_fmt");
        if (pixFmtIndex >= 0 && pixFmtIndex + 1 < ffmpegArgs.Count)
        {
            ffmpegArgs.RemoveRange(pixFmtIndex, 2);
        }
    }

    /// <summary>
    /// Добавляет маппинг дорожек, тег контейнера и флаги общих параметров.
    /// </summary>
    private void AddMappingAndContainerArguments(
        List<string> ffmpegArgs,
        int relAudioIdx,
        string containerExt,
        Dictionary<string, object> settings,
        IVideoEncoder encoderInstance,
        KTools_App.Encoders.EncoderSharedContext encoderContext)
    {
        ffmpegArgs.AddRange(new[] {
            "-map", "0:v:0",
            "-map", $"0:a:{relAudioIdx}?"
        });

        var containerTag = encoderInstance.GetContainerTag(settings, encoderContext);
        if (!string.IsNullOrEmpty(containerTag))
        {
            ffmpegArgs.AddRange(new[] { "-tag:v", containerTag });
        }

        if (containerExt.Equals(".mp4", StringComparison.OrdinalIgnoreCase))
        {
            ffmpegArgs.AddRange(new[] { "-movflags", "+faststart" });
        }

        ffmpegArgs.AddRange(new[] {
            "-map_metadata", "-1"
        });
    }

    /// <summary>
    /// Запускает FFmpeg и при падении GPU-фильтра один раз повторяет прогон CPU-путём.
    /// gpuCpuFallbackFilter не null для GPU-ресайза (CPU-аналог фильтра scale=...),
    /// null для GPU-конвертации формата (откат снимает -vf целиком).
    /// </summary>
    private async Task<ProcessResult?> RunEncoderAsync(
        string filePath,
        string finalOutputFile,
        List<string> ffmpegArgs,
        bool overwrite,
        MediaStructure structure,
        bool gpuFilterUsed,
        string? gpuFilter,
        string? gpuCpuFallbackFilter,
        IVideoEncoder encoderInstance,
        KTools_App.Encoders.EncoderSharedContext encoderContext,
        ScriptProgressCallback progressCallback,
        int fileIndex,
        int totalCount)
    {
        // Д) Аппаратное декодирование на входе.
        // При GPU-фильтре (конвертация или ресайз) кадры обязаны оставаться на GPU
        // до самого энкодера, иначе scale_cuda получит скачанный кадр и упадёт на инициализации.
        var inputArgs = await encoderInstance.BuildInputArgumentsAsync(structure, CancellationToken);
        if (gpuFilterUsed)
        {
            inputArgs.AddRange(new[] { "-hwaccel_output_format", "cuda" });
        }

        _logService.Write("script.video_encoding.ffmpeg_started", LogLevel.Debug, LogStatus.Running, $"Запущен FFmpeg для кодирования видео '{LogProps.FileName(filePath)}' -> '{LogProps.FileName(finalOutputFile)}'", source: Name, properties: LogProps.Create("Tool", "ffmpeg").With("InputName", LogProps.FileName(filePath)).With("OutputName", LogProps.FileName(finalOutputFile)));
        progressCallback(fileIndex, totalCount, "Кодирование видео...", 0.0);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken);

        ProcessResult? success = null;
        try
        {
            success = await _ffmpegRunner.RunAsync(
                inputPath: filePath,
                outputPath: finalOutputFile,
                extraArgs: ffmpegArgs,
                inputArgs: inputArgs.Count > 0 ? inputArgs : null,
                overwrite: overwrite,
                totalDuration: structure.Duration,
                onProgress: progress =>
                {
                    string msg = $"Кодирование | {progress.Percent:F1}%";
                    if (progress.Fps.HasValue) msg += $" | FPS: {Convert.ToInt32(progress.Fps.Value)}";
                    if (!string.IsNullOrEmpty(progress.Bitrate)) msg += $" | {progress.Bitrate}";
                    if (progress.Speed.HasValue) msg += $" | Скорость: {progress.Speed.Value:F1}x";
                    if (!string.IsNullOrEmpty(progress.Eta)) msg += $" | ETA: {progress.Eta}";

                    progressCallback(fileIndex, totalCount, msg, progress.Percent, progress.Fps, progress.Bitrate);
                },
                cancellationToken: cts.Token
            );
        }
        finally
        {
        }

        // Рантайм-фолбэк: GPU-фильтр падает на этапе инициализации, если декодер
        // отдал кадры из системной памяти (экзотический кодек без NVDEC).
        // Падение быстрое (ни одного кадра), поэтому повтор тем же CPU-путём
        // через -pix_fmt безопасен и выполняется ровно один раз.
        if (!IsCancelled && gpuFilterUsed && success?.IsSuccess != true
            && success?.OutputTail?.Contains("scale_cuda", StringComparison.OrdinalIgnoreCase) == true)
        {
            int vfIndex = ffmpegArgs.IndexOf("-vf");
            if (gpuCpuFallbackFilter != null)
            {
                // GPU-ресайз: в -vf подменяем GPU-фильтр на CPU-аналог scale=W:H:flags=...
                if (vfIndex >= 0 && vfIndex + 1 < ffmpegArgs.Count)
                {
                    ffmpegArgs[vfIndex + 1] = gpuCpuFallbackFilter;
                }
                else
                {
                    ffmpegArgs.Add("-vf");
                    ffmpegArgs.Add(gpuCpuFallbackFilter);
                }
            }
            else
            {
                // GPU-конвертация формата: снимаем -vf целиком.
                if (vfIndex >= 0 && vfIndex + 1 < ffmpegArgs.Count)
                {
                    ffmpegArgs.RemoveRange(vfIndex, 2);
                }
            }
            // Возвращаем явный -pix_fmt: без него повтор закодировал бы в 8 бит,
            // молча нарушив запрошенный force_10bit.
            ffmpegArgs.AddRange(new[] { "-pix_fmt", encoderInstance.GetPixelFormat(encoderContext) });
            // Убираем и требование держать кадры на GPU: повтор идёт CPU-путём,
            // входной формат заново выберет сам декодер через авто-даунлоад.
            int hwOutIndex = inputArgs.IndexOf("-hwaccel_output_format");
            if (hwOutIndex >= 0 && hwOutIndex + 1 < inputArgs.Count)
            {
                inputArgs.RemoveRange(hwOutIndex, 2);
            }
            gpuFilterUsed = false;
            if (gpuCpuFallbackFilter != null)
            {
                _logService.Write("scale_cuda.resize_fallback_to_cpu", LogLevel.Warning, LogStatus.RetryScheduled, $"GPU-масштабирование отклонено декодером, повторяется CPU-фильтром: '{LogProps.FileName(filePath)}'", source: Name, properties: LogProps.Create("Reason", "ScaleCudaResizeInitFailed").With("Value", gpuFilter ?? string.Empty));
            }
            else
            {
                _logService.Write("scale_cuda.fallback_to_cpu", LogLevel.Warning, LogStatus.RetryScheduled, $"GPU-конвертация отклонена декодером, повторяется тем же CPU-путём: '{LogProps.FileName(filePath)}'", source: Name, properties: LogProps.Create("Reason", "ScaleCudaInitFailed").With("Value", gpuFilter ?? string.Empty));
            }
            progressCallback(fileIndex, totalCount, "Повтор CPU-путём...", 0.0);
            success = await _ffmpegRunner.RunAsync(
                inputPath: filePath,
                outputPath: finalOutputFile,
                extraArgs: ffmpegArgs,
                inputArgs: inputArgs.Count > 0 ? inputArgs : null,
                overwrite: overwrite,
                totalDuration: structure.Duration,
                onProgress: progress =>
                {
                    string msg = $"Кодирование | {progress.Percent:F1}%";
                    if (progress.Fps.HasValue) msg += $" | FPS: {Convert.ToInt32(progress.Fps.Value)}";
                    if (!string.IsNullOrEmpty(progress.Bitrate)) msg += $" | {progress.Bitrate}";
                    if (progress.Speed.HasValue) msg += $" | Скорость: {progress.Speed.Value:F1}x";
                    if (!string.IsNullOrEmpty(progress.Eta)) msg += $" | ETA: {progress.Eta}";

                    progressCallback(fileIndex, totalCount, msg, progress.Percent, progress.Fps, progress.Bitrate);
                },
                cancellationToken: cts.Token
            );
        }

        return success;
    }

    /// <summary>
    /// Фиксирует успех или сбой кодирования и при необходимости заменяет исходный файл результатом.
    /// Возвращает признаки «замена запрошена» и «исходник заменён».
    /// </summary>
    private async Task<(bool ReplaceRequested, bool SourceReplaced)> HandleEncodingOutcomeAsync(
        string filePath,
        string finalOutputFile,
        Dictionary<string, object> settings,
        string? outputPath,
        ProcessResult? success,
        ScriptProgressCallback progressCallback,
        int fileIndex,
        int totalCount,
        List<string> results)
    {
        if (success?.IsSuccess == true && File.Exists(finalOutputFile))
        {
            progressCallback(fileIndex, totalCount, "Завершено!", 100.0);
            string successMsg = $"✅ ОБРАБОТАНО: {Path.GetFileName(finalOutputFile)}";
            _logService.Write("script.video_encoding.completed", LogLevel.Info, LogStatus.Succeeded, successMsg, source: Name, properties: LogProps.Create("OutputName", LogProps.FileName(finalOutputFile)).With("Verified", true));
            results.Add(successMsg);

            bool overwriteSource = GetSettingValue(settings, "overwrite_source", false);
            if (overwriteSource && string.IsNullOrEmpty(outputPath))
            {
                return (true, await ReplaceSourceWithResultAsync(filePath, finalOutputFile, results));
            }
        }
        else
        {
            await CleanupFailedOutputFileAsync(finalOutputFile);
            string failMsg = $"❌ ОШИБКА кодирования файла: {Path.GetFileName(filePath)}";
            _logService.Write("script.video_encoding.failed", LogLevel.Error, LogStatus.Failed, failMsg, source: Name, properties: LogProps.Create("ErrorCode", "VIDEO_ENCODING_FAILED").With("InputName", LogProps.FileName(filePath)).With("Retryable", true));
            results.Add(failMsg);
        }

        return (false, false);
    }

    /// <summary>
    /// Формирует итоговый результат: успех, частичный успех, сбой или неудачную замену исходника.
    /// </summary>
    private ExecutionResult BuildFinalOutcome(
        string filePath,
        string? outputPath,
        Dictionary<string, object> settings,
        List<string> results,
        ExecutionContext context,
        bool sourceReplaced,
        bool replaceSourceRequested,
        bool? resultSucceeded,
        string? resultOutputFile)
    {
        bool finalOverwriteSource = GetSettingValue(settings, "overwrite_source", false) && string.IsNullOrEmpty(outputPath);
        if (sourceReplaced)
        {
            return ExecutionResult.Succeeded(
                context,
                results,
                outputFile: filePath,
                outputExists: File.Exists(filePath),
                cleanupState: CleanupState.Completed);
        }

        if (replaceSourceRequested || (finalOverwriteSource && resultSucceeded == true))
        {
            if (resultSucceeded != true)
            {
                return ExecutionResult.Failed(
                    context,
                    results,
                    errorCode: "output-missing",
                    outputFile: resultOutputFile,
                    outputExists: !string.IsNullOrEmpty(resultOutputFile) && File.Exists(resultOutputFile),
                    cleanupState: CleanupState.Completed);
            }

            string replacementFailMsg = $"❌ Исходный файл не заменён готовым результатом кодирования: '{Path.GetFileName(filePath)}', исходник сохранён";
            _logService.Write("script.source.replaced_failed", LogLevel.Error, LogStatus.PartiallySucceeded, replacementFailMsg, source: Name, properties: LogProps.Create("ErrorCode", "SOURCE_REPLACE_FAILED").With("InputName", LogProps.FileName(filePath)).With("CleanupState", "SourcePreserved"));
            bool sourceIntact = File.Exists(filePath);
            bool resultExists = !string.IsNullOrEmpty(resultOutputFile) && File.Exists(resultOutputFile);
            return sourceIntact
                ? ExecutionResult.PartiallySucceeded(
                    context,
                    results,
                    errorCode: "source-replacement-failed",
                    outputFile: resultOutputFile,
                    outputExists: resultExists,
                    cleanupState: CleanupState.Failed)
                : ExecutionResult.Failed(
                    context,
                    results,
                    errorCode: "source-replacement-failed",
                    outputFile: resultOutputFile,
                    outputExists: resultExists,
                    cleanupState: CleanupState.Failed);
        }

        string outputFile = resultOutputFile ?? filePath;
        bool outputReady = resultSucceeded == true && File.Exists(outputFile);
        if (outputReady)
        {
            return ExecutionResult.Succeeded(
                context,
                results,
                outputFile: outputFile,
                outputExists: true,
                cleanupState: CleanupState.NotRequired);
        }
        return ExecutionResult.Failed(
            context,
            results,
            errorCode: "output-missing",
            outputFile: outputFile,
            outputExists: File.Exists(outputFile),
            cleanupState: CleanupState.Completed);
    }

    /// <summary>
    /// Удаляет временный каталог кодирования и фиксирует сбой удаления в журнале.
    /// </summary>
    private void DeleteWorkDirectory(string tempDir)
    {
        try
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
        catch (Exception ex)
        {
            _logService.Write(
                "video_encoding.cleanup_failed",
                LogLevel.Warning,
                LogStatus.PartiallySucceeded,
                "Не удалось удалить временную папку кодирования",
                ex,
                "VideoEncodingScript",
                properties: new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["Stage"] = "cleanup",
                    ["CleanupState"] = "failed"
                });
        }
    }

    /// <summary>
    /// Разбирает строку разрешения вида «1920x1080» на ширину и высоту.
    /// Возвращает false при отсутствии или некорректности значения.
    /// Все комментарии выполнены исключительно на русском языке.
    /// </summary>
    private static bool TryParseResolution(string? resolution, out int width, out int height)
    {
        width = 0;
        height = 0;
        if (string.IsNullOrWhiteSpace(resolution))
        {
            return false;
        }

        var parts = resolution.Trim().ToLowerInvariant().Split('x');
        if (parts.Length != 2)
        {
            return false;
        }

        return int.TryParse(parts[0].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out width)
            && int.TryParse(parts[1].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out height)
            && width > 0 && height > 0;
    }

    /// <summary>
    /// Приводит размер стороны к чётному значению вниз (требование кодеков YUV420p).
    /// Минимум — 2 пикселя.
    /// </summary>
    private static int MakeEven(int value)
    {
        if (value < 2)
        {
            return 2;
        }

        return (value / 2) * 2;
    }

    /// <summary>
    /// Стандартный ряд высот кадра для приведения результата масштабирования.
    /// Итоговое разрешение всегда выбирается из этого ряда с сохранением пропорций.
    /// </summary>
    private static readonly int[] StandardScaleHeights = { 240, 360, 480, 720, 1080, 1440, 2160, 4320 };

    /// <summary>
    /// Приводит вычисленную высоту к ближайшей стандартной из ряда.
    /// При равном удалении выбирается меньшая высота во избежание лишнего апскейла.
    /// </summary>
    private static int SnapStandardHeight(int rawHeight)
    {
        int best = StandardScaleHeights[0];
        int bestDiff = Math.Abs(rawHeight - best);
        foreach (int candidate in StandardScaleHeights)
        {
            int diff = Math.Abs(rawHeight - candidate);
            if (diff < bestDiff || (diff == bestDiff && candidate < best))
            {
                best = candidate;
                bestDiff = diff;
            }
        }

        return best;
    }

    /// <summary>
    /// Вычисляет целевое разрешение масштабирования от базового (после кропа) кадра:
    /// база умножается на коэффициент строго пропорционально (без анаморфирования),
    /// высота приводится к ближайшей стандартной, ширина считается от неё с чётным округлением.
    /// Возвращает false с кодом причины пропуска: ResolutionUnknown, InvalidFactor,
    /// InvalidTarget, TargetEqualsSource.
    /// </summary>
    private static bool TryComputeScaleTarget(
        int baseW,
        int baseH,
        string factorText,
        out int targetW,
        out int targetH,
        out string skipReason)
    {
        targetW = 0;
        targetH = 0;
        skipReason = string.Empty;

        if (baseW <= 0 || baseH <= 0)
        {
            skipReason = "ResolutionUnknown";
            return false;
        }

        string normalized = (factorText ?? string.Empty).Trim().Replace(',', '.');
        if (!double.TryParse(normalized, NumberStyles.Float, CultureInfo.InvariantCulture, out double coef)
            || double.IsNaN(coef) || double.IsInfinity(coef) || coef <= 0)
        {
            skipReason = "InvalidFactor";
            return false;
        }

        // Строго пропорционально: высота приводится к ближайшей стандартной,
        // ширина вычисляется от неё по исходным пропорциям базы.
        targetH = MakeEven(SnapStandardHeight((int)Math.Round(baseH * coef)));
        targetW = MakeEven((int)Math.Round((double)baseW * targetH / baseH));

        if (targetW < 2 || targetH < 2)
        {
            skipReason = "InvalidTarget";
            return false;
        }

        if (targetW == baseW && targetH == baseH)
        {
            skipReason = "TargetEqualsSource";
            return false;
        }

        return true;
    }

    /// <summary>
    /// Строит канонический фильтр масштабирования с явным разрешением от базы после кропа.
    /// </summary>
    private static string BuildScaleFilter(int width, int height, string algorithm)
    {
        return $"scale={width}:{height}:flags={algorithm}";
    }

    /// <summary>
    /// Выполняет многоточечное зондирование чёрных полос и вычисляет итоговую область кадрирования.
    /// Общий метод для кодирования и фонового превью: обратный вызов прогресса необязателен.
    /// Возвращает признак применения, размеры кадра и готовый фильтр crop=W:H:X:Y.
    /// Все комментарии выполнены исключительно на русском языке.
    /// </summary>
    private async Task<CropDetectionResult> DetectCropMultiPointAsync(
        string filePath,
        Dictionary<string, object> settings,
        int srcW,
        int srcH,
        double duration,
        ScriptProgressCallback? progressCallback,
        int fileIndex,
        int totalCount,
        CancellationToken cancellationToken)
    {
        var detector = ReadCropDetectorSettings(settings);
        var probeOffsets = BuildProbeOffsets(duration, detector.ProbePoints);

        LogCropDetectorStarted(filePath, probeOffsets.Count, detector.CropMode);

        var probe = await ProbeCropPointsAsync(
            filePath,
            probeOffsets,
            detector,
            srcW,
            srcH,
            progressCallback,
            fileIndex,
            totalCount,
            cancellationToken);

        if (probe.SuccessfulProbes > 0 && probe.MaxRight > probe.MinX && probe.MaxBottom > probe.MinY)
        {
            if (probe.FullScreenDetectedInPoint)
            {
                _logService.Write("crop.detector.fullscreen_detected", LogLevel.Warning, LogStatus.Skipped, $"В контрольной точке {probe.FullScreenTimestamp:F1} с обнаружен полнокадровый фрагмент, кадрирование отменено во избежание обрезки полезного видеоряда", source: Name, properties: LogProps.Create("ErrorCode", "FULLSCREEN_CONTENT").With("InputName", LogProps.FileName(filePath)).With("DurationMs", probe.FullScreenTimestamp * 1000d));
                return new CropDetectionResult(false, 0, 0, null);
            }

            // Объединённая область покрывает весь кадр: чёрных полос нет, кропа нет.
            // Иначе normalize + isResolutionChanged ниже пропустили бы это как «без изменений»,
            // но лучше явно — один источник истины для «полного кадра».
            if (srcW > 0 && srcH > 0 && probe.MinX <= 0 && probe.MinY <= 0 && probe.MaxRight >= srcW && probe.MaxBottom >= srcH)
            {
                _logService.Write("crop.detector.not_required", LogLevel.Debug, LogStatus.Skipped, "Чёрные полосы не обнаружены или не требуют обрезки, разрешение сохранено", source: Name, properties: LogProps.Create("InputName", LogProps.FileName(filePath)).With("Reason", "NoCropNeeded"));
                return new CropDetectionResult(false, 0, 0, null);
            }

            (int cropW, int cropH, int cropX, int cropY) = NormalizeCropRect(
                probe.MinX,
                probe.MinY,
                probe.MaxRight,
                probe.MaxBottom,
                detector.CropRound,
                detector.Tolerance,
                srcW,
                srcH);

            bool isResolutionChanged = true;
            if (srcW > 0 && srcH > 0)
            {
                isResolutionChanged = cropX != 0 || cropY != 0 || cropW != srcW || cropH != srcH;
            }

            if (isResolutionChanged && cropW > 0 && cropH > 0)
            {
                return BuildCropAppliedResult(filePath, cropW, cropH, cropX, cropY);
            }

            _logService.Write("crop.detector.not_required", LogLevel.Debug, LogStatus.Skipped, "Чёрные полосы не обнаружены или не требуют обрезки, разрешение сохранено", source: Name, properties: LogProps.Create("InputName", LogProps.FileName(filePath)).With("Reason", "NoCropNeeded"));
            return new CropDetectionResult(false, 0, 0, null);
        }

        _logService.Write("crop.detector.indeterminate", LogLevel.Warning, LogStatus.PartiallySucceeded, "Детектор чёрных полос не определил параметры кадрирования ни в одной контрольной точке, применены исходные", source: Name, properties: LogProps.Create("ErrorCode", "CROP_INDETERMINATE").With("InputName", LogProps.FileName(filePath)));
        return new CropDetectionResult(false, 0, 0, null);
    }

    /// <summary>
    /// Читает параметры детектора чёрных полос из словаря настроек.
    /// </summary>
    private (double CropLimit, int CropRound, string CropMode, int ProbeFrames, int SkipFrames, int ResetFrames, int ProbePoints, int Tolerance) ReadCropDetectorSettings(Dictionary<string, object> settings)
    {
        double cropLimit = GetSettingValue(settings, "autocrop_limit", 0.094);
        int cropRound = GetSettingValue(settings, "autocrop_round", 2);
        string cropMode = GetSettingValue(settings, "autocrop_mode", "black");
        int probeFrames = GetSettingValue(settings, "autocrop_probe_frames", 25);
        int skipFrames = GetSettingValue(settings, "autocrop_skip_frames", 2);
        int resetFrames = GetSettingValue(settings, "autocrop_reset_frames", 0);
        int probePoints = GetSettingValue(settings, "autocrop_probe_points", 3);
        int tolerance = GetSettingValue(settings, "autocrop_tolerance", 16);

        return (cropLimit, cropRound, cropMode, probeFrames, skipFrames, resetFrames, probePoints, tolerance);
    }

    /// <summary>
    /// Вычисляет метки времени контрольных точек зондирования чёрных полос.
    /// </summary>
    private static List<double> BuildProbeOffsets(double duration, int probePoints)
    {
        var probeOffsets = new List<double>();

        if (duration <= 0 || duration < 5.0 || probePoints <= 1)
        {
            double singleOffset = duration > 0 ? duration / 2.0 : 0.0;
            probeOffsets.Add(singleOffset);
        }
        else
        {
            for (int i = 1; i <= probePoints; i++)
            {
                probeOffsets.Add(duration * i / (probePoints + 1));
            }
        }

        return probeOffsets;
    }

    /// <summary>
    /// Пишет в журнал событие запуска многоточечного детектора чёрных полос.
    /// </summary>
    private void LogCropDetectorStarted(string filePath, int probeCount, string cropMode)
    {
        _logService.Write("crop.detector.started", LogLevel.Debug, LogStatus.Running, $"Запущен многоточечный детектор чёрных полос для '{LogProps.FileName(filePath)}'", source: Name, properties: LogProps.Create("InputName", LogProps.FileName(filePath)).With("Count", probeCount).With("Mode", LogRedactor.CompactSafeToken(cropMode)));
    }

    /// <summary>
    /// Зондирует контрольные точки и объединяет найденные области кадрирования
    /// в единый прямоугольник: левый и верхний края — минимумы, правый и нижний — максимумы.
    /// </summary>
    private async Task<(int MinX, int MinY, int MaxRight, int MaxBottom, int SuccessfulProbes, bool FullScreenDetectedInPoint, double FullScreenTimestamp)> ProbeCropPointsAsync(
        string filePath,
        List<double> probeOffsets,
        (double CropLimit, int CropRound, string CropMode, int ProbeFrames, int SkipFrames, int ResetFrames, int ProbePoints, int Tolerance) detector,
        int srcW,
        int srcH,
        ScriptProgressCallback? progressCallback,
        int fileIndex,
        int totalCount,
        CancellationToken cancellationToken)
    {
        int minX = int.MaxValue;
        int minY = int.MaxValue;
        int maxRight = 0;
        int maxBottom = 0;
        int successfulProbes = 0;
        bool fullScreenDetectedInPoint = false;
        double fullScreenTimestamp = 0;

        for (int pIdx = 0; pIdx < probeOffsets.Count; pIdx++)
        {
            double seekSec = probeOffsets[pIdx];
            progressCallback?.Invoke(fileIndex, totalCount, $"Анализ черных полос (точка {pIdx + 1}/{probeOffsets.Count})...", 0.0);

            string? pointCrop = await _ffmpegRunner.DetectCropAsync(
                filePath,
                skipSeconds: seekSec,
                probeFrames: detector.ProbeFrames,
                limit: detector.CropLimit,
                round: detector.CropRound,
                skip: detector.SkipFrames,
                reset: detector.ResetFrames,
                mode: detector.CropMode,
                cancellationToken: cancellationToken
            );

            if (!string.IsNullOrWhiteSpace(pointCrop))
            {
                var parts = pointCrop.Split(':');
                if (parts.Length >= 4 &&
                    int.TryParse(parts[0], out int pW) &&
                    int.TryParse(parts[1], out int pH) &&
                    int.TryParse(parts[2], out int pX) &&
                    int.TryParse(parts[3], out int pY))
                {
                    successfulProbes++;
                    _logService.Write("crop.detector.point_sampled", LogLevel.Debug, LogStatus.Succeeded, $"Контрольная точка {pIdx + 1} из {probeOffsets.Count} ({seekSec * 1000d:0.###} мс): кадр {pW} px x{pH} px определён", source: Name, properties: LogProps.Create("Index", pIdx + 1).With("Count", probeOffsets.Count).With("Resolution", $"{pW}x{pH} px"));

                    // Полнокадровый фрагмент — только когда детектор сам дал
                    // полный размер кадра (x=y=0, w=srcW, h=srcH). Раньше условие
                    // срабатывало при любом pW >= srcW, даже при реальном кропе.
                    if (srcW > 0 && srcH > 0 && pX == 0 && pY == 0 && pW >= srcW && pH >= srcH)
                    {
                        fullScreenDetectedInPoint = true;
                        fullScreenTimestamp = seekSec;
                    }

                    if (pX < minX) minX = pX;
                    if (pY < minY) minY = pY;
                    if (pX + pW > maxRight) maxRight = pX + pW;
                    if (pY + pH > maxBottom) maxBottom = pY + pH;
                }
            }
            else
            {
                _logService.Write("crop.detector.point_empty", LogLevel.Debug, LogStatus.Skipped, $"Контрольная точка {pIdx + 1} из {probeOffsets.Count} ({seekSec * 1000d:0.###} мс): область кадрирования не обнаружена", source: Name, properties: LogProps.Create("Index", pIdx + 1).With("Count", probeOffsets.Count).With("Reason", "DarkScene"));
            }
        }

        if (successfulProbes == 0)
        {
            return (0, 0, 0, 0, successfulProbes, fullScreenDetectedInPoint, fullScreenTimestamp);
        }

        return (minX, minY, maxRight, maxBottom, successfulProbes, fullScreenDetectedInPoint, fullScreenTimestamp);
    }

    /// <summary>
    /// Приводит объединённую область кадрирования к сетке, чётности и допуску.
    /// Координаты сохраняются как есть: область не центрируется, чтобы не срезать
    /// живой контент при асимметричных чёрных полосах.
    /// </summary>
    private (int CropW, int CropH, int CropX, int CropY) NormalizeCropRect(
        int minX,
        int minY,
        int maxRight,
        int maxBottom,
        int cropRound,
        int tolerance,
        int srcW,
        int srcH)
    {
        // 1. Кламп внутрь исходного кадра: детектор не должен выходить за границы.
        if (minX < 0) minX = 0;
        if (minY < 0) minY = 0;
        if (srcW > 0 && maxRight > srcW) maxRight = srcW;
        if (srcH > 0 && maxBottom > srcH) maxBottom = srcH;

        // 2. Чётность координат для кодеков YUV420p: нечётный край сдвигается
        //    в сторону чёрной полосы (влево/вверх), размеры считаются после.
        if (minX % 2 != 0) minX--;
        if (minY % 2 != 0) minY--;

        // 3. Выравнивание кратности cropRound вверх по размерам области.
        //    Координаты не трогаем: round=16 у cropdetect уже округлил размеры вниз,
        //    а расширение области вверх (в сторону чёрной полосы) безопасно.
        int cropW = maxRight - minX;
        int cropH = maxBottom - minY;
        if (cropRound > 1)
        {
            cropW = ((cropW + cropRound - 1) / cropRound) * cropRound;
            cropH = ((cropH + cropRound - 1) / cropRound) * cropRound;
        }

        // 4. Гарантия чётности размеров для кодеков YUV420p.
        if (cropW % 2 != 0) cropW++;
        if (cropH % 2 != 0) cropH++;

        // 5. Фильтр допуска (Tolerance): микрообрезка стороны сбрасывается к исходной.
        //    Верхняя/левая полоса <= tolerance — край поднимается к 0, нижняя/правая —
        //    край опускается к границе кадра; размер пересчитывается от нового края.
        if (srcW > 0 && minX > 0 && minX <= tolerance)
        {
            _logService.Write("crop.diff.dimension_reset", LogLevel.Debug, LogStatus.Changed, $"Левая полоса {minX} px не превышает порог допуска {tolerance} px, левый край сброшен к 0", source: Name, properties: LogProps.Create("Resolution", $"{srcW} px").With("Count", tolerance));
            minX = 0;
            cropW = maxRight;
        }

        if (srcH > 0 && minY > 0 && minY <= tolerance)
        {
            _logService.Write("crop.diff.dimension_reset", LogLevel.Debug, LogStatus.Changed, $"Верхняя полоса {minY} px не превышает порог допуска {tolerance} px, верхний край сброшен к 0", source: Name, properties: LogProps.Create("Resolution", $"{srcH} px").With("Count", tolerance));
            minY = 0;
            cropH = maxBottom;
        }

        if (srcW > 0 && maxRight < srcW && srcW - maxRight <= tolerance)
        {
            _logService.Write("crop.diff.dimension_reset", LogLevel.Debug, LogStatus.Changed, $"Правая полоса {srcW - maxRight} px не превышает порог допуска {tolerance} px, правый край сброшен к границе кадра", source: Name, properties: LogProps.Create("Resolution", $"{srcW} px").With("Count", tolerance));
            cropW = srcW - minX;
        }

        if (srcH > 0 && maxBottom < srcH && srcH - maxBottom <= tolerance)
        {
            _logService.Write("crop.diff.dimension_reset", LogLevel.Debug, LogStatus.Changed, $"Нижняя полоса {srcH - maxBottom} px не превышает порог допуска {tolerance} px, нижний край сброшен к границе кадра", source: Name, properties: LogProps.Create("Resolution", $"{srcH} px").With("Count", tolerance));
            cropH = srcH - minY;
        }

        // 6. Финальный кламп: область не выходит за кадр, размеры не отрицательны.
        if (srcW > 0 && minX + cropW > srcW) cropW = srcW - minX;
        if (srcH > 0 && minY + cropH > srcH) cropH = srcH - minY;
        if (cropW < 0) cropW = 0;
        if (cropH < 0) cropH = 0;

        return (cropW, cropH, minX, minY);
    }

    /// <summary>
    /// Пишет итоговое событие и возвращает применённый фильтр по нормализованной области.
    /// </summary>
    private CropDetectionResult BuildCropAppliedResult(string filePath, int cropW, int cropH, int cropX, int cropY)
    {
        string finalCrop = $"{cropW}:{cropH}:{cropX}:{cropY}";
        _logService.Write("crop.detector.completed", LogLevel.Info, LogStatus.Succeeded, $"Кадрирование применено, итоговые параметры: {finalCrop}", source: Name, properties: LogProps.Create("InputName", LogProps.FileName(filePath)).With("Resolution", finalCrop.ToString()).With("Verified", true));
        return new CropDetectionResult(true, cropW, cropH, $"crop={finalCrop}");
    }

    /// <summary>
    /// Строит слепок настроек детектирования кропа для ключей кэша превью.
    /// Любое изменение любого параметра кропа меняет слепок и сбрасывает весь кэш.
    /// </summary>
    private static string BuildCropFingerprint(Dictionary<string, object>? settings)
    {
        string[] keys =
        {
            "autocrop_limit", "autocrop_round", "autocrop_mode", "autocrop_probe_frames",
            "autocrop_skip_frames", "autocrop_reset_frames", "autocrop_probe_points", "autocrop_tolerance"
        };
        object?[] defaults = { 0.094, 2, "black", 25, 2, 0, 3, 16 };

        var builder = new StringBuilder();
        for (int i = 0; i < keys.Length; i++)
        {
            object? raw = defaults[i];
            if (settings != null && settings.TryGetValue(keys[i], out object? stored))
            {
                raw = stored;
            }

            builder.Append(keys[i]).Append('=').Append(NormalizeFingerprintValue(raw)).Append(';');
        }

        return builder.ToString();
    }

    /// <summary>
    /// Нормализует значение настройки к виду, не зависящему от способа хранения
    /// (число, строка или элемент JSON), для сравнения слепков.
    /// </summary>
    private static string NormalizeFingerprintValue(object? value)
    {
        if (value == null)
        {
            return "";
        }

        if (value is System.Text.Json.JsonElement element)
        {
            return element.ValueKind == System.Text.Json.JsonValueKind.String
                ? element.GetString()?.Trim() ?? ""
                : element.ToString();
        }

        if (value is double d)
        {
            return d.ToString(CultureInfo.InvariantCulture);
        }

        if (value is float f)
        {
            return ((double)f).ToString(CultureInfo.InvariantCulture);
        }

        if (value is bool b)
        {
            return b ? "True" : "False";
        }

        return value.ToString()?.Trim() ?? "";
    }

    /// <summary>
    /// Безопасно читает текст коэффициента масштаба из словаря настроек.
    /// </summary>
    private static string GetFactorText(Dictionary<string, object>? settings, string key, string defaultValue)
    {
        if (settings != null && settings.TryGetValue(key, out object? raw) && raw != null)
        {
            if (raw is System.Text.Json.JsonElement element)
            {
                if (element.ValueKind == System.Text.Json.JsonValueKind.String)
                {
                    return element.GetString()?.Trim() is string s && s.Length > 0 ? s : defaultValue;
                }

                if (element.ValueKind == System.Text.Json.JsonValueKind.Number && element.TryGetDouble(out double num))
                {
                    return num.ToString(CultureInfo.InvariantCulture);
                }

                return element.ToString();
            }

            string? text = raw.ToString()?.Trim();
            if (!string.IsNullOrEmpty(text))
            {
                return text;
            }
        }

        return defaultValue;
    }

    /// <summary>
    /// Безопасно читает логический флаг из живого словаря настроек превью.
    /// </summary>
    private static bool GetPreviewBool(Dictionary<string, object>? settings, string key, bool defaultValue)
    {
        if (settings != null && settings.TryGetValue(key, out object? raw) && raw != null)
        {
            if (raw is bool b)
            {
                return b;
            }

            return SafeGetBool(raw);
        }

        return defaultValue;
    }

    /// <summary>
    /// Возвращает пригодную запись кэша кропа: слепок совпадает, файл на диске не изменился.
    /// </summary>
    private bool TryGetCachedCrop(string filePath, string fingerprint, out CropPreviewEntry? entry)
    {
        entry = null;
        if (string.IsNullOrEmpty(filePath))
        {
            return false;
        }

        lock (_previewLock)
        {
            if (!_cropPreviewCache.TryGetValue(filePath, out entry))
            {
                return false;
            }
        }

        if (!string.Equals(entry.Fingerprint, fingerprint, StringComparison.Ordinal))
        {
            return false;
        }

        try
        {
            var info = new FileInfo(filePath);
            if (!info.Exists || info.Length != entry.FileSize || info.LastWriteTimeUtc != entry.LastWriteUtc)
            {
                return false;
            }
        }
        catch
        {
            return false;
        }

        return true;
    }

    /// <summary>
    /// Сохраняет результат детектирования кропа в кэш превью.
    /// </summary>
    private void StoreCropCache(string filePath, string fingerprint, CropDetectionResult result)
    {
        if (string.IsNullOrEmpty(filePath))
        {
            return;
        }

        FileInfo info;
        try
        {
            info = new FileInfo(filePath);
            if (!info.Exists)
            {
                return;
            }
        }
        catch
        {
            return;
        }

        var entry = new CropPreviewEntry
        {
            Fingerprint = fingerprint,
            Applied = result.Applied,
            Width = result.Width,
            Height = result.Height,
            Filter = result.Filter,
            FileSize = info.Length,
            LastWriteUtc = info.LastWriteTimeUtc
        };

        lock (_previewLock)
        {
            if (_cropPreviewCache.Count >= MaxCropPreviewEntries)
            {
                _cropPreviewCache.Clear();
            }

            _cropPreviewCache[filePath] = entry;
        }
    }

    /// <summary>
    /// Останавливает текущий цикл фонового превью без запуска нового.
    /// </summary>
    private void CancelPreviewCycle()
    {
        CancellationTokenSource? previous;
        lock (_previewLock)
        {
            previous = _previewCts;
            _previewCts = null;
        }

        if (previous != null)
        {
            try
            {
                previous.Cancel();
            }
            catch
            {
                // Игнорируем: цикл уже завершён и освобождён.
            }

            try
            {
                previous.Dispose();
            }
            catch
            {
                // Игнорируем: повторное освобождение источника отмены.
            }
        }
    }

    /// <summary>
    /// Запрашивает тихое обновление превью разрешений с подавлением дребезга:
    /// предыдущий цикл гасится, новый стартует после короткой паузы в фоне.
    /// </summary>
    private void RequestPreviewRefresh()
    {
        CancelPreviewCycle();

        var cts = new CancellationTokenSource();
        lock (_previewLock)
        {
            _previewCts = cts;
        }

        CancellationToken token = cts.Token;
        _ = Task.Run(() => PreviewRefreshLoopAsync(token), token);
    }

    /// <summary>
    /// Цикл фонового превью: пауза против дребезга, строго один проход за раз.
    /// </summary>
    private async Task PreviewRefreshLoopAsync(CancellationToken token)
    {
        try
        {
            await Task.Delay(PreviewDebounceMs, token).ConfigureAwait(false);
            await _previewGate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                await RefreshPreviewsCoreAsync(token).ConfigureAwait(false);
            }
            finally
            {
                _previewGate.Release();
            }
        }
        catch (OperationCanceledException)
        {
            // Штатная отмена устаревшего цикла превью.
        }
        catch (Exception ex)
        {
            _logService.Write(
                "preview.refresh_failed",
                LogLevel.Debug,
                LogStatus.PartiallySucceeded,
                "Фоновое обновление превью разрешений не выполнено",
                ex,
                Name,
                properties: LogProps.Create("ErrorCode", "PREVIEW_REFRESH_FAILED"));
        }
    }

    /// <summary>
    /// Пересчитывает бейджи разрешений всей очереди: строго по одному файлу,
    /// с паузой между файлами и остановкой на время кодирования.
    /// Кроп выключен — база сразу исходник; кроп включён — тихий детект по одному файлу.
    /// </summary>
    private async Task RefreshPreviewsCoreAsync(CancellationToken token)
    {
        if (IsCancelled || IsProcessing || _isExecuting)
        {
            return;
        }

        List<FileQueueItem>? items = SnapshotPreviewQueue();
        if (items == null)
        {
            return;
        }

        string group = ResolvePreviewSettingsGroup();
        Dictionary<string, object> live = LoadLivePreviewSettings(group);

        bool cropOn = GetPreviewBool(live, "autocrop_enabled", false);
        bool resizeOn = GetPreviewBool(live, "resize_enabled", false);

        if (!cropOn && !resizeOn)
        {
            ClearPreviewBadges(items);
            return;
        }

        string fingerprint = SyncPreviewCacheFingerprint(live);

        int? changedCount = await RefreshPreviewBadgesAsync(items, live, fingerprint, cropOn, resizeOn, token).ConfigureAwait(false);
        if (changedCount == null)
        {
            return;
        }

        LogPreviewBadgesUpdated(changedCount.Value);
    }

    /// <summary>
    /// Снимает копию очереди файлов для фонового пересчёта превью; null — пересчитывать нечего.
    /// </summary>
    private List<FileQueueItem>? SnapshotPreviewQueue()
    {
        List<FileQueueItem> items;
        try
        {
            items = FilesQueue.ToList();
        }
        catch
        {
            return null;
        }

        if (items.Count == 0)
        {
            return null;
        }

        return items;
    }

    /// <summary>
    /// Определяет имя группы настроек скрипта, из которой читаются живые параметры превью.
    /// </summary>
    private string ResolvePreviewSettingsGroup()
    {
        string group = Name;
        try
        {
            string safe = _settingsManager.GetSafeGroupName(Name);
            if (!string.IsNullOrEmpty(safe))
            {
                group = safe;
            }
        }
        catch
        {
            group = Name;
        }

        return group;
    }

    /// <summary>
    /// Читает текущие настройки группы для расчёта превью; при сбое возвращает пустой набор.
    /// </summary>
    private Dictionary<string, object> LoadLivePreviewSettings(string group)
    {
        Dictionary<string, object> live;
        try
        {
            live = _settingsManager.GetAllSettingsInGroup(group)
                ?? new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        }
        catch
        {
            live = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        }

        return live;
    }

    /// <summary>
    /// Сбрасывает превью-бейджи, когда и авто-кроп, и изменение размера выключены.
    /// </summary>
    private void ClearPreviewBadges(List<FileQueueItem> items)
    {
        int cleared = 0;
        foreach (var item in items)
        {
            if (item.CropBadgeText != null)
            {
                item.CropBadgeText = null;
                cleared++;
            }
        }

        LogPreviewBadgesUpdated(cleared);
    }

    /// <summary>
    /// Сверяет отпечаток настроек с прошлым проходом и при изменении сбрасывает кэш кропа.
    /// </summary>
    private string SyncPreviewCacheFingerprint(Dictionary<string, object> live)
    {
        string fingerprint = BuildCropFingerprint(live);
        lock (_previewLock)
        {
            if (!string.Equals(_cropPreviewFingerprint, fingerprint, StringComparison.Ordinal))
            {
                _cropPreviewCache.Clear();
                _cropPreviewFingerprint = fingerprint;
            }
        }

        return fingerprint;
    }

    /// <summary>
    /// Пересчитывает бейджи по очереди: строго по одному файлу с паузой между ними.
    /// Возвращает число изменённых бейджей; null — проход прерван остановкой или отменой.
    /// </summary>
    private async Task<int?> RefreshPreviewBadgesAsync(
        List<FileQueueItem> items,
        Dictionary<string, object> live,
        string fingerprint,
        bool cropOn,
        bool resizeOn,
        CancellationToken token)
    {
        int changedCount = 0;
        foreach (var item in items)
        {
            token.ThrowIfCancellationRequested();
            if (IsCancelled || IsProcessing || _isExecuting)
            {
                return null;
            }

            (bool skipped, bool badgeUpdated) = await RefreshPreviewItemAsync(
                item, live, fingerprint, cropOn, resizeOn, token).ConfigureAwait(false);
            if (skipped)
            {
                continue;
            }

            if (badgeUpdated)
            {
                changedCount++;
            }

            try
            {
                await Task.Delay(PreviewInterFileDelayMs, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return null;
            }
        }

        return changedCount;
    }

    /// <summary>
    /// Пересчитывает превью одного файла: исходное разрешение, кроп при включённом авто-кропе, текст бейджа.
    /// Skipped — файл пропускается целиком (нет пути, файла, структуры или сбой детекта кропа).
    /// </summary>
    private async Task<(bool Skipped, bool BadgeUpdated)> RefreshPreviewItemAsync(
        FileQueueItem item,
        Dictionary<string, object> live,
        string fingerprint,
        bool cropOn,
        bool resizeOn,
        CancellationToken token)
    {
        string path = item.FilePath;
        if (string.IsNullOrWhiteSpace(path))
        {
            return (true, false);
        }

        bool exists;
        try
        {
            exists = File.Exists(path);
        }
        catch
        {
            return (true, false);
        }

        if (!exists)
        {
            return (true, false);
        }

        (bool sourceResolved, int srcW, int srcH, string srcRes, double duration) = await ResolvePreviewSourceAsync(item, path, token).ConfigureAwait(false);
        if (!sourceResolved)
        {
            return (true, false);
        }

        (bool cropResolved, int baseW, int baseH, string? cropPart) = await ResolvePreviewCropAsync(
            path, live, fingerprint, srcW, srcH, duration, cropOn, token).ConfigureAwait(false);
        if (!cropResolved)
        {
            return (true, false);
        }

        string? badge = BuildPreviewBadge(srcRes, cropPart, baseW, baseH, live, resizeOn);
        if (!string.Equals(item.CropBadgeText, badge, StringComparison.Ordinal))
        {
            item.CropBadgeText = badge;
            return (false, true);
        }

        return (false, false);
    }

    /// <summary>
    /// Берёт исходное разрешение и длительность файла из известной структуры, а при её отсутствии — тихим зондированием.
    /// </summary>
    private async Task<(bool Resolved, int SrcW, int SrcH, string SrcRes, double Duration)> ResolvePreviewSourceAsync(
        FileQueueItem item,
        string path,
        CancellationToken token)
    {
        int srcW = 0;
        int srcH = 0;
        string srcRes = "";
        double duration = 0;
        MediaStructure? known = item.MediaInfo;
        if (known != null)
        {
            var knownVideo = known.GetVideoTracks().FirstOrDefault();
            if (knownVideo != null && TryParseResolution(knownVideo.Resolution, out srcW, out srcH))
            {
                srcRes = knownVideo.Resolution ?? "";
                duration = known.Duration;
            }
        }

        if (srcW <= 0 || srcH <= 0)
        {
            MediaStructure? probed = null;
            try
            {
                probed = await _mediaProbeService.ProbeAsync(path, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                return (false, 0, 0, "", 0);
            }

            var probedVideo = probed?.GetVideoTracks().FirstOrDefault();
            if (probedVideo == null || !TryParseResolution(probedVideo.Resolution, out srcW, out srcH))
            {
                return (false, 0, 0, "", 0);
            }

            srcRes = probedVideo.Resolution ?? "";
            duration = probed?.Duration ?? 0;
        }

        return (true, srcW, srcH, srcRes, duration);
    }

    /// <summary>
    /// Применяет кроп к базовому разрешению: берёт результат из кэша или тихо детектит и кладёт в кэш.
    /// </summary>
    private async Task<(bool Resolved, int BaseW, int BaseH, string? CropPart)> ResolvePreviewCropAsync(
        string path,
        Dictionary<string, object> live,
        string fingerprint,
        int srcW,
        int srcH,
        double duration,
        bool cropOn,
        CancellationToken token)
    {
        int baseW = srcW;
        int baseH = srcH;
        string? cropPart = null;
        if (cropOn)
        {
            if (!TryGetCachedCrop(path, fingerprint, out CropPreviewEntry? cached) || cached == null)
            {
                CropDetectionResult detected;
                try
                {
                    detected = await DetectCropMultiPointAsync(path, live, srcW, srcH, duration, null, 0, 0, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch
                {
                    return (false, 0, 0, null);
                }

                StoreCropCache(path, fingerprint, detected);
                cached = new CropPreviewEntry { Applied = detected.Applied, Width = detected.Width, Height = detected.Height };
            }

            if (cached.Applied && cached.Width > 0 && cached.Height > 0)
            {
                baseW = cached.Width;
                baseH = cached.Height;
                cropPart = $"{cached.Width}x{cached.Height}";
            }
        }

        return (true, baseW, baseH, cropPart);
    }

    /// <summary>
    /// Фиксирует обновление превью-бейджей разрешений, чтобы фоновый пересчёт был виден в журнале.
    /// </summary>
    private void LogPreviewBadgesUpdated(int count)
    {
        if (count <= 0)
        {
            return;
        }

        _logService.Write(
            "preview.badges_updated",
            LogLevel.Debug,
            LogStatus.Changed,
            $"Превью разрешений обновлено для файлов: {count}",
            source: Name,
            properties: LogProps.Create("Count", count));
    }

    /// <summary>
    /// Строит текст бейджа превью вида «исходное ➔ после кропа ➔ новое».
    /// Возвращает null, если показывать нечего (меньше двух звеньев цепочки).
    /// </summary>
    private static string? BuildPreviewBadge(
        string sourceRes,
        string? cropPart,
        int baseW,
        int baseH,
        Dictionary<string, object>? liveSettings,
        bool resizeOn)
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(sourceRes))
        {
            parts.Add(sourceRes.Trim());
        }

        if (!string.IsNullOrWhiteSpace(cropPart))
        {
            parts.Add(cropPart.Trim());
        }

        if (resizeOn && baseW > 0 && baseH > 0)
        {
            string factorText = GetFactorText(liveSettings, "resize_factor", "0.5");
            bool allowUpscale = GetPreviewBool(liveSettings, "resize_allow_upscale", false);
            if (TryComputeScaleTarget(baseW, baseH, factorText, out int targetW, out int targetH, out _)
                && (allowUpscale || (targetW <= baseW && targetH <= baseH)))
            {
                parts.Add($"{targetW}x{targetH}");
            }
        }

        var deduped = new List<string>();
        foreach (string part in parts)
        {
            if (deduped.Count == 0 || !string.Equals(deduped[deduped.Count - 1], part, StringComparison.OrdinalIgnoreCase))
            {
                deduped.Add(part);
            }
        }

        if (deduped.Count < 2)
        {
            return null;
        }

        return string.Join(" ➔ ", deduped);
    }

    private static string EscapeFilterPath(string path)
    {
        if (string.IsNullOrEmpty(path)) return string.Empty;

        // 1. Приводим к POSIX-разделителям
        string clean = path.Replace("\\", "/");

        // 2. Экранирование спецсимволов для фильтров FFmpeg (порядок важен)
        clean = clean.Replace(":", "\\:");
        clean = clean.Replace("'", "'\\''");
        clean = clean.Replace("[", "\\[");
        clean = clean.Replace("]", "\\]");
        clean = clean.Replace(",", "\\,");
        clean = clean.Replace(";", "\\;");
        clean = clean.Replace("`", "\\`");

        return clean;
    }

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

    private static string? SafeGetString(object? obj)
    {
        if (obj == null) return null;
        if (obj is string s) return s;
        if (obj is System.Text.Json.JsonElement elem)
        {
            return elem.ValueKind == System.Text.Json.JsonValueKind.String ? elem.GetString() : elem.ToString();
        }
        return obj.ToString();
    }

    public override string GetOutputExtension(string inputPath)
    {
        return ".mp4";
    }
}
