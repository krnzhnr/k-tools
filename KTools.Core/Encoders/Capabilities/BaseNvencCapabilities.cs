// -*- coding: utf-8 -*-
using KTools_App.Core;

namespace KTools_App.Encoders.Capabilities;

/// <summary>
/// Абстрактный базовый класс для возможностей NVENC.
/// Содержит ИСКЛЮЧИТЕЛЬНО те параметры, которые доказанно и 100% идентичны для всех подкодеков NVENC.
/// </summary>
public abstract class BaseNvencCapabilities : INvencCodecCapabilities
{
    // === Конфигурация общих статических вариантов NVENC в начале файла ===
    protected static readonly List<string> CodecOptions = new() { "HEVC / H.265", "AVC / H.264", "AV1" };
    protected static readonly List<string> PresetOptions = new() { "p1", "p2", "p3", "p4", "p5", "p6", "p7" };
    protected static readonly List<string> RateControlOptions = new() { "cbr", "vbr", "constqp" };
    protected static readonly List<string> MultipassOptions = new() { "disabled", "qres", "fullres" };

    /// <summary>
    /// Единый дефолтный пресет NVENC: одно значение для схемы настроек и командной строки.
    /// </summary>
    protected const string DefaultPreset = "p4";

    /// <summary>
    /// Единый дефолтный пресет NVENC в режиме Lossless: одно значение для схемы настроек и командной строки.
    /// </summary>
    protected const string DefaultLosslessPreset = "p1";

    public abstract string CodecName { get; }
    public abstract string FfmpegCodecName { get; }
    public abstract bool Supports10Bit { get; }

    /// <summary>
    /// Флаг поддержки математического Lossless (tune lossless). AV1 NVENC его не поддерживает
    /// (инициализация энкодера падает с ошибкой -542398533), поэтому для него — false.
    /// </summary>
    public virtual bool SupportsLossless => true;

    /// <summary>
    /// Признак поддержки сплит-кодирования (-split_encode_mode) подкодека.
    /// Есть у HEVC и AV1, отсутствует у H.264 (драйвер игнорирует флаг с предупреждением
    /// о неиспользованной опции, поэтому поле скрыто, а флаг не передаётся).
    /// </summary>
    public virtual bool SupportsSplitEncode => true;

    /// <summary>
    /// Верхняя граница поля QP в интерфейсе. У HEVC и H.264 шкала QP 0–51,
    /// у AV1 — шкала qindex 0–255 (одно и то же число даёт разное качество).
    /// </summary>
    public virtual int QpUiMaximum => 51;

    /// <summary>
    /// Подсказка шкалы QP для интерфейса с ориентирами качества.
    /// </summary>
    public virtual string QpComment => "0 = авто (максимальное качество), фиксированный QP 0–51. Ориентиры: 18–23 высокое качество, 28 среднее, 35 и выше с заметными потерями";

    public virtual string GetPixelFormat(bool force10Bit)
    {
        return (Supports10Bit && force10Bit) ? "p010le" : "yuv420p";
    }

    public virtual Task<List<string>> BuildInputArgumentsAsync(MediaStructure mediaStructure, CancellationToken ct)
    {
        var args = new List<string>();
        if (mediaStructure != null && mediaStructure.GetVideoTracks().Count > 0)
        {
            args.AddRange(new[] { "-hwaccel", "cuda" });
        }
        return Task.FromResult(args);
    }

    public virtual string? GetContainerTag(Dictionary<string, object> settings, EncoderSharedContext context)
    {
        return null;
    }

    /// <summary>
    /// Возвращает 100% проверенные общие настройки NVENC плюс специфичные настройки подкодека.
    /// </summary>
    public List<SettingField> GetCodecSettings(Dictionary<string, object>? currentSettings = null, IHardwareCapabilityCache? hardwareCache = null)
    {
        var fields = GetCommonNvencSettings(hardwareCache, currentSettings);
        fields.AddRange(GetCodecSpecificSettings(currentSettings));
        if (SupportsSplitEncode)
        {
            fields.Add(SplitEncodeModeHelper.CreateSettingField());
        }
        return fields;
    }

