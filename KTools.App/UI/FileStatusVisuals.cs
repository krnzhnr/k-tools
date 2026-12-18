// -*- coding: utf-8 -*-
using KTools_App.Core;

using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace KTools_App.UI;

/// <summary>
/// Визуальные элементы состояния обработки файла в очереди: видимость кольцевого прогресс-бара
/// и иконки статуса, системная иконка и её кисть.
/// Вынесены из <see cref="FileQueueItem"/> в UI-слой, так как используют WinUI-типы.
/// </summary>
public static class FileStatusVisuals
{
    // Кисти создаются лениво: статическая инициализация WinRT-объектов падает в headless-тестах.
    private static readonly Lazy<SolidColorBrush> CompletedBrush = new(() => new SolidColorBrush(ColorHelper.FromArgb(255, 34, 180, 115))); // Зелёный
    private static readonly Lazy<SolidColorBrush> FailedBrush = new(() => new SolidColorBrush(ColorHelper.FromArgb(255, 232, 17, 35))); // Красный
    private static readonly Lazy<SolidColorBrush> CancelledBrush = new(() => new SolidColorBrush(ColorHelper.FromArgb(255, 128, 128, 128))); // Серый
    private static readonly Lazy<SolidColorBrush> SecondaryFallbackBrush = new(() => new SolidColorBrush(ColorHelper.FromArgb(255, 150, 150, 150))); // Нейтральный вторичный

    /// <summary>
    /// Видимость кольцевого прогресс-бара. Показывается только в состоянии Processing.
    /// </summary>
    public static Visibility ProgressRingVisibility(FileProcessingState state) =>
        state == FileProcessingState.Processing ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>
    /// Видимость иконки статуса обработки файла. Скрывает иконку во время выполнения активной обработки файла,
    /// чтобы вместо неё отображался кольцевой индикатор прогресса (ProgressRing).
    /// </summary>
    public static Visibility StatusIconVisibility(FileProcessingState state) =>
        ProgressRingVisibility(state) == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;

    /// <summary>
    /// Иконка статуса обработки файла.
    /// </summary>
    public static Symbol StatusIcon(FileProcessingState state) => state switch
    {
        FileProcessingState.Completed or FileProcessingState.Skipped or FileProcessingState.PartiallySucceeded => Symbol.Accept,
        FileProcessingState.Failed or FileProcessingState.Cancelled => Symbol.Cancel,
        _ => Symbol.Clock
    };

    /// <summary>
    /// Цвет иконки статуса.
    /// </summary>
    public static Brush StatusIconBrush(FileProcessingState state)
    {
        switch (state)
        {
            case FileProcessingState.Completed:
            case FileProcessingState.Skipped:
                return CompletedBrush.Value;
            case FileProcessingState.Failed:
                return FailedBrush.Value;
            case FileProcessingState.Cancelled:
                if (Application.Current != null &&
                    Application.Current.Resources.TryGetValue("TextFillColorTertiaryBrush", out var tertObj) &&
                    tertObj is Brush tertBrush)
                {
                    return tertBrush;
                }
                return CancelledBrush.Value;
            default:
                if (Application.Current != null &&
                    Application.Current.Resources.TryGetValue("TextFillColorSecondaryBrush", out var secObj) &&
                    secObj is Brush secBrush)
                {
                    return secBrush;
                }
                return SecondaryFallbackBrush.Value;
        }
    }
}
