using System.Windows.Automation;
using Microsoft.Web.WebView2.Core;

namespace Search.Windows;

internal sealed partial class TabPage
{
    // One queue per controller owner keeps teardown ahead of a reopened inspector's settings.
    private readonly SemaphoreSlim inspectorSettingsGate = new(1, 1);

    internal async Task<bool> ApplyInspectorProtocolSetting(InspectorView inspector, CoreWebView2 core,
        string method, object arguments, bool closing = false)
    {
        await inspectorSettingsGate.WaitAsync();
        try
        {
            if (Core != core || !closing && Inspector != inspector) return false;
            await InspectorProtocol.Call(core, method, arguments);
            return true;
        }
        catch (Exception error) when (InspectorProtocol.Unavailable(error)) { return false; }
        finally { inspectorSettingsGate.Release(); }
    }

    internal void RememberInspectorPresentation(Action<Preferences> update)
    {
        if (Tab.Private) return;
        update(app.Prefs);
        app.Dirty();
        app.RefreshWebInspectors();
    }
}

internal sealed partial class InspectorView
{
    private StackPanel BuildInspectorPreferences()
    {
        var appearance = PreferenceGroup("Appearance");
        Picker(appearance, "Theme", "Theme", ["System preference", "Light", "Dark"],
            () => (int)inspectorOwner.Prefs.InspectorTheme, index => inspectorOwner.SetInspectorTheme((Look)index));
        InspectorDock[] sides = [InspectorDock.Left, InspectorDock.Bottom, InspectorDock.Right];
        Picker(appearance, "Panel layout", "Dock",
            ["Undock into separate window", "Dock to left", "Dock to bottom", "Dock to right"],
            () => Floating ? 0 : Array.IndexOf(sides, Placement) + 1,
            index => { if (index == 0) FloatInspector(); else moveDock(sides[index - 1]); });
        var level = Design.Text("", "Ink", 12);
        var zoom = new WrapPanel();
        var reset = Design.Button("Reset", "Reset DevTools zoom", () => { });
        reset.Click += (_, _) => ChangeZoom(0);
        zoom.Children.Add(Design.Button("−", "Zoom DevTools out", () => ChangeZoom(-1)));
        zoom.Children.Add(level);
        zoom.Children.Add(Design.Button("+", "Zoom DevTools in", () => ChangeZoom(1)));
        zoom.Children.Add(reset);
        zoom.IsVisibleChanged += (_, _) => { if (zoom.IsVisible) UpdateZoom(); };
        AutomationProperties.SetAutomationId(level, "WebInspectorPreferenceZoom");
        appearance.Children.Add(PreferenceRow("Zoom", zoom));

        var global = PreferenceGroup("Global");
        var numberKeys = Toggle(global, "NumberKeysSwitchPanels", "Enable " + NumberKeysLabel,
            () => NumberKeysSwitchPanels, SetPanelNumberKeys);
        AutomationProperties.SetAutomationId(numberKeys, "WebInspectorNumberKeysSwitchPanels");
        var dom = PreferenceGroup("Elements");
        Toggle(dom, "ShowUserAgentShadow", "Show user agent shadow DOM", () => showUserAgentShadow, ChangeUserAgentShadow);
        Toggle(dom, "ShowComments", "Show HTML comments", () => showComments, ChangeShowComments);
        Toggle(dom, "WrapDOMLines", "Word wrap", () => wrapDOMLines, ChangeWrapDOMLines);
        Toggle(dom, "ShowRulersOnHover", "Show rulers on hover", () => showRulersOnHover, ChangeRulersOnHover);
        Toggle(dom, "DetailedInspectTooltip", "Show detailed inspect tooltip", () => detailedInspectTooltip,
            ChangeDetailedInspectTooltip);
        var consoleSettings = PreferenceGroup("Console");
        Toggle(consoleSettings, "PreserveConsole", "Preserve log upon navigation", () => preserveConsole,
            value => preserveConsole = value);
        Toggle(consoleSettings, "ConsoleLogRequests", "Log XMLHttpRequests", () => consoleLogRequests,
            value => ChangeConsoleOptions(consoleNetworkMessages, consoleCorsErrors, value, consoleTimestamps, consoleGroupSimilar));
        Toggle(consoleSettings, "ConsoleNetworkMessages", "Show network messages", () => consoleNetworkMessages,
            value => ChangeConsoleOptions(value, consoleCorsErrors, consoleLogRequests, consoleTimestamps, consoleGroupSimilar));
        Toggle(consoleSettings, "ConsoleCorsErrors", "Show CORS errors in console", () => consoleCorsErrors,
            value => ChangeConsoleOptions(consoleNetworkMessages, value, consoleLogRequests, consoleTimestamps, consoleGroupSimilar));
        Toggle(consoleSettings, "ConsoleEagerEvaluation", "Eager evaluation", () => consoleEagerEvaluation,
            value => ChangeConsoleEvaluation(value, consoleHistoryAutocomplete, consoleUserActivation));
        Toggle(consoleSettings, "ConsoleHistoryAutocomplete", "Autocomplete from history", () => consoleHistoryAutocomplete,
            value => ChangeConsoleEvaluation(consoleEagerEvaluation, value, consoleUserActivation));
        Toggle(consoleSettings, "ConsoleUserActivation", "Treat code evaluation as user action", () => consoleUserActivation,
            value => ChangeConsoleEvaluation(consoleEagerEvaluation, consoleHistoryAutocomplete, value));
        Toggle(consoleSettings, "ConsoleGroupSimilar", "Group similar messages in console", () => consoleGroupSimilar,
            value => ChangeConsoleOptions(consoleNetworkMessages, consoleCorsErrors, consoleLogRequests, consoleTimestamps, value));
        Toggle(consoleSettings, "ConsoleTimestamps", "Show timestamps", () => consoleTimestamps,
            value => ChangeConsoleOptions(consoleNetworkMessages, consoleCorsErrors, consoleLogRequests, value, consoleGroupSimilar));
        AsyncToggle(consoleSettings, "CustomFormatters", "Enable custom formatters", () => customFormatters.IsChecked,
            value => ChangeCustomFormatters(value));
        var sources = PreferenceGroup("Sources");
        Toggle(sources, "SearchContentScripts", "Search in anonymous and content scripts",
            () => searchContentScripts, ChangeSearchContentScripts);
        SourceMapToggle("JavaScriptSourceMaps", "Enable JavaScript source maps", javascript: true);
        SourceMapToggle("CSSSourceMaps", "Enable CSS source maps", javascript: false);
        Toggle(sources, "AutoRevealSources", "Automatically reveal files in sidebar",
            () => autoRevealSources, ChangeSourceAutoReveal);
        Toggle(sources, "SourceScrollPastEnd", "Allow scrolling past end of file",
            () => sourceText.ScrollPastEnd, ChangeSourceScrollPastEnd);
        Toggle(sources, "TabMovesFocus", "Tab moves focus", () => !copyEditor.AcceptsTab, SetSourceTabFocus);
        Toggle(sources, "DetectIndentation", "Detect indentation", () => detectSourceIndentation, SetDetectSourceIndentation);
        Toggle(sources, "InlineValues", "Display variable values inline while debugging",
            () => inlineValues, ChangeInlineValues);
        Toggle(sources, "CodeFolding", "Code folding", () => foldPreview.IsChecked == true,
            ChangeQuickSourceFold);
        Picker(sources, "Default indentation", "Indentation", SourceIndentations.Select(item => item.Title).ToArray(),
            () => sourceIndentation, SetSourceIndentation);
        var network = PreferenceGroup("Network");
        Toggle(network, "PreserveNetwork", "Preserve log", () => preserveNetwork, value => preserveNetwork = value);
        Toggle(network, "RecordNetwork", "Record network log", () => recordNetwork, SetNetworkRecording);
        AsyncToggle(network, "DisableCache", "Disable cache (while DevTools is open)", () => networkCacheDisabled,
            ChangeNetworkCache);
        Toggle(network, "TypeColors", "Color-code resource types", () => networkOverview.ColorByType, ChangeNetworkTypeColors);
        var flame = FlameChartPreferences();
        flame.Margin = new Thickness(0, 0, 0, 14);
        return new StackPanel
        {
            Margin = new Thickness(10, 4, 10, 8), MaxWidth = 680,
            Children = { appearance, global, dom, consoleSettings, sources, network, flame }
        };

        void SourceMapToggle(string id, string caption, bool javascript)
        {
            Func<bool> read = javascript ? () => Target.JavaScriptSourceMaps : () => Target.CSSSourceMaps;
            var option = PreferenceToggle(sources, id, caption, read);
            option.Click += (_, _) =>
            {
                Target.RememberInspectorSourceMaps(javascript, option.IsChecked == true);
                option.IsChecked = read();
            };
        }

        void ChangeZoom(int step)
        {
            ZoomInspector(step);
            UpdateZoom();
        }

        void UpdateZoom()
        {
            level.Text = $"{inspectorScale.ScaleX:P0}";
            reset.IsEnabled = inspectorScale.ScaleX != 1;
        }
    }

