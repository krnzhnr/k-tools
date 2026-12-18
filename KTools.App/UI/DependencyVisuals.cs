// -*- coding: utf-8 -*-
using Microsoft.UI;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace KTools_App.UI;

/// <summary>
/// Визуальные элементы карточек зависимостей: системная иконка и кисти категорий.
/// Вынесены из <see cref="KTools_App.Core.DependencyInfo"/> в UI-слой, так как используют WinUI-типы.
/// </summary>
public static class DependencyVisuals
{
    /// <summary>
    /// Возвращает соответствующую системную иконку WinUI для отображения на карточке.
    /// </summary>
    public static Symbol IconSymbol(string iconName) => iconName.ToLowerInvariant() switch
    {
        "video" => Symbol.Video,
        "share" => Symbol.Share,
        "audio" => Symbol.Audio,
        "music" => Symbol.Audio,
        "headphone" => Symbol.Audio,
        "globe" => Symbol.Globe,
        _ => Symbol.Document
    };

    /// <summary>
    /// Возвращает цвет фона подложки иконки с прозрачностью 20% в зависимости от типа зависимости.
    /// </summary>
    public static Brush CategoryBackground(string key) => key.ToLowerInvariant() switch
    {
        "ffmpeg" => new SolidColorBrush(ColorHelper.FromArgb(0x33, 0x1B, 0x9D, 0xE3)),       // Голубой
        // Ишью 54: QAAC поставляется в архиве FFmpeg — та же голубая гамма.
        "qaac" => new SolidColorBrush(ColorHelper.FromArgb(0x33, 0x1B, 0x9D, 0xE3)),           // Голубой
        "mkvtoolnix" => new SolidColorBrush(ColorHelper.FromArgb(0x33, 0xEB, 0x6E, 0x4D)),   // Терракотовый
        "eac3to" => new SolidColorBrush(ColorHelper.FromArgb(0x33, 0x28, 0xCA, 0xC6)),       // Бирюзовый
        "dee" => new SolidColorBrush(ColorHelper.FromArgb(0x33, 0x28, 0xCA, 0xC6)),          // Бирюзовый
        "eac3to_decoders" => new SolidColorBrush(ColorHelper.FromArgb(0x33, 0x28, 0xCA, 0xC6)), // Бирюзовый
        "yt-dlp" => new SolidColorBrush(CategoryColors.NetworkBg),
        "node" => new SolidColorBrush(CategoryColors.NetworkBg),
        "whisper_cpu" or "whisper_cuda" => new SolidColorBrush(CategoryColors.SubtitlesBg),
        _ => new SolidColorBrush(ColorHelper.FromArgb(0x33, 0xFF, 0xFF, 0xFF))
    };

    /// <summary>
    /// Возвращает основной контрастный цвет иконки в зависимости от типа зависимости.
    /// </summary>
    public static Brush CategoryForeground(string key) => key.ToLowerInvariant() switch
    {
        "ffmpeg" => new SolidColorBrush(ColorHelper.FromArgb(0xFF, 0x1B, 0x9D, 0xE3)),
        // Ишью 54: QAAC поставляется в архиве FFmpeg — та же голубая гамма.
        "qaac" => new SolidColorBrush(ColorHelper.FromArgb(0xFF, 0x1B, 0x9D, 0xE3)),
        "mkvtoolnix" => new SolidColorBrush(ColorHelper.FromArgb(0xFF, 0xEB, 0x6E, 0x4D)),
        "eac3to" => new SolidColorBrush(ColorHelper.FromArgb(0xFF, 0x28, 0xCA, 0xC6)),
        "dee" => new SolidColorBrush(ColorHelper.FromArgb(0xFF, 0x28, 0xCA, 0xC6)),
        "eac3to_decoders" => new SolidColorBrush(ColorHelper.FromArgb(0xFF, 0x28, 0xCA, 0xC6)),
        "yt-dlp" => new SolidColorBrush(CategoryColors.NetworkFg),
        "node" => new SolidColorBrush(CategoryColors.NetworkFg),
        "whisper_cpu" or "whisper_cuda" => new SolidColorBrush(CategoryColors.SubtitlesFg),
        _ => new SolidColorBrush(ColorHelper.FromArgb(0xFF, 0xFF, 0xFF, 0xFF))
    };
}
