// -*- coding: utf-8 -*-
using System.Threading.Tasks;

namespace KTools_App.Encoders;

/// <summary>
/// Интерфейс кэша аппаратных возможностей устройства.
/// Предоставляет синхронный доступ к информации о поддерживаемом аппаратном ускорении.
/// </summary>
public interface IHardwareCapabilityCache
{
    /// <summary>
    /// Возвращает true, если проба завершилась успешно и значения свойств ниже актуальны.
    /// До завершения пробы аппаратное кодирование считается недоступным; после сбоя
    /// следующий вызов <see cref="InitializeAsync"/> выполнит опрос заново.
    /// </summary>
    bool IsInitialized { get; }

    /// <summary>
    /// Номер поколения результата пробы: увеличивается каждый раз, когда значения
    /// возможностей становятся актуальными (первый опрос, повторный опрос после сброса).
    /// По нему построенный интерфейс понимает, что схема настроек устарела.
    /// </summary>
    int CapabilityGeneration { get; }

    /// <summary>
    /// Возникает по завершении каждой пробы: интерфейс пересобирает схемы,
    /// зависящие от аппаратных возможностей.
    /// </summary>
    event EventHandler? CapabilitiesInitialized;

    /// <summary>
    /// Возвращает true, если в системе обнаружена поддержка видеокарт NVIDIA (NVENC).
    /// </summary>
    bool IsNvencSupported { get; }

    /// <summary>
    /// Возвращает true, если видеокарта и драйвер NVIDIA поддерживают режим Temporal AQ (-temporal-aq 1).
    /// </summary>
    bool IsNvencTemporalAqSupported { get; }

    /// <summary>
    /// Возвращает true, если видеокарта и драйвер NVIDIA поддерживают аппаратное кодирование AV1 (av1_nvenc).
    /// </summary>
    bool IsNvencAv1Supported { get; }

    /// <summary>
    /// Возвращает true, если доступна GPU-конвертация формата через scale_cuda.
    /// Проверяется функциональной пробой цепочки hwupload_cuda + scale_cuda:
    /// при true конвертация в 10 бит идёт целиком на GPU, при false — на CPU.
    /// </summary>
    bool IsNvencScaleCudaSupported { get; }

    /// <summary>
    /// Асинхронно инициализирует кэш, выполняя необходимые системные проверки.
    /// Должно вызываться один раз при старте приложения.
    /// </summary>
    Task InitializeAsync();

    /// <summary>
    /// Сбрасывает кэш, заставляя повторно выполнить проверки при следующем вызове InitializeAsync.
    /// Используется, когда изменились условия обнаружения (например, после установки FFmpeg).
    /// </summary>
    void Invalidate();
}