    private static StackPanel PreferenceGroup(string title) => new()
    {
        Margin = new Thickness(0, 0, 0, 14),
        Children = { Design.Text(title, "Ink", 15) }
    };

    private static DockPanel PreferenceRow(string label, FrameworkElement control)
    {
        var row = new DockPanel { Margin = new Thickness(0, 2, 0, 3) };
        DockPanel.SetDock(control, Dock.Right);
        row.Children.Add(control);
        var title = Design.Text(label);
        title.VerticalAlignment = VerticalAlignment.Center;
        title.Margin = new Thickness(0, 2, 8, 2);
        title.TextWrapping = TextWrapping.Wrap;
        row.Children.Add(title);
        return row;
    }

    private static void Picker(Panel group, string label, string id, string[] options, Func<int> read, Action<int> set)
    {
        var picker = new ComboBox { ItemsSource = options, MinWidth = 112 };
        AutomationProperties.SetName(picker, label);
        AutomationProperties.SetAutomationId(picker, "WebInspectorPreference" + id);
        picker.IsVisibleChanged += (_, _) => { if (picker.IsVisible) picker.SelectedIndex = read(); };
        picker.SelectionChanged += (_, _) =>
        {
            if (picker.IsVisible && picker.SelectedIndex >= 0 && picker.SelectedIndex != read()) set(picker.SelectedIndex);
        };
        group.Children.Add(PreferenceRow(label, picker));
    }

