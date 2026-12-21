// -*- coding: utf-8 -*-
using Microsoft.UI;

using Windows.UI;

namespace KTools_App.UI;

/// <summary>
/// Константы цветов для категорий скриптов.
/// Вынесены из <see cref="KTools_App.Core.AppConstants"/> в UI-слой, так как используют WinUI-типы.
/// </summary>
public static class CategoryColors
{
    public static readonly Color VideoBg = ColorHelper.FromArgb(0x33, 0x1B, 0x9D, 0xE3);
    public static readonly Color VideoFg = ColorHelper.FromArgb(0xFF, 0x1B, 0x9D, 0xE3);

    public static readonly Color AudioBg = ColorHelper.FromArgb(0x33, 0x28, 0xCA, 0xC6);
    public static readonly Color AudioFg = ColorHelper.FromArgb(0xFF, 0x28, 0xCA, 0xC6);

    public static readonly Color ContainersBg = ColorHelper.FromArgb(0x33, 0xEB, 0x6E, 0x4D);
    public static readonly Color ContainersFg = ColorHelper.FromArgb(0xFF, 0xEB, 0x6E, 0x4D);

    public static readonly Color SubtitlesBg = ColorHelper.FromArgb(0x33, 0xA8, 0x78, 0xE8);
    public static readonly Color SubtitlesFg = ColorHelper.FromArgb(0xFF, 0xA8, 0x78, 0xE8);

    public static readonly Color NetworkBg = ColorHelper.FromArgb(0x33, 0xE8, 0x4D, 0x6E);
    public static readonly Color NetworkFg = ColorHelper.FromArgb(0xFF, 0xE8, 0x4D, 0x6E);

    public static readonly Color ToolsBg = ColorHelper.FromArgb(0x33, 0xF0, 0xA3, 0x30);
    public static readonly Color ToolsFg = ColorHelper.FromArgb(0xFF, 0xF0, 0xA3, 0x30);

    public static readonly Color DefaultBg = ColorHelper.FromArgb(0x33, 0xFF, 0xFF, 0xFF);
    public static readonly Color DefaultFg = ColorHelper.FromArgb(0xFF, 0xFF, 0xFF, 0xFF);
}
