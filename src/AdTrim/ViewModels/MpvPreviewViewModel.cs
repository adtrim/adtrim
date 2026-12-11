using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using AdTrim.Services;
using static AdTrim.Services.LibMpv;

namespace AdTrim.ViewModels;

/// <summary>
/// MPV-backed video preview. Mirrors the surface area of the (now legacy)
/// LibVLC-based <see cref="VideoPreviewViewModel"/> so MainWindow's wiring
/// is largely unchanged: same INPC properties (<c>PositionUs</c>, <c>IsPlaying</c>),
/// same lifecycle (Initialize / Open / Play / Pause / PlayPause / SeekUs /
/// StepFrame / Dispose), same threading characteristic (events arrive on
/// mpv's background thread → caller must marshal to the UI dispatcher).
///
/// <para>The reason we're here: LibVLC's state machine (Stopped → Opening →
/// Buffering → Paused) adds 500-1200 ms per seek. mpv keeps the decoder
/// hot between seeks and lands at 50-150 ms, matching LosslessCut's feel.</para>
/// </summary>
public sealed class MpvPreviewViewModel : INotifyPropertyChanged, IDisposable
{
    private IntPtr _ctx;                      // mpv handle
    private IntPtr _wid;                      // child HWND mpv renders into
    private string? _currentPath;
    private bool _initialized;
    // Set when the window closes. A load that finishes afterwards must not start a new player.
    private bool _disposed;
    private volatile bool _loading;
    private bool _fileLoaded;
    private (long TimeUs, bool Exact)? _pendingSeek;
    private int _audioStream = -1;
    private readonly object _seekLock = new();
    // The load waiting for or holding the PlayerLoadGate turn. A newer Open or a Stop makes it stale.
    private int _loadId;
    private int _previousFrameSteps;
    private volatile bool _seeking;
    public bool IsSeeking => _seeking;
    public long? PreviousFrameTargetUs { get; private set; }

    private static long s_lastSeekActivityMs;
    /// <summary><see cref="Environment.TickCount64"/> when any preview in the process last
    /// started or finished a seek or load. Background file reads yield until it is quiet.</summary>
    public static long LastSeekActivityMs => Interlocked.Read(ref s_lastSeekActivityMs);
    private static void NoteSeekActivity() => Interlocked.Exchange(ref s_lastSeekActivityMs, Environment.TickCount64);

    private void BeginSeek()
    {
        _previousFrameSteps = 0;
        PreviousFrameTargetUs = null;
        _seeking = true;
        NoteSeekActivity();
    }

    public void SeekPreviousFrame(long timeUs, long? knownPredecessorUs = null)
    {
        lock (_seekLock)
        {
            if (_ctx == IntPtr.Zero) return;
            BeginSeek();
            PreviousFrameTargetUs = timeUs;
            SeekOrQueue(knownPredecessorUs ?? timeUs, true);
        }
    }
    public bool IsLoading => _loading;
    public event EventHandler<string>? PlaybackFailed;
    public void SelectAudioStream(int streamIndex)
    {
        _audioStream = streamIndex;
        ApplyAudioStream();
    }
    private void ApplyAudioStream()
    {
        if (_ctx == IntPtr.Zero) return;
        if (_audioStream < 0) { mpv_set_property_string(_ctx, "aid", "no"); return; }
        if (mpv_get_property(_ctx, "track-list/count", MpvFormat.Int64, out long count) < 0) return;
        for (int i = 0; i < count; i++)
        {
            if (mpv_get_property(_ctx, $"track-list/{i}/ff-index", MpvFormat.Int64, out long index) == 0
                && index == _audioStream
                && mpv_get_property(_ctx, $"track-list/{i}/id", MpvFormat.Int64, out long id) == 0)
            { mpv_set_property_string(_ctx, "aid", id.ToString(CultureInfo.InvariantCulture)); return; }
        }
    }
    public void Stop()
    {
        lock (_seekLock)
        {
            PreviousFrameTargetUs = null;
            _loadId++;
            if (_ctx != IntPtr.Zero) Command(_ctx, "stop");
            _loading = false;
            PlayerLoadGate.Shared.Leave(this);
        }
    }
    private CancellationTokenSource? _eventLoopCts;
    private Thread? _eventLoop;

