using System.Text.Json.Serialization;

namespace Search.Core;

public sealed partial class Preferences
{
    [JsonPropertyName("developerTools.shortcuts")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DeveloperShortcutBindings? InspectorShortcuts { get; set; }

    [JsonPropertyName("developerTools.numberKeysSwitchPanels")]
    public bool InspectorNumberKeysSwitchPanels { get; set; }

    [JsonPropertyName("developerTools.elements.showComments")]
    public bool InspectorShowComments { get; set; } = true;
    [JsonPropertyName("developerTools.elements.showUserAgentShadowDOM")]
    public bool InspectorShowUserAgentShadow { get; set; }
    [JsonPropertyName("developerTools.elements.wrapLines")]
    public bool InspectorWrapDOMLines { get; set; }
    [JsonPropertyName("developerTools.elements.showRulersOnHover")]
    public bool InspectorShowRulersOnHover { get; set; } = true;
    [JsonPropertyName("developerTools.elements.detailedInspectTooltip")]
    public bool InspectorDetailedInspectTooltip { get; set; } = true;

    [JsonPropertyName("DeveloperSourcesInlineValues")]
    public bool InspectorInlineValues { get; set; } = true;

    [JsonPropertyName("DeveloperSourcesCodeFolding")]
    public bool InspectorFoldQuickSource { get; set; }

    [JsonPropertyName("DeveloperSourcesDetectIndentation")]
    public bool InspectorDetectSourceIndentation { get; set; } = true;

    [JsonPropertyName("DeveloperSourcesAutoReveal")]
    public bool InspectorAutoRevealSources { get; set; } = true;
    [JsonPropertyName("DeveloperSourcesSearchContentScripts")]
    public bool InspectorSearchContentScripts { get; set; }
    [JsonPropertyName("DeveloperSourcesScrollPastEnd")]
    public bool InspectorSourceScrollPastEnd { get; set; } = true;
    [JsonPropertyName("DeveloperSourcesTabMovesFocus")]
    public bool InspectorSourceTabMovesFocus { get; set; }

    [JsonPropertyName("DeveloperSourcesDefaultIndentation")]
    public string InspectorSourceIndentation { get; set; } = "    ";

    [JsonPropertyName("developerTools.network.colorCodeResourceTypes")]
    public bool InspectorNetworkTypeColors { get; set; } = true;

    [JsonPropertyName("developerTools.console.networkMessages")]
    public bool InspectorConsoleNetworkMessages { get; set; } = true;
    [JsonPropertyName("developerTools.console.corsErrors")]
    public bool InspectorConsoleCorsErrors { get; set; } = true;
    [JsonPropertyName("developerTools.console.logXMLHttpRequests")]
    public bool InspectorConsoleLogRequests { get; set; }
    [JsonPropertyName("developerTools.console.showTimestamps")]
    public bool InspectorConsoleTimestamps { get; set; }

    [JsonPropertyName("developerTools.console.eagerEvaluation")]
    public bool InspectorConsoleEagerEvaluation { get; set; } = true;
    [JsonPropertyName("developerTools.console.historyAutocomplete")]
    public bool InspectorConsoleHistoryAutocomplete { get; set; } = true;
    [JsonPropertyName("developerTools.console.userActivation")]
    public bool InspectorConsoleUserActivation { get; set; } = true;

    [JsonPropertyName("developerTools.console.groupSimilar")]
    public bool InspectorConsoleGroupSimilar { get; set; } = true;

    [JsonPropertyName("developerTools.console.customFormatters")]
    public bool InspectorCustomFormatters { get; set; }
}

public enum DeveloperShortcutPreset { DevTools, VisualStudioCode }

public enum DeveloperShortcutAction
{
    CommandMenu, OpenFile, GoToSymbol, Settings, ToggleDrawer, PreviousPanel, NextPanel, ToggleDockSide,
    ToggleDeviceToolbar, SearchAllFiles, ZoomIn, ZoomOut, ResetZoom, FocusConsole,
    PauseResume, StepOver, StepInto, StepOut, NextCallFrame, PreviousCallFrame, ToggleBreakpoints,
    GoToLine, NextTab, PreviousTab, ToggleNavigator, ToggleDebuggerSidebar,
    ClearConsole, SearchConsole, RecordNetwork, SearchNetwork,
    RecordPerformance, RecordReload, SaveProfile, LoadProfile, SearchPerformance,
    Step, ExpandSearchResults, CollapseSearchResults, SaveAll
}

public sealed record DeveloperShortcut(DeveloperShortcutAction Action, string Title, string Group, params string[] Defaults)
{
    public string? Panel => Group is "Sources" or "Console" or "Network" or "Performance" ? Group : null;

    public bool Overlaps(DeveloperShortcut other) => Panel == null || other.Panel == null || Panel == other.Panel;

