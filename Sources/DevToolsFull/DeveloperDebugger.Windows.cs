using System.Text.Json;
using System.Windows.Automation;
using Microsoft.Web.WebView2.Core;

namespace Search.Windows;

internal sealed partial class InspectorView
{
    private readonly DeveloperDebugger debugger = new();
    private readonly DockPanel debuggerSidebar = new() { Visibility = Visibility.Collapsed };
    private readonly ComboBox debuggerFrames = new();
    private readonly ComboBox debuggerScopes = new();
    private readonly ListBox debuggerProperties = new();
    private readonly TextBlock debuggerStatus = new() { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(5, 0, 0, 0) };
    private readonly StackPanel debuggerSteps = new() { Orientation = Orientation.Horizontal, Visibility = Visibility.Collapsed };
    private SourceLineNumbers lineNumbers = null!;
    private Button debuggerPause = null!;
    private Button debuggerClear = null!;
    private Task<JsonElement>? debuggerActivation;
    private bool activeBreakpoints = true;
    private bool changingBreakpoints;
    private readonly DockPanel conditionEditor = new() { Visibility = Visibility.Collapsed };
    private readonly TextBox conditionInput = new();
    private readonly TextBlock conditionLabel = new() { VerticalAlignment = VerticalAlignment.Center };
    private DeveloperDebugger.Location? editingCondition;
    private readonly DockPanel watchPane = new() { Visibility = Visibility.Collapsed, Margin = new Thickness(4, 0, 0, 0) };
    private readonly ListBox watchList = new();
    private readonly List<string> watches = [];
    private readonly TextBox watchInput = new();
    private Button watchSave = null!;
    private readonly ColumnDefinition watchColumn = new() { Width = new GridLength(0) };
    private int watchRevision;
    private int editingWatch = -1;

    internal bool TrySourceKey(Key key, ModifierKeys modifiers)
    {
        if (tool == InspectorTool.Sources)
        {
            if (SourceEditorKey(key, modifiers)) return true;
        }
        else if (key is not (Key.F8 or Key.F9 or Key.F10 or Key.F11 or Key.OemPeriod or Key.OemComma)) return false;
        var paused = debugger.PauseReason is not null;
        switch (key, modifiers)
        {
            case (Key.F, ModifierKeys.Control | ModifierKeys.Shift):
                sourceSearchAll.IsChecked = true;
                FindSource(InspectorFind.Field);
                break;
            case (Key.B, ModifierKeys.Control) when sourceText.IsKeyboardFocusWithin && selectedSource is { Script: true }:
                ToggleSourceBreakpoint(sourceText.GetLineIndexFromCharacterIndex(sourceText.CaretIndex) + 1);
                break;
            case (Key.B, ModifierKeys.Control | ModifierKeys.Alt) when sourceText.IsKeyboardFocusWithin && selectedSource is { Script: true }:
                EditSourceBreakpoint(sourceText.GetLineIndexFromCharacterIndex(sourceText.CaretIndex) + 1);
                break;
            case (Key.F8, ModifierKeys.None):
                RunDebugger(paused ? "Debugger.resume" : "Debugger.pause");
                break;
            case (Key.F9, ModifierKeys.None) when paused: StepNext(); break;
            case (Key.F10, ModifierKeys.None) when paused: RunDebugger("Debugger.stepOver"); break;
            case (Key.F11, ModifierKeys.None) when paused: RunDebugger("Debugger.stepInto"); break;
            case (Key.F11, ModifierKeys.Shift) when paused: RunDebugger("Debugger.stepOut"); break;
            case (Key.OemPeriod or Key.OemComma, ModifierKeys.Control) when paused:
                var next = debuggerFrames.SelectedIndex + (key == Key.OemPeriod ? 1 : -1);
                if (next >= 0 && next < debuggerFrames.Items.Count) debuggerFrames.SelectedIndex = next;
                break;
            default: return false;
        }
        return true;
    }