    /// <summary>
    /// Собирает аргументы CLI FFmpeg: общие NVENC аргументы + специфичные для кодека.
    /// </summary>
    public List<string> BuildCodecArguments(Dictionary<string, object> settings, EncoderSharedContext context)
    {
        var args = new List<string>();
        string pixFmt = GetPixelFormat(context.Force10Bit);

        args.AddRange(new[] { "-c:v", FfmpegCodecName, "-pix_fmt", pixFmt });

        string preset = GetSettingValue(settings, "nvenc_preset", context.IsLossless ? DefaultLosslessPreset : DefaultPreset);
        args.AddRange(new[] { "-preset", preset });

        if (context.IsLossless)
        {
            if (!SupportsLossless)
            {
                throw new InvalidOperationException(
                    $"Режим Lossless не поддерживается кодеком {CodecName} (NVENC): выключите Lossless или выберите HEVC / H.264.");
            }
            args.AddRange(new[] { "-rc", "constqp", "-tune", "lossless", "-qp", "0" });
        }
        else
        {
            string rc = GetSettingValue(settings, "nvenc_rc", "vbr");
            if (rc.Equals("vbr_hq", StringComparison.OrdinalIgnoreCase))
            {
                rc = "vbr";
            }
            args.AddRange(new[] { "-rc", rc });

            if (rc == "constqp")
            {
                // Кламп по шкале текущего подкодека: старая конфигурация AV1 (qp ~95-100),
                // переключённая на HEVC (максимум 51), иначе дала бы невалидный -qp и падение FFmpeg.
                int qp = Math.Clamp(GetSettingValue(settings, "v_qp", 0), 0, QpUiMaximum);
                args.AddRange(new[] { "-qp", qp.ToString() });
            }
            else
            {
                int vBr = GetSettingValue(settings, "v_bitrate", 4000);
                bool autoBitrate = GetSettingValue(settings, "auto_bitrate", true);

                int minBr;
                int maxBr;
                int bufSize;
                if (autoBitrate)
                {
                    EncoderBitrateHelper.ResolveAutoBounds(
                        vBr,
                        collapseForCbr: rc.Equals("cbr", StringComparison.OrdinalIgnoreCase),
                        out minBr,
                        out maxBr,
                        out bufSize);
                }
                else
                {
                    minBr = GetSettingValue(settings, "min_bitrate", 4000);
                    maxBr = GetSettingValue(settings, "max_bitrate", 8000);
                    bufSize = GetSettingValue(settings, "bufsize", 16000);
                }

                EncoderBitrateHelper.AppendBitrateArguments(args, vBr, minBr, maxBr, bufSize);
            }
        }

        // Lookahead в lossless тоже нужен: детектор смены сцен NVENC работает только
        // при включённом предпросмотре, без него кодировщик идёт фиксированным GOP
        // без IDR на склейках, и перемотка ныряет на 10 секунд назад через тяжёлые
        // P-цепочки. На безпотерьность предпросмотр не влияет: qp зафиксирован,
        // квантование не меняется, от сцены зависит только тип кадра.
        // Дефолты сознательно умеренные (8/qres): lookahead 32 и fullres на старых
        // и малопамятных GPU приводят к нехватке видеопамяти; владельцы новых карт
        // при желании поднимают значения вручную, флаговая схема их поддерживает.
        // Ноль отключает предпросмотр и возвращает прежнее поведение без детектора сцен.
        int lookahead = GetSettingValue(settings, "nv_lookahead", 8);
        if (lookahead > 0)
        {
            args.AddRange(new[] { "-rc-lookahead", Math.Clamp(lookahead, 0, 32).ToString() });
        }

        // Multipass обслуживает rate control, которого в lossless нет
        // (фиксированный constqp с qp 0), поэтому в нём он только замедляет кодирование.
        if (!context.IsLossless)
        {

            bool spatialAq = GetSettingValue(settings, "nv_spatial_aq", true);
            if (spatialAq)
            {
                args.AddRange(new[] { "-spatial-aq", "1" });
                int aqStrength = GetSettingValue(settings, "nv_aq_strength", 8);
                args.AddRange(new[] { "-aq-strength", Math.Clamp(aqStrength, 1, 15).ToString() });
            }
            else
            {
                args.AddRange(new[] { "-spatial-aq", "0" });
            }

            bool temporalAq = GetSettingValue(settings, "nv_temporal_aq", true);
            if (temporalAq)
            {
                args.AddRange(new[] { "-temporal-aq", "1" });
            }
            else
            {
                args.AddRange(new[] { "-temporal-aq", "0" });
            }

            string multipass = GetSettingValue(settings, "nv_multipass", "qres");
            if (!string.IsNullOrEmpty(multipass))
            {
                args.AddRange(new[] { "-multipass", multipass });
            }
        }

        // Сплит-кодирование обслуживает параллелизм движков, а не rate control,
        // поэтому действует и в lossless (связка lossless и split проверена кодированием).
        // H.264 флаг не принимает: для него SupportsSplitEncode выключен.
        if (SupportsSplitEncode)
        {
            SplitEncodeModeHelper.AppendArguments(settings, args);
        }

        AppendCodecSpecificArguments(settings, context, args);
        return args;
    }

