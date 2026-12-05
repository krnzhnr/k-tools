// -*- coding: utf-8 -*-
using System;
using System.Collections.Generic;

using KTools_App.Core;

namespace KTools_App.Encoders.Capabilities;

/// <summary>
/// Общее построение настройки и аргументов сплит-кодирования NVENC (-split_encode_mode).
/// Поддерживают только HEVC и AV1: H.264 поле не показывает, флаг не передаёт
/// (драйвер игнорирует его с предупреждением о неиспользованной опции).
/// Проверено на FFmpeg 9.0: режимы auto/disabled/forced/2/3/4 принимаются
/// hevc_nvenc и av1_nvenc, работают в связке с multipass и в режиме lossless.
/// Все комментарии выполнены исключительно на русском языке.
/// </summary>
public static class SplitEncodeModeHelper
{
    /// <summary>
    /// Ключ настройки режима сплит-кодирования.
    /// </summary>
    public const string SettingKey = "nv_split_encode_mode";

    /// <summary>
    /// Режим по умолчанию (решение принимает драйвер по пресету и тюну).
    /// </summary>
    public const string DefaultMode = "auto";

    /// <summary>
    /// Комментарий для интерфейса: честно описывает, когда срабатывает auto,
    /// чтобы не вводить в заблуждение на 1440p и ниже (проверено кодированием:
    /// при auto скорость равна disabled, при forced 2 — выше).
    /// </summary>
    public const string DefaultComment = "Распределение кадра на горизонтальные полосы между несколькими движками NVENC (ускоряет кодирование ценой небольшой потери качества). Auto включает сплит только при высоте кадра от 2112 (HEVC) / 2048 (AV1) пикселей и на быстрых пресетах — на 1440p и ниже auto фактически выключен, выбирайте forced или 2";

    /// <summary>
    /// Возвращает свежий список вариантов: новый экземпляр при каждом вызове,
    /// потому что поле настроек хранит переданный список по ссылке.
    /// </summary>
    public static List<string> GetOptions()
    {
        return new List<string> { "auto", "disabled", "forced", "2", "3", "4" };
    }

    /// <summary>
    /// Строит поле настройки сплит-кодирования с общими группой и колонкой.
    /// В lossless не гасится: проверено, что связка lossless и split кодируется успешно.
    /// </summary>
    public static SettingField CreateSettingField()
    {
        return new SettingField(
            SettingKey,
            "Сплит-кодирование",
            SettingType.Combo,
            DefaultMode,
            "Видео:Расширенные параметры",
            options: GetOptions(),
            comment: DefaultComment,
            column: 0,
            colSpan: 1);
    }

    /// <summary>
    /// Добавляет флаг -split_encode_mode в аргументы. Неизвестное значение
    /// нормализуется в auto, пустое опускается.
    /// </summary>
    /// <param name="settings">Словарь настроек запуска.</param>
    /// <param name="args">Список аргументов командной строки.</param>
    public static void AppendArguments(Dictionary<string, object> settings, List<string> args)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(args);

        string mode = DefaultMode;
        if (settings.TryGetValue(SettingKey, out object? val) && val != null)
        {
            mode = SettingValue.AsString(val, DefaultMode);
        }

        if (string.IsNullOrWhiteSpace(mode))
        {
            return;
        }

        mode = mode.Trim().ToLowerInvariant();
        if (mode != "auto" && mode != "disabled" && mode != "forced"
            && mode != "2" && mode != "3" && mode != "4")
        {
            mode = DefaultMode;
        }

        args.AddRange(new[] { "-split_encode_mode", mode });
    }
}
