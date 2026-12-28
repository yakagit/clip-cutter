using System.Globalization;
using System.Runtime.InteropServices;
using ClipCutter.Core.Models;
using ClipCutter.Core.Services;

namespace ClipCutter.Media;

public sealed record MpvRendererProfile(string Vo, string GpuApi, string HwDec, string DisplayLabel);

public sealed unsafe class MpvPlayerController : IDisposable
{
    private const ulong PropTimePos = 1;
    private const ulong PropDuration = 2;
    private const ulong PropPause = 3;
    private const ulong PropVolume = 4;
    private const ulong PropMute = 5;
    private const ulong PropEofReached = 6;

    /// <summary>
    /// Cascading renderer fallback chain ensuring playback works across modern GPUs,
    /// older D3D11 drivers, OpenGL-only adapters, and VMs without GPU acceleration.
    /// </summary>
    public static readonly IReadOnlyList<MpvRendererProfile> RendererCascade =
    [
        new("gpu-next", "d3d11", "d3d11va", "gpu-next / D3D11 (HW)"),
        new("gpu", "d3d11", "d3d11va", "gpu / D3D11 (HW)"),
        new("gpu", "opengl", "auto-safe", "gpu / OpenGL (Safe)"),
        new("gpu", "opengl", "no", "gpu / OpenGL (CPU decode)")
    ];

    private readonly Lock _lock = new();
    private nint _mpv;
    private nint _attachedHwnd;
    private Thread? _eventThread;
    private volatile bool _disposed;
    private volatile bool _running;

    private int _currentProfileIndex;
    private string? _pendingFilePath;
    private string? _lastLoadedFilePath;
    private bool _lastAutoPlay;
    private long _lastTimeNotifyTicks;
    private long _lastSeekTicks;

    public double TimePos { get; private set; }
    public double Duration { get; private set; }
    public bool IsPaused { get; private set; } = true;
    public double Volume { get; private set; } = 85;
    public bool IsMuted { get; private set; }
    public double Speed { get; private set; } = 1.0;
    public bool IsInitialized => _mpv != nint.Zero;
    public string ActiveRendererLabel { get; private set; } = RendererCascade[0].DisplayLabel;
    public string? LastError { get; private set; }

    public bool LoopRangeEnabled { get; set; }
    public double LoopStartSec { get; set; }
    public double LoopEndSec { get; set; }

    public event Action<double>? TimePosChanged;
    public event Action<double>? DurationChanged;
    public event Action<bool>? PauseChanged;
    public event Action<double>? VolumeChanged;
    public event Action<bool>? MuteChanged;
    public event Action? FileLoaded;
    public event Action<string>? RendererChanged;
    public event Action<string>? ErrorOccurred;

    public void AttachToHandle(nint hwnd)
    {
        if (hwnd == nint.Zero) return;

        string? fileToLoad;
        lock (_lock)
        {
            if (_disposed || _mpv != nint.Zero) return;
            _attachedHwnd = hwnd;

            if (!TryInitializeWithCascadeUnsafe(hwnd, startIndex: 0, out var initError))
            {
                LastError = initError;
                AppLogger.Error("MpvPlayer", $"All mpv renderer profiles failed: {initError}");
                ErrorOccurred?.Invoke(initError);
                return;
            }

            fileToLoad = _pendingFilePath;
            _pendingFilePath = null;
        }

        if (!string.IsNullOrWhiteSpace(fileToLoad))
            LoadFile(fileToLoad);
    }

