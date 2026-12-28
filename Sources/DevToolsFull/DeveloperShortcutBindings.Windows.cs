using System.Windows.Automation;
using ShortcutAction = Search.Core.DeveloperShortcutAction;

namespace Search.Windows;

internal sealed partial class TabPage
{
    internal DeveloperShortcutBindings? SavedInspectorKeys => app.Prefs.InspectorShortcuts;
    internal bool SavedInspectorNumberKeys => app.Prefs.InspectorNumberKeysSwitchPanels;

    internal void RememberInspectorNumberKeys(bool enabled)
    {
        if (Tab.Private) return;
        app.Prefs.InspectorNumberKeysSwitchPanels = enabled;
        app.Dirty();
    }

    internal void RememberInspectorKeys(DeveloperShortcutBindings value)
    {
        if (Tab.Private) return;
        app.Prefs.InspectorShortcuts = value.IsDefault ? null : value;
        app.Dirty();
    }
}

internal sealed partial class InspectorView
{
    private static readonly DeveloperShortcutBindings defaultBindings = new();
    private DeveloperShortcutBindings? temporaryBindings;
    private const string NumberKeysLabel = "Ctrl + 1–9 shortcut to switch panels";
    private bool? temporaryNumberKeys;
    private bool NumberKeysSwitchPanels => temporaryNumberKeys ?? Target.SavedInspectorNumberKeys;
    private DeveloperShortcutBindings Bindings => temporaryBindings ?? Target.SavedInspectorKeys ?? defaultBindings;
    private readonly DockPanel shortcutSettings = new() { Visibility = Visibility.Collapsed };
    private readonly ComboBox shortcutPreset = new();
    private readonly TextBlock recordingHint = Design.Text("Click a shortcut to record a new one. Esc cancels.", "Muted", 12);
    private readonly Dictionary<ShortcutAction, (Button Edit, Button Reset, TextBlock Warning)> shortcutRows = new();
    private Button restoreShortcuts = null!;
    private ShortcutAction? recordingKey;
    internal bool RecordingShortcut => recordingKey != null;
    internal bool SettingsShown => shortcutSettings.Visibility == Visibility.Visible;

    private string Shortcut(ShortcutAction action) => Bindings.Keys(action).FirstOrDefault() ?? "None";