    // Property-observe reply IDs (arbitrary but distinct).
    private const ulong ObsTimePos = 1;
    private const ulong ObsPause = 2;
    private const ulong ObsDuration = 3;
    private const ulong ObsAspect = 4;

    private bool _isPlaying;
    public bool IsPlaying
    {
        get => _isPlaying;
        private set => Set(ref _isPlaying, value);
    }

    private long _positionUs;
    public long PositionUs
    {
        get => _positionUs;
        private set => Set(ref _positionUs, value);
    }

    // Display aspect ratio reported by mpv (after SAR / display-aspect correction).
    // Used by the pane layout to size the HwndHost so the video frame ends
    // exactly at the bottom of its row - the timestamp chip then sits directly
    // below it instead of below the bottom letterbox.
    private double _videoAspect;
    public double VideoAspect
    {
        get => _videoAspect;
        private set => Set(ref _videoAspect, value);
    }

    private bool _muted;
    public bool IsMuted => _muted;

    /// <summary>
    /// Mute / unmute audio. Used by the dual-pane preview to silence one
    /// of the two mpv instances - they're playing the same file 1 frame
    /// apart, so unmuting both would comb-filter the audio horribly.
    /// </summary>
    public void SetMuted(bool muted)
    {
        _muted = muted;
        if (_ctx != IntPtr.Zero)
            mpv_set_property_string(_ctx, "mute", muted ? "yes" : "no");
    }

    /// <summary>HWND-host control passes its child HWND in here BEFORE Open.</summary>
    public IntPtr Wid
    {
        get => _wid;
        set
        {
            _wid = value;
            if (_ctx != IntPtr.Zero && value != IntPtr.Zero)
                mpv_set_property_string(_ctx, "wid", value.ToInt64().ToString(CultureInfo.InvariantCulture));
        }
    }

    public void Initialize()
    {
        if (_initialized || _disposed) return;
        EnsureLoaded();

        _ctx = mpv_create();
        if (_ctx == IntPtr.Zero)
            throw new InvalidOperationException("mpv_create() returned null.");

        // ---- Options that must be set BEFORE initialize ----
        // Embed into the host HWND if it's already known. If not, this will
        // be set later via the Wid property and mpv will pick it up.
        if (_wid != IntPtr.Zero)
            mpv_set_option_string(_ctx, "wid", _wid.ToInt64().ToString(CultureInfo.InvariantCulture));

        // Don't pop a separate VLC-style window when wid is provided.
        mpv_set_option_string(_ctx, "force-window", "no");
        // Hide on-screen-controller (we have our own transport bar).
        mpv_set_option_string(_ctx, "osc", "no");
        // Editing previews show source pictures without subtitle/CC overlays.
        mpv_set_option_string(_ctx, "sid", "no");
        mpv_set_option_string(_ctx, "secondary-sid", "no");
        mpv_set_option_string(_ctx, "sub-auto", "no");
        mpv_set_option_string(_ctx, "sub-visibility", "no");
        mpv_set_option_string(_ctx, "secondary-sub-visibility", "no");
        // No log spam in stderr (libmpv would otherwise write a lot).
        mpv_set_option_string(_ctx, "msg-level", "all=no");
        // Every seek shows the exact frame asked for. A keyframe seek would show an earlier
        // frame, up to a few seconds away, in an editor whose job is placing cuts exactly.
        mpv_set_option_string(_ctx, "hr-seek", "yes");
        // MP4 keyframe indexes can seek past reordered frames just before a
        // keyframe. Decode from earlier without changing the requested timestamp.
        mpv_set_option_string(_ctx, "hr-seek-demuxer-offset", "1");
        // Keep last frame visible after seek/load instead of going black.
        mpv_set_option_string(_ctx, "keep-open", "yes");
        // Pause on load so the user sees the first frame without auto-playing.
        mpv_set_option_string(_ctx, "pause", "yes");
        // Honor a muted state set before Initialize (set by the dual-pane host
        // to silence the secondary preview before it ever produces audio).
        mpv_set_option_string(_ctx, "mute", _muted ? "yes" : "no");
        // Hardware decoding when available (huge speedup for MPEG-2 1080i).
        mpv_set_option_string(_ctx, "hwdec", "auto-safe");
        mpv_set_option_string(_ctx, "demuxer-max-bytes", "33554432");
        mpv_set_option_string(_ctx, "demuxer-max-back-bytes", "8388608");
        mpv_set_option_string(_ctx, "demuxer-readahead-secs", "2");
        // Audio device: leave default. Video output: WPF host = `gpu` is the
        // modern default and works in embedded windows.
        mpv_set_option_string(_ctx, "vo", "gpu");

        var initRc = mpv_initialize(_ctx);
        if (initRc < 0)
        {
            mpv_terminate_destroy(_ctx);
            _ctx = IntPtr.Zero;
            throw new InvalidOperationException($"mpv_initialize failed: {initRc}");
        }

        // ---- Observe properties we care about (drives INPC updates) ----
        mpv_observe_property(_ctx, ObsTimePos, "time-pos", MpvFormat.Double);
        mpv_observe_property(_ctx, ObsPause, "pause", MpvFormat.Flag);
        mpv_observe_property(_ctx, ObsDuration, "duration", MpvFormat.Double);
        mpv_observe_property(_ctx, ObsAspect, "video-params/aspect", MpvFormat.Double);

        // Start the event pump on a background thread. mpv_wait_event blocks
        // until something arrives, which is fine - the thread exits when we
        // signal cancellation.
        _eventLoopCts = new CancellationTokenSource();
        _eventLoop = new Thread(EventLoop) { IsBackground = true, Name = "mpv-event-pump" };
        _eventLoop.Start(_eventLoopCts.Token);

        _initialized = true;
    }

