using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using ClipCutter.Core.Services;
using ClipCutter.Core.Utils;

namespace ClipCutter.Controls;

/// <summary>
/// High-FPS Clipchamp-style interactive timeline rendered directly via Skia DrawingContext.
/// Supports filmstrip thumbnails, audio waveform, draggable In/Out handles with snapping,
/// draggable playhead, mouse-wheel zoom around cursor, and horizontal panning.
/// </summary>
public sealed class TimelineControl : Control
{
    public static readonly StyledProperty<double> DurationSecProperty =
        AvaloniaProperty.Register<TimelineControl, double>(nameof(DurationSec), 0.0);

    public static readonly StyledProperty<double> CurrentSecProperty =
        AvaloniaProperty.Register<TimelineControl, double>(nameof(CurrentSec), 0.0);

    public static readonly StyledProperty<double> InSecProperty =
        AvaloniaProperty.Register<TimelineControl, double>(nameof(InSec), 0.0);

    public static readonly StyledProperty<double> OutSecProperty =
        AvaloniaProperty.Register<TimelineControl, double>(nameof(OutSec), 0.0);

    public static readonly StyledProperty<double> ZoomProperty =
        AvaloniaProperty.Register<TimelineControl, double>(nameof(Zoom), 1.0);

    public static readonly StyledProperty<double> ScrollOffsetSecProperty =
        AvaloniaProperty.Register<TimelineControl, double>(nameof(ScrollOffsetSec), 0.0);

    public static readonly StyledProperty<float[]?> WaveformPeaksProperty =
        AvaloniaProperty.Register<TimelineControl, float[]?>(nameof(WaveformPeaks));

    public static readonly StyledProperty<IReadOnlyList<string>?> FilmstripPathsProperty =
        AvaloniaProperty.Register<TimelineControl, IReadOnlyList<string>?>(nameof(FilmstripPaths));

    public static readonly StyledProperty<IReadOnlyList<TimeRange>?> CutRangesProperty =
        AvaloniaProperty.Register<TimelineControl, IReadOnlyList<TimeRange>?>(nameof(CutRanges));

    public static readonly StyledProperty<double> SourceFpsProperty =
        AvaloniaProperty.Register<TimelineControl, double>(nameof(SourceFps), 30.0);

    public double DurationSec
    {
        get => GetValue(DurationSecProperty);
        set => SetValue(DurationSecProperty, value);
    }

    public double CurrentSec
    {
        get => GetValue(CurrentSecProperty);
        set => SetValue(CurrentSecProperty, value);
    }

    public double InSec
    {
        get => GetValue(InSecProperty);
        set => SetValue(InSecProperty, value);
    }

    public double OutSec
    {
        get => GetValue(OutSecProperty);
        set => SetValue(OutSecProperty, value);
    }

    public double Zoom
    {
        get => GetValue(ZoomProperty);
        set => SetValue(ZoomProperty, Math.Clamp(value, 1.0, 20.0));
    }

    public double ScrollOffsetSec
    {
        get => GetValue(ScrollOffsetSecProperty);
        set => SetValue(ScrollOffsetSecProperty, Math.Max(0.0, value));
    }

    public float[]? WaveformPeaks
    {
        get => GetValue(WaveformPeaksProperty);
        set => SetValue(WaveformPeaksProperty, value);
    }

    public IReadOnlyList<string>? FilmstripPaths
    {
        get => GetValue(FilmstripPathsProperty);
        set => SetValue(FilmstripPathsProperty, value);
    }

    public IReadOnlyList<TimeRange>? CutRanges
    {
        get => GetValue(CutRangesProperty);
        set => SetValue(CutRangesProperty, value);
    }

    public double SourceFps
    {
        get => GetValue(SourceFpsProperty);
        set => SetValue(SourceFpsProperty, value);
    }

    public event Action<double, bool>? ScrubRequested;
    public event Action<double>? InChanged;
    public event Action<double>? OutChanged;
    public event Action<double>? ZoomChanged;

    private enum DragMode { None, Playhead, InHandle, OutHandle, Pan }

    private DragMode _dragMode = DragMode.None;
    private double _panStartX;
    private double _panStartOffsetSec;
    private readonly List<Bitmap> _filmstripBitmaps = [];