    private bool TryInitializeWithCascadeUnsafe(nint hwnd, int startIndex, out string errorMessage)
    {
        errorMessage = "Неизвестная ошибка инициализации libmpv.";

        for (var i = startIndex; i < RendererCascade.Count; i++)
        {
            var profile = RendererCascade[i];
            try
            {
                var ctx = LibMpvNative.Create();
                if (ctx == nint.Zero)
                {
                    errorMessage = "mpv_create вернул null (проверьте наличие libmpv-2.dll в Настройках).";
                    return false;
                }

                ConfigureOptions(ctx, hwnd, profile);

                var initErr = LibMpvNative.Initialize(ctx);
                if (initErr < 0)
                {
                    var text = LibMpvNative.GetErrorText(initErr);
                    LibMpvNative.TerminateDestroy(ctx);
                    AppLogger.Warn("MpvPlayer", $"Renderer profile '{profile.DisplayLabel}' failed mpv_initialize: {text}");
                    errorMessage = $"mpv_initialize ({profile.DisplayLabel}): {text}";
                    continue;
                }

                _mpv = ctx;
                _currentProfileIndex = i;
                _running = true;
                ActiveRendererLabel = profile.DisplayLabel;
                LastError = null;

                LibMpvNative.ObserveProperty(ctx, PropTimePos, "time-pos", MpvFormat.Double);
                LibMpvNative.ObserveProperty(ctx, PropDuration, "duration", MpvFormat.Double);
                LibMpvNative.ObserveProperty(ctx, PropPause, "pause", MpvFormat.Flag);
                LibMpvNative.ObserveProperty(ctx, PropVolume, "volume", MpvFormat.Double);
                LibMpvNative.ObserveProperty(ctx, PropMute, "mute", MpvFormat.Flag);
                LibMpvNative.ObserveProperty(ctx, PropEofReached, "eof-reached", MpvFormat.Flag);

                _eventThread = new Thread(EventLoop)
                {
                    Name = "ClipCutter.MpvEventLoop",
                    IsBackground = true
                };
                _eventThread.Start();

                AppLogger.Info("MpvPlayer", $"Initialized libmpv with renderer profile '{profile.DisplayLabel}'.");
                RendererChanged?.Invoke(profile.DisplayLabel);
                return true;
            }
            catch (DllNotFoundException dllEx)
            {
                errorMessage = $"Библиотека libmpv-2.dll не найдена: {dllEx.Message}";
                AppLogger.Error("MpvPlayer", errorMessage, dllEx);
                return false;
            }
            catch (Exception ex)
            {
                AppLogger.Warn("MpvPlayer", $"Renderer profile '{profile.DisplayLabel}' threw exception.", ex);
                errorMessage = ex.Message;
            }
        }

        return false;
    }

    private void ConfigureOptions(nint ctx, nint hwnd, MpvRendererProfile profile)
    {
        LibMpvNative.SetOptionString(ctx, "wid", hwnd.ToInt64().ToString(CultureInfo.InvariantCulture));
        LibMpvNative.SetOptionString(ctx, "vo", profile.Vo);
        LibMpvNative.SetOptionString(ctx, "gpu-api", profile.GpuApi);
        LibMpvNative.SetOptionString(ctx, "hwdec", profile.HwDec);
        LibMpvNative.SetOptionString(ctx, "keep-open", "yes");
        LibMpvNative.SetOptionString(ctx, "hr-seek", "yes");
        LibMpvNative.SetOptionString(ctx, "hr-seek-framedrop", "yes");
        LibMpvNative.SetOptionString(ctx, "idle", "yes");
        LibMpvNative.SetOptionString(ctx, "osc", "no");
        LibMpvNative.SetOptionString(ctx, "osd-level", "0");
        LibMpvNative.SetOptionString(ctx, "input-default-bindings", "no");
        LibMpvNative.SetOptionString(ctx, "input-vo-keyboard", "no");
        LibMpvNative.SetOptionString(ctx, "cursor-autohide", "no");
        LibMpvNative.SetOptionString(ctx, "audio-display", "no");
        LibMpvNative.SetOptionString(ctx, "demuxer-max-bytes", "64MiB");
        LibMpvNative.SetOptionString(ctx, "demuxer-max-back-bytes", "16MiB");
        LibMpvNative.SetOptionString(ctx, "volume", Volume.ToString("0", CultureInfo.InvariantCulture));
        LibMpvNative.SetOptionString(ctx, "pause", "no");
    }

