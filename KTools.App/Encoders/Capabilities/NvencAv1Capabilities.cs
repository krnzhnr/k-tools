// -*- coding: utf-8 -*-
using System.Collections.Generic;

using KTools_App.Core;

namespace KTools_App.Encoders.Capabilities;

/// <summary>
/// Специфичные возможности для AV1 NVENC (av1_nvenc).
/// </summary>
public class NvencAv1Capabilities : BaseNvencCapabilities
{
    public override string CodecName => "AV1";
    public override string FfmpegCodecName => "av1_nvenc";
    public override bool Supports10Bit => true;

    /// <summary>
    /// AV1 NVENC не поддерживает tune lossless: реальный FFmpeg отклоняет такую команду
    /// (ошибка инициализации -542398533). Проверено совместимостными тестами RequiresFfmpeg.
    /// </summary>
    public override bool SupportsLossless => false;

    /// <summary>
    /// Шкала QP у AV1 — qindex 0–255, значение уходит в драйвер как есть
    /// (в исходниках FFmpeg для AV1 qmax = 255 против 51 у HEVC/H.264, без пересчёта).
    /// Общей шкалы с HEVC нет: грубая отправная точка ×4 (AV1 ~95 ≈ HEVC 24 по PSNR
    /// на тестовом материале 1440p), но на реальном контенте расходится —
    /// зафиксировано, что AV1 100 даёт заметно ниже качество/битрейт, чем HEVC 24.
    /// </summary>
    public override int QpUiMaximum => 255;

    /// <summary>
    /// Подсказка шкалы qindex с ориентирами качества.
    /// </summary>
    public override string QpComment => "0 = авто (максимальное качество), фиксированный QP 0–255 по шкале qindex — общей шкалы с HEVC нет. Отправная точка: ×4 от QP HEVC (95–100 ≈ QP 24 по измерениям), но на реальном материале может сильно расходиться — проверяйте пробным кодированием";

    protected override List<SettingField> GetCodecSpecificSettings(Dictionary<string, object>? currentSettings)
    {
        return new List<SettingField>
        {
            BRefModeHelper.CreateSettingField(BRefModeHelper.GetOptions(supportEach: false), BRefModeHelper.Av1Comment)
        };
    }

    protected override void AppendCodecSpecificArguments(Dictionary<string, object> settings, EncoderSharedContext context, List<string> args)
    {
        // Ветка lossless недостижима: у AV1 SupportsLossless = false, поэтому
        // BuildCodecArguments выбрасывает исключение раньше вызова этого метода.
        BRefModeHelper.AppendArguments(settings, context, args, normalizeEachToMiddle: true);
    }
}
