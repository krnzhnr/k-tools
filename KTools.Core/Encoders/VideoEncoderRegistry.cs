// -*- coding: utf-8 -*-
namespace KTools_App.Encoders;

/// <summary>
/// Реестр всех доступных видео-энкодеров в системе.
/// Отфильтровывает энкодеры, которые не поддерживаются аппаратным обеспечением.
/// </summary>
public class VideoEncoderRegistry
{
    private readonly IReadOnlyList<IVideoEncoder> _allEncoders;
    private readonly IHardwareCapabilityCache _hardwareCache;

    public VideoEncoderRegistry(IEnumerable<IVideoEncoder> allEncoders, IHardwareCapabilityCache hardwareCache)
    {
        _allEncoders = (allEncoders ?? throw new ArgumentNullException(nameof(allEncoders))).ToList();
        _hardwareCache = hardwareCache ?? throw new ArgumentNullException(nameof(hardwareCache));
    }

    /// <summary>
    /// Возвращает список энкодеров, которые поддерживаются в текущей конфигурации оборудования.
    /// Этот список используется для заполнения UI и валидации.
    /// </summary>
    public IReadOnlyList<IVideoEncoder> GetAvailableEncoders()
    {
        return _allEncoders.Where(IsEncoderSupported).ToList();
    }

    /// <summary>
    /// Все зарегистрированные энкодеры независимо от результата пробы оборудования.
    /// Нужны для нормализации настроек: сохранённые ключи NVENC и других энкодеров
    /// не должны удаляться, если проба возможностей ещё не завершилась или видеоадаптер сменился.
    /// </summary>
    public IReadOnlyList<IVideoEncoder> RegisteredEncoders => _allEncoders;

    /// <summary>
    /// Находит энкодер по его стабильному идентификатору (например, "nvenc", "x265").
    /// Если энкодер не найден или не поддерживается, возвращает null.
    /// </summary>
    public IVideoEncoder? GetEncoderById(string stableId)
    {
        return GetAvailableEncoders().FirstOrDefault(e => e.StableId == stableId);
    }

    /// <summary>
    /// Возвращает true, если проба подтвердила рабочий scale_cuda:
    /// конвертацию пиксельного формата можно держать целиком на GPU.
    /// Иначе действует прежний CPU-путь через -pix_fmt (фолбэк без повторного запуска).
    /// </summary>
    public bool IsGpuFormatConversionSupported => _hardwareCache.IsNvencScaleCudaSupported;

    private bool IsEncoderSupported(IVideoEncoder encoder)
    {
        return encoder.IsSupported(_hardwareCache);
    }
}