    private void BuildDebugger(Grid navigator)
    {
        var bar = new WrapPanel();
        DockPanel.SetDock(bar, Dock.Top);
        sourcesPane.Children.Add(bar);
        Button Command(string id, string label, Action action, Panel? panel = null)
        {
            var button = Design.Button(label, label, action);
            AutomationProperties.SetAutomationId(button, "WebInspectorDebugger" + id);
            (panel ?? bar).Children.Add(button);
            return button;
        }

        debuggerPause = Command("Pause", "Pause", () => RunDebugger(debugger.PauseReason is null ? "Debugger.pause" : "Debugger.resume"));
        bar.Children.Add(debuggerSteps);
        Command("StepOver", "Step over", () => RunDebugger("Debugger.stepOver"), debuggerSteps);
        Command("StepInto", "Step into", () => RunDebugger("Debugger.stepInto"), debuggerSteps);
        Command("StepOut", "Step out", () => RunDebugger("Debugger.stepOut"), debuggerSteps);
        var toggle = Command("Toggle", "Toggle breakpoint", () => ToggleSourceBreakpoint(sourceText.GetLineIndexFromCharacterIndex(sourceText.CaretIndex) + 1));
        var condition = Command("Condition", "Condition…", () => EditSourceBreakpoint(sourceText.GetLineIndexFromCharacterIndex(sourceText.CaretIndex) + 1));
        toggle.IsEnabled = condition.IsEnabled = lineNumbers.IsHitTestVisible = false;
        sourceText.TextChanged += (_, _) =>
            toggle.IsEnabled = condition.IsEnabled = lineNumbers.IsHitTestVisible = selectedSource is { Script: true } && sourceText.Text.Length != 0;
        debuggerClear = Command("Clear", "Clear breakpoints", ClearSourceBreakpoints);
        debuggerClear.IsEnabled = false;
        Command("Watch", "Watch", ToggleWatchPane);
        AutomationProperties.SetAutomationId(debuggerStatus, "WebInspectorDebuggerStatus");
        Design.Use(debuggerStatus, TextBlock.ForegroundProperty, "Ink");
        bar.Children.Add(debuggerStatus);
        DockPanel.SetDock(conditionEditor, Dock.Top);
        sourcesPane.Children.Add(conditionEditor);
        Design.Use(conditionLabel, TextBlock.ForegroundProperty, "Ink");
        conditionEditor.Children.Add(conditionLabel);
        DockPanel.SetDock(Command("CancelCondition", "Cancel", CloseConditionEditor, conditionEditor), Dock.Right);
        DockPanel.SetDock(Command("ApplyCondition", "Set", ApplyCondition, conditionEditor), Dock.Right);
        SetEntry(conditionInput, "WebInspectorDebuggerConditionInput", "Pause when this expression is true. Leave blank for every hit.");
        conditionInput.PreviewKeyDown += (_, args) =>
        {
            if (args.Key is not (Key.Enter or Key.Escape)) return;
            args.Handled = true;
            if (args.Key == Key.Enter) ApplyCondition();
            else CloseConditionEditor();
        };
        conditionEditor.Children.Add(conditionInput);

        void Selector(ComboBox selector, string id, string title)
        {
            var label = new TextBlock { Text = title, Margin = new Thickness(3, 2, 0, 2) };
            Design.Use(label, TextBlock.ForegroundProperty, "Ink");
            AutomationProperties.SetAutomationId(selector, "WebInspectorDebugger" + id);
            AutomationProperties.SetName(selector, title);
            DockPanel.SetDock(label, Dock.Top);
            DockPanel.SetDock(selector, Dock.Top);
            debuggerSidebar.Children.Add(label);
            debuggerSidebar.Children.Add(selector);
        }
        Selector(debuggerFrames, "Frames", "Call stack");
        Selector(debuggerScopes, "Scopes", "Scope");
        StyleList(debuggerProperties, "WebInspectorDebuggerProperties", "Scope variables");
        debuggerSidebar.Children.Add(debuggerProperties);
        Design.Use(debuggerSidebar, Panel.BackgroundProperty, "Ground");
        navigator.Children.Add(debuggerSidebar);
        debuggerFrames.SelectionChanged += (_, _) =>
        {
            var frame = debuggerFrames.SelectedItem as DeveloperDebugger.Frame;
            debuggerScopes.ItemsSource = frame?.Scopes;
            if (debuggerScopes.Items.Count > 0) debuggerScopes.SelectedIndex = 0;
            UpdateSourceMarkers();
            RevealDebuggerFrame();
            _ = RefreshWatches();
        };
        debuggerScopes.SelectionChanged += (_, _) => _ = ReadDebuggerScope();
    }

