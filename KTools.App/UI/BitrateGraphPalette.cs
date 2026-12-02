// -*- coding: utf-8 -*-
using System;

using Windows.UI;
using Windows.UI.ViewManagement;

using Microsoft.UI;

namespace KTools_App.UI;

/// <summary>
/// Палитра GPU-графика анализа битрейта (ишью 102).
/// В обычном режиме — фирменная неоновая гамма на тёмной подложке.
/// В High Contrast неоновые подписи нечитаемы, поэтому палитра строится
/// только из системных цветов текущей контрастной темы (контраст от 4.5:1).
/// Чистая функция без зависимости от окна — покрывается юнит-тестами.
/// </summary>
internal static class BitrateGraphPalette
{
    /// <summary>
    /// Набор цветов одного кадра графика.
    /// </summary>
    internal sealed record GraphColors(
        Color Background,
        Color Bar,
        Color BarFill,
        Color Trend,
        Color Keyframe,
        Color Mean,
        Color GridMinor,
        Color GridMajor,
        Color Text,
        Color ValueText,
        Color Hover);

    /// <summary>
    /// Возвращает палитру графика для обычного или контрастного режима.
    /// </summary>
    /// <param name="highContrast">True — ветка High Contrast на системных цветах.</param>
    /// <param name="getSystemColor">Доступ к системным цветам (UISettings.GetColorValue).</param>
    /// <returns>Набор цветов кадра графика.</returns>
    internal static GraphColors Resolve(bool highContrast, Func<UIColorType, Color> getSystemColor)
    {
        ArgumentNullException.ThrowIfNull(getSystemColor);

        if (!highContrast)
        {
            Color bar = ColorHelper.FromArgb(255, 0, 229, 255);
            return new GraphColors(
                Background: ColorHelper.FromArgb(255, 16, 18, 22),
                Bar: bar,
                BarFill: ColorHelper.FromArgb(64, bar.R, bar.G, bar.B),
                Trend: ColorHelper.FromArgb(240, 255, 52, 64),
                Keyframe: ColorHelper.FromArgb(255, 255, 64, 129),
                Mean: ColorHelper.FromArgb(160, 255, 183, 77),
                GridMinor: ColorHelper.FromArgb(20, 255, 255, 255),
                GridMajor: ColorHelper.FromArgb(30, 255, 255, 255),
                Text: ColorHelper.FromArgb(120, 200, 210, 225),
                ValueText: ColorHelper.FromArgb(140, 0, 229, 255),
                Hover: ColorHelper.FromArgb(200, 255, 255, 255));
        }

        // Ветка High Contrast: только системные цвета текущей темы.
        // Текст и линии — сплошной Foreground на Background (максимальный контраст),
        // акценты — Accent/Complement, сетка — Foreground с пониженной альфой.
        Color background = getSystemColor(UIColorType.Background);
        Color foreground = getSystemColor(UIColorType.Foreground);
        Color accent = getSystemColor(UIColorType.Accent);
        Color complement = getSystemColor(UIColorType.Complement);
        return new GraphColors(
            Background: background,
            Bar: accent,
            BarFill: Color.FromArgb(64, accent.R, accent.G, accent.B),
            Trend: complement,
            Keyframe: foreground,
            Mean: foreground,
            GridMinor: Color.FromArgb(70, foreground.R, foreground.G, foreground.B),
            GridMajor: Color.FromArgb(130, foreground.R, foreground.G, foreground.B),
            Text: foreground,
            ValueText: foreground,
            Hover: foreground);
    }
}