    /// <summary>
    /// Абстрактный метод для получения настроек, специфичных для подкодека (например, b_ref_mode).
    /// </summary>
    protected abstract List<SettingField> GetCodecSpecificSettings(Dictionary<string, object>? currentSettings);

    /// <summary>
    /// Абстрактный метод для добавления специфичных аргументов CLI для подкодека.
    /// </summary>
    protected abstract void AppendCodecSpecificArguments(Dictionary<string, object> settings, EncoderSharedContext context, List<string> args);

    /// <summary>
    /// Возвращает список 100% общих настроек, присущих ВСЕМ подкодекам NVENC.
    /// </summary>
    protected List<SettingField> GetCommonNvencSettings(IHardwareCapabilityCache? hardwareCache = null, Dictionary<string, object>? currentSettings = null)
    {
        bool temporalAqSupported = hardwareCache?.IsNvencTemporalAqSupported ?? true;

        // Caps-гейт по поколению (ишью #115): отсутствие Temporal AQ — признак старого
        // поколения NVENC/low-VRAM, где тяжёлые lookahead/multipass валят кодирование.
        // Таким картам предлагаются минимальные дефолты (выключено), новым — умеренные
        // (8/qres): полный 32/fullres доступен вручную и флагово не ограничен.
        bool legacyGpu = !temporalAqSupported;
        int lookaheadDefault = legacyGpu ? 0 : 8;
        string multipassDefault = legacyGpu ? MultipassOptions[0] : "qres";

        var temporalAqDisableConditions = new List<SettingDisableCondition>
        {
            new("lossless", "True")
        };

        if (!temporalAqSupported)
        {
            temporalAqDisableConditions.Add(new SettingDisableCondition("encoder", "nvenc"));
        }

        bool isLossless = false;
        if (currentSettings != null && currentSettings.TryGetValue("lossless", out var losslessObj))
        {
            isLossless = KTools_App.Core.SettingValue.AsBool(losslessObj, false);
        }

        // Порядок добавления групп задаёт порядок карточек в интерфейсе.
        var fields = new List<SettingField>();
        fields.AddRange(BuildNvencEncodingFields(isLossless));
        fields.AddRange(BuildNvencRateControlFields());
        fields.AddRange(BuildNvencAdvancedFields(temporalAqSupported, temporalAqDisableConditions, lookaheadDefault, multipassDefault));
        return fields;
    }

    /// <summary>
    /// Поля кодирования NVENC: кодек и пресет скорости.
    /// </summary>
    private List<SettingField> BuildNvencEncodingFields(bool isLossless)
    {
        return new List<SettingField>
        {
            new SettingField(
                "nvenc_codec",
                "Кодек NVENC",
                SettingType.Combo,
                CodecName,
                "Видео:Кодирование",
                options: CodecOptions,
                column: 1,
                colSpan: 1
            ),
            new SettingField(
                "nvenc_preset",
                "Пресет скорости",
                SettingType.Combo,
                isLossless ? DefaultLosslessPreset : DefaultPreset,
                "Видео:Кодирование",
                options: PresetOptions,
                comment: "Баланс между скоростью кодирования и сжатием/качеством (p1 - самый быстрый, p7 - максимальное сжатие)",
                column: 1,
                colSpan: 1
            ),
        };
    }

