using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows.Automation;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Threading;

namespace Search.Windows;

internal sealed partial class App
{
    internal DeveloperConsoleHistory ConsoleHistory { get; } = new();

    internal void RefreshWebInspectors()
    {
        foreach (var window in windows.ToArray()) window.RefreshWebInspector();
    }

    internal void SetDeveloperToolsFull(bool enabled)
    {
        if (Prefs.DeveloperToolsFull == enabled) return;
        Prefs.DeveloperToolsFull = enabled;
        foreach (var window in windows.ToArray()) window.CloseWebInspectors();
    }
}

internal sealed partial class BrowserWindow
{
    private InspectorView? dockedInspector;
    internal DeveloperConsoleHistory ConsoleHistory => app.ConsoleHistory;
    internal bool InspectorOwnsKeyboard => dockedInspector?.IsKeyboardFocusWithin == true;

    private TabPage? WebInspectorTarget => !closed && fullScreenPage is null &&
        (peek ?? (CurrentMarkdown is null ? ActivePage : null)) is { CanInspect: true } target ? target : null;

    internal bool CanInspectPage(TabPage tab) => WebInspectorTarget == tab;

    private bool HasInspectorTarget => WebInspectorTarget is not null;

    internal void ToggleWebInspector()
    {
        if (WebInspectorTarget is not { } target) return;
        if (target.WebInspectorOpen) CloseWebInspector();
        else ShowWebInspector(target);
    }

    internal void ShowWebInspector(TabPage page) => OpenWebInspector(page, InspectorTool.Elements)?.FocusTool();

    internal void ShowWebConsole()
    {
        if (WebInspectorTarget is { } target) OpenWebInspector(target, InspectorTool.Console)?.FocusTool();
    }

    internal void InspectWebElement()
    {
        if (WebInspectorTarget is { } target && OpenWebInspector(target, InspectorTool.Elements) is { } inspector)
            _ = inspector.TogglePick();
    }

    internal bool CancelWebInspectorPick() => dockedInspector is { SettingsShown: false } inspector && inspector.CancelPick();

    internal bool TryWebInspectorKey(Key key, ModifierKeys modifiers)
    {
        if (dockedInspector is { IsKeyboardFocusWithin: true } inspector && inspector.TryInspectorKey(key, modifiers)) return true;
        if (dockedInspector is { SettingsShown: true }) return false;
        var find = InspectorKeys.Find(InspectorOwnsKeyboard, key switch { Key.F => 'F', Key.G => 'G', _ => '\0' },
            modifiers.HasFlag(ModifierKeys.Control), modifiers.HasFlag(ModifierKeys.Shift),
            (modifiers & (ModifierKeys.Alt | ModifierKeys.Windows)) != 0);
        if (find == InspectorFind.None) return false;
        dockedInspector?.Find(find);
        return true;
    }

    internal bool WebInspectorKeepsKey(Key key, ModifierKeys modifiers) => InspectorOwnsKeyboard &&
        modifiers == ModifierKeys.Control && key is Key.A or Key.C or Key.V or Key.X or Key.Y or Key.Z &&
        dockedInspector!.KeepsEditingKey(key, modifiers);

    private InspectorView? OpenWebInspector(TabPage tab, InspectorTool? tool = null)
    {
        if (!CanInspectPage(tab) || tab.OpenWebInspector() is not { } inspector) return null;
        if (tool is { } selected) inspector.ShowTool(selected);
        if (dockedInspector != inspector) DockWebInspectorNow();
        return inspector;
    }

    internal void ArrangeWebInspector()
    {
        var next = WebInspectorTarget?.Inspector;
        if (dockedInspector != next && dockedInspector is { } previous)
        {
            previous.SuspendFloatingInspector();
            previous.CancelPick();
            previous.Recorder.Deactivate();
        }
        dockedInspector = next;
        if (next is null) return;
        next.UpdateLiteAvailability();
        next.Paint(Prefs);
        if (next.ShowFloatingInspector()) return;
        RedockWebInspector(next);
        DockBesidePage(next);
    }

    private void DockWebInspectorNow()
    {
        if (dockedInspector is { } old) page.Children.Remove(old);
        ArrangeWebInspector();
    }

    internal void RefreshWebInspector()
    {
        if (Prefs.EnableDeveloperTools) dockedInspector?.Paint(Prefs);
        else CloseWebInspectors();
    }

    internal void CloseWebInspectors()
    {
        var focusedPage = InspectorOwnsKeyboard ? dockedInspector?.Target : null;
        foreach (var target in web.Values.Concat(peekStacks.Values.SelectMany(stack => stack)))
            target.ReleaseWebInspector();
        focusedPage?.FocusPage();
    }

    internal void SetInspectorTheme(Look theme)
    {
        Prefs.InspectorTheme = theme;
        app.Dirty();
        app.RefreshWebInspectors();
    }

    internal bool CloseWebInspector()
    {
        var inspector = dockedInspector ?? WebInspectorTarget?.Inspector;
        if (inspector is null) return false;
        var hadFocus = inspector.IsKeyboardFocusWithin;
        inspector.Target.ReleaseWebInspector();
        if (hadFocus && CanInspectPage(inspector.Target)) inspector.Target.FocusPage();
        return true;
    }

    internal void RemoveDock(InspectorView inspector) => page.Children.Remove(inspector);

    internal void ForgetWebInspector(InspectorView inspector)
    {
        inspector.ReleaseFloatingInspector();
        if (dockedInspector != inspector) return;
        page.Children.Remove(inspector);
        dockedInspector = null;
    }

    internal void RedockWebInspector(InspectorView inspector)
    {
        if (dockedInspector != inspector) return;
        DockPanel.SetDock(inspector, inspector.Placement switch
        {
            InspectorDock.Bottom => Dock.Bottom,
            InspectorDock.Left => Dock.Left,
            _ => Dock.Right
        });
    }

