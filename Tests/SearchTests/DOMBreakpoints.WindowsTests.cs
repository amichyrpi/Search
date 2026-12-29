using System.Windows.Automation;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseDOMStops(InspectorView view, TabPage page, CancellationToken token)
    {
        T Find<T>(string name) where T : FrameworkElement => VisualChildren(view).OfType<T>()
            .Single(element => AutomationProperties.GetAutomationId(element) == "WebInspector" + name);
        var core = page.Core!;
        var pause = Find<Button>("DebuggerPause");
        var status = Find<TextBlock>("DebuggerStatus");
        var clear = Find<Button>("DebuggerClear");
        var tree = Find<TreeView>("Elements");
        var menu = tree.ContextMenu!;
        var mode = Find<ComboBox>("ElementMode");
        await page.Execute("document.body.insertAdjacentHTML('beforeend', '<div id=searchDOMStop></div>')");
        await view.RefreshElements();
        var result = await InspectorProtocol.Call(core, "Runtime.evaluate", new { expression = "document.getElementById('searchDOMStop')" });
        var element = await InspectorProtocol.Call(core, "DOM.describeNode",
            new { objectId = result.GetProperty("result").GetProperty("objectId").GetString() });
        var backend = element.GetProperty("node").GetProperty("backendNodeId").GetInt32();

        async Task Expect(Func<bool> ready, string action)
        {
            for (var n = 0; n < 180 && !ready(); n++) await Task.Delay(20, token);
            Check(ready(), action + " / " + status.Text);
        }

        foreach (var (kind, script, reason) in new[]
        {
            ("attribute-modified", "setAttribute('data-test','b')", "attribute modification"),
            ("subtree-modified", "appendChild(document.createElement('span'))", "subtree modification"),
            ("node-removed", "remove()", "node removal")
        })
        {
            view.ShowTool(InspectorTool.Elements);
            await view.Reveal(backend);
            menu.RaiseEvent(new RoutedEventArgs(ContextMenu.OpenedEvent));
            var item = ((MenuItem)menu.Items[0]).Items.OfType<MenuItem>().Single(entry =>
                AutomationProperties.GetAutomationId(entry) == "WebInspectorBreak-" + kind);
            item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            await Expect(() => status.Text == "1 breakpoint", "Add DOM breakpoint " + kind);
            if (kind == "attribute-modified")
            {
                mode.SelectedItem = "DOM Breakpoints";
                bool HasToggle(bool enabled, CheckBox? previous = null) =>
                    VisualChildren(view).OfType<CheckBox>().Any(c =>
                        AutomationProperties.GetAutomationId(c) == "WebInspectorDOMStop-" + kind &&
                        c != previous && c.IsEnabled && c.IsChecked == enabled);
                await Expect(() => HasToggle(true), "Show DOM breakpoint");
                var toggle = Find<CheckBox>("DOMStop-" + kind);
                toggle.IsChecked = false;
                toggle.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
                await Expect(() => HasToggle(false, toggle), "Disable DOM stop");
                await page.Execute("document.getElementById('searchDOMStop').setAttribute('data-test','a')").WaitAsync(TimeSpan.FromSeconds(3), token);
                var off = Find<CheckBox>("DOMStop-" + kind);
                off.IsChecked = true;
                off.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
                await Expect(() => HasToggle(true, off), "Re-enable DOM stop");
                mode.SelectedItem = "Markup";
            }
            var executing = page.Execute("document.getElementById('searchDOMStop')." + script + ";void 0");
            await Expect(() => Equals(pause.Content, "Resume") && status.Text == "Paused on " + reason, "Pause on " + reason);
            pause.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await executing.WaitAsync(TimeSpan.FromSeconds(3), token);
            await Expect(() => Equals(pause.Content, "Pause"), "Resume after " + reason);
            clear.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Expect(() => !clear.IsEnabled, "Remove DOM breakpoint " + kind);
        }

        var pane = Find<Button>("DebuggerBreakpoints");
        pane.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Expect(() => VisualChildren(view).OfType<TextBox>().Any(entry =>
            AutomationProperties.GetAutomationId(entry) == "WebInspectorXHRPattern"), "Show XHR/fetch controls");
        Find<TextBox>("XHRPattern").Text = "/break-here";
        Find<Button>("AddXHR").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Expect(() => clear.IsEnabled && status.Text == "1 breakpoint", "Arm fetch breakpoint");
        await page.Execute("void fetch('/other-request')").WaitAsync(TimeSpan.FromSeconds(3), token);
        var request = page.Execute("void fetch('/break-here?query')");
        await Expect(() => Equals(pause.Content, "Resume") && status.Text == "Paused on XHR/fetch", "Pause on matching fetch");
        pause.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await request.WaitAsync(TimeSpan.FromSeconds(3), token);
        await Expect(() => Equals(pause.Content, "Pause"), "Resume the fetch");
        clear.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Expect(() => !clear.IsEnabled, "Clear fetch breakpoint");
        await page.Execute("void fetch('/break-here')").WaitAsync(TimeSpan.FromSeconds(3), token);
        var caught = Find<CheckBox>("Caught");
        var uncaught = Find<CheckBox>("Uncaught");
        caught.IsChecked = true;
        caught.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
        await Expect(() => caught.IsEnabled && uncaught.IsChecked == true, "Arm exception breaks");
        var exception = page.Execute("try { throw new Error('test'); } catch { }");
        await Expect(() => Equals(pause.Content, "Resume") && status.Text == "Paused on exception", "Pause on caught error");
        pause.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await exception.WaitAsync(TimeSpan.FromSeconds(3), token);
        await Expect(() => Equals(pause.Content, "Pause"), "Resume after error");
        uncaught.IsChecked = false;
        uncaught.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
        await Expect(() => uncaught.IsEnabled && caught.IsChecked == false, "Disarm exception stops");
        pane.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }
}
