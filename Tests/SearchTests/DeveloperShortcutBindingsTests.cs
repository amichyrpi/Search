using System.Text.Json;
using Search.Core;
using Xunit;
using Action = Search.Core.DeveloperShortcutAction;

namespace Search.Tests;

public sealed class DeveloperShortcutBindingsTests
{
    [Theory]
    [InlineData("F1", true)]
    [InlineData("F24", true)]
    [InlineData("Shift+F11", true)]
    [InlineData("Ctrl++", true)]
    [InlineData("Alt+Left", true)]
    [InlineData("Ctrl+Alt+Shift+B", true)]
    [InlineData("F0", false)]
    [InlineData("F25", false)]
    [InlineData("", false)]
    [InlineData("Esc", false)]
    [InlineData("G", false)]
    [InlineData("Shift+G", false)]
    [InlineData("Ctrl+", false)]
    [InlineData("Ctrl+Ctrl+X", false)]
    [InlineData("Ctrl+\n", false)]
    public void KeyCaptureProtectsTyping(string key, bool canRecord) =>
        Assert.Equal(canRecord, DeveloperShortcut.Recordable(key));

    [Fact]
    public void EveryDefaultShortcutResolvesInItsOwnPanel()
    {
        var bindings = new DeveloperShortcutBindings();
        Assert.Equal(39, DeveloperShortcutBindings.Actions.Count);
        Assert.Equal(Enum.GetValues<Action>().Length, DeveloperShortcutBindings.Actions.Count);
        foreach (var item in DeveloperShortcutBindings.Actions)
        {
            Assert.Equal(item.Defaults, bindings.Keys(item.Action));
            foreach (var key in item.Defaults)
            {
                Assert.Equal(item.Action, bindings.Resolve(key, item.Panel ?? "Elements", out var removed));
                Assert.False(removed);
            }
        }
        Assert.Null(bindings.Resolve("Ctrl+F", "Elements", out var reserved));
        Assert.False(reserved);
    }

    [Fact]
    public void PerformanceAndSourcesKeepTheSameKeysInSeparatePanels()
    {
        var bindings = new DeveloperShortcutBindings();
        Assert.Equal(Action.SaveAll, bindings.Resolve("Ctrl+Alt+S", "Sources", out _));
        Assert.Equal(Action.SaveProfile, bindings.Resolve("Ctrl+Alt+S", "Performance", out _));
        Assert.Equal(Action.RecordPerformance, bindings.Resolve("Ctrl+E", "Performance", out _));
        Assert.Equal(Action.RecordNetwork, bindings.Resolve("Ctrl+E", "Network", out _));
        Assert.Equal(Action.Step, bindings.Resolve("F9", "Performance", out _));
        Assert.Equal(Action.CollapseSearchResults, bindings.Resolve("Ctrl+Alt+Shift+[", "Network", out _));
        bindings.Set(Action.RecordPerformance, "F9");
        Assert.Equal(Action.Step, Assert.Single(bindings.Conflicts(Action.RecordPerformance)).Action);
        Assert.Equal(Action.RecordPerformance, bindings.Resolve("F9", "Performance", out _));
        Assert.Equal(Action.Step, bindings.Resolve("F9", "Network", out _));
        Assert.Equal(Action.RecordNetwork, bindings.Resolve("Ctrl+E", "Network", out _));
    }