    internal void InspectWebElement(TabPage tab, long document, int x, int y) =>
        _ = InspectContextElement(tab, document, x, y);

    private async Task InspectContextElement(TabPage tab, long document, int x, int y)
    {
        if (!CanInspectPage(tab) || tab.InspectorDocument != document) return;
        var backend = await tab.InspectorNodeAt(x, y);
        if (tab.InspectorDocument != document) return;
        if (OpenWebInspector(tab, InspectorTool.Elements) is not { } inspector) return;
        inspector.CancelPick();
        if (backend is { } node) await inspector.Reveal(node);
        inspector.FocusTool();
    }
}

internal enum InspectorTool { Elements, Console, Sources, Network, Performance, Memory, Lighthouse, Recorder, Application, Issues, Coverage, CSSOverview }

internal static class InspectorToolLayout
{
    internal static readonly InspectorTool[] Default =
    [InspectorTool.Elements, InspectorTool.Console, InspectorTool.Sources, InspectorTool.Network,
        InspectorTool.Performance, InspectorTool.Memory, InspectorTool.Lighthouse, InspectorTool.Recorder,
        InspectorTool.Coverage, InspectorTool.Issues, InspectorTool.Application, InspectorTool.CSSOverview];

    internal static bool RequiresFull(InspectorTool tool) =>
        tool is InspectorTool.Performance or InspectorTool.Memory or InspectorTool.Application or
            InspectorTool.Issues or InspectorTool.Coverage or InspectorTool.CSSOverview;

    internal static InspectorTool[] Normalize(IEnumerable<string>? names)
    {
        var order = new List<InspectorTool>();
        foreach (var name in names ?? [])
            if (Enum.TryParse<InspectorTool>(name, out var tool) && Enum.IsDefined(tool) && !order.Contains(tool))
                order.Add(tool);
        foreach (var tool in Default)
            if (!order.Contains(tool)) order.Add(tool);
        return order.ToArray();
    }

    internal static bool Move(IList<InspectorTool> order, InspectorTool moving, InspectorTool destination)
    {
        var from = order.IndexOf(moving);
        var to = order.IndexOf(destination);
        if (moving == destination || from < 0 || to < 0) return false;
        order.RemoveAt(from);
        order.Insert(to, moving);
        return true;
    }
}

internal sealed partial class InspectorView : Border
{
    private readonly DockPanel body = new();
    private readonly DockPanel header = new();
    private readonly Border consoleTools;
    private readonly Thumb grip = new();
    private readonly ToolStrip tabs;
    private readonly Border elementsTab;
    private readonly Border consoleTab;
    private readonly Border sourcesTab;
    private readonly Border networkTab;
    private readonly Border lighthouseTab;
    private readonly Border recorderTab;
    private readonly Button deviceToggle;
    private readonly Button pick;
    private readonly TextBox filter = new();
    private readonly TextBox domQuery = new();
    private readonly TextBox prompt = new();
    private readonly TextBox details = new() { IsReadOnly = true, TextWrapping = TextWrapping.Wrap };
    private readonly TreeView elements = new();
    private readonly ListBox console = new();
    private readonly ObservableCollection<InspectorConsoleEntry> messages = [];
    private readonly ICollectionView visibleMessages;
    private readonly DockPanel elementPane = new();
    private readonly DockPanel consolePane = new();
    private readonly Border auditPane = new();
    private readonly DeveloperConsoleHistoryCursor historyCursor = new();
    private readonly DeveloperConsoleHistory history;
    private bool preserveConsole = false;
    private InspectorTool tool;
    private double sideExtent;
    private double bottomExtent;
    private bool chromeColors;
    private bool highContrast;
    private bool painted;
    private Look paintedLook;

    internal TabPage Target { get; }
    internal InspectorRecorderPane Recorder { get; }
    internal InspectorDock Placement { get; private set; }
    internal bool FullToolsEnabled { get; }

