using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using AdTrim.Models;
using AdTrim.Services;
using AdTrim.ViewModels;

namespace AdTrim.Views;

public partial class ExportView : System.Windows.Controls.UserControl, IDisposable
{
    private ExportDialogViewModel? _vm;

    public ExportPlan? AcceptedPlan { get; private set; }

    public Task? ExportTask { get; private set; }

    public ExportDialogOutcome Outcome { get; private set; } = ExportDialogOutcome.Cancelled;

    public bool ShouldDeleteSidecarAfterSuccess => _vm?.DeleteSidecarAfterExport ?? false;

    public bool IsExportInFlight { get; private set; }
    public Func<CancellationToken, Task<string?>>? AfterSuccessfulExportAsync { get; set; }
    /// <summary>Decides at the start whether the export adds the source comment, so its progress list shows that step only when it runs.</summary>
    public Func<ExportPlan, Task<SourceCommentChoice>>? ChooseSourceCommentAsync { get; set; }
    public SourceCommentChoice SourceComment { get; private set; }
    private AfterExportStep _afterExport;
    public string? SourceCommentNote { get; private set; }
    public bool SourceCommentFailed { get; set; }

    public event EventHandler? ExportFinished;

    private FfmpegRunner? _runner;
    private readonly CancellationTokenSource _detectionCts = new();
    private string? _preferredAcceleration;
    private IProgress<ExportProgress>? _externalProgress;
    private CancellationTokenSource? _exportCts;
    public event EventHandler? Closed;
    private bool _disposed;

    public ExportView()
    {
        InitializeComponent();
        Loaded += async (_, _) =>
        {
            // Asking for focus before the view is on screen fails, which left keys with the hidden editor.
            if (!IsKeyboardFocusWithin) Focus();
            await LoadOptionsAsync();
        };
        KeyDown += (_, e) => HandleKey(e);
    }

    /// <summary>Enter exports and Esc goes back. Also given keys pressed while focus is outside this view.</summary>
    public void HandleKey(System.Windows.Input.KeyEventArgs e)
    {
        // Enter on the setup screen exports, as the Export button does. A focused button or an open list
        // handles its own Enter first, and nothing restarts a finished export.
        if (e.Key == System.Windows.Input.Key.Enter && _vm is { IsConfiguring: true, ShowEvaluation: false } && !IsExportInFlight)
        {
            e.Handled = true;
            OnExport(this, new RoutedEventArgs());
            return;
        }
        if (e.Key != System.Windows.Input.Key.Escape || IsExportInFlight) return;
        Close();
        e.Handled = true;
    }

    public void Close()
    {
        if (IsExportInFlight || _disposed) return;
        Dispose();
        Closed?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _detectionCts.Cancel();
        _detectionCts.Dispose();
    }

    public async Task CancelAndWaitAsync()
    {
        _exportCts?.Cancel();
        while (IsExportInFlight) await Task.Delay(25);
    }

    public void Bind(MainViewModel project, MediaInfo? media, string? preferredAcceleration = null, ExportFormat format = ExportFormat.Mp4,
        bool deleteSidecarAfterExport = false, AfterExportStep plannedAfterExport = AfterExportStep.RecordExport,
        string? exportFolder = null, string? filenameTemplate = null)
    {
        _preferredAcceleration = preferredAcceleration;
        _vm = new ExportDialogViewModel(project, media, exportFolder, filenameTemplate)
        {
            SelectedFormat = ExportFormats.Normalize(format),
            DeleteSidecarAfterExport = deleteSidecarAfterExport,
            PlannedAfterExport = plannedAfterExport,
        };
        DataContext = _vm;
        _vm.RefreshValidation();
    }

    public void AttachExportRunner(FfmpegRunner runner, IProgress<ExportProgress> externalProgress)
    {
        _runner = runner;
        _externalProgress = externalProgress;
    }

    /// <summary>Shows the source-comment step under way and how far the whole operation is.</summary>
    public void ReportSourceCommentProgress(SourceCommentProgress p)
        => _vm?.UpdateProgress(new(ExportPhase.RecordingExport, 0, 0, p.Fraction, 0.99,
            p.Restoring ? "Restoring the original source file" : "Adding the export comment to the source file",
            Detail: string.IsNullOrEmpty(p.Step) ? null : p.Step));

    public Task FormatSaveTask { get; private set; } = Task.CompletedTask;
    public Task SidecarPreferenceSaveTask { get; private set; } = Task.CompletedTask;

    private async void OnDeleteSidecarChanged(object sender, RoutedEventArgs e)
    {
        if (_vm is null || !IsLoaded || IsExportInFlight) return;
        SidecarPreferenceSaveTask = UserPreferences.SaveDeleteSidecarAfterExportAsync(DeleteSidecarCheckBox.IsChecked == true);
        try { await SidecarPreferenceSaveTask; }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        { _vm.ValidationIssues.Add(new(ExportValidationKind.Warning, "The sidecar deletion preference could not be remembered. " + ex.Message)); }
    }