    // Cached brushes and pens (zero per-frame GC allocations)
    private static readonly IBrush BgBrush = new SolidColorBrush(Color.Parse("#14171F"));
    private static readonly IBrush RulerBgBrush = new SolidColorBrush(Color.Parse("#1A1E28"));
    private static readonly IBrush TrackBgBrush = new SolidColorBrush(Color.Parse("#1D2230"));
    private static readonly IBrush WaveTrackBgBrush = new SolidColorBrush(Color.Parse("#171B26"));
    private static readonly IBrush DimMaskBrush = new SolidColorBrush(Color.FromArgb(165, 10, 12, 18));
    private static readonly IBrush CutRangeFillBrush = new SolidColorBrush(Color.FromArgb(155, 196, 48, 68));
    private static readonly Pen CutRangeBorderPen = new(new SolidColorBrush(Color.Parse("#FF5E74")), 1.5);
    private static readonly IBrush SelectionFillBrush = new SolidColorBrush(Color.FromArgb(26, 124, 108, 246));
    private static readonly IBrush HandleBrush = new SolidColorBrush(Color.Parse("#7C6CF6"));
    private static readonly IBrush HandleGripBrush = new SolidColorBrush(Color.FromArgb(220, 255, 255, 255));
    private static readonly IBrush PlayheadBrush = new SolidColorBrush(Color.Parse("#FF4D5A"));
    private static readonly IBrush WaveActiveBrush = new SolidColorBrush(Color.Parse("#4FD1C5"));
    private static readonly IBrush WaveInactiveBrush = new SolidColorBrush(Color.FromArgb(95, 108, 122, 152));
    private static readonly IBrush RulerTextBrush = new SolidColorBrush(Color.Parse("#8E97AD"));
    private static readonly IBrush BadgeBgBrush = new SolidColorBrush(Color.FromArgb(220, 26, 30, 42));
    private static readonly IBrush BadgeTextBrush = new SolidColorBrush(Color.Parse("#E6E9F5"));

    private static readonly Pen RulerTickPen = new(new SolidColorBrush(Color.Parse("#3A4256")), 1);
    private static readonly Pen RulerMinorPen = new(new SolidColorBrush(Color.Parse("#272D3D")), 1);
    private static readonly Pen SeparatorPen = new(new SolidColorBrush(Color.Parse("#2A3042")), 1);
    private static readonly Pen SelectionBorderPen = new(new SolidColorBrush(Color.Parse("#7C6CF6")), 2);
    private static readonly Pen PlayheadPen = new(PlayheadBrush, 2);

    private static readonly Typeface RulerTypeface = new("Consolas, Cascadia Mono, monospace");
    private static readonly Cursor CursorResize = new(StandardCursorType.SizeWestEast);
    private static readonly Cursor CursorHand = new(StandardCursorType.Hand);
    private static readonly Cursor CursorDefault = new(StandardCursorType.Arrow);

    private const double PadX = 14;
    private const double RulerHeight = 24;
    private const double VideoTrackHeight = 58;
    private const double TrackGap = 4;
    private const double WaveTrackHeight = 40;
    private const double HandleWidth = 12;

    static TimelineControl()
    {
        AffectsRender<TimelineControl>(
            DurationSecProperty,
            CurrentSecProperty,
            InSecProperty,
            OutSecProperty,
            ZoomProperty,
            ScrollOffsetSecProperty,
            WaveformPeaksProperty,
            CutRangesProperty);
    }

    public TimelineControl()
    {
        ClipToBounds = true;
        MinHeight = RulerHeight + VideoTrackHeight + TrackGap + WaveTrackHeight + 10;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == FilmstripPathsProperty)
        {
            ReloadFilmstripBitmaps(change.GetNewValue<IReadOnlyList<string>?>());
            InvalidateVisual();
        }
        else if (change.Property == ZoomProperty || change.Property == DurationSecProperty)
        {
            ClampScrollOffset();
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        DisposeFilmstripBitmaps();
    }

    private void ReloadFilmstripBitmaps(IReadOnlyList<string>? paths)
    {
        DisposeFilmstripBitmaps();
        if (paths is null || paths.Count == 0) return;

        foreach (var p in paths)
        {
            try
            {
                if (!File.Exists(p)) continue;
                using var fs = File.OpenRead(p);
                _filmstripBitmaps.Add(new Bitmap(fs));
            }
            catch (Exception ex)
            {
                AppLogger.Debug("Timeline", $"Skipping unreadable thumbnail '{p}': {ex.Message}");
            }
        }
    }