    public void LoadFile(string filePath, bool autoPlay = false)
    {
        lock (_lock)
        {
            _lastLoadedFilePath = filePath;
            _lastAutoPlay = autoPlay;

            if (_mpv == nint.Zero)
            {
                _pendingFilePath = filePath;
                return;
            }

            // Reset any previous multi-track filter graph before loading a new file
            LibMpvNative.SetPropertyString(_mpv, "lavfi-complex", "");
            LibMpvNative.SetPropertyString(_mpv, "aid", "auto");
            SetFlagUnsafe("pause", !autoPlay);
            LibMpvNative.CommandStrings(_mpv, async: true, "loadfile", filePath, "replace");
        }
    }

    public void Play()
    {
        lock (_lock)
        {
            if (_mpv == nint.Zero) return;
            if (LoopRangeEnabled && LoopEndSec > LoopStartSec && (TimePos < LoopStartSec || TimePos >= LoopEndSec - 0.05))
            {
                SeekUnsafe(LoopStartSec, exact: true);
            }
            SetFlagUnsafe("pause", false);
        }
    }

    public void Pause()
    {
        lock (_lock)
        {
            if (_mpv == nint.Zero) return;
            SetFlagUnsafe("pause", true);
        }
    }

    public void TogglePause()
    {
        if (IsPaused) Play();
        else Pause();
    }

    public void Seek(double seconds, bool exact = true, bool throttleForScrub = false)
    {
        if (throttleForScrub)
        {
            var now = Environment.TickCount64;
            if (now - Volatile.Read(ref _lastSeekTicks) < 25)
                return;
            Volatile.Write(ref _lastSeekTicks, now);
        }

        lock (_lock)
        {
            if (_mpv == nint.Zero) return;
            SeekUnsafe(seconds, exact);
        }
    }

    public void SeekRelative(double deltaSeconds)
    {
        var target = Math.Clamp(TimePos + deltaSeconds, 0, Math.Max(0, Duration));
        Seek(target, exact: true);
    }

    public void StepForward()
    {
        lock (_lock)
        {
            if (_mpv == nint.Zero) return;
            LibMpvNative.CommandStrings(_mpv, async: true, "frame-step");
        }
    }

    public void StepBackward()
    {
        lock (_lock)
        {
            if (_mpv == nint.Zero) return;
            LibMpvNative.CommandStrings(_mpv, async: true, "frame-back-step");
        }
    }

    public void SetVolume(double volume0To100)
    {
        var clamped = Math.Clamp(volume0To100, 0, 100);
        Volume = clamped;
        lock (_lock)
        {
            if (_mpv == nint.Zero) return;
            LibMpvNative.SetProperty(_mpv, "volume", MpvFormat.Double, &clamped);
        }
    }

    public void SetMuted(bool muted)
    {
        IsMuted = muted;
        lock (_lock)
        {
            if (_mpv == nint.Zero) return;
            SetFlagUnsafe("mute", muted);
        }
    }

    public void SetSpeed(double speed)
    {
        var clamped = Math.Clamp(speed, 0.25, 4.0);
        Speed = clamped;
        lock (_lock)
        {
            if (_mpv == nint.Zero) return;
            LibMpvNative.SetProperty(_mpv, "speed", MpvFormat.Double, &clamped);
        }
    }

