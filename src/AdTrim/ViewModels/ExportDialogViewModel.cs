using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows.Threading;
using AdTrim.Models;
using AdTrim.Services;

namespace AdTrim.ViewModels;

public enum ExportValidationKind { Blocking, Warning }

public sealed record ExportValidation(ExportValidationKind Kind, string Message);

public enum ExportDialogMode { Configuring, Exporting, Completed, Failed, Cancelled }

public enum ExportPartStatus { Queued, InProgress, Done, Failed }

/// <summary>The work after the video is published: none without a host, a quick export record, or the
/// export record after the long source-comment copy.</summary>
public enum AfterExportStep { None, RecordExport, SourceComment }

/// <summary>
/// One row in the progress view's parts list. Notifies on Status/Percent so
/// the row icon + right-hand status text reflect live ExportService updates.
/// </summary>
public sealed class ExportPartItem : INotifyPropertyChanged
{
    public const int StitchIndex = 0, EvaluateIndex = -1, CheckIndex = -2, AfterExportIndex = -3;
    public const string StitchLabel = "Stitch parts", CheckLabel = "Check the video",
        SourceCommentLabel = "Add comment to source file", RecordExportLabel = "Update project sidecar";
    public static string AfterExportLabel(AfterExportStep step)
        => step == AfterExportStep.SourceComment ? SourceCommentLabel : RecordExportLabel;
    public int Index { get; init; }            // 1-based segments, or one of the step indexes above
    public string Label { get; init; } = "";
    public string TimeRange { get; init; } = "";

    // Per-part wall-clock. Started when the part enters InProgress, stopped
    // when it enters Done. Stays at zero for parts that go Queued→Done
    // directly (which shouldn't happen in practice but is handled in
    // ElapsedFormatted by rendering an em-dash).
    private readonly Stopwatch _partTimer = new();

    private ExportPartStatus _status;
    public ExportPartStatus Status
    {
        get => _status;
        set
        {
            if (_status == value) return;
            var prev = _status;
            _status = value;
            switch (value)
            {
                case ExportPartStatus.InProgress when prev == ExportPartStatus.Queued:
                    _partTimer.Restart();
                    break;
                case ExportPartStatus.Done when prev == ExportPartStatus.InProgress:
                    _partTimer.Stop();
                    break;
                case ExportPartStatus.Failed when prev == ExportPartStatus.InProgress:
                    _partTimer.Stop();
                    break;
                case ExportPartStatus.Queued:
                    _partTimer.Reset();
                    RingAtDone = null;
                    break;
            }
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Status)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(StatusText)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsInProgress)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsDone)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsQueued)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsFailed)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ElapsedFormatted)));
        }
    }

    private double _percent;
    public double Percent
    {
        get => _percent;
        set
        {
            if (_percent.Equals(value)) return;
            _percent = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Percent)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(StatusText)));
        }
    }

    public bool IsQueued => Status == ExportPartStatus.Queued;
    public bool IsInProgress => Status == ExportPartStatus.InProgress;
    public bool IsDone => Status == ExportPartStatus.Done;
    public bool IsFailed => Status == ExportPartStatus.Failed;

    private string? _statusDetail;
    public string? StatusDetail
    {
        get => _statusDetail;
        set { _statusDetail = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(StatusText))); }
    }
    /// <summary>The overall ring when this row finished, so a finished export shows how its estimate paced against each step's time.</summary>
    public double? RingAtDone { get; private set; }

    public void StampRing(double ring)
    {
        if (!IsDone || RingAtDone is not null) return;
        RingAtDone = ring;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(StatusText)));
    }

    public string StatusText => Status switch
    {
        ExportPartStatus.Done => RingAtDone is { } ring ? $"{ring * 100:0}% done" : "done",
        ExportPartStatus.Queued => "queued",
        ExportPartStatus.InProgress => StatusDetail ?? $"{Percent * 100:0}%",
        ExportPartStatus.Failed => "stopped",
        _ => "",
    };

    public string ElapsedFormatted
    {
        get
        {
            if (Status == ExportPartStatus.Queued) return "";
            // Done without ever running InProgress - nothing meaningful to show.
            if (Status == ExportPartStatus.Done && _partTimer.Elapsed == TimeSpan.Zero) return "-";
            var t = _partTimer.Elapsed;
            return t.TotalHours >= 1
                ? $"{(int)t.TotalHours:00}:{t.Minutes:00}:{t.Seconds:00}"
                : $"{t.Minutes:00}:{t.Seconds:00}";
        }
    }

    /// <summary>Drive the live readout while InProgress. Called by the dialog's tick timer.</summary>
    public void TickElapsed()
    {
        if (_status == ExportPartStatus.InProgress)
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ElapsedFormatted)));
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}

