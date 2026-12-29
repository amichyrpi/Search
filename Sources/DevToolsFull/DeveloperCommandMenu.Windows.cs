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
    private bool drawerSearch;
    private double drawerRatio = 0.42;
    private bool DrawerOpen => drawer.Visibility == Visibility.Visible;
    private bool SearchingDrawer => DrawerOpen && drawerSearch;
    private bool ConsoleBelow => DrawerOpen && !drawerSearch && tool != InspectorTool.Console;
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
        var strip = new DockPanel();
        DockPanel.SetDock(strip, Dock.Top);
        Design.Use(strip, Panel.BackgroundProperty, "Frame");
        var close = Design.Button(Design.Icon("\uE711"), "Close drawer (Esc)", () => ShowDrawer(null));
        DockPanel.SetDock(close, Dock.Right);
        drawerConsoleButton.Click += (_, _) => ShowDrawer(false);
        drawerSearchButton.Click += (_, _) => ShowDrawer(true);
        clearDrawer.Click += (_, _) => messages.Clear();
        SetEntry(drawerFilter, "WebInspectorDrawerFilter", "Filter console messages");
        drawerFilter.TextChanged += (_, _) => visibleMessages.Refresh();
        strip.Children.Add(close);
        strip.Children.Add(drawerConsoleButton);
        strip.Children.Add(drawerSearchButton);
        strip.Children.Add(clearDrawer);
        strip.Children.Add(drawerFilter);
        drawer.Children.Add(strip);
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

    private void ShowDrawer(bool? search, bool focus = true)
    {
        if (search != null) drawerSearch = search.Value;
        drawer.Visibility = drawerGrip.Visibility = search == null ? Visibility.Collapsed : Visibility.Visible;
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
        else prompt.Focus();
    }

    private void ArrangeDrawer()
    {
        var host = ConsoleBelow ? drawerContents : primaryTools;
        if (consolePane.Parent != host)
        {
            ((Panel)consolePane.Parent).Children.Remove(consolePane);
            host.Children.Add(consolePane);
        }
        searchDrawer.Visibility = SearchingDrawer ? Visibility.Visible : Visibility.Collapsed;
        consoleInMain.Visibility = DrawerOpen && !drawerSearch && tool == InspectorTool.Console
            ? Visibility.Visible : Visibility.Collapsed;
        consolePane.Visibility = ConsoleBelow || tool == InspectorTool.Console ? Visibility.Visible : Visibility.Collapsed;
        drawerFilter.Visibility = clearDrawer.Visibility = ConsoleBelow ? Visibility.Visible : Visibility.Collapsed;
        drawerConsoleButton.FontWeight = drawerSearch ? FontWeights.Normal : FontWeights.Bold;
        drawerSearchButton.FontWeight = drawerSearch ? FontWeights.Bold : FontWeights.Normal;
        visibleMessages.Refresh();
    }

    private void FocusConsole()
    {
        if (tool == InspectorTool.Console) prompt.Focus();
        else ShowDrawer(false);
    }

    internal bool TryInspectorKey(Key key, ModifierKeys modifiers)
    {
        if (SettingsShown) return SettingsKey(key, modifiers);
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
        yield return Row("Toggle drawer", "Drawer", () => ShowDrawer(DrawerOpen ? null : drawerSearch), Shortcut(DeveloperShortcutAction.ToggleDrawer));
        yield return Row("Show Shortcuts", "Settings", OpenShortcutSettings, Shortcut(DeveloperShortcutAction.Settings));
        yield return Row((NumberKeysSwitchPanels ? "Disable " : "Enable ") + NumberKeysLabel, "Global",
            () => SetPanelNumberKeys(!NumberKeysSwitchPanels));
        yield return Row("Show Search", "Drawer", () => ShowDrawer(true));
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
        yield return Row("Search in all files", "Sources", () => ShowDrawer(true), Shortcut(DeveloperShortcutAction.SearchAllFiles));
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
