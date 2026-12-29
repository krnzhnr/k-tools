// -*- coding: utf-8 -*-
using System.Numerics;

using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;

using Windows.Foundation;
using Windows.UI;
using Windows.UI.ViewManagement;

namespace KTools_App.UI.Controls;

/// <summary>
/// Неблокирующий оверлей новогодней темы «Тёплая гирлянда».
/// Рендерится нативно через Microsoft.UI.Composition (GPU, compositor-поток).
/// </summary>
public sealed partial class HolidayOverlayControl : UserControl
{
    private const int SnowflakeCount = 26;
    private const double GarlandDropMin = 10.0;
    private const double GarlandDropMax = 24.0;
    private const double GarlandSpanWidth = 140.0;

    private static readonly Color[] WarmBulbColors =
    {
        Color.FromArgb(255, 255, 224, 150), // тёплый золотой
        Color.FromArgb(255, 255, 196, 110), // янтарный
        Color.FromArgb(255, 255, 240, 200), // мягкий кремовый
        Color.FromArgb(255, 255, 180, 120), // тёплый персиковый
    };

    private readonly UISettings _uiSettings = new();
    private Compositor? _compositor;
    private ContainerVisual? _snowContainer;
    private ContainerVisual? _garlandContainer;
    private double _lastWidth;
    private double _lastHeight;
    private bool _isActive;

    public HolidayOverlayControl()
    {
        InitializeComponent();
        Loaded += HolidayOverlayControl_Loaded;
        Unloaded += HolidayOverlayControl_Unloaded;
        SizeChanged += HolidayOverlayControl_SizeChanged;
    }

    /// <summary>
    /// Возвращает true, если текущая дата попадает в новогодний сезон (15 декабря — 15 января).
    /// </summary>
    public static bool IsHolidaySeasonNow()
    {
        DateTime now = DateTime.Now;
        return (now.Month == 12 && now.Day >= 15) || (now.Month == 1 && now.Day <= 15);
    }

    private void HolidayOverlayControl_Loaded(object sender, RoutedEventArgs e)
    {
        _isActive = IsHolidaySeasonNow();
        Visibility = _isActive ? Visibility.Visible : Visibility.Collapsed;
        if (!_isActive)
        {
            return;
        }

        _compositor = ElementCompositionPreview.GetElementVisual(this).Compositor;
        RebuildScene(ActualWidth, ActualHeight);
    }

    private void HolidayOverlayControl_Unloaded(object sender, RoutedEventArgs e)
    {
        ClearVisuals();
    }

