// SPDX-License-Identifier: GPL-3.0-or-later

using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace FretRun.App.Controls;

/// <summary>Local, deterministic cover art for charts without embedded artwork.</summary>
public sealed class SongArtwork : Control
{
    public static readonly StyledProperty<string?> TitleProperty =
        AvaloniaProperty.Register<SongArtwork, string?>(nameof(Title));

    public string? Title
    {
        get => GetValue(TitleProperty);
        set => SetValue(TitleProperty, value);
    }

    static SongArtwork() => AffectsRender<SongArtwork>(TitleProperty);

    private record Palette(string Sky, string Horizon, string Sun, string Ridge, string Shadow);

    private static readonly Palette[] Palettes =
    [
        new("#342175", "#FC7297", "#FFDB92", "#773D97", "#241741"),
        new("#092458", "#399DFA", "#ACEAFF", "#1F4FAD", "#091E43"),
        new("#AE4039", "#FFB558", "#FFE8A5", "#BC493C", "#491B30"),
        new("#500F36", "#FF4848", "#FFAC78", "#A21141", "#270F2B"),
        new("#0B495A", "#52E6C1", "#DCFFDC", "#16848B", "#092B40"),
        new("#4B3479", "#D9A9FC", "#FFF9DF", "#8554BB", "#302454")
    ];

    public override void Render(DrawingContext context)
    {
        if (Bounds.Height <= 0 || Bounds.Width <= 0 || Title is null) return;

        int seed = 0;
        foreach (char c in Title) seed = unchecked(seed * 31 + c);
        var random = new Random(seed);
        int index = Title switch
        {
            "A Minor Pentatonic Run" => 0,
            "Blues Techniques Etude" => 1,
            "Campfire Chords (Em - C - G - D)" => 2,
            "Drop D Power Riff" => 3,
            "Ode to Joy" => 4,
            "Open Strings Warmup" => 5,
            _ => random.Next(Palettes.Length)
        };
        var palette = Palettes[index];
        double scale = Bounds.Height / 100;
        double width = Bounds.Width / scale;
        using var clip = context.PushClip(new Rect(Bounds.Size));
        using var transform = context.PushTransform(Matrix.CreateScale(scale, scale));
        var sky = new LinearGradientBrush
        {
            StartPoint = RelativePoint.TopLeft,
            EndPoint = new RelativePoint(0, 0.73, RelativeUnit.Relative),
            GradientStops = { new(Color.Parse(palette.Sky), 0), new(Color.Parse(palette.Horizon), 1) }
        };
        context.FillRectangle(sky, new Rect(0, 0, width, 100));

        for (int i = 0; i < width / 2; i++)
        {
            double r = random.NextDouble() * 0.7;
            context.DrawEllipse(Brushes.White, null, new Point(random.NextDouble() * width, random.Next(2, 50)), r, r);
        }

        double sunX = width > 150 ? width - 59 : width * 0.55;
        var sun = Brush.Parse(palette.Sun);
        double sunY = index % 2 == 0 ? 43 : 33;
        double radius = index % 2 == 0 ? 23 : 15;
        context.DrawEllipse(sun, null, new Point(sunX, sunY), radius, radius);
        if (index is 0 or 4)
        {
            for (int y = 44; y < 65; y += 5)
                context.FillRectangle(sky, new Rect(sunX - 24, y, 48, (y - 39) * 0.09));
        }

        var shadow = Brush.Parse(palette.Shadow);
        if (index is 1 or 3)
        {
            // Skyline with scattered lit windows.
            for (double x = 0; x < width;)
            {
                int w = random.Next(9, 18);
                int top = random.Next(39, 77);
                context.FillRectangle(shadow, new Rect(x, top, w, 100 - top));
                for (int y = top + 4; y < 95; y += 6)
                    if (random.Next(3) == 0)
                        context.FillRectangle(sun, new Rect(x + 3, y, 3, 2));
                x += w;
            }
            return;
        }

        // Three overlapping silhouettes keep the horizon continuous at any aspect ratio.
        for (int layer = 0; layer < 3; layer++)
        {
            var ridge = new StreamGeometry();
            using (var path = ridge.Open())
            {
                path.BeginFigure(new Point(0, 100), true);
                for (double x = 0; x <= width + 3; x += 3)
                {
                    double y = 57 + layer * 12 + Math.Sin((x - sunX) / 14 + layer + 1) * 11
                        + Math.Sin(x / 5 + layer) * 3 + random.NextDouble() * 4;
                    path.LineTo(new Point(x, y));
                }
                path.LineTo(new Point(width + 3, 100));
                path.EndFigure(true);
            }
            using var opacity = context.PushOpacity(layer == 0 ? 0.65 : 1);
            context.DrawGeometry(layer == 2 ? shadow : Brush.Parse(palette.Ridge), null, ridge);
        }

        if (index is 2 or 5)
        {
            var pine = Geometry.Parse("M0 0L-9 23H-5L-12 36H-7L-16 52H16L7 36H12L5 23H9Z");
            for (int x = 0; x < width; x += 17)
            {
                using var offset = context.PushTransform(Matrix.CreateTranslation(x, random.Next(39, 68)));
                context.DrawGeometry(shadow, null, pine);
            }
        }
    }
}