    /// <summary>
    /// Configures live preview audio routing (supports multi-track audio mixing via lavfi-complex).
    /// </summary>
    public void ConfigureAudioPreview(int totalTracks, AudioExportMode mode, IReadOnlyList<int> selectedIndices)
    {
        lock (_lock)
        {
            if (_mpv == nint.Zero) return;

            if (totalTracks <= 0 || mode == AudioExportMode.Mute)
            {
                LibMpvNative.SetPropertyString(_mpv, "lavfi-complex", "");
                LibMpvNative.SetPropertyString(_mpv, "aid", "no");
                return;
            }

            IReadOnlyList<int> active = mode == AudioExportMode.SelectedTracks
                ? selectedIndices.Where(i => i >= 0 && i < totalTracks).Distinct().OrderBy(i => i).ToList()
                : Enumerable.Range(0, totalTracks).ToList();

            if (active.Count == 0)
            {
                LibMpvNative.SetPropertyString(_mpv, "lavfi-complex", "");
                LibMpvNative.SetPropertyString(_mpv, "aid", "no");
            }
            else if (active.Count == 1)
            {
                LibMpvNative.SetPropertyString(_mpv, "lavfi-complex", "");
                LibMpvNative.SetPropertyString(_mpv, "aid", (active[0] + 1).ToString(CultureInfo.InvariantCulture));
            }
            else
            {
                // Mix multiple audio tracks live in libmpv
                var inputs = string.Concat(active.Select(i => $"[aid{i + 1}]"));
                var graph = $"{inputs}amix=inputs={active.Count}:duration=longest:normalize=0[ao]";
                LibMpvNative.SetPropertyString(_mpv, "lavfi-complex", graph);
            }
        }
    }

    private void SeekUnsafe(double seconds, bool exact)
    {
        var clamped = Math.Max(0, seconds);
        var mode = exact ? "absolute+exact" : "absolute+keyframes";
        LibMpvNative.CommandStrings(
            _mpv,
            async: true,
            "seek",
            clamped.ToString("0.000", CultureInfo.InvariantCulture),
            mode);
    }

    private void SetFlagUnsafe(string name, bool value)
    {
        int flag = value ? 1 : 0;
        LibMpvNative.SetProperty(_mpv, name, MpvFormat.Flag, &flag);
    }

    private void EventLoop()
    {
        while (_running)
        {
            nint ctx;
            lock (_lock)
            {
                ctx = _mpv;
            }
            if (ctx == nint.Zero) break;

            var ev = LibMpvNative.WaitEvent(ctx, 0.2);
            if (ev == null) continue;

            switch (ev->EventId)
            {
                case MpvEventId.None:
                    break;

                case MpvEventId.Shutdown:
                    _running = false;
                    break;

                case MpvEventId.FileLoaded:
                    FileLoaded?.Invoke();
                    break;

                case MpvEventId.EndFile:
                    HandleEndFile(ev);
                    break;

                case MpvEventId.PropertyChange:
                    HandlePropertyChange(ev);
                    break;
            }
        }
    }

    private void HandleEndFile(MpvEvent* ev)
    {
        if (ev->Data == nint.Zero) return;
        var endFile = (MpvEventEndFile*)ev->Data;
        var reason = (MpvEndFileReason)endFile->Reason;
        if (reason != MpvEndFileReason.Error)
            return;

        var errCode = endFile->Error;
        var errText = LibMpvNative.GetErrorText(errCode);
        AppLogger.Warn("MpvPlayer", $"EndFile error (code={errCode}, renderer='{ActiveRendererLabel}'): {errText}");

        // MPV_ERROR_VO_INIT_FAILED = -15, MPV_ERROR_AO_INIT_FAILED = -14; fallback renderer if VO failed
        var shouldFallbackRenderer = errCode == -15 && _currentProfileIndex + 1 < RendererCascade.Count && _attachedHwnd != nint.Zero;
        if (shouldFallbackRenderer)
        {
            var nextIdx = _currentProfileIndex + 1;
            AppLogger.Info("MpvPlayer", $"VO init failed; falling back to renderer profile #{nextIdx} ('{RendererCascade[nextIdx].DisplayLabel}')...");
            Task.Run(() => SwitchRendererFallback(nextIdx));
            return;
        }

        LastError = $"Ошибка воспроизведения: {errText}";
        ErrorOccurred?.Invoke(LastError);
    }

