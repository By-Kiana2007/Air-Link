using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace StarPeripheral;

public sealed class DeviceCloud : FrameworkElement
{
    public static readonly DependencyProperty LevelProperty = DependencyProperty.Register(nameof(Level), typeof(double),
        typeof(DeviceCloud), new FrameworkPropertyMetadata(0d, LevelChanged));
    private static readonly DependencyProperty DisplayLevelProperty = DependencyProperty.Register("DisplayLevel", typeof(double),
        typeof(DeviceCloud), new FrameworkPropertyMetadata(0d, FrameworkPropertyMetadataOptions.AffectsRender));
    private const int PointCount = 560;
    private const double TransitionSeconds = 0.64;
    private static readonly Pen GridPen = PenFor(53, 58, 62);
    private static readonly Pen ArcPen = PenFor(103, 111, 115);
    private static readonly Pen LevelPen = PenFor(184, 192, 193, 1.6);
    private static readonly Brush[] DotBrushes = Enumerable.Range(0, 24).Select(i =>
    {
        var brush = new SolidColorBrush(Color.FromArgb((byte)(i * 11), 245, 246, 243));
        brush.Freeze();
        return (Brush)brush;
    }).ToArray();
    private static readonly Dictionary<DeviceShape, Dot[]> Shapes = Enum.GetValues<DeviceShape>()
        .ToDictionary(shape => shape, BuildShape);

    private readonly Stopwatch motion = new();
    private DeviceShape selected = DeviceShape.Link;
    private Dot[] origin = Shapes[DeviceShape.Link];
    private Dot[] destination = Shapes[DeviceShape.Link];

    public DeviceCloud() => Unloaded += (_, _) => StopMotion();

    public double Level { get => (double)GetValue(LevelProperty); set => SetValue(LevelProperty, value); }

    private static void LevelChanged(DependencyObject sender, DependencyPropertyChangedEventArgs e)
    {
        var cloud = (DeviceCloud)sender;
        var current = (double)cloud.GetValue(DisplayLevelProperty);
        var next = Math.Clamp((double)e.NewValue, 0, 100);
        cloud.SetValue(DisplayLevelProperty, next);
        cloud.BeginAnimation(DisplayLevelProperty, cloud.IsVisible && SystemParameters.ClientAreaAnimation
            ? new DoubleAnimation(current, next, TimeSpan.FromMilliseconds(155))
            {
                FillBehavior = FillBehavior.Stop,
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
            }
            : null);
    }

    internal void ChangeDevice(DeviceShape shape, bool animated)
    {
        if (shape == selected)
            return;

        double phase = CurrentPhase;
        origin = motion.IsRunning
            ? Enumerable.Range(0, PointCount).Select(index => Interpolate(index, phase)).ToArray()
            : destination;
        selected = shape;
        destination = Shapes[shape];
        StopMotion();
        if (animated && IsVisible && SystemParameters.ClientAreaAnimation)
        {
            motion.Start();
            CompositionTarget.Rendering += NextFrame;
        }
        InvalidateVisual();
    }

    private double CurrentPhase => motion.IsRunning ? Math.Min(1, motion.Elapsed.TotalSeconds / TransitionSeconds) : 1;

    private void NextFrame(object? sender, EventArgs e)
    {
        if (CurrentPhase >= 1 || !IsVisible || !SystemParameters.ClientAreaAnimation)
            StopMotion();
        InvalidateVisual();
    }

    private void StopMotion()
    {
        if (!motion.IsRunning)
            return;
        CompositionTarget.Rendering -= NextFrame;
        motion.Reset();
    }

    protected override void OnRender(DrawingContext drawing)
    {
        base.OnRender(drawing);
        var center = new Point(ActualWidth / 2, ActualHeight / 2);
        double radius = Math.Min(center.X, center.Y) - 8;
        if (radius <= 6)
            return;

        for (double x = center.X % 13; x < ActualWidth; x += 13)
            drawing.DrawLine(GridPen, new Point(x, 0), new Point(x, ActualHeight));
        for (double y = center.Y % 13; y < ActualHeight; y += 13)
            drawing.DrawLine(GridPen, new Point(0, y), new Point(ActualWidth, y));
        drawing.DrawEllipse(null, ArcPen, center, radius, radius);
        drawing.DrawEllipse(null, GridPen, center, radius * 0.82, radius * 0.82);
        for (int i = 0; i <= 36; i++)
        {
            double angle = (135 + i * 7.5) * Math.PI / 180;
            drawing.DrawLine(ArcPen, Offset(center, radius - (i % 6 == 0 ? 6 : 3), angle), Offset(center, radius, angle));
        }
        DrawLevel(drawing, center, radius, (double)GetValue(DisplayLevelProperty));

        drawing.PushClip(new EllipseGeometry(center, radius - 3, radius - 3));
        double phase = CurrentPhase;
        for (int index = 0; index < PointCount; index++)
        {
            var dot = phase < 1 ? Interpolate(index, phase) : destination[index];
            double scale = radius / 121;
            var at = new Point(center.X + dot.X * scale, center.Y + dot.Y * scale);
            double size = Math.Max(0.32, dot.Size * scale * 0.58);
            var brush = DotBrushes[Math.Clamp((int)(dot.Tone * 23), 0, 23)];
            drawing.DrawEllipse(brush, null, at, size, size);
        }
        drawing.Pop();
    }

