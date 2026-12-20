// SPDX-License-Identifier: GPL-3.0-or-later

using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using FretRun.Core;
using SkiaSharp;

namespace FretRun.App.Controls;

/// <summary>
/// High-FPS (60–144 FPS) guitar highway renderer built with Avalonia ICustomDrawOperation + SkiaSharp 3.
/// Renders 6 color-coded string lanes scrolling right-to-left, chord frames, sustain tails, technique badges,
/// strike line hit glow, live feedback popups, input level meter, and a bottom mini-fretboard.
/// All SKPaint/SKFont resources are pre-allocated and reused across frames.
/// </summary>
public sealed class HighwayControl : Control
{
    public static readonly StyledProperty<int> RowCountProperty =
        AvaloniaProperty.Register<HighwayControl, int>(nameof(RowCount), defaultValue: 1,
            coerce: (_, count) => Math.Clamp(count, 1, 3));

    static HighwayControl() => AffectsRender<HighwayControl>(RowCountProperty);

    // Rocksmith-inspired string lane colors (index 0 = 6th string low E, index 5 = 1st string high E).
    private static readonly SKColor[] StringColors =
    [
        new(0xEF, 0x44, 0x44), // 6: E2 Red
        new(0xF5, 0x9E, 0x0B), // 5: A2 Amber
        new(0x3B, 0x82, 0xF6), // 4: D3 Blue
        new(0xF9, 0x73, 0x16), // 3: G3 Orange
        new(0x22, 0xC5, 0x5E), // 2: B3 Green
        new(0xA8, 0x55, 0xF7)  // 1: E4 Purple
    ];

    private Song? _song;
    private IReadOnlyList<ChartEvent> _events = [];
    private string[] _stringLabels = ["S6", "S5", "S4", "S3", "S2", "S1"];
    private double _currentTimeSec;
    private double _lookAheadSec = 3.0;
    private double _longestSustainSec;
    private float _inputLevel;
    private string _feedbackText = string.Empty;
    private HitGrade? _lastGrade;
    private double _feedbackAgeSec = 10.0;
    private bool _isWaiting;
    private bool _animating;
    private Func<double>? _timeProvider;
    private Func<float>? _levelProvider;
    private Func<bool>? _waitingProvider;
    private HitGrade?[] _eventGrades = [];

    private readonly HighwayRenderResources _res = new();

    public double CurrentTimeSec
    {
        get => _currentTimeSec;
        set
        {
            _currentTimeSec = value;
            InvalidateVisual();
        }
    }

    public double LookAheadSec
    {
        get => _lookAheadSec;
        set
        {
            _lookAheadSec = Math.Clamp(value, 1.2, 6.0);
            InvalidateVisual();
        }
    }

    public int RowCount { get => GetValue(RowCountProperty); set => SetValue(RowCountProperty, value); }

    public void LoadSong(Song song, IReadOnlyList<ChartEvent>? activeEvents = null)
    {
        _song = song;
        _events = activeEvents ?? song.Events;
        _stringLabels = song.Tuning.OpenStringMidi
            .Select(midi => MusicTheory.MidiToNoteName(midi + song.Tuning.Capo))
            .ToArray();
        _longestSustainSec = 0;
        foreach (var ev in _events)
            foreach (var note in ev.Notes)
                _longestSustainSec = Math.Max(_longestSustainSec, note.DurationSec);
        _eventGrades = new HitGrade?[_events.Count];
        _currentTimeSec = 0.0;
        _feedbackText = string.Empty;
        _lastGrade = null;
        _feedbackAgeSec = 10.0;
        InvalidateVisual();
    }

    /// <summary>
    /// Clears visual hit/miss grades for events at or after <paramref name="songTimeSec"/>
    /// so jumping to an earlier section renders upcoming notes cleanly.
    /// </summary>
    public void ResetGradesFrom(double songTimeSec)
    {
        int count = Math.Min(_events.Count, _eventGrades.Length);
        for (int i = 0; i < count; i++)
        {
            if (_events[i].TimeSec >= songTimeSec - 0.05)
            {
                _eventGrades[i] = null;
            }
        }

        _currentTimeSec = songTimeSec;
        _feedbackText = string.Empty;
        _lastGrade = null;
        _feedbackAgeSec = 10.0;
        InvalidateVisual();
    }