/// <summary>
/// Builds + validates an export plan from the current `MainViewModel`.
/// Validation rules:
///   Blocking : all-excluded · none-excluded · zero-duration segment ·
///              invalid filename · file already exists w/o overwrite ·
///              source size or duration mismatch.
///   Warning  : source mtime drifted but size + duration match ·
///              splits within 1s but non-zero apart.
/// </summary>
public sealed partial class ExportDialogViewModel : INotifyPropertyChanged
{
    private readonly MainViewModel _project;
    private readonly MediaInfo? _media;

    public IReadOnlyList<ExportFormat> FormatOptions { get; } = new[] { ExportFormat.Mp4, ExportFormat.Ts };
    private ExportFormat _selectedFormat;
    public ExportFormat SelectedFormat
    {
        get => _selectedFormat;
        set
        {
            value = ExportFormats.Normalize(value);
            bool automaticName = OutputFilename == _defaultOutputFilename;
            if (!Set(ref _selectedFormat, value)) return;
            OverwriteConfirmed = false;
            if (automaticName) RefreshDefaultOutputFilename();
            else if (!string.IsNullOrEmpty(OutputFilename)) OutputFilename = Path.ChangeExtension(OutputFilename, value.Extension());
            Notify(nameof(IsTsExport));
            Notify(nameof(ExtensionHint));
            Notify(nameof(FormatLabel));
            RefreshValidation();
        }
    }
    public bool IsTsExport => SelectedFormat == ExportFormat.Ts;
    public string SidecarDeletionHint => string.Equals(Path.GetExtension(_project.SourcePath), ".ts", StringComparison.OrdinalIgnoreCase)
        ? "Also removes this recording's export status (.adt.json)"
        : "Only after a successful export (.adt.json)";
    public string FormatLabel => IsTsExport ? "MPEG transport stream (.ts)" : "MP4 (.mp4)";
    public string ExtensionHint => SelectedFormat.Extension() + " added automatically";

    private string _outputFolder = "";
    public string OutputFolder
    {
        get => _outputFolder;
        set
        {
            if (!Set(ref _outputFolder, value)) return;
            OverwriteConfirmed = false;
            RefreshDefaultOutputFilename();
            Notify(nameof(FullOutputPath));
            Notify(nameof(OutputFileExists));
            Notify(nameof(ExportButtonText));
        }
    }

    private string _outputFilename = "";
    public string OutputFilename
    {
        get => _outputFilename;
        set
        {
            if (!Set(ref _outputFilename, value)) return;
            OverwriteConfirmed = false;
            Notify(nameof(FullOutputPath));
            Notify(nameof(OutputFileExists));
            Notify(nameof(ExportButtonText));
        }
    }

    /// <summary>True when the resolved output path points at an existing file.
    /// Drives the footer-button label so it reads "Export" by default and
    /// "Export &amp; overwrite" only when the user is actually about to clobber
    /// something.</summary>
    public bool OutputFileExists =>
        !string.IsNullOrEmpty(FullOutputPath) && File.Exists(FullOutputPath);

    public string ExportButtonText => OutputFileExists ? "Export & overwrite" : "Export";

    /// <summary>If true and OutputFolder/OutputFilename point at an existing
    /// file, validation downgrades the "file exists" rule from blocking to a
    /// warning banner - the user has acknowledged.</summary>
    public bool OverwriteConfirmed { get; set; }

    /// <summary>If true, MainWindow deletes the <c>.adt.json</c> sidecar
    /// after a successful export. Off until explicitly enabled; export setup
    /// restores the user's remembered choice.</summary>
    private bool _deleteSidecarAfterExport;
    public bool DeleteSidecarAfterExport { get => _deleteSidecarAfterExport; set => Set(ref _deleteSidecarAfterExport, value); }

    /// <summary>Inline-rendered validation results. Updated by Validate().</summary>
    public ObservableCollection<ExportValidation> ValidationIssues { get; } = new();

    // ---- Progress-view state (driven by Begin/Update/MarkComplete/MarkFailed) ----

    private ExportDialogMode _mode = ExportDialogMode.Configuring;
    public ExportDialogMode Mode
    {
        get => _mode;
        private set
        {
            if (!Set(ref _mode, value)) return;
            Notify(nameof(IsConfiguring));
            Notify(nameof(IsExporting));
            Notify(nameof(IsCompleted));
            Notify(nameof(IsFailed));
            Notify(nameof(IsTerminal));
            RefreshPresentation();
        }
    }