    private void SwitchRendererFallback(int nextProfileIndex)
    {
        string? reloadPath;
        bool autoPlay;
        nint hwnd;

        lock (_lock)
        {
            if (_disposed || _attachedHwnd == nint.Zero) return;
            hwnd = _attachedHwnd;
            reloadPath = _lastLoadedFilePath;
            autoPlay = _lastAutoPlay;
        }

        Detach();

        lock (_lock)
        {
            if (_disposed) return;
            if (!TryInitializeWithCascadeUnsafe(hwnd, nextProfileIndex, out var initError))
            {
                LastError = initError;
                ErrorOccurred?.Invoke(initError);
                return;
            }
        }

        if (!string.IsNullOrWhiteSpace(reloadPath))
            LoadFile(reloadPath, autoPlay);
    }

    private void HandlePropertyChange(MpvEvent* ev)
    {
        if (ev->Data == nint.Zero) return;
        var prop = (MpvEventProperty*)ev->Data;
        if (prop->Data == nint.Zero) return;

        switch (ev->ReplyUserdata)
        {
            case PropTimePos when prop->Format == MpvFormat.Double:
            {
                var pos = *(double*)prop->Data;
                TimePos = pos;

                // Handle range looping cleanly inside the event thread
                if (LoopRangeEnabled && !IsPaused && LoopEndSec > LoopStartSec + 0.05 && pos >= LoopEndSec)
                {
                    Seek(LoopStartSec, exact: true);
                    return;
                }

                // Throttle UI updates to ~60 Hz
                var now = Environment.TickCount64;
                if (now - _lastTimeNotifyTicks >= 16)
                {
                    _lastTimeNotifyTicks = now;
                    TimePosChanged?.Invoke(pos);
                }
                break;
            }

            case PropDuration when prop->Format == MpvFormat.Double:
            {
                var dur = *(double*)prop->Data;
                Duration = dur;
                DurationChanged?.Invoke(dur);
                break;
            }

            case PropPause when prop->Format == MpvFormat.Flag:
            {
                var paused = *(int*)prop->Data != 0;
                IsPaused = paused;
                PauseChanged?.Invoke(paused);
                break;
            }

            case PropVolume when prop->Format == MpvFormat.Double:
            {
                var vol = *(double*)prop->Data;
                Volume = vol;
                VolumeChanged?.Invoke(vol);
                break;
            }

            case PropMute when prop->Format == MpvFormat.Flag:
            {
                var muted = *(int*)prop->Data != 0;
                IsMuted = muted;
                MuteChanged?.Invoke(muted);
                break;
            }

            case PropEofReached when prop->Format == MpvFormat.Flag:
            {
                var eof = *(int*)prop->Data != 0;
                if (eof && LoopRangeEnabled && LoopEndSec > LoopStartSec)
                {
                    Seek(LoopStartSec, exact: true);
                    Play();
                }
                break;
            }
        }
    }

    public void Detach()
    {
        nint ctxToDestroy;
        Thread? threadToJoin;

        lock (_lock)
        {
            _running = false;
            ctxToDestroy = _mpv;
            _mpv = nint.Zero;
            threadToJoin = _eventThread;
            _eventThread = null;
        }

        if (ctxToDestroy != nint.Zero)
        {
            try { LibMpvNative.Wakeup(ctxToDestroy); }
            catch (Exception ex) { AppLogger.Debug("MpvPlayer", $"mpv_wakeup failed during detach: {ex.Message}"); }
            if (threadToJoin is not null && threadToJoin.IsAlive && threadToJoin != Thread.CurrentThread)
                threadToJoin.Join(TimeSpan.FromSeconds(1.5));

            try { LibMpvNative.TerminateDestroy(ctxToDestroy); }
            catch (Exception ex) { AppLogger.Warn("MpvPlayer", "mpv_terminate_destroy failed during detach.", ex); }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Detach();
    }
}