    private static CheckBox PreferenceToggle(Panel group, string id, string caption, Func<bool> read)
    {
        var option = Design.Tick(caption, read());
        option.Margin = new Thickness(0, 3, 0, 0);
        AutomationProperties.SetAutomationId(option, "WebInspectorPreference" + id);
        option.IsVisibleChanged += (_, _) => { if (option.IsVisible) option.IsChecked = read(); };
        group.Children.Add(option);
        return option;
    }

    private static CheckBox Toggle(Panel group, string id, string caption, Func<bool> read, Action<bool> set)
    {
        var option = PreferenceToggle(group, id, caption, read);
        option.Click += (_, _) => set(option.IsChecked == true);
        return option;
    }

    private static void AsyncToggle(Panel group, string id, string caption, Func<bool> read, Func<bool, Task> set)
    {
        var option = PreferenceToggle(group, id, caption, read);
        option.Click += async (_, _) =>
        {
            option.IsEnabled = false;
            try { await set(option.IsChecked == true); }
            finally
            {
                option.IsChecked = read();
                option.IsEnabled = true;
            }
        };
    }

    private void ChangeSourceScrollPastEnd(bool value)
    {
        ApplySourceScrollPastEnd(value);
        Target.RememberInspectorPresentation(prefs => prefs.InspectorSourceScrollPastEnd = value);
    }

    private void ChangeSearchContentScripts(bool value)
    {
        ApplySearchContentScripts(value);
        Target.RememberInspectorPresentation(prefs => prefs.InspectorSearchContentScripts = value);
    }

    private void ApplySourceScrollPastEnd(bool value)
    {
        sourceText.ScrollPastEnd = copyEditor.ScrollPastEnd = value;
    }

    private void RefreshInspectorPresentation(Preferences prefs)
    {
        if (Target.Tab.Private && painted) return;
        ApplySourceMapSettings(prefs);
        ApplySearchContentScripts(prefs.InspectorSearchContentScripts);
        ApplyShowComments(prefs.InspectorShowComments);
        ApplyUserAgentShadow(prefs.InspectorShowUserAgentShadow);
        ApplyWrapDOMLines(prefs.InspectorWrapDOMLines);
        showRulersOnHover = prefs.InspectorShowRulersOnHover;
        detailedInspectTooltip = prefs.InspectorDetailedInspectTooltip;
        ApplyInlineValues(prefs.InspectorInlineValues);
        ApplySourceEditingPreferences(prefs);
        ApplySourceAutoReveal(prefs.InspectorAutoRevealSources);
        ApplySourceScrollPastEnd(prefs.InspectorSourceScrollPastEnd);
        foldPreview.IsChecked = prefs.InspectorFoldQuickSource;
        ApplyNetworkTypeColors(prefs.InspectorNetworkTypeColors);
        ApplyNetworkPreferences(prefs);
        ApplyConsoleOptions(prefs.InspectorConsoleNetworkMessages, prefs.InspectorConsoleCorsErrors,
            prefs.InspectorConsoleLogRequests, prefs.InspectorConsoleTimestamps, prefs.InspectorConsoleGroupSimilar);
        ApplyConsoleEvaluation(prefs.InspectorConsoleEagerEvaluation, prefs.InspectorConsoleHistoryAutocomplete,
            prefs.InspectorConsoleUserActivation);
        if (inspectedCore != null && customFormatters.IsEnabled && customFormatters.IsChecked != prefs.InspectorCustomFormatters)
            _ = ChangeCustomFormatters(prefs.InspectorCustomFormatters, remember: false);
    }
}
