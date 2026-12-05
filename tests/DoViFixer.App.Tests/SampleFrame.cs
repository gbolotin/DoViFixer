using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace DoViFixer.App.Tests;

/// <summary>
/// A mountain landscape drawn in code for the movie frame preview in the visual tests, whose renders are the
/// documentation and Store screenshots. Drawing it here means the screenshots contain no third-party image.
/// </summary>
internal static class SampleFrame
{
    internal static byte[] CreateLandscape(int width = 1280, int height = 720)
    {
        var visual = new DrawingVisual();
        using (var context = visual.RenderOpen())
        {
            double w = width, h = height;
            context.DrawRectangle(Vertical(0, h * 0.62,
                (0, "#2F5F96"), (0.45, "#7FA9D1"), (0.8, "#D9C7B0"), (1, "#F2C894")), null, new Rect(0, 0, w, h));
            var sun = new Point(w * 0.7, h * 0.4);
            var glow = new RadialGradientBrush
            {
                Center = sun,
                GradientOrigin = sun,
                RadiusX = w * 0.35,
                RadiusY = w * 0.35,
                MappingMode = BrushMappingMode.Absolute,
                GradientStops =
                {
                    new GradientStop(Color(0xC0, "#FFF1D0"), 0),
                    new GradientStop(Color(0x40, "#FFE0A8"), 0.35),
                    new GradientStop(Color(0x00, "#FFE0A8"), 1)
                }
            };
            context.DrawRectangle(glow, null, new Rect(0, 0, w, h));
            context.DrawEllipse(new SolidColorBrush(Color(0xFF, "#FFF6E2")), null, sun, h * 0.035, h * 0.035);

            // Far range, a snow-capped middle range, a dark near range and a forested foreground, back to front.
            var far = Ridge(new Random(7), w, h, h * 0.56, h * 0.09, [(0.12, 0.16, 0.2), (0.42, 0.2, 0.18), (0.88, 0.22, 0.2)]);
            Fill(context, far, h, Vertical(h * 0.3, h * 0.75, (0, "#A9BCD3"), (1, "#8DA3BE")));
            var middle = Ridge(new Random(3), w, h, h * 0.66, h * 0.12, [(0.3, 0.36, 0.24), (0.62, 0.44, 0.22), (0.95, 0.24, 0.16)]);
            Fill(context, middle, h, Vertical(h * 0.2, h * 0.85, (0, "#6E86A3"), (1, "#3F5672")));
            Snow(context, middle, h * 0.37, h);
            Mist(context, w, h * 0.7, h * 0.1);
            var near = Ridge(new Random(11), w, h, h * 0.8, h * 0.07, [(0.05, 0.12, 0.2), (0.78, 0.1, 0.25)]);
            Fill(context, near, h, Vertical(h * 0.6, h, (0, "#3A5468"), (1, "#22323F")));
            var forest = Trees(Ridge(new Random(5), w, h, h * 0.9, h * 0.04, [(0.3, 0.04, 0.3)]), h * 0.06);
            Fill(context, forest, h, Vertical(h * 0.75, h, (0, "#21392F"), (1, "#14231D")));
        }

        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }

    /// <summary>
    /// A ridge line of 257 points across the width: tent-shaped peaks given as (center, height, half-width) fractions of the width and height,
    /// roughened by midpoint displacement.
    /// </summary>
    private static Point[] Ridge(Random random, double width, double height, double baseline, double roughness, (double Center, double Height, double HalfWidth)[] peaks)
    {
        const int count = 257;
        var noise = new double[count];
        noise[0] = random.NextDouble() - 0.5;
        noise[count - 1] = random.NextDouble() - 0.5;
        double spread = 1;
        for (int step = count - 1; step > 1; step /= 2)
        {
            for (int start = 0; start + step < count; start += step)
            {
                noise[start + step / 2] = (noise[start] + noise[start + step]) / 2 + (random.NextDouble() - 0.5) * spread;
            }
            spread *= 0.55;
        }
        return noise.Select((value, index) =>
        {
            double x = (double)index / (count - 1);
            double rise = peaks.Max(peak => peak.Height * Math.Pow(Math.Max(0, 1 - Math.Abs(x - peak.Center) / peak.HalfWidth), 1.4));
            return new Point(width * x, baseline - rise * height - value * roughness);
        }).ToArray();
    }

    /// <summary>Adds alternating points above the ridge, so it reads as a line of conifers.</summary>
    private static Point[] Trees(Point[] ridge, double size)
    {
        var points = new List<Point>();
        var random = new Random(13);
        for (int index = 0; index + 2 < ridge.Length; index += 2)
        {
            points.Add(ridge[index]);
            points.Add(ridge[index + 1] with { Y = ridge[index + 1].Y - size * (0.4 + random.NextDouble()) });
        }
        points.Add(ridge[^1]);
        return points.ToArray();
    }

    private static void Fill(DrawingContext context, Point[] ridge, double bottom, Brush brush) =>
        context.DrawGeometry(brush, null, Polygon(ridge.Append(new Point(ridge[^1].X, bottom)).Append(new Point(ridge[0].X, bottom))));

    /// <summary>Covers the parts of the ridge above the snow line, with a ragged lower edge.</summary>
    private static void Snow(DrawingContext context, Point[] ridge, double snowLine, double height)
    {
        var random = new Random(17);
        var lower = ridge.Select(point => point.Y < snowLine
            ? point with { Y = Math.Max(point.Y, snowLine + (random.NextDouble() - 0.3) * height * 0.04) }
            : point).Reverse();
        var brush = Vertical(snowLine - height * 0.15, snowLine, (0, "#F7FAFD"), (1, "#C9D6E4"));
        context.DrawGeometry(brush, null, Polygon(ridge.Concat(lower)));
    }

    private static void Mist(DrawingContext context, double width, double center, double depth) =>
        context.DrawRectangle(new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(0, 1),
            GradientStops =
            {
                new GradientStop(Color(0x00, "#E8EEF4"), 0),
                new GradientStop(Color(0x60, "#E8EEF4"), 0.5),
                new GradientStop(Color(0x00, "#E8EEF4"), 1)
            }
        }, null, new Rect(0, center - depth / 2, width, depth));

    private static StreamGeometry Polygon(IEnumerable<Point> points)
    {
        var geometry = new StreamGeometry();
        using (var context = geometry.Open())
        {
            using var enumerator = points.GetEnumerator();
            enumerator.MoveNext();
            context.BeginFigure(enumerator.Current, true, true);
            while (enumerator.MoveNext())
            {
                context.LineTo(enumerator.Current, false, false);
            }
        }
        geometry.Freeze();
        return geometry;
    }

    private static LinearGradientBrush Vertical(double top, double bottom, params (double Offset, string Color)[] stops)
    {
        var brush = new LinearGradientBrush
        {
            MappingMode = BrushMappingMode.Absolute,
            StartPoint = new Point(0, top),
            EndPoint = new Point(0, bottom)
        };
        foreach (var (offset, color) in stops)
        {
            brush.GradientStops.Add(new GradientStop(Color(0xFF, color), offset));
        }
        return brush;
    }

    private static Color Color(byte alpha, string hex)
    {
        var color = (Color)ColorConverter.ConvertFromString(hex);
        color.A = alpha;
        return color;
    }
}