    private void HolidayOverlayControl_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!_isActive || _compositor is null)
        {
            return;
        }

        if (e.NewSize.Width <= 1 || e.NewSize.Height <= 1)
        {
            return;
        }

        if (Math.Abs(e.NewSize.Width - _lastWidth) < 2 && Math.Abs(e.NewSize.Height - _lastHeight) < 2)
        {
            return;
        }

        RebuildScene(e.NewSize.Width, e.NewSize.Height);
    }

    private void RebuildScene(double width, double height)
    {
        if (_compositor is null || width <= 1 || height <= 1)
        {
            return;
        }

        _lastWidth = width;
        _lastHeight = height;

        ClearVisuals();

        bool animationsEnabled = _uiSettings.AnimationsEnabled;
        BuildGarland(width, animationsEnabled);
        BuildSnowflakes(width, height, animationsEnabled);
    }

    private void BuildGarland(double width, bool animationsEnabled)
    {
        if (_compositor is null)
        {
            return;
        }

        int spans = Math.Max(3, (int)Math.Round(width / GarlandSpanWidth));
        double spanWidth = width / spans;

        // Векторный провод с мягким провисанием
        PathFigure figure = new()
        {
            StartPoint = new Point(0, GarlandDropMin * 0.6),
            IsClosed = false,
            IsFilled = false
        };

        List<Point> bulbPoints = new();
        for (int i = 0; i < spans; i++)
        {
            double x0 = i * spanWidth;
            double x2 = (i + 1) * spanWidth;
            double x1 = x0 + (spanWidth * 0.5);
            double sagY = (i % 2 == 0) ? GarlandDropMax : GarlandDropMax - 4;
            double endY = (i == spans - 1) ? GarlandDropMin * 0.6 : GarlandDropMin;

            figure.Segments.Add(new QuadraticBezierSegment
            {
                Point1 = new Point(x1, sagY),
                Point2 = new Point(x2, endY)
            });

            // 3 лампочки на каждую дугу по квадратичной кривой Безье
            double[] ts = { 0.25, 0.5, 0.75 };
            Point p0 = i == 0 ? new Point(0, GarlandDropMin * 0.6) : new Point(x0, GarlandDropMin);
            Point p1 = new(x1, sagY);
            Point p2 = new(x2, endY);
            foreach (double t in ts)
            {
                double inv = 1.0 - t;
                double bx = (inv * inv * p0.X) + (2 * inv * t * p1.X) + (t * t * p2.X);
                double by = (inv * inv * p0.Y) + (2 * inv * t * p1.Y) + (t * t * p2.Y);
                bulbPoints.Add(new Point(bx, by));
            }
        }

        PathGeometry geometry = new();
        geometry.Figures.Add(figure);
        GarlandWire.Data = geometry;

        // Лампочки и мягкие ореолы свечения на Composition API
        _garlandContainer = _compositor.CreateContainerVisual();
        _garlandContainer.Size = new Vector2((float)width, 44f);
        ElementCompositionPreview.SetElementChildVisual(GarlandLightsHost, _garlandContainer);

        // Мягкое тёплое свечение вдоль всей гирлянды сверху
        SpriteVisual topGlow = _compositor.CreateSpriteVisual();
        topGlow.Size = new Vector2((float)width, 120f);
        topGlow.Offset = new Vector3(0f, -20f, 0f);
        CompositionLinearGradientBrush topGlowBrush = _compositor.CreateLinearGradientBrush();
        topGlowBrush.MappingMode = CompositionMappingMode.Relative;
        topGlowBrush.StartPoint = new Vector2(0.5f, 0f);
        topGlowBrush.EndPoint = new Vector2(0.5f, 1f);
        topGlowBrush.ColorStops.Add(_compositor.CreateColorGradientStop(0.0f, Color.FromArgb(48, 255, 190, 95)));
        topGlowBrush.ColorStops.Add(_compositor.CreateColorGradientStop(0.45f, Color.FromArgb(18, 255, 180, 90)));
        topGlowBrush.ColorStops.Add(_compositor.CreateColorGradientStop(1.0f, Color.FromArgb(0, 255, 180, 90)));
        topGlow.Brush = topGlowBrush;
        _garlandContainer.Children.InsertAtTop(topGlow);

        Random rng = new(2026);
        // Декоративная анимация гирлянды, криптостойкий ГСЧ здесь не требуется.
#pragma warning disable CA5394
        for (int i = 0; i < bulbPoints.Count; i++)
        {
            Point pt = bulbPoints[i];
            Color color = WarmBulbColors[i % WarmBulbColors.Length];

            // Мягкий боке-ореол (круглый радиальный градиент на GPU)
            float haloSize = 36f + (float)(rng.NextDouble() * 12.0);
            SpriteVisual halo = _compositor.CreateSpriteVisual();
            halo.Size = new Vector2(haloSize, haloSize);
            halo.Offset = new Vector3((float)pt.X - (haloSize / 2f), (float)pt.Y - (haloSize / 2f) + 3f, 0f);
            halo.Brush = CreateRadialGlowBrush(_compositor, Color.FromArgb(135, color.R, color.G, color.B), Color.FromArgb(0, color.R, color.G, color.B));
            halo.Opacity = 0.85f;

            // Яркая сердцевина лампочки
            float coreSize = 6.5f;
            SpriteVisual core = _compositor.CreateSpriteVisual();
            core.Size = new Vector2(coreSize, coreSize);
            core.Offset = new Vector3((float)pt.X - (coreSize / 2f), (float)pt.Y - (coreSize / 2f) + 3f, 0f);
            core.Brush = CreateRadialGlowBrush(_compositor, Color.FromArgb(255, 255, 252, 235), Color.FromArgb(0, color.R, color.G, color.B));
            core.Opacity = 0.96f;

            if (animationsEnabled)
            {
                double periodSeconds = 2.6 + (rng.NextDouble() * 2.8);
                double delaySeconds = rng.NextDouble() * 2.5;
                float minHalo = 0.35f + (float)(rng.NextDouble() * 0.25);

                ScalarKeyFrameAnimation haloAnim = _compositor.CreateScalarKeyFrameAnimation();
                haloAnim.InsertKeyFrame(0.0f, 0.82f);
                haloAnim.InsertKeyFrame(0.5f, minHalo);
                haloAnim.InsertKeyFrame(1.0f, 0.82f);
                haloAnim.Duration = TimeSpan.FromSeconds(periodSeconds);
                haloAnim.DelayTime = TimeSpan.FromSeconds(delaySeconds);
                haloAnim.IterationBehavior = AnimationIterationBehavior.Forever;
                halo.StartAnimation(nameof(Visual.Opacity), haloAnim);

                ScalarKeyFrameAnimation coreAnim = _compositor.CreateScalarKeyFrameAnimation();
                coreAnim.InsertKeyFrame(0.0f, 1.0f);
                coreAnim.InsertKeyFrame(0.5f, 0.65f);
                coreAnim.InsertKeyFrame(1.0f, 1.0f);
                coreAnim.Duration = TimeSpan.FromSeconds(periodSeconds);
                coreAnim.DelayTime = TimeSpan.FromSeconds(delaySeconds);
                coreAnim.IterationBehavior = AnimationIterationBehavior.Forever;
                core.StartAnimation(nameof(Visual.Opacity), coreAnim);
            }

            _garlandContainer.Children.InsertAtTop(halo);
            _garlandContainer.Children.InsertAtTop(core);
        }
#pragma warning restore CA5394
    }

    private void BuildSnowflakes(double width, double height, bool animationsEnabled)
    {
        if (_compositor is null)
        {
            return;
        }

        _snowContainer = _compositor.CreateContainerVisual();
        _snowContainer.Size = new Vector2((float)width, (float)height);
        ElementCompositionPreview.SetElementChildVisual(SnowHost, _snowContainer);

        Random rng = new(42026);
        // Декоративное распределение снежинок, криптостойкий ГСЧ здесь не требуется.
#pragma warning disable CA5394
        for (int i = 0; i < SnowflakeCount; i++)
        {
            // 3 слоя глубины: мелкие чёткие, средние, крупные мягкие боке
            int layer = i % 3;
            float size = layer switch
            {
                0 => 3.5f + (float)(rng.NextDouble() * 2.5),
                1 => 6.5f + (float)(rng.NextDouble() * 3.5),
                _ => 11.0f + (float)(rng.NextDouble() * 6.0)
            };

            byte centerAlpha = layer switch
            {
                0 => (byte)(75 + rng.Next(45)),
                1 => (byte)(50 + rng.Next(35)),
                _ => (byte)(28 + rng.Next(22))
            };

            SpriteVisual flake = _compositor.CreateSpriteVisual();
            flake.Size = new Vector2(size, size);
            flake.Brush = CreateRadialGlowBrush(
                _compositor,
                Color.FromArgb(centerAlpha, 240, 245, 255),
                Color.FromArgb(0, 220, 235, 255));

            float startX = (float)(rng.NextDouble() * width);
            float startY = (float)(rng.NextDouble() * height);
            flake.Offset = new Vector3(startX, startY, 0f);

            if (animationsEnabled)
            {
                double fallDuration = layer switch
                {
                    0 => 18.0 + (rng.NextDouble() * 10.0),
                    1 => 13.0 + (rng.NextDouble() * 8.0),
                    _ => 9.5 + (rng.NextDouble() * 6.0)
                };

                float sway = 10f + (float)(rng.NextDouble() * 18.0);
                if (rng.Next(2) == 0)
                {
                    sway = -sway;
                }

                // Бесконечное плавное падение сверху вниз с мягким покачиванием
                Vector3KeyFrameAnimation fallAnim = _compositor.CreateVector3KeyFrameAnimation();
                fallAnim.InsertKeyFrame(0.0f, new Vector3(startX, -size * 2f, 0f));
                fallAnim.InsertKeyFrame(0.25f, new Vector3(startX + sway, (float)(height * 0.25), 0f));
                fallAnim.InsertKeyFrame(0.50f, new Vector3(startX - (sway * 0.6f), (float)(height * 0.50), 0f));
                fallAnim.InsertKeyFrame(0.75f, new Vector3(startX + (sway * 0.8f), (float)(height * 0.75), 0f));
                fallAnim.InsertKeyFrame(1.0f, new Vector3(startX, (float)(height + size * 2f), 0f));
                fallAnim.Duration = TimeSpan.FromSeconds(fallDuration);
                fallAnim.DelayTime = TimeSpan.FromSeconds(rng.NextDouble() * fallDuration);
                fallAnim.IterationBehavior = AnimationIterationBehavior.Forever;

                flake.StartAnimation(nameof(Visual.Offset), fallAnim);
            }

            _snowContainer.Children.InsertAtTop(flake);
        }
#pragma warning restore CA5394
    }

    private static CompositionRadialGradientBrush CreateRadialGlowBrush(
        Compositor compositor,
        Color innerColor,
        Color outerColor)
    {
        CompositionRadialGradientBrush brush = compositor.CreateRadialGradientBrush();
        brush.MappingMode = CompositionMappingMode.Relative;
        brush.EllipseCenter = new Vector2(0.5f, 0.5f);
        brush.EllipseRadius = new Vector2(0.5f, 0.5f);
        brush.ColorStops.Add(compositor.CreateColorGradientStop(0.0f, innerColor));
        brush.ColorStops.Add(compositor.CreateColorGradientStop(0.42f, Color.FromArgb((byte)(innerColor.A / 2), innerColor.R, innerColor.G, innerColor.B)));
        brush.ColorStops.Add(compositor.CreateColorGradientStop(1.0f, outerColor));
        return brush;
    }

    private void ClearVisuals()
    {
        ElementCompositionPreview.SetElementChildVisual(SnowHost, null);
        ElementCompositionPreview.SetElementChildVisual(GarlandLightsHost, null);
        _snowContainer?.Dispose();
        _snowContainer = null;
        _garlandContainer?.Dispose();
        _garlandContainer = null;
        GarlandWire.Data = null;
    }
}