    public bool IsConfiguring => Mode == ExportDialogMode.Configuring;
    public bool IsExporting   => Mode == ExportDialogMode.Exporting;
    public bool IsCompleted   => Mode == ExportDialogMode.Completed;
    public bool IsFailed      => Mode == ExportDialogMode.Failed || Mode == ExportDialogMode.Cancelled;
    /// <summary>Done, Failed, or Cancelled - i.e. the export run is no longer in flight.</summary>
    public bool IsTerminal    => IsCompleted || IsFailed;

    /// <summary>Per-part rows for the progress view (one per kept segment + a synthetic Concat tail).</summary>
    public ObservableCollection<ExportPartItem> Parts { get; } = new();

    private string _progressLine = "";
    public string ProgressLine { get => _progressLine; private set => Set(ref _progressLine, value); }

    private double _progressPercent;
    public double ProgressPercent
    {
        get => _progressPercent;
        private set
        {
            if (!Set(ref _progressPercent, value)) return;
            Notify(nameof(ProgressPercentText));
            Notify(nameof(ProgressDialValue));
        }
    }
    public string ProgressPercentText => $"{ProgressPercent * 100:0}%";

    private string _elapsedFormatted = "00:00";
    public string ElapsedFormatted { get => _elapsedFormatted; private set => Set(ref _elapsedFormatted, value); }

    private string _remainingFormatted = "";
    public string RemainingFormatted
    {
        get => _remainingFormatted;
        private set
        {
            if (!Set(ref _remainingFormatted, value)) return;
            Notify(nameof(TimeHeadline));
            Notify(nameof(IsProgressIndeterminate));
            Notify(nameof(ProgressDialValue));
        }
    }

    private string _errorMessage = "";
    public string ErrorMessage { get => _errorMessage; private set => Set(ref _errorMessage, value); }

    /// <summary>"Cutting N excluded segments and stitching the remaining M parts into a single file."</summary>
    public string ExportSummaryLine
    {
        get
        {
            var excluded = _project.Segments.Count(s => s.IsExcluded);
            var kept = _project.Segments.Count(s => !s.IsExcluded);
            return $"Cutting {excluded} excluded segment{(excluded == 1 ? "" : "s")} and stitching the remaining "
                 + $"{kept} part{(kept == 1 ? "" : "s")} into a single file.";
        }
    }

    private readonly Stopwatch _runTimer = new();
    private ExportPhase _progressPhase = ExportPhase.Planning;
    private TimeSpan? _stitchEstimateEnd;
    private TimeSpan? _recordingStart;
    private double _recordingFraction;
    private string _recordingHeading = "";
    // The ring divides 0-100% by time: encoding, then stitching and checking, then the step after the export.
    // Encoding is projected from its own progress as it runs; the later steps use rates learned on this computer.
    private const double DefaultEncodeSecondsPerOutputSecond = 0.1;
    private ExportTimings _timings = new();
    private double _outputSeconds, _stitchSeconds, _afterSeconds;
    private double? _encodeSeconds;
    private bool _afterRewritesSource;
    private long _sourceBytes;
    private TimeSpan? _encodeStart, _stitchStart, _exportEnd, _afterStart, _completedAt;
    private double? _recordingBase;
    /// <summary>The run clock for step times. Tests replace it to replay an export's pace.</summary>
    internal Func<TimeSpan>? Clock { get; set; }
    private TimeSpan Now => Clock?.Invoke() ?? _runTimer.Elapsed;

    // Ticks the Elapsed / Remaining display while a long ffmpeg encode is in
    // flight. ExportService only reports progress on phase boundaries (≈ once
    // per kept segment); without this timer, Elapsed appears frozen and
    // Remaining stays blank for the entire first segment. The 500 ms cadence
    // gives a smoothly-updating clock without observable CPU cost.
    private DispatcherTimer? _tickTimer;

    public ExportDialogViewModel(MainViewModel project, MediaInfo? media, string? exportFolder = null, string? filenameTemplate = null)
    {
        _project = project;
        _media = media;
        _filenameTemplate = filenameTemplate;
        OutputFolder = DeriveDefaultFolder(project.SourcePath, exportFolder);
        RefreshDefaultOutputFilename();
    }

    private readonly string? _filenameTemplate;
    /// <summary>The export folder from Settings when it could not be found and the recording's folder is used instead.</summary>
    private string? _unavailableExportFolder;

    private string _defaultOutputFilename = "";

    public void RefreshDefaultOutputFilename()
    {
        if (OutputFilename != _defaultOutputFilename) return;
        _defaultOutputFilename = ExportNaming.DeriveDefaultFilename(_project.SourcePath, OutputFolder, SelectedFormat, _filenameTemplate);
        OutputFilename = _defaultOutputFilename;
    }

    // -------- progress-view orchestration --------