    /// <summary>
    /// Поля управления битрейтом NVENC: режим, битрейты, QP и буфер VBV.
    /// </summary>
    private List<SettingField> BuildNvencRateControlFields()
    {
        return new List<SettingField>
        {
            new SettingField(
                "auto_bitrate",
                "Автовычисление границ битрейтов",
                SettingType.Checkbox,
                true,
                "Видео:Битрейт",
                comment: "Автоматически задает мин/макс битрейт и размер буфера на основе основного битрейта",
                column: 0,
                colSpan: 2,
                visibilityConditions: new List<SettingVisibilityCondition>
                {
                    new("nvenc_rc", "constqp", negate: true)
                },
                disableConditions: new List<SettingDisableCondition>
                {
                    new("lossless", "True")
                }
            ),
            new SettingField(
                "nvenc_rc",
                "Режим управления битрейтом",
                SettingType.Combo,
                "vbr",
                "Видео:Битрейт",
                options: RateControlOptions,
                comment: "CBR - постоянный битрейт, VBR - переменный, ConstQP - фиксированное качество",
                column: 0,
                colSpan: 1,
                disableConditions: new List<SettingDisableCondition>
                {
                    new("lossless", "True")
                }
            ),
            new SettingField(
                "v_bitrate",
                "Битрейт видео (кбит/с)",
                SettingType.Int,
                4000,
                "Видео:Битрейт",
                comment: "Целевой битрейт видеопотока",
                column: 1,
                colSpan: 1,
                visibilityConditions: new List<SettingVisibilityCondition>
                {
                    new("nvenc_rc", "constqp", negate: true)
                },
                disableConditions: new List<SettingDisableCondition>
                {
                    new("lossless", "True")
                },
                minimum: 100,
                maximum: 500000
            ),
            new SettingField(
                "v_qp",
                "QP / Качество",
                SettingType.Int,
                0,
                "Видео:Битрейт",
                comment: QpComment,
                column: 1,
                colSpan: 1,
                visibilityConditions: new List<SettingVisibilityCondition>
                {
                    new("nvenc_rc", "constqp")
                },
                disableConditions: new List<SettingDisableCondition>
                {
                    new("lossless", "True")
                },
                minimum: 0,
                maximum: QpUiMaximum
            ),
            new SettingField(
                "min_bitrate",
                "Мин. битрейт (кбит/с)",
                SettingType.Int,
                4000,
                "Видео:Битрейт",
                comment: "Минимальный битрейт",
                column: 0,
                colSpan: 1,
                visibilityConditions: new List<SettingVisibilityCondition>
                {
                    new("nvenc_rc", "constqp", negate: true)
                },
                disableConditions: new List<SettingDisableCondition>
                {
                    new("auto_bitrate", "True"),
                    new("lossless", "True")
                },
                minimum: 0,
                maximum: 500000
            ),
            new SettingField(
                "max_bitrate",
                "Макс. битрейт (кбит/с)",
                SettingType.Int,
                8000,
                "Видео:Битрейт",
                comment: "Максимальный битрейт",
                column: 1,
                colSpan: 1,
                visibilityConditions: new List<SettingVisibilityCondition>
                {
                    new("nvenc_rc", "constqp", negate: true)
                },
                disableConditions: new List<SettingDisableCondition>
                {
                    new("auto_bitrate", "True"),
                    new("lossless", "True")
                },
                minimum: 0,
                maximum: 500000
            ),
            new SettingField(
                "bufsize",
                "Размер буфера VBV (кбит)",
                SettingType.Int,
                16000,
                "Видео:Битрейт",
                comment: "Размер VBV буфера",
                column: 0,
                colSpan: 2,
                visibilityConditions: new List<SettingVisibilityCondition>
                {
                    new("nvenc_rc", "constqp", negate: true)
                },
                disableConditions: new List<SettingDisableCondition>
                {
                    new("auto_bitrate", "True"),
                    new("lossless", "True")
                },
                minimum: 0,
                maximum: 1000000
            ),
        };
    }