    internal InspectorView(BrowserWindow owner, TabPage target, Preferences prefs)
    {
        inspectorOwner = owner;
        Target = target;
        FullToolsEnabled = prefs.DeveloperToolsFull;
        history = target.Tab.Private ? new DeveloperConsoleHistory() : owner.ConsoleHistory;
        AutomationProperties.SetAutomationId(this, "WebInspector");
        AutomationProperties.SetName(this, "Web Inspector");
        ClipToBounds = true;
        Focusable = false;
        InstallInspectorStyles();
        Design.Use(this, BackgroundProperty, "Ground");

        var frame = new DockPanel();
        Child = frame;
        sideExtent = InspectorLayout.StoredExtent(InspectorDock.Right, prefs.DeveloperDockWidth);
        bottomExtent = InspectorLayout.StoredExtent(InspectorDock.Bottom, prefs.DeveloperDockHeight);
        Design.Use(seam, Panel.BackgroundProperty, "Hairline");
        var handle = new Border { CornerRadius = new CornerRadius(2), Opacity = 0, IsHitTestVisible = false };
        Design.Use(handle, BackgroundProperty, "Muted");
        AutomationProperties.SetName(grip, "Resize the developer tools");
        var surface = new FrameworkElementFactory(typeof(Border));
        surface.SetValue(BackgroundProperty, Brushes.Transparent);
        grip.Template = new ControlTemplate(typeof(Thumb)) { VisualTree = surface };
        seam.Children.Add(handle);
        seam.Children.Add(grip);
        Panel.SetZIndex(seam, 1);
        frame.Children.Add(seam);

        void LightGrip(bool lit)
        {
            var from = handle.Opacity;
            var to = lit ? 1d : 0d;
            handle.Opacity = to;
            handle.BeginAnimation(OpacityProperty, Design.MotionAllowed ? AddressMotion.Tween(from, to) : null);
        }
        grip.MouseEnter += (_, _) => LightGrip(true);
        grip.MouseLeave += (_, _) => LightGrip(grip.IsDragging);
        double original = 0;
        (double Extent, double Grip)? dragStart = null;
        double GripPosition()
        {
            if (Window.GetWindow(this) is not { } window) return 0;
            var point = grip.TranslatePoint(new Point(), window);
            return Placement == InspectorDock.Bottom ? point.Y : point.X;
        }
        grip.DragStarted += (_, _) =>
        {
            original = Placement == InspectorDock.Bottom ? bottomExtent : sideExtent;
            dragStart = (Placement == InspectorDock.Bottom ? ActualHeight : ActualWidth, GripPosition());
            LightGrip(true);
        };
        grip.DragDelta += (_, args) =>
        {
            if (dragStart is not { } from) return;
            // Thumb coordinates can be based on the original pointer until arrange moves the grip.
            // Rebase against the stable page coordinate so queued layout cannot drop or double-count movement.
            var change = Placement == InspectorDock.Bottom
                ? GripPosition() + args.VerticalChange - from.Grip
                : GripPosition() + args.HorizontalChange - from.Grip;
            var extent = InspectorLayout.StoredExtent(Placement, from.Extent +
                InspectorLayout.Drag(Placement, change, change));
            if (Placement == InspectorDock.Bottom) bottomExtent = extent;
            else sideExtent = extent;
            InvalidateMeasure();
        };
        grip.DragCompleted += (_, args) =>
        {
            LightGrip(grip.IsMouseOver);
            if (args.Canceled)
            {
                if (Placement == InspectorDock.Bottom) bottomExtent = original;
                else sideExtent = original;
                dragStart = null;
                InvalidateMeasure();
                return;
            }
            dragStart = null;
            target.RememberInspectorDock(Placement, Placement == InspectorDock.Bottom ? bottomExtent : sideExtent);
        };

        void SetDock(InspectorDock dock)
        {
            Placement = dock;
            DockPanel.SetDock(seam, dock switch
            {
                InspectorDock.Bottom => Dock.Top,
                InspectorDock.Left => Dock.Right,
                _ => Dock.Left
            });
            var bottom = dock == InspectorDock.Bottom;
            seam.Width = bottom ? double.NaN : 1;
            seam.Height = bottom ? 1 : double.NaN;
            handle.Width = bottom ? 40 : 4;
            handle.Height = bottom ? 4 : 40;
            // Keep the entire hit target inside the inspector beside the WebView.
            handle.Margin = grip.Margin = dock switch
            {
                InspectorDock.Bottom => new Thickness(0, 0, 0, -8),
                InspectorDock.Left => new Thickness(-8, 0, 0, 0),
                _ => new Thickness(0, 0, -8, 0)
            };
            grip.Cursor = bottom ? Cursors.SizeNS : Cursors.SizeWE;
            InvalidateMeasure();
            owner.RedockWebInspector(this);
        }

        SetDock(Enum.IsDefined(prefs.DeveloperDock) ? prefs.DeveloperDock : InspectorDock.Bottom);
        moveDock = dock =>
        {
            if (dock == Placement && !Floating) return;
            var wasFloating = Floating;
            ReleaseFloatingInspector();
            SetDock(dock);
            target.RememberInspectorDock(dock);
            if (wasFloating) owner.ArrangeWebInspector();
        };
        toggleDevice = owner.ToggleDeviceToolbar;
        DockPanel.SetDock(header, Dock.Top);
        header.Height = 30;
        header.Margin = new Thickness(8, 0, 8, 0);
        body.Children.Add(Toolbar(header));
        elementsTab = ToolTab("Elements", InspectorTool.Elements);
        consoleTab = ToolTab("Console", InspectorTool.Console);
        sourcesTab = ToolTab("Sources", InspectorTool.Sources);
        AutomationProperties.SetAutomationId(sourcesTab.Child, "WebInspectorSourcesTab");
        networkTab = ToolTab("Network", InspectorTool.Network);
        lighthouseTab = ToolTab("Lighthouse", InspectorTool.Lighthouse);
        recorderTab = ToolTab("Recorder", InspectorTool.Recorder);
        AutomationProperties.SetAutomationId(recorderTab.Child, "WebInspectorRecorderTab");
        tabs = new ToolStrip(SelectTool, target, prefs.InspectorToolOrder, FullToolsEnabled,
            elementsTab, consoleTab, sourcesTab, networkTab,
            ToolTab("Performance", InspectorTool.Performance), ToolTab("Memory", InspectorTool.Memory), lighthouseTab, recorderTab,
            ToolTab("Coverage", InspectorTool.Coverage),
            ToolTab("Issues", InspectorTool.Issues),
            ToolTab("Application", InspectorTool.Application),
            ToolTab("CSS overview", InspectorTool.CSSOverview));

        var close = ToolIcon("M3,3 L13,13 M13,3 L3,13", "Close Web Inspector", () => owner.CloseWebInspector());
        var dockButton = ToolIcon("M3,8 h.2 M8,8 h.2 M13,8 h.2", "Dock Web Inspector", () => { }, 2);
        var settings = ToolIcon("M6.5,2 L7,1 H9 L9.5,2 L11,2.7 L12.4,2.4 L13.6,3.6 L13.3,5 L14,6.5 L15,7 V9 L14,9.5 L13.3,11 L13.6,12.4 L12.4,13.6 L11,13.3 L9.5,14 L9,15 H7 L6.5,14 L5,13.3 L3.6,13.6 L2.4,12.4 L2.7,11 L2,9.5 L1,9 V7 L2,6.5 L2.7,5 L2.4,3.6 L3.6,2.4 L5,2.7 Z M10.5,8 A2.5,2.5 0 1 1 5.5,8 A2.5,2.5 0 1 1 10.5,8",
            "DevTools settings", () => OpenInspectorSettings(preferences: true));
        deviceToggle = ToolIcon("M6,12 H14 V2 H3 V5 M9,12 V14 M7,14 H11 M1,6.5 H5.5 V14.5 H1 Z",
            "Toggle Device Toolbar", owner.ToggleDeviceToolbar);
        pick = ToolIcon("M6,13 H2 V2 H13 V6 M6,6 L14.5,9.5 L11,10.5 L10,14.5 Z",
            "Pick an element from the page", () =>
            {
                if (tool != InspectorTool.Elements) SelectTool(InspectorTool.Elements);
                _ = TogglePick();
            });
        AutomationProperties.SetAutomationId(deviceToggle, "WebInspectorDeviceToggle");
        dockButton.ContextMenu = new ContextMenu();
        foreach (var (side, label) in new[] { (InspectorDock.Left, "Dock left"), (InspectorDock.Bottom, "Dock bottom"), (InspectorDock.Right, "Dock right") })
        {
            var entry = new MenuItem { Header = label, IsCheckable = true, Tag = side };
            entry.Click += (_, _) => moveDock(side);
            dockButton.ContextMenu.Items.Add(entry);
        }
        var undock = new MenuItem { Header = "Undock into separate window" };
        undock.Click += (_, _) => FloatInspector();
        dockButton.ContextMenu.Items.Add(undock);
        var zoom = new Slider { Width = 160, Minimum = 0, Maximum = InspectorLayout.ZoomSteps - 1,
            TickFrequency = 1, IsSnapToTickEnabled = true, IsMoveToPointEnabled = true };
        AutomationProperties.SetName(zoom, "Developer Tools zoom");
        var zoomItem = new MenuItem { Header = zoom, StaysOpenOnClick = true };
        zoom.ValueChanged += (_, e) =>
        {
            if (!zoom.IsVisible) return;
            inspectorScale.ScaleX = inspectorScale.ScaleY = InspectorLayout.ZoomAt((int)e.NewValue);
            Target.RememberInspectorZoom(inspectorScale.ScaleX);
            zoom.ToolTip = $"{inspectorScale.ScaleX:P0}";
        };
        dockButton.ContextMenu.Items.Add(zoomItem);
        var themeMenu = new MenuItem { Header = "Theme" };
        foreach (var (theme, label) in new[] { (Look.System, "System preference"), (Look.Light, "Light"), (Look.Dark, "Dark") })
        {
            var entry = new MenuItem { Header = label, IsCheckable = true, Tag = theme };
            entry.Click += (_, _) => owner.SetInspectorTheme(theme);
            themeMenu.Items.Add(entry);
        }
        dockButton.ContextMenu.Items.Add(new Separator());
        dockButton.ContextMenu.Items.Add(themeMenu);
        dockButton.ContextMenu.Items.Add(new Separator());
        foreach (var (title, binding, run) in new (string, DeveloperShortcutAction, Action)[]
        {
            ("Run command", DeveloperShortcutAction.CommandMenu, () => ShowQuickOpen(">")),
            ("Open file", DeveloperShortcutAction.OpenFile, () => ShowQuickOpen("")),
            ("Toggle drawer", DeveloperShortcutAction.ToggleDrawer, () => ShowDrawer(DrawerOpen ? null : drawerTab)),
            ("Search in all files", DeveloperShortcutAction.SearchAllFiles, () => ShowDrawer(DrawerTab.Search)),
            ("Settings › Shortcuts", DeveloperShortcutAction.Settings, OpenShortcutSettings)
        })
        {
            var item = new MenuItem { Header = title, Tag = binding };
            item.Click += (_, _) => run();
            dockButton.ContextMenu.Items.Add(item);
        }
        dockButton.ContextMenu.Opened += (_, _) =>
        {
            undock.IsEnabled = !Floating;
            zoom.Value = InspectorLayout.ZoomIndex(inspectorScale.ScaleX);
            zoom.ToolTip = $"{inspectorScale.ScaleX:P0}";
            foreach (var item in dockButton.ContextMenu.Items.OfType<MenuItem>())
                if (item.Tag is InspectorDock side) item.IsChecked = !Floating && side == Placement;
                else if (item.Tag is DeveloperShortcutAction action) item.InputGestureText = Shortcut(action);
            foreach (var item in themeMenu.Items.OfType<MenuItem>())
                item.IsChecked = item.Tag is Look theme && theme == prefs.InspectorTheme;
        };
        dockButton.Click += (_, _) => Design.ShowMenu(dockButton, dockButton.ContextMenu);
        DockPanel.SetDock(close, Dock.Right);
        DockPanel.SetDock(dockButton, Dock.Right);
        DockPanel.SetDock(settings, Dock.Right);
        header.Children.Add(close);
        header.Children.Add(dockButton);
        header.Children.Add(settings);
        header.Children.Add(pick);
        header.Children.Add(deviceToggle);
        var divider = new Border { Width = 1, Height = 15, Margin = new Thickness(5, 0, 7, 0) };
        Design.Use(divider, BackgroundProperty, "Hairline");
        header.Children.Add(divider);
        header.Children.Add(tabs);

        var actions = new DockPanel { Margin = new Thickness(8, 3, 8, 3) };
        actions.Children.Add(ToolIcon("M14,8 A6,6 0 1 1 2,8 A6,6 0 1 1 14,8 M4,4 L12,12",
            "Clear console", () => messages.Clear()));
        SetEntry(filter, "WebInspectorFilter", "Filter console messages");
        actions.Children.Add(filter);
        consoleTools = Toolbar(actions);
        body.Children.Add(consoleTools);

        BuildElementPane();

        SetEntry(prompt, "WebInspectorPrompt", "JavaScript expression");
        prompt.FontFamily = ChromeFonts.Mono;
        prompt.Margin = new Thickness(8, 4, 8, 4);
        prompt.PreviewKeyDown += (_, args) =>
        {
            if (Keyboard.Modifiers == ModifierKeys.None && args.Key is Key.Tab or Key.Right &&
                AcceptConsoleHistoryCompletion())
            {
                args.Handled = true;
                return;
            }
            if (Keyboard.Modifiers == ModifierKeys.None && args.Key is Key.Up or Key.Down &&
                historyCursor.Move(args.Key == Key.Up ? -1 : 1, prompt.Text, history) is { } recalled)
            {
                args.Handled = true;
                prompt.Text = recalled;
                prompt.CaretIndex = recalled.Length;
                return;
            }
            if (args.Key != Key.Enter) return;
            args.Handled = true;
            var expression = prompt.Text;
            if (string.IsNullOrWhiteSpace(expression)) return;
            history.Remember(expression);
            historyCursor.Reset();
            prompt.Clear();
            _ = Evaluate(expression);
        };
        DockPanel.SetDock(prompt, Dock.Bottom);
        consolePane.Children.Add(prompt);
        BuildConsoleAssistance();
        StyleList(console, "WebInspectorConsole", "Console output");
        console.FontFamily = ChromeFonts.Mono;
        console.SelectionMode = SelectionMode.Extended;
        console.PreviewKeyDown += (_, args) =>
        {
            if (args.Key != Key.C || Keyboard.Modifiers != ModifierKeys.Control || console.SelectedItems.Count == 0) return;
            args.Handled = true;
            try { Clipboard.SetText(string.Join(Environment.NewLine, console.SelectedItems.Cast<InspectorConsoleEntry>().Select(row => row.Text))); }
            catch (System.Runtime.InteropServices.COMException) { }
        };
        visibleMessages = CollectionViewSource.GetDefaultView(messages);
        visibleMessages.Filter = item => item is InspectorConsoleEntry line && ConsoleLineVisible(line);
        filter.TextChanged += (_, _) => visibleMessages.Refresh();
        console.ItemsSource = visibleMessages;
        consolePane.Children.Add(console);
        BuildNetworkPane();
        BuildPerformance(prefs);
        BuildMemory();
        BuildSourcesPane();
        Recorder = new InspectorRecorderPane(target);
        Recorder.Changed += () => ((Button)recorderTab.Child).Content = Recorder.Recording ? "Recorder •" : "Recorder";
        var tools = primaryTools;
        tools.Children.Add(elementPane);
        tools.Children.Add(consolePane);
        tools.Children.Add(sourcesPane);
        tools.Children.Add(networkPane);
        tools.Children.Add(performancePane);
        tools.Children.Add(memoryPane);
        tools.Children.Add(auditPane);
        tools.Children.Add(Recorder);
        tools.Children.Add(coveragePane);
        tools.Children.Add(issuesPane);
        tools.Children.Add(applicationPane);
        tools.Children.Add(cssPane);
        body.Children.Add(tools);
        frame.Children.Add(BuildShell(prefs.InspectorZoom));
        ShowTool(InspectorTool.Elements);
        UpdateLiteAvailability();
    }