    private void DisposeFilmstripBitmaps()
    {
        foreach (var bmp in _filmstripBitmaps)
        {
            try { bmp.Dispose(); }
            catch (Exception ex) { AppLogger.Debug("Timeline", $"Bitmap dispose failed: {ex.Message}"); }
        }
        _filmstripBitmaps.Clear();
    }

    private double TrackWidth => Math.Max(40, Bounds.Width - PadX * 2);
    private double VisibleDurationSec => DurationSec > 0 ? DurationSec / Math.Max(1.0, Zoom) : 1.0;

    private void ClampScrollOffset()
    {
        if (DurationSec <= 0)
        {
            ScrollOffsetSec = 0;
            return;
        }
        var maxOffset = Math.Max(0, DurationSec - VisibleDurationSec);
        if (ScrollOffsetSec > maxOffset)
            ScrollOffsetSec = maxOffset;
    }

    private double SecToX(double sec)
    {
        if (DurationSec <= 0) return PadX;
        var norm = (sec - ScrollOffsetSec) / VisibleDurationSec;
        return PadX + norm * TrackWidth;
    }

    private double XToSec(double x)
    {
        if (DurationSec <= 0) return 0;
        var norm = (x - PadX) / TrackWidth;
        return Math.Clamp(ScrollOffsetSec + norm * VisibleDurationSec, 0, DurationSec);
    }

