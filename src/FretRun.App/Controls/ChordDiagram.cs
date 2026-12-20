// SPDX-License-Identifier: GPL-3.0-or-later

using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using FretRun.App.ViewModels;

namespace FretRun.App.Controls;

public sealed class ChordDiagram : Control
{
    public static readonly StyledProperty<ExerciseCard?> CardProperty =
        AvaloniaProperty.Register<ChordDiagram, ExerciseCard?>(nameof(Card));

    public ExerciseCard? Card
    {
        get => GetValue(CardProperty);
        set => SetValue(CardProperty, value);
    }

    static ChordDiagram() => AffectsRender<ChordDiagram>(CardProperty);

    public override void Render(DrawingContext context)
    {
        if (Card is not { } card) return;
        var accent = Brush.Parse("#5DE4BB");
        var muted = Brush.Parse("#A1A8B8");
        var nut = new Pen(Brush.Parse("#CBD2DF"), 5);
        var fret = new Pen(Brush.Parse("#48505E"), 2);

        void Label(string text, double x, double y, double size, IBrush color)
        {
            var label = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                Typeface.Default, size, color);
            context.DrawText(label, new Point(x - label.Width / 2, y - label.Height / 2));
        }

        const int left = 40, top = 60, spacing = 46, height = 43;
        for (int i = 0; i <= 5; i++)
        {
            int y = top + i * height;
            context.DrawLine(i == 0 ? nut : fret, new Point(left, y), new Point(left + 5 * spacing, y));
            if (i > 0) Label(i.ToString(), 14, y - height / 2d, 14, muted);
        }

        for (int i = 0; i < 6; i++)
        {
            int x = left + i * spacing;
            char position = card.Frets[i];
            var wire = new Pen(position == '-' ? Brush.Parse("#535865") : muted, 3 - i * .36);
            context.DrawLine(wire, new Point(x, top), new Point(x, top + 5 * height));
            Label((6 - i).ToString(), x, 12, 14, muted);
            if (position == '-') Label("×", x, 39, 22, Brush.Parse("#FFAC8A"));
            else if (position == '0') context.DrawEllipse(null, new Pen(accent, 2.5), new Point(x, 39), 7, 7);
            else
            {
                double y = top + (position - '0' - .5) * height;
                context.DrawEllipse(accent, null, new Point(x, y), 16, 16);
                Label(card.Fingers[i].ToString(), x, y, 19, Brush.Parse("#0C241E"));
            }
        }
    }
}
