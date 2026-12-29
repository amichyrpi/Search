using System.Windows.Automation;

namespace Search.Windows;

internal sealed partial class InspectorView
{
    private readonly Grid primaryTools = new();
    private readonly DockPanel drawer = new() { Visibility = Visibility.Collapsed };
    private readonly Grid drawerContents = new();
    private readonly RowDefinition drawerRow = new() { Height = new GridLength(0) };
    private readonly GridSplitter drawerGrip = new()
    {
        Height = 4, HorizontalAlignment = HorizontalAlignment.Stretch, ResizeDirection = GridResizeDirection.Rows,
        Visibility = Visibility.Collapsed
    };
    private readonly TextBox drawerFilter = new();
    private readonly DockPanel searchDrawer = new();
    private readonly Button clearDrawer = Design.Button("Clear", "Clear drawer console", () => { });
    private readonly Button drawerConsoleButton = Design.Button("Console", "Drawer console", () => { });
    private readonly Button drawerSearchButton = Design.Button("Search", "Drawer search", () => { });
    private readonly TextBlock consoleInMain = Design.Text("The Console is shown in the main panel.", "Muted");
    private enum DrawerTab { Console, Search, Rendering, Sensors, Conditions, Blocking, Extensions }
    private DrawerTab drawerTab;
    private readonly Dictionary<DrawerTab, Button> drawerTabs = [];
    private readonly Dictionary<DrawerTab, FrameworkElement> drawerPanels = [];
    private double drawerRatio = 0.42;
    private bool DrawerOpen => drawer.Visibility == Visibility.Visible;
    private bool SearchingDrawer => DrawerOpen && drawerTab == DrawerTab.Search;
    private bool ConsoleBelow => DrawerOpen && drawerTab == DrawerTab.Console && tool != InspectorTool.Console;
    private string ConsoleQuery => ConsoleBelow ? drawerFilter.Text : filter.Text;
    private Action<InspectorDock> moveDock = null!;
    private Action toggleDevice = null!;
    private readonly ScaleTransform inspectorScale = new();

    private Grid BuildShell(double scale)
    {
        var shell = new Grid();
        shell.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        shell.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        shell.RowDefinitions.Add(drawerRow);
        Grid.SetRow(drawerGrip, 1);
        Grid.SetRow(drawer, 2);
        AutomationProperties.SetName(drawerGrip, "Resize developer tools drawer");
        AutomationProperties.SetAutomationId(drawer, "WebInspectorDrawer");
        Design.Use(drawerGrip, Control.BackgroundProperty, "Hairline");
        drawerGrip.DragCompleted += (_, _) =>
        {
            if (shell.ActualHeight > 4)
                drawerRatio = Math.Clamp(drawer.ActualHeight / (shell.ActualHeight - 4), 0.2, 0.8);
            SizeDrawer();
        };
        shell.Children.Add(body);
        shell.Children.Add(drawerGrip);
        shell.Children.Add(drawer);
        var strip = new DockPanel { Margin = new Thickness(8, 3, 8, 3) };
        DockPanel.SetDock(strip, Dock.Top);
        Design.Use(strip, Panel.BackgroundProperty, "Frame");
        var close = ToolIcon("M3,3 L13,13 M13,3 L3,13", "Close drawer (Esc)", () => ShowDrawer(null));
        DockPanel.SetDock(close, Dock.Right);
        clearDrawer.Click += (_, _) => messages.Clear();
        SetEntry(drawerFilter, "WebInspectorDrawerFilter", "Filter console messages");
        drawerFilter.TextChanged += (_, _) => visibleMessages.Refresh();
        strip.Children.Add(close);
        var choices = new StackPanel { Orientation = Orientation.Horizontal };
        void AddDrawerTab(DrawerTab key, Button button)
        {
            CompactTab(button);
            drawerTabs.Add(key, button);
            AutomationProperties.SetAutomationId(button, "WebInspector" + key + (key is DrawerTab.Console or DrawerTab.Search ? "TabBelow" : ""));
            button.Click += (_, _) => ShowDrawer(key);
            choices.Children.Add(button);
        }
        AddDrawerTab(DrawerTab.Console, drawerConsoleButton);
        AddDrawerTab(DrawerTab.Search, drawerSearchButton);
        if (FullToolsEnabled)
        {
            AddDrawerTab(DrawerTab.Rendering, Design.Button("Rendering", "Rendering diagnostics", () => { }));
            AddDrawerTab(DrawerTab.Sensors, Design.Button("Sensors", "Emulate location and orientation", () => { }));
            AddDrawerTab(DrawerTab.Conditions, Design.Button("Network conditions", "Network conditions", () => { }));
            AddDrawerTab(DrawerTab.Blocking, Design.Button("Request blocking", "Request blocking", () => { }));
            AddDrawerTab(DrawerTab.Extensions, Design.Button("Extensions", "Extension panels", () => { }));
        }
        strip.Children.Add(new ScrollViewer
        {
            Content = choices, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled
        });
        drawer.Children.Add(Toolbar(strip));
        var consoleTools = new DockPanel();
        DockPanel.SetDock(consoleTools, Dock.Top);
        consoleTools.Children.Add(clearDrawer);
        consoleTools.Children.Add(drawerFilter);
        drawer.Children.Add(consoleTools);
        drawer.Children.Add(drawerContents);
        drawerContents.Children.Add(searchDrawer);
        consoleInMain.HorizontalAlignment = HorizontalAlignment.Center;
        consoleInMain.VerticalAlignment = VerticalAlignment.Center;
        drawerContents.Children.Add(consoleInMain);
        var layer = WithQuickOpen(shell);
        layer.Children.Add(shortcutSettings);
        inspectorScale.ScaleX = inspectorScale.ScaleY = scale is >= 0.5 and <= 3 ? scale : 1;
        layer.LayoutTransform = inspectorScale;
        return layer;
    }