    public static bool Recordable(string gesture)
    {
        if (string.IsNullOrWhiteSpace(gesture) || gesture.Length > 64 || gesture.Any(char.IsControl)) return false;
        var key = gesture;
        foreach (var prefix in new[] { "Ctrl+", "Alt+", "Shift+" })
            if (key.StartsWith(prefix, StringComparison.Ordinal)) key = key[prefix.Length..];
        if (key == "" || key != "+" && key.Contains('+')) return false;
        return gesture.StartsWith("Ctrl+", StringComparison.Ordinal) || gesture.StartsWith("Alt+", StringComparison.Ordinal) ||
            key[0] == 'F' && int.TryParse(key.AsSpan(1), out var number) && number is >= 1 and <= 24;
    }
}

public sealed class DeveloperShortcutBindings : IJsonOnDeserialized
{
    public static IReadOnlyList<DeveloperShortcut> Actions { get; } =
    [
        new(DeveloperShortcutAction.CommandMenu, "Show command menu", "All panels", "Ctrl+Shift+P"),
        new(DeveloperShortcutAction.OpenFile, "Open file", "All panels", "Ctrl+P", "Ctrl+O"),
        new(DeveloperShortcutAction.GoToSymbol, "Go to symbol", "All panels", "Ctrl+Shift+O"),
        new(DeveloperShortcutAction.Settings, "Show Settings", "All panels", "F1", "Shift+/"),
        new(DeveloperShortcutAction.ToggleDrawer, "Toggle drawer", "All panels", "Esc"),
        new(DeveloperShortcutAction.PreviousPanel, "Previous panel", "All panels", "Ctrl+["),
        new(DeveloperShortcutAction.NextPanel, "Next panel", "All panels", "Ctrl+]"),
        new(DeveloperShortcutAction.ToggleDockSide, "Toggle dock side", "All panels", "Ctrl+Alt+Shift+D"),
        new(DeveloperShortcutAction.ToggleDeviceToolbar, "Toggle device toolbar", "All panels", "Ctrl+Alt+Shift+M"),
        new(DeveloperShortcutAction.SearchAllFiles, "Search in all files", "All panels", "Ctrl+Shift+F", "Ctrl+Alt+F"),
        new(DeveloperShortcutAction.ZoomIn, "Zoom in", "All panels", "Ctrl++", "Ctrl+Shift++", "Ctrl+Add"),
        new(DeveloperShortcutAction.ZoomOut, "Zoom out", "All panels", "Ctrl+-", "Ctrl+Subtract"),
        new(DeveloperShortcutAction.ResetZoom, "Reset zoom level", "All panels", "Ctrl+0", "Ctrl+NumPad0"),
        new(DeveloperShortcutAction.FocusConsole, "Focus Console", "All panels", "Ctrl+`"),
        new(DeveloperShortcutAction.PauseResume, "Pause or resume script execution", "Debugger", "F8", "Ctrl+\\"),
        new(DeveloperShortcutAction.StepOver, "Step over next function call", "Debugger", "F10", "Ctrl+'"),
        new(DeveloperShortcutAction.StepInto, "Step into next function call", "Debugger", "F11", "Ctrl+;"),
        new(DeveloperShortcutAction.StepOut, "Step out of current function", "Debugger", "Shift+F11", "Ctrl+Shift+;"),
        new(DeveloperShortcutAction.NextCallFrame, "Select next call frame", "Debugger", "Ctrl+."),
        new(DeveloperShortcutAction.PreviousCallFrame, "Select previous call frame", "Debugger", "Ctrl+,"),
        new(DeveloperShortcutAction.ToggleBreakpoints, "Activate or deactivate breakpoints", "Debugger", "Ctrl+F8"),
        new(DeveloperShortcutAction.GoToLine, "Go to line", "Sources", "Ctrl+G"),
        new(DeveloperShortcutAction.NextTab, "Next tab", "Sources", "Ctrl+PageDown"),
        new(DeveloperShortcutAction.PreviousTab, "Previous tab", "Sources", "Ctrl+PageUp"),
        new(DeveloperShortcutAction.ToggleNavigator, "Toggle navigator", "Sources", "Ctrl+Shift+Y"),
        new(DeveloperShortcutAction.ToggleDebuggerSidebar, "Toggle debugger sidebar", "Sources", "Ctrl+Alt+Shift+H"),
        new(DeveloperShortcutAction.ClearConsole, "Clear console", "Console", "Ctrl+L", "Alt+L"),
        new(DeveloperShortcutAction.SearchConsole, "Search messages", "Console", "Ctrl+F"),
        new(DeveloperShortcutAction.RecordNetwork, "Start or stop recording network log", "Network", "Ctrl+E"),
        new(DeveloperShortcutAction.SearchNetwork, "Search network log", "Network", "Ctrl+F"),
        new(DeveloperShortcutAction.RecordPerformance, "Start or stop recording performance", "Performance", "Ctrl+E"),
        new(DeveloperShortcutAction.RecordReload, "Start profiling and reload page", "Performance", "Ctrl+Shift+E"),
        new(DeveloperShortcutAction.SaveProfile, "Save profile", "Performance", "Ctrl+Alt+S"),
        new(DeveloperShortcutAction.LoadProfile, "Load profile", "Performance", "Ctrl+Alt+O"),
        new(DeveloperShortcutAction.SearchPerformance, "Search the timeline", "Performance", "Ctrl+F"),
        new(DeveloperShortcutAction.Step, "Step", "Debugger", "F9"),
        new(DeveloperShortcutAction.ExpandSearchResults, "Expand all search results", "Search", "Ctrl+Alt+Shift+]"),
        new(DeveloperShortcutAction.CollapseSearchResults, "Collapse all search results", "Search", "Ctrl+Alt+Shift+["),
        new(DeveloperShortcutAction.SaveAll, "Save all", "Sources", "Ctrl+Alt+S")
    ];