    private static void DrawLevel(DrawingContext drawing, Point center, double radius, double level)
    {
        if (level <= 0)
            return;
        double start = 135 * Math.PI / 180;
        double end = start + level * 2.7 * Math.PI / 180;
        var arc = new StreamGeometry();
        using (var context = arc.Open())
        {
            context.BeginFigure(Offset(center, radius, start), false, false);
            context.ArcTo(Offset(center, radius, end), new Size(radius, radius), 0, level > 66.67,
                SweepDirection.Clockwise, true, false);
        }
        drawing.DrawGeometry(null, LevelPen, arc);
    }

    private Dot Interpolate(int index, double phase)
    {
        var from = origin[index];
        var to = destination[index];
        double fraction = (double)index / PointCount;
        double p = Math.Clamp((phase - 0.14 * (1 - fraction)) / 0.86, 0, 1);
        double u = p * p * (3 - 2 * p);
        double wave = Math.Sin(Math.PI * u);
        double ribbon = wave * wave;
        double x = Mix(from.X, to.X, u);
        double y = Mix(from.Y, to.Y, u);
        double along = x * .87 - y * .493 + ribbon * (14 + 36 * fraction);
        double cross = (x * .493 + y * .87) * (1 - .70 * ribbon) + ribbon * ((index % 17) - 8);
        double depth = 1 + ribbon * ((index % 13) - 5) / 37;
        return new((along * .87 + cross * .493) * depth, (-along * .493 + cross * .87) * depth,
            Mix(from.Size, to.Size, u) * depth, Mix(from.Tone, to.Tone, u) * (1 + .18 * ribbon));
    }