    public override void Render(DrawingContext ctx)
    {
        var w = Bounds.Width;
        var h = Bounds.Height;
        if (w <= 0 || h <= 0) return;

        // Background
        ctx.FillRectangle(BgBrush, new Rect(0, 0, w, h));

        // Ruler background
        ctx.FillRectangle(RulerBgBrush, new Rect(0, 0, w, RulerHeight));
        ctx.DrawLine(SeparatorPen, new Point(0, RulerHeight), new Point(w, RulerHeight));

        var videoTop = RulerHeight + 4;
        var waveTop = videoTop + VideoTrackHeight + TrackGap;
        var tracksBottom = waveTop + WaveTrackHeight;

        var videoRect = new Rect(PadX, videoTop, TrackWidth, VideoTrackHeight);
        var waveRect = new Rect(PadX, waveTop, TrackWidth, WaveTrackHeight);

        ctx.FillRectangle(TrackBgBrush, videoRect, 4);
        ctx.FillRectangle(WaveTrackBgBrush, waveRect, 4);

        if (DurationSec <= 0.01)
        {
            var emptyText = new FormattedText(
                "Откройте видеофайл или перетащите его в окно, чтобы начать монтаж",
                CultureInfo.CurrentCulture,
                FlowDirection.LeftToRight,
                Typeface.Default,
                13,
                RulerTextBrush);
            ctx.DrawText(emptyText, new Point((w - emptyText.Width) / 2, videoTop + (VideoTrackHeight + WaveTrackHeight - emptyText.Height) / 2));
            return;
        }

        // 1. Time Ruler ticks & labels
        DrawTimeRuler(ctx, w);

        // 2. Video Filmstrip (clipped to videoRect)
        using (ctx.PushClip(videoRect))
        {
            DrawFilmstrip(ctx, videoTop, VideoTrackHeight);
        }

        // 3. Audio Waveform (clipped to waveRect)
        using (ctx.PushClip(waveRect))
        {
            DrawWaveform(ctx, waveTop, WaveTrackHeight);
        }

        // 4. Trim regions & selection overlay
        var inX = Math.Clamp(SecToX(InSec), PadX, PadX + TrackWidth);
        var outX = Math.Clamp(SecToX(OutSec), PadX, PadX + TrackWidth);
        var tracksHeight = tracksBottom - videoTop;

        if (inX > PadX)
            ctx.FillRectangle(DimMaskBrush, new Rect(PadX, videoTop, inX - PadX, tracksHeight));

        if (outX < PadX + TrackWidth)
            ctx.FillRectangle(DimMaskBrush, new Rect(outX, videoTop, (PadX + TrackWidth) - outX, tracksHeight));

        if (outX > inX)
        {
            var selRect = new Rect(inX, videoTop, outX - inX, tracksHeight);
            ctx.FillRectangle(SelectionFillBrush, selRect);
            ctx.DrawLine(SelectionBorderPen, new Point(inX, videoTop + 1), new Point(outX, videoTop + 1));
            ctx.DrawLine(SelectionBorderPen, new Point(inX, tracksBottom - 1), new Point(outX, tracksBottom - 1));
        }

        // Render interior deleted (cut-out) ranges in crimson overlay
        var cutRanges = CutRanges;
        if (cutRanges is not null && cutRanges.Count > 0)
        {
            foreach (var cut in cutRanges)
            {
                var cx1 = Math.Clamp(SecToX(cut.StartSec), PadX, PadX + TrackWidth);
                var cx2 = Math.Clamp(SecToX(cut.EndSec), PadX, PadX + TrackWidth);
                if (cx2 <= cx1 + 1) continue;

                ctx.FillRectangle(CutRangeFillBrush, new Rect(cx1, videoTop, cx2 - cx1, tracksHeight));
                ctx.DrawLine(CutRangeBorderPen, new Point(cx1, videoTop), new Point(cx1, tracksBottom));
                ctx.DrawLine(CutRangeBorderPen, new Point(cx2, videoTop), new Point(cx2, tracksBottom));
            }
        }

        // Left (In) & Right (Out) draggable handles
        DrawTrimHandle(ctx, SecToX(InSec), videoTop, tracksHeight, isLeft: true);
        DrawTrimHandle(ctx, SecToX(OutSec), videoTop, tracksHeight, isLeft: false);

        // Selection duration badge
        var selDur = Math.Max(0, OutSec - InSec);
        if (outX - inX > 76)
        {
            var badgeText = new FormattedText(
                Timecode.Format(selDur, includeFraction: true),
                CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight,
                RulerTypeface,
                11,
                BadgeTextBrush);
            var bx = Math.Clamp((inX + outX - badgeText.Width) / 2, PadX + 16, PadX + TrackWidth - badgeText.Width - 16);
            var by = videoTop + 4;
            ctx.FillRectangle(BadgeBgBrush, new Rect(bx - 6, by - 2, badgeText.Width + 12, badgeText.Height + 4), 4);
            ctx.DrawText(badgeText, new Point(bx, by));
        }

        // 5. Playhead
        var playX = SecToX(CurrentSec);
        if (playX >= PadX - 2 && playX <= PadX + TrackWidth + 2)
        {
            ctx.DrawLine(PlayheadPen, new Point(playX, 0), new Point(playX, tracksBottom + 4));

            // Shield cap at top of ruler
            var capGeo = new StreamGeometry();
            using (var g = capGeo.Open())
            {
                g.BeginFigure(new Point(playX - 6, 0), true);
                g.LineTo(new Point(playX + 6, 0));
                g.LineTo(new Point(playX + 6, 9));
                g.LineTo(new Point(playX, 15));
                g.LineTo(new Point(playX - 6, 9));
                g.EndFigure(true);
            }
            ctx.DrawGeometry(PlayheadBrush, null, capGeo);
        }
    }

    private void DrawTimeRuler(DrawingContext ctx, double width)
    {
        var pps = TrackWidth / Math.Max(0.1, VisibleDurationSec);
        double[] steps = [0.2, 0.5, 1, 2, 5, 10, 15, 30, 60, 120, 300, 600];
        var majorStep = steps.FirstOrDefault(s => s * pps >= 72);
        if (majorStep <= 0) majorStep = 600;
        var minorStep = majorStep / 5.0;

        var startSec = Math.Floor(ScrollOffsetSec / minorStep) * minorStep;
        var endSec = Math.Min(DurationSec, ScrollOffsetSec + VisibleDurationSec + minorStep);

        for (var t = startSec; t <= endSec; t += minorStep)
        {
            if (t < 0) continue;
            var x = SecToX(t);
            if (x < PadX - 1 || x > width - PadX + 1) continue;

            var isMajor = Math.Abs(t % majorStep) < 0.001 || Math.Abs(majorStep - (t % majorStep)) < 0.001;
            if (isMajor)
            {
                ctx.DrawLine(RulerTickPen, new Point(x, RulerHeight - 9), new Point(x, RulerHeight));
                var label = Timecode.Format(t, includeFraction: majorStep < 1);
                var ft = new FormattedText(label, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, RulerTypeface, 10.5, RulerTextBrush);
                ctx.DrawText(ft, new Point(x + 3, 4));
            }
            else
            {
                ctx.DrawLine(RulerMinorPen, new Point(x, RulerHeight - 4), new Point(x, RulerHeight));
            }
        }
    }