    private void BuildShortcutSettings()
    {
        AutomationProperties.SetAutomationId(shortcutSettings, "WebInspectorShortcuts");
        KeyboardNavigation.SetTabNavigation(shortcutSettings, KeyboardNavigationMode.Cycle);
        Design.Use(shortcutSettings, Panel.BackgroundProperty, "Ground");
        var heading = new DockPanel { Margin = new Thickness(8, 3, 5, 3) };
        DockPanel.SetDock(heading, Dock.Top);
        var close = Design.Button(Design.Icon("\uE711"), "Close DevTools settings", CloseShortcutSettings);
        DockPanel.SetDock(close, Dock.Right);
        heading.Children.Add(close);
        heading.Children.Add(Design.Text("Settings", "Ink", 15));
        shortcutSettings.Children.Add(heading);
        var list = new StackPanel { Margin = new Thickness(10, 0, 10, 8), MaxWidth = 680 };
        var preferences = BuildInspectorPreferences();
        var content = new ScrollViewer
        {
            Content = list, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        var tabs = new WrapPanel { Margin = new Thickness(8, 0, 0, 6) };
        DockPanel.SetDock(tabs, Dock.Top);
        var preferencesTab = Design.Button("Preferences", "DevTools preferences", () => { });
        var shortcutsTab = Design.Button("Shortcuts", "DevTools shortcuts", () => { });
        preferencesTab.Click += (_, _) => Show(preferences);
        shortcutsTab.Click += (_, _) => Show(list);
        tabs.Children.Add(preferencesTab);
        tabs.Children.Add(shortcutsTab);
        shortcutSettings.Children.Add(tabs);
        shortcutSettings.Children.Add(content);

        void Show(UIElement section)
        {
            recordingKey = null;
            content.Content = section;
            content.ScrollToTop();
            var active = section == list ? shortcutsTab : preferencesTab;
            var inactive = section == list ? preferencesTab : shortcutsTab;
            inactive.Background = Brushes.Transparent;
            AutomationProperties.SetItemStatus(inactive, "");
            Design.Use(active, Control.BackgroundProperty, "Wash");
            AutomationProperties.SetItemStatus(active, "Selected");
            if (section == list) RefreshShortcutSettings();
        }

        list.Children.Add(Design.Text("Match shortcuts from preset"));
        shortcutPreset.ItemsSource = new[] { "DevTools (default)", "Visual Studio Code" };
        shortcutPreset.HorizontalAlignment = HorizontalAlignment.Left;
        shortcutPreset.MinWidth = 178;
        shortcutPreset.Margin = new Thickness(0, 4, 0, 4);
        AutomationProperties.SetName(shortcutPreset, "Match shortcuts from preset");
        AutomationProperties.SetAutomationId(shortcutPreset, "WebInspectorShortcutPreset");
        shortcutPreset.SelectionChanged += (_, _) =>
        {
            if (shortcutPreset.SelectedIndex < 0 || shortcutPreset.SelectedIndex == (int)Bindings.Preset) return;
            ChangeBindings(keys => keys.Apply((DeveloperShortcutPreset)shortcutPreset.SelectedIndex));
        };
        list.Children.Add(shortcutPreset);
        recordingHint.TextWrapping = TextWrapping.Wrap;
        list.Children.Add(recordingHint);
        foreach (var group in DeveloperShortcutBindings.Actions.GroupBy(item => item.Group))
        {
            var title = Design.Text(group.Key, "Ink", 14);
            title.Margin = new Thickness(0, 14, 0, 4);
            title.FontWeight = FontWeights.SemiBold;
            list.Children.Add(title);
            foreach (var item in group)
            {
                var row = new DockPanel { Margin = new Thickness(0, 2, 0, 2) };
                var edit = Design.Button("", "Shortcut for " + item.Title, () => BeginRecording(item.Action), "Wash");
                var reset = Design.Button("Reset", "Reset shortcut for " + item.Title,
                    () => ChangeBindings(keys => keys.Reset(item.Action)));
                edit.MinWidth = 66;
                edit.MaxWidth = 154;
                AutomationProperties.SetAutomationId(edit, "WebInspectorShortcut-" + item.Action);
                AutomationProperties.SetAutomationId(reset, "WebInspectorShortcutReset-" + item.Action);
                DockPanel.SetDock(edit, Dock.Right);
                DockPanel.SetDock(reset, Dock.Right);
                row.Children.Add(edit);
                row.Children.Add(reset);
                var label = Design.Text(item.Title);
                label.TextWrapping = TextWrapping.Wrap;
                row.Children.Add(label);
                list.Children.Add(row);
                var warning = Design.Text("", "Muted", 11);
                warning.TextWrapping = TextWrapping.Wrap;
                AutomationProperties.SetAutomationId(warning, "WebInspectorShortcutWarning-" + item.Action);
                list.Children.Add(warning);
                shortcutRows[item.Action] = (edit, reset, warning);
            }
        }
        var note = Design.Text(Target.Tab.Private
            ? "Changes apply to this private inspector until it closes."
            : "These shortcuts apply while the developer tools have keyboard focus.", "Muted", 12);
        note.TextWrapping = TextWrapping.Wrap;
        note.Margin = new Thickness(0, 10, 0, 5);
        list.Children.Add(note);
        restoreShortcuts = Design.Button("Restore default shortcuts", "Restore default shortcuts",
            () => ChangeBindings(keys => keys.Apply(DeveloperShortcutPreset.DevTools)), "Wash");
        AutomationProperties.SetAutomationId(restoreShortcuts, "WebInspectorRestoreShortcuts");
        restoreShortcuts.HorizontalAlignment = HorizontalAlignment.Left;
        list.Children.Add(restoreShortcuts);
        shortcutSettings.IsVisibleChanged += (_, _) =>
        {
            if (!shortcutSettings.IsVisible) recordingKey = null;
            else Show(list);
        };
        shortcutSettings.IsKeyboardFocusWithinChanged += (_, _) =>
        {
            if (shortcutSettings.IsKeyboardFocusWithin || recordingKey == null) return;
            recordingKey = null;
            RefreshShortcutSettings();
        };
    }

    private StackPanel BuildInspectorPreferences()
    {
        var numberKeys = Design.Tick("Enable " + NumberKeysLabel, NumberKeysSwitchPanels);
        AutomationProperties.SetAutomationId(numberKeys, "WebInspectorNumberKeysSwitchPanels");
        numberKeys.IsVisibleChanged += (_, _) =>
        {
            if (numberKeys.IsVisible) numberKeys.IsChecked = NumberKeysSwitchPanels;
        };
        numberKeys.Click += (_, _) => SetPanelNumberKeys(numberKeys.IsChecked == true);
        var flame = FlameChartPreferences();
        flame.Margin = new Thickness(0, 14, 0, 0);
        return new StackPanel
        {
            Margin = new Thickness(10, 4, 10, 8),
            Children = { Design.Text("Global", "Ink", 15), numberKeys, flame }
        };
    }

    private void SetPanelNumberKeys(bool enabled)
    {
        if (Target.Tab.Private) temporaryNumberKeys = enabled;
        else Target.RememberInspectorNumberKeys(enabled);
    }

    private bool TryNumberedInspectorPanel(Key key, ModifierKeys modifiers)
    {
        if (!NumberKeysSwitchPanels || modifiers != ModifierKeys.Control || key is < Key.D1 or > Key.D9)
            return false;
        var panel = tabs.Children.OfType<Border>().Where(tab => tab.Visibility != Visibility.Collapsed)
            .ElementAtOrDefault(key - Key.D1);
        if (panel?.Tag is InspectorTool tool) SelectTool(tool);
        return true;
    }

    private void OpenShortcutSettings()
    {
        if (shortcutRows.Count == 0) BuildShortcutSettings();
        quickBox.Visibility = Visibility.Collapsed;
        quickList.ItemsSource = null;
        shortcutSettings.Visibility = Visibility.Visible;
        if (!shortcutPreset.Focus())
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, () =>
            {
                if (shortcutSettings.IsVisible && !shortcutSettings.IsKeyboardFocusWithin) shortcutPreset.Focus();
            });
    }

