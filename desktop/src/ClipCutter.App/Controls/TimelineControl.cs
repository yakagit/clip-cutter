using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using ClipCutter.Core.Models;
using ClipCutter.Core.Services;
using ClipCutter.Core.Utils;

namespace ClipCutter.Controls;

public sealed record TimelineAudioLane(
    AudioTrackLayer Layer,
    float[]? WaveformPeaks);

/// <summary>
/// High-FPS interactive multi-track timeline rendered directly via Skia DrawingContext.
/// Supports filmstrip thumbnails, per-track audio waveforms (embedded & external), Mute/Solo headers,
/// independent audio track edge trimming, external clip dragging, right-drag / Shift+drag audio interval muting,
/// draggable video In/Out handles with magnetic snapping, playhead scrubbing, and cursor-anchored zoom.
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

    public static readonly StyledProperty<IReadOnlyList<TimelineAudioLane>?> AudioLanesProperty =
        AvaloniaProperty.Register<TimelineControl, IReadOnlyList<TimelineAudioLane>?>(nameof(AudioLanes));

    public static readonly StyledProperty<Guid?> SelectedAudioTrackIdProperty =
        AvaloniaProperty.Register<TimelineControl, Guid?>(nameof(SelectedAudioTrackId));

    public static readonly StyledProperty<IReadOnlyList<string>?> FilmstripPathsProperty =
        AvaloniaProperty.Register<TimelineControl, IReadOnlyList<string>?>(nameof(FilmstripPaths));

    public static readonly StyledProperty<IReadOnlyList<TimeRange>?> CutRangesProperty =
        AvaloniaProperty.Register<TimelineControl, IReadOnlyList<TimeRange>?>(nameof(CutRanges));

    public static readonly StyledProperty<IReadOnlyList<BlurRegion>?> BlurRegionsProperty =
        AvaloniaProperty.Register<TimelineControl, IReadOnlyList<BlurRegion>?>(nameof(BlurRegions));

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

    public IReadOnlyList<TimelineAudioLane>? AudioLanes
    {
        get => GetValue(AudioLanesProperty);
        set => SetValue(AudioLanesProperty, value);
    }

    public Guid? SelectedAudioTrackId
    {
        get => GetValue(SelectedAudioTrackIdProperty);
        set => SetValue(SelectedAudioTrackIdProperty, value);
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

    public IReadOnlyList<BlurRegion>? BlurRegions
    {
        get => GetValue(BlurRegionsProperty);
        set => SetValue(BlurRegionsProperty, value);
    }

    public double SourceFps
    {
        get => GetValue(SourceFpsProperty);
        set => SetValue(SourceFpsProperty, value);
    }

    // Video & Playhead events
    public event Action<double, bool>? ScrubRequested;
    public event Action<double>? InChanged;
    public event Action<double>? OutChanged;
    public event Action<double>? ZoomChanged;

    // Multi-track Audio events
    public event Action<Guid?>? SelectedTrackChanged;
    public event Action<Guid>? TrackMuteToggled;
    public event Action<Guid>? TrackSoloToggled;
    public event Action<Guid>? TrackRemoveOrResetRequested;
    public event Action<Guid, double>? TrackVolumeDeltaRequested;
    public event Action<Guid, double, double, double, bool>? TrackTimingChanged; // (trackId, newSourceStart, newSourceEnd, newTimelineStart, isFinal)
    public event Action<Guid, double, double>? TrackMuteRangeAdded; // (trackId, startSec, endSec)
    public event Action<Guid, double>? TrackMuteRangeRemovedAt; // (trackId, clickSec)

    private enum DragMode
    {
        None,
        Playhead,
        InHandle,
        OutHandle,
        Pan,
        AudioTrimLeft,
        AudioTrimRight,
        AudioMoveExternal,
        AudioSweepMute
    }

    private DragMode _dragMode = DragMode.None;
    private double _panStartX;
    private double _panStartOffsetSec;
    private double _audioScrollY;

    // Audio drag state
    private Guid _dragTrackId;
    private AudioTrackLayer? _dragInitialLayer;
    private double _dragStartPointerX;
    private double _dragStartSec;
    private double _sweepCurrentSec;
    private bool _rightPressOnAudioLane;

    private readonly List<Bitmap> _filmstripBitmaps = [];

    // Cached brushes and pens
    private static readonly IBrush BgBrush = new SolidColorBrush(Color.Parse("#14171F"));
    private static readonly IBrush RulerBgBrush = new SolidColorBrush(Color.Parse("#1A1E28"));
    private static readonly IBrush HeaderColBgBrush = new SolidColorBrush(Color.Parse("#161A24"));
    private static readonly IBrush TrackHeaderBgBrush = new SolidColorBrush(Color.Parse("#1C2130"));
    private static readonly IBrush TrackHeaderSelectedBgBrush = new SolidColorBrush(Color.Parse("#262D45"));
    private static readonly IBrush TrackBgBrush = new SolidColorBrush(Color.Parse("#1D2230"));
    private static readonly IBrush WaveTrackBgBrush = new SolidColorBrush(Color.Parse("#171B26"));
    private static readonly IBrush WaveTrackSelectedBgBrush = new SolidColorBrush(Color.Parse("#1D2334"));
    private static readonly IBrush ExternalClipBgBrush = new SolidColorBrush(Color.FromArgb(48, 246, 173, 85));
    private static readonly IBrush DimMaskBrush = new SolidColorBrush(Color.FromArgb(160, 10, 12, 18));
    private static readonly IBrush AudioTrimmedOutMaskBrush = new SolidColorBrush(Color.FromArgb(175, 11, 13, 20));
    private static readonly IBrush AudioMutedSegmentBrush = new SolidColorBrush(Color.FromArgb(175, 155, 44, 58));
    private static readonly Pen AudioMutedSegmentPen = new(new SolidColorBrush(Color.Parse("#F56565")), 1.2);
    private static readonly IBrush SweepPreviewBrush = new SolidColorBrush(Color.FromArgb(115, 239, 68, 68));
    private static readonly Pen SweepPreviewPen = new(new SolidColorBrush(Color.Parse("#FCA5A5")), 1.5);
    private static readonly IBrush CutRangeFillBrush = new SolidColorBrush(Color.FromArgb(155, 196, 48, 68));
    private static readonly Pen CutRangeBorderPen = new(new SolidColorBrush(Color.Parse("#FF5E74")), 1.5);
    private static readonly IBrush SelectionFillBrush = new SolidColorBrush(Color.FromArgb(22, 124, 108, 246));
    private static readonly IBrush HandleBrush = new SolidColorBrush(Color.Parse("#7C6CF6"));
    private static readonly IBrush HandleGripBrush = new SolidColorBrush(Color.FromArgb(220, 255, 255, 255));
    private static readonly IBrush PlayheadBrush = new SolidColorBrush(Color.Parse("#FF4D5A"));
    private static readonly IBrush BlurBackingBrush = new SolidColorBrush(Color.FromArgb(200, 16, 18, 28));
    private static readonly IBrush BlurBrush = new SolidColorBrush(Color.Parse("#B599FF"));
    private static readonly IBrush WaveInactiveBrush = new SolidColorBrush(Color.FromArgb(80, 108, 122, 152));
    private static readonly IBrush RulerTextBrush = new SolidColorBrush(Color.Parse("#8E97AD"));
    private static readonly IBrush HeaderTitleBrush = new SolidColorBrush(Color.Parse("#E2E7F5"));
    private static readonly IBrush HeaderSubtleBrush = new SolidColorBrush(Color.Parse("#8C96B0"));
    private static readonly IBrush BadgeBgBrush = new SolidColorBrush(Color.FromArgb(220, 26, 30, 42));
    private static readonly IBrush BadgeTextBrush = new SolidColorBrush(Color.Parse("#E6E9F5"));

    private static readonly IBrush BtnIdleBrush = new SolidColorBrush(Color.Parse("#262D3F"));
    private static readonly IBrush MuteActiveBrush = new SolidColorBrush(Color.Parse("#D64556"));
    private static readonly IBrush SoloActiveBrush = new SolidColorBrush(Color.Parse("#D99B16"));
    private static readonly IBrush BtnActiveTextBrush = new SolidColorBrush(Colors.White);
    private static readonly IBrush ScrollThumbBrush = new SolidColorBrush(Color.FromArgb(140, 120, 132, 165));

    private static readonly IBrush[] TrackAccentBrushes =
    [
        new SolidColorBrush(Color.Parse("#4FD1C5")), // Track 1: Teal / Cyan (Game / System)
        new SolidColorBrush(Color.Parse("#A78BFA")), // Track 2: Violet (Microphone)
        new SolidColorBrush(Color.Parse("#F6AD55")), // Track 3: Amber (Music / SFX)
        new SolidColorBrush(Color.Parse("#68D391")), // Track 4: Emerald
        new SolidColorBrush(Color.Parse("#F687B3")), // Track 5: Pink
        new SolidColorBrush(Color.Parse("#63B3ED"))  // Track 6: Sky
    ];

    private static readonly Pen[] TrackAccentPens =
    [
        new(TrackAccentBrushes[0], 1.5),
        new(TrackAccentBrushes[1], 1.5),
        new(TrackAccentBrushes[2], 1.5),
        new(TrackAccentBrushes[3], 1.5),
        new(TrackAccentBrushes[4], 1.5),
        new(TrackAccentBrushes[5], 1.5)
    ];

    private static readonly Pen SelectedLanePen = new(new SolidColorBrush(Color.Parse("#7C6CF6")), 1.5);
    private static readonly Pen RulerTickPen = new(new SolidColorBrush(Color.Parse("#3A4256")), 1);
    private static readonly Pen RulerMinorPen = new(new SolidColorBrush(Color.Parse("#272D3D")), 1);
    private static readonly Pen SeparatorPen = new(new SolidColorBrush(Color.Parse("#2A3042")), 1);
    private static readonly Pen SelectionBorderPen = new(new SolidColorBrush(Color.Parse("#7C6CF6")), 1.8);
    private static readonly Pen SelectionGuidePen = new(new SolidColorBrush(Color.FromArgb(165, 124, 108, 246)), 1.4);
    private static readonly Pen PlayheadPen = new(PlayheadBrush, 2);

    private static readonly Typeface RulerTypeface = new("Consolas, Cascadia Mono, monospace");
    private static readonly Typeface UiBoldTypeface = new(FontFamily.Default, FontStyle.Normal, FontWeight.SemiBold);
    private static readonly Cursor CursorResize = new(StandardCursorType.SizeWestEast);
    private static readonly Cursor CursorMove = new(StandardCursorType.SizeAll);
    private static readonly Cursor CursorHand = new(StandardCursorType.Hand);
    private static readonly Cursor CursorCross = new(StandardCursorType.Cross);
    private static readonly Cursor CursorDefault = new(StandardCursorType.Arrow);

    private const double LeftOuterPad = 8;
    private const double HeaderWidth = 176;
    private const double HeaderGap = 8;
    private const double RightPadX = 14;
    private const double RulerHeight = 24;
    private const double TrackGap = 4;
    private const double HandleWidth = 12;
    private const double AudioEdgeGripWidth = 5;
    private const double MaxControlHeight = 216;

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
            AudioLanesProperty,
            SelectedAudioTrackIdProperty,
            BlurRegionsProperty,
            CutRangesProperty);

        AffectsMeasure<TimelineControl>(AudioLanesProperty, DurationSecProperty);
    }

    public TimelineControl()
    {
        ClipToBounds = true;
        MinHeight = 132;
    }

    private bool ShowTrackHeaders => DurationSec > 0.01 && AudioLanes is { Count: > 0 };
    private double TrackStartX => ShowTrackHeaders ? LeftOuterPad + HeaderWidth + HeaderGap : 14.0;
    private double TrackWidth => Math.Max(48, Bounds.Width - TrackStartX - RightPadX);
    private double VisibleDurationSec => DurationSec > 0 ? DurationSec / Math.Max(1.0, Zoom) : 1.0;

    private (double VideoH, double AudioLaneH, int LaneCount) ComputeLaneMetrics()
    {
        var count = AudioLanes?.Count ?? 0;
        if (count <= 1)
            return (56, 40, Math.Max(1, count));
        if (count == 2)
            return (48, 35, 2);
        return (44, 32, count);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var (videoH, audioH, laneCount) = ComputeLaneMetrics();
        var actualLanes = (AudioLanes is { Count: > 0 }) ? laneCount : 1;
        var desiredH = RulerHeight + 4 + videoH + actualLanes * (TrackGap + audioH) + 6;
        var clampedH = Math.Clamp(desiredH, 132, MaxControlHeight);
        var w = double.IsInfinity(availableSize.Width) ? 800 : availableSize.Width;
        return new Size(w, clampedH);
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
        else if (change.Property == AudioLanesProperty)
        {
            ClampAudioScroll();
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

    private void ClampAudioScroll()
    {
        var lanes = AudioLanes;
        if (lanes is null || lanes.Count <= 1 || Bounds.Height <= 0)
        {
            _audioScrollY = 0;
            return;
        }

        var (videoH, audioH, _) = ComputeLaneMetrics();
        var audioViewportTop = RulerHeight + 4 + videoH + TrackGap;
        var viewportH = Math.Max(24, Bounds.Height - audioViewportTop - 4);
        var totalAudioH = lanes.Count * audioH + Math.Max(0, lanes.Count - 1) * TrackGap;
        var maxScroll = Math.Max(0, totalAudioH - viewportH);
        _audioScrollY = Math.Clamp(_audioScrollY, 0, maxScroll);
    }

    private double SecToX(double sec)
    {
        if (DurationSec <= 0) return TrackStartX;
        var norm = (sec - ScrollOffsetSec) / VisibleDurationSec;
        return TrackStartX + norm * TrackWidth;
    }

    private double XToSec(double x, bool clampToVideoDuration = true)
    {
        if (DurationSec <= 0) return 0;
        var norm = (x - TrackStartX) / TrackWidth;
        var raw = ScrollOffsetSec + norm * VisibleDurationSec;
        return clampToVideoDuration ? Math.Clamp(raw, 0, DurationSec) : Math.Max(0, raw);
    }

    public override void Render(DrawingContext ctx)
    {
        var w = Bounds.Width;
        var h = Bounds.Height;
        if (w <= 0 || h <= 0) return;

        ClampAudioScroll();

        // Background
        ctx.FillRectangle(BgBrush, new Rect(0, 0, w, h));

        // Ruler background
        ctx.FillRectangle(RulerBgBrush, new Rect(0, 0, w, RulerHeight));
        ctx.DrawLine(SeparatorPen, new Point(0, RulerHeight), new Point(w, RulerHeight));

        var (videoH, audioH, _) = ComputeLaneMetrics();
        var videoTop = RulerHeight + 4;
        var videoBottom = videoTop + videoH;
        var audioViewportTop = videoBottom + TrackGap;

        if (DurationSec <= 0.01)
        {
            var videoEmptyRect = new Rect(14, videoTop, Math.Max(40, w - 28), videoH);
            var waveEmptyRect = new Rect(14, audioViewportTop, Math.Max(40, w - 28), audioH);
            ctx.FillRectangle(TrackBgBrush, videoEmptyRect, 4);
            ctx.FillRectangle(WaveTrackBgBrush, waveEmptyRect, 4);

            var emptyText = new FormattedText(
                "Откройте видеофайл или перетащите его в окно, чтобы начать монтаж",
                CultureInfo.CurrentCulture,
                FlowDirection.LeftToRight,
                Typeface.Default,
                13,
                RulerTextBrush);
            ctx.DrawText(emptyText, new Point((w - emptyText.Width) / 2, videoTop + (videoH + audioH - emptyText.Height) / 2));
            return;
        }

        var trackStartX = TrackStartX;
        var trackEndX = trackStartX + TrackWidth;

        // Left headers column background
        if (ShowTrackHeaders)
        {
            ctx.FillRectangle(HeaderColBgBrush, new Rect(0, RulerHeight + 1, trackStartX - 4, h - RulerHeight - 1));
            ctx.DrawLine(SeparatorPen, new Point(trackStartX - 4, 0), new Point(trackStartX - 4, h));
            DrawRulerHeaderLabel(ctx);
            DrawVideoTrackHeader(ctx, videoTop, videoH);
        }

        // 1. Time Ruler ticks & labels
        using (ctx.PushClip(new Rect(trackStartX - 2, 0, TrackWidth + RightPadX, RulerHeight)))
        {
            DrawTimeRuler(ctx, w);
        }

        // 2. Video Filmstrip row
        var videoRect = new Rect(trackStartX, videoTop, TrackWidth, videoH);
        ctx.FillRectangle(TrackBgBrush, videoRect, 4);
        using (ctx.PushClip(videoRect))
        {
            DrawFilmstrip(ctx, videoTop, videoH);
        }

        if (BlurRegions is { } regions)
        {
            foreach (var r in regions)
            {
                var left = Math.Clamp(SecToX(r.StartSec), trackStartX, trackEndX);
                var right = Math.Clamp(SecToX(r.EndSec), trackStartX, trackEndX);
                if (right > left)
                {
                    var bw = Math.Max(3, right - left);
                    ctx.FillRectangle(BlurBackingBrush, new Rect(left - 1, videoTop + 2, bw + 2, 7), 2);
                    ctx.FillRectangle(BlurBrush, new Rect(left, videoTop + 3, bw, 5), 1.5f);
                }
            }
        }

        // 3. Audio Track Lanes (multi-track or single legacy fallback)
        var lanes = AudioLanes;
        double tracksBottom;

        if (lanes is { Count: > 0 })
        {
            var audioViewportH = Math.Max(20, h - audioViewportTop - 4);
            var totalAudioH = lanes.Count * audioH + Math.Max(0, lanes.Count - 1) * TrackGap;
            tracksBottom = Math.Min(h - 4, audioViewportTop + totalAudioH);

            var anySolo = lanes.Any(l => l.Layer.IsSolo && !l.Layer.IsMuted);

            using (ctx.PushClip(new Rect(0, audioViewportTop, w, audioViewportH + 2)))
            {
                for (var i = 0; i < lanes.Count; i++)
                {
                    var laneY = audioViewportTop + i * (audioH + TrackGap) - _audioScrollY;
                    if (laneY + audioH < audioViewportTop - 2 || laneY > audioViewportTop + audioViewportH + 2)
                        continue;

                    var lane = lanes[i];
                    var isSelected = SelectedAudioTrackId.HasValue && SelectedAudioTrackId.Value == lane.Layer.Id;
                    var isAudible = !lane.Layer.IsMuted && (!anySolo || lane.Layer.IsSolo);
                    var accentIdx = lane.Layer.IsExternal
                        ? (2 + Math.Max(0, i - 2)) % TrackAccentBrushes.Length
                        : i % TrackAccentBrushes.Length;

                    if (ShowTrackHeaders)
                        DrawAudioTrackHeader(ctx, lane.Layer, laneY, audioH, isSelected, isAudible, TrackAccentBrushes[accentIdx]);

                    DrawAudioLaneContent(
                        ctx,
                        lane,
                        laneY,
                        audioH,
                        isSelected,
                        isAudible,
                        TrackAccentBrushes[accentIdx],
                        TrackAccentPens[accentIdx]);
                }
            }

            // Vertical scrollbar indicator if 4+ tracks overflow
            if (totalAudioH > audioViewportH + 2)
            {
                var ratio = audioViewportH / totalAudioH;
                var thumbH = Math.Max(14, audioViewportH * ratio);
                var maxScroll = totalAudioH - audioViewportH;
                var thumbY = audioViewportTop + (_audioScrollY / maxScroll) * (audioViewportH - thumbH);
                ctx.FillRectangle(ScrollThumbBrush, new Rect(w - 5, thumbY, 3, thumbH), 1.5f);
            }
        }
        else
        {
            var waveRect = new Rect(trackStartX, audioViewportTop, TrackWidth, audioH);
            tracksBottom = audioViewportTop + audioH;
            ctx.FillRectangle(WaveTrackBgBrush, waveRect, 4);
            using (ctx.PushClip(waveRect))
            {
                DrawLegacyWaveform(ctx, audioViewportTop, audioH);
            }
        }

        // 4. Video [In..Out] trim regions, interior deleted CutRanges & video selection handles
        var inX = Math.Clamp(SecToX(InSec), trackStartX, trackEndX);
        var outX = Math.Clamp(SecToX(OutSec), trackStartX, trackEndX);
        var allTracksHeight = Math.Max(videoH, tracksBottom - videoTop);

        if (inX > trackStartX)
            ctx.FillRectangle(DimMaskBrush, new Rect(trackStartX, videoTop, inX - trackStartX, allTracksHeight));

        if (outX < trackEndX)
            ctx.FillRectangle(DimMaskBrush, new Rect(outX, videoTop, trackEndX - outX, allTracksHeight));

        if (outX > inX)
        {
            ctx.FillRectangle(SelectionFillBrush, new Rect(inX, videoTop, outX - inX, videoH));
            ctx.DrawLine(SelectionBorderPen, new Point(inX, videoTop + 1), new Point(outX, videoTop + 1));
            ctx.DrawLine(SelectionBorderPen, new Point(inX, videoBottom - 1), new Point(outX, videoBottom - 1));
            // Vertical guide lines through audio tracks
            ctx.DrawLine(SelectionGuidePen, new Point(inX, videoBottom), new Point(inX, tracksBottom));
            ctx.DrawLine(SelectionGuidePen, new Point(outX, videoBottom), new Point(outX, tracksBottom));
        }

        if (CutRanges is { Count: > 0 } cutRanges)
        {
            foreach (var cut in cutRanges)
            {
                var cx1 = Math.Clamp(SecToX(cut.StartSec), trackStartX, trackEndX);
                var cx2 = Math.Clamp(SecToX(cut.EndSec), trackStartX, trackEndX);
                if (cx2 <= cx1 + 1) continue;

                ctx.FillRectangle(CutRangeFillBrush, new Rect(cx1, videoTop, cx2 - cx1, allTracksHeight));
                ctx.DrawLine(CutRangeBorderPen, new Point(cx1, videoTop), new Point(cx1, tracksBottom));
                ctx.DrawLine(CutRangeBorderPen, new Point(cx2, videoTop), new Point(cx2, tracksBottom));
            }
        }

        // Video In & Out handles sit cleanly on the Video track so they never collide with audio track edge grips
        DrawTrimHandle(ctx, SecToX(InSec), videoTop, videoH, isLeft: true);
        DrawTrimHandle(ctx, SecToX(OutSec), videoTop, videoH, isLeft: false);

        // Selection duration badge on video track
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
            var bx = Math.Clamp((inX + outX - badgeText.Width) / 2, trackStartX + 16, trackEndX - badgeText.Width - 16);
            var by = videoTop + 4;
            ctx.FillRectangle(BadgeBgBrush, new Rect(bx - 6, by - 2, badgeText.Width + 12, badgeText.Height + 4), 4);
            ctx.DrawText(badgeText, new Point(bx, by));
        }

        // 5. Playhead spanning Ruler + Video + Audio tracks
        var playX = SecToX(CurrentSec);
        if (playX >= trackStartX - 2 && playX <= trackEndX + 2)
        {
            ctx.DrawLine(PlayheadPen, new Point(playX, 0), new Point(playX, tracksBottom + 3));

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

    private void DrawRulerHeaderLabel(DrawingContext ctx)
    {
        var count = AudioLanes?.Count ?? 0;
        var txt = new FormattedText(
            $"ДОРОЖКИ · {count} АУД.",
            CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight,
            UiBoldTypeface,
            10,
            RulerTextBrush);
        ctx.DrawText(txt, new Point(LeftOuterPad + 4, (RulerHeight - txt.Height) / 2));
    }

    private void DrawVideoTrackHeader(DrawingContext ctx, double top, double height)
    {
        var isVideoFocused = !SelectedAudioTrackId.HasValue;
        var rect = new Rect(LeftOuterPad, top, HeaderWidth, height);
        ctx.FillRectangle(isVideoFocused ? TrackHeaderSelectedBgBrush : TrackHeaderBgBrush, rect, 4);
        if (isVideoFocused)
            ctx.DrawRectangle(null, SelectedLanePen, rect, 4, 4);

        var title = new FormattedText(
            "🎬 Видеодорожка",
            CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight,
            UiBoldTypeface,
            11.5,
            HeaderTitleBrush);
        ctx.DrawText(title, new Point(LeftOuterPad + 8, top + 6));

        var subLabel = CutRanges is { Count: > 0 } cuts
            ? $"Вырезано уч.: {cuts.Count}"
            : "Shift+ЛКМ / ПКМ на звуке — глушить";
        var sub = new FormattedText(
            subLabel,
            CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight,
            Typeface.Default,
            9.5,
            HeaderSubtleBrush);
        ctx.DrawText(sub, new Point(LeftOuterPad + 8, top + height - sub.Height - 5));
    }

    private static (Rect MuteRect, Rect SoloRect, Rect ActionRect, bool ShowAction) GetHeaderButtonRects(
        AudioTrackLayer layer,
        double top,
        double height,
        double durationSec)
    {
        var btnH = Math.Min(18, height - 8);
        var btnY = top + (height - btnH) / 2;
        var rightEdge = LeftOuterPad + HeaderWidth - 5;

        var showAction = layer.IsExternal || layer.HasFilterEdits(durationSec);
        Rect actionRect = default;
        if (showAction)
        {
            actionRect = new Rect(rightEdge - 19, btnY, 19, btnH);
            rightEdge -= 22;
        }

        var soloRect = new Rect(rightEdge - 20, btnY, 20, btnH);
        rightEdge -= 23;
        var muteRect = new Rect(rightEdge - 21, btnY, 21, btnH);

        return (muteRect, soloRect, actionRect, showAction);
    }

    private void DrawAudioTrackHeader(
        DrawingContext ctx,
        AudioTrackLayer layer,
        double top,
        double height,
        bool isSelected,
        bool isAudible,
        IBrush accentBrush)
    {
        var rect = new Rect(LeftOuterPad, top, HeaderWidth, height);
        ctx.FillRectangle(isSelected ? TrackHeaderSelectedBgBrush : TrackHeaderBgBrush, rect, 4);
        if (isSelected)
            ctx.DrawRectangle(null, SelectedLanePen, rect, 4, 4);

        // Left color stripe
        ctx.FillRectangle(isAudible ? accentBrush : WaveInactiveBrush, new Rect(LeftOuterPad, top + 3, 3.5, Math.Max(4, height - 6)), 1.5f);

        var (muteRect, soloRect, actionRect, showAction) = GetHeaderButtonRects(layer, top, height, DurationSec);
        var maxTextW = Math.Max(40, muteRect.X - (LeftOuterPad + 10));

        // Title + compact volume/mute count subtitle
        var volPct = (int)Math.Round(layer.Volume * 100);
        var titleStr = layer.Title;
        var titleFt = new FormattedText(
            titleStr,
            CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight,
            UiBoldTypeface,
            10.8,
            isAudible ? HeaderTitleBrush : HeaderSubtleBrush)
        {
            MaxTextWidth = maxTextW,
            MaxLineCount = 1,
            Trimming = TextTrimming.CharacterEllipsis
        };

        if (height >= 32)
        {
            ctx.DrawText(titleFt, new Point(LeftOuterPad + 8, top + 3));
            var metaParts = new List<string>(2) { $"{volPct}%" };
            if (layer.MutedRanges.Count > 0)
                metaParts.Add($"🔇×{layer.MutedRanges.Count}");
            else if (layer.IsExternal)
                metaParts.Add($"{Timecode.Format(layer.ActiveWindowDurationSec)}");

            var subFt = new FormattedText(
                string.Join(" · ", metaParts),
                CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight,
                RulerTypeface,
                9.5,
                Math.Abs(volPct - 100) > 0 || layer.MutedRanges.Count > 0 ? accentBrush : HeaderSubtleBrush)
            {
                MaxTextWidth = maxTextW,
                MaxLineCount = 1
            };
            ctx.DrawText(subFt, new Point(LeftOuterPad + 8, top + height - subFt.Height - 2.5));
        }
        else
        {
            ctx.DrawText(titleFt, new Point(LeftOuterPad + 8, top + (height - titleFt.Height) / 2));
        }

        // Mute button [M]
        DrawMiniButton(ctx, muteRect, "M", layer.IsMuted ? MuteActiveBrush : BtnIdleBrush, layer.IsMuted ? BtnActiveTextBrush : HeaderSubtleBrush);

        // Solo button [S]
        DrawMiniButton(ctx, soloRect, "S", layer.IsSolo ? SoloActiveBrush : BtnIdleBrush, layer.IsSolo ? BtnActiveTextBrush : HeaderSubtleBrush);

        // Delete external [✕] or Reset edits [↺]
        if (showAction)
        {
            DrawMiniButton(ctx, actionRect, layer.IsExternal ? "✕" : "↺", BtnIdleBrush, HeaderTitleBrush);
        }
    }

    private static void DrawMiniButton(DrawingContext ctx, Rect rect, string text, IBrush bg, IBrush fg)
    {
        ctx.FillRectangle(bg, rect, 3.5f);
        var ft = new FormattedText(
            text,
            CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            UiBoldTypeface,
            10,
            fg);
        ctx.DrawText(ft, new Point(rect.X + (rect.Width - ft.Width) / 2, rect.Y + (rect.Height - ft.Height) / 2));
    }

    private void DrawAudioLaneContent(
        DrawingContext ctx,
        TimelineAudioLane lane,
        double top,
        double height,
        bool isSelected,
        bool isAudible,
        IBrush accentBrush,
        Pen accentPen)
    {
        var trackStartX = TrackStartX;
        var trackEndX = trackStartX + TrackWidth;
        var laneRect = new Rect(trackStartX, top, TrackWidth, height);

        ctx.FillRectangle(isSelected ? WaveTrackSelectedBgBrush : WaveTrackBgBrush, laneRect, 4);
        if (isSelected)
            ctx.DrawRectangle(null, SelectedLanePen, laneRect, 4, 4);

        var layer = lane.Layer;
        var clipStartSec = layer.ActiveWindowStartSec;
        var clipEndSec = layer.ActiveWindowEndSec;
        var clipStartX = Math.Clamp(SecToX(clipStartSec), trackStartX, trackEndX);
        var clipEndX = Math.Clamp(SecToX(clipEndSec), trackStartX, trackEndX);

        using (ctx.PushClip(laneRect))
        {
            // Highlight external clip container block
            if (layer.IsExternal && clipEndX > clipStartX + 1)
            {
                var extRect = new Rect(clipStartX, top + 1, clipEndX - clipStartX, height - 2);
                ctx.FillRectangle(ExternalClipBgBrush, extRect, 3);
                ctx.DrawRectangle(null, accentPen, extRect, 3, 3);
            }

            // Draw waveform bars
            DrawLaneWaveformBars(ctx, lane, top, height, isAudible, accentBrush);

            // Mask trimmed-out start / end of embedded source track
            if (!layer.IsExternal)
            {
                if (clipStartX > trackStartX + 0.5)
                    ctx.FillRectangle(AudioTrimmedOutMaskBrush, new Rect(trackStartX, top, clipStartX - trackStartX, height));
                if (clipEndX < trackEndX - 0.5)
                    ctx.FillRectangle(AudioTrimmedOutMaskBrush, new Rect(clipEndX, top, trackEndX - clipEndX, height));
            }

            // Draw per-track interior muted intervals
            foreach (var mr in layer.MutedRanges)
            {
                var mx1 = Math.Clamp(SecToX(mr.StartSec), trackStartX, trackEndX);
                var mx2 = Math.Clamp(SecToX(mr.EndSec), trackStartX, trackEndX);
                if (mx2 <= mx1 + 1) continue;

                var mRect = new Rect(mx1, top + 2, mx2 - mx1, height - 4);
                ctx.FillRectangle(AudioMutedSegmentBrush, mRect, 2);
                ctx.DrawRectangle(null, AudioMutedSegmentPen, mRect, 2, 2);

                if (mx2 - mx1 >= 22)
                {
                    var icon = new FormattedText(
                        mx2 - mx1 >= 54 ? "🔇 ×" : "🔇",
                        CultureInfo.CurrentCulture,
                        FlowDirection.LeftToRight,
                        Typeface.Default,
                        10,
                        BadgeTextBrush);
                    ctx.DrawText(icon, new Point(mx1 + (mx2 - mx1 - icon.Width) / 2, top + (height - icon.Height) / 2));
                }
            }

            // Live sweep-mute preview while user right-drags or Shift-drags on this lane
            if (_dragMode == DragMode.AudioSweepMute && _dragTrackId == layer.Id)
            {
                var s1 = Math.Min(_dragStartSec, _sweepCurrentSec);
                var s2 = Math.Max(_dragStartSec, _sweepCurrentSec);
                var sx1 = Math.Clamp(SecToX(s1), trackStartX, trackEndX);
                var sx2 = Math.Clamp(SecToX(s2), trackStartX, trackEndX);
                if (sx2 > sx1 + 1)
                {
                    var sRect = new Rect(sx1, top + 1, sx2 - sx1, height - 2);
                    ctx.FillRectangle(SweepPreviewBrush, sRect, 2);
                    ctx.DrawRectangle(null, SweepPreviewPen, sRect, 2, 2);
                }
            }

            // Draw left & right audio clip edge trim grips [ and ]
            var rawLeftX = SecToX(clipStartSec);
            var rawRightX = Math.Min(trackEndX, SecToX(clipEndSec));
            var gripBrush = isAudible ? accentBrush : HeaderSubtleBrush;

            if (rawLeftX >= trackStartX - 2 && rawLeftX <= trackEndX + 2)
                ctx.FillRectangle(gripBrush, new Rect(rawLeftX, top + 2, AudioEdgeGripWidth, height - 4), 2);

            if (rawRightX >= trackStartX + AudioEdgeGripWidth && rawRightX <= trackEndX + 2)
                ctx.FillRectangle(gripBrush, new Rect(rawRightX - AudioEdgeGripWidth, top + 2, AudioEdgeGripWidth, height - 4), 2);
        }
    }

    private void DrawLaneWaveformBars(
        DrawingContext ctx,
        TimelineAudioLane lane,
        double top,
        double height,
        bool isAudible,
        IBrush accentBrush)
    {
        var peaks = lane.WaveformPeaks;
        if (peaks is null || peaks.Length == 0 || DurationSec <= 0.01)
            return;

        var layer = lane.Layer;
        var midY = top + height * 0.5;
        var maxAmp = (height - 6) * 0.5;
        var gainScale = Math.Clamp((float)layer.Volume, 0f, 1.6f);
        var trackStartX = TrackStartX;
        var trackEndX = trackStartX + TrackWidth;

        if (!layer.IsExternal)
        {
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
                if (x < trackStartX - barW || x > trackEndX + barW) continue;

                var scaledPeak = MathF.Min(1f, peak * gainScale);
                var amp = Math.Max(1.2, scaledPeak * maxAmp);
                var inActiveWindow = isAudible
                                     && t >= InSec && t <= OutSec
                                     && t >= layer.SourceStartSec && t <= layer.SourceEndSec
                                     && !IsInsideMutedRange(t, layer.MutedRanges);
                var brush = inActiveWindow ? accentBrush : WaveInactiveBrush;
                ctx.FillRectangle(brush, new Rect(x, midY - amp, barW, amp * 2), 1);
            }
        }
        else
        {
            // Sample external audio peaks accurately at true source time (no artificial stretching on trim)
            var extTotalDur = Math.Max(0.05, layer.ExternalSourceDurationSec);
            var wStart = layer.ActiveWindowStartSec;
            var wEnd = layer.ActiveWindowEndSec;
            if (wEnd <= wStart + 0.01) return;

            var visStart = Math.Max(wStart, ScrollOffsetSec);
            var visEnd = Math.Min(wEnd, ScrollOffsetSec + VisibleDurationSec);
            if (visEnd <= visStart) return;

            var pxStart = Math.Max(trackStartX, SecToX(visStart));
            var pxEnd = Math.Min(trackEndX, SecToX(visEnd));
            const double barPitchPx = 3.0;
            const double barW = 2.1;

            for (var x = pxStart; x < pxEnd; x += barPitchPx)
            {
                var t0 = XToSec(x, clampToVideoDuration: false);
                var t1 = XToSec(x + barPitchPx, clampToVideoDuration: false);
                var ext0 = layer.SourceStartSec + Math.Max(0, t0 - wStart);
                var ext1 = layer.SourceStartSec + Math.Max(0, t1 - wStart);

                var b0 = Math.Clamp((int)Math.Floor((ext0 / extTotalDur) * peaks.Length), 0, peaks.Length - 1);
                var b1 = Math.Clamp((int)Math.Ceiling((ext1 / extTotalDur) * peaks.Length), b0, peaks.Length - 1);

                float peak = 0;
                for (var b = b0; b <= b1; b++)
                    if (peaks[b] > peak) peak = peaks[b];

                var scaledPeak = MathF.Min(1f, peak * gainScale);
                var amp = Math.Max(1.2, scaledPeak * maxAmp);
                var inActiveWindow = isAudible
                                     && t0 >= InSec && t0 <= OutSec
                                     && !IsInsideMutedRange(t0, layer.MutedRanges);
                var brush = inActiveWindow ? accentBrush : WaveInactiveBrush;
                ctx.FillRectangle(brush, new Rect(x, midY - amp, Math.Min(barW, pxEnd - x), amp * 2), 1);
            }
        }
    }

    private static bool IsInsideMutedRange(double sec, IReadOnlyList<TimeRange> mutes)
    {
        for (var i = 0; i < mutes.Count; i++)
        {
            if (sec >= mutes[i].StartSec && sec < mutes[i].EndSec)
                return true;
        }
        return false;
    }

    private void DrawTimeRuler(DrawingContext ctx, double width)
    {
        var trackStartX = TrackStartX;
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
            if (x < trackStartX - 1 || x > width - RightPadX + 1) continue;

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

        var trackStartX = TrackStartX;
        var trackEndX = trackStartX + TrackWidth;
        var totalPx = TrackWidth * Zoom;
        var slotW = totalPx / _filmstripBitmaps.Count;

        for (var i = 0; i < _filmstripBitmaps.Count; i++)
        {
            var slotStartSec = (DurationSec * i) / _filmstripBitmaps.Count;
            var x = SecToX(slotStartSec);
            if (x + slotW < trackStartX || x > trackEndX) continue;

            var dest = new Rect(x, top, Math.Max(1, slotW + 0.5), height);
            ctx.DrawImage(_filmstripBitmaps[i], dest);
        }
    }

    private void DrawLegacyWaveform(DrawingContext ctx, double top, double height)
    {
        var peaks = WaveformPeaks;
        if (peaks is null || peaks.Length == 0) return;

        var trackStartX = TrackStartX;
        var trackEndX = trackStartX + TrackWidth;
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
            if (x < trackStartX - barW || x > trackEndX + barW) continue;

            var amp = Math.Max(1.5, peak * maxAmp);
            var brush = (t >= InSec && t <= OutSec) ? TrackAccentBrushes[0] : WaveInactiveBrush;
            ctx.FillRectangle(brush, new Rect(x, midY - amp, barW, amp * 2), 1);
        }
    }

    private static void DrawTrimHandle(DrawingContext ctx, double x, double top, double height, bool isLeft)
    {
        var rx = isLeft ? x - HandleWidth : x;
        var rect = new Rect(rx, top, HandleWidth, height);
        ctx.FillRectangle(HandleBrush, rect, 4);

        var cx = rx + HandleWidth * 0.5;
        var cy = top + height * 0.5;
        ctx.FillRectangle(HandleGripBrush, new Rect(cx - 1, cy - 10, 2, 20), 1);
    }

    private bool TryHitAudioLane(double y, out int laneIndex, out double laneTop, out double laneHeight)
    {
        laneIndex = -1;
        laneTop = 0;
        laneHeight = 0;

        var lanes = AudioLanes;
        if (lanes is null || lanes.Count == 0)
            return false;

        var (videoH, audioH, _) = ComputeLaneMetrics();
        var audioViewportTop = RulerHeight + 4 + videoH + TrackGap;
        if (y < audioViewportTop || y > Bounds.Height - 2)
            return false;

        for (var i = 0; i < lanes.Count; i++)
        {
            var top = audioViewportTop + i * (audioH + TrackGap) - _audioScrollY;
            if (y >= top && y <= top + audioH)
            {
                laneIndex = i;
                laneTop = top;
                laneHeight = audioH;
                return true;
            }
        }

        return false;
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

        var (videoH, _, _) = ComputeLaneMetrics();
        var videoTop = RulerHeight + 4;
        var videoBottom = videoTop + videoH;

        // 1. Left Track Headers column click
        if (ShowTrackHeaders && pt.X < TrackStartX - 2)
        {
            if (props.IsLeftButtonPressed)
            {
                if (pt.Y >= videoTop && pt.Y <= videoBottom)
                {
                    SelectedAudioTrackId = null;
                    SelectedTrackChanged?.Invoke(null);
                    e.Handled = true;
                    return;
                }

                if (TryHitAudioLane(pt.Y, out var hIdx, out var hTop, out var hHeight) && AudioLanes is { } hLanes)
                {
                    var layer = hLanes[hIdx].Layer;
                    var (muteRect, soloRect, actionRect, showAction) = GetHeaderButtonRects(layer, hTop, hHeight, DurationSec);

                    if (muteRect.Contains(pt))
                    {
                        TrackMuteToggled?.Invoke(layer.Id);
                    }
                    else if (soloRect.Contains(pt))
                    {
                        TrackSoloToggled?.Invoke(layer.Id);
                    }
                    else if (showAction && actionRect.Contains(pt))
                    {
                        TrackRemoveOrResetRequested?.Invoke(layer.Id);
                    }
                    else
                    {
                        SelectedAudioTrackId = layer.Id;
                        SelectedTrackChanged?.Invoke(layer.Id);
                    }
                    e.Handled = true;
                    return;
                }
            }
            return;
        }

        // 2. Audio Lane waveform interactions
        if (TryHitAudioLane(pt.Y, out var laneIdx, out _, out _) && AudioLanes is { } lanes)
        {
            var layer = lanes[laneIdx].Layer;
            if (SelectedAudioTrackId != layer.Id)
            {
                SelectedAudioTrackId = layer.Id;
                SelectedTrackChanged?.Invoke(layer.Id);
            }

            var clickSec = XToSec(pt.X);

            // Alt + Left-click on a muted interval removes it immediately
            if (props.IsLeftButtonPressed && e.KeyModifiers.HasFlag(KeyModifiers.Alt))
            {
                if (IsInsideMutedRange(clickSec, layer.MutedRanges))
                {
                    TrackMuteRangeRemovedAt?.Invoke(layer.Id, clickSec);
                    e.Handled = true;
                    return;
                }
            }

            // Right-drag OR Shift + Left-drag sweeps a muted audio range on this specific track
            if (props.IsRightButtonPressed || (props.IsLeftButtonPressed && e.KeyModifiers.HasFlag(KeyModifiers.Shift)))
            {
                _dragMode = DragMode.AudioSweepMute;
                _dragTrackId = layer.Id;
                _dragInitialLayer = layer;
                _dragStartPointerX = pt.X;
                _dragStartSec = clickSec;
                _sweepCurrentSec = clickSec;
                _rightPressOnAudioLane = props.IsRightButtonPressed;
                e.Pointer.Capture(this);
                InvalidateVisual();
                e.Handled = true;
                return;
            }

            if (props.IsLeftButtonPressed)
            {
                var leftEdgeX = SecToX(layer.ActiveWindowStartSec);
                var rightEdgeX = Math.Min(TrackStartX + TrackWidth, SecToX(layer.ActiveWindowEndSec));
                var edgeHitRadius = layer.IsExternal
                    ? Math.Min(8.0, Math.Max(2.5, (rightEdgeX - leftEdgeX) * 0.22))
                    : 8.0;

                if (Math.Abs(pt.X - (leftEdgeX + AudioEdgeGripWidth * 0.5)) <= edgeHitRadius)
                {
                    _dragMode = DragMode.AudioTrimLeft;
                    _dragTrackId = layer.Id;
                    _dragInitialLayer = layer;
                    _dragStartPointerX = pt.X;
                    _dragStartSec = clickSec;
                    e.Pointer.Capture(this);
                    e.Handled = true;
                    return;
                }

                if (Math.Abs(pt.X - (rightEdgeX - AudioEdgeGripWidth * 0.5)) <= edgeHitRadius)
                {
                    _dragMode = DragMode.AudioTrimRight;
                    _dragTrackId = layer.Id;
                    _dragInitialLayer = layer;
                    _dragStartPointerX = pt.X;
                    _dragStartSec = clickSec;
                    e.Pointer.Capture(this);
                    e.Handled = true;
                    return;
                }

                // External audio clip body drag slides placement along timeline
                if (layer.IsExternal && pt.X >= leftEdgeX && pt.X <= rightEdgeX)
                {
                    _dragMode = DragMode.AudioMoveExternal;
                    _dragTrackId = layer.Id;
                    _dragInitialLayer = layer;
                    _dragStartPointerX = pt.X;
                    _dragStartSec = XToSec(pt.X, clampToVideoDuration: false);
                    e.Pointer.Capture(this);
                    e.Handled = true;
                    return;
                }
            }
        }

        if (!props.IsLeftButtonPressed) return;

        // 3. Video In/Out handles & Playhead scrub
        var inX = SecToX(InSec);
        var outX = SecToX(OutSec);
        var onVideoRow = pt.Y >= RulerHeight && pt.Y <= videoBottom + 2;

        if (onVideoRow && Math.Abs(pt.X - (inX - HandleWidth * 0.5)) <= 12)
        {
            _dragMode = DragMode.InHandle;
        }
        else if (onVideoRow && Math.Abs(pt.X - (outX + HandleWidth * 0.5)) <= 12)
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
            UpdateHoverCursor(pt, e.KeyModifiers);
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

    private void UpdateHoverCursor(Point pt, KeyModifiers mods)
    {
        if (ShowTrackHeaders && pt.X < TrackStartX - 2)
        {
            Cursor = CursorHand;
            return;
        }

        var (videoH, _, _) = ComputeLaneMetrics();
        var videoBottom = RulerHeight + 4 + videoH;
        var inX = SecToX(InSec);
        var outX = SecToX(OutSec);

        if (pt.Y >= RulerHeight && pt.Y <= videoBottom + 2 &&
            (Math.Abs(pt.X - (inX - HandleWidth * 0.5)) <= 12 || Math.Abs(pt.X - (outX + HandleWidth * 0.5)) <= 12))
        {
            Cursor = CursorResize;
            return;
        }

        if (TryHitAudioLane(pt.Y, out var laneIdx, out _, out _) && AudioLanes is { } lanes)
        {
            if (mods.HasFlag(KeyModifiers.Shift))
            {
                Cursor = CursorCross;
                return;
            }

            var layer = lanes[laneIdx].Layer;
            var lx = SecToX(layer.ActiveWindowStartSec);
            var rx = Math.Min(TrackStartX + TrackWidth, SecToX(layer.ActiveWindowEndSec));
            var edgeHitRadius = layer.IsExternal
                ? Math.Min(8.0, Math.Max(2.5, (rx - lx) * 0.22))
                : 8.0;
            if (Math.Abs(pt.X - (lx + AudioEdgeGripWidth * 0.5)) <= edgeHitRadius || Math.Abs(pt.X - (rx - AudioEdgeGripWidth * 0.5)) <= edgeHitRadius)
            {
                Cursor = CursorResize;
                return;
            }

            if (layer.IsExternal && pt.X >= lx && pt.X <= rx)
            {
                Cursor = CursorMove;
                return;
            }
        }

        Cursor = CursorHand;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_dragMode == DragMode.None) return;

        var pt = e.GetPosition(this);

        if (_dragMode == DragMode.AudioSweepMute)
        {
            var endSec = XToSec(pt.X);
            var s1 = Math.Min(_dragStartSec, endSec);
            var s2 = Math.Max(_dragStartSec, endSec);
            var movedPx = Math.Abs(pt.X - _dragStartPointerX);

            if (movedPx < 5 && _rightPressOnAudioLane && _dragInitialLayer is not null && IsInsideMutedRange(endSec, _dragInitialLayer.MutedRanges))
            {
                // Quick right-click on an existing muted block restores it
                TrackMuteRangeRemovedAt?.Invoke(_dragTrackId, endSec);
            }
            else if (s2 - s1 >= 0.04)
            {
                TrackMuteRangeAdded?.Invoke(_dragTrackId, s1, s2);
            }

            _dragMode = DragMode.None;
            _dragInitialLayer = null;
            _rightPressOnAudioLane = false;
            e.Pointer.Capture(null);
            InvalidateVisual();
            e.Handled = true;
            return;
        }

        if (_dragMode != DragMode.Pan)
            ApplyDrag(pt.X, isFinal: true);

        _dragMode = DragMode.None;
        _dragInitialLayer = null;
        e.Pointer.Capture(null);
        e.Handled = true;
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

        // Wheel over left track headers: Ctrl/Alt or direct scroll if overflow, or adjust volume on Ctrl+Wheel
        if (ShowTrackHeaders && pt.X < TrackStartX - 2)
        {
            if (mods.HasFlag(KeyModifiers.Control) && TryHitAudioLane(pt.Y, out var vIdx, out _, out _) && AudioLanes is { } vLanes)
            {
                var step = e.Delta.Y > 0 ? 0.05 : -0.05;
                TrackVolumeDeltaRequested?.Invoke(vLanes[vIdx].Layer.Id, step);
                e.Handled = true;
                return;
            }

            if (AudioLanes is { Count: > 2 } lanes)
            {
                var (videoH, audioH, _) = ComputeLaneMetrics();
                var audioViewportTop = RulerHeight + 4 + videoH + TrackGap;
                var viewportH = Math.Max(24, Bounds.Height - audioViewportTop - 4);
                var totalAudioH = lanes.Count * audioH + Math.Max(0, lanes.Count - 1) * TrackGap;
                if (totalAudioH > viewportH + 1)
                {
                    _audioScrollY = Math.Clamp(_audioScrollY - e.Delta.Y * 24, 0, totalAudioH - viewportH);
                    InvalidateVisual();
                    e.Handled = true;
                    return;
                }
            }

            if (TryHitAudioLane(pt.Y, out var hIdx, out _, out _) && AudioLanes is { } hLanes)
            {
                var step = e.Delta.Y > 0 ? 0.05 : -0.05;
                TrackVolumeDeltaRequested?.Invoke(hLanes[hIdx].Layer.Id, step);
                e.Handled = true;
                return;
            }
        }

        if (mods.HasFlag(KeyModifiers.Shift) || (!mods.HasFlag(KeyModifiers.Control) && pt.Y > RulerHeight && Zoom > 1.01))
        {
            var delta = -e.Delta.Y * VisibleDurationSec * 0.12;
            ScrollOffsetSec = Math.Clamp(ScrollOffsetSec + delta, 0, Math.Max(0, DurationSec - VisibleDurationSec));
            e.Handled = true;
            return;
        }

        // Zoom anchored at mouse cursor
        var clampedX = Math.Clamp(pt.X, TrackStartX, TrackStartX + TrackWidth);
        var anchorSec = XToSec(clampedX);
        var factor = e.Delta.Y > 0 ? 1.25 : 0.8;
        var newZoom = Math.Clamp(Zoom * factor, 1.0, 20.0);
        Zoom = newZoom;

        var newVisible = DurationSec / newZoom;
        var norm = Math.Clamp((clampedX - TrackStartX) / TrackWidth, 0, 1);
        ScrollOffsetSec = Math.Clamp(anchorSec - norm * newVisible, 0, Math.Max(0, DurationSec - newVisible));

        ZoomChanged?.Invoke(newZoom);
        e.Handled = true;
    }

    private double SnapTime(double sec, double thresholdSec)
    {
        if (Math.Abs(sec - CurrentSec) <= thresholdSec) return CurrentSec;
        if (Math.Abs(sec - InSec) <= thresholdSec) return InSec;
        if (Math.Abs(sec - OutSec) <= thresholdSec) return OutSec;
        if (Math.Abs(sec) <= thresholdSec) return 0;
        if (Math.Abs(sec - DurationSec) <= thresholdSec) return DurationSec;
        return sec;
    }

    private void ApplyDrag(double x, bool isFinal)
    {
        var snapThresholdSec = (8.0 / TrackWidth) * VisibleDurationSec;

        switch (_dragMode)
        {
            case DragMode.Playhead:
            {
                var sec = XToSec(x);
                if (Math.Abs(sec - InSec) <= snapThresholdSec) sec = InSec;
                else if (Math.Abs(sec - OutSec) <= snapThresholdSec) sec = OutSec;

                CurrentSec = sec;
                ScrubRequested?.Invoke(sec, isFinal);
                break;
            }

            case DragMode.InHandle:
            {
                var sec = XToSec(x);
                if (Math.Abs(sec - CurrentSec) <= snapThresholdSec) sec = CurrentSec;
                sec = Math.Clamp(sec, 0, Math.Max(0, OutSec - TimelineRangeMath.MinSegmentSec));
                InSec = sec;
                InChanged?.Invoke(sec);
                ScrubRequested?.Invoke(sec, isFinal);
                break;
            }

            case DragMode.OutHandle:
            {
                var sec = XToSec(x);
                if (Math.Abs(sec - CurrentSec) <= snapThresholdSec) sec = CurrentSec;
                sec = Math.Clamp(sec, Math.Min(DurationSec, InSec + TimelineRangeMath.MinSegmentSec), DurationSec);
                OutSec = sec;
                OutChanged?.Invoke(sec);
                var frameStep = 1.0 / Math.Clamp(SourceFps > 1 ? SourceFps : 30.0, 1.0, 240.0);
                var previewOutFrame = Math.Max(InSec, sec - frameStep);
                ScrubRequested?.Invoke(previewOutFrame, isFinal);
                break;
            }

            case DragMode.AudioSweepMute:
            {
                _sweepCurrentSec = SnapTime(XToSec(x), snapThresholdSec * 0.7);
                InvalidateVisual();
                break;
            }

            case DragMode.AudioTrimLeft when _dragInitialLayer is { } initLeft:
            {
                var sec = SnapTime(XToSec(x), snapThresholdSec);
                if (!initLeft.IsExternal)
                {
                    var newStart = Math.Clamp(sec, 0, Math.Max(0, initLeft.SourceEndSec - TimelineRangeMath.MinSegmentSec));
                    TrackTimingChanged?.Invoke(initLeft.Id, newStart, initLeft.SourceEndSec, 0, isFinal);
                }
                else
                {
                    // Keep right end fixed on main timeline while slip-trimming left start
                    var fixedEndOnTl = initLeft.ActiveWindowEndSec;
                    var minTlStart = Math.Max(0, initLeft.TimelineStartSec - initLeft.SourceStartSec);
                    var maxTlStart = Math.Max(minTlStart, fixedEndOnTl - TimelineRangeMath.MinSegmentSec);
                    var newTlStart = Math.Clamp(sec, minTlStart, maxTlStart);
                    var delta = newTlStart - initLeft.TimelineStartSec;
                    var newSrcStart = Math.Clamp(initLeft.SourceStartSec + delta, 0, initLeft.SourceEndSec - TimelineRangeMath.MinSegmentSec);
                    TrackTimingChanged?.Invoke(initLeft.Id, newSrcStart, initLeft.SourceEndSec, newTlStart, isFinal);
                }
                break;
            }

            case DragMode.AudioTrimRight when _dragInitialLayer is { } initRight:
            {
                var sec = SnapTime(XToSec(x, clampToVideoDuration: true), snapThresholdSec);
                if (!initRight.IsExternal)
                {
                    var newEnd = Math.Clamp(sec, Math.Min(DurationSec, initRight.SourceStartSec + TimelineRangeMath.MinSegmentSec), DurationSec);
                    TrackTimingChanged?.Invoke(initRight.Id, initRight.SourceStartSec, newEnd, 0, isFinal);
                }
                else
                {
                    var desiredActiveDur = sec - initRight.TimelineStartSec;
                    var maxDur = Math.Min(
                        initRight.ExternalSourceDurationSec - initRight.SourceStartSec,
                        Math.Max(TimelineRangeMath.MinSegmentSec, DurationSec - initRight.TimelineStartSec));
                    var clampedDur = Math.Clamp(desiredActiveDur, TimelineRangeMath.MinSegmentSec, Math.Max(TimelineRangeMath.MinSegmentSec, maxDur));
                    var newSrcEnd = initRight.SourceStartSec + clampedDur;
                    TrackTimingChanged?.Invoke(initRight.Id, initRight.SourceStartSec, newSrcEnd, initRight.TimelineStartSec, isFinal);
                }
                break;
            }

            case DragMode.AudioMoveExternal when _dragInitialLayer is { IsExternal: true } initMove:
            {
                var curSec = XToSec(x, clampToVideoDuration: false);
                var delta = curSec - _dragStartSec;
                var activeDur = initMove.ActiveWindowDurationSec;
                var candidateStart = Math.Clamp(initMove.TimelineStartSec + delta, 0, Math.Max(0, DurationSec - TimelineRangeMath.MinSegmentSec));

                // Snap either start edge or end edge to timeline landmarks
                var snappedStart = SnapTime(candidateStart, snapThresholdSec);
                if (Math.Abs(snappedStart - candidateStart) > 1e-6)
                {
                    candidateStart = snappedStart;
                }
                else
                {
                    var candidateEnd = candidateStart + activeDur;
                    var snappedEnd = SnapTime(candidateEnd, snapThresholdSec);
                    if (Math.Abs(snappedEnd - candidateEnd) > 1e-6)
                        candidateStart = Math.Max(0, snappedEnd - activeDur);
                }

                TrackTimingChanged?.Invoke(initMove.Id, initMove.SourceStartSec, initMove.SourceEndSec, candidateStart, isFinal);
                break;
            }
        }
    }
}