    private void StartDebugger()
    {
        Subscribe("Page.loadEventFired", message => _ = RefreshWatches());
        Subscribe("Debugger.scriptParsed", debugger.ScriptParsed);
        Subscribe("Debugger.paused", message =>
        {
            if (debuggerActivation is null) return;
            debugger.Paused(message);
            HideCopies();
            if (editingSnippet != null) CloseSnippet();
            ShowTool(InspectorTool.Sources);
            ShowDebuggerState();
        });
        Subscribe("Debugger.resumed", _ =>
        {
            debugger.Resumed();
            ShowDebuggerState();
        });
    }

    private void ShowDebuggerState()
    {
        var paused = debugger.PauseReason is not null;
        var action = paused ? "Resume" : "Pause";
        debuggerPause.Content = action;
        debuggerPause.ToolTip = action + " (F8)";
        AutomationProperties.SetName(debuggerPause, action);
        debuggerSidebar.Visibility = debuggerSteps.Visibility = paused ? Visibility.Visible : Visibility.Collapsed;
        debuggerFrames.ItemsSource = debugger.Frames;
        if (debugger.Frames.Count > 0) debuggerFrames.SelectedIndex = 0;
        UpdateSourceMarkers();
        ShowBreakpointCount();
    }

    private void ShowBreakpointCount()
    {
        var count = debugger.Breakpoints.Count;
        debuggerClear.IsEnabled = count > 0;
        debuggerStatus.Text = debugger.PauseReason ?? (!activeBreakpoints ? "Breakpoints disabled" :
            count == 0 ? "" : count == 1 ? "1 breakpoint" : $"{count} breakpoints");
        debuggerClear.ToolTip = count == 0 ? "Clear breakpoints" :
            string.Join(Environment.NewLine, debugger.Breakpoints.Select(point => $"{point.Url}:{point.Line}" +
                (debugger.ConditionAt(point) is { Length: > 0 } test ? $" if {test}" : "")));
    }

    private void UpdateSourceMarkers()
    {
        var url = selectedSource?.Url;
        var current = debuggerFrames.SelectedItem as DeveloperDebugger.Frame;
        var markers = debugger.Breakpoints.Where(point => point.Url == url)
            .GroupBy(point => DisplayLine(point.Line, point.Column ?? 0))
            .ToDictionary(group => group.Key, group => debugger.ConditionAt(group.First())!);
        lineNumbers.Mark(markers, current != null && current.Location.Url == url
            ? DisplayLine(current.Location.Line, current.Column - 1) : null);
    }

    private int DisplayLine(int line, int column)
    {
        if (formattedSource is not { } formatted) return line;
        var offset = DeveloperSourcesQuickOpen.Offset(formatted.Original, line, column + 1);
        return 1 + formatted.Text.AsSpan(0, formatted.ToFormatted(offset)).Count('\n');
    }

