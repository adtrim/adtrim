using System.Collections.Specialized;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using AdTrim.Commands;
using AdTrim.Models;
using AdTrim.Services;
using AdTrim.ViewModels;

namespace AdTrim.Controls;

public partial class TimelineView : UserControl
{
    public TimelineView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        Loaded += (_, _) => AttachScrollViewer();
    }

    private MainViewModel? _vm;

    /// <summary>Source times of on-screen filmstrip tiles that have no close-enough frame yet.</summary>
    public event Action<IReadOnlyList<long>>? ThumbnailsNeeded;

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_vm != null)
        {
            _vm.Markers.CollectionChanged -= OnCollectionChanged;
            _vm.Segments.CollectionChanged -= OnCollectionChanged;
            _vm.PropertyChanged -= OnVmPropertyChanged;
        }
        _vm = DataContext as MainViewModel;
        if (_vm != null)
        {
            _vm.Markers.CollectionChanged += OnCollectionChanged;
            _vm.Segments.CollectionChanged += OnCollectionChanged;
            _vm.PropertyChanged += OnVmPropertyChanged;
        }
        Redraw();
    }

    // The filmstrip draws and fetches only around what the zoomed timeline shows.
    private ScrollViewer? _scroll;

    private void AttachScrollViewer()
    {
        if (_scroll is not null) return;
        for (DependencyObject? node = VisualTreeHelper.GetParent(this); node is not null; node = VisualTreeHelper.GetParent(node))
            if (node is ScrollViewer scroll)
            {
                _scroll = scroll;
                _scroll.ScrollChanged += (_, e) =>
                {
                    if (e.HorizontalChange != 0 || e.ViewportWidthChange != 0) DrawThumbnails(LayoutRoot.ActualWidth);
                };
                return;
            }
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        // Hot path during playback: mpv reports time-pos at 10-30 Hz. Full
        // Redraw() rebuilds every Canvas (thumbnails, ruler, segments, markers,
        // waveform, playhead) which drowns the UI thread. Only the playhead
        // moves when PlayheadUs changes - everything else is static - so just
        // repaint that one Canvas.
        if (e.PropertyName == nameof(MainViewModel.PlayheadUs))
        {
            DrawPlayhead(LayoutRoot.ActualWidth);
            return;
        }
        if (e.PropertyName is nameof(MainViewModel.SelectionKind)
            or nameof(MainViewModel.SelectedMarker)
            or nameof(MainViewModel.SelectedSegment)
            or nameof(MainViewModel.DurationUs)
            or nameof(MainViewModel.IsCollapsed)
            or nameof(MainViewModel.KeptTimeline))
        {
            _waveformWidthCache = -1;
            Redraw();
            return;
        }
        if (e.PropertyName == nameof(MainViewModel.AudioLoudness))
        {
            DrawWaveform(LayoutRoot.ActualWidth);
            return;
        }
        if (e.PropertyName == nameof(MainViewModel.ShowWaveform))
        {
            DrawWaveform(LayoutRoot.ActualWidth);
            return;
        }
        if (e.PropertyName is nameof(MainViewModel.ShowThumbnails) or nameof(MainViewModel.ThumbnailTiles))
        {
            DrawThumbnails(LayoutRoot.ActualWidth);
            return;
        }
        if (e.PropertyName == nameof(MainViewModel.ShowRulerTicks))
        {
            DrawRuler(LayoutRoot.ActualWidth);
        }
    }

    private bool _redrawPending;
    private void OnCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_vm is null) return;
        var width = LayoutRoot.ActualWidth;
        if (double.IsNaN(width) || width <= 0) return;

        if (_redrawPending) return;
        _redrawPending = true;
        Dispatcher.BeginInvoke(new Action(() => { _redrawPending = false; Redraw(); }), System.Windows.Threading.DispatcherPriority.Render);
    }

    private void LayoutRoot_SizeChanged(object sender, SizeChangedEventArgs e) => Redraw();

    private void Redraw()
    {
        if (_vm is null) return;
        var width = LayoutRoot.ActualWidth;
        if (double.IsNaN(width) || width <= 0) return;

        DrawThumbnails(width);
        DrawRuler(width);
        DrawWaveform(width);
        DrawSegments(width);
        DrawMarkers(width);
        DrawPlayhead(width);
    }

    private double XOf(long timeUs, double width)
        => _vm!.TimelineDurationUs == 0 ? 0 : (_vm.ToDisplayTime(timeUs) / (double)_vm.TimelineDurationUs) * width;

    private long TimeOfX(double x, double width)
        => _vm!.TimelineDurationUs == 0 ? 0 : _vm.ToSourceTime((long)Math.Round((x / width) * _vm.TimelineDurationUs));

    /// <summary>Redraws the filmstrip, asking again for any on-screen tiles still missing.</summary>
    public void RefreshThumbnails() => DrawThumbnails(LayoutRoot.ActualWidth);

    private const double ThumbLaneHeight = 56;
    // Tiles keep the video's shape; learned from the first decoded tile.
    private double _thumbAspect = 16.0 / 9.0;

    /// <summary>
    /// Filmstrip: back-to-back tiles at the video's own shape, each showing the frame at its
    /// centre. Draws one screen either side of the visible area and asks for frames only for
    /// on-screen tiles; until a close-enough frame arrives, the nearest one fetched stands in.
    /// </summary>
    private void DrawThumbnails(double width)
    {
        ThumbCanvas.Children.Clear();
        if (_vm is null || !_vm.ShowThumbnails || _vm.TimelineDurationUs <= 0 || width <= 0) return;

        var strip = _vm.ThumbnailTiles;
        double tileWidth = ThumbLaneHeight * _thumbAspect;
        var (viewLeft, viewRight) = VisibleRange(width);
        double reach = viewRight - viewLeft;
        int first = Math.Max(0, (int)Math.Floor((viewLeft - reach) / tileWidth));
        int last = Math.Min((int)Math.Ceiling(width / tileWidth) - 1, (int)Math.Floor((viewRight + reach) / tileWidth));
        var needed = new List<long>();

        for (int i = first; i <= last; i++)
        {
            double left = i * tileWidth, right = Math.Min(width, left + tileWidth);
            long centre = TimeOfX((left + right) / 2, width);
            // A frame within half a tile of the centre already shows this tile's content.
            long tolerance = Math.Max(ThumbnailService.TimeStepUs, (TimeOfX(right, width) - TimeOfX(left, width)) / 2);
            var nearest = strip.Nearest(centre);
            if ((nearest is null || Math.Abs(nearest.Value.TimeUs - centre) > tolerance) && right > viewLeft && left < viewRight)
                needed.Add(centre);
            if (nearest is null || GetThumbnailBrush(nearest.Value.Path) is not { } brush) continue;

            var rect = new Rectangle { Width = right - left, Height = ThumbLaneHeight, Fill = brush };
            Canvas.SetLeft(rect, left);
            ThumbCanvas.Children.Add(rect);
        }
        var shade = new Rectangle
        {
            Width = width, Height = ThumbLaneHeight,
            Fill = new LinearGradientBrush(
                Color.FromArgb(0x0A, 0xFF, 0xFF, 0xFF),
                Color.FromArgb(0x40, 0, 0, 0),
                new Point(0, 0), new Point(0, 1)),
            IsHitTestVisible = false,
        };
        ThumbCanvas.Children.Add(shade);
        if (needed.Count > 0) ThumbnailsNeeded?.Invoke(needed);
    }

    /// <summary>The horizontal range of this control the timeline's scroll viewer shows.</summary>
    private (double Left, double Right) VisibleRange(double width)
    {
        if (_scroll is null || _scroll.ViewportWidth <= 0) return (0, width);
        double left = -LayoutRoot.TransformToAncestor(_scroll).Transform(new Point(0, 0)).X;
        return (Math.Max(0, left), Math.Min(width, left + _scroll.ViewportWidth));
    }

    private readonly Dictionary<string, ImageBrush?> _thumbnailBrushCache = new(StringComparer.OrdinalIgnoreCase);

    private ImageBrush? GetThumbnailBrush(string imagePath)
    {
        if (_thumbnailBrushCache.TryGetValue(imagePath, out var cached))
            return cached;
        // Bounded: deep zoom across a whole show can visit thousands of tiles.
        if (_thumbnailBrushCache.Count >= 600) _thumbnailBrushCache.Clear();

        ImageBrush? brush = null;
        try
        {
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.UriSource = new Uri(imagePath, UriKind.Absolute);
            bitmap.EndInit();
            bitmap.Freeze();
            if (bitmap.PixelHeight > 0 && Math.Abs(bitmap.PixelWidth / (double)bitmap.PixelHeight - _thumbAspect) > 0.01)
            {
                _thumbAspect = bitmap.PixelWidth / (double)bitmap.PixelHeight;
                Dispatcher.BeginInvoke(new Action(() => DrawThumbnails(LayoutRoot.ActualWidth)));
            }
            brush = new ImageBrush(bitmap) { Stretch = Stretch.UniformToFill };
            brush.Freeze();
        }
        catch (Exception ex) when (ex is IOException or FormatException or NotSupportedException or UnauthorizedAccessException)
        {
            // A damaged cache file shows as an empty tile rather than failing the timeline.
        }
        _thumbnailBrushCache[imagePath] = brush;
        return brush;
    }

    private void DrawRuler(double width)
    {
        RulerCanvas.Children.Clear();
        if (_vm is null || !_vm.ShowRulerTicks) return;

        var durationSec = _vm.TimelineDurationUs / 1_000_000.0;
        if (durationSec <= 0) return;
        // Whole-second steps keep labels on round times at every zoom; every fourth tick is labelled.
        // (Labelling only multiples of two minutes left a zoomed ruler with "00:00" alone.)
        double wanted = 30.0 / _vm.ZoomFactor;
        double step = new[] { 30.0, 15, 10, 5, 2, 1 }.FirstOrDefault(s => s <= wanted, 1);
        var tertiary = (Brush)(Application.Current.TryFindResource("Text.Tertiary") ?? Brushes.Gray);
        var subtle = (Brush)(Application.Current.TryFindResource("Border.Strong") ?? Brushes.DimGray);

        for (int i = 0; i * step <= durationSec + 0.01; i++)
        {
            double t = i * step;
            var x = (t / durationSec) * width;
            var major = i % 4 == 0;
            var tick = new Rectangle
            {
                Width = 1,
                Height = major ? 8 : 4,
                Fill = major ? tertiary : subtle,
            };
            Canvas.SetLeft(tick, x);
            Canvas.SetBottom(tick, 0);
            RulerCanvas.Children.Add(tick);

            if (major)
            {
                var lbl = new TextBlock
                {
                    Text = FormatTime(t, false),
                    FontFamily = (FontFamily)(Application.Current.TryFindResource("Font.Mono") ?? new FontFamily("Consolas")),
                    FontSize = 10,
                    Foreground = tertiary,
                };
                Canvas.SetLeft(lbl, x + 3);
                Canvas.SetTop(lbl, 3);
                RulerCanvas.Children.Add(lbl);
            }
        }
    }

    // Lane is 38 px tall (Grid row 5). Envelope is vertically centered.
    private const double WaveformLaneHeight = 38;

    // Memoize the last draw. Redraw() is called on many unrelated events
    // (selection, marker drag, segment edit); each one would otherwise
    // rebuild a 40k-vertex geometry and turn the UI thread into molasses.
    private byte[]? _waveformLoudnessCache;
    private double _waveformWidthCache = -1;

    private void DrawWaveform(double width)
    {
        if (_vm is null) return;
        if (!_vm.ShowWaveform)
        {
            _waveformLoudnessCache = null;
            _waveformWidthCache = -1;
            WaveformCanvas.Children.Clear();
            return;
        }
        var loudness = _vm.AudioLoudness;

        // Skip when neither the levels nor width changed - Redraw() fires for
        // selection/marker/segment changes which don't affect the waveform.
        if (ReferenceEquals(loudness, _waveformLoudnessCache)
            && Math.Abs(width - _waveformWidthCache) < 0.5)
        {
            return;
        }
        _waveformLoudnessCache = loudness;
        _waveformWidthCache = width;

        WaveformCanvas.Children.Clear();

        // Still measuring (or no audio stream) - leave the lane blank rather
        // than show fake data. Drawing nothing is the honest signal.
        if (loudness is null || loudness.Length == 0) return;

        int columns = (int)Math.Floor(width);
        if (columns < 2) return;

        // Mean loudness (dB) of the values that map into each pixel column.
        // Averaging in dB lets a brief silence notch the graph; a column's peak
        // would hide it under any sound nearby. Values map by time, so a partial
        // array (still measuring) covers only the left part of the lane.
        var colLevels = new double[columns];
        int loadedColumns = columns;
        for (int x = 0; x < columns; x++)
        {
            long start = TimeOfX(x, width);
            long end = TimeOfX(x + 1, width);
            if (_vm.IsCollapsed)
            {
                var span = _vm.KeptTimeline.Spans.FirstOrDefault(s => start >= s.StartUs && start < s.EndUs);
                if (span is not null) end = Math.Min(end, span.EndUs);
            }
            long startIndex = start * AudioLevelService.LoudnessPerSecond / 1_000_000;
            if (startIndex >= loudness.Length) { loadedColumns = x; break; }
            int startIdx = (int)Math.Max(0, startIndex);
            int endIdx = (int)Math.Min(loudness.Length, end * AudioLevelService.LoudnessPerSecond / 1_000_000);
            if (endIdx <= startIdx) endIdx = startIdx + 1;
            long sum = 0;
            for (int k = startIdx; k < endIdx; k++) sum += loudness[k];
            colLevels[x] = sum / (double)(endIdx - startIdx) - 120;
        }
        // Unloaded columns stay blank rather than drawn as silence.
        columns = loadedColumns;
        if (columns < 2) return;

        var lineBrush = (Brush)(Application.Current.TryFindResource("Text.Secondary") ?? Brushes.DimGray);
        var fillBrush = (Brush)(Application.Current.TryFindResource("Border.Strong") ?? Brushes.DimGray);
        var quietTint = (Brush)(Application.Current.TryFindResource("Waveform.SilenceTint") ?? Brushes.Transparent);
        var quietLine = (Brush)(Application.Current.TryFindResource("State.Warning") ?? Brushes.Gold);

        // 1) Silences - one Path geometry each for the tint and centerline.
        //    One frozen Path beats N Rectangle/Line elements for layout/render
        //    cost. Each silence stays at least 1 px wide.
        var tintGeo = new StreamGeometry { FillRule = FillRule.Nonzero };
        var lineGeo = new StreamGeometry();
        bool hasQuiet = false;
        using (var tCtx = tintGeo.Open())
        using (var lCtx = lineGeo.Open())
        {
            double half = WaveformLaneHeight / 2.0;
            foreach (var (silenceStart, silenceEnd) in AudioLevelService.Silences(loudness))
            {
                if (_vm.IsCollapsed && !_vm.KeptTimeline.Spans.Any(s => silenceStart < s.EndUs && silenceEnd > s.StartUs)) continue;
                double left = XOf(silenceStart, width);
                double right = Math.Max(left + 1, XOf(silenceEnd, width));
                hasQuiet = true;
                tCtx.BeginFigure(new Point(left, 0), isFilled: true, isClosed: true);
                tCtx.LineTo(new Point(right, 0), false, false);
                tCtx.LineTo(new Point(right, WaveformLaneHeight), false, false);
                tCtx.LineTo(new Point(left, WaveformLaneHeight), false, false);
                lCtx.BeginFigure(new Point(left, half), isFilled: false, isClosed: false);
                lCtx.LineTo(new Point(right, half), true, false);
            }
        }
        // 2) Symmetric envelope as a single StreamGeometry path: top edge
        //    L→R, bottom edge R→L, closed. Freeze for cross-thread/GPU-friendly
        //    rendering. ~10x faster than a Polygon with 40k Points.
        var envGeo = new StreamGeometry { FillRule = FillRule.Nonzero };
        double half2 = WaveformLaneHeight / 2.0;
        double amp = half2 - 2;   // 2 px padding top/bottom
        // A fixed dB scale, so the graph keeps its shape while a pass is still filling it.
        double Height(int x) => amp * Math.Clamp((colLevels[x] - AudioLevelService.GraphFloorDb)
            / (AudioLevelService.GraphCeilingDb - AudioLevelService.GraphFloorDb), 0, 1);
        using (var ctx = envGeo.Open())
        {
            ctx.BeginFigure(new Point(0, half2 - Height(0)), isFilled: true, isClosed: true);
            for (int x = 1; x < columns; x++)
                ctx.LineTo(new Point(x, half2 - Height(x)), true, false);
            for (int x = columns - 1; x >= 0; x--)
                ctx.LineTo(new Point(x, half2 + Height(x)), true, false);
        }
        envGeo.Freeze();
        WaveformCanvas.Children.Add(new System.Windows.Shapes.Path
        {
            Data = envGeo,
            Fill = fillBrush,
            Stroke = lineBrush,
            StrokeThickness = 0.5,
            IsHitTestVisible = false,
        });

        // 3) Silences over the envelope: a pixel column is ~3 s of a whole show,
        //    so a silence rarely drops its column's level and the envelope would
        //    hide a tint drawn behind it.
        if (hasQuiet)
        {
            tintGeo.Freeze();
            lineGeo.Freeze();
            WaveformCanvas.Children.Add(new System.Windows.Shapes.Path
            {
                Data = tintGeo,
                Fill = quietTint,
                IsHitTestVisible = false,
            });
            WaveformCanvas.Children.Add(new System.Windows.Shapes.Path
            {
                Data = lineGeo,
                Stroke = quietLine,
                StrokeThickness = 2,
                IsHitTestVisible = false,
            });
        }
    }

    private void DrawSegments(double width)
    {
        SegmentLayer.Children.Clear();
        if (_vm is null) return;
        foreach (var s in _vm.Segments)
        {
            if (_vm.IsCollapsed && s.IsExcluded) continue;
            var left = XOf(s.StartUs, width);
            var w = Math.Max(2, XOf(s.EndUs, width) - left);
            var band = new SegmentBand
            {
                Source = s,
                Width = w,
                Height = 56,
                Cursor = Cursors.Hand,
                Tag = s,
                ContextMenu = _vm.CanInteract ? BuildSegmentContextMenu(s) : null,
            };
            band.MouseLeftButtonDown += OnSegmentClicked;
            band.MouseRightButtonUp += (_, e) =>
            {
                e.Handled = true;
                if (!_vm.CanInteract || band.ContextMenu is not { } menu) return;
                if (!_vm.IsCollapsed) _vm.SelectSegment(s);
                // Selection rebuilds the bands; anchor the menu to the timeline.
                menu.PlacementTarget = this;
                menu.IsOpen = true;
            };
            Canvas.SetLeft(band, left);
            Canvas.SetTop(band, 0);
            SegmentLayer.Children.Add(band);
        }
    }

    private System.Windows.Controls.ContextMenu BuildSegmentContextMenu(Segment seg)
    {
        var menu = new System.Windows.Controls.ContextMenu();
        var rename = new MenuItem { Header = "Rename segment..." };
        rename.Click += (_, _) =>
        {
            if (_vm is null || !_vm.CanInteract) return;
            var dialog = new AdTrim.Views.RenameSegmentDialog(seg.Label ?? "") { Owner = Window.GetWindow(this) };
            if (dialog.ShowDialog() == true && dialog.SegmentName != seg.Label)
                _vm.CommandStack.Execute(new RenameSegmentCommand(_vm, seg, dialog.SegmentName));
        };
        menu.Items.Add(rename);
        if (_vm?.IsCollapsed == true) return menu;
        var excludedItem = new MenuItem
        {
            Header = seg.IsExcluded ? "Un-exclude segment" : "Mark segment excluded",
            InputGestureText = "X",
        };
        excludedItem.Click += (_, _) =>
        {
            if (_vm is null || !_vm.CanEdit) return;
            _vm.SelectSegment(seg);
            _vm.CommandStack.Execute(new ToggleExcludedCommand(_vm, seg));
        };
        menu.Items.Add(excludedItem);
        var play = new MenuItem { Header = "Play segment", InputGestureText = "Enter" };
        play.Click += (_, _) => SeekRequested?.Invoke(this, (seg.StartUs, StartPlaying: true, Exact: true, StopAtUs: seg.EndUs));
        menu.Items.Add(play);
        return menu;
    }

    private void OnSegmentClicked(object sender, MouseButtonEventArgs e)
    {
        if (_vm is null) return;
        if (sender is FrameworkElement fe && fe.Tag is Segment seg)
        {
            if (_vm.IsBusy) return;
            if (_vm.IsCollapsed) SeekRequested?.Invoke(this, (seg.StartUs, false, true, null));
            else _vm.SelectSegment(seg);
            Redraw();
            ArmScrub(e);
            e.Handled = true;
        }
    }

    // -------------------------------------------------------------------
    // Markers (with click + drag)
    // -------------------------------------------------------------------

    public event EventHandler<long>? ReviewJoinRequested;
    private Split? _draggingSplit;
    private SplitMarker? _draggingVisual;     // keep a handle to the live UIElement so mid-drag Redraw doesn't destroy it
    private long _dragStartUs;
    private long _dragCurrentUs;
    private Point _dragStartPoint;
    private double _dragWidth;
    private bool _dragMovedPastThreshold;
    private const double DragThresholdPx = 3.0;

    private void DrawMarkers(double width)
    {
        MarkerLane.Children.Clear();
        ReviewHighlightCanvas.Children.Clear();
        if (_vm is null) return;
        if (_vm.IsCollapsed)
        {
            var kept = _vm.Segments.Where(s => !s.IsExcluded && s.DurationUs > 0).OrderBy(s => s.StartUs).ToArray();
            var reviewTimes = kept.Where(s => s.StartUs > 0).Select(s => s.StartUs).ToList();
            if (kept.Length > 0 && kept[^1].EndUs < _vm.DurationUs)
                reviewTimes.Add(kept[^1].EndUs);
            foreach (var sourceUs in reviewTimes)
            {
                var outputUs = _vm.KeptTimeline.ToOutput(sourceUs);
                var x = XOf(sourceUs, width);
                var join = new Button
                {
                    Style = (Style)FindResource("IconButton"),
                    Width = 32, Height = 28,
                    ToolTip = $"Review this split at {FormatTimeMs(sourceUs)} (play from 2 seconds before the cut)",
                    Tag = outputUs,
                    Content = new System.Windows.Shapes.Path
                    {
                        Data = Geometry.Parse("M1,8 Q12,-5 23,8 Q12,21 1,8 Z M15,8 A3,3 0 1 1 9,8 A3,3 0 1 1 15,8"),
                        Stroke = (Brush)FindResource("Text.Primary"),
                        StrokeThickness = 1.6, Width = 22, Height = 14, Stretch = Stretch.Uniform,
                    },
                };
                System.Windows.Automation.AutomationProperties.SetName(join, "Review this split");
                join.Click += (_, _) => ReviewJoinRequested?.Invoke(this, outputUs);
                join.MouseEnter += (_, _) =>
                {
                    var brush = (SolidColorBrush)FindResource("Accent.Base");
                    join.Effect = new DropShadowEffect { Color = brush.Color, BlurRadius = 12, ShadowDepth = 0, Opacity = 1 };
                    ((System.Windows.Shapes.Path)join.Content).Stroke = brush;
                    Panel.SetZIndex(join, 1);
                    ReviewHighlightCanvas.Children.Clear();
                    ReviewHighlightCanvas.Children.Add(new Line
                    {
                        X1 = x, X2 = x, Y1 = join.Height, Y2 = LayoutRoot.ActualHeight,
                        Stroke = brush, StrokeThickness = 2,
                        Effect = new DropShadowEffect { Color = brush.Color, BlurRadius = 8, ShadowDepth = 0, Opacity = 1 },
                    });
                };
                join.MouseLeave += (_, _) =>
                {
                    join.Effect = null;
                    ((System.Windows.Shapes.Path)join.Content).Stroke = (Brush)FindResource("Text.Primary");
                    Panel.SetZIndex(join, 0);
                    ReviewHighlightCanvas.Children.Clear();
                };
                Canvas.SetLeft(join, Math.Clamp(x - join.Width / 2, 0, Math.Max(0, width - join.Width)));
                MarkerLane.Children.Add(join);
            }
            if (_vm.KeptTimeline.DurationUs == 0)
                MarkerLane.Children.Add(new TextBlock { Text = "All scenes are excluded. Return to Edit view to keep footage.", Foreground = Brushes.White });
            return;
        }
        foreach (var m in _vm.Markers)
        {
            var marker = new SplitMarker
            {
                Width = 30,
                Height = 58,
                Cursor = m.IsBookend ? Cursors.Arrow : Cursors.Hand,
                Tag = m,
            };
            // Bind the visual DPs to the Split model so toggling Confirmed /
            // IsSelected / Confidence updates the icon
            // immediately - otherwise the marker would only refresh on the
            // next full Redraw (collection change, selection change, resize).
            BindingOperations.SetBinding(marker, SplitMarker.ConfirmedProperty,
                new Binding(nameof(Split.Confirmed)) { Source = m });
            BindingOperations.SetBinding(marker, SplitMarker.IsSelectedProperty,
                new Binding(nameof(Split.IsSelected)) { Source = m });
            BindingOperations.SetBinding(marker, SplitMarker.ConfidenceProperty,
                new Binding(nameof(Split.Confidence))
                {
                    Source = m,
                    TargetNullValue = Confidence.Neutral,
                    FallbackValue = Confidence.Neutral,
                });
            // Bookends sit on the timeline's edges, where a centered label would hang outside it.
            if (!m.IsBookend)
                BindingOperations.SetBinding(marker, SplitMarker.LabelProperty,
                    new Binding(nameof(Split.Label)) { Source = m });
            if (!m.IsBookend)
            {
                marker.MouseLeftButtonDown += OnMarkerMouseDown;
                marker.MouseLeftButtonUp += OnMarkerMouseUp;
                marker.MouseMove += OnMarkerMouseMove;
                marker.LostMouseCapture += OnMarkerLostCapture;
                // Mark the right-click handled - otherwise it bubbles to the
                // timeline background's MouseRightButtonDown which manually
                // opens its own context menu ("Add split here" / "Play from
                // here") and pre-empts WPF's automatic ContextMenu opening
                // for the marker. Result: right-clicking a marker showed the
                // empty-timeline menu instead of marker-specific actions.
                marker.MouseRightButtonDown += (_, args) =>
                {
                    _vm.SelectMarker(m);
                    args.Handled = true;
                };
                // Selecting on button-down redraws the lane, so the button-up arrives at a new marker.
                // Open its menu here and handle the event, as segment bands do; otherwise it bubbles to
                // the background, which opens "Add split here" instead.
                marker.MouseRightButtonUp += (_, args) =>
                {
                    args.Handled = true;
                    if (!_vm.CanInteract || marker.ContextMenu is not { } menu) return;
                    menu.PlacementTarget = this;
                    menu.IsOpen = true;
                };
                marker.ContextMenu = BuildMarkerContextMenu(m);
                marker.ToolTip = BuildMarkerTooltip(m);
                System.Windows.Controls.ToolTipService.SetInitialShowDelay(marker, 250);
            }
            Canvas.SetLeft(marker, XOf(m.TimeUs, width) - 15);
            Canvas.SetTop(marker, 0);
            Panel.SetZIndex(marker, m.IsSelected ? 5 : 2);
            MarkerLane.Children.Add(marker);
        }
    }

    private static object BuildMarkerTooltip(Split split)
    {
        // First line: the marker's current time. Second line (when refined):
        // where it used to be + delta + confidence, so the user can read
        // "what refinement did" without a banner.
        var lines = new System.Collections.Generic.List<string>
        {
            FormatTimeMs(split.TimeUs),
        };
        if (split.OriginalTimeUs is { } orig && orig != split.TimeUs)
        {
            var delta = split.TimeUs - orig;
            var sign = delta >= 0 ? "+" : "";
            lines.Add($"refined from {FormatTimeMs(orig)} ({sign}{delta / 1000.0:0.0} ms)");
        }
        if (split.Confidence is { } c && c != Confidence.Neutral)
            lines.Add($"confidence: {c}");
        if (split.Confirmed) lines.Add("confirmed");
        return string.Join("\n", lines);
    }

    private System.Windows.Controls.ContextMenu BuildMarkerContextMenu(Split split)
    {
        var menu = new System.Windows.Controls.ContextMenu();
        var confirm = new MenuItem
        {
            Header = split.Confirmed ? "Unconfirm split" : "Confirm split",
            InputGestureText = "C",
        };
        confirm.Click += (_, _) =>
        {
            if (_vm is null || !_vm.CanEdit) return;
            if (split.Confirmed) ConfirmedMarkerUnlockRequested?.Invoke(this, split);
            else _vm.CommandStack.Execute(new ToggleConfirmedCommand(split));
        };
        menu.Items.Add(confirm);

        var refine = new MenuItem { Header = "Refine this split", InputGestureText = "R" };
        refine.Click += (_, _) => RefineRequested?.Invoke(this, split);
        menu.Items.Add(refine);

        menu.Items.Add(new Separator());

        var prev = new MenuItem { Header = "−1 frame" };
        prev.Click += (_, _) => NudgeRequested?.Invoke(this, (split, -1));
        menu.Items.Add(prev);
        var next = new MenuItem { Header = "+1 frame" };
        next.Click += (_, _) => NudgeRequested?.Invoke(this, (split, +1));
        menu.Items.Add(next);

        menu.Items.Add(new Separator());

        var delete = new MenuItem { Header = "Delete split", InputGestureText = "Del" };
        delete.Click += (_, _) =>
        {
            if (_vm is null || !_vm.CanEdit) return;
            _vm.CommandStack.Execute(new DeleteSplitCommand(_vm, split));
            _vm.ClearSelection();
        };
        menu.Items.Add(delete);
        return menu;
    }

    /// <summary>Raised when the user picks "Refine this split".</summary>
    public event EventHandler<Split>? RefineRequested;
    public event EventHandler<Split>? ConfirmedMarkerUnlockRequested;
    /// <summary>Raised on ±N-frame nudge. Item2 is the signed step count.</summary>
    public event EventHandler<(Split split, int direction)>? NudgeRequested;
    /// <summary>Raised when the user wants to move the playhead.
    /// <list type="bullet">
    /// <item><c>StartPlaying</c> - true for "Play from here"/"Play segment"
    ///   context-menu actions, false for casual timeline clicks.</item>
    /// <item><c>Exact</c> - true when the target is a precise time the user
    ///   has placed (marker click, segment-edge click). False for empty-
    ///   timeline clicks where keyframe alignment is fine and faster.</item>
    /// </list></summary>
    public event EventHandler<(long TimeUs, bool StartPlaying, bool Exact, long? StopAtUs)>? SeekRequested;

    private void OnMarkerMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_vm is null || !_vm.CanEdit || sender is not SplitMarker fe || fe.Tag is not Split split) return;
        // Always record drag-start state, even for confirmed markers - a plain
        // click should just select, not trigger the unconfirm prompt. The
        // confirmed-marker check is deferred to OnMarkerMouseMove, fired only
        // when the user has actually moved past the drag threshold.
        _draggingSplit = split;
        _draggingVisual = fe;
        _dragStartUs = split.TimeUs;
        _dragCurrentUs = split.TimeUs;
        _dragWidth = LayoutRoot.ActualWidth;
        _dragStartPoint = e.GetPosition(LayoutRoot);
        _dragMovedPastThreshold = false;
        fe.CaptureMouse();
        e.Handled = true;
    }

    private void OnMarkerMouseMove(object sender, MouseEventArgs e)
    {
        if (_draggingSplit is null || _draggingVisual is null || _vm is null
            || e.LeftButton != MouseButtonState.Pressed) return;
        var now = e.GetPosition(LayoutRoot);
        var dxPx = now.X - _dragStartPoint.X;
        if (!_dragMovedPastThreshold)
        {
            if (Math.Abs(dxPx) < DragThresholdPx) return;
            _dragMovedPastThreshold = true;
            // First time crossing the drag threshold on a confirmed marker:
            // surface the unlock prompt instead of moving. Release capture
            // and abort the drag so the user re-attempts after unconfirming.
            // Snap the marker visual back to the model's TimeUs first -
            // otherwise any incidental displacement during the drag attempt
            // stays on screen until the next full Redraw, making it look
            // like the marker was moved when the user said "No".
            if (_draggingSplit.Confirmed && !_draggingSplit.IsBookend)
            {
                var split = _draggingSplit;
                var visual = _draggingVisual;
                visual.ReleaseMouseCapture();
                _draggingSplit = null;
                _draggingVisual = null;
                Canvas.SetLeft(visual, XOf(split.TimeUs, _dragWidth) - 15);
                ConfirmedMarkerUnlockRequested?.Invoke(this, split);
                return;
            }
        }
        var deltaUs = (long)Math.Round((dxPx / _dragWidth) * _vm.DurationUs);
        var candidate = _dragStartUs + deltaUs;
        candidate = ClampAgainstNeighbors(_draggingSplit, candidate);
        if (candidate == _dragCurrentUs) return;
        _dragCurrentUs = candidate;

        // Mid-drag, only move the captured visual. The model is committed once
        // on mouse-up so drag does not dirty/autosave/rebuild timeline state.
        Canvas.SetLeft(_draggingVisual, XOf(candidate, _dragWidth) - 15);
    }

    private void OnMarkerMouseUp(object sender, MouseButtonEventArgs e)
    {
        var split = _draggingSplit;
        var visual = _draggingVisual;
        _draggingSplit = null;
        _draggingVisual = null;

        if (split is null || _vm is null) return;
        visual?.ReleaseMouseCapture();

        if (!_dragMovedPastThreshold)
        {
            // Ctrl+click toggles, Shift+click selects a range; neither moves the playhead.
            var modifiers = Keyboard.Modifiers;
            if (modifiers.HasFlag(ModifierKeys.Control) || modifiers.HasFlag(ModifierKeys.Shift))
            {
                if (modifiers.HasFlag(ModifierKeys.Shift)) _vm.SelectMarkerRange(split);
                else _vm.ToggleMarkerSelection(split);
                Redraw();
                e.Handled = true;
                return;
            }
            // Click, not drag - select the marker AND seek the video preview
            // to it. SelectMarker only updates the VM's PlayheadUs; the host
            // (MainWindow) needs the SeekRequested signal to call LibVLC's
            // seek. StartPlaying=false because the user clicked, not "Play
            // from here".
            _vm.SelectMarker(split);
            // Markers are precise positions (chapter-imported, refined, or
            // user-placed). Exact seek lands ON the marker time, not on
            // the nearest preceding keyframe (~500 ms off in fast-seek mode).
            SeekRequested?.Invoke(this, (split.TimeUs, StartPlaying: false, Exact: true, StopAtUs: null));
            Redraw();
            e.Handled = true;
            return;
        }

        // Commit move as a single undoable command. The model has not changed
        // during drag, so this is the first dirty/autosave-triggering edit.
        var finalUs = _dragCurrentUs;
        if (finalUs != _dragStartUs)
            _vm.CommandStack.Execute(new MoveSplitCommand(_vm, split, _dragStartUs, finalUs));
        Redraw();
        e.Handled = true;
    }

    // Alt+Tab or a dialog takes the mouse without a button-up. Forget the drag, or the next
    // button-up over a marker would commit it. No redraw here: this can run inside one.
    private void OnMarkerLostCapture(object sender, MouseEventArgs e)
    {
        if (_draggingSplit is not { } split || !ReferenceEquals(sender, _draggingVisual)) return;
        _draggingSplit = null;
        _draggingVisual = null;
        Canvas.SetLeft((UIElement)sender, XOf(split.TimeUs, _dragWidth) - 15);
    }

    private void CancelDrag()
    {
        if (_draggingSplit is not null)
        {
            _draggingSplit = null;
            _draggingVisual = null;
            Redraw();
        }
    }

    /// <summary>
    /// Hard invariant: splits cannot cross neighbors and must
    /// stay inside [0, duration]. Refuse at the neighbor's position rather
    /// than allowing a swap.
    /// </summary>
    private long ClampAgainstNeighbors(Split split, long candidateUs)
    {
        if (_vm is null) return candidateUs;
        var sorted = _vm.Markers.OrderBy(m => m.TimeUs).ToList();
        var idx = sorted.IndexOf(split);
        long minUs = idx > 0 ? sorted[idx - 1].TimeUs + 1 : 0;
        long maxUs = idx < sorted.Count - 1 ? sorted[idx + 1].TimeUs - 1 : _vm.DurationUs;
        return FrameSnap.SnapWithin(candidateUs, _vm.FrameRate, _vm.FrameStartPhaseUs, minUs, maxUs) ?? split.TimeUs;
    }

    private void OnTimelineHover(object sender, MouseEventArgs e)
    {
        if (_vm is null) return;
        TrackScrub(e);
        var width = LayoutRoot.ActualWidth;
        if (width <= 0) return;
        var pos = e.GetPosition(LayoutRoot);
        if (pos.X < 0 || pos.X > width) { HoverCanvas.Visibility = Visibility.Collapsed; return; }

        var timeUs = TimeOfX(pos.X, width);
        timeUs = FrameSnap.Clamp(timeUs, 0, _vm.DurationUs);
        DrawHoverIndicator(pos.X, timeUs);
    }

    private void OnTimelineLeave(object sender, MouseEventArgs e)
    {
        HoverCanvas.Visibility = Visibility.Collapsed;
    }

    private Rectangle? _hoverLine;
    private Border? _hoverChip;
    private TextBlock? _hoverLabel;

    private void DrawHoverIndicator(double x, long timeUs)
    {
        EnsureHoverVisuals();
        if (_hoverLine is null || _hoverChip is null || _hoverLabel is null) return;

        HoverCanvas.Visibility = Visibility.Visible;
        _hoverLine.Height = Math.Max(0, LayoutRoot.ActualHeight - 14);
        Canvas.SetLeft(_hoverLine, x - 0.5);
        Canvas.SetTop(_hoverLine, 0);

        _hoverLabel.Text = FormatTimeMs(_vm!.ToDisplayTime(timeUs));
        // Measure to position smartly: don't let the chip overflow the right edge.
        _hoverChip.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var chipWidth = _hoverChip.DesiredSize.Width;
        var chipX = Math.Min(Math.Max(0, x + 6), LayoutRoot.ActualWidth - chipWidth);
        Canvas.SetLeft(_hoverChip, chipX);
        Canvas.SetTop(_hoverChip, -4);
    }

    private void EnsureHoverVisuals()
    {
        if (_hoverLine is not null) return;

        var subtle = (Brush)(Application.Current.TryFindResource("Border.Strong") ?? Brushes.DimGray);
        var primary = (Brush)(Application.Current.TryFindResource("Text.Primary") ?? Brushes.White);
        var surface = (Brush)(Application.Current.TryFindResource("Bg.Elevated") ?? Brushes.Black);
        var border = (Brush)(Application.Current.TryFindResource("Border.Strong") ?? Brushes.Gray);

        _hoverLine = new Rectangle
        {
            Width = 1,
            Fill = subtle,
            Opacity = 0.7,
        };

        _hoverLabel = new TextBlock
        {
            FontFamily = (FontFamily)(Application.Current.TryFindResource("Font.Mono") ?? new FontFamily("Consolas")),
            FontSize = 11,
            Foreground = primary,
        };
        _hoverChip = new Border
        {
            Background = surface,
            BorderBrush = border,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(3),
            Padding = new Thickness(6, 2, 6, 2),
            Child = _hoverLabel,
        };

        HoverCanvas.Children.Clear();
        HoverCanvas.Children.Add(_hoverLine);
        HoverCanvas.Children.Add(_hoverChip);
    }

    private static string FormatTimeMs(long us)
    {
        var totalSec = us / 1_000_000;
        var h = (int)(totalSec / 3600);
        var m = (int)((totalSec % 3600) / 60);
        var sec = (int)(totalSec % 60);
        var ms = (int)((us % 1_000_000) / 1_000);
        var basePart = h > 0 ? $"{h}:{m:00}:{sec:00}" : $"{m:00}:{sec:00}";
        return $"{basePart}.{ms:000}";
    }

    private void OnBackgroundClicked(object sender, MouseButtonEventArgs e)
    {
        if (e.Handled || _vm is null) return;
        _vm.ClearSelection();

        // Standard video-editor behavior: clicking an empty timeline area
        // seeks the playhead to that position. SeekRequested bubbles up to
        // the host (MainWindow) which seeks LibVLC.
        var width = LayoutRoot.ActualWidth;
        if (width > 0)
        {
            var pos = e.GetPosition(LayoutRoot);
            var timeUs = FrameSnap.Clamp(TimeOfX(pos.X, width), 0, _vm.DurationUs);
            _vm.PlayheadUs = timeUs;
            // Empty-area click - keyframe alignment is fine, prioritize speed.
            SeekRequested?.Invoke(this, (timeUs, StartPlaying: false, Exact: false, StopAtUs: null));
        }
        Redraw();
        ArmScrub(e);
    }

    // -------------------------------------------------------------------
    // Drag to scrub (empty timeline or segment bands; markers drag themselves)
    // -------------------------------------------------------------------

    /// <summary>A left-button drag passed the drag threshold; the host pauses and enters scrub mode.</summary>
    public event EventHandler? ScrubStarted;
    /// <summary>The drag moved to this source time.</summary>
    public event EventHandler<long>? ScrubMoved;
    /// <summary>The drag ended at this source time; the host lands exactly there.</summary>
    public event EventHandler<long>? ScrubEnded;

    private bool _scrubArmed;
    private bool _scrubActive;
    private Point _scrubStartPoint;
    private long _scrubLastUs;

    // Capture on the surface, not the clicked band: selection redraws replace the bands.
    private void ArmScrub(MouseButtonEventArgs e)
    {
        if (_vm is null || _vm.DurationUs <= 0) return;
        _scrubArmed = true;
        _scrubActive = false;
        _scrubStartPoint = e.GetPosition(LayoutRoot);
        _scrubLastUs = _vm.PlayheadUs;
        Surface.CaptureMouse();
    }

    private long ScrubTimeAt(MouseEventArgs e)
    {
        var width = LayoutRoot.ActualWidth;
        var x = Math.Clamp(e.GetPosition(LayoutRoot).X, 0, width);
        return FrameSnap.Clamp(TimeOfX(x, width), 0, _vm!.DurationUs);
    }

    private void TrackScrub(MouseEventArgs e)
    {
        if (!_scrubArmed || _vm is null || e.LeftButton != MouseButtonState.Pressed || LayoutRoot.ActualWidth <= 0) return;
        if (!_scrubActive)
        {
            if (Math.Abs(e.GetPosition(LayoutRoot).X - _scrubStartPoint.X) < DragThresholdPx) return;
            _scrubActive = true;
            ScrubStarted?.Invoke(this, EventArgs.Empty);
        }
        var timeUs = ScrubTimeAt(e);
        if (timeUs == _scrubLastUs) return;
        _scrubLastUs = timeUs;
        ScrubMoved?.Invoke(this, timeUs);
    }

    private void OnSurfaceMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_scrubArmed) return;
        var wasActive = _scrubActive;
        _scrubArmed = false;
        _scrubActive = false;
        Surface.ReleaseMouseCapture();
        if (wasActive && _vm is not null && LayoutRoot.ActualWidth > 0)
        {
            ScrubEnded?.Invoke(this, ScrubTimeAt(e));
            e.Handled = true;
        }
    }

    // Alt+Tab or a dialog takes the mouse without a button-up: land where the drag last was.
    private void OnSurfaceLostCapture(object sender, MouseEventArgs e)
    {
        if (!_scrubArmed) return;
        var wasActive = _scrubActive;
        _scrubArmed = false;
        _scrubActive = false;
        if (wasActive) ScrubEnded?.Invoke(this, _scrubLastUs);
    }

    private void OnBackgroundContextMenu(object sender, MouseButtonEventArgs e)
    {
        if (e.Handled || _vm is null || !_vm.CanEdit) return;
        var pos = e.GetPosition(LayoutRoot);
        var width = LayoutRoot.ActualWidth;
        if (width <= 0) return;
        var timeUs = TimeOfX(pos.X, width);
        timeUs = FrameSnap.Clamp(timeUs, 0, _vm.DurationUs);

        var menu = new System.Windows.Controls.ContextMenu();
        var add = new MenuItem { Header = $"Add split here ({timeUs / 1_000_000.0:0.00}s)", InputGestureText = "S" };
        add.Click += (_, _) =>
        {
            if (_vm is null) return;
            var snapped = FrameSnap.Snap(timeUs, _vm.FrameRate, _vm.FrameStartPhaseUs);
            var minDelta = (long)Math.Round(1_000_000.0 / Math.Max(1.0, _vm.FrameRate.AsDouble));
            if (!_vm.Markers.Any(m => Math.Abs(m.TimeUs - snapped) < minDelta))
                _vm.CommandStack.Execute(new AddSplitCommand(_vm, snapped, SplitSource.Manual));
        };
        menu.Items.Add(add);
        var play = new MenuItem { Header = "Play from here", InputGestureText = "Enter" };
        play.Click += (_, _) => SeekRequested?.Invoke(this, (timeUs, StartPlaying: true, Exact: false, StopAtUs: null));
        menu.Items.Add(play);
        menu.IsOpen = true;
        e.Handled = true;
    }

    // -------------------------------------------------------------------
    // Playhead
    // -------------------------------------------------------------------

    private void DrawPlayhead(double width)
    {
        PlayheadCanvas.Children.Clear();
        if (_vm is null) return;
        var x = XOf(_vm.PlayheadUs, width);

        var accent = (Brush)(Application.Current.TryFindResource("Accent.Base") ?? Brushes.DodgerBlue);
        var accentColor = ((SolidColorBrush)accent).Color;

        // Playback can report a position before the first layout pass.
        var totalH = Math.Max(0, LayoutRoot.ActualHeight - 14);
        var line = new Rectangle
        {
            Width = 1.5,
            Height = totalH,
            Fill = accent,
            Effect = new DropShadowEffect { BlurRadius = 6, ShadowDepth = 0, Color = accentColor, Opacity = 0.55 },
        };
        Canvas.SetLeft(line, x - 0.75);
        Canvas.SetTop(line, 0);
        PlayheadCanvas.Children.Add(line);

        // Diamond cap sits INSIDE the marker lane (the parent Border has
        // CornerRadius=4 which clips content extending above the top edge -
        // see screenshot regression). Position the centre at y=6 so the
        // whole 10×10 diamond fits within the marker lane's vertical band.
        var cap = new Polygon
        {
            Points = new PointCollection { new(0, -5), new(5, 0), new(0, 5), new(-5, 0) },
            Fill = accent,
            Stroke = Brushes.White,
            StrokeThickness = 1.5,
        };
        Canvas.SetLeft(cap, x);
        Canvas.SetTop(cap, 6);
        PlayheadCanvas.Children.Add(cap);
    }

    private static string FormatTime(double s, bool withFrames)
    {
        var h = (int)(s / 3600);
        var m = (int)((s % 3600) / 60);
        var sec = (int)(s % 60);
        var basePart = h > 0
            ? $"{h}:{m:00}:{sec:00}"
            : $"{m:00}:{sec:00}";
        if (!withFrames) return basePart;
        var frames = (int)((s % 1.0) * 30);
        return $"{basePart}.{frames:00}";
    }
}
