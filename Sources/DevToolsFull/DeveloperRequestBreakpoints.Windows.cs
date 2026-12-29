using System.Windows.Automation;

namespace Search.Windows;

internal sealed partial class InspectorView
{
    private readonly ScrollViewer breakpointsPane = new() { Visibility = Visibility.Collapsed, MaxHeight = 185,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    private readonly ContentControl debuggerDOMRows = new();
    private readonly Dictionary<string, bool> requestBreakpoints = new(StringComparer.Ordinal);
    private readonly HashSet<string> changingRequestBreakpoints = new(StringComparer.Ordinal);
    private readonly StackPanel requestRows = new();
    private readonly TextBox requestPattern = new() { MaxLength = 2048, MinWidth = 80 };
    private readonly TextBlock breakpointError = new() { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
    private string breakOnException = "none";
    private bool changingExceptionPolicy;

    private void BuildBreakpointsPane(Button show)
    {
        show.ToolTip = "XHR/fetch, exception and DOM breakpoints";
        DockPanel.SetDock(breakpointsPane, Dock.Top);
        sourcesPane.Children.Add(breakpointsPane);
        var body = new StackPanel { Margin = new Thickness(6, 2, 6, 4) };
        breakpointsPane.Content = body;
        var policy = new WrapPanel();
        body.Children.Add(policy);
        var caught = new CheckBox { Content = "Caught exceptions", Margin = new Thickness(6, 3, 10, 3) };
        var uncaught = new CheckBox { Content = "Uncaught exceptions", Margin = new Thickness(6, 3, 10, 3) };
        AutomationProperties.SetAutomationId(caught, "WebInspectorCaught");
        AutomationProperties.SetAutomationId(uncaught, "WebInspectorUncaught");
        policy.Children.Add(uncaught);
        policy.Children.Add(caught);
        caught.Click += Change;
        uncaught.Click += Change;
        async void Change(object sender, RoutedEventArgs args)
        {
            if (dead || changingExceptionPolicy) return;
            changingExceptionPolicy = true;
            policy.IsEnabled = false;
            if (sender == caught && caught.IsChecked == true) uncaught.IsChecked = true;
            if (sender == uncaught && uncaught.IsChecked != true) caught.IsChecked = false;
            var state = caught.IsChecked == true ? "all" : uncaught.IsChecked == true ? "uncaught" : "none";
            try
            {
                await SendDebugger("Debugger.setPauseOnExceptions", new { state });
                breakOnException = state;
                breakpointError.Visibility = Visibility.Collapsed;
            }
            catch (Exception error) when (InspectorProtocol.Unavailable(error))
            {
                caught.IsChecked = breakOnException == "all";
                uncaught.IsChecked = breakOnException != "none";
                BreakpointError("Could not change the exception pause setting.");
            }
            finally
            {
                changingExceptionPolicy = false;
                policy.IsEnabled = true;
            }
        }

        body.Children.Add(Design.Text("XHR/fetch breakpoints", "Ink", 12));
        var input = new DockPanel { Margin = new Thickness(0, 3, 0, 3) };
        var add = Design.Button("Add", "Add XHR/fetch breakpoint", Add);
        AutomationProperties.SetAutomationId(add, "WebInspectorAddXHR");
        DockPanel.SetDock(add, Dock.Right);
        input.Children.Add(add);
        SetEntry(requestPattern, "WebInspectorXHRPattern", "URL contains. Leave blank for any XHR or fetch.");
        requestPattern.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            e.Handled = true;
            Add();
        };
        input.Children.Add(requestPattern);
        body.Children.Add(input);
        body.Children.Add(requestRows);
        body.Children.Add(Design.Text("DOM Breakpoints", "Ink", 12));
        body.Children.Add(debuggerDOMRows);
        body.Children.Add(breakpointError);
        void Add()
        {
            var url = requestPattern.Text.Trim();
            if (requestBreakpoints.ContainsKey(url))
            {
                BreakpointError("This URL breakpoint is already listed.");
                return;
            }
            _ = SetRequestBreakpoint(url, true);
        }
    }

    private void BreakpointError(string text)
    {
        breakpointError.Text = text;
        breakpointError.Visibility = Visibility.Visible;
        breakpointError.BringIntoView();
    }

    private void ToggleBreakpointsPane()
    {
        if (breakpointsPane.Visibility == Visibility.Visible)
        {
            breakpointsPane.Visibility = Visibility.Collapsed;
            debuggerDOMRows.Content = null;
            return;
        }
        breakpointsPane.Visibility = Visibility.Visible;
        PaintDOMBreakpoints();
        requestPattern.Focus();
    }

    private static string RequestLabel(string url) => url.Length == 0 ? "Any XHR or fetch" : "URL contains " + url;

    private async Task SetRequestBreakpoint(string url, bool? enabled)
    {
        if (dead || !changingRequestBreakpoints.Add(url)) return;
        try
        {
            var exists = requestBreakpoints.TryGetValue(url, out var active);
            if ((enabled == true) != active)
                await SendDebugger(enabled == true ? "DOMDebugger.setXHRBreakpoint" : "DOMDebugger.removeXHRBreakpoint", new { url });
            if (dead) return;
            if (enabled is bool on) requestBreakpoints[url] = on;
            else requestBreakpoints.Remove(url);
            if (!exists && requestPattern.Text.Trim() == url) requestPattern.Clear();
            breakpointError.Visibility = Visibility.Collapsed;
        }
        catch (Exception error) when (InspectorProtocol.Unavailable(error))
        {
            if (!dead) BreakpointError("Could not change the XHR/fetch breakpoint.");
        }
        finally
        {
            changingRequestBreakpoints.Remove(url);
            if (!dead) RefreshRequestBreakpoints();
        }
    }

    private void RefreshRequestBreakpoints()
    {
        ShowBreakpointCount();
        requestRows.Children.Clear();
        foreach (var (url, enabled) in requestBreakpoints)
        {
            var row = new DockPanel { IsEnabled = !changingRequestBreakpoints.Contains(url) };
            var remove = Design.Button("Remove", "Remove XHR/fetch breakpoint", () => _ = SetRequestBreakpoint(url, null));
            DockPanel.SetDock(remove, Dock.Right);
            row.Children.Add(remove);
            var active = new CheckBox { Content = RequestLabel(url), IsChecked = enabled, VerticalAlignment = VerticalAlignment.Center };
            active.Click += (_, _) => _ = SetRequestBreakpoint(url, active.IsChecked == true);
            row.Children.Add(active);
            requestRows.Children.Add(row);
        }
    }
}