    private DeveloperDebugger.Location BreakpointLocation(SourceFile file, int line)
    {
        var existing = debugger.Breakpoints.FirstOrDefault(point => point.Url == file.Url && DisplayLine(point.Line, point.Column ?? 0) == line);
        if (existing != null) return existing;
        if (formattedSource is not { } formatted) return new DeveloperDebugger.Location(file.Url, line);
        var offset = formatted.ToOriginal(DeveloperSourcesQuickOpen.Offset(formatted.Text, line, 1));
        var prefix = formatted.Original.AsSpan(0, offset);
        return new DeveloperDebugger.Location(file.Url, prefix.Count('\n') + 1, offset - prefix.LastIndexOf('\n') - 1);
    }

    private void RevealDebuggerFrame()
    {
        if (debuggerFrames.SelectedItem is not DeveloperDebugger.Frame frame) return;
        if (frame.Location.Url == selectedSource?.Url)
            RevealSourceLine(frame.Location.Line, frame.Column);
        else if (sourceFiles.FirstOrDefault(file => file.Url == frame.Location.Url) is { } source)
            SelectSourceItem(source);
    }

    private void RevealSourceLine(int line, int column)
    {
        if (formattedSource is { } formatted)
        {
            var position = formatted.ToFormatted(DeveloperSourcesQuickOpen.Offset(formatted.Original, line, column));
            sourceText.UpdateLayout();
            line = sourceText.GetLineIndexFromCharacterIndex(position) + 1;
            if (line < 1) return;
            column = position - sourceText.GetCharacterIndexFromLineIndex(line - 1) + 1;
        }
        if (line < 1 || line > sourceText.LineCount) return;
        var start = sourceText.GetCharacterIndexFromLineIndex(line - 1);
        if (start < 0) return;
        var length = sourceText.GetLineText(line - 1).TrimEnd('\r', '\n').Length;
        var offset = Math.Clamp(column - 1, 0, length);
        RevealSourceMatch(start + offset, length - offset);
    }

    private async Task ReadDebuggerScope()
    {
        debuggerProperties.ItemsSource = null;
        if (inspectedCore is not { } core || debuggerScopes.SelectedItem is not DeveloperDebugger.Scope scope) return;
        try
        {
            var result = await InspectorProtocol.Call(core, "Runtime.getProperties",
                new { objectId = scope.ObjectId, ownProperties = true, generatePreview = true });
            if (!dead && ReferenceEquals(scope, debuggerScopes.SelectedItem))
                debuggerProperties.ItemsSource = DeveloperDebugger.Properties(result).ToArray();
        }
        catch (Exception error) when (InspectorProtocol.Unavailable(error))
        {
            if (!dead && ReferenceEquals(scope, debuggerScopes.SelectedItem))
                debuggerProperties.ItemsSource = new[] { "Scope unavailable." };
        }
    }