    private static Dot[] BuildShape(DeviceShape shape)
    {
        var points = new List<Dot>();
        var random = new Random(43 + (int)shape);
        double yaw = (shape == DeviceShape.Mouse ? -26 : -15) * Math.PI / 180;
        void Add(double x, double y, double z, double tone)
        {
            double rx = x * Math.Cos(yaw) - y * Math.Sin(yaw);
            double ry = x * Math.Sin(yaw) + y * Math.Cos(yaw);
            double depth = ry * .68 + (z - 10) * .73;
            double scale = 337 / (337 - depth);
            points.Add(new(rx * scale, (ry * .73 - (z - 10) * .68) * scale,
                (1.1 + random.NextDouble() * 1.25) * scale, tone));
        }

        if (shape == DeviceShape.Mouse)
        {
            foreach (double ring in new[] { .22, .45, .64, .82, .96, 1d })
            for (int i = 0; i < 64; i++)
            {
                double angle = i * Math.PI / 32;
                double x = 41 * ring * Math.Sin(angle) * (1 + .09 * Math.Cos(angle));
                double y = 68 * ring * Math.Cos(angle);
                Add(x, y, 6 + 34 * Math.Sqrt(1 - ring * ring), .55 + .31 * ring);
                if (ring == 1)
                    Add(x, y, -3, .51);
            }
            for (int i = 0; i < 24; i++)
            {
                double angle = i * Math.PI / 12;
                Add(6 * Math.Sin(angle), -39 + 10 * Math.Cos(angle), 35, .98);
            }
            for (int x = -34; x <= 34; x += 3)
                Add(x, -18, 6 + 34 * Math.Sqrt(1 - x * x / (41d * 41) - .07), .88);
        }
        else if (shape == DeviceShape.Keyboard)
        {
            foreach (int z in new[] { -7, 1, 13 })
            {
                for (int x = -86; x <= 86; x += 4)
                {
                    Add(x, 43, z, .84);
                    Add(x, -43, z, .63);
                }
                for (int y = -38; y <= 38; y += 4)
                {
                    Add(-91, y, z, .77);
                    Add(91, y, z, .64);
                }
            }
            for (int row = 0; row < 4; row++)
            for (int column = 0; column < 10; column++)
            {
                double x = -82 + column * 16.6 + row % 2 * 2.1;
                double y = -34 + row * 15.4;
                for (int edge = 0; edge < 4; edge++)
                {
                    Add(x + edge * 3.3, y, 24, .75);
                    Add(x + edge * 3.3, y + 9, 24, .83);
                }
            }
            for (int i = -35; i <= 35; i += 3)
            {
                Add(i, 29, 24, .94);
                Add(i, 36, 24, .83);
            }
        }
        else if (shape == DeviceShape.Headphones)
        {
            foreach ((double radius, double z) in new[] { (51d, 5d), (56d, 14d), (60d, 9d) })
            for (int i = 0; i <= 75; i++)
            {
                double angle = Math.PI + i * Math.PI / 75;
                Add(radius * Math.Cos(angle), 3 + radius * Math.Sin(angle), z, .85);
            }

            foreach (int side in new[] { -1, 1 })
            {
                for (int y = 1; y <= 23; y += 2)
                {
                    Add(side * 56, y, 14, .82);
                    Add(side * 51, y, 9, .64);
                }
                foreach ((double radius, double height, double z) in new[]
                         { (17d, 27d, 3d), (17d, 27d, 16d), (12d, 21d, 23d), (8d, 15d, 23d) })
                for (int i = 0; i < 35; i++)
                {
                    double angle = i * Math.PI * 2 / 35;
                    Add(side * 50 + radius * Math.Cos(angle), 35 + height * Math.Sin(angle), z, .84);
                }
                for (int y = 22; y <= 48; y += 4)
                    Add(side * 50, y, 24, .57);
            }
        }
        else if (shape == DeviceShape.Phone)
        {
            void Frame(double halfWidth, double halfHeight, double corner, double z, double tone)
            {
                for (double x = -halfWidth + corner; x <= halfWidth - corner; x += 2.5)
                {
                    Add(x, -halfHeight, z, tone);
                    Add(x, halfHeight, z, tone);
                }
                for (double y = -halfHeight + corner; y <= halfHeight - corner; y += 2.5)
                {
                    Add(-halfWidth, y, z, tone);
                    Add(halfWidth, y, z, tone);
                }
                for (int quadrant = 0; quadrant < 4; quadrant++)
                for (int i = 0; i <= 6; i++)
                {
                    double angle = (quadrant + i / 6d) * Math.PI / 2;
                    double middle = (quadrant + .5) * Math.PI / 2;
                    double x = Math.Sign(Math.Cos(middle)) * (halfWidth - corner);
                    double y = Math.Sign(Math.Sin(middle)) * (halfHeight - corner);
                    Add(x + corner * Math.Cos(angle), y + corner * Math.Sin(angle), z, tone);
                }
            }

            Frame(39, 71, 8, -5, .56);
            Frame(39, 71, 8, 5, .84);
            Frame(34, 64, 6, 8, .73);
            for (int i = 0; i < 22; i++)
            {
                double angle = i * Math.PI * 2 / 22;
                Add(4.2 * Math.Cos(angle), -52 + 4.2 * Math.Sin(angle), 9, .96);
            }
            for (int x = -14; x <= 14; x += 2)
                Add(x, 53, 9, .88);
            for (int y = -29; y <= 3; y += 3)
                Add(40, y, 2, .91);
            for (int i = 0; i < 54; i++)
                Add((random.NextDouble() - .5) * 59, (random.NextDouble() - .5) * 87, 7, .25);
        }
        else
        {
            for (int ring = 0; ring < 3; ring++)
            for (int i = 0; i < 90; i++)
            {
                double angle = i * Math.PI / 45;
                double radius = 30 + ring * 12;
                Add(Math.Cos(angle) * radius, Math.Sin(angle) * radius, 12 + ring * 7, .37 + .13 * ring);
            }
        }
        var ordered = points.OrderBy(point => point.X * .87 - point.Y * .493).ToArray();
        return Enumerable.Range(0, PointCount).Select(i => ordered[i * ordered.Length / PointCount]).ToArray();
    }

    private static Point Offset(Point center, double radius, double angle) =>
        new(center.X + Math.Cos(angle) * radius, center.Y + Math.Sin(angle) * radius);

    private static double Mix(double from, double to, double value) => from + (to - from) * value;

    private static Pen PenFor(byte red, byte green, byte blue, double width = 1)
    {
        var pen = new Pen(new SolidColorBrush(Color.FromRgb(red, green, blue)), width);
        pen.Freeze();
        return pen;
    }

    private readonly record struct Dot(double X, double Y, double Size, double Tone);
}

internal enum DeviceShape { Link, Mouse, Keyboard, Headphones, Phone }
