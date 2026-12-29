using System.Windows.Automation;

namespace Search.Windows;

internal sealed partial class InspectorView
{
    private sealed record BlockingPattern(string Url, bool Enabled);
    private bool blockingTouched;

    private FrameworkElement BuildBlockingDrawer()
    {
        BlockingPattern[] patterns = [];
        var active = true;
        var root = new StackPanel { Margin = new Thickness(12, 6, 12, 8) };
        AutomationProperties.SetAutomationId(root, "WebInspectorBlockingControls");
        var enabled = Design.Tick("Enable request blocking", true);
        AutomationProperties.SetAutomationId(enabled, "WebInspectorBlockingEnabled");
        var clear = Design.Button("Clear all", "Remove all blocking patterns", () => { });
        AutomationProperties.SetAutomationId(clear, "WebInspectorBlockingClear");
        DockPanel.SetDock(clear, Dock.Right);
        root.Children.Add(new DockPanel { Children = { clear, enabled } });

        var draft = new TextBox { MaxLength = 4096, IsUndoEnabled = false };
        SetEntry(draft, "WebInspectorBlockingPattern", "URL pattern to block", hasPlaceholder: true);
        var field = new Grid { Children = { draft, Design.Placeholder(draft, "URL pattern, e.g. */images/*.png") } };
        var add = Design.Button("Add", "Add blocking pattern", () => { });
        AutomationProperties.SetAutomationId(add, "WebInspectorBlockingAdd");
        DockPanel.SetDock(add, Dock.Right);
        root.Children.Add(new DockPanel { Margin = new Thickness(0, 4, 0, 4), Children = { add, field } });
        var hint = Design.Text("Use * to match any text. Rules apply only to this tab until DevTools closes.", "Muted", 11.5);
        hint.TextWrapping = TextWrapping.Wrap;
        root.Children.Add(hint);
        var status = Design.Text("", "Muted", 11.5);
        status.TextWrapping = TextWrapping.Wrap;
        status.Margin = new Thickness(0, 4, 0, 2);
        AutomationProperties.SetAutomationId(status, "WebInspectorBlockingStatus");
        root.Children.Add(status);
        var rows = new StackPanel();
        root.Children.Add(rows);

        clear.Click += (_, _) => _ = Apply([], active);
        add.Click += (_, _) => Add();
        enabled.Click += (_, _) => _ = Apply(patterns, enabled.IsChecked == true);
        draft.PreviewKeyDown += (_, args) =>
        {
            if (args.Key != Key.Enter) return;
            args.Handled = true;
            Add();
        };
        Render();
        return root;

        void Add()
        {
            var value = draft.Text.Trim();
            if (value.Length == 0 || value.Any(char.IsControl))
            {
                status.Text = "Enter a URL pattern on one line.";
                return;
            }
            if (patterns.Any(pattern => pattern.Url == value))
            {
                status.Text = "This pattern already exists.";
                return;
            }
            _ = Apply([.. patterns, new(value, true)], active, adding: true);
        }

        async Task Apply(BlockingPattern[] next, bool enable, bool adding = false)
        {
            if (dead || !root.IsEnabled) return;
            root.IsEnabled = false;
            status.Text = "Applying patterns…";
            var urls = next.Where(rule => enable && rule.Enabled).Select(rule => rule.Url).ToArray();
            // Record the pending write before yielding so an immediate close
            // queues a reset even if WebView2 has not acknowledged the change.
            blockingTouched = true;
            var applied = inspectedCore is { } core && Target.CanUseInspector &&
                await Target.ApplyInspectorProtocolSetting(this, core, "Network.setBlockedURLs", new { urls });
            if (dead) return;
            if (applied)
            {
                patterns = next;
                active = enable;
                if (adding) draft.Clear();
            }
            root.IsEnabled = true;
            Render();
            if (!applied) status.Text = "WebView2 couldn’t apply these patterns. The previous rules are still shown.";
            if (adding && root.IsVisible) draft.Focus();
        }

        void Render()
        {
            enabled.IsChecked = active;
            clear.IsEnabled = patterns.Length > 0;
            status.Text = patterns.Length == 0 ? "No blocking patterns." : !active ? "Blocking is paused." :
                $"{patterns.Count(pattern => pattern.Enabled)} of {patterns.Length} patterns enabled.";
            rows.Children.Clear();
            foreach (var pattern in patterns)
            {
                var remove = Design.Button("Remove", "Remove " + pattern.Url,
                    () => _ = Apply(patterns.Where(item => item != pattern).ToArray(), active));
                AutomationProperties.SetAutomationId(remove, "WebInspectorBlockingRemove");
                DockPanel.SetDock(remove, Dock.Right);
                var toggle = Design.Tick("", pattern.Enabled);
                AutomationProperties.SetAutomationId(toggle, "WebInspectorBlockingRule");
                AutomationProperties.SetName(toggle, "Block " + pattern.Url);
                toggle.Click += (_, _) => _ = Apply(patterns.Select(item => item == pattern
                    ? item with { Enabled = toggle.IsChecked == true } : item).ToArray(), active);
                var url = Design.Text(pattern.Url, active && pattern.Enabled ? "Ink" : "Muted", 12);
                url.TextTrimming = TextTrimming.CharacterEllipsis;
                url.VerticalAlignment = VerticalAlignment.Center;
                url.ToolTip = pattern.Url;
                rows.Children.Add(new DockPanel { Children = { remove, toggle, url } });
            }
        }
    }

    private void CloseBlocking()
    {
        if (blockingTouched && inspectedCore is { } core)
            _ = Target.ApplyInspectorProtocolSetting(this, core, "Network.setBlockedURLs",
                new { urls = Array.Empty<string>() }, closing: true);
    }
}