    /// <summary>Switch to the progress view and seed the parts list with every step that will run, in order.</summary>
    /// <param name="commentRewrites">False when the source's comment is already current: the comment step
    /// then only checks it and saves the record, so its row and share are those of recording the export.</param>
    /// <param name="timings">Rates learned from earlier exports on this computer; defaults when none were measured.</param>
    public void BeginExport(ExportPlan plan, AfterExportStep afterExport = AfterExportStep.None, bool commentRewrites = true,
        ExportTimings? timings = null)
    {
        CleanupWarning = "";
        FallbackNotice = "";
        ActiveEncoder = SelectedAcceleration.Name;
        Parts.Clear();
        foreach (var s in plan.KeptSegments)
        {
            Parts.Add(new ExportPartItem
            {
                Index = s.Index,
                Label = s.PartTitle,
                TimeRange = $"{FormatHms(s.StartUs)} → {FormatHms(s.EndUs)}",
                Status = ExportPartStatus.Queued,
            });
        }
        Parts.Add(new ExportPartItem { Index = ExportPartItem.StitchIndex, Label = ExportPartItem.StitchLabel });
        Parts.Add(new ExportPartItem { Index = ExportPartItem.CheckIndex, Label = ExportPartItem.CheckLabel });
        if (afterExport != AfterExportStep.None)
            Parts.Add(new ExportPartItem { Index = ExportPartItem.AfterExportIndex,
                Label = ExportPartItem.AfterExportLabel(afterExport == AfterExportStep.SourceComment && !commentRewrites ? AfterExportStep.RecordExport : afterExport) });
        _timings = timings ?? new();
        _afterRewritesSource = afterExport == AfterExportStep.SourceComment && commentRewrites;
        _sourceBytes = plan.Fingerprint?.SizeBytes ?? 0;
        _outputSeconds = plan.ExpectedOutputDurationUs / 1_000_000.0;
        _encodeSeconds = null;
        _stitchSeconds = _outputSeconds * _timings.StitchRate;
        _afterSeconds = afterExport == AfterExportStep.None ? 0
            : _afterRewritesSource && _sourceBytes > 0 ? _sourceBytes / _timings.CommentRate : _timings.Record;
        _encodeStart = _stitchStart = _exportEnd = _afterStart = _completedAt = null;
        _recordingBase = null;

        ProgressPercent = 0;
        ProgressLine = "Preparing…";
        ElapsedFormatted = "00:00";
        RemainingFormatted = "";
        ErrorMessage = "";
        _runTimer.Restart();
        _progressPhase = ExportPhase.Planning;
        _stitchEstimateEnd = null;
        _recordingStart = null;
        StartTickTimer();
        Mode = ExportDialogMode.Exporting;
        RefreshPresentation();
    }

    public void BeginEncoderEvaluation()
    {
        var step = Parts.FirstOrDefault(p => p.Index == -1);
        if (step is null)
        {
            step = new ExportPartItem { Index = -1, Label = "Evaluate encoding options" };
            Parts.Insert(0, step);
        }
        step.Status = ExportPartStatus.InProgress;
        ProgressLine = "Evaluating encoding options...";
        RefreshPresentation();
    }

    public void CompleteEncoderEvaluation(bool succeeded)
    {
        var step = Parts.FirstOrDefault(p => p.Index == -1);
        if (step is null) return;
        step.Status = succeeded ? ExportPartStatus.Done : ExportPartStatus.Failed;
        RefreshPresentation();
    }