    public void NotifyJudgeEvent(JudgeEvent ev)
    {
        if ((uint)ev.EventIndex < (uint)_eventGrades.Length)
        {
            _eventGrades[ev.EventIndex] = ev.Grade;
        }

        _lastGrade = ev.Grade;
        _feedbackAgeSec = 0.0;
        string timingHint = ev.Grade is HitGrade.Good or HitGrade.Ok
            ? (ev.TimingErrorMs < -8 ? " (EARLY)" : ev.TimingErrorMs > 8 ? " (LATE)" : "")
            : "";

        _feedbackText = ev.Grade switch
        {
            HitGrade.Perfect => "PERFECT",
            HitGrade.Good => "GOOD" + timingHint,
            HitGrade.Ok => "OK" + timingHint,
            HitGrade.WrongNote => "WRONG NOTE",
            _ => "MISS"
        };

        if (!string.IsNullOrEmpty(ev.TechniqueFeedback))
        {
            _feedbackText += $" • {ev.TechniqueFeedback}";
        }

        InvalidateVisual();
    }

    public void BindLiveProviders(Func<double> timeProvider, Func<float> levelProvider, Func<bool> waitingProvider)
    {
        _timeProvider = timeProvider;
        _levelProvider = levelProvider;
        _waitingProvider = waitingProvider;
        StartAnimationLoop();
    }

    public void StopAnimationLoop()
    {
        _animating = false;
        _timeProvider = null;
        _levelProvider = null;
        _waitingProvider = null;
    }

    private void StartAnimationLoop()
    {
        if (_animating)
        {
            return;
        }

        _animating = true;
        RequestNextFrame();
    }

    private void RequestNextFrame()
    {
        if (!_animating)
        {
            return;
        }

        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel is null)
        {
            return;
        }

        topLevel.RequestAnimationFrame(_ =>
        {
            if (!_animating)
            {
                return;
            }

            if (_timeProvider is not null)
            {
                _currentTimeSec = _timeProvider();
            }

            if (_levelProvider is not null)
            {
                _inputLevel = _levelProvider();
            }

            if (_waitingProvider is not null)
            {
                _isWaiting = _waitingProvider();
            }

            _feedbackAgeSec = Math.Min(10.0, _feedbackAgeSec + 0.016);
            InvalidateVisual();
            RequestNextFrame();
        });
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var bounds = new Rect(0, 0, Bounds.Width, Bounds.Height);
        if (bounds.Width <= 1 || bounds.Height <= 1)
        {
            return;
        }