    private async void OnFormatChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (_vm is null || !IsLoaded || FormatSelector.SelectedItem is not ExportFormat format || IsExportInFlight) return;
        FormatSaveTask = UserPreferences.SaveExportFormatAsync(format);
        try { await FormatSaveTask; }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        { _vm.ValidationIssues.Add(new(ExportValidationKind.Warning, "The export format could not be remembered. " + ex.Message)); }
    }

    private void OnCancel(object sender, RoutedEventArgs e)
    {
        Outcome = ExportDialogOutcome.Cancelled;
        Close();
    }

    private void OnBrowseFolder(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFolderDialog
        {
            InitialDirectory = _vm?.OutputFolder ?? "",
        };
        if (dlg.ShowDialog(Window.GetWindow(this)) == true && _vm is not null)
        {
            _vm.OutputFolder = dlg.FolderName;
            _vm.RefreshValidation();
        }
    }

    private async void OnExport(object sender, RoutedEventArgs e)
    {
        if (_vm is null) { Outcome = ExportDialogOutcome.Cancelled; Close(); return; }
        if (!_vm.CanCheckHardware || IsExportInFlight) return;

        _vm.RefreshDefaultOutputFilename();
        _vm.RefreshValidation();
        var blocking = _vm.ValidationIssues.Where(i => i.Kind == ExportValidationKind.Blocking).ToList();

        // Single-click overwrite acknowledgement: if the *only* blocker is the
        // file-exists rule, flip OverwriteConfirmed and re-validate. Button
        // text already reads "Export & overwrite" via OutputFileExists, so the
        // user has seen the warning before clicking.
        if (blocking.Count == 1
            && blocking[0].Message.StartsWith("A file with this name", StringComparison.Ordinal)
            && !_vm.OverwriteConfirmed)
        {
            _vm.OverwriteConfirmed = true;
            _vm.RefreshValidation();
            blocking = _vm.ValidationIssues.Where(i => i.Kind == ExportValidationKind.Blocking).ToList();
        }

        if (blocking.Count > 0) return;   // inline banner already showing

        AcceptedPlan = _vm.BuildPlan();
        if (AcceptedPlan is null || _runner is null)
        {
            // Should not happen - MainWindow attaches the runner before showing the dialog.
            Outcome = ExportDialogOutcome.Cancelled;
            Close();
            return;
        }

        await StartExportAsync();
    }

    private async Task StartExportAsync()
    {
        if (_vm is null || _runner is null || AcceptedPlan is null || IsExportInFlight) return;

        string? issue;
        // Comparing with open recordings and other exports opens the files, which can fail.
        try { issue = Application.Current is App app ? app.ReserveExport(this, AcceptedPlan) : null; }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or ExportException)
        { issue = "The output file could not be checked: " + ex.Message; }
        if (issue is not null)
        {
            _vm.ValidationIssues.Add(new(ExportValidationKind.Blocking, issue));
            return;
        }
        _vm.ShowEvaluation = false;
        _exportCts = new CancellationTokenSource();

        var dialogProgress = new Progress<ExportProgress>(p =>
        {
            _vm.UpdateProgress(p);
            _externalProgress?.Report(p);
        });

        IsExportInFlight = true;
        ExportTask = BeginAndRunExportAsync(dialogProgress, _exportCts.Token);
        try
        {
            await ExportTask;
            SourceCommentNote = null;
            SourceCommentFailed = false;
            if (AfterSuccessfulExportAsync is not null)
            {
                _vm.UpdateProgress(new(ExportPhase.RecordingExport, 0, 0, 0, 0.99, "Recording the successful export..."));
                try { SourceCommentNote = await AfterSuccessfulExportAsync(_exportCts.Token); }
                catch (Exception ex) { SourceCommentFailed = true; SourceCommentNote = "Source comment was not added: " + ex.Message; }
            }
            _vm.MarkComplete(SourceCommentNote);
            Outcome = ExportDialogOutcome.Completed;
            var (stitch, comment, record) = _vm.MeasuredRates(afterStepSucceeded: !SourceCommentFailed);
            _ = ExportTimings.LearnAsync(stitch, comment, record);
        }
        catch (OperationCanceledException)
        {
            _vm.MarkCancelled();
            Outcome = ExportDialogOutcome.Cancelled;
        }
        catch (Exception ex)
        {
            _vm.MarkFailed(ex.Message);
            Outcome = ExportDialogOutcome.Failed;
        }
        finally
        {
            if (Application.Current is App currentApp) currentApp.ReleaseExport(this);
            IsExportInFlight = false;
            _exportCts.Dispose();
            _exportCts = null;
            ExportFinished?.Invoke(this, EventArgs.Empty);
        }
    }

    private async Task LoadOptionsAsync()
    {
        if (_vm is null || _runner is null) return;
        try
        {
            await _vm.LoadOptionsAsync(new HardwareEncoderDetection(_runner, UserPreferences.DataDirectory),
                _preferredAcceleration, _detectionCts.Token);
            _preferredAcceleration = null;
        }
        catch (OperationCanceledException) { }
    }

    private ExportTimings? _timings;

    private async Task BeginAndRunExportAsync(IProgress<ExportProgress> progress, CancellationToken ct)
    {
        try { SourceComment = ChooseSourceCommentAsync is null ? default : await ChooseSourceCommentAsync(AcceptedPlan!); }
        catch (Exception ex) { SourceComment = new(false, "Source comment was not added: " + ex.Message); }
        _afterExport = AfterSuccessfulExportAsync is null ? AfterExportStep.None
            : SourceComment.Add ? AfterExportStep.SourceComment : AfterExportStep.RecordExport;
        _timings = await ExportTimings.LoadAsync();
        ct.ThrowIfCancellationRequested();
        _vm!.BeginExport(AcceptedPlan!, _afterExport, SourceComment.Rewrites, _timings);
        await RunExportWithRecoveryAsync(progress, ct);
    }

    private async Task RunExportWithRecoveryAsync(IProgress<ExportProgress> progress, CancellationToken ct)
    {
        var vm = _vm!;
        var detector = new HardwareEncoderDetection(_runner!, UserPreferences.DataDirectory);
        if (vm.SelectedAcceleration.Id == "automatic")
        {
            progress.Report(new(ExportPhase.Planning, 0, 0, 0, 0, "Evaluating export options..."));
            await vm.CheckHardwareAsync(detector, null, false, ct);
            if (vm.Evaluation is { Preferred: null, SoftwareMilliseconds: null })
                throw new ExportException("No encoder passed evaluation. Choose Software to export without it, or use Evaluate options for details.");
        }
        // An encoder picked to get past a failure is for this export. The saved choice stays as it was.
        var chosen = vm.SelectedAcceleration;
        try
        {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await new ExportService(_runner!, vm.CreateEncoder()).RunExportAsync(AcceptedPlan!, progress, ct);
                return;
            }
            catch (HardwareExportException ex)
            {
                ct.ThrowIfCancellationRequested();
                progress.Report(new(ExportPhase.Restarting, 0, 0, 0, 0, "Encoder failed. Evaluating available options..."));
                await vm.CheckHardwareAsync(detector, null, true, ct);
                ct.ThrowIfCancellationRequested();
                var choice = new EncoderOptionsDialog(vm.Evaluation!, ex.Message) { Owner = Window.GetWindow(this) };
                if (choice.ShowDialog() != true || choice.SelectedOption is null)
                    throw new OperationCanceledException("Export restart cancelled.");
                vm.SelectedAcceleration = vm.AccelerationOptions.FirstOrDefault(o => o.Id == choice.SelectedOption.Id) ?? choice.SelectedOption;
                vm.BeginExport(AcceptedPlan!, _afterExport, SourceComment.Rewrites, _timings);
            }
        }
        }
        finally { vm.SelectedAcceleration = vm.AccelerationOptions.FirstOrDefault(o => o.Id == chosen.Id) ?? chosen; }
    }

    private async void OnRecheckHardware(object sender, RoutedEventArgs e)
    {
        if (_vm is null || _runner is null || !_vm.IsConfiguring || IsExportInFlight || !_vm.CanCheckHardware) return;
        try
        {
            var ct = _detectionCts.Token;
            ShowEvaluationResults();
            await _vm.CheckHardwareAsync(new HardwareEncoderDetection(_runner, UserPreferences.DataDirectory),
                null, true, ct);
            ct.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) { }
    }
    private void OnShowEvaluation(object sender, RoutedEventArgs e)
    {
        if (_vm?.CanOpenResults == true) ShowEvaluationResults();
    }
    private void ShowEvaluationResults()
    {
        _vm!.ShowEvaluation = true;

    }
    private void OnHideEvaluation(object sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        _vm.ShowEvaluation = false;
    }
    private void OnCancelExport(object sender, RoutedEventArgs e)
    {
        _exportCts?.Cancel();
        // The OnExport await will resolve to OperationCanceledException, which
        // flips VM into Cancelled mode and shows the Close button. Don't close
        // here - leave the terminal state visible so the user knows it stopped.
    }

    private void OnOpenVideo(object sender, RoutedEventArgs e) => OpenResult(false);
    private void OnOpenFolder(object sender, RoutedEventArgs e) => OpenResult(true);
    private void OpenResult(bool folder)
    {
        if (_vm?.IsCompleted != true || AcceptedPlan is null) return;
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                folder ? System.IO.Path.GetDirectoryName(AcceptedPlan.OutputPath)! : AcceptedPlan.OutputPath) { UseShellExecute = true });
        }
        catch (Exception ex)
        { MessageBox.Show(Window.GetWindow(this), ex.Message, "Could not open export", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    private void OnCloseTerminal(object sender, RoutedEventArgs e)
    {
        Close();
    }
}

public enum ExportDialogOutcome
{
    Cancelled,
    Completed,
    Failed,
}
