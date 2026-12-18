// -*- coding: utf-8 -*-
using KTools_App.Core;

using Microsoft.UI.Xaml.Media;

namespace KTools_App.UI;

/// <summary>
/// Кисти оформления карточек скриптов в зависимости от категории медиа.
/// Вынесены из <see cref="ScriptInfo"/> в UI-слой, так как используют WinUI-типы.
/// </summary>
public static class ScriptCategoryVisuals
{
    /// <summary>
    /// Цвет фона для иконки с прозрачностью 20% в зависимости от категории медиа.
    /// </summary>
    public static Brush CategoryBackground(string category) => category.Trim() switch
    {
        AppConstants.ScriptCategory.Video => new SolidColorBrush(CategoryColors.VideoBg),
        AppConstants.ScriptCategory.Audio => new SolidColorBrush(CategoryColors.AudioBg),
        AppConstants.ScriptCategory.Containers => new SolidColorBrush(CategoryColors.ContainersBg),
        AppConstants.ScriptCategory.Subtitles => new SolidColorBrush(CategoryColors.SubtitlesBg),
        AppConstants.ScriptCategory.Network => new SolidColorBrush(CategoryColors.NetworkBg),
        AppConstants.ScriptCategory.Tools => new SolidColorBrush(CategoryColors.ToolsBg),
        _ => new SolidColorBrush(CategoryColors.DefaultBg)
    };

    /// <summary>
    /// Основной контрастный цвет иконки в зависимости от категории медиа.
    /// </summary>
    public static Brush CategoryForeground(string category) => category.Trim() switch
    {
        AppConstants.ScriptCategory.Video => new SolidColorBrush(CategoryColors.VideoFg),
        AppConstants.ScriptCategory.Audio => new SolidColorBrush(CategoryColors.AudioFg),
        AppConstants.ScriptCategory.Containers => new SolidColorBrush(CategoryColors.ContainersFg),
        AppConstants.ScriptCategory.Subtitles => new SolidColorBrush(CategoryColors.SubtitlesFg),
        AppConstants.ScriptCategory.Network => new SolidColorBrush(CategoryColors.NetworkFg),
        AppConstants.ScriptCategory.Tools => new SolidColorBrush(CategoryColors.ToolsFg),
        _ => new SolidColorBrush(CategoryColors.DefaultFg)
    };
}