    private void BuildWatchPane(Grid split)
    {
        watches.AddRange(Target.InspectorWatches);
        split.ColumnDefinitions.Add(watchColumn);
        Grid.SetColumn(watchPane, split.ColumnDefinitions.Count - 1);
        split.Children.Add(watchPane);
        var bar = new WrapPanel();
        DockPanel.SetDock(bar, Dock.Top);
        watchPane.Children.Add(bar);
        var row = new DockPanel();
        DockPanel.SetDock(row, Dock.Top);
        watchPane.Children.Add(row);
        Button WatchButton(Panel panel, string id, string label, Action click)
        {
            var button = Design.Button(label, label, click);
            button.Padding = new Thickness(4, 1, 4, 1);
            AutomationProperties.SetAutomationId(button, "WebInspectorDebuggerWatch" + id);
            panel.Children.Add(button);
            return button;
        }
        watchSave = WatchButton(row, "Save", "Add", Save);
        DockPanel.SetDock(watchSave, Dock.Right);
        SetEntry(watchInput, "WebInspectorDebuggerWatchInput", "Watch expression");
        row.Children.Add(watchInput);
        StyleList(watchList, "WebInspectorDebuggerWatches", "Watch expressions");
        watchPane.Children.Add(watchList);
        WatchButton(bar, "Refresh", "Refresh", () => _ = RefreshWatches());
        WatchButton(bar, "Edit", "Edit", Edit);
        WatchButton(bar, "Remove", "Remove", () =>
        {
            if (watchList.SelectedIndex < 0) return;
            watches.RemoveAt(watchList.SelectedIndex);
            SaveChanges();
        });
        WatchButton(bar, "Clear", "Clear all", () =>
        {
            watches.Clear();
            SaveChanges();
        });
        watchInput.PreviewKeyDown += (_, args) =>
        {
            if (args.Key is not (Key.Enter or Key.Escape)) return;
            args.Handled = true;
            if (args.Key == Key.Enter) Save();
            else ResetInput();
        };
        watchList.MouseDoubleClick += (_, _) => Edit();
        watchPane.IsVisibleChanged += (_, _) => _ = RefreshWatches();

        void Edit()
        {
            if (watchList.SelectedIndex < 0) return;
            editingWatch = watchList.SelectedIndex;
            watchInput.Text = watches[editingWatch];
            SetAction("Save");
            watchInput.Focus();
            watchInput.SelectAll();
        }

        void ResetInput()
        {
            editingWatch = -1;
            watchInput.Clear();
            SetAction("Add");
        }

        void SetAction(string action)
        {
            watchSave.Content = action;
            watchSave.ToolTip = action + " watch expression";
            AutomationProperties.SetName(watchSave, action);
        }

        void Save()
        {
            var expression = watchInput.Text.Trim();
            if (editingWatch >= 0)
            {
                if (expression.Length == 0) watches.RemoveAt(editingWatch);
                else watches[editingWatch] = expression;
            }
            else if (expression.Length > 0) watches.Add(expression);
            else return;
            SaveChanges();
        }

        void SaveChanges()
        {
            ResetInput();
            Target.RememberInspectorWatches(watches);
            _ = RefreshWatches();
        }
    }

    private void ToggleWatchPane()
    {
        var open = watchPane.Visibility != Visibility.Visible;
        watchColumn.Width = open ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        watchColumn.MinWidth = open ? 85 : 0;
        watchPane.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        if (open) watchInput.Focus();
    }

    private async Task RefreshWatches()
    {
        var revision = ++watchRevision;
        if (dead || !watchPane.IsVisible || inspectedCore is not { } core) return;
        var frame = debuggerFrames.SelectedItem as DeveloperDebugger.Frame;
        var selected = watchList.SelectedIndex;
        watchList.Items.Clear();
        foreach (var expression in watches) watchList.Items.Add(expression + " = …");
        if (selected < watches.Count) watchList.SelectedIndex = selected;
        if (watches.Count == 0 || (frame is null && debugger.PauseReason is not null)) return;
        // Each refresh owns a separate remote group. A late reply from a
        // previous frame must neither overwrite nor release the new values.
        var group = "watch-" + Guid.NewGuid().ToString("N");
        try
        {
            for (var index = 0; index < watches.Count; index++)
            {
                var expression = watches[index];
                string value;
                try
                {
                    value = await DeveloperDebugger.EvaluateWatch(expression, frame?.Id, group,
                        (method, args) => InspectorProtocol.Call(core, method, args));
                }
                catch (Exception error) when (InspectorProtocol.Unavailable(error)) { value = "<not available>"; }
                if (dead || revision != watchRevision) return;
                watchList.Items[index] = expression + " = " + value;
            }
        }
        finally
        {
            try { await InspectorProtocol.Call(core, "Runtime.releaseObjectGroup", new { objectGroup = group }); }
            catch (Exception error) when (InspectorProtocol.Unavailable(error)) { }
        }
    }

