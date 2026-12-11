using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using AdTrim;
using AdTrim.Commands;
using AdTrim.ViewModels;
using AdTrim.Models;
using AdTrim.Services;
using AdTrim.Controls;
using System.Runtime.InteropServices;

internal static partial class Program
{
    private static async Task WaitForExportSetupAsync(MainWindow window)
    {
        for (int i = 0; i < 250; i++)
        {
            if (((ContentControl)window.FindName("ExportHost")).Content is AdTrim.Views.ExportView { IsLoaded: true, DataContext: ExportDialogViewModel }) return;
            await Task.Delay(20);
        }
        throw new InvalidOperationException("Export setup did not open.");
    }

    [STAThread]
    private static int Main(string[] args)
    {
        int result = 1;
        try { result = RunMode(args); }
        catch (Exception ex) { Console.Error.WriteLine(ex); }
        result = CleanUpOwnedFixtures(result);
        // Everything is reported and cleaned up. On some runs the native player's teardown at process
        // exit never returned (no window, idle threads), which left callers waiting for good.
        Console.Out.Flush();
        Console.Error.Flush();
        TerminateProcess(GetCurrentProcess(), (uint)result);
        return result;
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")] private static extern IntPtr GetCurrentProcess();
    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool TerminateProcess(IntPtr process, uint exitCode);

    private static int RunMode(string[] args)
    {
        if (args.Length == 1 && args[0] == "--updates") return RunUpdateInstallSmoke();
        if (args.Length == 2 && args[0] == "--window-state") return RunWindowStateSmoke(args[1]);
        if (args.Length == 2 && args[0] == "--mixed-dpi") return RunMixedDpiSmoke(args[1]);
        if (args.Length == 1 && args[0] == "--lifecycle") return RunLifecycleSmoke();
        if (args.Length == 1 && args[0] == "--open-recovery") return RunOpenRecoverySmoke();
        if (args.Length == 2 && args[0] == "--check-sidecar-preference")
            return UserPreferences.LoadAsync().GetAwaiter().GetResult().DeleteSidecarAfterExport == bool.Parse(args[1]) ? 0 : 1;
        if (args.Length == 3 && args[0] == "--website") return CaptureWebsite(args[1], args[2]);
        if (args.Length == 4 && args[0] == "--website") return CaptureWebsite(args[1], args[2], args[3]);
        if (args.Length == 1 && args[0] == "--ts") return RunTransportStreamSmoke();
        if (args.Length == 1 && args[0] == "--source-comments") return RunSourceCommentSmoke();
        if (args.Length == 1 && args[0] == "--long-path") return RunLongPathSmoke();
        if (args.Length > 1) throw new ArgumentException("Pass no arguments to generate a fixture, or one disposable fixture path.");
        var source = args.Length == 0 ? PrepareFixture().GetAwaiter().GetResult() : Path.GetFullPath(args[0]);
        var directory = Path.Combine(Path.GetDirectoryName(source)!, "smoke-state");
        Directory.CreateDirectory(directory);
        Environment.SetEnvironmentVariable("ADTRIM_DATA_DIR", directory);
        File.WriteAllText(Path.Combine(directory, "preferences.json"),
            System.Text.Json.JsonSerializer.Serialize(new { OutputFolder = directory, AddSourceExportComment = false }));
        var hash = SHA256.HashData(File.ReadAllBytes(source));
        var app = new App();
        app.InitializeComponent();
        using var updateKey = RSA.Create(3072);
        var updateFeed = new UpdateFeed(1, 1, DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1),
            "1.2.0", "Update notification smoke test.", []);
        var updateBytes = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(updateFeed,
            new System.Text.Json.JsonSerializerOptions { PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase });
        var updateSignature = updateKey.SignData(updateBytes, HashAlgorithmName.SHA256, RSASignaturePadding.Pss);
        var updateHandler = new SmokeUpdateHandler(updateBytes, updateSignature);
        var updateService = new UpdateService(directory, updateKey.ExportSubjectPublicKeyInfoPem(),
            new System.Net.Http.HttpClient(updateHandler), installed: "1.1.0");
        typeof(App).GetField("_updates", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(app, updateService);
        // The harness owns its windows; do not join the installed app's single-instance lifecycle.
        app.Startup -= (StartupEventHandler)Delegate.CreateDelegate(typeof(StartupEventHandler), app,
            typeof(App).GetMethod("OnStartup", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)!);
        var window = new MainWindow(source) { ShowActivated = false, ShowInTaskbar = false, Opacity = 0 };
        int result = 1;
        window.Show();
        window.Dispatcher.BeginInvoke(new Action(async () =>
        {
            try
            {
                app.SetAutomaticUpdates(false);
                await (Task)Invoke(app, "CheckUpdatesAtStartupAsync", window, CancellationToken.None)!;
                Require(updateHandler.Requests == 0, "Installer opt-out prevents all startup update requests");
                await updateService.CheckAsync();
                Require(updateHandler.Requests == 2, "Manual update checking remains available when automatic checks are off");
                app.SetAutomaticUpdates(true);
                var delayedCheck = (Task)Invoke(app, "CheckUpdatesAtStartupAsync", window, CancellationToken.None)!;
                app.SetAutomaticUpdates(false);
                await delayedCheck;
                Require(updateHandler.Requests == 2, "Turning checks off cancels the pending startup check");
                app.SetAutomaticUpdates(true);
                Require(updateService.Error is null && updateService.Notice is not null, "Signed update reaches the UI without a live network request");
                Require(((Button)window.FindName("UpdateStatusButton")).Visibility == Visibility.Visible,
                    "Available update has a persistent status-bar link");
                Require(((System.Windows.Shapes.Ellipse)window.FindName("UpdateHelpDot")).Visibility == Visibility.Visible,
                    "Help has an update indicator");
                Require(((MenuItem)window.FindName("CheckUpdatesMenu")).Header.ToString()!.Contains("1.2.0"),
                    "Help identifies the available version");
                ((Button)window.FindName("VersionButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                for (int i = 0; i < 100 && !app.Windows.OfType<AdTrim.Views.UpdateDialog>().Any(w => w.IsVisible); i++) await Task.Delay(20);
                var fromVersion = app.Windows.OfType<AdTrim.Views.UpdateDialog>().SingleOrDefault(w => w.IsVisible);
                Require(fromVersion is not null, "Clicking the version number opens the AdTrim updates window");
                fromVersion!.Close();
                for (int i = 0; i < 100 && app.Windows.OfType<AdTrim.Views.UpdateDialog>().Any(); i++) await Task.Delay(20);
                var about = new AdTrim.Views.AboutDialog { Owner = window, ShowActivated = false, ShowInTaskbar = false };
                about.Show();
                about.UpdateLayout();
                var closeButton = (Button)about.FindName("TitleCloseButton");
                var closeBounds = closeButton.TransformToAncestor(about).TransformBounds(new Rect(closeButton.RenderSize));
                Require(Math.Abs(closeBounds.Top) < 0.1 && Math.Abs(closeBounds.Right - about.ActualWidth) < 0.1,
                    "Dialog close button reaches the top and right window edges");
                var closeBackground = (Border)closeButton.Template.FindName("Bd", closeButton);
                Require(closeBackground.CornerRadius.TopRight == 10 && closeBackground.CornerRadius.TopLeft == 0,
                    "Dialog close background follows the rounded top-right corner");
                closeBackground.Background = new SolidColorBrush(Color.FromRgb(232, 17, 35));
                Capture(about, Path.Combine(directory, "about.png"));
                var escape = new System.Windows.Input.KeyEventArgs(System.Windows.Input.Keyboard.PrimaryDevice,
                    PresentationSource.FromVisual(about), 0, System.Windows.Input.Key.Escape)
                    { RoutedEvent = System.Windows.Input.Keyboard.PreviewKeyDownEvent };
                about.RaiseEvent(escape);
                Require(escape.Handled && !about.IsVisible, "Escape closes About");
                foreach (var importance in new[] { "regular", "security", "urgent" })
                {
                    var notice = new UpdateNotice("1.2.0", importance,
                        importance == "regular" ? "Clearer export details and improvements to reviewing your edits."
                        : "This update fixes a vulnerability in video processing. Updating is recommended before opening videos from unfamiliar sources.",
                        importance == "regular" ? [] : ["sample-advisory"]);
                    var update = new AdTrim.Views.UpdateDialog(notice, reminder: importance != "regular")
                        { Owner = window, ShowActivated = false, ShowInTaskbar = false };
                    update.Show();
                    update.UpdateLayout();
                    Require(((TextBlock)update.FindName("Heading")).Text == notice.Title, "Update importance is prominent");
                    Require(((TextBlock)update.FindName("Versions")).Text.Contains("1.2.0"), "Security update version remains visible");
                    var action = (Button)update.FindName("ReleaseButton");
                    Require(action.TransformToAncestor(update).TransformBounds(new Rect(action.RenderSize)).Bottom <= update.ActualHeight,
                        "Update actions fit inside dialog");
                    Capture(update, Path.Combine(directory, "update-" + importance + ".png"));
                    update.Close();
                }
                var emptyView = new AdTrim.Views.EmptyStateView();
                var dropBox = (Grid)((Grid)emptyView.Content).Children[0];
                foreach (double height in new[] { 480.0, 630.0, 1000.0 })
                {
                    emptyView.Measure(new Size(1280, height));
                    emptyView.Arrange(new Rect(0, 0, 1280, height));
                    emptyView.UpdateLayout();
                    var bounds = dropBox.TransformToAncestor(emptyView).TransformBounds(new Rect(dropBox.RenderSize));
                    Require(bounds.Top >= 40 && bounds.Bottom <= height - 40 && dropBox.ActualHeight <= 600,
                        "Welcome drop box fits available height with margins at " + height);
                    Require(Math.Abs(dropBox.ActualHeight - Math.Min(600, height - 80)) < 1,
                        "Welcome drop box grows to its original maximum height");
                }
                var earlyVm = new MainViewModel { DurationUs = 12_000_000 };
                var earlyTimeline = new TimelineView { DataContext = earlyVm };
                earlyVm.PlayheadUs = 1_000_000;
                Require(((Canvas)earlyTimeline.FindName("PlayheadCanvas")).Children
                    .OfType<System.Windows.Shapes.Rectangle>().All(line => line.Height >= 0),
                    "Playback updates before layout cannot produce a negative height");
                earlyTimeline.DataContext = null;
                await window.Ready.WaitAsync(TimeSpan.FromSeconds(20));
                var vm = (MainViewModel)window.DataContext;
                for (int i = 0; i < 250 && (!vm.IsFileLoaded || vm.IsBusy); i++) await Task.Delay(20);
                Require(window.Ready.IsCompletedSuccessfully && vm.IsFileLoaded && !vm.IsBusy, "Launch-file startup completes");
                Require(WindowPreferences(window).NewFileMarkerSource == NewFileMarkerSource.Imported,
                    "New recordings default to imported markers");
                Require(!((MenuItem)window.FindName("UseOriginalImportedMarkersMenuItem")).IsEnabled,
                    "Imported marker action is disabled when a recording has no chapters");
                var markersButton = (Button)window.FindName("MarkersButton");
                Require(window.FindName("MarkerSetLabel") is null && ButtonText(markersButton) == "Markers ▾",
                    "Marker-set button names the source without an Edited suffix: " + ButtonText(markersButton));
                var mainMenu = (Menu)window.FindName("MainMenu");
                var fileMenu = (MenuItem)mainMenu.Items[0];
                var toolsMenu = mainMenu.Items.OfType<MenuItem>().Single(item => item.Header?.ToString() == "_Tools");
                Require(fileMenu.Items.OfType<MenuItem>().All(item => item.Header?.ToString() is not ("Markers" or "Starting markers for new files")),
                    "Marker sources moved out of the File menu");
                toolsMenu.IsSubmenuOpen = true;
                window.UpdateLayout();
                var markersMenu = (MenuItem)window.FindName("AdBreakDetectionMenu");
                markersMenu.ApplyTemplate();
                markersMenu.IsSubmenuOpen = true;
                window.UpdateLayout();
                var markersPopup = (Popup)markersMenu.Template.FindName("PART_Popup", markersMenu);
                var suggestionsMenu = markersMenu.Items.OfType<MenuItem>().Single(item => item.Header?.ToString() == "AdTrim suggested markers");
                Require(markersPopup.IsOpen && markersMenu.Items.OfType<MenuItem>().Select(item => item.Header?.ToString()).SequenceEqual(
                        ["Revert to original imported markers", "AdTrim suggested markers", "Delete all markings"])
                    && suggestionsMenu.Items.Count == 2,
                    $"Tools > Ad break detection opens its marker-source actions (submenu={markersMenu.IsSubmenuOpen}, popup={markersPopup.IsOpen}, items={markersMenu.Items.Count})");
                var analyzeItem = (MenuItem)window.FindName("AnalyzeAdBreaksMenuItem");
                Require(analyzeItem.Header?.ToString() == (vm.HasAdTrimAnalysis ? "Analyze ad breaks again" : "Analyze ad breaks"),
                    "The Analyze menu item names what it will do: " + analyzeItem.Header);
                // While busy, marker actions wait, but Settings (with the starting-markers preference) stays reachable.
                vm.IsBusy = true;
                window.UpdateLayout();
                Require(toolsMenu.IsEnabled && markersMenu.IsEnabled && ((MenuItem)window.FindName("SettingsMenuItem")).IsEnabled
                    && !suggestionsMenu.IsEnabled && !((MenuItem)window.FindName("UseOriginalImportedMarkersMenuItem")).IsEnabled
                    && !markersMenu.Items.OfType<MenuItem>().Single(item => item.Header?.ToString() == "Delete all markings").IsEnabled,
                    "Busy disables marker actions but keeps the starting-markers preference reachable");
                vm.IsBusy = false;
                markersMenu.IsSubmenuOpen = false;
                toolsMenu.IsSubmenuOpen = false;
                ((Button)window.FindName("MarkersButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                window.UpdateLayout();
                var markersButtonMenu = (ContextMenu)window.FindName("MarkersPopup");
                Require(markersButtonMenu.IsOpen && !toolsMenu.IsSubmenuOpen && markersButtonMenu.Items.Count == 2
                    && markersButtonMenu.Items.OfType<MenuItem>().Select(item => item.Header?.ToString()).SequenceEqual(
                        ["Revert to original imported markers", "Revert to original AdTrim suggested markers"]),
                    "Marker-set button opens the same Revert actions as the menu (analysis has its own button), not the Tools menu");
                markersButtonMenu.IsOpen = false;
                Require(((Button)window.FindName("ClearAllMarkingsButton")).IsEnabled,
                    "Delete all markings has its own toolbar button");
                await CheckSettingsWindow(window, vm, directory);
                var beforeAnalysis = ReplaceMarkerSetCommand.Capture(vm);
                var analysisKey = new MarkerSuggestionStore().Key(vm.SourcePath!, vm.SourceFingerprint!);
                var cancelledAnalysis = window.Test.AnalyzeCommercialsAsync(vm, analysisKey, CancellationToken.None);
                window.UpdateLayout();
                var cancelButton = (Button)window.FindName("CancelCommercialAnalysisButton");
                var analysisToolbar = (FrameworkElement)window.FindName("TimelineToolbar");
                Require(((FrameworkElement)window.FindName("AnalysisPanel")).IsVisible && cancelButton.IsVisible && cancelButton.IsEnabled
                    && analysisToolbar.IsVisible && !analysisToolbar.IsEnabled
                    && !((FrameworkElement)window.FindName("StatusOverridePanel")).IsVisible
                    && !string.IsNullOrEmpty(((TextBlock)window.FindName("AnalysisStageText")).Text)
                    && ((System.Windows.Documents.Run)window.FindName("AnalysisTimeLeftText")).Text == ""
                    && window.TaskbarItemInfo?.ProgressState is System.Windows.Shell.TaskbarItemProgressState.Normal,
                    "During analysis the progress shows once, over the timeline, with taskbar progress and a clickable Cancel");
                var percentText = (TextBlock)window.FindName("AnalysisPercentText");
                var stageText = (TextBlock)window.FindName("AnalysisStageText");
                var timeLeftLine = ((System.Windows.Documents.Run)window.FindName("AnalysisTimeLeftText")).Parent as TextBlock;
                Require(ButtonText(cancelButton) == "Cancel analysis"
                    && percentText.TranslatePoint(new Point(percentText.ActualWidth, 0), stageText).X <= 0
                    && percentText.FontSize >= 2.5 * stageText.FontSize
                    && cancelButton.TranslatePoint(new Point(), timeLeftLine!).Y - timeLeftLine!.ActualHeight is >= 16 and <= 24,
                    "Large percentage sits left of the step text; Cancel analysis is on its own line 16-24 px below the time left");
                var frosted = new[] { analysisToolbar, (FrameworkElement)window.FindName("TimelineScroll") };
                Require(frosted.All(element => element.Effect is System.Windows.Media.Effects.BlurEffect),
                    "Toolbar and timeline are frosted while analysis runs");
                cancelButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Require(await cancelledAnalysis is null && !vm.IsBusy && vm.CurrentMarkerSetId() == beforeAnalysis.ContentId(),
                    "Cancel analysis leaves existing splits and exclusions intact");
                var completedAnalysis = await window.Test.AnalyzeCommercialsAsync(vm, analysisKey, CancellationToken.None);
                Require(completedAnalysis is { Splits.Count: 0 } && vm.CurrentMarkerSetId() == beforeAnalysis.ContentId(),
                    "Analyzing ad-free disposable media does not mutate the editor: " + vm.Banner);
                Require(vm.Banner is { Kind: StatusKind.Success } finished && finished.Title.StartsWith("Ad-break analysis finished in ")
                    && finished.Body.StartsWith("Found 0 ad breaks and 0 uncertain red markers.")
                    && window.TaskbarItemInfo?.ProgressState is System.Windows.Shell.TaskbarItemProgressState.None,
                    "A finished analysis summarizes its result and clears taskbar progress: " + vm.Banner);
                Require(new[] { "TimelineToolbar", "TimelineScroll" }.All(name => ((FrameworkElement)window.FindName(name)).Effect is null),
                    "Frosting clears when analysis finishes");
                string? Left(double seconds, double done) => MainWindow.TestSurface.TimeLeftText(TimeSpan.FromSeconds(seconds), done, 1 - done);
                Require(Left(4, .5) is null && Left(30, .01) is null && Left(30, .5) == "Less than a minute left"
                    && Left(60, .25) == "About 3 min left",
                    "Time left waits for a stable rate, then rounds up to whole minutes");
                window.UpdateLayout();
                var analyzeButton = (Button)window.FindName("AnalyzeAdBreaksButton");
                Require(vm.HasAdTrimAnalysis && analyzeButton.Content is StackPanel labels
                    && labels.Children.OfType<TextBlock>().Single(x => x.IsVisible).Text == "Analyze ad breaks again",
                    "After an analysis the toolbar offers Analyze ad breaks again");
                // The discard question comes before any analysis work; declining runs nothing.
                var realAsk = window.Test.AskDiscardEdits;
                bool? busyWhenAsked = null;
                window.Test.AskDiscardEdits = (_, _) => { busyWhenAsked = vm.IsBusy; return false; };
                var editedBefore = vm.CurrentMarkerSetId();
                if (vm.IsTimelineEdited)
                {
                    bool analysisStarted = false;
                    System.ComponentModel.PropertyChangedEventHandler watch = (_, args) =>
                    { if (args.PropertyName == nameof(MainViewModel.IsAnalyzingCommercials) && vm.IsAnalyzingCommercials) analysisStarted = true; };
                    vm.PropertyChanged += watch;
                    analyzeButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await Task.Delay(300);
                    vm.PropertyChanged -= watch;
                    Require(busyWhenAsked == false && !analysisStarted && vm.CurrentMarkerSetId() == editedBefore,
                        "Analyze again asks before analyzing, and Cancel keeps the edits without running analysis");
                }
                window.Test.AskDiscardEdits = realAsk;
                window.Test.SetCollapsed(vm, true);
                window.Test.ApplyMarkerSet(vm, completedAnalysis!, "Analyze ad breaks", false);
                Require(!vm.IsCollapsed && vm.Segments.Count == 1 && !vm.Segments[0].IsExcluded,
                    "Applying suggestions leaves stale collapsed playback and includes unclassified video");
                Require(ButtonText(markersButton) == "AdTrim suggested markers ▾",
                    "Marker-set button names AdTrim suggested markers once they are applied: " + ButtonText(markersButton));
                vm.CommandStack.Undo();
                Require(vm.CurrentMarkerSetId() == beforeAnalysis.ContentId(), "Undo restores the complete previous edit after analysis");
                // A suggested break loads excluded by default and as an unedited set; turning the setting off
                // reaches this open window and loads the same suggestion included.
                var oneBreak = MarkerSetController.FromAnalysis(new CommercialDetectionResult(
                    [new CommercialBreakProposal(vm.DurationUs / 3, 2 * vm.DurationUs / 3, Confidence.High, false, "smoke", Confidence.High)]),
                    vm.DurationUs);
                Require(window.Test.Preferences.ExcludeSuggestedBreaks, "Automatically exclude suggested ad breaks is on by default");
                window.Test.ApplyMarkerSet(vm, oneBreak, "Analyze ad breaks", false);
                Require(vm.Segments.Count == 3 && !vm.Segments[0].IsExcluded && vm.Segments[1].IsExcluded && !vm.Segments[2].IsExcluded
                    && !vm.IsTimelineEdited && vm.StatusOverride?.Contains("Ad breaks are excluded") == true,
                    "Suggested breaks load excluded, unedited, and the status says so: " + vm.StatusOverride);
                vm.CommandStack.Undo();
                await window.Test.ChangeSettingsAsync(p => p with { ExcludeSuggestedBreaks = false });
                window.Test.ApplyMarkerSet(vm, oneBreak, "Analyze ad breaks", false);
                Require(vm.Segments.Count == 3 && vm.Segments.All(segment => !segment.IsExcluded) && !vm.IsTimelineEdited,
                    "With the setting off, suggested breaks load included");
                vm.CommandStack.Undo();
                await window.Test.ChangeSettingsAsync(p => p with { ExcludeSuggestedBreaks = true });
                Require(vm.CurrentMarkerSetId() == beforeAnalysis.ContentId(), "Undo restores the edit after loading suggested breaks");
                vm.IsExportScreen = true;
                window.UpdateLayout();
                Require(!suggestionsMenu.IsEnabled && !((MenuItem)window.FindName("UseOriginalImportedMarkersMenuItem")).IsEnabled
                    && !markersMenu.Items.OfType<MenuItem>().Single(item => item.Header?.ToString() == "Delete all markings").IsEnabled
                    && !((Button)window.FindName("MarkersButton")).IsEnabled,
                    "Marker replacement is unavailable during export");
                window.Test.UseAdTrimSuggestions();
                Require(vm.CurrentMarkerSetId() == beforeAnalysis.ContentId(), "Export also blocks marker handler invocation");
                vm.IsExportScreen = false;

                await CheckMultipleWindows(app, window, source, directory);
                await CheckStartingMarkers(app, source, directory);
                Require(vm.IsFileLoaded && vm.Markers.Count == 4, "Fixture and sidecar loaded");
                var loadedSource = vm.SourcePath;
                vm.SourcePath = null;
                window.UpdateLayout();
                Require(!((MenuItem)window.FindName("ExportMenuItem")).IsEnabled, "Export menu is disabled without a source video");
                window.Test.Export();
                Require(window.Test.ActiveExport is null,
                    "Shared export handler cannot open an empty export dialog");
                vm.SourcePath = loadedSource;
                window.UpdateLayout();
                Require(((MenuItem)window.FindName("ExportMenuItem")).IsEnabled, "Export menu re-enables when a video is loaded");
                await CheckFramePair(window, vm);
                Require(vm.Segments[1].IsExcluded, "Exclusion restored");
                foreach (var resetName in new[] { "ResetZoomButton", "StatusResetZoomButton" })
                {
                    vm.ZoomFactor = 4;
                    ((Button)window.FindName(resetName)).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Require(vm.ZoomFactor == 1, resetName + " restores the full timeline in one click");
                }
                vm.SelectMarker(vm.Markers[1]);
                for (int toggle = 0; toggle < 2; toggle++)
                {
                    var key = new System.Windows.Input.KeyEventArgs(System.Windows.Input.Keyboard.PrimaryDevice,
                        PresentationSource.FromVisual(window), 0, System.Windows.Input.Key.P)
                        { RoutedEvent = System.Windows.Input.Keyboard.PreviewKeyDownEvent };
                    window.Test.PreviewKeyDown(key);
                    Require(key.Handled && vm.IsCollapsed == (toggle == 0),
                        $"P toggles collapsed scenes even with a split selected (handled={key.Handled}, collapsed={vm.IsCollapsed}, busy={vm.IsBusy}, modifiers={System.Windows.Input.Keyboard.Modifiers}, focus={System.Windows.Input.Keyboard.FocusedElement?.GetType().Name})");
                    foreach (var boundaryKey in new[] { System.Windows.Input.Key.End, System.Windows.Input.Key.Home })
                    {
                        var boundaryEvent = new System.Windows.Input.KeyEventArgs(System.Windows.Input.Keyboard.PrimaryDevice,
                            PresentationSource.FromVisual(window), 0, boundaryKey)
                            { RoutedEvent = System.Windows.Input.Keyboard.PreviewKeyDownEvent };
                        window.Test.PreviewKeyDown(boundaryEvent);
                        long expectedPosition = boundaryKey == System.Windows.Input.Key.Home ? 0 : vm.TimelineDurationUs;
                        Require(boundaryEvent.Handled && vm.TimelinePositionUs == expectedPosition,
                            boundaryKey + " reaches the timeline boundary in " + (vm.IsCollapsed ? "collapsed" : "full") + " view");
                    }
                }
                if (vm.IsCollapsed) window.Test.SetCollapsed(vm, false);
                window.Test.SelectAllMarkers();
                int internalMarkers = vm.Markers.Count(m => !m.IsBookend);
                Require(vm.SelectedMarkerCount == internalMarkers
                    && vm.SelectionKind == (internalMarkers > 1 ? SelectionKind.Markers : SelectionKind.Marker),
                    "Select all markers selects every marker except the bookends");
                if (internalMarkers > 1)
                {
                    var times = vm.Markers.Select(m => m.TimeUs).ToList();
                    var moveKey = new System.Windows.Input.KeyEventArgs(System.Windows.Input.Keyboard.PrimaryDevice,
                        PresentationSource.FromVisual(window), 0, System.Windows.Input.Key.M)
                        { RoutedEvent = System.Windows.Input.Keyboard.PreviewKeyDownEvent };
                    window.Test.PreviewKeyDown(moveKey);
                    Require(moveKey.Handled && vm.Markers.Select(m => m.TimeUs).SequenceEqual(times)
                        && vm.StatusOverride?.Contains("single marker") == true,
                        "M does nothing but explain itself when several markers are selected");
                    var deleteKey = new System.Windows.Input.KeyEventArgs(System.Windows.Input.Keyboard.PrimaryDevice,
                        PresentationSource.FromVisual(window), 0, System.Windows.Input.Key.Delete)
                        { RoutedEvent = System.Windows.Input.Keyboard.PreviewKeyDownEvent };
                    window.Test.PreviewKeyDown(deleteKey);
                    Require(deleteKey.Handled && vm.Markers.All(m => m.IsBookend) && vm.SelectionKind == SelectionKind.None,
                        "Del deletes exactly the selected markers");
                    vm.CommandStack.Undo();
                    Require(vm.Markers.Select(m => m.TimeUs).SequenceEqual(times), "One undo restores all deleted markers");
                }
                vm.ClearSelection();
                System.Windows.Input.KeyEventArgs Press(System.Windows.Input.Key k)
                {
                    var args = new System.Windows.Input.KeyEventArgs(System.Windows.Input.Keyboard.PrimaryDevice,
                        PresentationSource.FromVisual(window), 0, k) { RoutedEvent = System.Windows.Input.Keyboard.PreviewKeyDownEvent };
                    window.Test.PreviewKeyDown(args);
                    return args;
                }
                // Alt+arrows (handler invoked directly: modifiers cannot be simulated here).
                var internalSorted = vm.Markers.Where(m => !m.IsBookend).OrderBy(m => m.TimeUs).ToList();
                if (internalSorted.Count > 0)
                {
                    window.Test.SeekTo(vm, 0L, true);
                    window.Test.JumpToMarker(vm, 1);
                    Require(vm.SelectedMarker == internalSorted[0] && vm.PlayheadUs == internalSorted[0].TimeUs,
                        "Next marker selects and goes to the first marker after the playhead");
                    window.Test.JumpToMarker(vm, -1);
                    Require(vm.SelectedMarker == internalSorted[0] && vm.StatusOverride?.Contains("No marker before") == true,
                        "Previous marker explains when there is none");
                }
                // Ctrl+Alt+A: only markers in the zoomed, scrolled-to part of the timeline.
                if (internalSorted.Count > 1)
                {
                    vm.ZoomFactor = 32;
                    window.UpdateLayout();
                    var scroll = (ScrollViewer)window.FindName("TimelineScroll");
                    var timelineWidth = ((FrameworkElement)window.FindName("Timeline")).ActualWidth;
                    // Centre the first marker so at least one marker is on screen and others are not.
                    scroll.ScrollToHorizontalOffset(timelineWidth * internalSorted[0].TimeUs / (double)vm.DurationUs - scroll.ViewportWidth / 2);
                    window.UpdateLayout();
                    window.Test.SelectVisibleMarkers();
                    var (visibleFrom, visibleTo) = window.Test.VisibleTimelineRange(vm);
                    var expected = internalSorted.Where(m => m.TimeUs >= visibleFrom && m.TimeUs <= visibleTo).ToList();
                    Require(expected.Count > 0 && expected.Count < internalSorted.Count && vm.SelectedMarkers.SequenceEqual(expected),
                        $"Select visible markers selects only markers on screen ({expected.Count} of {internalSorted.Count})");
                    window.UpdateLayout();   // the scrollbar settles in the pass after the scroll
                    var timelineView = (FrameworkElement)window.FindName("Timeline");
                    var waveformLane = (FrameworkElement)timelineView.FindName("WaveformCanvas");
                    var waveformBottom = waveformLane.TransformToAncestor(scroll).TransformBounds(new Rect(waveformLane.RenderSize)).Bottom;
                    Require(scroll.ComputedHorizontalScrollBarVisibility == Visibility.Visible && waveformBottom <= scroll.ViewportHeight + 0.5,
                        $"Zoom scrollbar leaves the whole waveform visible (bottom {waveformBottom:0.#}, viewport {scroll.ViewportHeight:0.#}, bar {scroll.ComputedHorizontalScrollBarVisibility}, timeline {timelineView.ActualHeight:0.#})");
                    vm.ClearSelection();
                    vm.ZoomFactor = 1;
                    window.UpdateLayout();
                }
                // J / K / L shuttle.
                var player = window.Test.PreviewAfter;
                window.Test.SeekTo(vm, vm.DurationUs / 2, true);
                await Task.Delay(400);
                Require(Press(System.Windows.Input.Key.L).Handled && vm.StatusOverride?.StartsWith("Playing 1") == true, "L plays forward");
                for (int i = 0; i < 100 && !player.IsPlaying; i++) await Task.Delay(20);
                Require(player.IsPlaying, "L starts playback");
                Press(System.Windows.Input.Key.L);
                Require(vm.StatusOverride?.StartsWith("Playing 2") == true, "Pressing L again doubles the speed");
                Press(System.Windows.Input.Key.K);
                for (int i = 0; i < 100 && player.IsPlaying; i++) await Task.Delay(20);
                Require(!player.IsPlaying && vm.StatusOverride == "Paused.", "K pauses");
                long beforeRewind = vm.PlayheadUs;
                Require(Press(System.Windows.Input.Key.J).Handled, "J starts rewinding");
                await Task.Delay(600);
                Press(System.Windows.Input.Key.K);
                long afterRewind = vm.PlayheadUs;
                await Task.Delay(300);
                Require(afterRewind < beforeRewind && vm.PlayheadUs == afterRewind, $"J rewinds the playhead and K stops it (before {beforeRewind}, at K {afterRewind}, after {vm.PlayheadUs})");
                // F1 shortcut list (modal: closed as soon as it appears).
                // Poll until the dialog is visible; one idle callback can run before it is shown.
                bool listShown = false;
                int attempts = 0;
                void CloseListWhenShown()
                {
                    var list = app.Windows.OfType<AdTrim.Views.ShortcutsDialog>().SingleOrDefault();
                    if (list is { IsVisible: true } || ++attempts >= 200)
                    {
                        listShown = list is { IsVisible: true };
                        list?.Close();
                        return;
                    }
                    _ = window.Dispatcher.BeginInvoke(CloseListWhenShown, DispatcherPriority.ApplicationIdle);
                }
                _ = window.Dispatcher.BeginInvoke(CloseListWhenShown, DispatcherPriority.ApplicationIdle);
                Require(Press(System.Windows.Input.Key.F1).Handled && listShown, "F1 shows the keyboard shortcut list");
                await Task.Delay(250);
                RequireSubtitlesDisabled(window);
                var savedBounds = vm.Markers.Select(m => m.TimeUs).ToArray();
                var expectedDuration = vm.ExpectedOutputDurationUs;
                var timeline = window.FindName("Timeline") as FrameworkElement;
                window.Width = 1280; window.Height = 720; window.UpdateLayout();
                Require(timeline is { ActualHeight: > 0 }, "Timeline fits short window");
                Capture(window, Path.Combine(directory, "edit.png"));
                CheckSegmentToolbar(window, vm, directory);
                CheckNearbyReviewButtons();
                const string chapterName = "Opening = café; #1 \\ intro";
                _ = window.Dispatcher.BeginInvoke(new Action(() =>
                {
                    var dialog = app.Windows.OfType<AdTrim.Views.RenameSegmentDialog>().Single();
                    var name = (TextBox)dialog.FindName("NameBox");
                    var accept = (Button)dialog.FindName("RenameButton");
                    name.Text = "  ";
                    Require(!accept.IsEnabled, "Rename rejects blank names");
                    name.Text = chapterName;
                    accept.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                }), DispatcherPriority.ApplicationIdle);
                window.Test.ToggleCollapsed();
                var band = ((Canvas)((TimelineView)timeline!).FindName("SegmentLayer")).Children.OfType<SegmentBand>().First();
                band.RaiseEvent(new System.Windows.Input.MouseButtonEventArgs(System.Windows.Input.Mouse.PrimaryDevice,
                    Environment.TickCount, System.Windows.Input.MouseButton.Right) { RoutedEvent = UIElement.MouseRightButtonUpEvent });
                var segmentMenu = band.ContextMenu!;
                Require(segmentMenu.IsOpen, "Right-click opens segment actions instead of background actions");
                segmentMenu.IsOpen = false;
                ((MenuItem)segmentMenu.Items[0]).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                Require(vm.IsCollapsed && segmentMenu.Items.Count == 1, "Preview menu allows rename without boundary-edit actions");
                Require(vm.Segments[0].Label == chapterName && vm.IsDirty, "Preview context menu renames the segment");
                vm.CommandStack.Undo();
                Require(vm.Segments[0].Label != chapterName, "Preview rename supports undo");
                vm.CommandStack.Redo();
                Require(vm.Segments[0].Label == chapterName, "Preview rename supports redo");
                window.Test.ToggleCollapsed();
                // Right-click selects the split, which redraws the lane; the button-up must still open the
                // split's own menu, not the background's "Add split here".
                vm.ClearSelection();
                var lane = (Canvas)((TimelineView)timeline!).FindName("MarkerLane");
                var target = vm.Markers.First(m => !m.IsBookend);
                lane.Children.OfType<SplitMarker>().Single(x => x.Tag == target).RaiseEvent(new System.Windows.Input.MouseButtonEventArgs(
                    System.Windows.Input.Mouse.PrimaryDevice, Environment.TickCount, System.Windows.Input.MouseButton.Right)
                    { RoutedEvent = UIElement.MouseRightButtonDownEvent });
                window.UpdateLayout();
                var redrawn = lane.Children.OfType<SplitMarker>().Single(x => x.Tag == target);
                var rightUp = new System.Windows.Input.MouseButtonEventArgs(System.Windows.Input.Mouse.PrimaryDevice, Environment.TickCount,
                    System.Windows.Input.MouseButton.Right) { RoutedEvent = UIElement.MouseRightButtonUpEvent };
                redrawn.RaiseEvent(rightUp);
                var splitMenu = redrawn.ContextMenu!;
                Require(target.IsSelected && rightUp.Handled && splitMenu.IsOpen
                    && splitMenu.Items.OfType<MenuItem>().Any(item => item.Header?.ToString() == "Refine this split"),
                    "Right-clicking a split selects it and opens its own menu with Refine, not the background menu");
                splitMenu.IsOpen = false;
                vm.ClearSelection();
                vm.CommandStack.Execute(new RenameSegmentCommand(vm, vm.Segments[2], "Final scene"));
                window.Test.ToggleCollapsed();
                await Task.Delay(300);
                Require(vm.IsCollapsed, "Collapsed mode enabled");
                RequireSubtitlesDisabled(window);
                Capture(window, Path.Combine(directory, "collapsed.png"));
                Require(vm.TimelineDurationUs == expectedDuration, "Kept duration displayed");
                Require(((System.Windows.Controls.Primitives.ToggleButton)window.FindName("CollapseToggle")).IsChecked == true, "Visible toggle agrees");
                var reviewCut = ((Canvas)((TimelineView)timeline!).FindName("MarkerLane")).Children.OfType<Button>().Single();
                Require(System.Windows.Automation.AutomationProperties.GetName(reviewCut) == "Review this split",
                    "Review icon has an accessible action name");
                reviewCut.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Require(vm.IsCollapsed && vm.TimelinePositionUs == 2_000_000,
                    "Review starts two kept seconds before the cut without expanding the timeline");
                await Task.Delay(600);
                Require(vm.TimelinePositionUs > 2_000_000, "Review starts playback from paused state");
                reviewCut.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Require(vm.TimelinePositionUs == 2_000_000, "Review restarts the lead-in during playback");
                await Task.Delay(2600);
                Require(vm.IsCollapsed && vm.PlayheadUs >= 8_000_000 && vm.TimelinePositionUs > 4_000_000,
                    "Review continues across the excluded scene into kept footage");
                window.Test.PlayPauseBoth();
                window.Test.SeekTo(vm, vm.Markers[2].TimeUs, true);
                window.Test.PreviousSplit();
                Require(vm.TimelinePositionUs == 0, "Previous split moves backward across a collapsed join");
                window.Test.ToggleCollapsed();
                await Task.Delay(200);
                Require(!vm.IsCollapsed && savedBounds.SequenceEqual(vm.Markers.Select(m => m.TimeUs)), "Toggle preserves cuts");
                vm.CommandStack.Execute(new MoveSplitCommand(vm, vm.Markers[1], vm.Markers[1].TimeUs, vm.Markers[1].TimeUs + 100_000));
                Require(vm.Segments[1].IsExcluded, "Moved exclusion survives");
                var save = window.Test.SaveProjectAsync(vm);
                Require(await save && !vm.IsDirty && vm.SaveStatus == "Saved", "Save completes truthfully");
                vm.CommandStack.Undo();
                Require(await window.Test.SaveProjectAsync(vm), "Undo saved: " + vm.Banner?.Body);
                vm.CommandStack.Execute(new ToggleConfirmedCommand(vm.Markers[1]));
                var pending = window.Test.SaveProjectAsync(vm);
                vm.CommandStack.Execute(new ToggleConfirmedCommand(vm.Markers[2]));
                Require(await pending && vm.IsDirty, "An older save cannot clear newer edits");
                Require(await window.Test.SaveProjectAsync(vm), "Newer edits saved");
                vm.CommandStack.Undo();
                vm.CommandStack.Undo();
                for (int i = 0; i < 10; i++) window.Test.ToggleCollapsed();
                await Task.Delay(300);
                Require(!vm.IsCollapsed && vm.PlayheadUs >= 0 && vm.PlayheadUs <= vm.DurationUs, "Rapid toggling stays in sync");
                window.Test.ToggleCollapsed();
                window.Test.CloseProject();
                for (int i = 0; i < 100 && vm.SourcePath is not null; i++) await Task.Delay(20);
                Require(vm.SourcePath is null, "Close flushes pending changes");
                await window.OpenFileAsync(source);
                vm = (MainViewModel)window.DataContext;
                Require(!vm.IsCollapsed && ((System.Windows.Controls.Primitives.ToggleButton)window.FindName("CollapseToggle")).IsChecked == false,
                    "Closing collapsed playback restores Edit view on reopen");
                Require(!vm.Markers[1].Confirmed && !vm.Markers[2].Confirmed, "Reopen restores final saved decisions");
                Require(vm.Segments[0].Label == chapterName && vm.Segments[2].Label == "Final scene",
                    "Reopen restores first and later chapter names");
                var runner = new FfmpegRunner();
                var media = await new MediaProbeService(runner).ProbeAsync(source);
                var exportVm = new ExportDialogViewModel(vm, media) { OutputFolder = directory, OutputFilename = "renamed.mp4" };
                var protectionVm = new ExportDialogViewModel(vm, media)
                {
                    OutputFolder = Path.GetDirectoryName(source)!, OutputFilename = Path.GetFileName(source), OverwriteConfirmed = true,
                };
                Require(protectionVm.Validate().Any(v => v.Kind == ExportValidationKind.Blocking && v.Message.Contains("source recording")),
                    "Source overwrite stays blocked even with overwrite confirmation");
                window.Test.Export();
                await WaitForExportSetupAsync(window);
                var folderDialog = (AdTrim.Views.ExportView)((ContentControl)window.FindName("ExportHost")).Content;
                var folderVm = (ExportDialogViewModel)folderDialog.DataContext;
                folderVm.ShowEvaluation = true;
                var evaluation = (TextBox)folderDialog.FindName("EvaluationOutput");
                evaluation.Text = "Graphics card\n1.29s - Passed\n\nSoftware\n1.76s - Passed";
                foreach (var size in new[] { new Size(2560, 1390), new Size(1280, 720) })
                {
                    window.Width = size.Width;
                    window.Height = size.Height;
                    window.UpdateLayout();
                    Require(evaluation.GetRectFromCharacterIndex(0).Top < 5,
                        $"Evaluation results start at the top at {size}");
                    Capture(window, Path.Combine(directory, $"evaluation-{size.Width}.png"));
                }
                window.Width = 1280;
                window.Height = 720;
                folderVm.ShowEvaluation = false;
                Require(folderVm.OutputFolder == Path.GetDirectoryName(source), "Export ignores the previous recording's saved destination");
                var firstSuggestedName = folderVm.OutputFilename;
                Require(firstSuggestedName.EndsWith(" [AdTrim].mp4"), "Default export identifies the edited copy without a timestamp");
                var firstSuggestedPath = folderVm.FullOutputPath;
                File.WriteAllText(firstSuggestedPath, "existing export");
                folderVm.RefreshDefaultOutputFilename();
                Require(folderVm.OutputFilename.EndsWith(" [AdTrim 2].mp4") && !folderVm.OverwriteConfirmed,
                    "A file created after opening export gets a new suggested name rather than overwrite permission");
                Require(File.ReadAllText(firstSuggestedPath) == "existing export", "Choosing a new export name leaves the existing file untouched");
                folderVm.OutputFolder = directory;
                Require(folderVm.OutputFilename == firstSuggestedName, "Suggested names are resolved against the selected destination");
                folderVm.OutputFilename = "my-custom-export.mp4";
                folderVm.OutputFolder = Path.GetDirectoryName(source)!;
                folderVm.RefreshDefaultOutputFilename();
                Require(folderVm.OutputFilename == "my-custom-export.mp4", "Folder changes and export preparation preserve a manually chosen filename");
                folderVm.OutputFolder = directory;
                folderDialog.Close();
                window.Test.Export();
                await WaitForExportSetupAsync(window);
                folderDialog = (AdTrim.Views.ExportView)((ContentControl)window.FindName("ExportHost")).Content;
                Require(((ExportDialogViewModel)folderDialog.DataContext).OutputFolder == Path.GetDirectoryName(source),
                    "Every new export dialog defaults to the current recording's folder");
                Require(vm.IsExportScreen && !vm.CanEdit && !vm.CanInteract, "Export screen disables editor commands");
                var savedSelection = vm.SelectionKind;
                var savedMarker = vm.SelectedMarker;
                var savedSegment = vm.SelectedSegment;
                var savedZoom = vm.ZoomFactor;
                var savedPosition = vm.PlayheadUs;
                window.Test.FitTimeline();
                Require(vm.ZoomFactor == savedZoom, "Export screen blocks timeline commands outside the hidden editor");
                window.UpdateLayout();
                Capture(window, Path.Combine(directory, "export-page-setup.png"));
                folderVm = (ExportDialogViewModel)folderDialog.DataContext;
                for (int i = 0; i < 250 && !folderVm.CanCheckHardware; i++) await Task.Delay(20);
                Require(folderVm.CanCheckHardware, "Export options finish listing before the test starts exporting");
                folderVm.SelectedAcceleration = ExportAccelerationOption.Software;
                folderVm.OutputFolder = directory;
                folderVm.OutputFilename = "page-export.mp4";
                // Enter exports as the Export button does, even with focus on nothing in the export screen,
                // as it was when the screen asked for focus before it was shown.
                System.Windows.Input.Keyboard.ClearFocus();
                var enter = new System.Windows.Input.KeyEventArgs(System.Windows.Input.Keyboard.PrimaryDevice,
                    PresentationSource.FromVisual(window), 0, System.Windows.Input.Key.Enter)
                    { RoutedEvent = System.Windows.Input.Keyboard.KeyDownEvent };
                window.RaiseEvent(enter);
                Require(folderDialog.IsExportInFlight && folderDialog.ExportTask is not null, "Enter on the setup screen starts an export inside the recording window, wherever focus is");
                folderDialog.Close();
                Require(vm.IsExportScreen, "A running export cannot be detached from its recording window");
                window.UpdateLayout();
                Capture(window, Path.Combine(directory, "export-page-progress.png"));
                await folderDialog.ExportTask!;
                for (int i = 0; i < 100 && folderDialog.IsExportInFlight; i++) await Task.Delay(20);
                Require(folderVm.IsCompleted, "Embedded export reaches completion");
                var enterAgain = new System.Windows.Input.KeyEventArgs(System.Windows.Input.Keyboard.PrimaryDevice,
                    PresentationSource.FromVisual(folderDialog), 0, System.Windows.Input.Key.Enter)
                    { RoutedEvent = System.Windows.Input.Keyboard.KeyDownEvent };
                folderDialog.RaiseEvent(enterAgain);
                Require(!folderDialog.IsExportInFlight && folderVm.IsCompleted, "Enter after an export finishes does not start it again");
                folderDialog.Close();
                Require(!vm.IsExportScreen && vm.ZoomFactor == savedZoom && vm.PlayheadUs == savedPosition,
                    "Back to editing restores timeline position and zoom");
                Require(vm.SelectionKind == savedSelection && vm.SelectedMarker == savedMarker && vm.SelectedSegment == savedSegment,
                    "Back to editing preserves the selected boundary or segment");
                await CheckConcurrentExports(app, window, directory);
                var plan = exportVm.BuildPlan()!;
                var progressDialog = new AdTrim.Views.ExportView();
                progressDialog.Bind(vm, media, "software");
                var progressVm = (ExportDialogViewModel)progressDialog.DataContext;
                progressVm.BeginExport(plan, AfterExportStep.SourceComment);
                var finalRows = progressVm.Parts.Skip(plan.KeptSegments.Count).ToList();
                Require(finalRows.Select(p => p.Label).SequenceEqual(new[] { "Stitch parts", "Check the video", "Add comment to source file" })
                    && finalRows.All(p => p.TimeRange == "" && p.IsQueued),
                    "Rows after the parts name every remaining step in order without repeating the output filename");
                Require(progressVm.Parts.All(p => p.Index != ExportPartItem.EvaluateIndex), "Export has no evaluation step until tests actually start");
                progressVm.BeginEncoderEvaluation();
                Require(progressVm.Parts[0].Index == -1 && progressVm.Parts[0].IsInProgress,
                    "Encoder evaluation appears first and active before encoding");
                progressVm.CompleteEncoderEvaluation(true);
                progressVm.UpdateProgress(new(ExportPhase.EncodingSegment, 1, plan.KeptSegments.Count, 0.1, 0.1, "Encoding"));
                Require(progressVm.Parts[0].IsDone && progressVm.Parts.First(p => p.Index == 1).IsInProgress,
                    "Evaluation row does not shift encoding progress to the wrong part");
                progressVm.BeginExport(plan);
                progressVm.BeginEncoderEvaluation();
                progressVm.MarkCancelled();
                Require(progressVm.Parts[0].IsFailed, "Cancellation stops the active evaluation row");
                progressVm.BeginExport(plan, AfterExportStep.SourceComment);
                var progressHost = ShowExportForTest(progressDialog, window);
                var stitchRow = progressVm.Parts.First(p => p.Index == ExportPartItem.StitchIndex);
                progressVm.UpdateProgress(new(ExportPhase.EncodingSegment, 1, 2, 1, 0.95, "Encoding"));
                progressVm.UpdateProgress(new(ExportPhase.Concatenating, 2, 2, 0, 0.95, "Preparing parts…"));
                Require(progressVm.RemainingFormatted == "" && progressVm.ProgressDialValue == progressVm.ProgressPercent && progressVm.ProgressPercent > 0,
                    "Stitching preparation discards the encoding estimate and the dial keeps showing overall progress");
                progressVm.UpdateProgress(new(ExportPhase.Concatenating, 2, 2, 0.5, 0.965, "Stitching parts…", RemainingSeconds: 30));
                var stitchEstimate = progressVm.RemainingFormatted;
                await Task.Delay(2200);
                await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Background);
                Require(stitchRow.Percent == 0.5 && progressVm.RemainingFormatted != stitchEstimate,
                    $"Measured stitching progress drives its own countdown between callbacks ({stitchEstimate} -> {progressVm.RemainingFormatted}, {stitchRow.Percent})");
                progressVm.UpdateProgress(new(ExportPhase.Finalizing, 2, 2, 1, 0.98, "Finalizing MP4…"));
                Require(progressVm.RemainingFormatted == "" && progressVm.ProgressDialValue == progressVm.ProgressPercent
                    && progressVm.TimeHeadline == "Finalizing video…", "MP4 finalization never shows a stale countdown, and the dial keeps showing overall progress");
                progressDialog.UpdateLayout();
                Capture(progressDialog, Path.Combine(directory, "finalizing-mp4.png"));
                var beforeComment = progressVm.ProgressPercent;
                progressDialog.ReportSourceCommentProgress(new(false, "", 0));
                var commentRow = progressVm.Parts.Last();
                Require(progressVm.CurrentPartHeading == "Adding the export comment to the source file"
                    && progressVm.ProgressPercent >= beforeComment && progressVm.ProgressPercent < 1
                    && progressVm.TimeHeadline == "Finishing up…" && commentRow.IsInProgress
                    && progressVm.Parts.Where(p => p != commentRow).All(p => p.IsDone),
                    "The source-comment step names itself and is the one row still running");
                await Task.Delay(1100);
                progressDialog.ReportSourceCommentProgress(new(false, SourceCommentService.CheckingStep, 0.25));
                Require(progressVm.ProgressLine == "Checking the copy · 25%" && commentRow.Percent == 0.25
                    && progressVm.ProgressPercent >= beforeComment && progressVm.ProgressPercent < 1
                    && progressVm.RemainingFormatted.EndsWith("remaining") && progressVm.TimeHeadline == progressVm.RemainingFormatted,
                    $"Source-comment progress names its step and moves with its own estimate ({progressVm.ProgressLine}; {progressVm.TimeHeadline})");
                progressDialog.UpdateLayout();
                Capture(progressDialog, Path.Combine(directory, "source-comment-progress.png"));
                progressDialog.ReportSourceCommentProgress(new(true, SourceCommentService.RestoringStep, 0.1));
                Require(progressVm.CurrentPartHeading == "Restoring the original source file" && progressVm.ProgressLine == "Restoring the original file · 10%"
                    && progressVm.TimeHeadline == "Finishing up…",
                    $"A rollback says so and starts its own estimate ({progressVm.CurrentPartHeading}; {progressVm.TimeHeadline})");
                progressVm.BeginExport(plan);
                Require(progressVm.ExportMethodLabel == "Choosing automatically...", "Automatic export does not claim a device before selection");
                foreach (var encoder in new[] { "AMD Radeon RX 9060 XT (hardware H.264)", "Software (H.264)" })
                {
                    progressVm.UpdateProgress(new(ExportPhase.EncodingSegment, 1, 2, 0, 0, "Encoding", encoder));
                    progressDialog.UpdateLayout();
                    var expectedMethod = encoder.StartsWith("Software") ? "Processor · Software" : "Graphics card · AMD Radeon RX 9060 XT";
                    var methodValue = (TextBlock)progressDialog.FindName("ExportMethodValue");
                    var destinationDetails = (Grid)progressDialog.FindName("ExportDestinationDetails");
                    Require(methodValue.Parent == destinationDetails && Grid.GetRow(methodValue) == 2, "Export method shares the destination information bar");
                    Require(methodValue.Text == expectedMethod, "Export method identifies the actual encoder in plain language");
                    Require(methodValue.ActualHeight < 30, "Export method stays a compact single row");
                    var details = (Border)progressDialog.FindName("ProgressDetails");
                    Require(details.Visibility == Visibility.Visible, "Export details are always visible");
                    Require(((System.Windows.Shapes.Path)progressDialog.FindName("ProgressDial")).Data is not null,
                        "Progress dial has valid geometry at zero progress");
                    Capture(progressDialog, Path.Combine(directory, encoder.StartsWith("Software") ? "export-software.png" : "export-hardware.png"));
                }
                var detailsPanel = (Border)progressDialog.FindName("ProgressDetails");
                var collapsedHeight = progressDialog.ActualHeight;
                progressVm.UpdateProgress(new(ExportPhase.EncodingSegment, 1, 2, 0.71, 0.04, "Encoding"));
                progressDialog.UpdateLayout();
                Require(progressVm.CurrentPartHeading.Contains(plan.KeptSegments[0].PartTitle), "Current part uses its actual chapter title");
                Require(progressVm.ProgressPercentText == "4%", "Dial shows total progress rather than current part progress");
                var headline = (TextBlock)progressDialog.FindName("TimeHeadline");
                Require(((SolidColorBrush)headline.Foreground).Color == ((SolidColorBrush)progressDialog.FindResource("Text.Primary")).Color,
                    "Primary progress text remains readable on the dark background");
                Capture(progressDialog, Path.Combine(directory, "quiet-focus.png"));


                double? progressWidth = null;
                foreach (int count in new[] { 1, 12, 100 })
                {
                    progressVm.Parts.Clear();
                    for (int i = 0; i < count; i++) progressVm.Parts.Add(new ExportPartItem { Label = i % 2 == 0 ? $"Commercial {i + 1}" : "A very long chapter name that should fit without touching the source times", TimeRange = "1:23:18.55 → 1:34:42.71" });
                    progressDialog.UpdateLayout();
                    var scroll = (ScrollViewer)progressDialog.FindName("PartsScrollViewer");
                    var footer = (FrameworkElement)progressDialog.FindName("ProgressFooter");
                    var bounds = footer.TransformToAncestor(progressDialog).TransformBounds(new Rect(footer.RenderSize));
                    Require(scroll.ViewportHeight > 0 && bounds.Bottom <= progressDialog.ActualHeight && bounds.Top > 0,
                        $"Export footer stays visible with {count} parts");
                    Require(progressDialog.ActualHeight <= progressDialog.MaxHeight + 1,
                        "Progress window stays within its monitor height cap");
                    Require(Math.Abs(progressDialog.ActualHeight - collapsedHeight) < 2, "Opening details preserves the progress window height");
                    var mainPanel = (Grid)progressDialog.FindName("ProgressMainPanel");
                    progressWidth ??= mainPanel.ActualWidth;
                    Require(mainPanel.ActualWidth >= 420 && Math.Abs(mainPanel.ActualWidth - progressWidth.Value) < 2,
                        "Progress panel keeps its readable width while the parts list grows");
                    if (count == 100)
                    {

                        Require(scroll.ScrollableHeight > 0, "Long export parts list scrolls within available height");
                        var destination = (Grid)progressDialog.FindName("ExportDestinationDetails");
                        var destinationTop = destination.TransformToAncestor(progressDialog).Transform(new Point()).Y;
                        scroll.ScrollToBottom();
                        progressDialog.UpdateLayout();
                        Require(scroll.VerticalOffset > 0, "Final export parts can be reached by scrolling");
                        var title = (TextBlock)progressDialog.FindName("ProgressDetailsTitle");
                        Require(title.IsVisible, "Details title remains outside the scroll body");
                        Require(Math.Abs(destination.TransformToAncestor(progressDialog).Transform(new Point()).Y - destinationTop) < 1,
                            "Destination and encoder stay in view while the parts list scrolls");
                    }
                }
                ((ScrollViewer)progressDialog.FindName("PartsScrollViewer")).ScrollToTop();
                progressDialog.UpdateLayout();
                var rows = (ItemsControl)progressDialog.FindName("ExportPartsList");
                var row = (ContentPresenter)rows.ItemContainerGenerator.ContainerFromIndex(1);
                var rowName = (TextBlock)row.ContentTemplate.FindName("PartName", row);
                var rowRange = (TextBlock)row.ContentTemplate.FindName("PartRange", row);
                var nameBounds = rowName.TransformToAncestor(row).TransformBounds(new Rect(rowName.RenderSize));
                var rangeBounds = rowRange.TransformToAncestor(row).TransformBounds(new Rect(rowRange.RenderSize));
                Require(rangeBounds.Left - nameBounds.Right >= 16 && rowName.ActualWidth >= 140,
                    $"Long chapter names retain readable width and a clear gap before source times (gap {rangeBounds.Left - nameBounds.Right:F0}, name {rowName.ActualWidth:F0}, range {rowRange.ActualWidth:F0}, row {row.ActualWidth:F0})");
                Capture(progressDialog, Path.Combine(directory, "quiet-focus-details.png"));
                var compactSummary = (TextBlock)progressDialog.FindName("PartsSummaryText");
                Require(compactSummary.Text.Contains("parts kept ·") && !compactSummary.Text.Contains("final video"),
                    "Compact summary shows counts without repeating the final duration");
                foreach (var size in new[] { new Size(1280, 540), new Size(1280, 900), new Size(1920, 1000) })
                {
                    progressHost.Width = size.Width;
                    progressHost.Height = size.Height;
                    progressHost.UpdateLayout();
                    var scroll = (ScrollViewer)progressDialog.FindName("PartsScrollViewer");
                    var footer = (FrameworkElement)progressDialog.FindName("ProgressFooter");
                    var footerBounds = footer.TransformToAncestor(progressDialog).TransformBounds(new Rect(footer.RenderSize));
                    Require(footerBounds.Bottom <= progressDialog.ActualHeight && scroll.ViewportHeight > 100,
                        "Export page keeps actions visible and details scrollable at " + size);
                }
                Capture(progressDialog, Path.Combine(directory, "quiet-focus-resized.png"));
                progressVm.MarkComplete();
                progressDialog.UpdateLayout();
                Require(progressVm.ProgressPercentText == "100%" && progressVm.TimeHeadline == "Your video is ready", "Completion replaces the time estimate and fills the dial");
                Capture(progressDialog, Path.Combine(directory, "quiet-focus-complete.png"));
                progressVm.MarkFailed("Synthetic export failure");
                progressDialog.UpdateLayout();
                Require(progressVm.TimeHeadline == "Export could not finish", "Failure cannot retain a misleading time estimate");
                Capture(progressDialog, Path.Combine(directory, "quiet-focus-failed.png"));
                progressVm.MarkCancelled();
                Require(progressVm.TimeHeadline == "Export cancelled", "Cancellation has its own clear terminal label");
                progressVm.UpdateProgress(new(ExportPhase.Cleanup, 0, 0, 0, 0, "Temporary files remain; cleanup will retry."));
                progressDialog.UpdateLayout();
                var cleanupNotice = (TextBlock)progressDialog.FindName("CleanupWarningText");
                Require(cleanupNotice.IsVisible && cleanupNotice.Text.Contains("retry"), "Cleanup warning remains visible after cancellation");
                progressDialog.Close();
                Require(plan.KeptSegments.Select(s => s.PartTitle).SequenceEqual(new[] { chapterName, "Final scene" }),
                    "Export plan retains names and omits excluded chapters");
                var exportEvents = new System.Collections.Concurrent.ConcurrentQueue<ExportProgress>();
                await new ExportService(runner, new AdTrim.Encoders.LibX264EncoderStrategy()).RunExportAsync(plan,
                    new ImmediateExportProgress(exportEvents.Enqueue));
                Require(exportEvents.Any(p => p.Phase == ExportPhase.Finalizing),
                    "Real faststart pass reports an explicit finalization phase");
                var finalizationIndex = Array.FindIndex(exportEvents.ToArray(), p => p.Phase == ExportPhase.Finalizing);
                Require(!exportEvents.Skip(finalizationIndex + 1).Any(p => p.Phase == ExportPhase.Concatenating),
                    "Delayed mux progress cannot restore a countdown after finalization starts");
                var muxTimes = new System.Collections.Concurrent.ConcurrentQueue<string>();
                var measuredMux = await runner.RunFfmpegAsync(new[] { "-v", "error", "-readrate", "5",
                    "-i", plan.OutputPath, "-c", "copy", "-progress", "pipe:1", "-stats_period", "0.2",
                    "-movflags", "+faststart", Path.Combine(directory, "measured-mux.mp4") }, line =>
                    { if (line.StartsWith("out_time_us=", StringComparison.Ordinal)) muxTimes.Enqueue(line); });
                Require(measuredMux.Success && muxTimes.Distinct().Count() > 1,
                    "Stream-copy muxing emits continuing measurable progress when the operation lasts long enough");
                var cleanupRegistry = Path.Combine(UserPreferences.DataDirectory, "export-cleanup");
                Require(!Directory.EnumerateFiles(cleanupRegistry, "record.json", SearchOption.AllDirectories).Any(),
                    "Successful exports remove their temporary workspace records");
                using (var cancelExport = new CancellationTokenSource())
                {
                    bool encoded = false;
                    var cancelledPlan = plan with { OutputPath = Path.Combine(directory, "cancelled.mp4") };
                    try
                    {
                        await new ExportService(runner, new AdTrim.Encoders.LibX264EncoderStrategy()).RunExportAsync(cancelledPlan,
                            new ImmediateExportProgress(p =>
                            {
                                if (p.Phase == ExportPhase.EncodingSegment && p.SegmentPercent > 0)
                                { encoded = true; cancelExport.Cancel(); }
                            }), cancelExport.Token);
                        throw new InvalidOperationException("Expected cancellation during encoding");
                    }
                    catch (OperationCanceledException) when (cancelExport.IsCancellationRequested) { }
                    Require(encoded && !File.Exists(cancelledPlan.OutputPath), "Cancelling real encoding does not publish a partial output");
                    Require(!Directory.EnumerateFiles(cleanupRegistry, "record.json", SearchOption.AllDirectories).Any(),
                        "Cancellation cleans temporary video and its recovery record");
                    Require(!Directory.EnumerateFiles(directory, ".adtrim-*.mp4").Any(), "Cancellation leaves no staging video");
                }
                var chapters = await runner.RunFfprobeAsync(new[] { "-v", "error", "-show_chapters", "-of", "json", plan.OutputPath });
                using var chapterJson = System.Text.Json.JsonDocument.Parse(chapters.Stdout);
                Require(chapters.Success && chapterJson.RootElement.GetProperty("chapters").EnumerateArray()
                    .Select(c => c.GetProperty("tags").GetProperty("title").GetString())
                    .SequenceEqual(new[] { chapterName, "Final scene" }), "Exported MP4 preserves exact chapter names");
                await CheckSourceComments(app, source, directory);
                Require(hash.SequenceEqual(SHA256.HashData(File.ReadAllBytes(source))), "Source unchanged when source commenting is off");
                if (Environment.GetEnvironmentVariable("ADTRIM_TEST_HARDWARE") == "1")
                    await HardwareChecks.RunAsync(window, directory, vm, media);
                await CheckIrregularFrames(window, directory);
                Console.WriteLine("All application smoke checks passed.");
                result = 0;
            }
            catch (Exception ex) { Console.Error.WriteLine(ex); }
            finally
            {
                window.Test.AllowClose();
                window.Close();
                Dispatcher.CurrentDispatcher.InvokeShutdown();
            }
        }));
        Dispatcher.Run();
        return result;
    }
    private static async Task CheckConcurrentExports(App app, MainWindow original, string directory)
    {
        var secondSource = Path.Combine(directory, "second.mp4");
        var second = await app.OpenRecordingAsync(secondSource);
        second.Opacity = 0;
        second.ShowInTaskbar = false;
        ((MainViewModel)second.DataContext).Segments[0].State = SegmentState.Excluded;
        original.Test.Export();
        second.Test.Export();
        await WaitForExportSetupAsync(original);
        await WaitForExportSetupAsync(second);
        var firstView = (AdTrim.Views.ExportView)((ContentControl)original.FindName("ExportHost")).Content;
        var secondView = (AdTrim.Views.ExportView)((ContentControl)second.FindName("ExportHost")).Content;
        var firstVm = (ExportDialogViewModel)firstView.DataContext;
        var secondVm = (ExportDialogViewModel)secondView.DataContext;
        for (int i = 0; i < 250 && (!firstVm.CanCheckHardware || !secondVm.CanCheckHardware); i++) await Task.Delay(20);
        firstVm.SelectedAcceleration = secondVm.SelectedAcceleration = ExportAccelerationOption.Software;
        firstVm.OutputFolder = secondVm.OutputFolder = directory;
        firstVm.OutputFilename = "second.mp4";
        Invoke(firstView, "OnExport", firstView, new RoutedEventArgs());
        Require(!firstView.IsExportInFlight && firstVm.ValidationIssues.Any(v => v.Message.Contains("another AdTrim window")),
            "An export cannot overwrite a recording owned by another window");
        firstVm.OutputFilename = secondVm.OutputFilename = "simultaneous.mp4";
        Invoke(firstView, "OnExport", firstView, new RoutedEventArgs());
        Invoke(secondView, "OnExport", secondView, new RoutedEventArgs());
        Require(!secondView.IsExportInFlight && secondVm.ValidationIssues.Any(v => v.Message.Contains("Another window is exporting")),
            "Two windows cannot publish to the same output filename");
        secondVm.OutputFilename = "simultaneous-second.mp4";
        Invoke(secondView, "OnExport", secondView, new RoutedEventArgs());
        Require(firstView.IsExportInFlight && secondView.IsExportInFlight, "Independent windows can run exports simultaneously");
        await secondView.CancelAndWaitAsync();
        Require(secondVm.Mode == ExportDialogMode.Cancelled, "Cancelling one window stops only its export");
        await firstView.ExportTask!;
        for (int i = 0; i < 100 && firstView.IsExportInFlight; i++) await Task.Delay(20);
        Require(firstVm.IsCompleted, "The other window's export still completes");
        firstView.Close();
        secondView.Close();
        var stalePreferences = await UserPreferences.LoadAsync();
        await (stalePreferences with { NewFileMarkerSource = NewFileMarkerSource.AdTrim }).SaveChangesAsync(stalePreferences, null, true);
        await stalePreferences.SaveChangesAsync(stalePreferences, null);
        Require((await UserPreferences.LoadAsync()).NewFileMarkerSource == NewFileMarkerSource.AdTrim,
            "Saving another window preserves the changed starting-marker preference");
        await stalePreferences.SaveChangesAsync(stalePreferences, null, true);
        Require((await UserPreferences.LoadAsync()).NewFileMarkerSource == NewFileMarkerSource.Imported,
            "An explicit starting-marker choice overrides a stale window snapshot");
        second.Close();
        for (int i = 0; i < 100 && second.IsVisible; i++) await Task.Delay(20);
    }

    internal static Window ShowExportForTest(AdTrim.Views.ExportView view, Window owner)
    {
        var host = new Window { Owner = owner, Width = 1280, Height = 720, Content = view,
            ShowActivated = false, ShowInTaskbar = false, Opacity = 0 };
        view.Closed += (_, _) => host.Close();
        host.Show();
        return host;
    }

    private static async Task CheckStartingMarkers(App app, string source, string directory)
    {
        var preferences = await UserPreferences.LoadAsync();
        await (preferences with { NewFileMarkerSource = NewFileMarkerSource.AdTrim }).SaveChangesAsync(preferences, null, true);
        var path = Path.Combine(directory, "new-recording.mp4");
        File.Copy(source, path);
        var window = await app.OpenRecordingAsync(path);
        window.Opacity = 0;
        window.ShowInTaskbar = false;
        var vm = (MainViewModel)window.DataContext;
        Require(!vm.IsBusy && vm.MarkerSetSource == MarkerSetSource.AdTrim && !vm.HasWorkingMarkings,
            "New-file preference automatically analyzes a recording without a saved project");
        vm.CommandStack.Execute(new ClearAllMarkingsCommand(vm));
        window.Close();
        for (int i = 0; i < 100 && window.IsVisible; i++) await Task.Delay(20);
        Require(!window.IsVisible, "Blank current timeline saves before closing");
        var reopened = await app.OpenRecordingAsync(path);
        reopened.Opacity = 0;
        reopened.ShowInTaskbar = false;
        var restored = (MainViewModel)reopened.DataContext;
        Require(restored.MarkerSetSource == MarkerSetSource.Blank && !restored.HasWorkingMarkings,
            "A deliberately cleared saved project wins over the automatic-analysis preference");
        reopened.Close();
        for (int i = 0; i < 100 && reopened.IsVisible; i++) await Task.Delay(20);
        await preferences.SaveChangesAsync(preferences, null, true);
    }

    private static async Task CheckMultipleWindows(App app, MainWindow original, string source, string directory)
    {
        var secondSource = Path.Combine(directory, "second.mp4");
        File.Copy(source, secondSource, true);
        using var pipeCancellation = new CancellationTokenSource();
        var server = (Task)typeof(App).GetMethod("RunPipeServerAsync", BindingFlags.NonPublic | BindingFlags.Static)!
            .Invoke(null, new object[] { pipeCancellation.Token })!;
        await Task.Run(() => typeof(App).GetMethod("TrySendPathToExistingInstance", BindingFlags.NonPublic | BindingFlags.Static)!
            .Invoke(null, new object[] { "" }));
        for (int i = 0; i < 100 && app.Windows.OfType<MainWindow>().Count() < 2; i++) await Task.Delay(20);
        var empty = app.Windows.OfType<MainWindow>().Single(w => w != original);
        pipeCancellation.Cancel();
        await server;
        Require(app.Windows.OfType<MainWindow>().Count() == 2, "Launching AdTrim without a path requests a new window through the app handoff");
        empty.Opacity = 0;
        empty.ShowInTaskbar = false;
        await empty.Ready;
        Require(empty.CanReceiveRecording, "New window is empty and ready");
        var second = await app.OpenRecordingAsync(secondSource);
        Require(second == empty, "External file open reuses an empty window");
        var duplicate = await app.OpenRecordingAsync(secondSource.ToUpperInvariant());
        Require(duplicate == second, "Duplicate file open activates its existing window");
        await second.OpenFileAsync(source);
        Require(((MainViewModel)second.DataContext).SourcePath == secondSource, "Open inside a window cannot create a second editor for an owned file");
        var secondVm = (MainViewModel)second.DataContext;
        app.SetAutomaticUpdates(false);
        Require(!app.AutomaticUpdatesEnabled, "The update preference is one app-wide choice for every recording window");
        app.SetAutomaticUpdates(true);
        secondVm.CommandStack.Execute(new AddSplitCommand(secondVm, 2_000_000, SplitSource.Manual));
        Require(((MainViewModel)original.DataContext).Markers.Count == 4, "Editing the second recording leaves the first timeline unchanged");
        await second.Test.SavePreferencesAsync(secondVm);
        await original.Test.SavePreferencesAsync((MainViewModel)original.DataContext);
        var preferences = await UserPreferences.LoadAsync();
        Require(preferences.Positions.ContainsKey(source) && preferences.Positions.ContainsKey(secondSource), "Window saves merge playback positions instead of overwriting them");
        second.Close();
        for (int i = 0; i < 100 && second.IsVisible; i++) await Task.Delay(20);
        Require(!second.IsVisible && original.IsVisible, "Closing a recording window leaves other windows alive");
        Require(app.FindRecordingWindow(secondSource) is null, "Closed recordings release window ownership");
        for (int cycle = 0; cycle < 5; cycle++)
        {
            var reopened = await app.OpenRecordingAsync(secondSource);
            reopened.Opacity = 0;
            reopened.ShowInTaskbar = false;
            reopened.Close();
            for (int i = 0; i < 100 && reopened.IsVisible; i++) await Task.Delay(20);
            Require(!reopened.IsVisible && original.IsVisible, "Repeated recording-window close releases playback resources: " + cycle);
        }

    }

    private static void CheckNearbyReviewButtons()
    {
        var vm = new MainViewModel { DurationUs = 120_000_000 };
        vm.Segments.Add(new Segment { StartUs = 0, EndUs = 10_000_000, Label = "Opening" });
        vm.Segments.Add(new Segment { StartUs = 10_000_000, EndUs = 20_000_000, State = SegmentState.Excluded });
        vm.Segments.Add(new Segment { StartUs = 20_000_000, EndUs = 20_500_000, Label = "Short intro" });
        vm.Segments.Add(new Segment { StartUs = 20_500_000, EndUs = 120_000_000, Label = "Episode" });
        vm.RefreshKeptTimeline();
        vm.IsCollapsed = true;
        var timeline = new TimelineView { DataContext = vm, Width = 1000, Height = 190 };
        timeline.Measure(new Size(1000, 190));
        timeline.Arrange(new Rect(0, 0, 1000, 190));
        timeline.UpdateLayout();
        var buttons = ((Canvas)timeline.FindName("MarkerLane")).Children.OfType<Button>().ToArray();
        Require(buttons.Length == 2, "Adjacent kept scenes each retain a review button despite merged playback spans");
        Require(Math.Abs(Canvas.GetLeft(buttons[1]) - Canvas.GetLeft(buttons[0])) < buttons[0].Width,
            "Nearby review buttons may overlap without being hidden");
        long target = -1;
        timeline.ReviewJoinRequested += (_, position) => target = position;
        var highlight = (Canvas)timeline.FindName("ReviewHighlightCanvas");
        foreach (var button in buttons)
        {
            button.RaiseEvent(new System.Windows.Input.MouseEventArgs(System.Windows.Input.Mouse.PrimaryDevice, 0)
                { RoutedEvent = UIElement.MouseEnterEvent });
            Require(button.Effect is not null && highlight.Children.Count == 1,
                "Hover highlights the review button and its own boundary");
            var line = (System.Windows.Shapes.Line)highlight.Children[0];
            Require(Math.Abs(line.X1 - Canvas.GetLeft(button) - button.Width / 2) < 0.01,
                "Review highlight aligns with the hovered split");
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Require(target == (long)button.Tag, "Overlapping review buttons keep distinct playback targets");
            button.RaiseEvent(new System.Windows.Input.MouseEventArgs(System.Windows.Input.Mouse.PrimaryDevice, 0)
                { RoutedEvent = UIElement.MouseLeaveEvent });
            Require(button.Effect is null && highlight.Children.Count == 0, "Hover glow clears on leaving the button");
        }
        timeline.DataContext = null;
        vm.Segments.Clear();
        vm.Segments.Add(new Segment { StartUs = 0, EndUs = 10_000_000, State = SegmentState.Excluded });
        vm.Segments.Add(new Segment { StartUs = 10_000_000, EndUs = 110_000_000 });
        vm.Segments.Add(new Segment { StartUs = 110_000_000, EndUs = 120_000_000, State = SegmentState.Excluded });
        vm.RefreshKeptTimeline();
        timeline.DataContext = vm;
        timeline.UpdateLayout();
        buttons = ((Canvas)timeline.FindName("MarkerLane")).Children.OfType<Button>().ToArray();
        Require(buttons.Length == 2 && (long)buttons[0].Tag == 0 && (long)buttons[1].Tag == 100_000_000,
            "Trimming both ends provides opening and ending review targets");
        Require(buttons.All(b => Canvas.GetLeft(b) >= 0 && Canvas.GetLeft(b) + b.Width <= 1000),
            "Endpoint review buttons stay fully inside the timeline");
        buttons[1].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Require(target == vm.KeptTimeline.DurationUs, "Ending review targets the end of kept footage");
        timeline.DataContext = null;
    }

    private static void CheckSegmentToolbar(MainWindow window, MainViewModel vm, string directory)
    {
        var toolbar = (FrameworkElement)window.FindName("TimelineToolbar");
        var refine = (Button)window.FindName("AnalyzeAdBreaksButton");
        var exclude = (Button)window.FindName("ToggleExcludedButton");
        var summary = vm.RefineSummary;
        foreach (var size in new[] { new Size(1920, 1080), new Size(1280, 640) })
        foreach (var segment in vm.Segments.Take(2))
        foreach (var longName in new[] { false, true })
        {
            var label = segment.Label;
            if (longName) segment.Label = new string('W', 100);
            vm.RefineSummary = longName ? "12 high / 8 medium / 3 low / 2 unchanged" : null;
            vm.SelectSegment(segment);
            window.Width = size.Width;
            window.Height = size.Height;
            window.UpdateLayout();
            var refineBounds = refine.TransformToAncestor(toolbar).TransformBounds(new Rect(refine.RenderSize));
            var excludeBounds = exclude.TransformToAncestor(toolbar).TransformBounds(new Rect(exclude.RenderSize));
            var available = new Rect(toolbar.RenderSize);
            Require(refine.IsVisible && exclude.IsVisible && !refineBounds.IntersectsWith(excludeBounds)
                && available.Contains(refineBounds) && available.Contains(excludeBounds),
                $"Segment actions remain separate and inside the toolbar at {size}, long name: {longName}");
            if (size.Width == 1280 && !longName)
                Capture(window, Path.Combine(directory, "segment-selected.png"));
            segment.Label = label;
        }
        vm.RefineSummary = summary;
        vm.ClearSelection();
        window.Width = 1280;
        window.Height = 720;
        window.UpdateLayout();
    }

    private static async Task CheckIrregularFrames(MainWindow window, string directory)
    {
        var runner = new FfmpegRunner();
        var generated = Path.Combine(directory, "irregular.mp4");
        var result = await runner.RunFfmpegAsync(new[] { "-v", "error", "-f", "lavfi", "-i",
            "testsrc2=size=640x360:rate=60:duration=12", "-vf",
            "select='not(between(t,4,5))*if(lt(t,7),not(mod(n,2)),1)'", "-fps_mode", "vfr", "-c:v", "libx264", generated });
        Require(result.Success, "Generate variable-rate footage with a one-second missing-frame gap");
        var samples = new List<string> { generated };
        if (Environment.GetEnvironmentVariable("ADTRIM_TIMING_FIXTURE") is { Length: > 0 } sample)
            samples.Add(sample); // Only a disposable local copy may be supplied.
        foreach (var path in samples)
        {
            var hash = SHA256.HashData(File.ReadAllBytes(path));
            var probe = await runner.RunFfprobeAsync(new[] { "-v", "error", "-select_streams", "v:0",
                "-read_intervals", "0%+12", "-show_frames", "-show_entries", "frame=best_effort_timestamp_time", "-of", "json", path });
            using var json = System.Text.Json.JsonDocument.Parse(probe.Stdout);
            var frames = json.RootElement.GetProperty("frames").EnumerateArray()
                .Where(f => f.TryGetProperty("best_effort_timestamp_time", out _))
                .Select(f => (long)Math.Round(double.Parse(f.GetProperty("best_effort_timestamp_time").GetString()!,
                    System.Globalization.CultureInfo.InvariantCulture) * 1_000_000)).Distinct().Order().ToArray();
            await window.OpenFileAsync(path);
            var vm = (MainViewModel)window.DataContext;
            var before = window.Test.PreviewBefore;
            var after = window.Test.PreviewAfter;
            var keyframes = await runner.RunFfprobeAsync(new[] { "-v", "error", "-select_streams", "v:0",
                "-read_intervals", "0%+12", "-show_entries", "frame=pts_time,key_frame", "-of", "json", path });
            using var keyJson = System.Text.Json.JsonDocument.Parse(keyframes.Stdout);
            foreach (var key in keyJson.RootElement.GetProperty("frames").EnumerateArray()
                .Where(f => f.GetProperty("key_frame").GetInt32() == 1))
            {
                var keyUs = (long)Math.Round(double.Parse(key.GetProperty("pts_time").GetString()!,
                    System.Globalization.CultureInfo.InvariantCulture) * 1_000_000);
                var keyIndex = Array.FindIndex(frames, f => Math.Abs(f - keyUs) <= 2);
                if (keyIndex < 2) continue;
                var boundary = frames[keyIndex - 1];
                for (int visit = 0; visit < 2; visit++)
                {
                    window.Test.SeekTo(vm, boundary, true);
                    await Task.Delay(500);
                    for (int i = 0; i < 200 && (before.IsSeeking || after.IsSeeking); i++) await Task.Delay(20);
                    Require(Math.Abs(after.PositionUs - boundary) <= 2 && Math.Abs(before.PositionUs - frames[keyIndex - 2]) <= 2,
                        $"Revisiting a split immediately before a keyframe retains its frame pair: {boundary}");
                }
            }
            foreach (long target in new long[] { 2_100_000, 4_500_000, 5_050_000, 6_800_000, 7_200_000, 9_000_000 })
            {
                window.Test.SeekTo(vm, target, true);
                await Task.Delay(500);
                // Wait for the background predecessor lookup too; it runs FFmpeg and is slower under load.
                for (int i = 0; i < 500 && (before.IsSeeking || after.IsSeeking || before.IsLoading || after.IsLoading
                    || window.Test.FrameRecoveryPending); i++)
                    await Task.Delay(20);
                var index = Array.FindIndex(frames, f => Math.Abs(f - after.PositionUs) <= 2);
                Require(index > 0 && !before.IsSeeking && !after.IsSeeking && Math.Abs(frames[index - 1] - before.PositionUs) <= 2,
                    $"Actual predecessor at {target}: {before.PositionUs} -> {after.PositionUs} ({Path.GetFileName(path)})");
            }
            // Drag scrub. Keyframe landings must not pull the playhead off the cursor; resting on a
            // spot settles to the exact frame pair while still dragging; release lands exactly.
            async Task WaitForPanes()
            {
                for (int i = 0; i < 500 && (before.IsSeeking || after.IsSeeking || before.IsLoading || after.IsLoading
                    || window.Test.FrameRecoveryPending); i++)
                    await Task.Delay(20);
            }
            bool HasFramePair(long target)
            {
                var index = Array.FindIndex(frames, f => Math.Abs(f - after.PositionUs) <= 2);
                return Math.Abs(after.PositionUs - target) <= 2 && index > 0 && Math.Abs(frames[index - 1] - before.PositionUs) <= 2;
            }
            // The panes load one after the other, so play must wait for both or they start apart.
            window.Test.SeekTo(vm, 1_000_000, true);
            await WaitForPanes();
            window.Test.SetCollapsed(vm, true);
            await WaitForPanes();
            window.Test.SetCollapsed(vm, false);
            Require(after.IsLoading || before.IsLoading, "Leaving the collapsed preview loads both panes again");
            window.Test.PlayPauseBoth();
            window.Test.PlayPauseBoth();
            await WaitForPanes();
            await Task.Delay(200);
            Require(!after.IsPlaying && !before.IsPlaying, "Pressing play twice while the panes load leaves them paused");
            window.Test.PlayPauseBoth();
            for (int i = 0; i < 100 && !(after.IsPlaying && before.IsPlaying); i++) await Task.Delay(20);
            window.Test.SetCollapsed(vm, true);
            await WaitForPanes();
            window.Test.SetCollapsed(vm, false);
            for (int i = 0; i < 300 && !(after.IsPlaying && before.IsPlaying); i++) await Task.Delay(20);
            await Task.Delay(500);
            long apart = Math.Abs(after.PositionUs - before.PositionUs);
            Require(after.IsPlaying && before.IsPlaying && apart < 120_000,
                $"Panes resume together after the collapsed preview: {apart} us apart ({Path.GetFileName(path)})");
            window.Test.SetCollapsed(vm, true);
            await WaitForPanes();
            window.Test.SetCollapsed(vm, false);
            after.Pause(); before.Pause();
            await WaitForPanes();
            await Task.Delay(200);
            Require(!after.IsPlaying && !before.IsPlaying, "A pause while the panes load withdraws the waiting playback");
            window.Test.PlayPauseBoth();
            for (int i = 0; i < 100 && !(after.IsPlaying && before.IsPlaying); i++) await Task.Delay(20);
            window.Test.PlayPauseBoth();
            await WaitForPanes();
            window.Test.BeginScrub();
            for (long t = 1_000_000; t <= 6_800_000; t += 50_000)
            {
                window.Test.ScrubTo(vm, t);
                await Task.Delay(5);
            }
            await Task.Delay(50); // Inside the settle delay, so this still observes the fast-seek phase.
            Require(window.Test.IsScrubbing && vm.PlayheadUs == 6_800_000,
                $"Scrub playhead stays on the cursor while seeks land: {vm.PlayheadUs} ({Path.GetFileName(path)})");
            await Task.Delay(500);
            await WaitForPanes();
            Require(window.Test.IsScrubbing && HasFramePair(6_800_000),
                $"Resting mid-drag settles to the exact frame pair: {before.PositionUs} -> {after.PositionUs} ({Path.GetFileName(path)})");
            window.Test.ScrubTo(vm, 8_500_000);
            window.Test.EndScrub(vm, 9_000_000);
            await Task.Delay(300);
            await WaitForPanes();
            Require(!window.Test.IsScrubbing && vm.PlayheadUs == 9_000_000 && HasFramePair(9_000_000),
                $"Releasing a scrub lands exactly: {before.PositionUs} -> {after.PositionUs} ({Path.GetFileName(path)})");
            Require(hash.SequenceEqual(SHA256.HashData(File.ReadAllBytes(path))), "Timing fixture unchanged");
            var displayed = after.PositionUs;
            before.SeekPreviousFrame(displayed, displayed + 1);
            await Task.Delay(500);
            for (int i = 0; i < 200 && before.IsSeeking; i++) await Task.Delay(20);
            var displayedIndex = Array.FindIndex(frames, f => Math.Abs(f - displayed) <= 2);
            Require(displayedIndex > 0 && Math.Abs(before.PositionUs - frames[displayedIndex - 1]) <= 2,
                "Predecessor recovery crosses the target even when seeking overshoots");
            vm.FrameRate = new(24, 1);
            window.Test.AddSplitAtPlayhead(vm);
            var added = vm.Markers.Single(m => m.TimeUs == displayed);
            window.Test.SeekTo(vm, 6_800_000L, true);
            await Task.Delay(700);
            for (int i = 0; i < 200 && after.IsSeeking; i++) await Task.Delay(20);
            vm.SelectMarker(added);
            window.Test.MoveSelectedToPlayhead();
            for (int i = 0; i < 100 && added.TimeUs != after.PositionUs; i++) await Task.Delay(20);
            Require(added.TimeUs == after.PositionUs,
                "Move split preserves the displayed timestamp despite a mismatched frame grid");
            Require(vm.StatusOverride?.StartsWith("Moved marker from") == true, "Moving a marker to the playhead says so: " + vm.StatusOverride);
            var savedBoundary = added.TimeUs;
            window.Test.SeekTo(vm, 0L, true);
            await Task.Delay(300);
            window.Test.SeekTo(vm, savedBoundary, true);
            await Task.Delay(700);
            for (int i = 0; i < 200 && (before.IsSeeking || after.IsSeeking); i++) await Task.Delay(20);
            var savedIndex = Array.FindIndex(frames, f => Math.Abs(f - savedBoundary) <= 2);
            Require(savedIndex > 0 && Math.Abs(after.PositionUs - savedBoundary) <= 2
                && Math.Abs(before.PositionUs - frames[savedIndex - 1]) <= 2,
                "Returning to the moved split preserves the saved boundary and both displayed frames");
        }
    }

    private static async Task CheckFramePair(MainWindow window, MainViewModel vm)
    {
        var before = window.Test.PreviewBefore;
        var after = window.Test.PreviewAfter;
        before.Pause(); after.Pause();
        for (int i = 0; i < 250 && (before.IsPlaying || after.IsPlaying); i++) await Task.Delay(20);
        Require(!before.IsPlaying && !after.IsPlaying, "Frame-pair checks begin paused");
        var rate = vm.FrameRate;
        vm.FrameRate = new(60, 1); // The fixture decodes at 30 fps, despite this advertised rate.
        async Task Check(string action)
        {
            await Task.Delay(300);
            for (int i = 0; i < 500 && (before.IsSeeking || after.IsSeeking || before.IsLoading || after.IsLoading
                || window.Test.FrameRecoveryPending); i++)
                await Task.Delay(20);
            var delta = after.PositionUs - before.PositionUs;
            Require(!before.IsSeeking && !after.IsSeeking && Math.Abs(delta - 33_333) <= 2,
                $"{action}: neighboring decoded frames despite rate mismatch ({before.PositionUs}, {after.PositionUs})");
            var position = before.PositionUs;
            await Task.Delay(350);
            Require(before.PositionUs == position, "Paused frame pair stays stable");
        }
        try
        {
            foreach (var target in new long[] { 2_000_000, 5_016_667, 7_000_000 })
            {
                window.Test.SeekTo(vm, target, true);
                await Check("Seek");
                Require(Math.Abs(after.PositionUs - target) < 50_000,
                    "An exact seek reaches its requested position, including immediately after a timeline reload");
            }
            foreach (var target in new long[] { 3_135_000, 6_735_000, 8_135_000 })
            {
                window.Test.SeekTo(vm, target, false);
                await Check("Timeline click");
                Require(((FrameworkElement)window.FindName("NoFrameOverlay")).Visibility != Visibility.Visible,
                    "Timeline click displays the preceding frame");
            }
            foreach (var direction in new[] { 1, -1, 1, 1, -1 })
            {
                window.Test.StepFrame(vm, direction);
                await Check("Frame step");
            }
            for (int i = 0; i < 8; i++) window.Test.SeekTo(vm, 2_000_000L + i * 100_000, true);
            await Check("Rapid seeks");
            window.Test.PlayPauseBoth();
            await Task.Delay(600);
            window.Test.PlayPauseBoth();
            await Check("Pause after playback");
        }
        finally { vm.FrameRate = rate; }
    }

    // Fixture folders this process created; it removes them when it finishes.
    private static readonly List<string> OwnedFixtures = new();
    // Ordinary checks add up to about 110 characters below the root (TS names, staging files);
    // a longer root would quietly turn them into long-path tests. The long-path mode builds its own depth.
    private const int MaxSmokeRootLength = 100;

    private static string SmokeRoot()
    {
        // Normalized so a root given with forward slashes compares equal to the paths the app produces.
        var root = Path.GetFullPath(Environment.GetEnvironmentVariable("ADTRIM_SMOKE_ROOT") ?? Path.GetTempPath());
        if (root.Length > MaxSmokeRootLength)
            throw new InvalidOperationException($"ADTRIM_SMOKE_ROOT is {root.Length} characters; use one of at most {MaxSmokeRootLength}.");
        return root;
    }

    private static int CleanUpOwnedFixtures(int result)
    {
        bool keep = result != 0 && Environment.GetEnvironmentVariable("ADTRIM_SMOKE_KEEP_FAILED") == "1";
        foreach (var directory in OwnedFixtures)
        {
            if (keep) { Console.WriteLine($"Retained failed fixture: {directory}"); continue; }
            var info = new DirectoryInfo(directory);
            if (!info.Exists) continue;
            if (info.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                Console.WriteLine($"CLEANUP FAILED (link): {directory}");
                if (result == 0) result = 1;
                continue;
            }
            // Native players can release their files a moment after the windows close.
            for (int attempt = 1; ; attempt++)
            {
                try { info.Delete(recursive: true); Console.WriteLine($"Removed fixture: {directory}"); break; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    if (attempt == 10)
                    {
                        Console.WriteLine($"CLEANUP FAILED: {directory}: {ex.Message}");
                        if (result == 0) result = 1;
                        break;
                    }
                    Thread.Sleep(300);
                }
            }
        }
        return result;
    }

    private static async Task<string> PrepareFixture()
    {
        var directory = Path.Combine(SmokeRoot(), "s-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(directory);
        OwnedFixtures.Add(directory);
        var path = Path.Combine(directory, "preview.mp4");
        var subtitles = Path.Combine(directory, "preview.srt");
        await File.WriteAllTextAsync(subtitles, "1\n00:00:00,000 --> 00:00:12,000\nThis subtitle must stay hidden.\n");
        var runner = new FfmpegRunner();
        var result = await runner.RunFfmpegAsync(new[] { "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i",
            "testsrc2=size=640x360:rate=30:duration=12", "-f", "lavfi", "-i", "sine=frequency=440:duration=12",
            "-i", subtitles, "-map", "0:v", "-map", "1:a", "-map", "2:s", "-c:v", "mpeg2video",
            "-c:a", "ac3", "-c:s", "mov_text", "-disposition:s:0", "default", "-t", "12", path });
        if (!result.Success) throw new InvalidOperationException(result.Stderr);
        var media = await new MediaProbeService(runner).ProbeAsync(path);
        new ProjectStore(Path.Combine(directory, "fallback")).Save(new AdTrimProject(AdTrimProject.CurrentSchemaVersion,
            path, ProjectStore.FingerprintOf(path, media.DurationUs), media,
            new() { new("first", 4_000_000, SplitSource.Chapter, null, null, false, "Commercial 1"),
                new("second", 8_000_000, SplitSource.Chapter, null, null, false, "Part 2") },
            new() { "segment-4000000-8000000" }, SidecarLocation.NextToSource, "Part 1"));
        Console.WriteLine("Disposable fixture: " + path);
        return path;
    }
    [DllImport("libmpv-2.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr mpv_get_property_string(IntPtr ctx, [MarshalAs(UnmanagedType.LPUTF8Str)] string name);
    [DllImport("libmpv-2.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern void mpv_free(IntPtr data);

    private static void RequireSubtitlesDisabled(MainWindow window)
    {
        foreach (var player in new[] { window.Test.PreviewBefore, window.Test.PreviewAfter })
        {
            var ctx = (IntPtr)typeof(MpvPreviewViewModel).GetField("_ctx", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(player)!;
            foreach (var name in new[] { "sid", "secondary-sid", "sub-auto", "sub-visibility", "secondary-sub-visibility" })
            {
                var value = mpv_get_property_string(ctx, name);
                try { Require(value != IntPtr.Zero && Marshal.PtrToStringUTF8(value) == "no", (player == window.Test.PreviewBefore ? "_previewBefore" : "_previewAfter") + " disables " + name); }
                finally { if (value != IntPtr.Zero) mpv_free(value); }
            }
        }
    }
    private static void Capture(System.Windows.Controls.ContentControl window, string path)
    {
        var content = (FrameworkElement)window.Content;
        content.UpdateLayout();
        var image = new RenderTargetBitmap((int)content.ActualWidth, (int)content.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        var visual = new DrawingVisual();
        using (var drawing = visual.RenderOpen())
            drawing.DrawRectangle(new VisualBrush(content), null, new Rect(0, 0, content.ActualWidth, content.ActualHeight));
        image.Render(visual);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        using var stream = File.Create(path);
        encoder.Save(stream);
    }
    /// <summary>The text a button actually renders (after any ContentStringFormat).</summary>
    private static string ButtonText(Button button)
    {
        button.ApplyTemplate();
        button.UpdateLayout();
        static IEnumerable<DependencyObject> Walk(DependencyObject node)
        {
            yield return node;
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
                foreach (var child in Walk(VisualTreeHelper.GetChild(node, i))) yield return child;
        }
        return string.Concat(Walk(button).OfType<TextBlock>().Select(x => x.Text));
    }

    private static object? Invoke(object instance, string name, params object[] args)
        => instance.GetType().GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(instance, args);
    private static void Require(bool condition, string message)
    { if (!condition) throw new InvalidOperationException(message); Console.WriteLine("PASS: " + message); }
}

internal sealed class SmokeUpdateHandler(byte[] feed, byte[] signature) : System.Net.Http.HttpMessageHandler
{
    public int Requests { get; private set; }
    protected override Task<System.Net.Http.HttpResponseMessage> SendAsync(System.Net.Http.HttpRequestMessage request, CancellationToken ct)
    {
        Requests++;
        return Task.FromResult(new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK)
        { Content = new System.Net.Http.ByteArrayContent(request.RequestUri!.AbsolutePath.EndsWith(".sig") ? signature : feed) });
    }
}

internal sealed class ImmediateExportProgress(Action<ExportProgress> report) : IProgress<ExportProgress>
{
    public void Report(ExportProgress value) => report(value);
}