    [Fact]
    public void PresetReplacesOverridesAndRestoresItsOwnDefaults()
    {
        var bindings = new DeveloperShortcutBindings();
        bindings.Set(Action.CommandMenu, "F2");
        Assert.Equal(Action.CommandMenu, bindings.Resolve("F2", "Elements", out _));
        Assert.Null(bindings.Resolve("Ctrl+Shift+P", "Sources", out var suppressed));
        Assert.True(suppressed);
        bindings.Apply(DeveloperShortcutPreset.VisualStudioCode);
        Assert.Empty(bindings.Overrides);
        Assert.Equal(Action.CommandMenu, bindings.Resolve("F1", "Network", out _));
        Assert.Equal(Action.PauseResume, bindings.Resolve("F5", "Sources", out _));
        Assert.Equal(Action.Settings, bindings.Resolve("Ctrl+,", "Console", out _));
        Assert.Null(bindings.Resolve("F8", "Elements", out suppressed));
        Assert.True(suppressed);
        bindings.Set(Action.PauseResume, "Alt+P");
        bindings.Reset(Action.PauseResume);
        Assert.Equal(Action.PauseResume, bindings.Resolve("F5", "Sources", out _));
        bindings.Apply(DeveloperShortcutPreset.DevTools);
        Assert.True(bindings.IsDefault);
        Assert.Equal(Action.Settings, bindings.Resolve("F1", "Elements", out _));
    }

    [Fact]
    public void PanelSpecificOverridesWinAndOnlyOverlappingBindingsConflict()
    {
        var bindings = new DeveloperShortcutBindings();
        bindings.Set(Action.CommandMenu, "F3");
        bindings.Set(Action.SearchConsole, "F3");
        bindings.Set(Action.SearchNetwork, "F3");
        Assert.Equal(Action.SearchConsole, bindings.Resolve("F3", "Console", out _));
        Assert.Equal(Action.SearchNetwork, bindings.Resolve("F3", "Network", out _));
        Assert.Equal(Action.CommandMenu, bindings.Resolve("F3", "Sources", out _));
        Assert.Equal(Action.CommandMenu, Assert.Single(bindings.Conflicts(Action.SearchNetwork)).Action);
        Assert.Equal(2, bindings.Conflicts(Action.CommandMenu).Count());
        bindings.Reset(Action.CommandMenu);
        Assert.Empty(bindings.Conflicts(Action.SearchNetwork));
        bindings.Set(Action.SearchNetwork, "Ctrl+F");
        Assert.False(bindings.Overridden(Action.SearchNetwork));
        Assert.Null(bindings.Resolve("Ctrl+F", "Console", out var suppressed));
        Assert.True(suppressed);
    }

