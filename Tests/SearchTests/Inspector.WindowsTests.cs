using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows.Automation;
using System.Windows.Controls.Primitives;
using Microsoft.Web.WebView2.Core;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private delegate bool WindowVisitor(nint hwnd, nint state);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(WindowVisitor visitor, nint state);
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hwnd, out uint pid);

    private static void ClickInspectorTab(InspectorView inspector, string title)
    {
        var tab = VisualChildren(inspector).OfType<Button>().Single(button => AutomationProperties.GetName(button) == title);
        if (tab.IsVisible)
        {
            tab.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            return;
        }
        var overflow = VisualChildren(inspector).OfType<Button>().Single(button =>
            AutomationProperties.GetAutomationId(button) == "WebInspectorMoreTools");
        ClickInspectorMenuItem(overflow, title);
    }

    private static void ClickInspectorMenuItem(Button anchor, string title)
    {
        if (!anchor.ContextMenu.IsOpen) anchor.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var item = anchor.ContextMenu.Items.OfType<MenuItem>().Single(entry => Equals(entry.Header, title));
        anchor.ContextMenu.IsOpen = false;
        item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
    }

    // WebView2 owns multiple top-level windows. Identify only the one inspecting
    // this run's unique loopback document, independent of title localization.
    private static nint ExternalInspector(uint browserProcess, string marker)
    {
        nint found = 0;
        var title = new StringBuilder(512);
        EnumWindows((hwnd, state) =>
        {
            GetWindowThreadProcessId(hwnd, out var owner);
            if (owner != browserProcess || GetWindowText(hwnd, title, title.Capacity) == 0 ||
                !title.ToString().Contains(marker, StringComparison.Ordinal)) return true;
            found = hwnd;
            return false;
        }, 0);
        return found;
    }

    private static async Task CheckInspectorScreenshots(BrowserWindow window, InspectorView inspector, CancellationToken token)
    {
        Check(InspectorView.ScreenshotName("www.example.com:8443", new DateTime(2026, 12, 1, 13, 4, 8)) ==
            "Screenshot example.com_8443 2026-12-01 at 13.04.08.png", "Developer screenshot names omit www and replace reserved characters.");
        var tab = inspector.Target;
        var viewport = await inspector.InspectorScreenshot(CaptureKind.Visible).WaitAsync(token);
        var page = await inspector.InspectorScreenshot(CaptureKind.Page).WaitAsync(token);
        Check(viewport is { Width: > 100, Height: > 100 } && page != null && page.Height >= viewport.Height - 1 &&
            viewport.Png.AsSpan(0, 4).SequenceEqual(new byte[] { 137, 80, 78, 71 }), "The dock captures a viewport and the full page as PNG.");
        await tab.Execute("document.getElementById('inspector-target').style.cssText='position:fixed;left:8px;top:8px;width:80px;height:40px'");
        var node = await inspector.InspectorScreenshot(CaptureKind.Element).WaitAsync(token);
        var scale = tab.CaptureZoom * tab.CaptureBacking;
        Check(node != null && Math.Abs(node.Width - 80 * scale) <= 2 && Math.Abs(node.Height - 40 * scale) <= 2,
            $"Node screenshot must follow the selected border box, got {node?.Width} by {node?.Height} at {scale}.");
        await tab.Execute("document.getElementById('inspector-target').style.cssText='position:fixed;inset:0'");
        var pending = inspector.InspectorScreenshot(CaptureKind.Area);
        var selection = window.PageSelection!;
        selection.Press(new Point(18, 22));
        await selection.Release(new Point(68, 52));
        var selected = await pending.WaitAsync(token);
        Check(selected != null && Math.Abs(selected.Width - 50 * tab.CaptureBacking) <= 2 && window.PageSelection == null,
            "Area capture uses the rectangle and leaves the page interactive.");
        var cancelled = inspector.InspectorScreenshot(CaptureKind.Area);
        var click = window.PageSelection!;
        click.Press(new Point(24, 24));
        await click.Release(new Point(24, 24));
        Check(await cancelled.WaitAsync(token) == null && window.PageSelection == null, "Clicking without a drag cancels.");
    }

    private static async Task ExerciseWebInspector(App app, string origin, CancellationToken token)
    {
        if (!app.IsTest || !new Uri(origin).IsLoopback)
            throw new InvalidOperationException("Web Inspector tests require local pages.");
        var fixtureOrigin = JsonSerializer.Serialize(new Uri(origin).GetLeftPart(UriPartial.Authority));

        var prefs = app.Prefs;
        var savedDock = (prefs.DeveloperDock, prefs.DeveloperDockWidth, prefs.DeveloperDockHeight);
        (prefs.DeveloperDock, prefs.DeveloperDockWidth, prefs.DeveloperDockHeight) = (InspectorDock.Bottom, 485, 338);
        var saved = (prefs.EnableDeveloperTools, prefs.InspectorChrome, prefs.InspectorTheme,
            prefs.Look, prefs.FloatingNewTab, prefs.InspectorZoom, prefs.InspectorShortcuts, prefs.InspectorToolOrder);
        prefs.InspectorShortcuts = null;
        prefs.InspectorZoom = 1;
        prefs.InspectorToolOrder = InspectorToolLayout.Default.Select(tool => tool.ToString()).ToArray();
        prefs.EnableDeveloperTools = true;
        prefs.InspectorChrome = false;
        prefs.InspectorTheme = Look.System;
        prefs.FloatingNewTab = false;
        prefs.Look = Look.Light;
        var space = new Workspace { Profile = "Profile-" + Guid.NewGuid().ToString("N") };
        var window = app.OpenWindow(new WindowSession { Width = 1080, Height = 720, SpaceId = space.Id, Spaces = [space] });

        T? Element<T>(string id) where T : FrameworkElement => VisualChildren(window).OfType<T>().FirstOrDefault(
            item => item.IsVisible && AutomationProperties.GetAutomationId(item) == id);
        async Task Until(Func<bool> done, string reason)
        {
            for (var attempt = 0; attempt < 120; attempt++)
            {
                if (done()) return;
                await Task.Delay(25, token);
            }
            throw new InvalidOperationException(reason);
        }
        bool ConsoleHas(string text) => Element<ListBox>("WebInspectorConsole") is { } output && ConsoleText(output).Any(
            line => line.Contains(text, StringComparison.Ordinal)) == true;
        MenuItem? MenuEntry(string title) => window.BuildMainMenu(window).Items.OfType<MenuItem>()
            .FirstOrDefault(item => Equals(item.Header, title));
        bool AddressHasFocus() => Element<TextBox>("AddressEditor")?.IsKeyboardFocusWithin == true;
        async Task<string[]> InspectEntries(CoreWebView2 core)
        {
            var shown = new TaskCompletionSource<string[]>(TaskCreationOptions.RunContinuationsAsynchronously);
            void Menu(object? sender, CoreWebView2ContextMenuRequestedEventArgs args)
            {
                var entries = args.MenuItems.Where(item => item.Name == "inspectElement" || item.Label == "Inspect Element")
                    .Select(item => item.Name).ToArray();
                args.Handled = true;
                shown.TrySetResult(entries);
            }
            core.ContextMenuRequested += Menu;
            try
            {
                for (var attempt = 0; attempt < 3 && !shown.Task.IsCompleted; attempt++)
                {
                    await Idle(window, token);
                    await InspectorProtocol.Call(core, "Input.dispatchMouseEvent",
                        new { type = "mousePressed", x = 25, y = 25, button = "right", clickCount = 1 });
                    await InspectorProtocol.Call(core, "Input.dispatchMouseEvent",
                        new { type = "mouseReleased", x = 25, y = 25, button = "right", clickCount = 1 });
                    await Task.WhenAny(shown.Task, Task.Delay(1500, token));
                    token.ThrowIfCancellationRequested();
                }
                if (!shown.Task.IsCompleted) throw new TimeoutException("WebView2 did not deliver the fixture context menu.");
                return await shown.Task;
            }
            finally { core.ContextMenuRequested -= Menu; }
        }
        void Submit(string expression)
        {
            var prompt = Element<TextBox>("WebInspectorPrompt")!;
            prompt.Text = expression;
            prompt.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(window)!,
                Environment.TickCount, Key.Enter) { RoutedEvent = Keyboard.PreviewKeyDownEvent });
            Check(prompt.Text.Length == 0, "Enter submitted the inspector prompt.");
        }

        try
        {
            window.ToggleWebInspector();
            Check(Element<InspectorView>("WebInspector") is null, "A new empty tab has no inspector.");
            Check(MenuEntry("Web Inspector") is null && MenuEntry("Chromium DevTools") is null &&
                !window.RunShortcut(Key.F12, ModifierKeys.None), "Empty tabs offer no inspector commands.");
            var first = window.OpenTab(origin + "/inspector-first");
            var firstPage = window.GetPage(first);
            await WaitFor(firstPage, "/inspector-first", token);
            Check(await firstPage.Execute($"location.origin === {fixtureOrigin}") == "true",
                "The first fixture loaded a real loopback document.");
            await firstPage.Execute("document.body.innerHTML='<main id=\"inspector-target\" style=\"position:fixed;inset:0\">Inspector marker</main>'");
            var core = firstPage.Core!;
            var defaultEntries = await InspectEntries(core);
            Check(!core.Settings.AreDevToolsEnabled && defaultEntries.Length == 1 && defaultEntries[0] != "inspectElement",
                "The page menu offers exactly one Inspect Element entry routed to Search.");
            Check(MenuEntry("Inspect Element with") is null && MenuEntry("Chromium DevTools") is null,
                "The menu has a single inspector destination.");
            MenuEntry("Web Inspector")!.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Check(firstPage.WebInspectorOpen && window.RunShortcut(Key.F12, ModifierKeys.None),
                "The main menu opens the dock and registers F12.");
            // WebView2 accelerator callbacks dispatch commands at Input priority.
            await Until(() => !firstPage.WebInspectorOpen, "F12 did not close the dock opened from the menu.");

            Check(window.RunShortcut(Key.I, ModifierKeys.Control | ModifierKeys.Shift), "The Web Inspector shortcut is registered.");
            await Until(() => Element<TreeView>("WebInspectorElements")?.Items.Count > 0, "The Elements tree did not load.");
            var inspector = Element<InspectorView>("WebInspector")!;
            Check(inspector.Target == firstPage && inspector.Placement == InspectorDock.Bottom && Math.Abs(inspector.ActualHeight - 338) <= 1,
                "The inspector opens below the selected page at the release height.");
            var beforeReorder = inspector.ToolOrder;
            Check(inspector.SelectedTool == InspectorTool.Elements &&
                inspector.MoveToolTab(InspectorTool.Performance, InspectorTool.Sources) &&
                inspector.ToolOrder.SequenceEqual(beforeReorder.Take(2).Concat([InspectorTool.Performance])
                    .Concat(beforeReorder.Skip(2).Where(tool => tool != InspectorTool.Performance))) &&
                inspector.SelectedTool == InspectorTool.Elements &&
                prefs.InspectorToolOrder.SequenceEqual(inspector.ToolOrder.Select(tool => tool.ToString())),
                "Reordering inspector tabs moves the dropped tool, keeps selection, and saves the normal profile order.");
            window.InspectWebElement(firstPage, firstPage.InspectorDocument, 25, 25);
            await Until(() => Element<TextBox>("WebInspectorNode")?.Text.Contains("inspector-target") == true,
                "Inspect Element did not reveal the DOM node at the page location.");
            await CheckInspectorScreenshots(window, inspector, token);

            ClickInspectorTab(inspector, "CSS overview");
            async Task CaptureOverview()
            {
                var capture = Element<Button>("OverviewCapture")!;
                capture.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await Until(() => capture.IsEnabled && Element<ListBox>("OverviewRows")?.Items.Count > 0,
                    "CSS overview did not capture the page.");
            }
            await CaptureOverview();
            var sections = Element<ListBox>("OverviewGroups")!;
            var rows = Element<ListBox>("OverviewRows")!;
            int SelectorCount(string category) => int.Parse(rows.Items.Cast<object>().Select(item => item.ToString()!)
                .Single(title => title.StartsWith(category + " selectors ", StringComparison.Ordinal)).Split(' ')[^1]);
            string[] categories = ["Type", "Class", "Attribute", "Universal", "Non-simple", "ID"];
            var originalSelectors = categories.ToDictionary(category => category, SelectorCount);
            await firstPage.Execute("""
                (() => {
                    const sheet = document.createElement('style');
                    sheet.id = 'overview-fixture';
                    sheet.textContent = 'main > span.probe[data-name="a,b"]:is(div,.inside), * { --marker: 1 } @media (min-width: 1px) { #contrast-probe { color: #777; background: #888; font: 16px Arial; left: 31px; border: 2px solid #123456 } }';
                    document.head.append(sheet);
                    document.body.insertAdjacentHTML('beforeend', '<span id="contrast-probe">CSS capture</span>');
                })()
                """);
            await CaptureOverview();
            void SelectOverview(string section, string expected)
            {
                sections.SelectedItem = section;
                var match = rows.Items.Cast<object>().FirstOrDefault(row => row.ToString()!.Contains(expected, StringComparison.OrdinalIgnoreCase));
                Check(match != null, $"Missing {expected} in {section}: {string.Join(", ", rows.Items.Cast<object>().Take(6))}");
                rows.SelectedItem = match;
            }
            SelectOverview("Overview summary", "Style rules");
            foreach (var category in categories)
                Check(SelectorCount(category) == originalSelectors[category] + 1,
                    $"The fixture adds exactly one {category} selector across three selector compounds.");
            SelectOverview("Colors", "#123456");
            Check(Element<ListBox>("OverviewNodes")?.Items.Count == 1, "Four equal border colors count once per element.");
            var overviewNodes = Element<ListBox>("OverviewNodes")!;
            async Task HoverOverviewNode()
            {
                await Idle(window, token);
                var row = (ListBoxItem)overviewNodes.ItemContainerGenerator.ContainerFromIndex(0);
                row.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, Environment.TickCount)
                    { RoutedEvent = UIElement.MouseMoveEvent });
                await Until(() => inspector.DOMHighlight != null, "CSS overview did not highlight the hovered node.");
                var highlight = inspector.DOMHighlight!.Value;
                var description = await InspectorProtocol.Call(core, "DOM.describeNode", new { backendNodeId = highlight.NodeId });
                Check(description.GetProperty("node").GetProperty("attributes").EnumerateArray()
                        .Any(attribute => attribute.GetString() == "contrast-probe") &&
                    highlight.Rulers == prefs.InspectorShowRulersOnHover && highlight.Tooltip == prefs.InspectorDetailedInspectTooltip &&
                    inspector.SelectedTool == InspectorTool.CSSOverview && overviewNodes.SelectedIndex == -1,
                    "Hover should highlight the original CSS element with the Elements preferences without selecting it.");
            }
            await HoverOverviewNode();
            overviewNodes.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, Environment.TickCount)
                { RoutedEvent = UIElement.MouseLeaveEvent });
            Check(inspector.DOMHighlight == null, "Leaving the CSS node list clears the highlight.");
            await HoverOverviewNode();
            SelectOverview("Font info", "Arial");
            Check(inspector.DOMHighlight == null, "Changing the CSS results clears the previous highlight.");
            SelectOverview("Unused declarations", "left: 31px");
            SelectOverview("Media queries", "min-width");
            SelectOverview("Contrast issues", "#777777 on #888888");
            await HoverOverviewNode();
            Element<ListBox>("OverviewNodes")!.SelectedIndex = 0;
            await Until(() => Element<TextBox>("WebInspectorNode")?.Text.Contains("contrast-probe") == true,
                "The contrast issue did not reveal the original span in Elements.");
            Check(inspector.DOMHighlight == null, "Revealing the CSS node clears its hover highlight.");
            ClickInspectorTab(inspector, "CSS overview");
            SelectOverview("Colors", "#123456");
            await HoverOverviewNode();
            VisualChildren(inspector).OfType<Button>().Single(b => AutomationProperties.GetName(b) == "Clear CSS overview")
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(rows.Items.Count == 0 && inspector.DOMHighlight == null, "Clear releases the previous capture and highlight.");
            await firstPage.Execute("document.getElementById('overview-fixture').remove();document.getElementById('contrast-probe').remove()");
            ClickInspectorTab(inspector, "Elements");

            var dock = VisualChildren(inspector).OfType<Button>().Single(button =>
                AutomationProperties.GetName(button) == "Dock Web Inspector");
            var menuOpened = false;
            dock.ContextMenu.Opened += (_, _) =>
            {
                dock.ContextMenu.ApplyTemplate();
                menuOpened = dock.ContextMenu.IsOpen && dock.ContextMenu.FontFamily == Design.SmallText &&
                    (SystemParameters.HighContrast ||
                        dock.ContextMenu.Template.FindName("MenuSurface", dock.ContextMenu) is Border { CornerRadius.TopLeft: 9 });
            };
            dock.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Until(() => menuOpened,
                "The docking picker shares Search’s popup surface and font.");
            var grip = VisualChildren(inspector).OfType<Thumb>().Single(t =>
                AutomationProperties.GetName(t) == "Resize the developer tools");
            bool HitsGrip(double x, double y) =>
                inspector.InputHitTest(grip.TranslatePoint(new Point(x, y), inspector)) is DependencyObject hit &&
                (hit == grip || grip.IsAncestorOf(hit));
            Check(grip.ActualHeight == 9 && grip.Cursor == Cursors.SizeNS && HitsGrip(grip.ActualWidth / 2, 8),
                "The bottom dock has a nine-point resize target.");
            ClickInspectorMenuItem(dock, "Dock right");
            await Idle(window, token);
            Check(inspector.Placement == InspectorDock.Right && Math.Abs(inspector.ActualWidth - 485) <= 1 &&
                grip.ActualWidth == 9 && grip.Cursor == Cursors.SizeWE && HitsGrip(8, grip.ActualHeight / 2),
                "The side dock uses its own width and horizontal grip.");
            grip.RaiseEvent(new DragStartedEventArgs(0, 0) { RoutedEvent = Thumb.DragStartedEvent });
            grip.RaiseEvent(new DragDeltaEventArgs(1000, 0) { RoutedEvent = Thumb.DragDeltaEvent });
            await Idle(window, token);
            grip.RaiseEvent(new DragCompletedEventArgs(1000, 0, false) { RoutedEvent = Thumb.DragCompletedEvent });
            Check(prefs.DeveloperDockWidth == 270 && prefs.DeveloperDockHeight == 338 &&
                prefs.DeveloperDock == InspectorDock.Right, "Dragging the side dock respects the minimum and retains the bottom height.");
            Button TabButton(string title) => VisualChildren(inspector).OfType<Button>().Single(button =>
                AutomationProperties.GetName(button) == title);
            var overflow = Element<Button>("WebInspectorMoreTools");
            Check(overflow is not null && TabButton("Elements").IsVisible && !TabButton("Network").IsVisible &&
                Math.Abs(TabButton("Elements").TranslatePoint(new Point(), inspector).Y -
                    overflow.TranslatePoint(new Point(), inspector).Y) < 3,
                "The narrow side dock keeps the selected tab and overflow on one row.");
            dock.ContextMenu.IsOpen = false;
            ClickInspectorTab(inspector, "Network");
            await Idle(window, token);
            Check(TabButton("Network").IsVisible && Element<ListView>("WebInspectorNetworkRequests") is not null,
                "Choosing a hidden tab opens its panel and brings the tab into the strip.");

            var unloaded = false;
            inspector.Unloaded += (_, _) => unloaded = true;
            ClickInspectorMenuItem(dock, "Dock left");
            await Idle(window, token);
            Check(inspector.Placement == InspectorDock.Left &&
                inspector.TranslatePoint(new Point(), window).X < firstPage.View.TranslatePoint(new Point(), window).X &&
                TabButton("Network").IsVisible && Element<ListView>("WebInspectorNetworkRequests") is not null,
                "Redocking to the left moves the strip and preserves its selected panel.");
            ClickInspectorMenuItem(dock, "Dock bottom");
            await Idle(window, token);
            Check(inspector.Placement == InspectorDock.Bottom && inspector.ActualWidth > inspector.ActualHeight &&
                Math.Abs(inspector.ActualHeight - 338) <= 1 && prefs.DeveloperDock == InspectorDock.Bottom &&
                inspector.TranslatePoint(new Point(), window).Y > firstPage.View.TranslatePoint(new Point(), window).Y &&
                Element<Button>("WebInspectorMoreTools") is null && TabButton("Elements").IsVisible &&
                TabButton("Network").IsVisible && !unloaded,
                "The bottom dock gives all tabs room on one row and keeps the inspector mounted.");

            grip.RaiseEvent(new DragStartedEventArgs(0, 0) { RoutedEvent = Thumb.DragStartedEvent });
            // Reverse before layout runs; Thumb coordinates can still be measured from drag start.
            grip.RaiseEvent(new DragDeltaEventArgs(0, 500) { RoutedEvent = Thumb.DragDeltaEvent });
            grip.RaiseEvent(new DragDeltaEventArgs(0, 60) { RoutedEvent = Thumb.DragDeltaEvent });
            grip.RaiseEvent(new DragCompletedEventArgs(0, 60, false) { RoutedEvent = Thumb.DragCompletedEvent });
            await Idle(window, token);
            Check(Math.Abs(prefs.DeveloperDockHeight - 278) <= 1 && prefs.DeveloperDockWidth == 270,
                "Dragging the bottom dock retains the independently selected side width.");
            Check(window.RunShortcut(Key.J, ModifierKeys.Control | ModifierKeys.Alt), "The Web Console shortcut is registered.");
            await Until(() => Element<TextBox>("WebInspectorPrompt") is not null, "The console did not open.");
            await Until(() => window.InspectorOwnsKeyboard, "The console did not receive keyboard focus.");
            Check(window.RunShortcut(Key.P, ModifierKeys.Control | ModifierKeys.Shift) &&
                Element<TextBox>("WebInspectorQuickInput") is { Text: ">", IsKeyboardFocusWithin: true },
                "The focused dock takes the Run command shortcut ahead of the browser.");
            Check(window.RunShortcut(Key.Escape, ModifierKeys.None), "Escape dismisses the command menu.");
            await Until(() => Element<TextBox>("WebInspectorQuickInput") == null &&
                Element<TextBox>("WebInspectorPrompt")?.IsKeyboardFocusWithin == true,
                "Dismissing the menu restores focus to the console.");
            Check(window.RunShortcut(Key.OemPlus, ModifierKeys.Control) && prefs.InspectorZoom == 1.1 &&
                Math.Abs(inspector.ActualHeight - 278) <= 1, "The focused dock zooms independently of its outer bounds.");
            Check(window.RunShortcut(Key.D0, ModifierKeys.Control) && prefs.InspectorZoom == 1,
                "Reset zoom applies to the developer tools.");
            void DockKey(Key key, ModifierKeys modifiers = ModifierKeys.None) =>
                Check(window.RunShortcut(key, modifiers), $"The dock did not handle {modifiers} {key}.");
            void ShortcutButton(string suffix)
            {
                var button = Element<Button>("WebInspector" + suffix) ??
                    throw new InvalidOperationException("Missing DevTools key control " + suffix);
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }
            DockKey(Key.F1);
            await Until(() => Element<ComboBox>("WebInspectorShortcutPreset")?.IsKeyboardFocusWithin == true,
                "F1 opens shortcut settings in the dock.");
            var preset = Element<ComboBox>("WebInspectorShortcutPreset")!;
            ShortcutButton("Shortcut-CommandMenu");
            DockKey(Key.G);
            Check(inspector.RecordingShortcut && prefs.InspectorShortcuts == null, "Typed letters cannot become shortcuts.");
            DockKey(Key.Escape);
            Check(!inspector.RecordingShortcut && preset.IsVisible, "Escape stops recording and keeps settings open.");
            ShortcutButton("Shortcut-CommandMenu");
            DockKey(Key.F8);
            Check(Element<TextBlock>("WebInspectorShortcutWarning-CommandMenu")?.Text.Contains("Pause or resume") == true,
                "The edited key warns about a conflicting debugger shortcut.");
            ShortcutButton("ShortcutReset-CommandMenu");
            Check(prefs.InspectorShortcuts == null, "Resetting the last override removes the stored settings.");
            ShortcutButton("Shortcut-CommandMenu");
            DockKey(Key.F2);
            Check(prefs.InspectorShortcuts?.Overridden(DeveloperShortcutAction.CommandMenu) == true,
                "The chosen shortcut is saved.");
            DockKey(Key.Escape);
            await Until(() => !preset.IsVisible && Element<TextBox>("WebInspectorPrompt")?.IsKeyboardFocusWithin == true,
                "Closing shortcut settings returns to the current panel.");
            DockKey(Key.P, ModifierKeys.Control | ModifierKeys.Shift);
            Check(Element<TextBox>("WebInspectorQuickInput") == null, "The original command shortcut no longer opens the menu.");
            DockKey(Key.F2);
            Check(Element<TextBox>("WebInspectorQuickInput")?.Text == ">", "The newly assigned key runs the command menu.");
            DockKey(Key.Escape);
            await Until(() => window.InspectorOwnsKeyboard, "The console did not regain focus.");
            DockKey(Key.F1);
            preset.SelectedIndex = 1;
            Check(prefs.InspectorShortcuts is { Preset: DeveloperShortcutPreset.VisualStudioCode, Overrides.Count: 0 },
                "The Visual Studio Code preset removes custom keys.");
            DockKey(Key.Escape);
            await Until(() => !preset.IsVisible && window.InspectorOwnsKeyboard, "The selected preset did not leave settings.");
            DockKey(Key.F1);
            Check(Element<TextBox>("WebInspectorQuickInput")?.Text == ">", "Visual Studio Code uses F1 for the command menu.");
            DockKey(Key.Escape);
            await Until(() => window.InspectorOwnsKeyboard, "The command menu did not release focus.");
            DockKey(Key.OemComma, ModifierKeys.Control);
            await Until(() => preset.IsVisible, "Ctrl+, opens settings in the Visual Studio Code preset.");
            ShortcutButton("RestoreShortcuts");
            Check(preset.SelectedIndex == 0 && prefs.InspectorShortcuts == null, "Restore default shortcuts resets the preset.");
            DockKey(Key.Escape);
            await Until(() => !preset.IsVisible && window.InspectorOwnsKeyboard, "The dock did not return to the console.");
            await ExerciseFlameChartWheel(app, inspector, window, token);
            Check(window.RunShortcut(Key.F, ModifierKeys.Control) &&
                Element<TextBox>("WebInspectorFilter")?.IsKeyboardFocusWithin == true,
                "Find stays inside the focused inspector.");
            Submit("document.querySelector('main').textContent.toUpperCase()");
            await Until(() => ConsoleHas("INSPECTOR MARKER"), "The console did not evaluate in the selected page.");
            await firstPage.Execute("console.warn('inspector-console-warning')");
            await Until(() => ConsoleHas("[warning] inspector-console-warning"), "The console did not show a warning from the page.");
            await firstPage.Execute("console.log(1e20, 123456789012345678901)");
            await Until(() => ConsoleHas("[log] 100000000000000000000 123456789012345680000"),
                "Live console events must display large numbers with JavaScript's shortest digits.");
            Submit("-1e20");
            await Until(() => ConsoleHas("-100000000000000000000"), "The prompt did not display a large negative number.");

            prefs.InspectorChrome = prefs.InspectorDark = true;
            app.RefreshWebInspectors();
            if (!SystemParameters.HighContrast)
                Check(((SolidColorBrush)inspector.Background).Color == Color.FromRgb(0x1f, 0x1f, 0x1f),
                    "The open inspector adopts Chrome colors and can stay dark on a light window.");

            async Task ChooseTheme(string label, Look expected)
            {
                dock.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await Idle(window, token);
                var menu = dock.ContextMenu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "Theme"));
                var choices = menu.Items.OfType<MenuItem>().ToArray();
                Check(choices.Length == 3 && Equals(choices.Single(item => item.IsChecked).Tag, prefs.InspectorTheme),
                    "The inspector theme menu reflects the current preference.");
                var item = choices.Single(entry => Equals(entry.Header, label));
                dock.ContextMenu.IsOpen = false;
                item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                await Idle(window, token);
                Check(prefs.InspectorTheme == expected && !unloaded && ConsoleHas("-100000000000000000000"),
                    "A theme change keeps the selected panel and console output.");
            }
            prefs.Look = Look.Dark;
            await ChooseTheme("Light", Look.Light);
            Check(prefs.Look == Look.Dark && (SystemParameters.HighContrast ||
                ((SolidColorBrush)inspector.Background).Color == Colors.White),
                "The inspector can stay light on a dark window.");
            await ChooseTheme("System preference", Look.System);
            if (!SystemParameters.HighContrast)
                Check(((SolidColorBrush)inspector.Background).Color == Color.FromRgb(0x1f, 0x1f, 0x1f),
                    "System preference follows the browser appearance.");
            prefs.Look = Look.Light;
            await ChooseTheme("Dark", Look.Dark);
            Check(prefs.Look == Look.Light && prefs.InspectorDark && (SystemParameters.HighContrast ||
                ((SolidColorBrush)inspector.Background).Color == Color.FromRgb(0x1f, 0x1f, 0x1f)),
                "A dark inspector leaves the browser light and updates the legacy switch.");
            prefs.InspectorChrome = prefs.InspectorDark = false;
            app.RefreshWebInspectors();
            if (!SystemParameters.HighContrast)
                Check(((SolidColorBrush)inspector.Background).Color == Colors.White,
                    "Turning the settings off restores the window appearance.");

            Check(window.RunShortcut(Key.C, ModifierKeys.Control | ModifierKeys.Alt), "The element picker shortcut is registered.");
            await Until(() => inspector.PickingElement, "Inspect Element did not start the WebView2 element picker.");
            Check(window.CancelWebInspectorPick(), "Escape cancels an active picker.");
            await Until(() => !inspector.PickingElement, "The WebView2 element picker did not stop.");

            await firstPage.Execute("document.querySelector('main').id='picker-target'");
            window.ExecuteCommand("view.inspectElement");
            await Until(() => inspector.PickingElement, "Inspect Element did not restart the element picker.");
            await InspectorProtocol.Call(core, "Input.dispatchMouseEvent", new { type = "mouseMoved", x = 25, y = 25 });
            await InspectorProtocol.Call(core, "Input.dispatchMouseEvent",
                new { type = "mousePressed", x = 25, y = 25, button = "left", clickCount = 1 });
            await InspectorProtocol.Call(core, "Input.dispatchMouseEvent",
                new { type = "mouseReleased", x = 25, y = 25, button = "left", clickCount = 1 });
            await Until(() => !inspector.PickingElement && Element<TextBox>("WebInspectorNode")?.Text.Contains("picker-target") == true,
                "Clicking the page did not reveal the picked element and end picking.");

            await ExerciseInspectorElements(inspector, firstPage, token);

            var second = window.OpenTab(origin + "/inspector-second");
            var secondPage = window.GetPage(second);
            await WaitFor(secondPage, "/inspector-second", token);
            Check(await secondPage.Execute($"location.origin === {fixtureOrigin}") == "true",
                "The second fixture loaded a real loopback document.");
            await secondPage.Execute("document.body.innerHTML='<main>Second inspector marker</main>'");
            Check(Element<InspectorView>("WebInspector") is null, "The first page's dock disappears while another page is selected.");
            window.ShowWebConsole();
            Submit("document.querySelector('main').textContent.toUpperCase()");
            await Until(() => ConsoleHas("SECOND INSPECTOR MARKER"), "The second page did not get its own console.");
            // The console result may arrive before the first WPF arrange pass.
            await Idle(window, token);
            Check(secondPage.Inspector is { Placement: InspectorDock.Bottom } secondInspector &&
                Math.Abs(secondInspector.ActualHeight - prefs.DeveloperDockHeight) <= 1 &&
                secondInspector.ToolOrder.SequenceEqual(inspector.ToolOrder),
                "A newly created inspector on another page restores the selected edge, height, and tab order.");
            Check(!ConsoleText(Element<ListBox>("WebInspectorConsole")!).Contains("INSPECTOR MARKER"),
                "The second page does not evaluate in the first page's document.");
            Check(!ConsoleHas("inspector-console-warning"), "The inspector keeps logs with the page that produced them.");
            window.Select(first);
            await Until(() => Element<InspectorView>("WebInspector") == inspector, "The first page did not get its dock back.");
            Check(inspector.Placement == InspectorDock.Bottom, "Changing tabs preserves the first page's dock position.");
            ClickInspectorMenuItem(dock, "Undock into separate window");
            await Idle(window, token);
            Check(Window.GetWindow(inspector) is { IsVisible: true } floating && floating != window && floating.Owner == window,
                "Undocking moves the same inspection session into an owned window.");
            ClickInspectorMenuItem(dock, "Dock bottom");
            await Idle(window, token);
            Check(Window.GetWindow(inspector) == window && firstPage.Inspector == inspector,
                "Redocking preserves the inspected page and session.");
            await firstPage.Execute("localStorage.setItem('test.inspector','sample-value');" +
                "localStorage.setItem('test.json', encodeURIComponent(JSON.stringify({items:[1, 2], empty:{}})))");
            inspector.ShowTool(InspectorTool.Application);
            await Until(() => Element<ListView>("ApplicationRows")?.Items.Cast<object>()
                .Any(x => x.ToString()!.Contains("test.inspector")) == true, "Application could not read local storage.");
            var storageRows = Element<ListView>("ApplicationRows")!;
            storageRows.SelectedItem = storageRows.Items.Cast<object>().Single(row => row.ToString()!.Contains("test.json"));
            Check(Element<TreeView>("ApplicationValueTree") == null, "Encoded JSON appears as text before decoding.");
            var decodeStorage = VisualChildren(inspector).OfType<CheckBox>().Single(box =>
                box.Content?.ToString() == "Show URL-decoded" || AutomationProperties.GetName(box) == "Show URL-decoded");
            decodeStorage.IsChecked = true;
            decodeStorage.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            await Idle(window, token);
            var storageTree = Element<TreeView>("ApplicationValueTree");
            Check(storageTree?.Items.Count == 1, "Decoding shows the JSON tree.");
            var jsonRoot = (TreeViewItem)storageTree!.Items[0];
            var nested = (TreeViewItem)jsonRoot.Items[0];
            nested.IsExpanded = true;
            Check(nested.Items.Count == 2, "Storage tree expands nested array values.");
            var emptyObject = (TreeViewItem)jsonRoot.Items[1];
            Check(emptyObject.ContextMenu.Items.OfType<MenuItem>().Any(item => item.Header?.ToString() == "Copy object"),
                "Empty JSON objects keep the Copy object action.");
            decodeStorage.IsChecked = false;
            decodeStorage.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Check(storageTree.Items.Count == 0, "Turning off decoding restores the encoded text.");
            inspector.ShowTool(InspectorTool.Issues);
            Check(Element<ListBox>("IssuesList") is not null && Element<TextBox>("IssueDetails") is not null,
                "The page owns its issue groups and affected resource details.");
            inspector.ShowTool(InspectorTool.Coverage);
            var usedSpans = new List<InspectorView.UsedRange>();
            Check(InspectorView.CountBlocks([(0, 100, true), (15, 75, false), (30, 40, true)], usedSpans) == (100, 50, 15) &&
                usedSpans.SequenceEqual([new(0, 15), new(30, 40), new(75, 100)]),
                "Nested executed blocks inside an unused region restore only their own length.");
            Check(InspectorView.CountCSSUsage(100, [(30, 62), (0, 45), (34, 45), (80, 120)]) == (82, 62) &&
                InspectorView.CountCSSUsage(100, [(0, 80), (0, 80)]) == (80, 80) &&
                InspectorView.CountCSSUsage(100, []) == (0, 0),
                "CSS spans merge without double counting and retain unused tails and totally unused sheets.");
            Button? RecordingButton(string label) => VisualChildren(inspector).OfType<Button>()
                .FirstOrDefault(b => AutomationProperties.GetName(b) == label && b.IsEnabled);
            var reloaded = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            void Reloaded(object? sender, CoreWebView2NavigationCompletedEventArgs args) => reloaded.TrySetResult(args.IsSuccess);
            var coverageMode = Element<ComboBox>("CoverageMode")!;
            coverageMode.SelectedItem = "Per block";
            core.NavigationCompleted += Reloaded;
            try
            {
                RecordingButton("Reload and start coverage")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await Until(() => RecordingButton("Stop coverage") != null || RecordingButton("Reload and start coverage") != null,
                    "Coverage did not start.");
                Check(RecordingButton("Stop coverage") != null, "Recording unavailable: " + Element<TextBlock>("CoverageStatus")?.Text);
                Check(!coverageMode.IsEnabled && coverageMode.SelectedIndex == 1, "The active recording locks block granularity.");
                Check(await reloaded.Task.WaitAsync(TimeSpan.FromSeconds(8), token), "Coverage reload failed.");
                reloaded = new(TaskCreationOptions.RunContinuationsAsynchronously);
                RecordingButton("Restart coverage and reload")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check(await reloaded.Task.WaitAsync(TimeSpan.FromSeconds(8), token) &&
                    RecordingButton("Stop coverage") != null, "Restart coverage while recording.");
            }
            finally { core.NavigationCompleted -= Reloaded; }
            await WaitFor(firstPage, "/inspector-first", token);
            const string initialCSS = "body{color:navy}";
            const string laterCSS = ".later{outline:2px solid red}";
            const string probeCSS = initialCSS + laterCSS + ".unusedRule{margin:9px}";
            const string unusedCSS = ".completelyUnused{border:3px solid lime}";
            const string linkedRule = "body{padding:1px}";
            const string linkedCSS = linkedRule + ".linkedUnused{color:purple}";
            string linkedUrl;
            using (var cssServer = new TcpListener(IPAddress.Loopback, 0))
            using (var cssLifetime = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                cssServer.Start();
                linkedUrl = $"http://127.0.0.1:{((IPEndPoint)cssServer.LocalEndpoint).Port}/usage.css";
                var server = ServeMapFixtures(cssServer, new() { ["/usage.css"] = Encoding.UTF8.GetBytes(linkedCSS) },
                    "", cssLifetime.Token);
                try
                {
                    var loaded = await InspectorProtocol.Call(core, "Runtime.evaluate", new
                    {
                        awaitPromise = true, returnByValue = true,
                        expression = $$"""
                            new Promise(resolve => {
                                const link = document.createElement('link');
                                link.rel = 'stylesheet';
                                link.href = '{{linkedUrl}}';
                                link.onload = () => resolve(getComputedStyle(document.body).paddingTop === '1px');
                                link.onerror = () => resolve(false);
                                document.head.append(link);
                            })
                            """
                    }).WaitAsync(TimeSpan.FromSeconds(5), token);
                    Check(loaded.GetProperty("result").GetProperty("value").GetBoolean(), "The linked CSS fixture must load.");
                }
                finally { cssLifetime.Cancel(); await server; }
            }
            await firstPage.Execute($$"""
                for (const text of ['{{probeCSS}}', '{{unusedCSS}}']) {
                    const style = document.createElement('style');
                    style.textContent = text;
                    document.head.append(style);
                }
                getComputedStyle(document.body).color;
                """);
            var coverage = Element<ListBox>("CoverageResults")!;
            var coverageType = Element<ComboBox>("CoverageType")!;
            coverageType.SelectedItem = "CSS";
            RecordingButton("Update CSS coverage")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Until(() => RecordingButton("Update CSS coverage") != null || RecordingButton("Reload and start coverage") != null,
                "Live CSS coverage did not finish.");
            InspectorView.CoverageEntry? Sheet(string text) => coverage.Items.Cast<InspectorView.CoverageEntry>()
                .FirstOrDefault(entry => entry.Kind == "CSS" && entry.Total == text.Length && entry.Url.Contains("/inspector-first"));
            string Report() => Element<TextBlock>("CoverageStatus")?.Text + " " + string.Join(" | ", coverage.Items.Cast<object>().Take(8));
            Check(Sheet(probeCSS)?.Used == initialCSS.Length && Sheet(unusedCSS)?.Used == 0 &&
                RecordingButton("Stop coverage") != null, "Missing live CSS usage or entirely unused sheet. " + Report());
            await firstPage.Execute("document.body.classList.add('later');getComputedStyle(document.body).outline;");
            await firstPage.Execute("function neverUsedProbe(){return 18;}\n\nwindow.ranProbe=true;\n//# sourceURL=https://example.test/coverage-fixture.js");
            coverageType.SelectedIndex = 0;
            RecordingButton("Stop coverage")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Until(() => coverage.Items.Cast<object>().Any(row => row.ToString()!.Contains("coverage-fixture.js")) &&
                coverage.Items.Cast<object>().Any(row => row.ToString()!.StartsWith("CSS")), "Missing live script or stylesheet coverage.");
            Check(Sheet(probeCSS)?.Used == initialCSS.Length + laterCSS.Length && Sheet(unusedCSS)?.Used == 0,
                "Stopping must merge later CSS usage with earlier deltas. " + Report());
            var linkedSheet = coverage.Items.Cast<InspectorView.CoverageEntry>().Single(entry => entry.Url == linkedUrl);
            Check(linkedSheet.Used == linkedRule.Length && linkedSheet.Total == linkedCSS.Length,
                "A linked stylesheet retains its URL and unused tail.");
            var allRows = coverage.Items.Cast<InspectorView.CoverageEntry>().ToArray();
            Check(coverageMode.IsEnabled && allRows.SequenceEqual(allRows.OrderByDescending(row => row.Total - row.Used)
                .ThenBy(row => row.Url, StringComparer.Ordinal)), "Stop unlocks the picker and sorts ties by URL.");
            coverageType.SelectedItem = "CSS";
            Check(coverage.Items.Count == allRows.Count(row => row.Kind == "CSS") &&
                coverage.Items.Cast<InspectorView.CoverageEntry>().All(row => row.Kind == "CSS") &&
                Sheet(unusedCSS)?.UnusedLabel.EndsWith("(100%)") == true, "CSS results include fully unused sheets.");
            coverageType.SelectedIndex = 0;
            Element<TextBox>("CoverageFilter")!.Text = "missing-coverage-fixture-12345";
            Check(coverage.Items.Count == 0 && Element<TextBlock>("CoverageStatus")!.Text == "No files match the filter.",
                "Empty filters are distinct from an empty recording.");
            Element<TextBox>("CoverageFilter")!.Text = "  coverage-FIXTURE  ";
            Check(coverage.Items.Count == 1, "The coverage filter selects a single script regardless of case.");
            var filtered = (InspectorView.CoverageEntry)coverage.Items[0];
            Check(Element<TextBlock>("CoverageStatus")!.Text.Contains($"{filtered.Used:N0} of {filtered.Total:N0} characters used ({100d * filtered.Used / filtered.Total:F1}%)"),
                "Only the filtered script contributes to the usage summary.");
            coverage.ScrollIntoView(coverage.Items[0]);
            await Until(() => VisualChildren(coverage).OfType<CoverageBar>().Any(bar => bar.ActualWidth > 0 &&
                bar.DataContext is InspectorView.CoverageEntry row && row.Total == (int)bar.GetValue(CoverageBar.MaximumProperty)),
                "The usage bar rescales to the filtered script.");
            coverage.SelectedIndex = 0;
            string? copiedUrl = null;
            inspector.NetworkCopySink = value => copiedUrl = value;
            try { ((MenuItem)coverage.ContextMenu.Items[1]).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent)); }
            finally { inspector.NetworkCopySink = null; }
            Check(copiedUrl == "https://example.test/coverage-fixture.js", "Copy only the selected coverage URL.");
            var coveragePath = Path.Combine(app.DataPath, "coverage-probe.json");
            Check(await inspector.ExportCoverage(coveragePath), "Export live script coverage.");
            using (var coverageFile = JsonDocument.Parse(await File.ReadAllBytesAsync(coveragePath, token)))
            {
                var entry = coverageFile.RootElement.EnumerateArray().Single(item =>
                    item.GetProperty("url").GetString() == "https://example.test/coverage-fixture.js");
                var script = entry.GetProperty("text").GetString()!;
                var spans = entry.GetProperty("ranges").EnumerateArray().Select(range =>
                    (Start: range.GetProperty("start").GetInt32(), End: range.GetProperty("end").GetInt32())).ToArray();
                var executed = script.IndexOf("ranProbe", StringComparison.Ordinal);
                var unused = script.IndexOf("return 18", StringComparison.Ordinal);
                Check(executed >= 0 && unused >= 0 && spans.All(span => span.Start >= 0 && span.Start < span.End && span.End <= script.Length) &&
                    spans.Any(span => span.Start <= executed && executed < span.End) &&
                    !spans.Any(span => span.Start <= unused && unused < span.End),
                    "Saved coverage contains source and executed ranges, excluding the uncalled function.");
            }
            coverage.SelectedIndex = 0;
            coverage.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(window)!,
                Environment.TickCount, Key.Enter) { RoutedEvent = Keyboard.KeyDownEvent });
            await Until(() => inspector.SelectedTool == InspectorTool.Sources &&
                Element<TextBox>("WebInspectorSourceText")?.Text.Contains("neverUsedProbe") == true,
                "Open recorded inline script at its sourceURL.");
            var gutter = VisualChildren(inspector).OfType<SourceLineNumbers>().Single();
            Check(gutter.UsageAt(1) == 1 && gutter.UsageAt(2) == 0 && gutter.UsageAt(3) == 2,
                "Coverage marks unused, blank and executed lines.");
            inspector.ShowTool(InspectorTool.Coverage);
            Element<TextBox>("CoverageFilter")!.Clear();
            async Task OpenCSS(InspectorView.CoverageEntry entry, string expected, int offset)
            {
                coverage.SelectedItem = entry;
                coverage.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(window)!,
                    Environment.TickCount, Key.Enter) { RoutedEvent = Keyboard.KeyDownEvent });
                await Until(() => inspector.SelectedTool == InspectorTool.Sources &&
                    Element<TextBox>("WebInspectorSourceText")?.Text.Length > 0,
                    $"Opening CSS coverage must show source text for {entry.Url}.");
                var source = Element<TextBox>("WebInspectorSourceText")!;
                Check(source.Text == expected && source.SelectedText == "." && source.SelectionStart == offset,
                    $"Expected first unused selector in {entry.Url} at {offset}, got {source.SelectionStart} " +
                    $"(recorded {entry.First}, selected '{source.SelectedText}', source '{source.Text}').");
            }
            await OpenCSS(linkedSheet, linkedCSS, linkedRule.Length);
            inspector.ShowTool(InspectorTool.Coverage);
            await OpenCSS(Sheet(probeCSS)!, probeCSS, initialCSS.Length + laterCSS.Length);
            inspector.ShowTool(InspectorTool.Coverage);
            RecordingButton("Clear coverage")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(coverage.Items.Count == 0 && RecordingButton("Export JavaScript coverage with source text") == null &&
                RecordingButton("Clear coverage") == null, "Clear coverage removes export data and results.");
            async Task HoverBeforeLeaving()
            {
                inspector.ShowTool(InspectorTool.CSSOverview);
                await firstPage.Execute("document.body.innerHTML='<span id=contrast-probe style=\"border:2px solid #123456\">CSS</span>'");
                await CaptureOverview();
                SelectOverview("Colors", "#123456");
                await HoverOverviewNode();
            }
            await HoverBeforeLeaving();
            window.Navigate(origin + "/inspector-css-cleanup");
            await WaitFor(firstPage, "/inspector-css-cleanup", token);
            Check(inspector.DOMHighlight == null && rows.Items.Count == 0, "Navigation clears the CSS capture and hover.");
            await HoverBeforeLeaving();
            window.ToggleWebInspector();
            Check(inspector.DOMHighlight == null, "Closing the inspector clears its CSS highlight.");
            Check(!firstPage.WebInspectorOpen && secondPage.WebInspectorOpen && Element<InspectorView>("WebInspector") is null,
                "Toggling the inspector closes the selected page's dock.");
            for (var round = 0; round < 2; round++)
            {
                window.Select(first);
                await Idle(window, token);
                Check(window.Active == first && window.GetPage(first) == firstPage && !firstPage.WebInspectorOpen,
                    "Returning to the page keeps the existing browser surface after the dock closes.");
                Check(window.RunShortcut(Key.T, ModifierKeys.Control), "Ctrl+T opens a new tab after closing the inspector.");
                await Until(() => window.Active?.Url == Address.Blank && AddressHasFocus(),
                    "The new tab's editor did not receive focus after using Developer Tools.");
                await Idle(window, token);
                Check(Keyboard.FocusedElement == Element<TextBox>("AddressEditor") && AddressHasFocus(),
                    "The live address field retains keyboard focus as the new tab settles.");
                Keyboard.ClearFocus();
                Check(window.RunShortcut(Key.L, ModifierKeys.Control), "Ctrl+L opens the address editor.");
                await Until(AddressHasFocus, "Ctrl+L did not give focus back to the new tab's address editor.");
                await Idle(window, token);
                Check(Keyboard.FocusedElement == Element<TextBox>("AddressEditor") && AddressHasFocus(),
                    "Ctrl+L leaves focus on the mounted address editor after layout.");
            }
            prefs.EnableDeveloperTools = false;
            app.PreferencesChanged();
            Check(!secondPage.WebInspectorOpen, "Disabling developer tools also closes background docks.");

            var path = "/inspector-f12-" + Guid.NewGuid().ToString("N");
            var tab = window.OpenTab(origin + path);
            var target = window.GetPage(tab);
            await WaitFor(target, path, token);
            var pid = target.Core!.BrowserProcessId;
            var marker = new Uri(origin).Authority + path;
            Check(ExternalInspector(pid, marker) == 0 && MenuEntry("Web Inspector") is null &&
                !target.Core.Settings.AreDevToolsEnabled && (await InspectEntries(target.Core)).Length == 0 &&
                !window.RunShortcut(Key.I, ModifierKeys.Control | ModifierKeys.Shift) &&
                !window.RunShortcut(Key.F12, ModifierKeys.None),
                "Disabling developer tools removes their live menu, keyboard and page-menu entry points.");
            prefs.EnableDeveloperTools = true;
            app.PreferencesChanged();
            Check(window.RunShortcut(Key.F12, ModifierKeys.None), "F12 opens the in-app inspector.");
            await Until(() => Element<InspectorView>("WebInspector")?.Target == target &&
                Element<TreeView>("WebInspectorElements")?.Items.Count > 0, "F12 did not dock DevTools to the active page.");
            Check(Element<InspectorView>("WebInspector")!.ToolOrder.SequenceEqual(inspector.ToolOrder),
                "Closing and reopening from F12 restores the saved top-level tab order.");
            Check(!target.Core.Settings.AreDevToolsEnabled && ExternalInspector(pid, marker) == 0,
                "WebView2's inspector UI stays disabled while Search's dock is open.");
            Check(window.RunShortcut(Key.F12, ModifierKeys.None), "F12 closes the in-app inspector.");
            await Until(() => !target.WebInspectorOpen, "F12 left the inspector open.");
            Check(await target.Execute("location.pathname") == JsonSerializer.Serialize(path),
                "Closing the dock leaves the inspected page intact.");
        }
        finally
        {
            window.Close();
            (prefs.DeveloperDock, prefs.DeveloperDockWidth, prefs.DeveloperDockHeight) = savedDock;
            (prefs.EnableDeveloperTools, prefs.InspectorChrome, prefs.InspectorTheme,
                prefs.Look, prefs.FloatingNewTab, prefs.InspectorZoom, prefs.InspectorShortcuts, prefs.InspectorToolOrder) = saved;
        }
    }
    private static IEnumerable<string> ConsoleText(ListBox output) =>
        output.Items.Cast<InspectorConsoleEntry>().Select(row => row.Text);

    private static async Task ShowInspectorPreferences(InspectorView inspector, BrowserWindow window, CancellationToken token)
    {
        var preferences = VisualChildren(inspector).OfType<Button>().Single(button =>
            AutomationProperties.GetName(button) == "DevTools preferences");
        preferences.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Idle(window, token);
    }

    private static async Task<ComboBox> OpenFlameChartPreferences(InspectorView inspector, BrowserWindow window,
        CancellationToken token)
    {
        await ShowInspectorPreferences(inspector, window, token);
        return VisualChildren(inspector).OfType<ComboBox>().Single(box =>
            AutomationProperties.GetAutomationId(box) == "WebInspectorFlameChartNavigation");
    }

    private static CheckBox SetInspectorPreference(InspectorView inspector, string key, bool value)
    {
        var option = VisualChildren(inspector).OfType<CheckBox>().Single(box =>
            AutomationProperties.GetAutomationId(box) == "WebInspectorPreference" + key);
        option.IsChecked = value;
        option.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        return option;
    }

    private static async Task ExerciseFlameChartWheel(App app, InspectorView inspector, BrowserWindow window,
        CancellationToken token)
    {
        var saved = (app.Prefs.InspectorFlameChartNavigation, app.Prefs.InspectorNumberKeysSwitchPanels);
        var path = Path.Combine(app.DataPath, "performance-wheel-fixture.json");
        try
        {
            app.Prefs.InspectorFlameChartNavigation = "modern";
            app.Prefs.InspectorNumberKeysSwitchPanels = false;
            var calls = Enumerable.Range(0, 28).Select(depth =>
                new DeveloperPerformanceEvent("JavaScriptFrame", $"frame {depth}", depth, 200 - depth * 2, Depth: depth));
            var recording = new DeveloperPerformanceProfile(calls, 200, "Wheel navigation");
            File.WriteAllBytes(path, DeveloperPerformanceTrace.Export(recording));
            inspector.ShowTool(InspectorTool.Performance);
            Check(await inspector.TransferPerformance(true, path), "The deep timeline fixture loads.");
            await Idle(window, token);
            var chart = VisualChildren(inspector).OfType<DeveloperPerformanceChart>().Single();
            chart.MaxHeight = 85;
            await Idle(window, token);
            var full = AutomationProperties.GetHelpText(chart);
            Check(inspector.NavigateFlameChart(chart.ActualWidth / 2, 0, -120, ModifierKeys.None) &&
                chart.RowsOffset > 0 && AutomationProperties.GetHelpText(chart) == full,
                "Modern scroll moves the call rows while keeping the time range.");
            Check(inspector.NavigateFlameChart(chart.ActualWidth / 2, 0, 120, ModifierKeys.Control) &&
                AutomationProperties.GetHelpText(chart) != full, "Control-scroll zooms around the pointer.");
            var zoomed = AutomationProperties.GetHelpText(chart);
            var host = (System.Windows.Interop.HwndSource)PresentationSource.FromVisual(chart);
            var position = chart.PointToScreen(new Point(chart.ActualWidth / 2, chart.ActualHeight / 2));
            var packed = (nint)((uint)(ushort)(short)position.X | (uint)(ushort)(short)position.Y << 16);
            SendMessage(host.Handle, 0x020E, 120 << 16, packed);
            Check(AutomationProperties.GetHelpText(chart) != zoomed, "A native horizontal wheel message pans the time range.");
            Check(!inspector.TryInspectorKey(Key.D1, ModifierKeys.Control), "Numbered panel selection is off by default.");
            Check(inspector.TryInspectorKey(Key.F1, ModifierKeys.None), "F1 opens DevTools settings.");
            var mode = await OpenFlameChartPreferences(inspector, window, token);
            var theme = VisualChildren(inspector).OfType<ComboBox>().Single(box =>
                AutomationProperties.GetAutomationId(box) == "WebInspectorPreferenceTheme");
            var dock = VisualChildren(inspector).OfType<ComboBox>().Single(box =>
                AutomationProperties.GetAutomationId(box) == "WebInspectorPreferenceDock");
            var zoom = VisualChildren(inspector).OfType<TextBlock>().Single(label =>
                AutomationProperties.GetAutomationId(label) == "WebInspectorPreferenceZoom");
            var priorTheme = theme.SelectedIndex;
            var priorDock = dock.SelectedIndex;
            var alternateTheme = priorTheme == (int)Look.Dark ? Look.Light : Look.Dark;
            theme.SelectedIndex = (int)alternateTheme;
            Check(app.Prefs.InspectorTheme == alternateTheme, "Appearance selects the existing inspector theme.");
            theme.SelectedIndex = priorTheme;
            dock.SelectedIndex = 3;
            Check(inspector.Placement == InspectorDock.Right, "Appearance moves the existing inspector dock.");
            dock.SelectedIndex = priorDock;
            var initialZoom = zoom.Text;
            var zoomIn = VisualChildren(inspector).OfType<Button>().Single(button =>
                AutomationProperties.GetName(button) == "Zoom DevTools in");
            zoomIn.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Check(zoom.Text != initialZoom, "Appearance shows the applied zoom level.");
            var zoomOut = VisualChildren(inspector).OfType<Button>().Single(button =>
                AutomationProperties.GetName(button) == "Zoom DevTools out");
            zoomOut.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Check(zoom.Text == initialZoom, "The same zoom control returns to the previous level.");
            Check(mode.SelectedIndex == 0, "The default wheel mode is Modern.");
            mode.SelectedIndex = 1;
            var numbers = VisualChildren(inspector).OfType<CheckBox>().Single(box =>
                AutomationProperties.GetAutomationId(box) == "WebInspectorNumberKeysSwitchPanels");
            numbers.IsChecked = true;
            numbers.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Check(app.Prefs.InspectorNumberKeysSwitchPanels, "The numbered shortcut choice is saved.");
            Check(app.Prefs.InspectorFlameChartNavigation == "classic", "Changing to Classic updates the saved preference.");
            Check(inspector.TryInspectorKey(Key.Escape, ModifierKeys.None), "Escape returns to the timeline.");
            await Idle(window, token);
            var previous = AutomationProperties.GetHelpText(chart);
            Check(inspector.NavigateFlameChart(chart.ActualWidth / 2, 0, 120, ModifierKeys.None) &&
                AutomationProperties.GetHelpText(chart) != previous, "Classic wheel zooms without a modifier.");
            var offset = chart.RowsOffset;
            Check(inspector.NavigateFlameChart(chart.ActualWidth / 2, 0, -120, ModifierKeys.Shift) &&
                chart.RowsOffset > offset, "Classic Shift+wheel scrolls the call rows.");
            inspector.ShowTool(InspectorTool.Console);
            inspector.FocusTool();
            await Idle(window, token);
            Check(window.RunShortcut(Key.D3, ModifierKeys.Control) &&
                inspector.SelectedTool == InspectorTool.Performance && inspector.ToolOrder[2] == InspectorTool.Performance,
                "Ctrl+3 selects the Performance panel at its reordered position while DevTools has focus.");
            chart.MaxHeight = double.PositiveInfinity;
        }
        finally
        {
            (app.Prefs.InspectorFlameChartNavigation, app.Prefs.InspectorNumberKeysSwitchPanels) = saved;
            File.Delete(path);
            inspector.ShowTool(InspectorTool.Console);
            inspector.FocusTool();
            await Idle(window, token);
        }
    }

}