    private void DrawFilmstrip(DrawingContext ctx, double top, double height)
    {
        if (_filmstripBitmaps.Count == 0) return;

        var totalPx = TrackWidth * Zoom;
        var slotW = totalPx / _filmstripBitmaps.Count;

        for (var i = 0; i < _filmstripBitmaps.Count; i++)
        {
            var slotStartSec = (DurationSec * i) / _filmstripBitmaps.Count;
            var x = SecToX(slotStartSec);
            if (x + slotW < PadX || x > PadX + TrackWidth) continue;

            var dest = new Rect(x, top, Math.Max(1, slotW + 0.5), height);
            ctx.DrawImage(_filmstripBitmaps[i], dest);
        }
    }

    private void DrawWaveform(DrawingContext ctx, double top, double height)
    {
        var peaks = WaveformPeaks;
        if (peaks is null || peaks.Length == 0) return;

        var midY = top + height * 0.5;
        var maxAmp = (height - 6) * 0.5;

        var startBucket = Math.Clamp((int)Math.Floor((ScrollOffsetSec / DurationSec) * peaks.Length), 0, peaks.Length - 1);
        var endBucket = Math.Clamp((int)Math.Ceiling(((ScrollOffsetSec + VisibleDurationSec) / DurationSec) * peaks.Length), startBucket, peaks.Length - 1);

        var totalPx = TrackWidth * Zoom;
        var barStepPx = totalPx / peaks.Length;
        var stride = barStepPx < 2.0 ? Math.Max(1, (int)Math.Ceiling(2.0 / Math.Max(0.1, barStepPx))) : 1;
        var barW = Math.Max(1.4, barStepPx * stride - 0.8);

        for (var i = startBucket; i <= endBucket; i += stride)
        {
            float peak = 0;
            for (var k = 0; k < stride && i + k < peaks.Length; k++)
                if (peaks[i + k] > peak) peak = peaks[i + k];

            var t = ((double)i / peaks.Length) * DurationSec;
            var x = SecToX(t);
            if (x < PadX - barW || x > PadX + TrackWidth + barW) continue;

            var amp = Math.Max(1.5, peak * maxAmp);
            var brush = (t >= InSec && t <= OutSec) ? WaveActiveBrush : WaveInactiveBrush;
            ctx.FillRectangle(brush, new Rect(x, midY - amp, barW, amp * 2), 1);
        }
    }

    private static void DrawTrimHandle(DrawingContext ctx, double x, double top, double height, bool isLeft)
    {
        var rx = isLeft ? x - HandleWidth : x;
        var rect = new Rect(rx, top, HandleWidth, height);
        ctx.FillRectangle(HandleBrush, rect, 4);

        // 3 subtle vertical grip dots in the middle
        var cx = rx + HandleWidth * 0.5;
        var cy = top + height * 0.5;
        ctx.FillRectangle(HandleGripBrush, new Rect(cx - 1, cy - 10, 2, 20), 1);
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (DurationSec <= 0.01) return;

        var pt = e.GetPosition(this);
        var props = e.GetCurrentPoint(this).Properties;

        if (props.IsMiddleButtonPressed)
        {
            _dragMode = DragMode.Pan;
            _panStartX = pt.X;
            _panStartOffsetSec = ScrollOffsetSec;
            e.Pointer.Capture(this);
            e.Handled = true;
            return;
        }

        if (!props.IsLeftButtonPressed) return;

        var inX = SecToX(InSec);
        var outX = SecToX(OutSec);
        var onTracks = pt.Y >= RulerHeight;

        if (onTracks && Math.Abs(pt.X - (inX - HandleWidth * 0.5)) <= 12)
        {
            _dragMode = DragMode.InHandle;
        }
        else if (onTracks && Math.Abs(pt.X - (outX + HandleWidth * 0.5)) <= 12)
        {
            _dragMode = DragMode.OutHandle;
        }
        else
        {
            _dragMode = DragMode.Playhead;
            ApplyDrag(pt.X, isFinal: false);
        }

        e.Pointer.Capture(this);
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (DurationSec <= 0.01) return;

        var pt = e.GetPosition(this);

        if (_dragMode == DragMode.None)
        {
            var inX = SecToX(InSec);
            var outX = SecToX(OutSec);
            var onTracks = pt.Y >= RulerHeight;
            if (onTracks && (Math.Abs(pt.X - (inX - HandleWidth * 0.5)) <= 12 || Math.Abs(pt.X - (outX + HandleWidth * 0.5)) <= 12))
                Cursor = CursorResize;
            else
                Cursor = CursorHand;
            return;
        }

        if (_dragMode == DragMode.Pan)
        {
            var dx = pt.X - _panStartX;
            var dSec = -(dx / TrackWidth) * VisibleDurationSec;
            ScrollOffsetSec = Math.Clamp(_panStartOffsetSec + dSec, 0, Math.Max(0, DurationSec - VisibleDurationSec));
            e.Handled = true;
            return;
        }

        ApplyDrag(pt.X, isFinal: false);
        e.Handled = true;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_dragMode != DragMode.None)
        {
            var pt = e.GetPosition(this);
            if (_dragMode != DragMode.Pan)
                ApplyDrag(pt.X, isFinal: true);

            _dragMode = DragMode.None;
            e.Pointer.Capture(null);
            e.Handled = true;
        }
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        if (_dragMode == DragMode.None)
            Cursor = CursorDefault;
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        if (DurationSec <= 0.01) return;