    private void EventLoop(object? state)
    {
        var ct = (CancellationToken)state!;
        try
        {
            while (!ct.IsCancellationRequested && _ctx != IntPtr.Zero)
            {
                var evPtr = mpv_wait_event(_ctx, 0.05);
                if (evPtr == IntPtr.Zero) continue;
                var ev = Marshal.PtrToStructure<MpvEvent>(evPtr);

                switch (ev.EventId)
                {
                    case MpvEventId.Shutdown:
                        return;

                    case MpvEventId.PropertyChange when ev.Data != IntPtr.Zero:
                    {
                        var prop = Marshal.PtrToStructure<MpvEventProperty>(ev.Data);
                        var name = UnmarshalUtf8(prop.Name);
                        HandlePropertyChange(name, prop, ev.ReplyUserdata);
                        break;
                    }

                    case MpvEventId.EndFile when ev.Data != IntPtr.Zero:
                    {
                        // mpv_event_end_file begins with reason and error.
                        var reason = Marshal.ReadInt32(ev.Data);
                        if (reason == 4)
                        {
                            _loading = false;
                            PlayerLoadGate.Shared.Leave(this);
                            PlaybackFailed?.Invoke(this, "Playback could not load this timeline.");
                        }
                        break;
                    }
                    case MpvEventId.FileLoaded:
                        lock (_seekLock)
                        {
                            _fileLoaded = true;
                            ApplyAudioStream();
                            if (_pendingSeek is { } pending)
                            {
                                _pendingSeek = null;
                                SeekOrQueue(pending.TimeUs, pending.Exact);
                            }
                        }
                        break;
                    case MpvEventId.PlaybackRestart:
                    {
                        lock (_seekLock)
                        {
                            // A seek in the previous file can finish while the new one waits its turn to load.
                            if (_loading && !_fileLoaded) break;
                            bool wasLoading = _loading;
                            _loading = false;
                            if (wasLoading) PlayerLoadGate.Shared.Leave(this);
                            var hasPosition = mpv_get_property(_ctx, "time-pos", MpvFormat.Double, out double position) == 0
                                && double.IsFinite(position);
                            // An exact seek can land beyond the requested timestamp. Backstep
                            // until we actually cross it, with a bound for damaged recordings.
                            if (PreviousFrameTargetUs is { } target && hasPosition
                                && (long)Math.Round(position * 1_000_000) >= target - 2
                                && _previousFrameSteps < 3)
                            {
                                _previousFrameSteps++;
                                Command(_ctx, "frame-back-step");
                                break;
                            }
                            _seeking = false;
                            // A finished load is not part of a scrub burst; background reads need
                            // not wait out the quiet period after it.
                            if (!wasLoading) NoteSeekActivity();
                            if (hasPosition)
                                PositionUs = (long)Math.Round(position * 1_000_000);
                            if (mpv_get_property(_ctx, "pause", MpvFormat.Flag, out int paused) == 0)
                                IsPlaying = paused == 0;
                            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSeeking)));
                        }
                        break;
                    }
                }
            }
        }
        catch { /* mpv handle going away mid-tick - fine */ }
    }

    private void HandlePropertyChange(string? name, MpvEventProperty prop, ulong replyId)
    {
        if (name is null || prop.Data == IntPtr.Zero) return;
        switch (replyId)
        {
            case ObsTimePos when prop.Format == MpvFormat.Double:
            {
                var sec = Marshal.PtrToStructure<double>(prop.Data);
                if (!_loading && !_seeking && double.IsFinite(sec))
                    PositionUs = (long)Math.Round(sec * 1_000_000.0);
                break;
            }
            case ObsPause when prop.Format == MpvFormat.Flag:
            {
                var paused = Marshal.PtrToStructure<int>(prop.Data);
                IsPlaying = paused == 0;
                break;
            }
            case ObsAspect when prop.Format == MpvFormat.Double:
            {
                var aspect = Marshal.PtrToStructure<double>(prop.Data);
                if (double.IsFinite(aspect) && aspect > 0)
                    VideoAspect = aspect;
                break;
            }
        }
    }

    public void Open(string path, long startUs = 0, bool play = false, bool buffered = false)
    {
        lock (_seekLock)
        {
            if (_disposed) return;
            BeginSeek();
            if (!_initialized) Initialize();
            _currentPath = path;
            // TS seeks can land on the following GOP. Include enough preroll for broadcast GOPs.
            // The collapsed preview is an edl:// list whose entries name the recording.
            bool transport = path.StartsWith("edl://", StringComparison.Ordinal)
                ? path.Contains(".ts,", StringComparison.OrdinalIgnoreCase)
                : System.IO.Path.GetExtension(path).Equals(".ts", StringComparison.OrdinalIgnoreCase);
            mpv_set_property_string(_ctx, "hr-seek-demuxer-offset", transport ? "3" : "1");
            _loading = true;
            _fileLoaded = false;
            _pendingSeek = null;
            mpv_set_property_string(_ctx, "pause", play ? "no" : "yes");
            mpv_set_property_string(_ctx, "start", (startUs / 1_000_000m).ToString("0.######", CultureInfo.InvariantCulture));
            mpv_set_property_string(_ctx, "cache", buffered ? "yes" : "auto");
            int loadId = ++_loadId;
            if (PlayerLoadGate.Shared.Enter(this, () => LoadInTurn(loadId, path)) && Load(path) is var rc and < 0)
            {
                PlayerLoadGate.Shared.Leave(this);
                throw new InvalidOperationException($"mpv loadfile failed: {rc}");
            }
        }
    }

    private void LoadInTurn(int loadId, string path)
    {
        lock (_seekLock)
        {
            if (_disposed || loadId != _loadId) return;
            if (Load(path) >= 0) return;
            _loading = false;
            PlayerLoadGate.Shared.Leave(this);
        }
        PlaybackFailed?.Invoke(this, "Playback could not load this timeline.");
    }

    // mpv's "loadfile" command - args are <path> [<flags>]. "replace"
    // (the default) loads + plays-or-pauses according to the `pause`
    // property, which we set to yes during Initialize.
    private int Load(string path)
        => Command(_ctx, "loadfile", path.StartsWith("edl://", StringComparison.Ordinal) ? path : NativePath.ForNative(path), "replace");

    public void Play()
    {
        lock (_seekLock)
        {
            PreviousFrameTargetUs = null;
            if (_ctx == IntPtr.Zero) return;
            int unpause = 0;
            mpv_set_property(_ctx, "pause", MpvFormat.Flag, ref unpause);
        }
    }

    /// <summary>Changes with every <see cref="Pause"/>, so a play waiting for a load can tell it was withdrawn.</summary>
    public int PauseCount { get; private set; }

    public void Pause()
    {
        PauseCount++;
        if (_ctx == IntPtr.Zero) return;
        int paused = 1;
        mpv_set_property(_ctx, "pause", MpvFormat.Flag, ref paused);
    }

    /// <summary>Playback rate (1 = normal); used by the L shuttle key.</summary>
    public void SetSpeed(double speed)
    {
        if (_ctx == IntPtr.Zero) return;
        mpv_set_property_string(_ctx, "speed", speed.ToString("0.###", CultureInfo.InvariantCulture));
    }

    public void PlayPause()
    {
        if (IsPlaying) Pause();
        else Play();
    }

    public void SeekUs(long timeUs)
    {
        lock (_seekLock)
        {
            BeginSeek();
            if (_ctx == IntPtr.Zero) return;
            // mpv "seek <time> absolute" - seeks to absolute position in seconds.
            // Honors the current `hr-seek` setting (we configured it on init).
            SeekOrQueue(timeUs, false);
        }
    }

    /// <summary>
    /// Frame-accurate absolute seek regardless of the global <c>hr-seek</c>
    /// setting. Use for keyboard-driven seeks (`[` / `]` / arrows / `,`) so
    /// they actually advance - fast-seek (`hr-seek=no`) aligns to the nearest
    /// preceding keyframe and a +1s forward seek often lands on the same
    /// keyframe you started on, making `]` appear to do nothing.
    /// </summary>
    public void SeekUsExact(long timeUs)
    {
        lock (_seekLock)
        {
            BeginSeek();
            if (_ctx == IntPtr.Zero) return;
            SeekOrQueue(timeUs, true);
        }
    }

    private void SeekOrQueue(long timeUs, bool exact)
    {
        // A seek sent before loadfile finishes can be discarded by mpv. Keep
        // only the latest scrub request and apply it when the file is ready.
        if (_loading && !_fileLoaded) { _pendingSeek = (timeUs, exact); return; }
        Command(_ctx, "seek", (timeUs / 1_000_000m).ToString("0.######", CultureInfo.InvariantCulture),
            exact ? "absolute+exact" : "absolute");
    }

    /// <summary>
    /// Step exactly one mpv frame forward, paused. Uses mpv's native
    /// <c>frame-step</c> command - which is grid-correct for telecined or
    /// otherwise non-uniform content, where the container's
    /// <c>r_frame_rate</c> doesn't match the actual displayed frame
    /// interval.
    /// <para>Cost: <c>frame-step</c> briefly unpauses to play one frame
    /// (~16-42ms of audio). We accept this because the silent alternative
    /// - seek-by-(1/r_frame_rate) - lands between real frames on 24fps
    /// content telecined to 1080i59.94, and mpv's exact seek then snaps
    /// to the NEXT real frame, making backward step a no-op.</para>
    /// </summary>
    public void StepFrameForward()
    {
        lock (_seekLock)
        {
            PreviousFrameTargetUs = null;
            _seeking = false;
            if (_ctx == IntPtr.Zero) return;
            Command(_ctx, "frame-step");
        }
    }

    /// <summary>
    /// Step exactly one mpv frame backward, paused. mpv decodes from the
    /// preceding keyframe each time, so this is slower than forward step -
    /// noticeable as a brief pause on long-GOP MPEG-2 sources but still
    /// fast enough to feel responsive.
    /// </summary>
    public void StepFrameBack()
    {
        lock (_seekLock)
        {
            BeginSeek();
            if (_ctx == IntPtr.Zero) return;
            Command(_ctx, "frame-back-step");
        }
    }

    public void Dispose()
    {
        // Under the lock, so a load taking its turn has either finished with the handle or sees this.
        lock (_seekLock) _disposed = true;
        _eventLoopCts?.Cancel();
        // The event pump must stop before its native handle is destroyed.
        _eventLoop?.Join();
        _eventLoop = null;
        _eventLoopCts?.Dispose();
        _eventLoopCts = null;
        if (_ctx != IntPtr.Zero)
        {
            mpv_terminate_destroy(_ctx);
            _ctx = IntPtr.Zero;
        }
        _initialized = false;
        _currentPath = null;
        PlayerLoadGate.Shared.Leave(this);
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