        context.Custom(new HighwayDrawOp(
            bounds,
            _res,
            _song,
            _events,
            _stringLabels,
            _eventGrades,
            _currentTimeSec,
            _lookAheadSec,
            RowCount,
            _longestSustainSec,
            _inputLevel,
            _feedbackText,
            _lastGrade,
            _feedbackAgeSec,
            _isWaiting));
    }

    private sealed class HighwayDrawOp(
        Rect bounds,
        HighwayRenderResources res,
        Song? song,
        IReadOnlyList<ChartEvent> events,
        string[] stringLabels,
        HitGrade?[] eventGrades,
        double currentTimeSec,
        double lookAheadSec,
        int rowCount,
        double longestSustainSec,
        float inputLevel,
        string feedbackText,
        HitGrade? lastGrade,
        double feedbackAgeSec,
        bool isWaiting) : ICustomDrawOperation
    {
        public Rect Bounds => bounds;
        public bool HitTest(Point p) => false;
        public bool Equals(ICustomDrawOperation? other) => false;
        public void Dispose() { }

        public void Render(ImmediateDrawingContext context)
        {
            var leaseFeature = context.TryGetFeature<ISkiaSharpApiLeaseFeature>();
            if (leaseFeature is null)
            {
                return;
            }

            using var lease = leaseFeature.Lease();
            SKCanvas canvas = lease.SkCanvas;
            canvas.Save();

            float w = (float)bounds.Width;
            float h = (float)bounds.Height;

            // 1. Background gradient
            canvas.DrawRect(0, 0, w, h, res.BackgroundPaint);

            float sectionBarH = 30f;
            int stringCount = stringLabels.Length;
            if (rowCount > 1)
            {
                DrawWrappedHighway(canvas, w, h, sectionBarH, stringCount);
                DrawFeedback(canvas, w, sectionBarH);
                canvas.Restore();
                return;
            }

            float fretboardH = Math.Clamp(h * 0.23f, 86f, 128f);
            float highwayTop = sectionBarH + 22f;
            float highwayBottom = h - fretboardH - 10f;
            float highwayH = Math.Max(120f, highwayBottom - highwayTop);

            float laneSpacing = highwayH / Math.Max(1, stringCount);
            float strikeX = Math.Clamp(w * 0.18f, 110f, 220f);
            float pixelsPerSec = (w - strikeX - 24f) / (float)lookAheadSec;

            // 2. Section header band
            DrawSectionBanner(canvas, w, sectionBarH, strikeX, pixelsPerSec, currentTimeSec);

            DrawStringLanes(canvas, w, highwayTop, laneSpacing, strikeX - 60f, stringCount, compact: false);

            // 4. Vertical beat grid lines
            DrawBeatGrid(canvas, highwayTop, highwayBottom, strikeX, pixelsPerSec, w, currentTimeSec,
                currentTimeSec + lookAheadSec, showLeadIn: true);

            DrawStrikeLine(canvas, strikeX, highwayTop, highwayBottom);

            // 6. Notes & Chords
            ChartEvent? nextUpcoming = null;
            for (int i = 0; i < events.Count; i++)
            {
                var ev = events[i];
                double dt = ev.TimeSec - currentTimeSec;
                if (dt + ev.DurationSec < -0.55)
                {
                    continue;
                }

                if (dt > lookAheadSec + 0.3)
                {
                    break;
                }

                if (nextUpcoming is null && dt >= -0.05)
                {
                    nextUpcoming = ev;
                }

                HitGrade? grade = (uint)i < (uint)eventGrades.Length ? eventGrades[i] : null;
                DrawChartEvent(canvas, ev, grade, dt, stringCount, highwayTop, laneSpacing, strikeX, pixelsPerSec);
            }

            DrawFeedback(canvas, w, sectionBarH);
            DrawInputMeter(canvas, highwayTop, highwayH);
            DrawMiniFretboard(canvas, 16f, highwayBottom + 10f, w - 32f, fretboardH - 6f, stringCount, nextUpcoming);
            canvas.Restore();
        }

        private void DrawWrappedHighway(SKCanvas canvas, float width, float height, float headerHeight, int stringCount)
        {
            const float topPadding = 6f;
            const float rowGap = 9f;
            const float rowHeader = 19f;
            const float startX = 82f;
            float endX = width - 18f;
            float rowHeight = (height - headerHeight - topPadding * 2 - rowGap * (rowCount - 1)) / rowCount;
            float laneSpacing = (rowHeight - rowHeader) / Math.Max(1, stringCount);
            if (laneSpacing <= 0 || endX <= startX) return;

            var duration = song?.DurationSec ?? 0;
            double time = Math.Clamp(currentTimeSec, 0, Math.Max(0, duration));
            double lastTime = Math.Max(0, duration - 0.000001);
            double currentRowStart = Math.Floor(Math.Min(time, lastTime) / lookAheadSec) * lookAheadSec;
            float pixelsPerSec = (endX - startX) / (float)lookAheadSec;
            DrawSectionBanner(canvas, width, headerHeight, startX, pixelsPerSec, currentRowStart);

            for (int row = 0; row < rowCount; row++)
            {
                double start = currentRowStart + row * lookAheadSec;
                if (row > 0 && start >= duration) break;
                double end = start + lookAheadSec;
                float headerTop = headerHeight + topPadding + row * (rowHeight + rowGap);
                float laneTop = headerTop + rowHeader;
                float laneBottom = headerTop + rowHeight;
                bool active = row == 0;

                canvas.DrawRect(16f, headerTop, width - 32f, rowHeader, res.HeaderBgPaint);
                res.LabelPaint.Color = active ? new SKColor(0x7D, 0xD3, 0xFC) : new SKColor(0x94, 0xA3, 0xB8);
                int wholeSeconds = (int)start;
                canvas.DrawText($"{wholeSeconds / 60}:{wholeSeconds % 60:00}", 24f, headerTop + 13f,
                    SKTextAlign.Left, res.TinyFont, res.LabelPaint);

                DrawStringLanes(canvas, width, laneTop, laneSpacing, startX - 43f, stringCount, compact: true);
                DrawBeatGrid(canvas, laneTop, laneBottom, startX, pixelsPerSec, endX, start, end, showLeadIn: false);
                if (active)
                {
                    float cursor = startX + (float)(time - start) * pixelsPerSec;
                    DrawStrikeLine(canvas, cursor, laneTop, laneBottom);
                    DrawInputMeter(canvas, laneTop, laneBottom - laneTop);
                }

                canvas.Save();
                canvas.ClipRect(new SKRect(startX - 14f, headerTop, width - 2f, laneBottom));
                for (int i = FindEventAtOrAfter(start - longestSustainSec); i < events.Count; i++)
                {
                    var ev = events[i];
                    if (ev.TimeSec >= end) break;
                    bool drawHead = ev.TimeSec >= start;
                    HitGrade? grade = (uint)i < (uint)eventGrades.Length ? eventGrades[i] : null;
                    DrawChartEvent(canvas, ev, grade, ev.TimeSec - start, stringCount, laneTop, laneSpacing,
                        startX, pixelsPerSec, compact: true, drawHead);
                }
                canvas.Restore();
            }
        }

        private int FindEventAtOrAfter(double time)
        {
            int lo = 0;
            int hi = events.Count;
            while (lo < hi)
            {
                int mid = lo + (hi - lo) / 2;
                if (events[mid].TimeSec < time) lo = mid + 1;
                else hi = mid;
            }
            return lo;
        }

        private void DrawStringLanes(SKCanvas canvas, float width, float top, float spacing, float left, int stringCount, bool compact)
        {
            for (int s = 0; s < stringCount; s++)
            {
                float y = StringToY(s, stringCount, top, spacing);
                var color = StringColors[s % StringColors.Length];
                res.LaneBgPaint.Color = s % 2 == 0 ? new SKColor(0x16, 0x1B, 0x26) : new SKColor(0x12, 0x16, 0x20);
                canvas.DrawRect(left, y - spacing * 0.5f, width - left, spacing, res.LaneBgPaint);
                res.StringLinePaint.Color = color.WithAlpha(165);
                res.StringLinePaint.StrokeWidth = compact ? 1f : 1.4f + (stringCount - 1 - s) * 0.45f;
                canvas.DrawLine(left + 6f, y, width - 12f, y, res.StringLinePaint);
                res.LabelPaint.Color = color;
                canvas.DrawText(stringLabels[s], compact ? 19f : 24f, y + (compact ? 3f : 5f),
                    SKTextAlign.Left, compact ? res.CompactFont : res.SmallBoldFont, res.LabelPaint);
            }
        }

        private void DrawStrikeLine(SKCanvas canvas, float x, float top, float bottom)
        {
            float flashAlpha = feedbackAgeSec < 0.35 ? (float)(1.0 - feedbackAgeSec / 0.35) : 0f;
            SKColor strikeColor = isWaiting
                ? new SKColor(0xF5, 0x9E, 0x0B)
                : (flashAlpha > 0f && lastGrade.HasValue ? GradeColor(lastGrade.Value) : new SKColor(0x38, 0xBD, 0xF8));
            res.StrikeGlowPaint.Color = strikeColor.WithAlpha((byte)(55 + flashAlpha * 110));
            canvas.DrawRect(x - 7f, top, 14f, bottom - top, res.StrikeGlowPaint);
            res.StrikeLinePaint.Color = strikeColor;
            canvas.DrawLine(x, top - 4f, x, bottom + 4f, res.StrikeLinePaint);
        }

        private void DrawFeedback(SKCanvas canvas, float w, float sectionBarH)
        {
            if (isWaiting)
            {
                res.FeedbackPaint.Color = new SKColor(0xFB, 0xBF, 0x24);
                canvas.DrawText("WAIT MODE — PLAY HIGHLIGHTED NOTE", w * 0.52f, sectionBarH - 7f, SKTextAlign.Center, res.FeedbackFont, res.FeedbackPaint);
            }
            else if (!string.IsNullOrEmpty(feedbackText) && feedbackAgeSec < 0.9 && lastGrade.HasValue)
            {
                byte alpha = (byte)Math.Clamp((1.0 - feedbackAgeSec / 0.9) * 255.0, 0, 255);
                res.FeedbackPaint.Color = GradeColor(lastGrade.Value).WithAlpha(alpha);
                canvas.DrawText(feedbackText, w * 0.52f, sectionBarH - 7f, SKTextAlign.Center, res.FeedbackFont, res.FeedbackPaint);
            }

        }

        private void DrawSectionBanner(SKCanvas canvas, float w, float barH, float strikeX, float pps, double timeOrigin)
        {
            canvas.DrawRect(0, 0, w, barH, res.HeaderBgPaint);
            if (song is null)
            {
                return;
            }

            foreach (var sec in song.Sections)
            {
                float x0 = strikeX + (float)((sec.StartSec - timeOrigin) * pps);
                float x1 = strikeX + (float)((sec.EndSec - timeOrigin) * pps);
                if (x1 < 0 || x0 > w)
                {
                    continue;
                }

                float drawX = Math.Max(0, x0);
                res.SectionEdgePaint.Color = new SKColor(0x38, 0xBD, 0xF8, 120);
                canvas.DrawLine(x0, 2f, x0, barH - 2f, res.SectionEdgePaint);

                res.LabelPaint.Color = new SKColor(0xCB, 0xD5, 0xE1);
                canvas.DrawText(sec.Name, drawX + 8f, barH - 8f, SKTextAlign.Left, res.SmallBoldFont, res.LabelPaint);
            }
        }

        private void DrawBeatGrid(SKCanvas canvas, float top, float bottom, float strikeX, float pps, float w,
            double start, double end, bool showLeadIn)
        {
            double bpm = song?.TempoMap.Count > 0 ? song.TempoMap[0].Bpm : 120.0;
            int beatsPerBar = song?.TempoMap.Count > 0 ? song.TempoMap[0].Numerator : 4;
            double beatSec = 60.0 / Math.Clamp(bpm, 30.0, 300.0);

            int firstBeat = Math.Max(0, (int)Math.Floor((start - (showLeadIn ? 0.5 : 0)) / beatSec));
            int lastBeat = (int)Math.Ceiling(end / beatSec);

            for (int b = firstBeat; b <= lastBeat; b++)
            {
                float x = strikeX + (float)((b * beatSec - start) * pps);
                if (x < strikeX - (showLeadIn ? 40f : 0f) || x > w)
                {
                    continue;
                }

                bool isBar = beatsPerBar > 0 && (b % beatsPerBar == 0);
                res.GridLinePaint.Color = isBar ? new SKColor(0x47, 0x55, 0x69, 150) : new SKColor(0x33, 0x41, 0x55, 75);
                res.GridLinePaint.StrokeWidth = isBar ? 1.6f : 1.0f;
                canvas.DrawLine(x, top, x, bottom, res.GridLinePaint);
            }
        }

        private void DrawChartEvent(
            SKCanvas canvas,
            ChartEvent ev,
            HitGrade? grade,
            double dt,
            int stringCount,
            float highwayTop,
            float laneSpacing,
            float strikeX,
            float pps,
            bool compact = false,
            bool drawHead = true)
        {
            float x = strikeX + (float)(dt * pps);
            float pillW = compact ? 23f : 36f;
            float pillH = compact ? Math.Clamp(laneSpacing * 0.9f, 9f, 19f) : Math.Clamp(laneSpacing * 0.68f, 20f, 32f);
            var fretFont = compact ? res.CompactFont : res.FretFont;

            // Chord bounding box
            if (drawHead && ev.IsChord && ev.Notes.Length >= 2)
            {
                float minY = float.MaxValue;
                float maxY = float.MinValue;
                for (int n = 0; n < ev.Notes.Length; n++)
                {
                    float ny = StringToY(ev.Notes[n].StringIndex, stringCount, highwayTop, laneSpacing);
                    if (ny < minY) minY = ny;
                    if (ny > maxY) maxY = ny;
                }

                var boxRect = new SKRect(x - pillW * 0.62f, minY - pillH * 0.62f, x + pillW * 0.62f, maxY + pillH * 0.62f);
                res.ChordBoxFill.Color = grade is HitGrade.Perfect or HitGrade.Good or HitGrade.Ok
                    ? new SKColor(0x22, 0xC5, 0x5E, 45)
                    : new SKColor(0x38, 0xBD, 0xF8, 34);
                res.ChordBoxStroke.Color = grade is HitGrade.Miss or HitGrade.WrongNote
                    ? new SKColor(0xEF, 0x44, 0x44, 190)
                    : new SKColor(0x38, 0xBD, 0xF8, 190);
                canvas.DrawRoundRect(boxRect, 8f, 8f, res.ChordBoxFill);
                canvas.DrawRoundRect(boxRect, 8f, 8f, res.ChordBoxStroke);

                if (!string.IsNullOrEmpty(ev.ChordName) && (!compact || laneSpacing >= 14f))
                {
                    res.LabelPaint.Color = new SKColor(0x7D, 0xD3, 0xFC);
                    canvas.DrawText(ev.ChordName, x, boxRect.Top - 5f, SKTextAlign.Center, res.SmallBoldFont, res.LabelPaint);
                }
            }

            // Draw each note pill
            for (int n = 0; n < ev.Notes.Length; n++)
            {
                var note = ev.Notes[n];
                float y = StringToY(note.StringIndex, stringCount, highwayTop, laneSpacing);
                var baseCol = StringColors[note.StringIndex % StringColors.Length];
                var fillCol = grade switch
                {
                    HitGrade.Perfect or HitGrade.Good or HitGrade.Ok => new SKColor(0x22, 0xC5, 0x5E),
                    HitGrade.Miss or HitGrade.WrongNote => new SKColor(0x47, 0x55, 0x69),
                    _ => baseCol
                };

                // Sustain tail (dead notes are percussive and have no sustain)
                if (!note.IsDeadNote && note.DurationSec > 0.22)
                {
                    float tailLen = (float)(note.DurationSec * pps) - pillW * 0.4f;
                    if (tailLen > 6f)
                    {
                        res.SustainPaint.Color = fillCol.WithAlpha(115);
                        float radius = compact ? 2f : 5f;
                        float left = x + pillW * 0.25f;
                        if (!drawHead) left = Math.Max(left, strikeX);
                        float right = x + pillW * 0.25f + tailLen;
                        if (right > left)
                            canvas.DrawRoundRect(new SKRect(left, y - radius, right, y + radius), radius, radius, res.SustainPaint);
                    }
                }

                if (!drawHead) continue;

                // Note pill
                var pillRect = new SKRect(x - pillW * 0.5f, y - pillH * 0.5f, x + pillW * 0.5f, y + pillH * 0.5f);
                res.NoteFillPaint.Color = note.IsDeadNote && grade is null
                    ? new SKColor(0x1E, 0x29, 0x3B)
                    : fillCol;
                canvas.DrawRoundRect(pillRect, 7f, 7f, res.NoteFillPaint);
                if (note.IsDeadNote && grade is null)
                {
                    var prevBorder = res.NoteBorderPaint.Color;
                    res.NoteBorderPaint.Color = baseCol;
                    canvas.DrawRoundRect(pillRect, 7f, 7f, res.NoteBorderPaint);
                    res.NoteBorderPaint.Color = prevBorder;
                }
                else
                {
                    canvas.DrawRoundRect(pillRect, 7f, 7f, res.NoteBorderPaint);
                }

                // Fret number or 'X' for dead/muted notes
                res.FretTextPaint.Color = note.IsDeadNote && grade is null ? baseCol : SKColors.White;
                canvas.DrawText(note.IsDeadNote ? "X" : note.Fret.ToString(), x, y + (compact ? 3.5f : 5.5f),
                    SKTextAlign.Center, fretFont, res.FretTextPaint);

                // Technique indicator badge
                string? techBadge = FormatTechniqueBadge(note);
                if (techBadge is not null)
                {
                    res.LabelPaint.Color = new SKColor(0xFD, 0xE0, 0x47);
                    canvas.DrawText(techBadge, x + pillW * 0.5f + 4f, y - pillH * 0.25f, SKTextAlign.Left,
                        compact ? res.CompactFont : res.TinyFont, res.LabelPaint);
                }
            }
        }

        private void DrawInputMeter(SKCanvas canvas, float top, float height)
        {
            float barX = 6f;
            float barW = 10f;
            canvas.DrawRoundRect(new SKRect(barX, top, barX + barW, top + height), 4f, 4f, res.MeterBgPaint);

            float clamped = Math.Clamp(inputLevel * 1.8f, 0f, 1f);
            float fillH = height * clamped;
            if (fillH > 1f)
            {
                res.MeterFillPaint.Color = clamped > 0.85f
                    ? new SKColor(0xEF, 0x44, 0x44)
                    : (clamped > 0.55f ? new SKColor(0xF5, 0x9E, 0x0B) : new SKColor(0x22, 0xC5, 0x5E));
                canvas.DrawRoundRect(new SKRect(barX, top + height - fillH, barX + barW, top + height), 4f, 4f, res.MeterFillPaint);
            }
        }

        private void DrawMiniFretboard(SKCanvas canvas, float x, float y, float w, float h, int stringCount, ChartEvent? upcoming)
        {
            const int visibleFrets = 15;
            var boardRect = new SKRect(x, y, x + w, y + h);
            canvas.DrawRoundRect(boardRect, 8f, 8f, res.FretboardBgPaint);
            canvas.DrawRoundRect(boardRect, 8f, 8f, res.FretboardBorderPaint);

            float nutX = x + 38f;
            float fretAreaW = Math.Max(100f, w - 50f);
            float fretStep = fretAreaW / visibleFrets;
            float innerTop = y + 10f;
            float innerH = Math.Max(40f, h - 24f);
            float strStep = innerH / Math.Max(1, stringCount - 1);

            // Nut
            canvas.DrawLine(nutX, innerTop, nutX, innerTop + innerH, res.NutPaint);

            // Frets & inlays
            int[] inlays = [3, 5, 7, 9, 12, 15];
            for (int f = 1; f <= visibleFrets; f++)
            {
                float fx = nutX + f * fretStep;
                canvas.DrawLine(fx, innerTop, fx, innerTop + innerH, res.FretWirePaint);

                if (Array.IndexOf(inlays, f) >= 0)
                {
                    float cx = fx - fretStep * 0.5f;
                    canvas.DrawCircle(cx, innerTop + innerH * 0.5f, 3.5f, res.InlayPaint);
                    res.LabelPaint.Color = new SKColor(0x94, 0xA3, 0xB8);
                    canvas.DrawText(f.ToString(), cx, y + h - 3f, SKTextAlign.Center, res.TinyFont, res.LabelPaint);
                }
            }

            // Strings
            for (int s = 0; s < stringCount; s++)
            {
                float sy = innerTop + (stringCount - 1 - s) * strStep;
                res.StringLinePaint.Color = StringColors[s % StringColors.Length].WithAlpha(110);
                res.StringLinePaint.StrokeWidth = 1.2f;
                canvas.DrawLine(nutX, sy, nutX + fretAreaW, sy, res.StringLinePaint);
            }

            // Highlight upcoming finger positions
            if (upcoming is not null)
            {
                for (int n = 0; n < upcoming.Notes.Length; n++)
                {
                    var note = upcoming.Notes[n];
                    int fret = Math.Clamp(note.Fret, 0, visibleFrets);
                    float cx = fret == 0 ? nutX - 16f : nutX + (fret - 0.5f) * fretStep;
                    float cy = innerTop + (stringCount - 1 - note.StringIndex) * strStep;
                    var strCol = StringColors[note.StringIndex % StringColors.Length];

                    res.NoteFillPaint.Color = note.IsDeadNote ? new SKColor(0x1E, 0x29, 0x3B) : strCol;
                    canvas.DrawCircle(cx, cy, 9.5f, res.NoteFillPaint);
                    canvas.DrawCircle(cx, cy, 9.5f, res.NoteBorderPaint);
                    res.FretTextPaint.Color = note.IsDeadNote ? strCol : SKColors.White;
                    canvas.DrawText(note.IsDeadNote ? "X" : note.Fret.ToString(), cx, cy + 4f, SKTextAlign.Center, res.TinyFont, res.FretTextPaint);
                }
            }
        }

        private static float StringToY(int stringIndex, int stringCount, float top, float laneSpacing)
        {
            // Standard TAB orientation: highest string (index N-1) on top, lowest string (index 0) at bottom.
            int visualRow = (stringCount - 1) - Math.Clamp(stringIndex, 0, stringCount - 1);
            return top + (visualRow + 0.5f) * laneSpacing;
        }

        private static SKColor GradeColor(HitGrade grade) => grade switch
        {
            HitGrade.Perfect => new SKColor(0x22, 0xC5, 0x5E),
            HitGrade.Good => new SKColor(0x38, 0xBD, 0xF8),
            HitGrade.Ok => new SKColor(0xF5, 0x9E, 0x0B),
            HitGrade.WrongNote => new SKColor(0xFB, 0x71, 0x85),
            _ => new SKColor(0xEF, 0x44, 0x44)
        };

        private static string? FormatTechniqueBadge(ChartNote note)
        {
            if (note.HasTechnique(Technique.Bend)) return "B↑";
            if (note.HasTechnique(Technique.SlideUp)) return "S/";
            if (note.HasTechnique(Technique.SlideDown)) return "S\\";
            if (note.HasTechnique(Technique.Vibrato)) return "~";
            if (note.HasTechnique(Technique.HammerOn)) return "H";
            if (note.HasTechnique(Technique.PullOff)) return "P";
            if (note.HasTechnique(Technique.PalmMute)) return "PM";
            return null;
        }
    }

    private sealed class HighwayRenderResources
    {
        public SKPaint BackgroundPaint { get; } = new() { Color = new SKColor(0x0B, 0x0F, 0x19), Style = SKPaintStyle.Fill };
        public SKPaint HeaderBgPaint { get; } = new() { Color = new SKColor(0x11, 0x18, 0x27), Style = SKPaintStyle.Fill };
        public SKPaint LaneBgPaint { get; } = new() { Style = SKPaintStyle.Fill };
        public SKPaint StringLinePaint { get; } = new() { Style = SKPaintStyle.Stroke, IsAntialias = true };
        public SKPaint GridLinePaint { get; } = new() { Style = SKPaintStyle.Stroke };
        public SKPaint SectionEdgePaint { get; } = new() { Style = SKPaintStyle.Stroke, StrokeWidth = 2f };
        public SKPaint StrikeGlowPaint { get; } = new() { Style = SKPaintStyle.Fill };
        public SKPaint StrikeLinePaint { get; } = new() { Style = SKPaintStyle.Stroke, StrokeWidth = 3f, IsAntialias = true };
        public SKPaint ChordBoxFill { get; } = new() { Style = SKPaintStyle.Fill, IsAntialias = true };
        public SKPaint ChordBoxStroke { get; } = new() { Style = SKPaintStyle.Stroke, StrokeWidth = 2f, IsAntialias = true };
        public SKPaint SustainPaint { get; } = new() { Style = SKPaintStyle.Fill, IsAntialias = true };
        public SKPaint NoteFillPaint { get; } = new() { Style = SKPaintStyle.Fill, IsAntialias = true };
        public SKPaint NoteBorderPaint { get; } = new() { Color = new SKColor(0xFF, 0xFF, 0xFF, 200), Style = SKPaintStyle.Stroke, StrokeWidth = 1.6f, IsAntialias = true };
        public SKPaint FretTextPaint { get; } = new() { IsAntialias = true };
        public SKPaint LabelPaint { get; } = new() { IsAntialias = true };
        public SKPaint FeedbackPaint { get; } = new() { IsAntialias = true };
        public SKPaint MeterBgPaint { get; } = new() { Color = new SKColor(0x1E, 0x29, 0x3B), Style = SKPaintStyle.Fill };
        public SKPaint MeterFillPaint { get; } = new() { Style = SKPaintStyle.Fill };
        public SKPaint FretboardBgPaint { get; } = new() { Color = new SKColor(0x14, 0x11, 0x10), Style = SKPaintStyle.Fill, IsAntialias = true };
        public SKPaint FretboardBorderPaint { get; } = new() { Color = new SKColor(0x33, 0x41, 0x55), Style = SKPaintStyle.Stroke, StrokeWidth = 1.2f, IsAntialias = true };
        public SKPaint NutPaint { get; } = new() { Color = new SKColor(0xE2, 0xE8, 0xF0), Style = SKPaintStyle.Stroke, StrokeWidth = 4f };
        public SKPaint FretWirePaint { get; } = new() { Color = new SKColor(0x47, 0x55, 0x69), Style = SKPaintStyle.Stroke, StrokeWidth = 1.4f };
        public SKPaint InlayPaint { get; } = new() { Color = new SKColor(0x64, 0x74, 0x8B), Style = SKPaintStyle.Fill, IsAntialias = true };

        public SKFont FretFont { get; } = new(SKTypeface.FromFamilyName("Inter", SKFontStyle.Bold), 16f);
        public SKFont CompactFont { get; } = new(SKTypeface.FromFamilyName("Inter", SKFontStyle.Bold), 10f);
        public SKFont SmallBoldFont { get; } = new(SKTypeface.FromFamilyName("Inter", SKFontStyle.Bold), 13f);
        public SKFont TinyFont { get; } = new(SKTypeface.FromFamilyName("Inter", SKFontStyle.Bold), 11f);
        public SKFont FeedbackFont { get; } = new(SKTypeface.FromFamilyName("Inter", SKFontStyle.Bold), 20f);
    }
}