    private void CloseShortcutSettings()
    {
        recordingKey = null;
        shortcutSettings.Visibility = Visibility.Collapsed;
        FocusTool();
    }

    private void RefreshShortcutSettings()
    {
        var current = Bindings;
        shortcutPreset.SelectedIndex = (int)current.Preset;
        restoreShortcuts.IsEnabled = !current.IsDefault;
        recordingHint.Text = "Click a shortcut to record a new one. Esc cancels.";
        foreach (var (action, row) in shortcutRows)
        {
            var modified = current.Overridden(action);
            var active = recordingKey == action;
            var caption = string.Join(", ", current.Keys(action));
            row.Edit.Content = active ? "Press a shortcut…" : caption.Length == 0 ? "None" : caption;
            row.Edit.ToolTip = row.Edit.Content;
            row.Edit.FontWeight = modified || active ? FontWeights.SemiBold : FontWeights.Normal;
            row.Reset.Visibility = modified ? Visibility.Visible : Visibility.Collapsed;
            var conflicts = modified ? string.Join(", ", current.Conflicts(action).Select(item => item.Title)) : "";
            row.Warning.Visibility = conflicts.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            row.Warning.Text = conflicts.Length == 0 ? "" : $"Also the shortcut for {conflicts}.";
        }
    }