        var pt = e.GetPosition(this);
        var mods = e.KeyModifiers;

        if (mods.HasFlag(KeyModifiers.Shift) || (!mods.HasFlag(KeyModifiers.Control) && pt.Y > RulerHeight && Zoom > 1.01))
        {
            // Horizontal pan
            var delta = -e.Delta.Y * VisibleDurationSec * 0.12;
            ScrollOffsetSec = Math.Clamp(ScrollOffsetSec + delta, 0, Math.Max(0, DurationSec - VisibleDurationSec));
            e.Handled = true;
            return;
        }

        // Zoom anchored at mouse cursor
        var anchorSec = XToSec(pt.X);
        var factor = e.Delta.Y > 0 ? 1.25 : 0.8;
        var newZoom = Math.Clamp(Zoom * factor, 1.0, 20.0);
        Zoom = newZoom;

        var newVisible = DurationSec / newZoom;
        var norm = Math.Clamp((pt.X - PadX) / TrackWidth, 0, 1);
        ScrollOffsetSec = Math.Clamp(anchorSec - norm * newVisible, 0, Math.Max(0, DurationSec - newVisible));

        ZoomChanged?.Invoke(newZoom);
        e.Handled = true;
    }

    private void ApplyDrag(double x, bool isFinal)
    {
        var sec = XToSec(x);
        var snapThresholdSec = (8.0 / TrackWidth) * VisibleDurationSec;

        switch (_dragMode)
        {
            case DragMode.Playhead:
                // Gentle magnetic snap to In/Out
                if (Math.Abs(sec - InSec) <= snapThresholdSec) sec = InSec;
                else if (Math.Abs(sec - OutSec) <= snapThresholdSec) sec = OutSec;

                CurrentSec = sec;
                ScrubRequested?.Invoke(sec, isFinal);
                break;

            case DragMode.InHandle:
                if (Math.Abs(sec - CurrentSec) <= snapThresholdSec) sec = CurrentSec;
                sec = Math.Clamp(sec, 0, Math.Max(0, OutSec - TimelineRangeMath.MinSegmentSec));
                InSec = sec;
                InChanged?.Invoke(sec);
                ScrubRequested?.Invoke(sec, isFinal);
                break;

            case DragMode.OutHandle:
                if (Math.Abs(sec - CurrentSec) <= snapThresholdSec) sec = CurrentSec;
                sec = Math.Clamp(sec, Math.Min(DurationSec, InSec + TimelineRangeMath.MinSegmentSec), DurationSec);
                OutSec = sec;
                OutChanged?.Invoke(sec);
                // Show the last kept frame (1 frame before exclusive Out boundary)
                var frameStep = 1.0 / Math.Clamp(SourceFps > 1 ? SourceFps : 30.0, 1.0, 240.0);
                var previewOutFrame = Math.Max(InSec, sec - frameStep);
                ScrubRequested?.Invoke(previewOutFrame, isFinal);
                break;
        }
    }
}
