// -*- coding: utf-8 -*-
using KTools_App.Core;

namespace KTools_App.Encoders;

/// <summary>
/// Общий контракт для всех видео-энкодеров (NVENC, x265, и др.).
/// Реализации должны быть потокобезопасными (stateless Singleton),
/// получая состояние только через передаваемые параметры.
/// </summary>
public interface IVideoEncoder
{
    /// <summary>
    /// Стабильный идентификатор для сохранения в конфигах (например, "nvenc", "x265").
    /// </summary>
    string StableId { get; }

    /// <summary>
    /// Отображаемое имя энкодера для пользовательского интерфейса (например, "NVENC (GPU)").
    /// </summary>
    string DisplayName { get; }

    /// <summary>
    /// Возвращает имя кодека FFmpeg на основе настроек (например, "hevc_nvenc", "h264_nvenc", "libx265").
    /// </summary>
    string GetFfmpegCodecName(Dictionary<string, object> settings);

    /// <summary>
    /// Возвращает формат пикселей (pix_fmt) с учётом переданного контекста.
    /// </summary>
    string GetPixelFormat(EncoderSharedContext context);

    /// <summary>
    /// Возвращает декларативную схему настроек, специфичных только для данного энкодера.
    /// Поддерживает динамическую генерацию опций и доступных полей на основе текущих настроек (например, выбранного кодека).
    /// </summary>
    List<SettingField> GetEncoderSettings(Dictionary<string, object>? currentSettings = null, IHardwareCapabilityCache? hardwareCache = null);

    /// <summary>
    /// Формирует аргументы кодирования FFmpeg (-c:v ... -preset ... -b:v ...).
    /// </summary>
    List<string> BuildEncoderArguments(Dictionary<string, object> settings, EncoderSharedContext context);

    /// <summary>
    /// Возвращает GPU-фильтр конвертации пиксельного формата для цепочки -vf
    /// (например, "scale_cuda=format=p010le") или null, если конвертация не нужна
    /// (исходник уже целевой битности) либо энкодер её не поддерживает.
    /// Фильтр рассчитан на кадры в памяти GPU и вставляется первым в цепочку.
    /// </summary>
    string? GetGpuFormatFilter(Dictionary<string, object> settings, EncoderSharedContext context);

    /// <summary>
    /// Возвращает GPU-фильтр изменения разрешения для цепочки -vf
    /// (например, "scale_cuda=1920:1080:interp_algo=4") или null, если энкодер
    /// не умеет масштабировать на GPU (программный CPU-энкодер).
    /// Фильтр рассчитан на кадры в памяти GPU и вставляется первым в цепочку.
    /// </summary>
    string? GetGpuResizeFilter(Dictionary<string, object> settings, EncoderSharedContext context, int width, int height, string algorithm);

    /// <summary>
    /// Асинхронно формирует входные аргументы FFmpeg (например, аппаратное декодирование -hwaccel).
    /// </summary>
    Task<List<string>> BuildInputArgumentsAsync(MediaStructure mediaStructure, CancellationToken ct);

    /// <summary>
    /// Возвращает тег контейнера (например, "hvc1"). Возвращает null, если тег не требуется.
    /// </summary>
    string? GetContainerTag(Dictionary<string, object> settings, EncoderSharedContext context);

    /// <summary>
    /// Проверяет, поддерживается ли данный энкодер на текущем аппаратном обеспечении системы.
    /// </summary>
    bool IsSupported(IHardwareCapabilityCache hardwareCache);
}