    private void StartTickTimer()
    {
        if (_tickTimer is null)
        {
            // DispatcherTimer.Tick fires on the dispatcher this is constructed
            // on - which, in the running app, is the WPF UI thread because
            // BeginExport is called from the dialog. Headless tests that never
            // call BeginExport will never construct it.
            _tickTimer = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromMilliseconds(500),
            };
            // Encoding estimates need new progress. Stitching has a measured
            // completion estimate that can count down between callbacks.
            _tickTimer.Tick += (_, _) =>
            {
                RefreshElapsed();
                if (_progressPhase == ExportPhase.Concatenating) RefreshRemaining();
                foreach (var part in Parts) part.TickElapsed();
            };
        }
        _tickTimer.Start();
    }

    private void StopTickTimer()
    {
        _tickTimer?.Stop();
        // One final refresh so the freeze-frame Elapsed matches the actual stopwatch.
        RefreshElapsed();
        foreach (var part in Parts) part.TickElapsed();
    }

    /// <summary>Fold one <see cref="ExportProgress"/> tick into the parts list and headline.</summary>
    public void UpdateProgress(ExportProgress p)
    {
        if (p.Phase == ExportPhase.Cleanup) { CleanupWarning = p.Message; return; }
        if (Mode != ExportDialogMode.Exporting) return;
        _progressPhase = p.Phase;
        _stitchEstimateEnd = p.Phase == ExportPhase.Concatenating && p.RemainingSeconds is { } seconds
            && double.IsFinite(seconds) && seconds > 0
            ? _runTimer.Elapsed + TimeSpan.FromSeconds(Math.Min(seconds, 86400)) : null;
        if (p.EncoderName is not null) ActiveEncoder = p.EncoderName;
        if (p.FallbackNotice is not null) FallbackNotice = p.FallbackNotice;

        switch (p.Phase)
        {
            case ExportPhase.Restarting:
                foreach (var part in Parts) { part.Status = ExportPartStatus.Queued; part.Percent = 0; }
                // The new attempt starts over, so its time estimate excludes the failed one.
                _encodeStart = _stitchStart = null;
                _encodeSeconds = null;
                ProgressPercent = Math.Clamp(p.OverallPercent, 0, 1);
                ProgressLine = p.Message;
                break;
            case ExportPhase.EncodingSegment:
                // Mark prior parts done, current part in-progress.
                foreach (var part in Parts)
                {
                    if (part.Index > 0 && part.Index < p.CurrentSegment) part.Status = ExportPartStatus.Done;
                    else if (part.Index > 0 && part.Index == p.CurrentSegment)
                    {
                        part.Status = ExportPartStatus.InProgress;
                        part.Percent = Math.Clamp(p.SegmentPercent, 0, 1);
                    }
                }
                var seg = Parts.FirstOrDefault(part => part.Index > 0 && part.Index == p.CurrentSegment);
                ProgressLine = seg is null
                    ? $"Encoding part {p.CurrentSegment}/{p.TotalSegments}"
                    : $"Encoding part {p.CurrentSegment}/{p.TotalSegments} · {seg.TimeRange}";
                ShowEncoding(p.OverallPercent);
                break;
            case ExportPhase.Concatenating:
            case ExportPhase.Finalizing:
                if (StartStep(ExportPartItem.StitchIndex) is { } stitch)
                {
                    stitch.Percent = p.Phase == ExportPhase.Concatenating ? p.SegmentPercent : 1;
                    stitch.StatusDetail = p.Phase == ExportPhase.Finalizing ? "finalizing" : p.SegmentPercent == 0 ? "preparing" : null;
                }
                ProgressLine = p.Phase == ExportPhase.Finalizing ? "Finalizing video…" : p.Message;
                ShowStitching(p.Phase == ExportPhase.Concatenating ? p.SegmentPercent : 1);
                break;
            case ExportPhase.Validating:
                if (StartStep(ExportPartItem.CheckIndex) is { } check) check.StatusDetail = "checking";
                ProgressLine = "Validating output…";
                ShowStitching(1);
                break;
            case ExportPhase.Done:
                foreach (var part in Parts)
                    if (part.Index != ExportPartItem.AfterExportIndex) part.Status = ExportPartStatus.Done;
                ProgressLine = "Export complete";
                ShowStitching(1);
                _exportEnd ??= Now;
                break;
            case ExportPhase.RecordingExport:
                _afterStart ??= Now;
                _recordingFraction = Math.Clamp(p.SegmentPercent, 0, 1);
                if (StartStep(ExportPartItem.AfterExportIndex) is { } after) after.Percent = _recordingFraction;
                else foreach (var part in Parts) part.Status = ExportPartStatus.Done;
                // Each operation restarts at zero (a rollback has a new heading), so its estimate excludes earlier work.
                if (_recordingStart is null || _recordingFraction == 0 || p.Message != _recordingHeading) _recordingStart = _runTimer.Elapsed;
                _recordingHeading = p.Message;
                string percent = $"{_recordingFraction * 100:0}%";
                ProgressLine = p.Detail is { } detail ? $"{detail} · {percent}"
                    : _recordingFraction > 0 ? $"{percent} of this step" : "";
                _recordingBase ??= ProgressPercent;
                ShowOverall(_recordingBase.Value + (1 - _recordingBase.Value) * _recordingFraction);
                break;
            case ExportPhase.Failed:
                ProgressPercent = Math.Clamp(p.OverallPercent, 0, 1);
                ProgressLine = p.Message;
                break;
            case ExportPhase.Planning:
                ProgressLine = p.Message;
                break;
        }

        foreach (var part in Parts) part.StampRing(ProgressPercent);
        RefreshElapsed();
        RefreshRemaining();
        RefreshPresentation();
    }

    /// <summary>Marks the rows before a step done and the step in progress. Rows after it stay queued.</summary>
    private ExportPartItem? StartStep(int index)
    {
        var step = Parts.FirstOrDefault(part => part.Index == index);
        if (step is null) return null;
        foreach (var part in Parts.TakeWhile(part => part != step)) part.Status = ExportPartStatus.Done;
        step.Status = ExportPartStatus.InProgress;
        return step;
    }

    /// <summary>Encoding's place in the ring: its time so far against its projected time plus the later steps' estimates.</summary>
    private void ShowEncoding(double overall)
    {
        double encoded = Math.Clamp(overall / ExportService.EncodingShare, 0, 1);
        var now = Now;
        _encodeStart ??= now;
        double spent = (now - _encodeStart.Value).TotalSeconds;
        if (encoded >= 0.01 && spent >= 1) _encodeSeconds = spent / encoded;
        double encode = _encodeSeconds ?? EncodeEstimate;
        ShowOverall(TimeShare(encoded * encode, encode));
    }

    /// <summary>Stitching and checking, after the measured encode. Their estimate is replaced by their own pace once it shows.</summary>
    private void ShowStitching(double stitched)
    {
        stitched = Math.Clamp(stitched, 0, 1);
        var now = Now;
        if (_stitchStart is null)
        {
            _stitchStart = now;
            _encodeSeconds = _encodeStart is { } start && (now - start).TotalSeconds >= 1 ? (now - start).TotalSeconds : _encodeSeconds ?? EncodeEstimate;
        }
        double spent = (now - _stitchStart.Value).TotalSeconds;
        if (stitched >= 0.05 && spent >= 1) _stitchSeconds = spent / stitched;
        double encode = _encodeSeconds ?? EncodeEstimate;
        ShowOverall(TimeShare(encode + stitched * _stitchSeconds, encode));
    }

    private double EncodeEstimate => _outputSeconds * DefaultEncodeSecondsPerOutputSecond;

    private double TimeShare(double done, double encode)
    {
        double total = encode + _stitchSeconds + _afterSeconds;
        return total > 0 ? done / total : 0;
    }

    /// <summary>This run's rates for <see cref="ExportTimings.LearnAsync"/>. The step after the export counts only when
    /// it finished as planned; stitching only for an output long enough to time.</summary>
    internal (double? Stitch, double? Comment, double? Record) MeasuredRates(bool afterStepSucceeded)
    {
        double? stitch = _stitchStart is { } s && _exportEnd is { } e && _outputSeconds >= 30 ? (e - s).TotalSeconds / _outputSeconds : null;
        double? after = afterStepSucceeded && _afterStart is { } a && _completedAt is { } c ? (c - a).TotalSeconds : null;
        double? comment = _afterRewritesSource && after >= 1 && _sourceBytes > 0 ? _sourceBytes / after : null;
        return (stitch, comment, _afterRewritesSource ? null : after);
    }

    /// <summary>The ring never moves back during a run and reads 100% only once every row is done.</summary>
    private void ShowOverall(double value)
    {
        if (Parts.Any(part => !part.IsDone)) value = Math.Min(value, 0.99);
        ProgressPercent = Math.Max(ProgressPercent, Math.Clamp(value, 0, 1));
    }

    /// <summary>
    /// Update the Elapsed clock from the stopwatch. Cheap, monotonically
    /// increasing, safe to call from a 500ms timer.
    /// </summary>
    private void RefreshElapsed()
    {
        ElapsedFormatted = FormatStopwatch(_runTimer.Elapsed);
    }

    /// <summary>
    /// Encoding estimates refresh on progress callbacks. Stitching counts down
    /// to a measured completion estimate; unmeasured phases have no estimate.
    /// </summary>
    private void RefreshRemaining()
    {
        if (_progressPhase == ExportPhase.Concatenating)
        {
            var remaining = _stitchEstimateEnd - _runTimer.Elapsed;
            RemainingFormatted = remaining is { TotalSeconds: > 0 } estimate
                ? $"Stitching: ~{FormatStopwatch(estimate)} remaining" : "";
            return;
        }
        if (_progressPhase == ExportPhase.RecordingExport)
        {
            var spent = _runTimer.Elapsed - (_recordingStart ?? _runTimer.Elapsed);
            var left = spent * ((1 - _recordingFraction) / Math.Max(_recordingFraction, 0.02));
            // "~00:00" while the step is still running would claim it has already finished.
            RemainingFormatted = _recordingFraction is >= 0.02 and < 1 && spent >= TimeSpan.FromSeconds(1) && left >= TimeSpan.FromSeconds(1)
                ? $"~{FormatStopwatch(left)} remaining" : "";
            return;
        }
        if (_progressPhase != ExportPhase.EncodingSegment)
        {
            RemainingFormatted = "";
            return;
        }
        if (ProgressPercent >= 0.01 && ProgressPercent < 1.0)
        {
            var remainingSec = _runTimer.Elapsed.TotalSeconds * (1 - ProgressPercent) / ProgressPercent;
            if (remainingSec < 24 * 3600)
                RemainingFormatted = $"~{FormatStopwatch(TimeSpan.FromSeconds(remainingSec))} remaining";
            else
                RemainingFormatted = "";
        }
        else
        {
            RemainingFormatted = "";
        }
    }

    public string? SourceCommentNote { get; private set; }

    public void MarkComplete(string? sourceCommentNote = null)
    {
        SourceCommentNote = sourceCommentNote;
        Notify(nameof(SourceCommentNote));
        _completedAt ??= Now;
        _runTimer.Stop();
        StopTickTimer();
        foreach (var part in Parts) part.Status = ExportPartStatus.Done;
        ProgressPercent = 1;
        foreach (var part in Parts) part.StampRing(1);
        ProgressLine = "Export complete";
        RemainingFormatted = "";
        Mode = ExportDialogMode.Completed;
    }

    public void MarkFailed(string message)
    {
        _runTimer.Stop();
        StopTickTimer();
        MarkInFlightPartsFailed();
        ErrorMessage = message;
        Mode = ExportDialogMode.Failed;
    }

    public void MarkCancelled()
    {
        _runTimer.Stop();
        StopTickTimer();
        MarkInFlightPartsFailed();
        ErrorMessage = "Export cancelled.";
        Mode = ExportDialogMode.Cancelled;
    }

    private void MarkInFlightPartsFailed()
    {
        foreach (var part in Parts)
            if (part.Status == ExportPartStatus.InProgress)
                part.Status = ExportPartStatus.Failed;
    }

    private static string FormatStopwatch(TimeSpan t)
        => t.TotalHours >= 1
            ? $"{(int)t.TotalHours:00}:{t.Minutes:00}:{t.Seconds:00}"
            : $"{t.Minutes:00}:{t.Seconds:00}";

    private static string FormatHms(long us)
    {
        var totalSec = us / 1_000_000.0;
        var h = (int)(totalSec / 3600);
        var m = (int)((totalSec % 3600) / 60);
        var s = totalSec % 60;
        return h > 0 ? $"{h}:{m:00}:{s:00.00}" : $"{m:00}:{s:00.00}";
    }

    public string FullOutputPath => string.IsNullOrEmpty(OutputFolder) || string.IsNullOrEmpty(OutputFilename)
        ? ""
        : Path.Combine(OutputFolder, OutputFilename);

    public long SourceDurationUs => _project.DurationUs;

    /// <summary>Final-file duration estimate: total source minus excluded.</summary>
    public long ExcludedDurationUs =>
        _project.Segments.Where(s => s.IsExcluded).Sum(s => s.DurationUs);

    public long FinalDurationUs => _project.DurationUs - ExcludedDurationUs;

    /// <summary>
    /// Run all validations. Returns blocking rules first, then warnings.
    /// Empty result = OK to export.
    /// </summary>
    public IReadOnlyList<ExportValidation> Validate()
    {
        var v = new List<ExportValidation>();

        // ---- Source state ----
        if (string.IsNullOrEmpty(_project.SourcePath) || !File.Exists(_project.SourcePath))
        {
            v.Add(new(ExportValidationKind.Blocking, "Source file is missing."));
            return v;
        }

        if (_media is null)
        {
            v.Add(new(ExportValidationKind.Blocking,
                "Media probe information is missing. Close and reopen the source file before exporting."));
            return v;
        }

        var fi = new FileInfo(_project.SourcePath);
        if (fi.Length == 0)
            v.Add(new(ExportValidationKind.Blocking, "Source file is empty."));
        // Size / duration are checked at sidecar-load time; here we only
        // re-check that the in-memory project's duration matches the
        // currently-probed source.
        if (_project.DurationUs != _media.DurationUs)
            v.Add(new(ExportValidationKind.Blocking,
                "Source duration has changed since the project was opened."));
        if (_media.PrimaryAudioIndex < 0 || _media.PrimaryAudio is null)
            v.Add(new(ExportValidationKind.Blocking,
                "No primary audio stream was found. Export currently requires one audio stream."));

        // ---- Segments / splits ----
        var kept = _project.Segments.Where(s => !s.IsExcluded).ToList();
        var excluded = _project.Segments.Where(s => s.IsExcluded).ToList();

        if (excluded.Count == _project.Segments.Count && _project.Segments.Count > 0)
            v.Add(new(ExportValidationKind.Blocking,
                "All segments are excluded - there would be nothing to export."));
        if (excluded.Count == 0 && _project.Segments.Count > 0)
            v.Add(new(ExportValidationKind.Blocking,
                "No segments are excluded - nothing would be removed."));

        foreach (var s in _project.Segments)
        {
            if (s.DurationUs <= 0)
            {
                v.Add(new(ExportValidationKind.Blocking,
                    $"Segment '{s.Label}' has zero (or negative) duration."));
                break;
            }
        }

        // Warning: any two adjacent splits within 1s but >0us apart.
        var sortedMarkerTimes = _project.Markers.Select(m => m.TimeUs).OrderBy(t => t).ToList();
        for (int i = 1; i < sortedMarkerTimes.Count; i++)
        {
            var gap = sortedMarkerTimes[i] - sortedMarkerTimes[i - 1];
            if (gap > 0 && gap < 1_000_000)
            {
                v.Add(new(ExportValidationKind.Warning,
                    "Two splits are less than 1 second apart - verify this is intended."));
                break;
            }
        }

        // ---- Output destination ----
        if (string.IsNullOrWhiteSpace(OutputFolder) || !Directory.Exists(OutputFolder))
            v.Add(new(ExportValidationKind.Blocking, "Output folder does not exist."));
        else if (_unavailableExportFolder is { } missing && string.Equals(OutputFolder, Path.GetDirectoryName(_project.SourcePath), StringComparison.OrdinalIgnoreCase))
            v.Add(new(ExportValidationKind.Warning,
                $"Your export folder {missing} is not available, so this export is set to save beside the recording."));

        if (string.IsNullOrWhiteSpace(OutputFilename))
            v.Add(new(ExportValidationKind.Blocking, "Output filename is required."));
        else if (!ExportNaming.IsValidFilename(OutputFilename))
            v.Add(new(ExportValidationKind.Blocking,
                "Output filename contains characters that are not allowed."));
        else if (!OutputFilename.EndsWith(SelectedFormat.Extension(), StringComparison.OrdinalIgnoreCase))
            v.Add(new(ExportValidationKind.Blocking,
                $"Output filename must end with '{SelectedFormat.Extension()}'."));

        if (!string.IsNullOrEmpty(FullOutputPath) && File.Exists(FullOutputPath))
        {
            if (OverwriteConfirmed)
                v.Add(new(ExportValidationKind.Warning,
                    "A file with this name already exists - exporting will overwrite it."));
            else
                v.Add(new(ExportValidationKind.Blocking,
                    "A file with this name already exists. Confirm overwrite to proceed."));
        }

        if (!string.IsNullOrEmpty(FullOutputPath)
            && string.Equals(Path.GetFullPath(FullOutputPath),
                             Path.GetFullPath(_project.SourcePath ?? ""),
                             StringComparison.OrdinalIgnoreCase))
        {
            v.Add(new(ExportValidationKind.Blocking,
                "Output path is identical to the source - refusing to overwrite the source recording."));
        }

        return v;
    }

    /// <summary>Materialize the plan. Caller should call Validate() first and
    /// only proceed if there are no blocking entries.</summary>
    public ExportPlan? BuildPlan()
    {
        if (_media is null) return null;
        if (_media.PrimaryAudioIndex < 0 || _media.PrimaryAudio is null) return null;
        if (string.IsNullOrEmpty(FullOutputPath)) return null;

        var kept = _project.Segments
            .Where(s => !s.IsExcluded)
            .OrderBy(s => s.StartUs)
            .ToList();
        var planSegments = kept.Select((s, index) =>
            new ExportSegment(index + 1, s.StartUs, s.EndUs, s.Label ?? $"Part {index + 1}"))
            .ToList();

        return new ExportPlan(
            SourcePath: _project.SourcePath ?? "",
            OutputPath: FullOutputPath,
            SourceDurationUs: _project.DurationUs,
            PrimaryAudioStreamIndex: _media.PrimaryAudioIndex,
            KeptSegments: planSegments,
            FrameRate: _project.FrameRate,
            PrimaryAudioCodec: _media.PrimaryAudio?.Codec ?? "",
            Fingerprint: _project.SourceFingerprint,
            Overwrite: OverwriteConfirmed,
            Format: SelectedFormat);
    }

    /// <summary>Run validation and refresh ValidationIssues for inline rendering.</summary>
    public void RefreshValidation()
    {
        ValidationIssues.Clear();
        foreach (var v in Validate()) ValidationIssues.Add(v);
    }

    // ---- Defaults ----
    private string DeriveDefaultFolder(string? sourcePath, string? exportFolder)
    {
        if (!string.IsNullOrWhiteSpace(exportFolder))
        {
            if (Directory.Exists(exportFolder)) return exportFolder;
            // An unplugged drive or a server that is off: say so now, not when the export fails.
            _unavailableExportFolder = exportFolder;
        }
        return string.IsNullOrEmpty(sourcePath) ? "" : Path.GetDirectoryName(sourcePath) ?? "";
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void Notify([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    private bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (Equals(field, value)) return false;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        return true;
    }
}