    private Window? floatingInspector;
    private readonly Grid seam = new();
    private bool Floating => floatingInspector != null;

    internal void SuspendFloatingInspector() => floatingInspector?.Hide();

    internal bool ShowFloatingInspector()
    {
        if (floatingInspector is not { } popup) return false;
        if (!popup.IsVisible) popup.Show();
        return true;
    }

    private void FloatInspector()
    {
        if (dead || !Target.CanUseInspector || ShowFloatingInspector()) return;
        var popup = new Window
        {
            Owner = inspectorOwner, Title = "Search Developer Tools", Width = 900, Height = 620,
            MinHeight = 220, MinWidth = 340, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        floatingInspector = popup;
        inspectorOwner.RemoveDock(this);
        seam.Visibility = Visibility.Collapsed;
        InvalidateMeasure();
        popup.Content = this;
        popup.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.F12 && Keyboard.Modifiers == ModifierKeys.None)
            {
                e.Handled = true;
                Target.ReleaseWebInspector();
            }
            else if (TryInspectorKey(e.Key, Keyboard.Modifiers)) e.Handled = true;
        };
        popup.Closed += (_, _) =>
        {
            if (floatingInspector != popup) return;
            floatingInspector = null;
            popup.Content = null;
            Target.ReleaseWebInspector();
        };
        popup.Show();
        FocusTool();
    }

    internal void ReleaseFloatingInspector()
    {
        if (floatingInspector is not { } popup) return;
        floatingInspector = null;
        popup.Content = null;
        popup.Close();
        seam.Visibility = Visibility.Visible;
        InvalidateMeasure();
    }

    protected override Size MeasureOverride(Size constraint)
    {
        if (Floating) return base.MeasureOverride(constraint);
        var bottom = Placement == InspectorDock.Bottom;
        var extent = InspectorLayout.Extent(Placement, bottom ? constraint.Height : constraint.Width,
            bottom ? bottomExtent : sideExtent);
        var measured = base.MeasureOverride(bottom ? new(constraint.Width, extent) : new(extent, constraint.Height));
        return bottom ? new(measured.Width, extent) : new(extent, measured.Height);
    }

    private Border ToolTab(string label, InspectorTool part)
    {
        var button = Design.Button(label, label, () => SelectTool(part));
        CompactTab(button);
        var dragStart = default(Point?);
        button.PreviewMouseLeftButtonDown += (_, e) => dragStart = e.GetPosition(button);
        button.PreviewMouseLeftButtonUp += (_, _) => dragStart = null;
        button.MouseLeave += (_, _) =>
        {
            if (Mouse.LeftButton != MouseButtonState.Pressed) dragStart = null;
        };
        button.PreviewMouseMove += (_, e) =>
        {
            if (dragStart is not { } start || e.LeftButton != MouseButtonState.Pressed) return;
            var point = e.GetPosition(button);
            if (Math.Abs(point.X - start.X) < SystemParameters.MinimumHorizontalDragDistance &&
                Math.Abs(point.Y - start.Y) < SystemParameters.MinimumVerticalDragDistance) return;
            dragStart = null;
            DragDrop.DoDragDrop(button, new DataObject(typeof(InspectorTool), part), DragDropEffects.Move);
        };
        return new Border { Child = button, Tag = part };
    }

    private void SelectTool(InspectorTool part)
    {
        ShowTool(part);
        FocusTool();
    }

    internal InspectorTool SelectedTool => tool;
    internal InspectorTool[] ToolOrder => tabs.Order;
    internal bool MoveToolTab(InspectorTool moving, InspectorTool destination) => tabs.Move(moving, destination);

    internal static void SetEntry(TextBox entry, string id, string label, bool hasPlaceholder = false)
    {
        // Source and response viewers keep their scroll hosts and monospace fonts.
        if (entry.IsReadOnly) StyleList(entry, id, label);
        else
        {
            Design.StyleEntry(entry);
            AutomationProperties.SetAutomationId(entry, id);
            AutomationProperties.SetName(entry, label);
            if (!entry.AcceptsReturn)
            {
                entry.MinHeight = 22;
                entry.FontSize = 12;
                entry.VerticalAlignment = VerticalAlignment.Center;
                if (!hasPlaceholder) AutomationProperties.SetHelpText(entry, label);
                Design.Use(entry, Control.BackgroundProperty, "InspectorFieldFill");
                if (!SystemParameters.HighContrast)
                    entry.SetResourceReference(Control.TemplateProperty, "InspectorField");
            }
        }
        entry.Padding = new Thickness(6, 2, 6, 2);
        entry.BorderThickness = new Thickness(1);
        entry.ToolTip = label;
    }

    private static void StyleList(Control list, string id, string label)
    {
        Design.Use(list, Control.BackgroundProperty, "Ground");
        Design.Use(list, Control.ForegroundProperty, "Ink");
        Design.Use(list, Control.BorderBrushProperty, "Hairline");
        if (list is TreeView or ListBox) list.BorderThickness = new Thickness(0);
        AutomationProperties.SetAutomationId(list, id);
        AutomationProperties.SetName(list, label);
    }

    internal void ShowTool(InspectorTool value)
    {
        if (!FullToolsEnabled && InspectorToolLayout.RequiresFull(value)) return;
        if (value == InspectorTool.Recorder && !Target.IsDeveloperLiteTarget) value = InspectorTool.Elements;
        if (value == InspectorTool.Lighthouse)
        {
            if (Target.OpenDeveloperLite() is { } lite) auditPane.Child = lite.OpenAudit();
            else value = InspectorTool.Elements;
        }
        if (tool == InspectorTool.Elements && value != InspectorTool.Elements) ClearDOMHover();
        tool = value;
        var isElements = value == InspectorTool.Elements;
        var isNetwork = value == InspectorTool.Network;
        var isAudit = value == InspectorTool.Lighthouse;
        var isRecorder = value == InspectorTool.Recorder;
        if (!isElements) CancelPick();
        elementPane.Visibility = isElements ? Visibility.Visible : Visibility.Collapsed;
        consolePane.Visibility = consoleTools.Visibility = value == InspectorTool.Console ? Visibility.Visible : Visibility.Collapsed;
        networkPane.Visibility = isNetwork ? Visibility.Visible : Visibility.Collapsed;
        memoryPane.Visibility = value == InspectorTool.Memory ? Visibility.Visible : Visibility.Collapsed;
        performancePane.Visibility = value == InspectorTool.Performance ? Visibility.Visible : Visibility.Collapsed;
        sourcesPane.Visibility = value == InspectorTool.Sources ? Visibility.Visible : Visibility.Collapsed;
        auditPane.Visibility = isAudit ? Visibility.Visible : Visibility.Collapsed;
        Recorder.Visibility = isRecorder ? Visibility.Visible : Visibility.Collapsed;
        if (isRecorder) Recorder.UpdateControls();
        cssPane.Visibility = value == InspectorTool.CSSOverview ? Visibility.Visible : Visibility.Collapsed;
        if (value == InspectorTool.CSSOverview && cssPane.Child == null) BuildCSSOverview();
        coveragePane.Visibility = value == InspectorTool.Coverage ? Visibility.Visible : Visibility.Collapsed;
        if (value == InspectorTool.Coverage && coveragePane.Child == null) BuildCoveragePane();
        issuesPane.Visibility = value == InspectorTool.Issues ? Visibility.Visible : Visibility.Collapsed;
        if (value == InspectorTool.Issues && issuesPane.Child == null) BuildIssuesPane();
        if (value == InspectorTool.Issues) RenderIssues();
        applicationPane.Visibility = value == InspectorTool.Application ? Visibility.Visible : Visibility.Collapsed;
        if (value == InspectorTool.Application && applicationPane.Child == null) BuildApplicationPane();
        if (isNetwork) RenderNetwork();
        tabs.Select(tool);
        ArrangeDrawer();
    }

    private sealed class ToolStrip : Panel
    {
        private readonly Button overflow;
        private readonly ContextMenu menu = new();
        private readonly Action<InspectorTool> select;
        private readonly TabPage target;
        private InspectorTool selected;
        private double overflowWidth;

        internal ToolStrip(Action<InspectorTool> select, TabPage target, IEnumerable<string> savedOrder, bool fullTools, params Border[] panels)
        {
            this.select = select;
            this.target = target;
            ClipToBounds = true;
            var byTool = panels.ToDictionary(panel => (InspectorTool)panel.Tag!);
            foreach (var tool in InspectorToolLayout.Normalize(savedOrder))
            {
                var panel = byTool[tool];
                if (!fullTools && InspectorToolLayout.RequiresFull(tool)) panel.Visibility = Visibility.Collapsed;
                panel.AllowDrop = true;
                panel.PreviewDragOver += OnDragOver;
                panel.Drop += OnDrop;
                Children.Add(panel);
            }
            overflow = Design.Button("»", "More developer tools", OpenMenu);
            CompactTab(overflow);
            overflow.ContextMenu = menu;
            AutomationProperties.SetAutomationId(overflow, "WebInspectorMoreTools");
            Children.Add(overflow);
            overflow.ContextMenuOpening += (_, _) => FillMenu();
        }

        internal InspectorTool[] Order => Children.OfType<Border>().Select(tab => (InspectorTool)tab.Tag).ToArray();

        private static void OnDragOver(object sender, DragEventArgs e)
        {
            e.Effects = e.Data.GetDataPresent(typeof(InspectorTool)) ? DragDropEffects.Move : DragDropEffects.None;
            e.Handled = true;
        }

        private void OnDrop(object sender, DragEventArgs e)
        {
            if (sender is not Border target || !e.Data.GetDataPresent(typeof(InspectorTool)) ||
                e.Data.GetData(typeof(InspectorTool)) is not InspectorTool moving || target.Tag is not InspectorTool destination)
                return;
            Move(moving, destination);
            e.Effects = DragDropEffects.Move;
            e.Handled = true;
        }

        internal bool Move(InspectorTool moving, InspectorTool destination)
        {
            var tabs = Children.OfType<Border>().ToArray();
            var order = tabs.Select(tab => (InspectorTool)tab.Tag!).ToList();
            if (!InspectorToolLayout.Move(order, moving, destination)) return false;
            var byTool = tabs.ToDictionary(tab => (InspectorTool)tab.Tag!);
            foreach (var tab in tabs) Children.Remove(tab);
            foreach (var tool in order) Children.Insert(Children.Count, byTool[tool]);
            InvalidateMeasure();
            target.RememberInspectorToolOrder(order);
            return true;
        }

        private void OpenMenu()
        {
            FillMenu();
            Design.ShowMenu(overflow, menu);
        }

        private void FillMenu()
        {
            menu.Items.Clear();
            foreach (var tab in Children.OfType<Border>().Where(tab => tab.Visibility == Visibility.Hidden))
            {
                var item = new MenuItem { Header = ((Button)tab.Child).Content };
                item.Click += (_, _) => select((InspectorTool)tab.Tag);
                menu.Items.Add(item);
            }
        }

        internal void Select(InspectorTool tool)
        {
            selected = tool;
            foreach (var tab in Children.OfType<Border>())
                PaintTab((Button)tab.Child, (InspectorTool)tab.Tag == tool);
            InvalidateMeasure();
        }

        protected override Size MeasureOverride(Size available)
        {
            // Hidden tabs can still be measured. Collapsed tabs belong to tools
            // that are unavailable for this page and never appear in the menu.
            var availableTabs = Children.OfType<Border>().Where(tab => tab.Visibility != Visibility.Collapsed).ToArray();
            var unconstrained = new Size(double.PositiveInfinity, available.Height);
            overflow.Measure(unconstrained);
            foreach (var tab in availableTabs) tab.Measure(unconstrained);
            var needsOverflow = availableTabs.Sum(tab => tab.DesiredSize.Width) > available.Width;
            overflow.Visibility = needsOverflow ? Visibility.Visible : Visibility.Hidden;
            overflowWidth = needsOverflow ? Math.Min(available.Width, overflow.DesiredSize.Width) : 0;
            var room = available.Width - overflowWidth;
            var active = availableTabs.FirstOrDefault(tab => (InspectorTool)tab.Tag == selected);
            if (active is not null)
            {
                active.Measure(new Size(room, available.Height));
                room -= active.DesiredSize.Width;
            }
            double width = overflowWidth;
            var height = overflow.DesiredSize.Height;
            foreach (var tab in availableTabs)
            {
                var fits = tab == active || tab.DesiredSize.Width <= room;
                tab.Visibility = fits ? Visibility.Visible : Visibility.Hidden;
                if (!fits) continue;
                if (tab != active) room -= tab.DesiredSize.Width;
                width += tab.DesiredSize.Width;
                height = Math.Max(height, tab.DesiredSize.Height);
            }
            return new Size(Math.Min(width, available.Width), height);
        }

        protected override Size ArrangeOverride(Size size)
        {
            double left = 0;
            foreach (var tab in Children.OfType<Border>())
            {
                var width = tab.Visibility == Visibility.Visible ? tab.DesiredSize.Width : 0;
                tab.Arrange(new Rect(left, 0, width, size.Height));
                left += width;
            }
            overflow.Arrange(new Rect(left, 0, overflowWidth, size.Height));
            return size;
        }
    }

    internal void UpdateLiteAvailability()
    {
        RefreshExtensionPanels();
        var supported = Target.SupportsDeveloperLite;
        var liteTabsAvailable = lighthouseTab.Visibility != Visibility.Collapsed;
        deviceToggle.Visibility = supported ? Visibility.Visible : Visibility.Collapsed;
        if (drawerTabs.TryGetValue(DrawerTab.Sensors, out var sensors))
        {
            sensors.Visibility = deviceToggle.Visibility;
            if (!supported && drawerTab == DrawerTab.Sensors)
            {
                drawerTab = DrawerTab.Console;
                if (DrawerOpen) ShowDrawer(drawerTab, focus: false);
            }
            RefreshRenderingChoices();
        }
        if (supported != liteTabsAvailable)
            lighthouseTab.Visibility = recorderTab.Visibility = deviceToggle.Visibility;
        if (!supported)
        {
            if (Recorder.Busy) Recorder.Deactivate();
            if (tool is InspectorTool.Recorder or InspectorTool.Lighthouse)
            {
                var hadFocus = IsKeyboardFocusWithin;
                ShowTool(InspectorTool.Elements);
                if (hadFocus) FocusTool();
            }
            auditPane.Child = null;
        }
        Recorder.UpdateControls();
    }

    internal void Paint(Preferences prefs)
    {
        RefreshInspectorPresentation(prefs);
        var chrome = prefs.InspectorChrome;
        var look = prefs.InspectorTheme == Look.System ? prefs.Look : prefs.InspectorTheme;
        var display = Design.IsDark(look) ? Look.Dark : Look.Light;
        var contrast = SystemParameters.HighContrast;
        if (painted && display == paintedLook && chrome == chromeColors && contrast == highContrast) return;
        painted = true;
        paintedLook = display;
        chromeColors = chrome;
        highContrast = contrast;
        Design.Apply(this, display);
        var dark = display == Look.Dark;
        ColorBrush("InspectorAccent", dark ? 0x8cbfb5 : 0x306159);
        ColorBrush("InspectorFieldFill", dark ? 0x242424 : 0xebebed);
        ColorBrush("InspectorSelection", dark ? 0x303d3b : 0xdcecea);
        ColorBrush("InspectorRecording", dark ? 0xff716b : 0xba2626);
        ColorBrush("InspectorTag", dark ? 0xf29db5 : 0x98254a);
        ColorBrush("InspectorAttribute", dark ? 0xe7bd87 : 0x84500b);
        ColorBrush("InspectorValue", dark ? 0x9ec9ff : 0x154e9c);
        if (contrast)
        {
            Resources["InspectorAccent"] = SystemColors.HighlightBrush;
            Resources["InspectorFieldFill"] = SystemColors.WindowBrush;
            Resources["InspectorSelection"] = SystemColors.HighlightBrush;
            Resources["InspectorRecording"] = SystemColors.WindowTextBrush;
            Resources["InspectorTag"] = Resources["InspectorAttribute"] = Resources["InspectorValue"] = SystemColors.WindowTextBrush;
        }
        if (chrome && !contrast)
        {
            var dim = display == Look.Dark;
            ColorBrush("Ground", dim ? 0x1f1f1f : 0xffffff);
            ColorBrush("Frame", dim ? 0x262626 : 0xf1f3f4);
            ColorBrush("Ink", dim ? 0xe8eaed : 0x202124);
            ColorBrush("Hairline", dim ? 0x444746 : 0xdadce0);
            ColorBrush("InspectorAccent", dim ? 0xa8c7fa : 0x0b57d0);
            ColorBrush("InspectorFieldFill", dim ? 0x353639 : 0xe4e9ef);
            ColorBrush("InspectorSelection", dim ? 0x294668 : 0xd3e3fd);
        }
        void ColorBrush(string name, int rgb)
        {
            var brush = new SolidColorBrush(Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));
            brush.Freeze();
            Resources[name] = brush;
        }
    }

    internal void FocusTool() => Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
    {
        if (!IsVisible || dead || quickBox.IsVisible || SettingsShown) return;
        if (tool == InspectorTool.Console) prompt.Focus();
        else if (tool == InspectorTool.Sources && editingSnippet != null) snippetText.Focus();
        else if (tool == InspectorTool.Sources) FocusSources();
        else if (tool == InspectorTool.CSSOverview) cssCapture?.Focus();
        else if (tool == InspectorTool.Coverage) coveragePane.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
        else if (tool == InspectorTool.Issues) issuesPane.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
        else if (tool == InspectorTool.Application) applicationPane.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
        else if (tool == InspectorTool.Network) networkList.Focus();
        else if (tool == InspectorTool.Memory) FocusMemory();
        else if (tool == InspectorTool.Performance) recordPerformance.Focus();
        else if (tool == InspectorTool.Lighthouse) (auditPane.Child as LiteAuditPanel)?.FocusRun();
        else if (tool == InspectorTool.Recorder) Recorder.FocusSteps();
        else elements.Focus();
    });

    internal void Find(InspectorFind find, bool fromStart = false)
    {
        if (tool == InspectorTool.Network && FindInNetworkResponse(find)) return;
        if (tool == InspectorTool.Performance) { FindPerformance(find); return; }
        if (tool == InspectorTool.Sources)
        {
            FindSource(find);
            return;
        }
        if (tool is InspectorTool.Lighthouse or InspectorTool.CSSOverview) return;
        if (tool == InspectorTool.Recorder)
        {
            if (find == InspectorFind.Field) Recorder.FocusSteps();
            else Recorder.MoveStep(find == InspectorFind.Previous);
            return;
        }
        if (find == InspectorFind.Field)
        {
            var entry = tool == InspectorTool.Network ? networkQuery : tool == InspectorTool.Elements ? domQuery : filter;
            entry.Focus();
            entry.SelectAll();
            return;
        }
        if (tool != InspectorTool.Elements)
        {
            var list = tool == InspectorTool.Network ? networkList : console;
            var index = Next(list.SelectedIndex, list.Items.Count);
            if (index < 0) return;
            if (list.SelectionMode != SelectionMode.Single) list.SelectedItems.Clear();
            list.SelectedIndex = index;
            list.ScrollIntoView(list.SelectedItem);
            return;
        }
        var matches = LoadedNodes(elements)
            .Where(item => item.Header is string title && title.Contains(domQuery.Text, StringComparison.OrdinalIgnoreCase))
            .ToList();
        var hit = Next(matches.FindIndex(item => item.IsSelected), matches.Count);
        if (hit < 0) return;
        var match = matches[hit];
        for (var parent = ItemsControl.ItemsControlFromItemContainer(match); parent is TreeViewItem ancestor;
            parent = ItemsControl.ItemsControlFromItemContainer(ancestor)) ancestor.IsExpanded = true;
        match.IsSelected = true;
        match.BringIntoView();

        int Next(int current, int count) => count == 0 ? -1
            : fromStart || (current < 0 && find != InspectorFind.Previous) ? 0
            : find == InspectorFind.Previous ? (current <= 0 ? count - 1 : current - 1) : (current + 1) % count;
    }

    private static IEnumerable<TreeViewItem> LoadedNodes(ItemsControl root)
    {
        foreach (var item in root.Items.OfType<TreeViewItem>())
        {
            yield return item;
            foreach (var child in LoadedNodes(item)) yield return child;
        }
    }

}