    /// <summary>
    /// Расширенные поля NVENC: адаптивное квантование, lookahead и двухпроходный режим.
    /// </summary>
    private List<SettingField> BuildNvencAdvancedFields(bool temporalAqSupported, List<SettingDisableCondition> temporalAqDisableConditions, int lookaheadDefault, string multipassDefault)
    {
        return new List<SettingField>
        {
            new SettingField(
                "nv_spatial_aq",
                "Spatial AQ",
                SettingType.Checkbox,
                true,
                "Видео:Расширенные параметры",
                comment: "Пространственное адаптивное квантование (улучшает детали на градиентах и плоских поверхностях)",
                column: 0,
                colSpan: 1,
                disableConditions: new List<SettingDisableCondition>
                {
                    new("lossless", "True")
                }
            ),
            new SettingField(
                "nv_aq_strength",
                "Сила Spatial AQ",
                SettingType.Int,
                8,
                "Видео:Расширенные параметры",
                comment: "Сила адаптивного квантования (1-15). По умолчанию: 8",
                column: 0,
                colSpan: 1,
                disableConditions: new List<SettingDisableCondition>
                {
                    new("nv_spatial_aq", "False"),
                    new("lossless", "True")
                },
                minimum: 1,
                maximum: 15
            ),
            new SettingField(
                "nv_temporal_aq",
                "Temporal AQ",
                SettingType.Checkbox,
                temporalAqSupported,
                "Видео:Расширенные параметры",
                comment: temporalAqSupported
                    ? "Временное адаптивное квантование (сохраняет детали в динамике)"
                    : "Не поддерживается вашей видеокартой / драйвером NVIDIA",
                column: 1,
                colSpan: 1,
                disableConditions: temporalAqDisableConditions
            ),
            new SettingField(
                "nv_lookahead",
                "Глубина lookahead",
                SettingType.Int,
                lookaheadDefault,
                "Видео:Расширенные параметры",
                comment: "Число кадров предпросмотра (0 — выключено; в lossless нужен для вставки ключевых кадров на смене сцен, иначе перемотка идёт через весь GOP; большие значения требуют больше видеопамяти, на старых GPU оставляйте 0–8)",
                column: 0,
                colSpan: 1,
                minimum: 0,
                maximum: 32
            ),
            new SettingField(
                "nv_multipass",
                "Двухпроходный режим",
                SettingType.Combo,
                multipassDefault,
                "Видео:Расширенные параметры",
                options: MultipassOptions,
                comment: "Двухпроходный rate control (qres — четверть разрешения, fullres — полное; fullres требует новое поколение GPU и больше видеопамяти)",
                column: 1,
                colSpan: 1,
                disableConditions: new List<SettingDisableCondition>
                {
                    new("lossless", "True")
                }
            )
        };
    }

    protected T GetSettingValue<T>(Dictionary<string, object> settings, string key, T defaultValue)
    {
        if (!settings.TryGetValue(key, out object? val) || val == null)
        {
            return defaultValue;
        }
        try
        {
            // Единая нормализация через SettingValue: значения с диска (JsonElement)
            // обязаны читаться так же, как их показывает интерфейс.
            if (typeof(T) == typeof(int))
            {
                return (T)(object)KTools_App.Core.SettingValue.AsInt(val, (int)(object)defaultValue!);
            }
            if (typeof(T) == typeof(float))
            {
                return (T)(object)KTools_App.Core.SettingValue.AsFloat(val, (float)(object)defaultValue!);
            }
            if (typeof(T) == typeof(bool))
            {
                return (T)(object)KTools_App.Core.SettingValue.AsBool(val, (bool)(object)defaultValue!);
            }
            if (typeof(T) == typeof(string))
            {
                object? boxedDefault = defaultValue;
                return (T)(object)KTools_App.Core.SettingValue.AsString(val, boxedDefault as string);
            }
            return (T)Convert.ChangeType(val, typeof(T), System.Globalization.CultureInfo.InvariantCulture);
        }
        catch
        {
            return defaultValue;
        }
    }
}
