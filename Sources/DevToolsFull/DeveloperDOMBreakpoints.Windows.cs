using System.Windows.Automation;

namespace Search.Windows;

internal sealed partial class InspectorView
{
    private readonly record struct DOMStop(int BackendId, string Kind)
    {
        internal string Caption => Kind switch
        {
            "subtree-modified" => "Subtree modifications",
            "attribute-modified" => "Attribute modifications",
            "node-removed" => "Node removal",
            _ => throw new ArgumentOutOfRangeException(nameof(Kind))
        };
    }

    private readonly Dictionary<DOMStop, (string Label, bool Enabled)> domBreakpoints = [];
    private readonly HashSet<DOMStop> changingDOMStops = [];
    private readonly ScrollViewer domBreakpointsView = new() { Visibility = Visibility.Collapsed,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };

    private void InstallDOMBreakMenu()
    {
        var menu = elements.ContextMenu = new ContextMenu();
        var group = new MenuItem { Header = "Break on" };
        menu.Items.Add(group);
        var list = new MenuItem { Header = "DOM Breakpoints" };
        list.Click += (_, _) => elementMode.SelectedItem = "DOM Breakpoints";
        menu.Items.Add(list);
        elements.PreviewMouseRightButtonDown += (_, e) =>
        {
            for (var hit = e.OriginalSource as Visual; hit != null && hit != elements; hit = VisualTreeHelper.GetParent(hit) as Visual)
            {
                if (hit is not TreeViewItem row) continue;
                row.IsSelected = true;
                break;
            }
        };
        menu.Opened += (_, _) =>
        {
            group.Items.Clear();
            if (elements.SelectedItem is not TreeViewItem { Tag: InspectorNode node } || !node.Title.StartsWith('<'))
            {
                group.IsEnabled = false;
                return;
            }
            group.IsEnabled = true;
            var document = Target.InspectorDocument;
            foreach (var kind in new[] { "subtree-modified", "attribute-modified", "node-removed" })
            {
                var point = new DOMStop(node.BackendId, kind);
                var exists = domBreakpoints.ContainsKey(point);
                var entry = new MenuItem { Header = point.Caption, IsChecked = exists, IsEnabled = !changingDOMStops.Contains(point) };
                AutomationProperties.SetAutomationId(entry, "WebInspectorBreak-" + kind);
                entry.Click += (_, _) => _ = SetDOMBreakpoint(point, exists ? null : true, document, node.Title);
                group.Items.Add(entry);
            }
        };
    }

    // The frontend node ID can change after DOM.getDocument. Keep the backend
    // identity within a document and resolve it again for every protocol change.
    private async Task SetDOMBreakpoint(DOMStop point, bool? enabled, long document, string? label = null)
    {
        if (!CurrentDocument(document) || !Target.CanUseInspector || inspectedCore is not { } core ||
            !changingDOMStops.Add(point)) return;
        try
        {
            var exists = domBreakpoints.TryGetValue(point, out var item);
            if ((enabled == true) != (exists && item.Enabled))
            {
                var result = await InspectorProtocol.Call(core, "DOM.pushNodesByBackendIdsToFrontend",
                    new { backendNodeIds = new[] { point.BackendId } });
                if (!CurrentDocument(document) || !Target.CanUseInspector) return;
                var ids = result.GetProperty("nodeIds");
                if (ids.GetArrayLength() == 0 || !ids[0].TryGetInt32(out var nodeId) || nodeId <= 0)
                {
                    domBreakpoints.Remove(point);
                    return;
                }
                await SendDebugger(enabled == true ? "DOMDebugger.setDOMBreakpoint" : "DOMDebugger.removeDOMBreakpoint",
                    new { nodeId, type = point.Kind });
            }
            if (!CurrentDocument(document)) return;
            if (enabled is bool on) domBreakpoints[point] = (label ?? item.Label, on);
            else domBreakpoints.Remove(point);
        }
        catch (Exception error) when (InspectorProtocol.Unavailable(error))
        {
            if (CurrentDocument(document)) details.Text = "This DOM breakpoint could not be changed.";
        }
        finally
        {
            if (CurrentDocument(document))
            {
                changingDOMStops.Remove(point);
                ShowBreakpointCount();
                PaintDOMBreakpoints();
            }
        }
    }

    private void PaintDOMBreakpoints()
    {
        if (breakpointsPane.Visibility == Visibility.Visible)
            debuggerDOMRows.Content = DOMRows();
        if (domBreakpointsView.Visibility != Visibility.Visible) return;
        domBreakpointsView.Content = DOMRows();
    }

    private StackPanel DOMRows()
    {
        var document = Target.InspectorDocument;
        var rows = new StackPanel { Margin = new Thickness(5) };
        if (domBreakpoints.Count == 0)
            rows.Children.Add(new TextBlock { Text = "Right-click an element and choose Break on to pause when it changes.",
                TextWrapping = TextWrapping.Wrap, Margin = new Thickness(4) });
        foreach (var (point, item) in domBreakpoints)
        {
            var row = new DockPanel { IsEnabled = !changingDOMStops.Contains(point) };
            var toggle = new CheckBox { Content = point.Caption, IsChecked = item.Enabled, VerticalAlignment = VerticalAlignment.Center };
            AutomationProperties.SetAutomationId(toggle, "WebInspectorDOMStop-" + point.Kind);
            toggle.Click += (_, _) => _ = SetDOMBreakpoint(point, toggle.IsChecked == true, document);
            row.Children.Add(toggle);
            var remove = Design.Button("Remove", "Remove DOM breakpoint", () => _ = SetDOMBreakpoint(point, null, document));
            DockPanel.SetDock(remove, Dock.Right);
            row.Children.Add(remove);
            row.Children.Add(Design.Button(new TextBlock { Text = item.Label, TextTrimming = TextTrimming.CharacterEllipsis },
                "Reveal element", () =>
                {
                    if (!CurrentDocument(document)) return;
                    ShowTool(InspectorTool.Elements);
                    _ = Reveal(point.BackendId);
                }));
            rows.Children.Add(row);
        }
        return rows;
    }

    private void ResetDOMBreakpoints()
    {
        domBreakpoints.Clear();
        changingDOMStops.Clear();
        PaintDOMBreakpoints();
        ShowBreakpointCount();
    }
}