    private void ZoomInspector(int step)
    {
        inspectorScale.ScaleX = inspectorScale.ScaleY = InspectorLayout.Zoomed(inspectorScale.ScaleX, step);
        Target.RememberInspectorZoom(inspectorScale.ScaleX);
    }

    private void SizeDrawer()
    {
        var shell = (Grid)drawer.Parent;
        shell.RowDefinitions[0].Height = new GridLength(DrawerOpen ? 1 - drawerRatio : 1, GridUnitType.Star);
        drawerRow.Height = new GridLength(DrawerOpen ? drawerRatio : 0, GridUnitType.Star);
    }

    private void ShowDrawer(DrawerTab? tab, bool focus = true)
    {
        if (tab is { } key && key is not (DrawerTab.Console or DrawerTab.Search))
        {
            if (!FullToolsEnabled || key == DrawerTab.Sensors && !Target.IsDeveloperLiteTarget) return;
            if (!drawerPanels.ContainsKey(key))
            {
                var content = key switch
                {
                    DrawerTab.Rendering => BuildRenderingDrawer(),
                    DrawerTab.Sensors => BuildSensorsDrawer(),
                    DrawerTab.Conditions => BuildConditionsDrawer(),
                    DrawerTab.Blocking => BuildBlockingDrawer(),
                    DrawerTab.Extensions => BuildExtensionDrawer(),
                    _ => throw new ArgumentOutOfRangeException(nameof(tab))
                };
                FrameworkElement container = key == DrawerTab.Extensions ? content :
                    new ScrollViewer { Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
                drawerPanels.Add(key, container);
                drawerContents.Children.Add(container);
            }
        }
        if (tab != null) drawerTab = tab.Value;
        drawer.Visibility = drawerGrip.Visibility = tab == null ? Visibility.Collapsed : Visibility.Visible;
        SizeDrawer();
        if (SearchingDrawer != (sourceResults.Parent == searchDrawer))
        {
            foreach (var item in new FrameworkElement[] { sourceSearchBar, sourceSearchStatus, sourceResults })
                ((Panel)item.Parent).Children.Remove(item);
            if (SearchingDrawer)
            {
                searchDrawer.Children.Add(sourceSearchBar);
                searchDrawer.Children.Add(sourceSearchStatus);
                searchDrawer.Children.Add(sourceResults);
                sourceSearchAll.Visibility = Visibility.Collapsed;
                sourceSearchAll.IsChecked = true;
                sourceTree.Visibility = Visibility.Visible;
                if (sourceFiles.Length == 0) _ = RefreshSources();
            }
            else
            {
                sourcesPane.Children.Insert(0, sourceSearchBar);
                sourcesPane.Children.Insert(1, sourceSearchStatus);
                sourceNavigator.Children.Add(sourceResults);
                sourceSearchAll.Visibility = Visibility.Visible;
                sourceSearchAll.IsChecked = false;
            }
        }
        ArrangeDrawer();
        if (!focus) return;
        if (!DrawerOpen) FocusTool();
        else if (SearchingDrawer) { sourceQuery.Focus(); sourceQuery.SelectAll(); }
        else if (drawerTab != DrawerTab.Console) drawerTabs[drawerTab].Focus();
        else prompt.Focus();
    }

    private void ArrangeDrawer()
    {
        MonitorSourceResponses();
        var host = ConsoleBelow ? drawerContents : primaryTools;
        if (consolePane.Parent != host)
        {
            ((Panel)consolePane.Parent).Children.Remove(consolePane);
            host.Children.Add(consolePane);
        }
        searchDrawer.Visibility = SearchingDrawer ? Visibility.Visible : Visibility.Collapsed;
        foreach (var (key, panel) in drawerPanels)
            panel.Visibility = DrawerOpen && drawerTab == key ? Visibility.Visible : Visibility.Collapsed;
        consoleInMain.Visibility = DrawerOpen && drawerTab == DrawerTab.Console && tool == InspectorTool.Console
            ? Visibility.Visible : Visibility.Collapsed;
        consolePane.Visibility = ConsoleBelow || tool == InspectorTool.Console ? Visibility.Visible : Visibility.Collapsed;
        drawerFilter.Visibility = clearDrawer.Visibility = ConsoleBelow ? Visibility.Visible : Visibility.Collapsed;
        foreach (var (key, button) in drawerTabs)
            PaintTab(button, drawerTab == key);
        if (DrawerOpen) drawerTabs[drawerTab].BringIntoView();
        visibleMessages.Refresh();
    }

    // Keep diagnostics on the inspected page when the drawer is collapsed.
    // Queue resets with the other per-tab overrides before a new inspector opens.
    private readonly HashSet<string> renderingOverlays = [];
    private readonly List<Action<LiteEmulation>> refreshRendering = [];
    private StackPanel? renderingChoices;
    private bool syncingRendering;

    internal void RefreshRenderingChoices()
    {
        if (renderingChoices != null)
            renderingChoices.Visibility = Target.SupportsDeveloperLite ? Visibility.Visible : Visibility.Collapsed;
        if (refreshRendering.Count == 0) return;
        syncingRendering = true;
        try
        {
            var state = Target.DeveloperLite?.RenderingState ?? new LiteEmulation(MobileTouch: false);
            foreach (var refresh in refreshRendering) refresh(state);
        }
        finally { syncingRendering = false; }
    }

    private void EmulationChoice(Panel group, string id, string label, string[] options,
        Func<LiteEmulation, int> read, Func<LiteEmulation, int, LiteEmulation> set)
    {
        var picker = new ComboBox { ItemsSource = options, MinWidth = 128 };
        AutomationProperties.SetAutomationId(picker, "WebInspectorEmulate" + id);
        AutomationProperties.SetName(picker, label);
        picker.SelectionChanged += (_, _) =>
        {
            if (syncingRendering || !picker.IsVisible || picker.SelectedIndex < 0) return;
            var index = picker.SelectedIndex;
            Target.OpenDeveloperLite()?.RenderAs(current => set(current, index));
        };
        refreshRendering.Add(current => picker.SelectedIndex = read(current));
        group.Children.Add(PreferenceRow(label, picker));
    }

    private StackPanel BuildSensorsDrawer()
    {
        var group = new StackPanel { Margin = new Thickness(12, 6, 12, 8) };
        var locations = LiteLocation.Presets.ToList();
        var orientations = LiteOrientation.Presets.ToList();
        EmulationChoice(group, "Location", "Location", ["No override", .. locations.Select(preset => preset.Name)],
            state => state.Location == null ? 0 : locations.IndexOf(state.Location) + 1,
            (state, index) => state with { Location = index == 0 ? null : locations[index - 1] });
        EmulationChoice(group, "Orientation", "Orientation", ["No override", .. orientations.Select(preset => preset.Name)],
            state => state.Orientation == null ? 0 : orientations.IndexOf(state.Orientation) + 1,
            (state, index) => state with { Orientation = index == 0 ? null : orientations[index - 1] });
        var note = Design.Text("Location emulation still requires the site’s permission to use your location.", "Muted");
        note.TextWrapping = TextWrapping.Wrap;
        group.Children.Add(note);
        RefreshRenderingChoices();
        return group;
    }

    private static object OverlayArguments(string method, bool enabled) =>
        method is "Overlay.setShowPaintRects" or "Overlay.setShowLayoutShiftRegions"
            ? new { result = enabled } : new { show = enabled };

    private StackPanel BuildRenderingDrawer()
    {
        var group = new StackPanel { Margin = new Thickness(12, 6, 12, 8) };
        var status = Design.Text("", "Muted");
        status.TextWrapping = TextWrapping.Wrap;
        void Option(string caption, string suffix)
        {
            var option = Design.Tick(caption, false);
            option.Margin = new Thickness(0, 3, 0, 3);
            AutomationProperties.SetAutomationId(option, "WebInspectorRendering" + suffix);
            group.Children.Add(option);
            option.Click += async (_, _) =>
            {
                var enable = option.IsChecked == true;
                var method = "Overlay.setShow" + suffix;
                option.IsEnabled = false;
                status.Text = "";
                if (enable) renderingOverlays.Add(method);
                var success = inspectedCore is { } core && Target.CanUseInspector &&
                    (!enable || await Target.ApplyInspectorProtocolSetting(this, core, "DOM.enable", new { }) &&
                        !dead && await Target.ApplyInspectorProtocolSetting(this, core, "Overlay.enable", new { })) &&
                    !dead && await Target.ApplyInspectorProtocolSetting(this, core, method, OverlayArguments(method, enable));
                if (dead) return;
                if (success != enable) renderingOverlays.Remove(method);
                option.IsChecked = renderingOverlays.Contains(method);
                option.IsEnabled = true;
                if (!success) status.Text = $"Couldn’t change {caption} on this page.";
            };
        }
        Option("Paint flashing", "PaintRects");
        Option("Layout shift regions", "LayoutShiftRegions");
        Option("Frame rendering stats", "FPSCounter");
        Option("Layer borders", "DebugBorders");
        Option("Scrolling performance issues", "ScrollBottleneckRects");
        renderingChoices = new StackPanel();
        group.Children.Add(renderingChoices);
        EmulationChoice(renderingChoices, "Colors", "Color scheme", ["No override", "Light", "Dark"],
            state => (int)state.ColorScheme, (state, index) => state with { ColorScheme = (LiteColorScheme)index });
        EmulationChoice(renderingChoices, "Motion", "Reduced motion", ["No override", "Reduce"],
            state => state.ReducedMotion ? 1 : 0, (state, index) => state with { ReducedMotion = index == 1 });
        EmulationChoice(renderingChoices, "Vision", "Vision",
            ["No override", "Blurred vision", "Protanopia", "Deuteranopia", "Tritanopia", "Achromatopsia"],
            state => (int)state.Vision, (state, index) => state with { Vision = (LiteVision)index });
        RefreshRenderingChoices();
        group.Children.Add(status);
        return group;
    }

    private void CloseRendering()
    {
        if (inspectedCore is { } core)
            foreach (var method in renderingOverlays)
                _ = Target.ApplyInspectorProtocolSetting(this, core, method, OverlayArguments(method, false), closing: true);
        renderingOverlays.Clear();
    }

    private void FocusConsole()
    {
        if (tool == InspectorTool.Console) prompt.Focus();
        else ShowDrawer(DrawerTab.Console);
    }

    internal bool TryInspectorKey(Key key, ModifierKeys modifiers)
    {
        if (SettingsShown) return SettingsKey(key, modifiers);
        if (tool == InspectorTool.Network && NetworkSuggestionKey(key, modifiers)) return true;
        if (quickBox.IsVisible && modifiers is ModifierKeys.None or ModifierKeys.Shift &&
            key is Key.Up or Key.Down or Key.Enter or Key.Escape)
        {
            QuickKey(key);
            return true;
        }
        switch (key, modifiers)
        {
            case (Key.Escape, ModifierKeys.None) when conditionEditor.IsKeyboardFocusWithin: CloseConditionEditor(); return true;
            case (Key.Escape, ModifierKeys.None) when tool == InspectorTool.Performance && (linkFrom != null || annotationBar.IsVisible):
                CancelAnnotation();
                performanceList.Focus();
                return true;
            case (Key.Enter, ModifierKeys.None or ModifierKeys.Shift) when performanceQuery.IsKeyboardFocusWithin:
                FindPerformance(modifiers == ModifierKeys.Shift ? InspectorFind.Previous : InspectorFind.Next);
                return true;
            case (Key.Escape, ModifierKeys.None) when tool == InspectorTool.Performance && performanceFindBar.IsVisible:
                ClosePerformanceFind();
                return true;
            case (Key.Escape, ModifierKeys.None) when tool == InspectorTool.Sources && EditingCopy && !DrawerOpen:
                HideCopies(); FocusSources(); return true;
            case (Key.S, ModifierKeys.Control) when tool == InspectorTool.Sources && EditingCopy &&
                KeepsEditingKey(key, modifiers): _ = SaveCopies(false); return true;
            case (Key.Escape, ModifierKeys.None) when tool == InspectorTool.Network && networkList.SelectedItem != null &&
                !drawer.IsKeyboardFocusWithin: networkList.SelectedIndex = -1; return true;
            case (Key.Enter, ModifierKeys.Control) when snippetEditor.IsKeyboardFocusWithin:
                if (editingSnippet != null) RunSnippet(editingSnippet);
                return true;
            case (Key.F, ModifierKeys.Control) when searchDrawer.IsKeyboardFocusWithin:
                sourceQuery.Focus();
                sourceQuery.SelectAll();
                return true;
            case (Key.OemQuestion, ModifierKeys.Shift) when Keyboard.FocusedElement is TextBox: return false;
        }
        var action = Bindings.Resolve(Gesture(key, modifiers), KeyPanel, out var removed);
        if (action.HasValue) return DispatchShortcut(action.Value);
        if (removed || TryNumberedInspectorPanel(key, modifiers)) return true;
        if (drawer.IsKeyboardFocusWithin || snippetEditor.IsKeyboardFocusWithin || copyPane.IsKeyboardFocusWithin || quickBox.IsVisible) return false;
        if (SearchingDrawer && tool == InspectorTool.Sources && key == Key.F && modifiers == ModifierKeys.Control)
            ShowDrawer(null, focus: false);
        return TrySourceKey(key, modifiers);
    }

    private IEnumerable<SourceChoice> CommandRows()
    {
        SourceChoice Row(string title, string group, Action run, string shortcut = "") =>
            new(title, Run: run, Category: group, Shortcut: shortcut);
        foreach (var tab in tabs.Children.OfType<Border>().Where(tab => tab.Visibility != Visibility.Collapsed))
        {
            var panel = (InspectorTool)tab.Tag;
            yield return Row("Show " + (panel == InspectorTool.CSSOverview ? "CSS overview" : panel.ToString()),
                "Panel", () => SelectTool(panel));
        }
        yield return Row("Toggle drawer", "Drawer", () => ShowDrawer(DrawerOpen ? null : drawerTab), Shortcut(DeveloperShortcutAction.ToggleDrawer));
        yield return Row("Show Shortcuts", "Settings", OpenShortcutSettings, Shortcut(DeveloperShortcutAction.Settings));
        yield return Row((NumberKeysSwitchPanels ? "Disable " : "Enable ") + NumberKeysLabel, "Global",
            () => SetPanelNumberKeys(!NumberKeysSwitchPanels));
        yield return Row("Show Search", "Drawer", () => ShowDrawer(DrawerTab.Search));
        if (FullToolsEnabled) yield return Row("Show Rendering", "Drawer", () => ShowDrawer(DrawerTab.Rendering));
        if (FullToolsEnabled)
        {
            yield return Row("Show Network conditions", "Drawer", () => ShowDrawer(DrawerTab.Conditions));
            yield return Row("Show Request blocking", "Drawer", () => ShowDrawer(DrawerTab.Blocking));
            if (HasExtensionTools) yield return Row("Show Extension panels", "Drawer", () => ShowDrawer(DrawerTab.Extensions));
            yield return Row("Go offline", "Network", () => _ = SetNetworkPreset("offline"));
            yield return Row("Go online", "Network", () => _ = SetNetworkPreset("unrestricted"));
            yield return Row("Enable fast 4G throttling", "Network", () => _ = SetNetworkPreset("fast4G"));
            yield return Row("Enable slow 4G throttling", "Network", () => _ = SetNetworkPreset("slow4G"));
            yield return Row("Enable 3G throttling", "Network", () => _ = SetNetworkPreset("threeG"));
        }
        if (FullToolsEnabled && Target.IsDeveloperLiteTarget)
        {
            yield return Row("Show Sensors", "Drawer", () => ShowDrawer(DrawerTab.Sensors));
            void Render(Func<LiteEmulation, LiteEmulation> change) => Target.OpenDeveloperLite()?.RenderAs(change);
            foreach (var scheme in Enum.GetValues<LiteColorScheme>())
                yield return Row(scheme == LiteColorScheme.Default ? "Do not emulate CSS prefers-color-scheme" :
                    "Emulate CSS prefers-color-scheme: " + scheme.ToString().ToLowerInvariant(), "Rendering",
                    () => Render(state => state with { ColorScheme = scheme }));
            yield return Row("Emulate CSS prefers-reduced-motion: reduce", "Rendering",
                () => Render(state => state with { ReducedMotion = true }));
            yield return Row("Do not emulate CSS prefers-reduced-motion", "Rendering",
                () => Render(state => state with { ReducedMotion = false }));
            foreach (var vision in Enum.GetValues<LiteVision>())
                yield return Row(vision switch
                {
                    LiteVision.Default => "Do not emulate any vision deficiency",
                    LiteVision.Blurred => "Emulate blurred vision",
                    _ => "Emulate " + vision.ToString().ToLowerInvariant()
                }, "Rendering", () => Render(state => state with { Vision = vision }));
        }
        yield return Row("Select an element in the page to inspect it", "Elements", () =>
        {
            SelectTool(InspectorTool.Elements);
            _ = TogglePick();
        });
        yield return Row("Capture screenshot", "Screenshot", () => _ = SaveScreenshot(CaptureKind.Visible));
        yield return Row("Capture full size screenshot", "Screenshot", () => _ = SaveScreenshot(CaptureKind.Page));
        yield return Row("Capture area screenshot", "Screenshot", () => _ = SaveScreenshot(CaptureKind.Area));
        yield return Row("Capture node screenshot", "Screenshot", () => _ = SaveScreenshot(CaptureKind.Element));
        yield return Row("Create new snippet", "Sources", () => EditSnippet(snippets.Create()));
        yield return Row("Search in all files", "Sources", () => ShowDrawer(DrawerTab.Search), Shortcut(DeveloperShortcutAction.SearchAllFiles));
        if (sourceMatches.Count > 0)
        {
            yield return Row("Expand all search results", "Search", () => SetSourceResultsExpanded(true),
                Shortcut(DeveloperShortcutAction.ExpandSearchResults));
            yield return Row("Collapse all search results", "Search", () => SetSourceResultsExpanded(false),
                Shortcut(DeveloperShortcutAction.CollapseSearchResults));
        }
        yield return Row("Open file", "Sources", () => ShowQuickOpen(""), Shortcut(DeveloperShortcutAction.OpenFile));
        if (copyButton.IsEnabled) yield return Row("Edit local copy", "Sources", EditSourceCopy);
        if (sourceCopies.Count > 0)
        {
            yield return Row("Show local copies", "Sources", ShowCopies);
            yield return Row("Save all", "Sources", () => _ = SaveCopies(true), Shortcut(DeveloperShortcutAction.SaveAll));
        }
        yield return Row("Go to line", "Sources", () => ShowQuickOpen(":"), Shortcut(DeveloperShortcutAction.GoToLine));
        yield return Row("Go to symbol", "Sources", () => ShowQuickOpen("@"), Shortcut(DeveloperShortcutAction.GoToSymbol));
        yield return Row("Clear console", "Console", messages.Clear, Shortcut(DeveloperShortcutAction.ClearConsole));
        yield return Row("Focus console", "Console", FocusConsole, Shortcut(DeveloperShortcutAction.FocusConsole));
        if (FullToolsEnabled && !performanceBusy)
        {
            SourceChoice PerformanceCommand(string title, DeveloperShortcutAction action) =>
                Row(title, "Performance", () => { SelectTool(InspectorTool.Performance); DispatchShortcut(action); }, Shortcut(action));
            yield return PerformanceCommand(RecordingPerformance ? "Stop recording performance" : "Start recording performance",
                DeveloperShortcutAction.RecordPerformance);
            if (!RecordingPerformance)
            {
                yield return PerformanceCommand("Start profiling and reload page", DeveloperShortcutAction.RecordReload);
                yield return PerformanceCommand("Load profile", DeveloperShortcutAction.LoadProfile);
                if (performanceProfile != null)
                {
                    yield return PerformanceCommand("Save profile", DeveloperShortcutAction.SaveProfile);
                    yield return PerformanceCommand("Search the timeline", DeveloperShortcutAction.SearchPerformance);
                }
            }
        }
        yield return Row(preserveConsole ? "Do not preserve log upon navigation" : "Preserve log upon navigation",
            "Console", () => preserveConsole = !preserveConsole);
        var paused = debugger.PauseReason != null;
        yield return Row(paused ? "Resume script execution" : "Pause script execution", "Debugger",
            () => RunDebugger(paused ? "Debugger.resume" : "Debugger.pause"), Shortcut(DeveloperShortcutAction.PauseResume));
        if (paused)
        {
            yield return Row("Step over next function call", "Debugger", () => RunDebugger("Debugger.stepOver"), Shortcut(DeveloperShortcutAction.StepOver));
            yield return Row("Step", "Debugger", StepNext, Shortcut(DeveloperShortcutAction.Step));
            yield return Row("Step into next function call", "Debugger", () => RunDebugger("Debugger.stepInto"), Shortcut(DeveloperShortcutAction.StepInto));
            yield return Row("Step out of current function", "Debugger", () => RunDebugger("Debugger.stepOut"), Shortcut(DeveloperShortcutAction.StepOut));
            yield return Row("Select next call frame", "Debugger", () => Frame(1), Shortcut(DeveloperShortcutAction.NextCallFrame));
            yield return Row("Select previous call frame", "Debugger", () => Frame(-1), Shortcut(DeveloperShortcutAction.PreviousCallFrame));
        }
        yield return Row(activeBreakpoints ? "Deactivate breakpoints" : "Activate breakpoints", "Debugger",
            () => _ = ToggleBreakpointsActive(), Shortcut(DeveloperShortcutAction.ToggleBreakpoints));
        yield return Row(recordNetwork ? "Stop recording network log" : "Record network log", "Network",
            ToggleNetworkRecording, Shortcut(DeveloperShortcutAction.RecordNetwork));
        yield return Row("Clear network log", "Network", ClearNetwork);
        if (deviceToggle.Visibility != Visibility.Collapsed)
            yield return Row("Toggle device toolbar", "Mobile", toggleDevice, Shortcut(DeveloperShortcutAction.ToggleDeviceToolbar));
        foreach (var dock in new[] { InspectorDock.Left, InspectorDock.Bottom, InspectorDock.Right })
            yield return Row("Dock " + dock.ToString().ToLowerInvariant(), "Global", () => moveDock(dock));
        yield return Row("Toggle dock side", "Global", () => moveDock(Placement == InspectorDock.Bottom ? InspectorDock.Right : InspectorDock.Bottom),
            Shortcut(DeveloperShortcutAction.ToggleDockSide));
        yield return Row("Zoom in", "Global", () => ZoomInspector(1), Shortcut(DeveloperShortcutAction.ZoomIn));
        yield return Row("Zoom out", "Global", () => ZoomInspector(-1), Shortcut(DeveloperShortcutAction.ZoomOut));
        yield return Row("Reset zoom level", "Global", () => ZoomInspector(0), Shortcut(DeveloperShortcutAction.ResetZoom));
        yield return Row("Reload page", "Global", () => Target.Core?.Reload(), "Ctrl+R");

        void Frame(int direction)
        {
            var index = debuggerFrames.SelectedIndex + direction;
            if (index >= 0 && index < debuggerFrames.Items.Count) debuggerFrames.SelectedIndex = index;
        }
    }

    private DeveloperSnippets snippets = null!;
    private DeveloperSnippets.Snippet? editingSnippet;
    private readonly DockPanel snippetEditor = new() { Visibility = Visibility.Collapsed };
    private readonly TextBox snippetTitle = new();
    private readonly TextBox snippetText = new()
    {
        AcceptsReturn = true, AcceptsTab = true, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto
    };
    private readonly TextBlock snippetError = Design.Text("Choose a unique, nonempty name.", "Muted", 11);

    private Grid WithSnippets(Grid split)
    {
        snippets = Target.InspectorSnippets();
        var layer = new Grid();
        layer.Children.Add(split);
        BuildCopyEditor(layer);
        layer.Children.Add(snippetEditor);
        Design.Use(snippetEditor, Panel.BackgroundProperty, "Ground");
        var bar = new DockPanel();
        DockPanel.SetDock(bar, Dock.Top);
        snippetEditor.Children.Add(bar);
        var back = Design.Button("Files", "Return to source files", CloseSnippet);
        var run = Design.Button("Run", "Run snippet (Ctrl+Enter)", () =>
        {
            if (editingSnippet != null) RunSnippet(editingSnippet);
        });
        var remove = Design.Button("Delete", "Delete snippet", () =>
        {
            if (editingSnippet != null && snippets.Items.Remove(editingSnippet)) Target.RememberInspectorSnippets();
            CloseSnippet();
        });
        bar.Children.Add(back);
        DockPanel.SetDock(remove, Dock.Right);
        DockPanel.SetDock(run, Dock.Right);
        bar.Children.Add(remove);
        bar.Children.Add(run);
        SetEntry(snippetTitle, "WebInspectorSnippetTitle", "Snippet name");
        bar.Children.Add(snippetTitle);
        snippetError.Visibility = Visibility.Collapsed;
        DockPanel.SetDock(snippetError, Dock.Top);
        snippetEditor.Children.Add(snippetError);
        snippetTitle.TextChanged += (_, _) =>
        {
            if (editingSnippet is not { } snippet) return;
            var valid = snippets.Rename(snippet, snippetTitle.Text);
            snippetError.Visibility = valid ? Visibility.Collapsed : Visibility.Visible;
            if (valid) Target.RememberInspectorSnippets();
        };
        StyleList(snippetText, "WebInspectorSnippetText", "JavaScript snippet");
        snippetText.FontFamily = ChromeFonts.Mono;
        snippetText.TextChanged += (_, _) =>
        {
            if (editingSnippet is not { } snippet || !snippets.Items.Contains(snippet)) return;
            snippet.Text = snippetText.Text;
            Target.RememberInspectorSnippets();
        };
        snippetEditor.Children.Add(snippetText);
        return layer;
    }

    private void EditSnippet(DeveloperSnippets.Snippet snippet)
    {
        if (!snippets.Items.Contains(snippet)) return;
        HideCopies();
        ShowTool(InspectorTool.Sources);
        editingSnippet = null;
        snippetTitle.Text = snippet.Name;
        snippetText.Text = snippet.Text;
        snippetText.IsUndoEnabled = false;
        snippetText.IsUndoEnabled = true;
        snippetError.Visibility = Visibility.Collapsed;
        editingSnippet = snippet;
        snippetEditor.Visibility = Visibility.Visible;
        Target.RememberInspectorSnippets();
        snippetText.Focus();
    }

    private void CloseSnippet()
    {
        editingSnippet = null;
        snippetEditor.Visibility = Visibility.Collapsed;
        FocusSources();
    }

    private void RunSnippet(DeveloperSnippets.Snippet snippet)
    {
        if (!snippets.Items.Contains(snippet) || string.IsNullOrWhiteSpace(snippet.Text)) return;
        FocusConsole();
        _ = Evaluate(snippet.Text);
    }
}