    private void ChangeBindings(Action<DeveloperShortcutBindings> change)
    {
        recordingKey = null;
        var edited = Bindings.Copy();
        change(edited);
        if (Target.Tab.Private) temporaryBindings = edited;
        else Target.RememberInspectorKeys(edited);
        RefreshShortcutSettings();
        if (!shortcutSettings.IsKeyboardFocusWithin) shortcutPreset.Focus();
    }

    private void BeginRecording(ShortcutAction action)
    {
        recordingKey = recordingKey == action ? null : action;
        shortcutRows[action].Edit.Focus();
        RefreshShortcutSettings();
    }

    private bool SettingsKey(Key key, ModifierKeys modifiers)
    {
        if (recordingKey is not { } action)
        {
            if (key == Key.Escape && modifiers == ModifierKeys.None && !shortcutPreset.IsDropDownOpen)
            {
                CloseShortcutSettings();
                return true;
            }
            return false;
        }
        if (key == Key.Escape && modifiers == ModifierKeys.None)
        {
            recordingKey = null;
            RefreshShortcutSettings();
            return true;
        }
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift)
            return true;
        var gesture = Gesture(key, modifiers);
        if (!DeveloperShortcut.Recordable(gesture))
        {
            shortcutRows[action].Edit.Content = "Use Ctrl, Alt or F1–F24";
            return true;
        }
        ChangeBindings(keys => keys.Set(action, gesture));
        return true;
    }

    private static string Gesture(Key key, ModifierKeys modifiers)
    {
        if (modifiers.HasFlag(ModifierKeys.Windows) || key is Key.LWin or Key.RWin or Key.System or Key.None ||
            key == Key.F && modifiers == ModifierKeys.Alt) return "";
        var name = key switch
        {
            Key.OemPlus => "+", Key.OemMinus => "-", Key.Oem3 => "`", Key.OemPeriod => ".", Key.OemComma => ",",
            Key.OemOpenBrackets => "[", Key.OemCloseBrackets => "]", Key.OemQuotes => "'", Key.OemSemicolon => ";",
            Key.OemQuestion => "/", Key.OemPipe => "\\", Key.Escape => "Esc", Key.Return => "Enter",
            Key.PageUp => "PageUp", Key.PageDown => "PageDown", Key.Back => "Backspace",
            >= Key.D0 and <= Key.D9 => ((int)key - (int)Key.D0).ToString(),
            _ => key.ToString()
        };
        return (modifiers.HasFlag(ModifierKeys.Control) ? "Ctrl+" : "") +
            (modifiers.HasFlag(ModifierKeys.Alt) ? "Alt+" : "") +
            (modifiers.HasFlag(ModifierKeys.Shift) ? "Shift+" : "") + name;
    }

    private string KeyPanel => drawer.IsKeyboardFocusWithin && ConsoleBelow ? "Console" : tool.ToString();

    internal bool KeepsEditingKey(Key key, ModifierKeys modifiers) => !RecordingShortcut &&
        !DeveloperShortcutBindings.Actions.Any(item => (item.Panel == null || item.Panel == KeyPanel) &&
            Bindings.Overridden(item.Action) && Bindings.Keys(item.Action).Contains(Gesture(key, modifiers)));

    private bool DispatchShortcut(ShortcutAction action)
    {
        switch (action)
        {
            case ShortcutAction.Settings: OpenShortcutSettings(); return true;
            case ShortcutAction.CommandMenu: ShowQuickOpen(">"); return true;
            case ShortcutAction.OpenFile: ShowQuickOpen(""); return true;
            case ShortcutAction.GoToSymbol: ShowQuickOpen("@"); return true;
            case ShortcutAction.SearchAllFiles: ShowDrawer(true); return true;
            case ShortcutAction.FocusConsole: FocusConsole(); return true;
            case ShortcutAction.ZoomIn: ZoomInspector(1); return true;
            case ShortcutAction.ZoomOut: ZoomInspector(-1); return true;
            case ShortcutAction.ResetZoom: ZoomInspector(0); return true;
            case ShortcutAction.ClearConsole: messages.Clear(); return true;
            case ShortcutAction.SearchConsole:
                var field = ConsoleBelow ? drawerFilter : filter;
                field.Focus();
                field.SelectAll();
                return true;
            case ShortcutAction.SearchNetwork: Find(InspectorFind.Field); return true;
            case ShortcutAction.RecordNetwork: ToggleNetworkRecording(); return true;
            case ShortcutAction.RecordPerformance: _ = TogglePerformance(); return true;
            case ShortcutAction.RecordReload: _ = TogglePerformance(true); return true;
            case ShortcutAction.SaveProfile: _ = TransferPerformance(false); return true;
            case ShortcutAction.LoadProfile: _ = TransferPerformance(true); return true;
            case ShortcutAction.SearchPerformance: FindPerformance(InspectorFind.Field); return true;
            case ShortcutAction.ToggleDrawer: ShowDrawer(DrawerOpen ? null : drawerSearch); return true;
            case ShortcutAction.ToggleDockSide: moveDock(Placement == InspectorDock.Bottom ? InspectorDock.Right : InspectorDock.Bottom); return true;
            case ShortcutAction.ToggleDeviceToolbar:
                if (deviceToggle.Visibility != Visibility.Visible) return false;
                toggleDevice();
                return true;
            case ShortcutAction.PreviousPanel:
            case ShortcutAction.NextPanel:
                var panels = tabs.Children.OfType<Border>().Where(tab => tab.Visibility != Visibility.Collapsed)
                    .Select(tab => (InspectorTool)tab.Tag).ToList();
                var delta = action == ShortcutAction.NextPanel ? 1 : -1;
                SelectTool(panels[(panels.IndexOf(tool) + panels.Count + delta) % panels.Count]);
                return true;
            case ShortcutAction.PauseResume: return TrySourceKey(Key.F8, ModifierKeys.None);
            case ShortcutAction.StepOver: return TrySourceKey(Key.F10, ModifierKeys.None);
            case ShortcutAction.Step: return TrySourceKey(Key.F9, ModifierKeys.None);
            case ShortcutAction.ExpandSearchResults: SetSourceResultsExpanded(true); return true;
            case ShortcutAction.CollapseSearchResults: SetSourceResultsExpanded(false); return true;
            case ShortcutAction.SaveAll: _ = SaveCopies(true); return true;
            case ShortcutAction.StepInto: return TrySourceKey(Key.F11, ModifierKeys.None);
            case ShortcutAction.StepOut: return TrySourceKey(Key.F11, ModifierKeys.Shift);
            case ShortcutAction.NextCallFrame: return TrySourceKey(Key.OemPeriod, ModifierKeys.Control);
            case ShortcutAction.PreviousCallFrame: return TrySourceKey(Key.OemComma, ModifierKeys.Control);
            case ShortcutAction.ToggleBreakpoints: _ = ToggleBreakpointsActive(); return true;
            case ShortcutAction.GoToLine: return SourceEditorKey(Key.G, ModifierKeys.Control);
            case ShortcutAction.NextTab: return SourceEditorKey(Key.PageDown, ModifierKeys.Control);
            case ShortcutAction.PreviousTab: return SourceEditorKey(Key.PageUp, ModifierKeys.Control);
            case ShortcutAction.ToggleNavigator: ToggleSourceNavigator(); return true;
            case ShortcutAction.ToggleDebuggerSidebar:
                if (debugger.PauseReason == null) return false;
                debuggerSidebar.Visibility = debuggerSidebar.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
                return true;
            default: return false;
        }
    }
}