    public DeveloperShortcutPreset Preset { get; set; }
    public Dictionary<string, string[]> Overrides { get; set; } = new();
    [JsonIgnore] public bool IsDefault => Preset == DeveloperShortcutPreset.DevTools && Overrides.Count == 0;

    private static DeveloperShortcut Entry(DeveloperShortcutAction action) => Actions[(int)action];

    private string[] PresetKeys(DeveloperShortcutAction action) => (Preset, action) switch
    {
        (DeveloperShortcutPreset.VisualStudioCode, DeveloperShortcutAction.CommandMenu) => ["Ctrl+Shift+P", "F1"],
        (DeveloperShortcutPreset.VisualStudioCode, DeveloperShortcutAction.Settings) => ["Ctrl+,"],
        (DeveloperShortcutPreset.VisualStudioCode, DeveloperShortcutAction.SearchAllFiles) => ["Ctrl+Shift+F"],
        (DeveloperShortcutPreset.VisualStudioCode, DeveloperShortcutAction.PauseResume) => ["F5", "Ctrl+\\"],
        _ => Entry(action).Defaults
    };

    public IReadOnlyList<string> Keys(DeveloperShortcutAction action) =>
        Overrides.TryGetValue(action.ToString(), out var keys) ? keys : PresetKeys(action);

    public bool Overridden(DeveloperShortcutAction action) => Overrides.ContainsKey(action.ToString());

    public void Apply(DeveloperShortcutPreset preset)
    {
        Preset = preset;
        Overrides.Clear();
    }

    public void Reset(DeveloperShortcutAction action) => Overrides.Remove(action.ToString());

    public void Set(DeveloperShortcutAction action, params string[] keys)
    {
        if (keys.SequenceEqual(PresetKeys(action))) Reset(action);
        else if (keys.All(DeveloperShortcut.Recordable)) Overrides[action.ToString()] = keys.Distinct().ToArray();
    }

    public IEnumerable<DeveloperShortcut> Conflicts(DeveloperShortcutAction action) =>
        Actions.Where(item => item.Action != action && item.Overlaps(Entry(action)) && Keys(action).Intersect(Keys(item.Action)).Any());

    // A customised binding wins over the original owner. Panel-specific
    // customisations take precedence over a global one on the same key.
    public DeveloperShortcutAction? Resolve(string gesture, string panel, out bool removed)
    {
        removed = false;
        if (IsDefault)
        {
            foreach (var item in Actions)
                if ((item.Panel == null || item.Panel == panel) && item.Defaults.Contains(gesture)) return item.Action;
            return null;
        }
        DeveloperShortcutAction? custom = null, original = null;
        foreach (var item in Actions)
        {
            if (item.Panel != null && item.Panel != panel) continue;
            var current = Keys(item.Action);
            if (!current.Contains(gesture))
            {
                if (item.Defaults.Contains(gesture)) removed = true;
                continue;
            }
            if (!current.SequenceEqual(item.Defaults) && DeveloperShortcut.Recordable(gesture))
            {
                if (item.Panel != null) return item.Action;
                custom ??= item.Action;
            }
            else original ??= item.Action;
        }
        return custom ?? original;
    }

    public DeveloperShortcutBindings Copy() => new() { Preset = Preset, Overrides = new(Overrides) };

    void IJsonOnDeserialized.OnDeserialized()
    {
        if (!Enum.IsDefined(Preset)) Preset = DeveloperShortcutPreset.DevTools;
        var saved = Overrides;
        Overrides = new();
        if (saved == null) return;
        foreach (var item in Actions)
            if (saved.GetValueOrDefault(item.Action.ToString()) is { } keys) Set(item.Action, keys);
    }
}
