// -*- coding: utf-8 -*-
using System.Numerics;

using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Geometry;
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
    private const int SnowflakeFarCount = 10;
    private const int SnowflakeMidCount = 7;
    private const int SnowflakeUpperCount = 5;
    private const int SnowflakeNearCount = 3;
    private const int SnowflakeBokehCount = 4;

    private const double GarlandDropMin = 2.0;
    private const double GarlandDropMax = 40.0;
    private const double GarlandSpanWidth = 250.0;
    private const float BulbWidth = 6f;
    private const float BulbHeight = 9f;

    private static readonly Color[] WarmBulbColors =
    {
        Color.FromArgb(255, 255, 224, 150), // тёплый золотой
        Color.FromArgb(255, 255, 196, 110), // янтарный
        Color.FromArgb(255, 255, 240, 200), // мягкий кремовый
        Color.FromArgb(255, 255, 180, 120), // тёплый персиковый
    };

    private const string AccentBrushResourceKey = "AccentFillColorDefaultBrush";

    private static readonly Color AccentFallback = Color.FromArgb(255, 0x4C, 0xC2, 0xFF);
    private static readonly Color DisabledGray = Color.FromArgb(255, 0x8A, 0x8A, 0x8A);

    /// <summary>
    /// Единый выключатель новогоднего оформления: значение false одним касанием отключает
    /// оверлей, шапки снега и праздничные градиенты кнопок, не ломая остального интерфейса.
    /// </summary>
    public static bool IsHolidayThemeEnabled { get; set; } = true;

    private readonly UISettings _uiSettings = new();
    private Compositor? _compositor;
    private ContainerVisual? _snowContainer;
    private ContainerVisual? _garlandContainer;
    private readonly List<CanvasGeometry> _compositionGeometries = new();
    private readonly List<ContainerVisual> _snowLayers = new();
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

    /// <summary>
    /// Активно ли новогоднее оформление сейчас: включён общий флаг и идёт сезон.
    /// </summary>
    public static bool IsActiveNow() => IsHolidayThemeEnabled && IsHolidaySeasonNow();

    /// <summary>
    /// Строит четыре градиентные кисти кнопок действий от текущего системного акцентного цвета
    /// (высветление сверху вниз к чистому акценту): обычное, наведение, нажатие, недоступное.
    /// </summary>
    public static IReadOnlyList<KeyValuePair<string, LinearGradientBrush>> CreateHolidayActionBrushes()
    {
        Color accent = ReadSystemAccentColor();
        Color top = LerpToWhite(accent, 0.28);
        Color middle = LerpToWhite(accent, 0.12);

        return new[]
        {
            CreateBrushEntry("HolidayActionBackgroundBrush", top, middle, accent),
            CreateBrushEntry(
                "HolidayActionPointerOverBrush",
                Darken(top, 0.92),
                Darken(middle, 0.92),
                Darken(accent, 0.92)),
            CreateBrushEntry(
                "HolidayActionPressedBrush",
                Darken(top, 0.84),
                Darken(middle, 0.84),
                Darken(accent, 0.84)),
            CreateBrushEntry(
                "HolidayActionDisabledBrush",
                Lerp(top, DisabledGray, 0.55),
                Lerp(middle, DisabledGray, 0.55),
                Lerp(accent, DisabledGray, 0.55)),
        };
    }

    private static KeyValuePair<string, LinearGradientBrush> CreateBrushEntry(string key, Color top, Color middle, Color bottom)
    {
        LinearGradientBrush brush = new()
        {
            StartPoint = new Point(0.5, 0),
            EndPoint = new Point(0.5, 1),
        };
        brush.GradientStops.Add(new GradientStop { Color = top, Offset = 0 });
        brush.GradientStops.Add(new GradientStop { Color = middle, Offset = 0.5 });
        brush.GradientStops.Add(new GradientStop { Color = bottom, Offset = 1 });
        return new KeyValuePair<string, LinearGradientBrush>(key, brush);
    }

    private static Color ReadSystemAccentColor()
    {
        ResourceDictionary? resources = Application.Current?.Resources;
        if (resources is not null
            && resources.TryGetValue(AccentBrushResourceKey, out object? resource)
            && resource is SolidColorBrush brush)
        {
            return brush.Color;
        }

        return AccentFallback;
    }

    /// <summary>
    /// Высветляет цвет к белому на долю <paramref name="amount"/> (0 — исходный цвет, 1 — белый).
    /// </summary>
    private static Color LerpToWhite(Color color, double amount) => Lerp(color, Color.FromArgb(255, 255, 255, 255), amount);

    /// <summary>
    /// Затемняет цвет умножением RGB-каналов на <paramref name="factor"/>.
    /// </summary>
    private static Color Darken(Color color, double factor)
    {
        return Color.FromArgb(
            color.A,
            ToChannel(color.R * factor),
            ToChannel(color.G * factor),
            ToChannel(color.B * factor));
    }

    private static Color Lerp(Color from, Color to, double amount)
    {
        double t = Math.Clamp(amount, 0.0, 1.0);
        return Color.FromArgb(
            ToChannel(from.A + ((to.A - from.A) * t)),
            ToChannel(from.R + ((to.R - from.R) * t)),
            ToChannel(from.G + ((to.G - from.G) * t)),
            ToChannel(from.B + ((to.B - from.B) * t)));
    }

    private static byte ToChannel(double value) => (byte)Math.Clamp(Math.Round(value), 0.0, 255.0);

    private void HolidayOverlayControl_Loaded(object sender, RoutedEventArgs e)
    {
        _isActive = IsActiveNow();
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
        if (!_isActive || _compositor is null || width <= 1 || height <= 1)
        {
            return;
        }

        _lastWidth = width;
        _lastHeight = height;

        ClearVisuals();

        bool animationsEnabled = _uiSettings.AnimationsEnabled;
        BuildGarland(Math.Max(100.0, width - 48.0), animationsEnabled);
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

        // Векторный провод с мягким провисанием (строго согласован с точками лампочек)
        double startY = GarlandDropMin;
        PathFigure figure = new()
        {
            StartPoint = new Point(0, startY),
            IsClosed = false,
            IsFilled = false
        };

        List<Point> bulbPoints = new();
        List<Point> bulbTangents = new();
        double currentY = startY;
        for (int i = 0; i < spans; i++)
        {
            double x0 = i * spanWidth;
            double x2 = (i + 1) * spanWidth;
            double x1 = x0 + (spanWidth * 0.5);
            double sagY = GarlandDropMax;
            double endY = (i == spans - 1) ? startY : GarlandDropMin;

            figure.Segments.Add(new QuadraticBezierSegment
            {
                Point1 = new Point(x1, sagY),
                Point2 = new Point(x2, endY)
            });

            // 6 лампочек на каждую дугу по той же самой квадратичной кривой Безье
            double[] ts = { 0.10, 0.26, 0.42, 0.58, 0.74, 0.90 };
            Point p0 = new(x0, currentY);
            Point p1 = new(x1, sagY);
            Point p2 = new(x2, endY);
            foreach (double t in ts)
            {
                double inv = 1.0 - t;
                double bx = (inv * inv * p0.X) + (2 * inv * t * p1.X) + (t * t * p2.X);
                double by = (inv * inv * p0.Y) + (2 * inv * t * p1.Y) + (t * t * p2.Y);
                bulbPoints.Add(new Point(bx, by));

                // Касательная к той же квадратичной Безье: B'(t) = 2(1-t)(P1-P0) + 2t(P2-P1).
                double tx = (2 * inv * (p1.X - p0.X)) + (2 * t * (p2.X - p1.X));
                double ty = (2 * inv * (p1.Y - p0.Y)) + (2 * t * (p2.Y - p1.Y));
                bulbTangents.Add(new Point(tx, ty));
            }

            currentY = endY;
        }

        PathGeometry geometry = new();
        geometry.Figures.Add(figure);
        GarlandWire.Data = geometry;

        // Лампочки, патроны и мягкие ореолы свечения на Composition API
        _garlandContainer = _compositor.CreateContainerVisual();
        _garlandContainer.Size = new Vector2((float)width, 68f);
        ElementCompositionPreview.SetElementChildVisual(GarlandLightsHost, _garlandContainer);

        // Капля лампочки строится один раз и переиспользуется всеми лампами:
        // узкий округлый верх, расширение и округлый низ.
        CompositionPath teardropPath = CreateTeardropCompositionPath();

        Random rng = new(2026);
        // Декоративная анимация гирлянды, криптостойкий ГСЧ здесь не требуется.
#pragma warning disable CA5394
        for (int i = 0; i < bulbPoints.Count; i++)
        {
            Point pt = bulbPoints[i];
            Point tangent = bulbTangents[i];
            Color color = WarmBulbColors[i % WarmBulbColors.Length];

            // Нормаль к проводу в точке касания, направленная вниз (от провода):
            // на дне провисания она строго вертикальна, на склонах — перпендикулярна проводу.
            double tangentLength = Math.Sqrt((tangent.X * tangent.X) + (tangent.Y * tangent.Y));
            double normalX = -(tangent.Y / tangentLength);
            double normalY = tangent.X / tangentLength;
            if (normalY < 0)
            {
                normalX = -normalX;
                normalY = -normalY;
            }

            // Угол отклонения оси капли от вертикали: на дне провисания ~0,
            // на склонах — по нормали к проводу.
            double angle = Math.Atan2(normalX, normalY);
            float haloCenterX = (float)(pt.X + (normalX * (BulbHeight / 2.0)));
            float haloCenterY = (float)(pt.Y + (normalY * (BulbHeight / 2.0)));

            // Мягкий отдельный ореол свечения (без слияния в сплошную полосу)
            float haloSize = 22f + (float)(rng.NextDouble() * 4.0);
            SpriteVisual halo = _compositor.CreateSpriteVisual();
            halo.Size = new Vector2(haloSize, haloSize);
            halo.Offset = new Vector3(haloCenterX - (haloSize / 2f), haloCenterY - (haloSize / 2f), 0f);
            halo.Brush = CreateRadialGlowBrush(_compositor, Color.FromArgb(125, color.R, color.G, color.B), Color.FromArgb(0, color.R, color.G, color.B));
            halo.Opacity = 0.78f;

            // Чёткая тёплая лампочка-капля: кончик (3,0) геометрии 6×9 ставится точно на провод,
            // вращение вокруг CenterPoint в кончике наклоняет каплю по нормали к проводу.
            ShapeVisual core = _compositor.CreateShapeVisual();
            core.Size = new Vector2(BulbWidth, BulbHeight);
            core.CenterPoint = new Vector3(BulbWidth / 2f, 0f, 0f);
            core.Offset = new Vector3((float)pt.X - (BulbWidth / 2f), (float)pt.Y, 0f);
            // Composition вращает по часовой стрелке (ось Y вниз), поэтому знак угла
            // противоположен atan2(N.X, N.Y): низ капли уходит точно по нормали к проводу.
            core.RotationAngle = -(float)angle;
            CompositionSpriteShape coreShape = _compositor.CreateSpriteShape(_compositor.CreatePathGeometry(teardropPath));
            coreShape.FillBrush = CreateRadialGlowBrush(
                _compositor,
                Color.FromArgb(255, 255, 252, 235),
                Color.FromArgb(255, color.R, color.G, color.B));
            core.Shapes.Add(coreShape);
            core.Opacity = 0.96f;

            if (animationsEnabled)
            {
                double periodSeconds = 2.6 + (rng.NextDouble() * 2.8);
                double delaySeconds = rng.NextDouble() * 2.5;
                float minHalo = 0.35f + (float)(rng.NextDouble() * 0.25);

                ScalarKeyFrameAnimation haloAnim = _compositor.CreateScalarKeyFrameAnimation();
                haloAnim.InsertKeyFrame(0.0f, 0.80f);
                haloAnim.InsertKeyFrame(0.5f, minHalo);
                haloAnim.InsertKeyFrame(1.0f, 0.80f);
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

    /// <summary>
    /// Геометрия капли лампочки 6×9: узкий округлый верх на проводе,
    /// расширение к нижней части и округлый низ.
    /// </summary>
    private CompositionPath CreateTeardropCompositionPath()
    {
        using CanvasPathBuilder builder = new(CanvasDevice.GetSharedDevice());
        builder.BeginFigure(3.0f, 0.0f);
        builder.AddCubicBezier(new Vector2(4.4f, 0.0f), new Vector2(6.0f, 2.2f), new Vector2(6.0f, 5.0f));
        builder.AddCubicBezier(new Vector2(6.0f, 7.6f), new Vector2(4.7f, 9.0f), new Vector2(3.0f, 9.0f));
        builder.AddCubicBezier(new Vector2(1.3f, 9.0f), new Vector2(0.0f, 7.6f), new Vector2(0.0f, 5.0f));
        builder.AddCubicBezier(new Vector2(0.0f, 2.2f), new Vector2(1.7f, 0.0f), new Vector2(3.0f, 0.0f));
        builder.EndFigure(CanvasFigureLoop.Closed);

        CanvasGeometry geometry = CanvasGeometry.CreatePath(builder);
        _compositionGeometries.Add(geometry);
        return new CompositionPath(geometry);
    }

    private void BuildSnowflakes(double width, double height, bool animationsEnabled)
    {
        if (_compositor is null)
        {
            return;
        }

        _snowContainer = _compositor.CreateContainerVisual();
        _snowContainer.Size = new Vector2((float)width, (float)height);
        // Обрезка по границам окна: Composition-визуалы детей не клипятся XAML-элементом
        // автоматически, поэтому снежинки не должны выходить за края окна при покачивании.
        _snowContainer.Clip = _compositor.CreateInsetClip(0f, 0f, 0f, 0f);
        ElementCompositionPreview.SetElementChildVisual(SnowHost, _snowContainer);

        // Мягкая тёплая дымка по верхнему краю и в нижних углах (как на референсе)
        AddAmbientGlow(_compositor, _snowContainer, (float)width * 0.5f, 0f, (float)width * 1.1f, 150f, Color.FromArgb(30, 255, 195, 110));
        AddAmbientGlow(_compositor, _snowContainer, (float)width, (float)height, 360f, 300f, Color.FromArgb(34, 255, 185, 95));
        AddAmbientGlow(_compositor, _snowContainer, 0f, (float)height, 260f, 240f, Color.FromArgb(24, 255, 185, 95));

        float viewWidth = (float)width;
        float viewHeight = (float)height;

        // Четыре слоя глубины: от дальнего (мелкий, бледный, размытый) к ближнему (крупный, чёткий)
        ContainerVisual farLayer = CreateSnowLayer(_compositor, viewWidth, viewHeight);
        ContainerVisual midLayer = CreateSnowLayer(_compositor, viewWidth, viewHeight);
        ContainerVisual upperLayer = CreateSnowLayer(_compositor, viewWidth, viewHeight);
        ContainerVisual nearLayer = CreateSnowLayer(_compositor, viewWidth, viewHeight);
        _snowLayers.Add(farLayer);
        _snowLayers.Add(midLayer);
        _snowLayers.Add(upperLayer);
        _snowLayers.Add(nearLayer);

        Random rng = new(42026);
        // Декоративное распределение снежинок, криптостойкий ГСЧ здесь не требуется.
#pragma warning disable CA5394
        for (int i = 0; i < SnowflakeFarCount; i++)
        {
            float size = 5f + (float)(rng.NextDouble() * 3.0);
            // Дальний слой без блюра: размытие имитируется малой альфой и тонкой обводкой.
            byte alpha = (byte)(45 + rng.Next(16));
            ShapeVisual flake = CreateRosetteVisual(_compositor, size, alpha, 0.8f);
            PositionAndAnimateFlake(flake, farLayer, width, height, size, 14.0 + (rng.NextDouble() * 8.0), rng, animationsEnabled);
            farLayer.Children.InsertAtTop(flake);
        }

        for (int i = 0; i < SnowflakeMidCount; i++)
        {
            float size = 9f + (float)(rng.NextDouble() * 4.0);
            byte alpha = (byte)(80 + rng.Next(21));
            ShapeVisual flake = CreateRosetteVisual(_compositor, size, alpha, 1.0f);
            PositionAndAnimateFlake(flake, midLayer, width, height, size, 10.0 + (rng.NextDouble() * 5.0), rng, animationsEnabled);
            midLayer.Children.InsertAtTop(flake);
        }

        for (int i = 0; i < SnowflakeUpperCount; i++)
        {
            float size = 14f + (float)(rng.NextDouble() * 6.0);
            byte alpha = (byte)(108 + rng.Next(21));
            ShapeVisual flake = CreateRosetteVisual(_compositor, size, alpha, 1.15f + (float)(rng.NextDouble() * 0.15));
            PositionAndAnimateFlake(flake, upperLayer, width, height, size, 8.0 + (rng.NextDouble() * 4.0), rng, animationsEnabled);
            upperLayer.Children.InsertAtTop(flake);
        }

        for (int i = 0; i < SnowflakeNearCount; i++)
        {
            float size = 22f + (float)(rng.NextDouble() * 8.0);
            byte alpha = (byte)(140 + rng.Next(31));
            ShapeVisual flake = CreateRosetteVisual(_compositor, size, alpha, 1.5f + (float)(rng.NextDouble() * 0.25));
            PositionAndAnimateFlake(flake, nearLayer, width, height, size, 6.0 + (rng.NextDouble() * 3.0), rng, animationsEnabled);
            nearLayer.Children.InsertAtTop(flake);
        }

        for (int i = 0; i < SnowflakeBokehCount; i++)
        {
            float size = 28f + (float)(rng.NextDouble() * 12.0);
            byte alpha = (byte)(35 + rng.Next(21));
            SpriteVisual bokeh = _compositor.CreateSpriteVisual();
            bokeh.Size = new Vector2(size, size);
            bokeh.Brush = CreateRadialGlowBrush(
                _compositor,
                Color.FromArgb(alpha, 240, 246, 255),
                Color.FromArgb(0, 228, 240, 255));
            PositionAndAnimateFlake(bokeh, nearLayer, width, height, size, 6.0 + (rng.NextDouble() * 3.0), rng, animationsEnabled);
            nearLayer.Children.InsertAtTop(bokeh);
        }
#pragma warning restore CA5394

        // Дальний слой вставляется напрямую: без промежуточной поверхности его анимации
        // обновляются в каждом кадре, а размытие имитируется бледностью и тонкой обводкой.
        _snowContainer.Children.InsertAtTop(farLayer);
        _snowContainer.Children.InsertAtTop(midLayer);
        _snowContainer.Children.InsertAtTop(upperLayer);
        _snowContainer.Children.InsertAtTop(nearLayer);
    }

    private static ContainerVisual CreateSnowLayer(Compositor compositor, float width, float height)
    {
        ContainerVisual layer = compositor.CreateContainerVisual();
        layer.Size = new Vector2(width, height);
        return layer;
    }

    /// <summary>
    /// Векторная розетка на 6 лучей с парными веточками; переиспользует форму XAML-снежинок.
    /// </summary>
    private ShapeVisual CreateRosetteVisual(Compositor compositor, float size, byte alpha, float strokeThickness)
    {
        ShapeVisual visual = compositor.CreateShapeVisual();
        visual.Size = new Vector2(size, size);

        CompositionSpriteShape shape = compositor.CreateSpriteShape(
            compositor.CreatePathGeometry(CreateRosetteCompositionPath(size)));
        shape.StrokeBrush = compositor.CreateColorBrush(Color.FromArgb(alpha, 242, 247, 255));
        shape.StrokeThickness = strokeThickness;
        shape.StrokeStartCap = CompositionStrokeCap.Round;
        shape.StrokeEndCap = CompositionStrokeCap.Round;
        shape.StrokeLineJoin = CompositionStrokeLineJoin.Round;
        visual.Shapes.Add(shape);
        return visual;
    }

    /// <summary>
    /// Геометрия шестилучевой снежинки с веточками на каждом луче (единичная роза в квадрате size×size).
    /// </summary>
    private CompositionPath CreateRosetteCompositionPath(float size)
    {
        float radius = size * 0.46f;
        float center = size / 2f;
        using CanvasPathBuilder builder = new(CanvasDevice.GetSharedDevice());
        for (int ray = 0; ray < 6; ray++)
        {
            double angle = Math.PI / 3.0 * ray;
            float dirX = (float)Math.Cos(angle);
            float dirY = (float)Math.Sin(angle);

            builder.BeginFigure(center, center);
            builder.AddLine(center + (dirX * radius), center + (dirY * radius));
            builder.EndFigure(CanvasFigureLoop.Open);

            float branchX = center + (dirX * radius * 0.62f);
            float branchY = center + (dirY * radius * 0.62f);
            for (int side = -1; side <= 1; side += 2)
            {
                double branchAngle = angle + (side * Math.PI / 5.0);
                builder.BeginFigure(branchX, branchY);
                builder.AddLine(
                    center + ((float)Math.Cos(branchAngle) * radius * 0.92f),
                    center + ((float)Math.Sin(branchAngle) * radius * 0.92f));
                builder.EndFigure(CanvasFigureLoop.Open);
            }
        }

        CanvasGeometry geometry = CanvasGeometry.CreatePath(builder);
        _compositionGeometries.Add(geometry);
        return new CompositionPath(geometry);
    }

    private static void PositionAndAnimateFlake(
        Visual flake,
        ContainerVisual layer,
        double width,
        double height,
        float size,
        double fallDuration,
        Random rng,
        bool animationsEnabled)
    {
        // Декоративное распределение снежинок, криптостойкий ГСЧ здесь не требуется.
#pragma warning disable CA5394
        float startX = (float)(rng.NextDouble() * Math.Max(1.0, width - size));

        // Покачивание пропорционально размеру: ближние снежинки уводятся сильнее
        float sway = size * (1.4f + (float)(rng.NextDouble() * 1.0));
        if (rng.Next(2) == 0)
        {
            sway = -sway;
        }

        // Фаза задаётся сдвигом прогресса в формуле, а не задержкой анимации:
        // снежинка сразу стоит на своей трассе и движется с первого кадра.
        double phase = rng.NextDouble();
        double swayPhase = rng.NextDouble() * Math.PI * 2.0;
        float topY = -size * 2f;
        float bottomY = (float)(height + (size * 2f));

        flake.Offset = new Vector3(
            SwayX(startX, sway, swayPhase, phase),
            topY + ((bottomY - topY) * (float)phase),
            0f);

        if (!animationsEnabled)
        {
            return;
        }

        Compositor compositor = flake.Compositor;

        // Невидимый «водитель» прогресса: линейно и бесконечно растёт от 0 до 1,
        // а выражение замыкает его в циклическую трассу с фазой снежинки.
        SpriteVisual driver = compositor.CreateSpriteVisual();
        layer.Children.InsertAtTop(driver);

        CompositionEasingFunction linear = compositor.CreateLinearEasingFunction();
        ScalarKeyFrameAnimation progressAnim = compositor.CreateScalarKeyFrameAnimation();
        progressAnim.InsertKeyFrame(0.0f, 0f, linear);
        progressAnim.InsertKeyFrame(1.0f, 1f, linear);
        progressAnim.Duration = TimeSpan.FromSeconds(fallDuration);
        progressAnim.IterationBehavior = AnimationIterationBehavior.Forever;
        driver.StartAnimation(nameof(Visual.Opacity), progressAnim);

        string progress = FormattableString.Invariant($"(drive.Opacity + {phase:0.######})");
        string wrapped = $"({progress} - Floor({progress}))";
        string swayExpr = FormattableString.Invariant(
            $"{startX:0.###} + {sway:0.###} * Sin({swayPhase:0.######} + {Math.PI * 2.0:0.######} * {wrapped})");
        float fallRange = bottomY - topY;
        string fallExpr = FormattableString.Invariant($"{topY:0.###} + {fallRange:0.###} * {wrapped}");
        ExpressionAnimation drift = compositor.CreateExpressionAnimation($"Vector3({swayExpr}, {fallExpr}, 0)");
        drift.SetReferenceParameter("drive", driver);
        flake.StartAnimation(nameof(Visual.Offset), drift);
#pragma warning restore CA5394
    }

    /// <summary>
    /// Горизонтальная координата снежинки на доле пути <paramref name="progress"/>: синусоида покачивания.
    /// </summary>
    private static float SwayX(float startX, float sway, double swayPhase, double progress)
    {
        return startX + (sway * (float)Math.Sin((Math.PI * 2.0 * progress) + swayPhase));
    }

    private static void AddAmbientGlow(
        Compositor compositor,
        ContainerVisual parent,
        float centerX,
        float centerY,
        float width,
        float height,
        Color color)
    {
        SpriteVisual glow = compositor.CreateSpriteVisual();
        glow.Size = new Vector2(width, height);
        glow.Offset = new Vector3(centerX - (width / 2f), centerY - (height / 2f), 0f);
        glow.Brush = CreateRadialGlowBrush(compositor, color, Color.FromArgb(0, color.R, color.G, color.B));
        parent.Children.InsertAtTop(glow);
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
        foreach (ContainerVisual layer in _snowLayers)
        {
            layer.Dispose();
        }

        _snowLayers.Clear();
        foreach (CanvasGeometry geometry in _compositionGeometries)
        {
            geometry.Dispose();
        }

        _compositionGeometries.Clear();
        GarlandWire.Data = null;
    }
}
