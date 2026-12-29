using System.Windows.Automation;
using System.Windows.Threading;
using Microsoft.Win32;

namespace Search.Windows;

internal sealed partial class TabPage
{
    internal void RememberPerformanceSidebar(bool shown)
    {
        if (Tab.Private) return;
        app.Prefs.InspectorPerformanceSidebar = shown;
        app.Dirty();
    }

    internal void RememberPerformanceOptions(bool memory, bool disableSamples, bool dimThirdParties)
    {
        if (Tab.Private) return;
        app.Prefs.InspectorPerformanceMemory = memory;
        app.Prefs.InspectorDisableJavaScriptSamples = disableSamples;
        app.Prefs.InspectorDimThirdParties = dimThirdParties;
        app.Dirty();
    }
}

internal sealed partial class InspectorView
{
    private readonly DockPanel performancePane = new() { Margin = new Thickness(5, 3, 5, 3) };
    private readonly DeveloperPerformanceChart performanceChart = new();
    private readonly DeveloperPerformanceHistory performanceHistory = new();
    private readonly CheckBox performanceScreenshots = Design.Tick("Screenshots", false);
    private readonly Canvas performanceFilmstrip = new() { Height = 40, ClipToBounds = true, Visibility = Visibility.Collapsed };
    private readonly Dictionary<DeveloperPerformanceScreenshot, ImageSource?> performanceImages = [];
    private readonly ComboBox performanceRecordings = new() { MaxWidth = 210, MinWidth = 85 };
    private readonly ComboBox performanceMode = new() { ItemsSource = new[] { "Event log", "Bottom-up", "Call tree", "Annotations", "Network", "Memory", "Insights", "By domain", "By category", "Custom tracks" }, SelectedIndex = 0 };
    private readonly WrapPanel annotationBar = new() { Visibility = Visibility.Collapsed };
    private readonly TextBox annotationText = new() { Width = 180, MaxLength = 120 };
    private Button addNote = null!, linkEntry = null!, deleteNote = null!;
    private DeveloperPerformanceEvent? linkFrom;
    private PerformanceRange annotationRange;
    private readonly WrapPanel performanceFindBar = new() { Visibility = Visibility.Collapsed };
    private readonly TextBox performanceQuery = new() { MinWidth = 84, Width = 152 };
    private Button showPerformanceFind = null!, previousPerformanceMatch = null!, nextPerformanceMatch = null!;
    private readonly TextBlock performanceCount = Design.Text("", "Muted", 11);
    private readonly TextBlock performanceStatus = Design.Text("", "Muted", 12);
    private readonly TextBlock performanceDetail = Design.Text("", "Ink", 12);
    private Button performanceSource = null!;
    private readonly ListBox performanceList = new();
    private readonly StackPanel performanceCrumbs = new() { Orientation = Orientation.Horizontal };
    private readonly DispatcherTimer performanceTimer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(250) };
    private Button recordPerformance = null!, reloadPerformance = null!, loadPerformance = null!, savePerformance = null!, clearPerformance = null!;
    private CheckBox performanceMemory = null!, noSamples = null!;
    private CheckBox dimThirdParties = null!;
    private DeveloperPerformanceCapture? performanceCapture;
    private readonly DeveloperPerformanceBreadcrumbs performanceWindow = new(1);
    private DeveloperPerformanceProfile? performanceProfile;
    private bool performanceBusy;
    private bool profilingReload;
    private int[] performanceMatches = [];
    private HashSet<int> performanceHighlights = [];
    private int performanceHit = -1;
    private bool RecordingPerformance => performanceCapture != null;

    private void BuildPerformance(Preferences prefs)
    {
        AutomationProperties.SetAutomationId(performancePane, "WebInspectorPerformance");
        var bar = new WrapPanel();
        DockPanel.SetDock(bar, Dock.Top);
        performancePane.Children.Add(bar);
        Button Command(string name, string label, string title, Action run, WrapPanel? parent = null)
        {
            var button = Design.Button(label, title, run);
            button.Padding = new Thickness(6, 2, 6, 2);
            AutomationProperties.SetAutomationId(button, "WebInspectorPerformance" + name);
            (parent ?? bar).Children.Add(button);
            return button;
        }
        recordPerformance = Command("Record", "● Record", "Start recording", () => _ = TogglePerformance());
        reloadPerformance = Command("Reload", "↻ Reload", "Start profiling and reload page", () => _ = TogglePerformance(true));
        clearPerformance = Command("Clear", "Clear", "Clear recording history", ClearPerformance);
        savePerformance = Command("Save", "Save", "Save profile", () => _ = TransferPerformance(false));
        loadPerformance = Command("Load", "Load", "Load profile", () => _ = TransferPerformance(true));
        Command("Metrics", "Live metrics", "Measure this page now", () => _ = ReadLiveMetrics());
        ConfigureFlameChart();
        AutomationProperties.SetName(performanceRecordings, "Recording history");
        AutomationProperties.SetAutomationId(performanceRecordings, "WebInspectorPerformanceHistory");
        performanceRecordings.ToolTip = "The last five recordings in this inspector";
        performanceRecordings.SelectionChanged += (_, _) =>
        {
            if (performanceRecordings.SelectedItem is DeveloperPerformanceProfile selected) ShowProfile(selected);
        };
        bar.Children.Add(performanceRecordings);
        performanceScreenshots.Margin = new Thickness(6, 0, 0, 0);
        performanceScreenshots.ToolTip = "Capture this tab’s viewport while recording. Saved profiles include these images.";
        AutomationProperties.SetAutomationId(performanceScreenshots, "WebInspectorPerformanceScreenshots");
        AutomationProperties.SetHelpText(performanceScreenshots, (string)performanceScreenshots.ToolTip);
        bar.Children.Add(performanceScreenshots);
        performanceMemory = Design.Tick("Memory", prefs.InspectorPerformanceMemory);
        noSamples = Design.Tick("Disable JavaScript samples", prefs.InspectorDisableJavaScriptSamples);
        dimThirdParties = Design.Tick("Dim 3rd parties", prefs.InspectorDimThirdParties);
        AutomationProperties.SetAutomationId(dimThirdParties, "WebInspectorPerformanceDimThirdParties");
        dimThirdParties.ToolTip = "Dim work from other sites in the main timeline";
        dimThirdParties.Click += (_, _) => UpdateThirdPartyDimming();
        foreach (var preference in new[] { performanceMemory, noSamples, dimThirdParties })
        {
            bar.Children.Add(preference);
            preference.Margin = new Thickness(6, 0, 0, 0);
            preference.Click += (_, _) => Target.RememberPerformanceOptions(performanceMemory.IsChecked == true,
                noSamples.IsChecked == true, dimThirdParties.IsChecked == true);
        }
        AutomationProperties.SetAutomationId(performanceMemory, "WebInspectorPerformanceMemory");
        AutomationProperties.SetAutomationId(noSamples, "WebInspectorPerformanceDisableSamples");

        var find = new WrapPanel();
        DockPanel.SetDock(find, Dock.Top);
        performancePane.Children.Add(find);
        AutomationProperties.SetName(performanceMode, "Performance view");
        AutomationProperties.SetAutomationId(performanceMode, "WebInspectorPerformanceMode");
        performanceMode.SelectionChanged += (_, _) => RenderPerformanceList();
        find.Children.Add(performanceMode);
        showPerformanceFind = Command("Find", "Find", "Find in timeline", () => FindPerformance(InspectorFind.Field), find);
        AutomationProperties.SetAutomationId(performanceFindBar, "WebInspectorPerformanceFindBar");
        AutomationProperties.SetName(performanceFindBar, "Timeline search");
        SetEntry(performanceQuery, "WebInspectorPerformanceQuery", "Find in timeline", hasPlaceholder: true);
        var field = new Grid { Margin = new Thickness(6, 0, 0, 0) };
        field.Children.Add(performanceQuery);
        field.Children.Add(Design.Placeholder(performanceQuery, "Find in timeline"));
        performanceFindBar.Children.Add(field);
        performanceQuery.TextChanged += (_, _) => SearchPerformance(jump: true);
        previousPerformanceMatch = Command("Previous", "↑", "Previous timeline match (Shift+Enter)",
            () => FindPerformance(InspectorFind.Previous), performanceFindBar);
        nextPerformanceMatch = Command("Next", "↓", "Next timeline match (Enter)",
            () => FindPerformance(InspectorFind.Next), performanceFindBar);
        AutomationProperties.SetAutomationId(performanceCount, "WebInspectorPerformanceCount");
        AutomationProperties.SetLiveSetting(performanceCount, AutomationLiveSetting.Polite);
        performanceCount.Margin = new Thickness(5, 0, 5, 0);
        performanceCount.VerticalAlignment = VerticalAlignment.Center;
        performanceFindBar.Children.Add(performanceCount);
        Command("FindCancel", "Cancel", "Close timeline search", () => ClosePerformanceFind(), performanceFindBar);
        addNote = Command("Annotate", "Note", "Add annotation to the selected event or zoom range", BeginAnnotation, find);
        linkEntry = Command("Link", "Link", "Link two events", LinkPerformanceEvents, find);
        deleteNote = Command("DeleteNote", "Remove", "Delete selected annotation", DeleteAnnotation, find);
        deleteNote.Visibility = Visibility.Collapsed;
        find.Children.Add(performanceCrumbs);
        DockPanel.SetDock(annotationBar, Dock.Top);
        performancePane.Children.Add(annotationBar);
        SetEntry(annotationText, "WebInspectorPerformanceNote", "Annotation label");
        annotationBar.Children.Add(annotationText);
        Command("AddNote", "Add annotation", "Add annotation", SaveAnnotation, annotationBar);
        Command("CancelNote", "Cancel", "Cancel annotation", CancelAnnotation, annotationBar);
        annotationText.PreviewKeyDown += (_, args) =>
        {
            if (args.Key != Key.Enter) return;
            args.Handled = true;
            SaveAnnotation();
        };
        foreach (var label in new[] { performanceStatus, performanceDetail })
        {
            label.TextTrimming = TextTrimming.CharacterEllipsis;
            label.Margin = new Thickness(4, 3, 4, 3);
        }
        DockPanel.SetDock(performanceStatus, Dock.Top);
        performancePane.Children.Add(performanceStatus);
        var eventDetails = new DockPanel();
        DockPanel.SetDock(eventDetails, Dock.Bottom);
        performanceSource = Design.Button("Open source", "Open selected event in Sources", () => _ = RevealPerformanceSource());
        performanceSource.Visibility = Visibility.Collapsed;
        performanceSource.Cursor = Cursors.Hand;
        performanceSource.MaxWidth = 240;
        AutomationProperties.SetAutomationId(performanceSource, "WebInspectorPerformanceSource");
        DockPanel.SetDock(performanceSource, Dock.Right);
        eventDetails.Children.Add(performanceSource);
        eventDetails.Children.Add(performanceDetail);
        performancePane.Children.Add(eventDetails);
        AutomationProperties.SetAutomationId(performanceStatus, "WebInspectorPerformanceStatus");
        AutomationProperties.SetAutomationId(performanceDetail, "WebInspectorPerformanceDetail");
        AutomationProperties.SetAutomationId(performanceFilmstrip, "WebInspectorPerformanceFilmstrip");
        AutomationProperties.SetName(performanceFilmstrip, "Screenshots");
        performanceFilmstrip.SizeChanged += (_, _) => RenderPerformanceFilmstrip();
        performanceFilmstrip.Background = Brushes.Transparent;
        EnableFrameHover(performanceFilmstrip);
        EnableFrameHover(performanceChart);
        DockPanel.SetDock(performanceFilmstrip, Dock.Top);
        performancePane.Children.Add(performanceFilmstrip);
        performanceChart.Visibility = Visibility.Collapsed;
        performanceChart.Picked += SelectPerformanceEvent;
        performanceChart.Zoomed += range => { performanceWindow.Push(range); ShowPerformanceWindow(); };
        performanceChart.Reset += () => { performanceWindow.Select(0); ShowPerformanceWindow(); };
        var timeline = new Grid();
        timeline.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        timeline.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star), MinHeight = 32 });
        timeline.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        timeline.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star), MinHeight = 28 });
        var grip = new GridSplitter { HorizontalAlignment = HorizontalAlignment.Stretch, Height = 4,
            ResizeDirection = GridResizeDirection.Rows };
        Design.Use(grip, Control.BackgroundProperty, "Hairline");
        AutomationProperties.SetName(grip, "Resize performance timeline");
        grip.SetBinding(VisibilityProperty, new System.Windows.Data.Binding(nameof(Visibility)) { Source = performanceChart });
        Grid.SetRow(performanceChart, 1);
        Grid.SetRow(grip, 2);
        Grid.SetRow(performanceList, 3);
        timeline.Children.Add(performanceFindBar);
        timeline.Children.Add(performanceChart);
        timeline.Children.Add(grip);
        StyleList(performanceList, "WebInspectorPerformanceEvents", "Recorded timeline events");
        performanceList.FontFamily = ChromeFonts.Mono;
        performanceList.FontSize = 12;
        performanceList.SelectionChanged += (_, _) =>
        {
            var text = performanceList.SelectedItem is DeveloperPerformanceEvent item
                ? $"{item.Category} · {item.Type} · {item.Activity} · {item.Start:N2}–{item.End:N2} ms"
                : performanceList.SelectedItem?.ToString() ?? "";
            performanceDetail.ToolTip = performanceDetail.Text = text;
            UpdatePerformanceSourceLink();
            UpdateAnnotationControls();
            RedrawPerformance();
        };
        performanceList.PreviewKeyDown += (_, args) =>
        {
            if (args.Key != Key.Delete || performanceList.SelectedItem is not DeveloperPerformanceAnnotation) return;
            args.Handled = true;
            DeleteAnnotation();
        };
        timeline.Children.Add(performanceList);
        var split = new Grid();
        performanceSidebarColumn = new ColumnDefinition();
        split.ColumnDefinitions.Add(performanceSidebarColumn);
        split.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        sidebarButton = Command("SidebarToggle", "Sidebar", "Toggle performance sidebar", () =>
        {
            var show = performanceSidebar.Visibility != Visibility.Visible;
            Target.RememberPerformanceSidebar(show);
            SetPerformanceSidebar(show, split.ActualWidth);
        });
        split.Children.Add(BuildPerformanceSidebar(split, prefs));
        Grid.SetColumn(timeline, 1);
        split.Children.Add(timeline);
        performancePane.Children.Add(split);
        performanceTimer.Tick += (_, _) =>
        {
            if (performanceCapture is not { } recording) return;
            _ = recording.MeasureHeap();
            if (Target.CanUseInspector) _ = recording.CaptureFrame();
            PerformanceMessage($"Recording · {recording.Elapsed.TotalSeconds:N1} s" +
                (recording.Sampling ? " · JavaScript sampling" : " · Page timings only") +
                (performanceScreenshots.IsChecked == true ? $" · {FrameSummary(recording.FrameCount)}" : ""));
            if (recording.Elapsed.TotalMinutes >= 2) _ = TogglePerformance();
        };
        ClearPerformance();
    }

    private void PerformanceMessage(string text) => performanceStatus.ToolTip = performanceStatus.Text = text;

    private void UpdatePerformanceSourceLink()
    {
        if (performanceList.SelectedItem is not DeveloperPerformanceEvent { Source: { } source })
        {
            performanceSource.Visibility = Visibility.Collapsed;
            return;
        }
        var linked = LinkedSource(source, sanitized: true)?.Location ?? source;
        var suffix = linked.Line == null ? "" : ":" + linked.Line;
        var caption = SourceName(linked.Url) + suffix;
        var label = Design.Text(caption, "InspectorAccent", 12);
        label.TextDecorations = TextDecorations.Underline;
        label.TextTrimming = TextTrimming.CharacterEllipsis;
        performanceSource.Content = label;
        performanceSource.ToolTip = $"Open {linked.Url}{suffix} in Sources";
        AutomationProperties.SetName(performanceSource, "Open " + caption + " in Sources");
        performanceSource.Visibility = Visibility.Visible;
    }

    private async Task RevealPerformanceSource()
    {
        if (performanceList.SelectedItem is not DeveloperPerformanceEvent { Source: { } location }) return;
        if (!await OpenLinkedSource(location, InspectorTool.Performance) && !dead && tool == InspectorTool.Performance)
            performanceDetail.Text = "Source unavailable in the current document.";
    }

    private static string FrameSummary(int count) => count == 1 ? "1 screenshot" : $"{count} screenshots";

    private void UpdatePerformanceControls()
    {
        var idle = !performanceBusy && !RecordingPerformance;
        recordPerformance.Content = RecordingPerformance ? "■ Stop" : "● Record";
        var title = RecordingPerformance ? "Stop recording" : "Start recording";
        AutomationProperties.SetName(recordPerformance, title);
        recordPerformance.ToolTip = title + " (" + Shortcut(DeveloperShortcutAction.RecordPerformance) + ")";
        recordPerformance.IsEnabled = !performanceBusy;
        performanceRecordings.IsEnabled = clearPerformance.IsEnabled = idle && performanceHistory.Entries.Count > 0;
        performanceRecordings.Visibility = performanceHistory.Entries.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        reloadPerformance.IsEnabled = loadPerformance.IsEnabled = performanceMemory.IsEnabled = noSamples.IsEnabled = idle;
        performanceScreenshots.IsEnabled = idle;
        savePerformance.IsEnabled = idle && performanceProfile != null;
        performanceMode.IsEnabled = idle && performanceProfile != null;
        showPerformanceFind.IsEnabled = performanceQuery.IsEnabled = idle && CanFindPerformance;
        UpdatePerformanceFindControls();
        UpdateAnnotationControls();
    }

    private void UpdateAnnotationControls()
    {
        var canAdd = !performanceBusy && !RecordingPerformance && performanceProfile is { Annotations.Count: < 256 };
        addNote.IsEnabled = canAdd;
        linkEntry.IsEnabled = canAdd && performanceList.SelectedItem is DeveloperPerformanceEvent;
        linkEntry.Content = linkFrom == null ? "Link" : "Link here";
        deleteNote.Visibility = performanceList.SelectedItem is DeveloperPerformanceAnnotation ? Visibility.Visible : Visibility.Collapsed;
    }

    private void BeginAnnotation()
    {
        if (!addNote.IsEnabled) return;
        annotationRange = performanceList.SelectedItem is DeveloperPerformanceEvent item
            ? new(item.Start, item.End) : performanceWindow.Current;
        annotationBar.Visibility = Visibility.Visible;
        annotationText.Focus();
    }

    private void CancelAnnotation()
    {
        annotationBar.Visibility = Visibility.Collapsed;
        annotationText.Clear();
        linkFrom = null;
        UpdateAnnotationControls();
    }

    private void SaveAnnotation()
    {
        var label = annotationText.Text.Trim();
        if (label.Length == 0) return;
        AddAnnotation(new(Guid.NewGuid(), label, annotationRange));
    }

    private void AddAnnotation(DeveloperPerformanceAnnotation annotation)
    {
        if (performanceProfile is not { Annotations.Count: < 256 } profile || performanceBusy || RecordingPerformance) return;
        profile.Annotations.Add(annotation);
        ShowPerformanceCards(annotations: true);
        CancelAnnotation();
        performanceMode.SelectedIndex = 3;
        RenderPerformanceList();
        performanceList.SelectedItem = annotation;
        performanceList.ScrollIntoView(annotation);
        performanceList.Focus();
        RedrawPerformance();
    }

    private void LinkPerformanceEvents()
    {
        if (performanceList.SelectedItem is not DeveloperPerformanceEvent entry) return;
        if (linkFrom == null)
        {
            linkFrom = entry;
            performanceDetail.Text = "Select another event and click Link here. Esc cancels.";
            UpdateAnnotationControls();
        }
        else if (linkFrom == entry) CancelAnnotation();
        else AddAnnotation(DeveloperPerformanceAnnotation.Link(linkFrom, entry));
    }

    private void DeleteAnnotation()
    {
        if (performanceList.SelectedItem is DeveloperPerformanceAnnotation note) RemovePerformanceAnnotation(note);
    }

    private void RemovePerformanceAnnotation(DeveloperPerformanceAnnotation note)
    {
        if (performanceProfile == null || performanceBusy || RecordingPerformance || !performanceProfile.Annotations.Remove(note)) return;
        RefreshPerformanceCards();
        RenderPerformanceList();
        UpdateAnnotationControls();
        RedrawPerformance();
    }

    private void ClearPerformance()
    {
        if (RecordingPerformance || performanceBusy) return;
        performanceHistory.Clear();
        performanceRecordings.ItemsSource = null;
        ResetPerformanceView();
        PerformanceMessage("Record page activity, profile a reload, or load a JSON trace.");
        UpdatePerformanceControls();
    }

    private void ResetPerformanceView()
    {
        performanceProfile = null;
        openPerformanceInsight = hoveredPerformanceInsight = null;
        RefreshPerformanceCards();
        ResetPerformanceFilmstrip();
        CancelAnnotation();
        performanceList.ItemsSource = null;
        ClosePerformanceFind(focusChart: false);
        performanceQuery.Clear();
        performanceChart.Visibility = Visibility.Collapsed;
        performanceChart.Update([], new PerformanceRange(0, 1), [], -1);
        performanceCrumbs.Children.Clear();
        performanceDetail.Text = performanceCount.Text = "";
    }

    private async Task TogglePerformance(bool reload = false)
    {
        if (dead || performanceBusy || inspectedCore is not { } core || reload && RecordingPerformance) return;
        if (coverageActive) { PerformanceMessage("Stop coverage recording first."); return; }
        performanceBusy = true;
        UpdatePerformanceControls();
        try
        {
            if (performanceCapture is { } recording)
            {
                performanceTimer.Stop();
                profilingReload = false;
                PerformanceMessage("Processing recording…");
                if (Target.CanUseInspector) await Task.WhenAny(recording.CaptureFrame(true), Task.Delay(1500));
                if (dead) return;
                var label = $"{Target.Source?.Host ?? "Recording"} · {DateTime.Now:T}";
                var profile = await recording.Stop(label, debugger.PauseReason != null, Target.Source?.AbsoluteUri);
                if (!dead) RememberProfile(profile);
            }
            else
            {
                if (!Target.CanUseInspector) return;
                ResetPerformanceView();
                performanceRecordings.SelectedIndex = -1;
                PerformanceMessage("Starting recording…");
                var capture = new DeveloperPerformanceCapture(core, noSamples.IsChecked != true, performanceMemory.IsChecked == true,
                    performanceScreenshots.IsChecked == true);
                performanceCapture = capture;
                await capture.Start();
                if (dead || performanceCapture != capture) return;
                if (reload)
                {
                    profilingReload = true;
                    core.Reload();
                }
                else if (Target.CanUseInspector) _ = capture.CaptureFrame();
                performanceTimer.Start();
                PerformanceMessage("Recording…");
                return;
            }
        }
        catch (Exception error) when (InspectorProtocol.Unavailable(error) || error is InvalidDataException or TimeoutException or FormatException)
        {
            if (!dead) PerformanceMessage(error is InvalidDataException ? error.Message : "Could not capture this page.");
        }
        finally
        {
            if (!performanceTimer.IsEnabled)
            {
                performanceCapture?.Dispose();
                performanceCapture = null;
                profilingReload = false;
            }
            performanceBusy = false;
            if (!dead) UpdatePerformanceControls();
        }
    }

    internal async void PerformanceLoaded()
    {
        if (!profilingReload || performanceCapture is not { } capture) return;
        profilingReload = false;
        await Task.Delay(350);
        if (!dead && performanceCapture == capture && !performanceBusy) await TogglePerformance();
    }

    private void ClosePerformance()
    {
        performanceTimer.Stop();
        performanceCapture?.Dispose();
        performanceCapture = null;
        performanceHistory.Clear();
        ResetPerformanceFilmstrip();
    }

    private void RememberProfile(DeveloperPerformanceProfile profile)
    {
        performanceHistory.Add(profile);
        performanceRecordings.ItemsSource = performanceHistory.Entries.ToArray();
        performanceRecordings.SelectedItem = profile;
    }

    private void ShowProfile(DeveloperPerformanceProfile profile)
    {
        CancelAnnotation();
        ResetPerformanceFilmstrip();
        performanceProfile = profile;
        openPerformanceInsight = hoveredPerformanceInsight = null;
        RefreshPerformanceCards();
        performanceCardsScroll.ScrollToTop();
        UpdateThirdPartyDimming();
        performanceWindow.Reset(profile.Duration);
        performanceChart.Visibility = Visibility.Visible;
        performanceHit = -1;
        SearchPerformance();
        performanceMode.SelectedIndex = 0;
        var summary = new List<string> { $"{profile.Duration:N1} ms", $"{profile.Events.Length:N0} events" };
        if (profile.Screenshots.Frames.Count > 0)
        {
            summary.Add(FrameSummary(profile.Screenshots.Frames.Count));
            performanceFilmstrip.Visibility = Visibility.Visible;
            RenderPerformanceFilmstrip();
        }
        foreach (var (name, title) in new[] { ("ScriptDuration", "Script"), ("LayoutDuration", "Layout"), ("RecalcStyleDuration", "Style") })
            if (profile.Metrics.TryGetValue(name, out var value)) summary.Add($"{title} {value:N1} ms");
        if (profile.Metrics.TryGetValue("JSHeapUsedSize", out var heap))
            summary.Add($"JS heap {heap / (1024 * 1024):N1} MiB");
        PerformanceMessage(string.Join("  ·  ", summary));
        ShowPerformanceWindow();
        UpdatePerformanceControls();
    }

    private void UpdateThirdPartyDimming() => performanceChart.SetDimmed(
        dimThirdParties.IsChecked == true && performanceProfile != null
            ? DeveloperPerformanceThirdParties.Dimmed(performanceProfile) : []);

    private void ResetPerformanceFilmstrip()
    {
        performanceFilmstrip.Children.Clear();
        performanceFilmstrip.Visibility = Visibility.Collapsed;
        performanceImages.Clear();
    }

    private ImageSource? ImageFor(DeveloperPerformanceScreenshot shot)
    {
        if (performanceImages.TryGetValue(shot, out var image)) return image;
        if (performanceImages.Count >= 48) performanceImages.Clear();
        return performanceImages[shot] = DeveloperPerformanceCapture.Preview(shot.Data);
    }

    private void EnableFrameHover(FrameworkElement host)
    {
        var fallback = host.ToolTip;
        var preview = new StackPanel();
        var picture = new Image { Height = 180, MaxWidth = 400, Stretch = Stretch.Uniform };
        var caption = new TextBlock { HorizontalAlignment = HorizontalAlignment.Center };
        preview.Children.Add(picture);
        preview.Children.Add(caption);
        ToolTipService.SetInitialShowDelay(host, 100);
        ToolTipService.SetShowDuration(host, 30_000);
        host.MouseMove += (_, args) =>
        {
            if (performanceProfile is not { Screenshots.Frames.Count: > 0 } profile || host.ActualWidth <= 0 ||
                args.LeftButton == MouseButtonState.Pressed) return;
            var range = host == performanceChart ? performanceWindow.Current : new PerformanceRange(0, profile.Duration);
            var time = range.Start + Math.Clamp(args.GetPosition(host).X / host.ActualWidth, 0, 1) * range.Span;
            if (profile.Screenshots.At(time) is not { } shot || ImageFor(shot) is not { } image)
            {
                host.ToolTip = fallback;
                return;
            }
            if (picture.Source == image && host.ToolTip == preview) return;
            picture.Source = image;
            caption.Text = "Screenshot at " + DeveloperPerformanceRuler.Label(shot.Time);
            host.ToolTip = preview;
        };
        void Clear()
        {
            host.ToolTip = fallback;
            picture.Source = null;
        }
        host.MouseLeave += (_, _) => Clear();
        host.IsVisibleChanged += (_, _) => Clear();
        performanceRecordings.SelectionChanged += (_, _) => Clear();
    }

    private void RenderPerformanceFilmstrip()
    {
        performanceFilmstrip.Children.Clear();
        var width = performanceFilmstrip.ActualWidth;
        if (dead || width <= 0 || performanceProfile is not { Screenshots.Frames.Count: > 0 } profile) return;
        var shots = profile.Screenshots;
        AutomationProperties.SetHelpText(performanceFilmstrip, FrameSummary(shots.Frames.Count));
        var first = ImageFor(shots.Frames[0]);
        var aspect = first == null ? 1.6 : first.Width / Math.Max(1, first.Height);
        var slot = Math.Clamp(performanceFilmstrip.Height * aspect + 2, 12, Math.Max(12, width));
        foreach (var (x, shot) in shots.Strip(profile.Duration, width, slot))
        {
            if (ImageFor(shot) is not { } image) continue;
            var title = "Screenshot at " + DeveloperPerformanceRuler.Label(shot.Time);
            var thumbnail = new Button
            {
                Content = new Image { Source = image, Stretch = Stretch.Uniform },
                Padding = new Thickness(0), Width = slot - 2, Height = performanceFilmstrip.Height,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                VerticalContentAlignment = VerticalAlignment.Stretch
            };
            AutomationProperties.SetName(thumbnail, title);
            thumbnail.Click += (_, _) =>
            {
                if (profile != performanceProfile) return;
                var closest = Array.FindLastIndex(profile.Events, entry => entry.Start <= shot.Time);
                if (profile.Events.Length > 0) SelectPerformanceEvent(Math.Max(0, closest));
                performanceDetail.Text = title;
            };
            Canvas.SetLeft(thumbnail, x);
            performanceFilmstrip.Children.Add(thumbnail);
        }
    }

    private void ShowPerformanceWindow()
    {
        performanceCrumbs.Children.Clear();
        for (var index = 0; index < performanceWindow.Ranges.Count; index++)
        {
            var position = index;
            var caption = (index == 0 ? "" : "› ") + performanceWindow.Label(index);
            var crumb = Design.Button(caption, caption, () => { performanceWindow.Select(position); ShowPerformanceWindow(); });
            if (position == performanceWindow.Active) crumb.FontWeight = FontWeights.Bold;
            performanceCrumbs.Children.Add(crumb);
        }
        RenderPerformanceList();
        RedrawPerformance();
    }

    private void RenderPerformanceList()
    {
        if (performanceProfile is not { } profile) return;
        var range = performanceWindow.Current;
        if (performanceMode.SelectedIndex == 0)
            performanceList.ItemsSource = profile.Events.Where((item, index) => !profile.Hides.Hidden.Contains(index) &&
                item.Start <= range.End && item.End >= range.Start).ToArray();
        else if (performanceMode.SelectedIndex == 3)
            performanceList.ItemsSource = profile.Annotations.OrderBy(annotation => annotation.Range.Start).ToArray();
        else if (performanceMode.SelectedIndex == 4)
            performanceList.ItemsSource = profile.Events.Where(item => item.Type is "NetworkRequest" or "Resource" &&
                item.Start <= range.End && item.End >= range.Start).ToArray();
        else if (performanceMode.SelectedIndex == 5)
            performanceList.ItemsSource = profile.Events.Where(item => item.HeapBytes.HasValue &&
                item.Start <= range.End && item.End >= range.Start).ToArray();
        else if (performanceMode.SelectedIndex >= 6)
            performanceList.ItemsSource = ExtraPerformanceRows(profile, range, performanceMode.SelectedIndex).ToArray();
        else performanceList.ItemsSource = profile.Activities(performanceMode.SelectedIndex == 1, range).ToArray();
        if (performanceList.Items.Count > 0) performanceList.SelectedIndex = 0;
    }

    private void RedrawPerformance()
    {
        if (performanceProfile is not { } profile) return;
        var index = performanceList.SelectedItem is DeveloperPerformanceEvent entry ? Array.IndexOf(profile.Events, entry) : -1;
        performanceChart.Update(profile.Events, performanceWindow.Current, performanceHighlights, index,
            profile.Annotations, performanceList.SelectedItem as DeveloperPerformanceAnnotation,
            performanceSidebar.Visibility == Visibility.Visible && !performanceAnnotationsShown
                ? (hoveredPerformanceInsight ?? openPerformanceInsight)?.Events : null, profile.Hides);
    }

    private bool CanFindPerformance => performanceProfile is { Events.Length: > 0 } && !RecordingPerformance;

    private void SearchPerformance(bool jump = false)
    {
        var current = performanceHit >= 0 ? performanceMatches[performanceHit] : -1;
        performanceMatches = performanceFindBar.Visibility != Visibility.Visible || performanceProfile == null ? [] :
            DeveloperPerformanceFind.Matches(performanceQuery.Text, performanceProfile.Events, performanceProfile.Hides.Hidden).ToArray();
        performanceHighlights = performanceMatches.ToHashSet();
        performanceHit = jump && performanceMatches.Length > 0 ? 0 : Array.IndexOf(performanceMatches, current);
        if (jump && performanceHit >= 0) RevealPerformanceMatch();
        UpdatePerformanceFindControls();
        RedrawPerformance();
    }

    private void UpdatePerformanceFindControls()
    {
        var canStep = !performanceBusy && CanFindPerformance && performanceMatches.Length > 0;
        previousPerformanceMatch.IsEnabled = nextPerformanceMatch.IsEnabled = canStep;
        var count = string.IsNullOrWhiteSpace(performanceQuery.Text) || performanceFindBar.Visibility != Visibility.Visible
            ? "" : DeveloperPerformanceFind.Status(performanceHit, performanceMatches.Length);
        if (performanceCount.Text != count) performanceCount.Text = count;
    }

    private void ClosePerformanceFind(bool focusChart = true)
    {
        if (performanceFindBar.Visibility != Visibility.Visible) return;
        performanceFindBar.Visibility = Visibility.Collapsed;
        SearchPerformance();
        if (focusChart)
        {
            if (performanceChart.IsVisible) performanceChart.Focus();
            else if (recordPerformance.IsEnabled) recordPerformance.Focus();
        }
    }

    private void FindPerformance(InspectorFind find)
    {
        if (!CanFindPerformance || performanceBusy) return;
        if (find == InspectorFind.Field)
        {
            performanceFindBar.Visibility = Visibility.Visible;
            SearchPerformance();
            performanceQuery.Focus();
            // The first show may still be waiting for the chart to arrange.
            if (!performanceQuery.IsKeyboardFocusWithin)
                _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
                {
                    if (tool == InspectorTool.Performance && performanceFindBar.IsVisible && performanceQuery.IsEnabled)
                    {
                        performanceQuery.Focus();
                        performanceQuery.SelectAll();
                    }
                });
            performanceQuery.SelectAll();
            return;
        }
        if (performanceFindBar.Visibility != Visibility.Visible || performanceMatches.Length == 0) return;
        performanceHit = DeveloperPerformanceFind.Step(performanceHit, performanceMatches.Length, find == InspectorFind.Previous);
        RevealPerformanceMatch();
        UpdatePerformanceFindControls();
        RedrawPerformance();
    }

    private void RevealPerformanceMatch()
    {
        var index = performanceMatches[performanceHit];
        var profile = performanceProfile!;
        var visible = performanceWindow.Current;
        var range = DeveloperPerformanceFind.Reveal(visible, profile.Duration, profile.Events[index]);
        if (range != visible)
        {
            performanceWindow.Push(range);
            ShowPerformanceWindow();
        }
        SelectPerformanceEvent(index);
        performanceChart.RevealRow(index);
    }

    private void SelectPerformanceEvent(int index)
    {
        if (performanceProfile is not { } profile || index < 0 || index >= profile.Events.Length) return;
        performanceMode.SelectedIndex = 0;
        var selected = profile.Events[index];
        if (!performanceList.Items.Contains(selected)) { performanceWindow.Select(0); ShowPerformanceWindow(); }
        performanceList.SelectedItem = selected;
        performanceList.ScrollIntoView(selected);
    }

    internal async Task<bool> TransferPerformance(bool load, string? path = null)
    {
        if (dead || RecordingPerformance || performanceBusy || !load && performanceProfile == null) return false;
        if (path == null)
        {
            const string filter = "Performance trace|*.json;*.cpuprofile";
            FileDialog picker = load ? new OpenFileDialog { Filter = filter } :
                new SaveFileDialog { Filter = "Performance trace|*.json", DefaultExt = ".json",
                    FileName = $"Trace-{DateTime.Now:yyyyMMdd-HHmmss}.json" };
            if (picker.ShowDialog(Window.GetWindow(this)) != true || dead) return false;
            path = picker.FileName;
        }
        performanceBusy = true;
        UpdatePerformanceControls();
        try
        {
            if (load)
            {
                var recording = await Task.Run(() => DeveloperPerformanceTrace.Import(
                    ImportFile.Read(path, DeveloperPerformanceTrace.ByteLimit), Path.GetFileName(path)));
                if (!dead) RememberProfile(recording);
            }
            else
            {
                var recording = performanceProfile!;
                var bytes = await Task.Run(() => DeveloperPerformanceTrace.Export(recording));
                if (dead) return false;
                await File.WriteAllBytesAsync(path, bytes);
                PerformanceMessage($"Saved {Path.GetFileName(path)}");
            }
            return !dead;
        }
        catch (Exception error) when (InspectorProtocol.Unavailable(error) ||
            error is IOException or InvalidDataException or UnauthorizedAccessException or FormatException or NotSupportedException)
        {
            if (!dead) PerformanceMessage(load ? "Could not load the profile. Choose a valid trace of up to 32 MiB." : "Could not save this profile.");
            return false;
        }
        finally
        {
            performanceBusy = false;
            if (!dead) UpdatePerformanceControls();
        }
    }
}