    [Fact]
    public void PreferencesRoundTripIndependentlyAndIgnoreUntrustedTypingKeys()
    {
        var keys = new DeveloperShortcutBindings();
        keys.Apply(DeveloperShortcutPreset.VisualStudioCode);
        keys.Set(Action.StepOver, "F4", "Alt+O");
        keys.Set(Action.ClearConsole, "Alt+K");
        var preferences = new Preferences { InspectorShortcuts = keys };
        var restored = JsonSerializer.Deserialize<Preferences>(JsonSerializer.Serialize(preferences))!.InspectorShortcuts!;
        Assert.Equal(DeveloperShortcutPreset.VisualStudioCode, restored.Preset);
        Assert.Equal(new[] { "F4", "Alt+O" }, restored.Keys(Action.StepOver));
        restored.Copy().Reset(Action.StepOver);
        Assert.Equal(Action.StepOver, restored.Resolve("F4", "Network", out _));
        var invalid = JsonSerializer.Deserialize<DeveloperShortcutBindings>("""
            {"Preset":32,"Overrides":{"CommandMenu":["A"],"Unknown":["F9"],"OpenFile":null}}
            """)!;
        Assert.True(invalid.IsDefault);
        Assert.DoesNotContain("developerTools.shortcuts", JsonSerializer.Serialize(new Preferences()));
    }
    [Fact]
    public void InspectorPresentationDefaultsAndSavedChoicesRoundTrip()
    {
        var preferences = JsonSerializer.Deserialize<Preferences>("{}")!;
        Assert.True(preferences.InspectorShowComments);
        Assert.False(preferences.InspectorShowUserAgentShadow);
        Assert.False(preferences.InspectorWrapDOMLines);
        Assert.True(preferences.InspectorShowRulersOnHover);
        Assert.True(preferences.InspectorDetailedInspectTooltip);
        Assert.True(preferences.InspectorInlineValues);
        Assert.True(preferences.InspectorDetectSourceIndentation);
        Assert.True(preferences.InspectorAutoRevealSources);
        Assert.True(preferences.InspectorSourceScrollPastEnd);
        Assert.True(preferences.InspectorNetworkTypeColors);
        Assert.True(preferences.InspectorConsoleNetworkMessages);
        Assert.True(preferences.InspectorConsoleCorsErrors);
        Assert.True(preferences.InspectorConsoleHistoryAutocomplete);
        Assert.True(preferences.InspectorConsoleEagerEvaluation);
        Assert.True(preferences.InspectorConsoleUserActivation);
        Assert.True(preferences.InspectorConsoleGroupSimilar);
        Assert.False(preferences.InspectorConsoleLogRequests);
        Assert.False(preferences.InspectorConsoleTimestamps);
        Assert.False(preferences.InspectorSearchContentScripts);
        Assert.False(preferences.InspectorFoldQuickSource);
        Assert.False(preferences.InspectorCustomFormatters);
        Assert.False(preferences.InspectorSourceTabMovesFocus);
        Assert.Equal("    ", preferences.InspectorSourceIndentation);

        preferences.InspectorShowComments = preferences.InspectorInlineValues = false;
        preferences.InspectorShowUserAgentShadow = preferences.InspectorWrapDOMLines = true;
        preferences.InspectorShowRulersOnHover = preferences.InspectorDetailedInspectTooltip = false;
        preferences.InspectorDetectSourceIndentation = preferences.InspectorNetworkTypeColors = false;
        preferences.InspectorAutoRevealSources = preferences.InspectorSourceScrollPastEnd = false;
        preferences.InspectorFoldQuickSource = preferences.InspectorCustomFormatters = preferences.InspectorSourceTabMovesFocus = true;
        preferences.InspectorConsoleNetworkMessages = preferences.InspectorConsoleCorsErrors = false;
        preferences.InspectorConsoleHistoryAutocomplete = preferences.InspectorConsoleEagerEvaluation = false;
        preferences.InspectorConsoleUserActivation = preferences.InspectorConsoleGroupSimilar = false;
        preferences.InspectorConsoleLogRequests = preferences.InspectorConsoleTimestamps = true;
        preferences.InspectorSearchContentScripts = true;
        preferences.InspectorSourceIndentation = "\t";
        var restored = JsonSerializer.Deserialize<Preferences>(JsonSerializer.Serialize(preferences))!;
        Assert.False(restored.InspectorShowComments);
        Assert.True(restored.InspectorShowUserAgentShadow);
        Assert.True(restored.InspectorWrapDOMLines);
        Assert.False(restored.InspectorShowRulersOnHover);
        Assert.False(restored.InspectorDetailedInspectTooltip);
        Assert.False(restored.InspectorInlineValues);
        Assert.False(restored.InspectorDetectSourceIndentation);
        Assert.False(restored.InspectorAutoRevealSources);
        Assert.False(restored.InspectorSourceScrollPastEnd);
        Assert.False(restored.InspectorNetworkTypeColors);
        Assert.False(restored.InspectorConsoleNetworkMessages);
        Assert.False(restored.InspectorConsoleCorsErrors);
        Assert.False(restored.InspectorConsoleHistoryAutocomplete);
        Assert.False(restored.InspectorConsoleEagerEvaluation);
        Assert.False(restored.InspectorConsoleUserActivation);
        Assert.False(restored.InspectorConsoleGroupSimilar);
        Assert.True(restored.InspectorConsoleLogRequests);
        Assert.True(restored.InspectorConsoleTimestamps);
        Assert.True(restored.InspectorSearchContentScripts);
        Assert.True(restored.InspectorFoldQuickSource);
        Assert.True(restored.InspectorCustomFormatters);
        Assert.True(restored.InspectorSourceTabMovesFocus);
        Assert.Equal("\t", restored.InspectorSourceIndentation);
    }

}