    private void EditSourceBreakpoint(int line)
    {
        if (selectedSource is not { Script: true } file || line < 1 || line > sourceText.LineCount) return;
        editingCondition = BreakpointLocation(file, line);
        conditionLabel.Text = $"Line {line} if  ";
        conditionInput.Text = debugger.ConditionAt(editingCondition) ?? "";
        conditionEditor.Visibility = Visibility.Visible;
        conditionInput.Focus();
        conditionInput.SelectAll();
    }

    private void CloseConditionEditor()
    {
        editingCondition = null;
        conditionInput.Clear();
        conditionEditor.Visibility = Visibility.Collapsed;
    }

    private void ApplyCondition()
    {
        if (editingCondition is not { } location) return;
        var expression = conditionInput.Text;
        CloseConditionEditor();
        _ = ChangeBreakpoint(location, expression);
    }

    private void ToggleSourceBreakpoint(int line)
    {
        if (selectedSource is not { Script: true } file || sourceText.Text.Length == 0 || line < 1 || line > sourceText.LineCount) return;
        _ = ChangeBreakpoint(BreakpointLocation(file, line));
    }

    private void ClearSourceBreakpoints()
    {
        foreach (var location in debugger.Breakpoints.ToArray()) _ = ChangeBreakpoint(location);
    }

    private async Task ChangeBreakpoint(DeveloperDebugger.Location location, string? expression = null)
    {
        try
        {
            if (expression is null) await debugger.ToggleBreakpoint(location, SendDebugger);
            else await debugger.SetBreakpoint(location, expression, SendDebugger);
            if (dead) return;
            UpdateSourceMarkers();
            ShowBreakpointCount();
        }
        catch (Exception error) when (InspectorProtocol.Unavailable(error))
        {
            if (dead) return;
            UpdateSourceMarkers();
            ShowBreakpointCount();
            debuggerStatus.Text = "Could not change breakpoint.";
        }
    }

    private async Task ToggleBreakpointsActive()
    {
        if (changingBreakpoints) return;
        changingBreakpoints = true;
        try
        {
            var active = !activeBreakpoints;
            await SendDebugger("Debugger.setBreakpointsActive", new { active });
            activeBreakpoints = active;
            ShowBreakpointCount();
        }
        catch (Exception error) when (InspectorProtocol.Unavailable(error))
        {
            if (!dead) debuggerStatus.Text = "Could not change breakpoint activation.";
        }
        finally { changingBreakpoints = false; }
    }

    // CDP offers synchronous stepping via stepInto, without scheduling a
    // pause in a subsequently triggered asynchronous task.
    private void StepNext() => RunDebugger("Debugger.stepInto", new { breakOnAsyncCall = false });

    private async void RunDebugger(string method, object? arguments = null)
    {
        try { await SendDebugger(method, arguments); }
        catch (Exception error) when (InspectorProtocol.Unavailable(error))
        {
            if (!dead) debuggerStatus.Text = "Debugger command unavailable.";
        }
    }

    private async Task<JsonElement> SendDebugger(string method, object? arguments)
    {
        // Enabling the domain makes JavaScript debugger statements stop the
        // page. Do so only when the user explicitly starts debugging.
        if (inspectedCore is not { } core || dead) throw new InvalidOperationException();
        if (debuggerActivation is null or { IsFaulted: true })
            debuggerActivation = InspectorProtocol.Call(core, "Debugger.enable");
        await debuggerActivation;
        if (dead) throw new InvalidOperationException();
        return await InspectorProtocol.Call(core, method, arguments);
    }

    private void CloseDebugger()
    {
        if (debuggerActivation is null || inspectedCore is not { } core) return;
        // Queue teardown immediately, before the tab can reopen its inspector.
        if (debugger.PauseReason is not null) _ = Stop(core, "Debugger.resume");
        _ = Stop(core, "Debugger.disable");

        static async Task Stop(CoreWebView2 core, string command)
        {
            try { await InspectorProtocol.Call(core, command); }
            catch (Exception error) when (InspectorProtocol.Unavailable(error)) { }
        }
    }
}
