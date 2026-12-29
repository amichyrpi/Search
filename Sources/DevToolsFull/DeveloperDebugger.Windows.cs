using System.Text.Json;
using System.Windows.Automation;
using System.Windows.Documents;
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
        BuildBreakpointsPane(Command("Breakpoints", "Breakpoints", ToggleBreakpointsPane));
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

    private readonly Dictionary<string, string> functionScripts = [];
    private readonly Dictionary<InspectorConsoleEntry, string> loggedFunctions = new(ReferenceEqualityComparer.Instance);
    private readonly MenuItem customFormatters = new() { Header = "Enable page custom formatters", IsCheckable = true };

    private void BuildConsoleMenu()
    {
        var preserve = new MenuItem { Header = "Preserve log upon navigation", IsCheckable = true };
        preserve.Click += (_, _) => preserveConsole = preserve.IsChecked;
        customFormatters.Click += async (_, _) =>
        {
            var enabled = customFormatters.IsChecked;
            customFormatters.IsChecked = !enabled;
            await ChangeCustomFormatters(enabled);
        };
        var definition = new MenuItem { Header = "Show function definition", ToolTip = "Starts the debugger for this inspector" };
        definition.Click += (_, _) =>
        {
            if (console.SelectedItem is InspectorConsoleEntry line && loggedFunctions.TryGetValue(line, out var handle))
                _ = RevealFunction(handle);
        };
        var styled = new MenuItem { Header = "Copy styled selection" };
        styled.Click += (_, _) =>
        {
            var rows = console.SelectedItems.Cast<InspectorConsoleEntry>().Select(row => row.Text).ToArray();
            if (rows.Length == 0) return;
            try { Clipboard.SetDataObject(StyledConsoleCopy(rows), true); }
            catch (System.Runtime.InteropServices.COMException) { }
        };
        var menu = new ContextMenu { Items = { definition, styled, new Separator(), preserve, customFormatters } };
        menu.Opened += (_, _) =>
        {
            preserve.IsChecked = preserveConsole;
            styled.IsEnabled = console.SelectedItems.Count != 0;
            definition.IsEnabled = console.SelectedItems.Count == 1 && console.SelectedItem is InspectorConsoleEntry line && loggedFunctions.ContainsKey(line);
        };
        console.PreviewMouseRightButtonDown += (_, args) =>
        {
            if (args.OriginalSource is DependencyObject child &&
                ItemsControl.ContainerFromElement(console, child) is ListBoxItem { IsSelected: false } row)
                console.SelectedIndex = console.ItemContainerGenerator.IndexFromContainer(row);
        };
        console.ContextMenu = menu;
        messages.CollectionChanged += (_, args) =>
        {
            if (messages.Count == 0) loggedFunctions.Clear();
            if (args.OldItems != null) foreach (InspectorConsoleEntry line in args.OldItems) loggedFunctions.Remove(line);
        };
    }

    internal static DataObject StyledConsoleCopy(IReadOnlyList<string> rows)
    {
        var paragraph = new Paragraph { FontFamily = ChromeFonts.Mono, FontSize = 11 };
        foreach (var row in rows)
        {
            if (paragraph.Inlines.Count != 0) paragraph.Inlines.Add(new LineBreak());
            var error = row.StartsWith("[error]", StringComparison.Ordinal) || row.StartsWith("Error:", StringComparison.Ordinal);
            var warning = row.StartsWith("[warning]", StringComparison.Ordinal) || row.StartsWith("[warn]", StringComparison.Ordinal);
            var input = row.StartsWith("> ", StringComparison.Ordinal);
            paragraph.Inlines.Add(new Run(row)
            {
                Foreground = error ? Brushes.Firebrick : warning ? Brushes.DarkGoldenrod : input ? Brushes.RoyalBlue : Brushes.Black,
                FontWeight = error || warning ? FontWeights.Bold : FontWeights.Normal
            });
        }
        var document = new FlowDocument(paragraph);
        var range = new TextRange(document.ContentStart, document.ContentEnd);
        using var buffer = new MemoryStream();
        range.Save(buffer, DataFormats.Rtf);
        var data = new DataObject();
        data.SetData(DataFormats.Rtf, System.Text.Encoding.ASCII.GetString(buffer.ToArray()));
        data.SetText(string.Join(Environment.NewLine, rows));
        return data;
    }

    private async Task ChangeCustomFormatters(bool enabled, bool remember = true)
    {
        if (dead || !customFormatters.IsEnabled || customFormatters.IsChecked == enabled ||
            inspectedCore is not { } core || enabled && !Target.CanUseInspector) return;
        customFormatters.IsEnabled = false;
        try
        {
            var applied = await Target.ApplyInspectorProtocolSetting(this, core,
                "Runtime.setCustomObjectFormatterEnabled", new { enabled });
            if (dead) return;
            if (!applied) { AddMessage("Custom formatters unavailable."); return; }
            customFormatters.IsChecked = enabled;
            if (remember) Target.RememberInspectorPresentation(prefs => prefs.InspectorCustomFormatters = enabled);
        }
        finally { customFormatters.IsEnabled = true; }
    }

    private async Task RevealFunction(string objectId)
    {
        var document = Target.InspectorDocument;
        var panel = tool;
        if (!Target.CanUseInspector) return;
        try
        {
            var details = await SendDebugger("Runtime.getProperties", new { objectId, ownProperties = true });
            if (!CurrentDocument(document) || tool != panel) return;
            if (details.TryGetProperty("internalProperties", out var properties))
                foreach (var item in properties.EnumerateArray())
                {
                    if (item.GetProperty("name").GetString() != "[[FunctionLocation]]") continue;
                    var location = item.GetProperty("value").GetProperty("value");
                    if (!functionScripts.TryGetValue(location.GetProperty("scriptId").GetString() ?? "", out var url)) break;
                    var target = new DeveloperSourceLocation(url, location.GetProperty("lineNumber").GetInt32() + 1,
                        location.GetProperty("columnNumber").GetInt32() + 1);
                    if (await OpenLinkedSource(target, panel)) return;
                    break;
                }
        }
        catch (Exception error) when (InspectorProtocol.Unavailable(error)) { }
        if (CurrentDocument(document)) AddMessage("Function source unavailable.");
    }

    private void StartDebugger()
    {
        Subscribe("Page.loadEventFired", message => _ = RefreshWatches());
        Subscribe("Debugger.scriptParsed", message =>
        {
            debugger.ScriptParsed(message);
            RecordSearchScript(message);
            if (message.TryGetProperty("scriptId", out var id) && id.GetString() is { } key &&
                message.TryGetProperty("url", out var url) && url.GetString() is { Length: > 0 } address)
                functionScripts[key] = address;
        });
        // The protocol console listener appends the visible line first.
        // Match it by identity so duplicate messages keep distinct handles.
        Subscribe("Runtime.consoleAPICalled", message =>
        {
            if (messages.Count == 0 || !message.TryGetProperty("args", out var arguments) ||
                arguments.GetArrayLength() != 1 || !arguments[0].TryGetProperty("type", out var type) ||
                type.GetString() != "function" || !arguments[0].TryGetProperty("objectId", out var handle) ||
                handle.GetString() is not { } id) return;
            var line = messages[^1];
            if (line.Text.StartsWith("[" + message.GetProperty("type").GetString() + "] ", StringComparison.Ordinal))
                loggedFunctions[line] = id;
        });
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
        var count = debugger.Breakpoints.Count + domBreakpoints.Count + requestBreakpoints.Count;
        debuggerClear.IsEnabled = count > 0;
        debuggerStatus.Text = debugger.PauseReason ?? (!activeBreakpoints ? "Breakpoints disabled" :
            count == 0 ? "" : count == 1 ? "1 breakpoint" : $"{count} breakpoints");
        debuggerClear.ToolTip = count == 0 ? "Clear breakpoints" :
            string.Join(Environment.NewLine, debugger.Breakpoints.Select(point => $"{point.Url}:{point.Line}" +
                (debugger.ConditionAt(point) is { Length: > 0 } test ? $" if {test}" : ""))
                .Concat(domBreakpoints.Keys.Select(point => point.Caption))
                .Concat(requestBreakpoints.Keys.Select(RequestLabel)));
    }

    private void UpdateSourceMarkers()
    {
        var url = selectedSource?.Url;
        var current = debuggerFrames.SelectedItem as DeveloperDebugger.Frame;
        var markers = debugger.Breakpoints.Where(point => point.Url == url)
            .GroupBy(point => point.Line)
            .ToDictionary(group => group.Key, group => debugger.ConditionAt(group.First())!);
        lineNumbers.Mark(markers, current != null && current.Location.Url == url
            ? current.Location.Line : null);
    }

    private DeveloperDebugger.Location BreakpointLocation(SourceFile file, int line)
    {
        var existing = debugger.Breakpoints.FirstOrDefault(point => point.Url == file.Url &&
            DisplayLine(point.Line, point.Column ?? 0) == line);
        if (existing != null) return existing;
        var displayOffset = sourceText.GetCharacterIndexFromLineIndex(line - 1);
        var offset = OriginalOffset(Math.Max(0, displayOffset));
        var prefix = originalSourceText.AsSpan(0, Math.Clamp(offset, 0, originalSourceText.Length));
        return new DeveloperDebugger.Location(file.Url, prefix.Count('\n') + 1, offset - prefix.LastIndexOf('\n') - 1);
    }

    private int DisplayLine(int line, int column)
    {
        var sourceOffset = DeveloperSourcesQuickOpen.Offset(originalSourceText, line, column + 1);
        return sourceText.GetLineIndexFromCharacterIndex(DisplayOffset(sourceOffset)) + 1;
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
        if (line < 1 || originalSourceText.Length == 0) return;
        var offset = DeveloperSourcesQuickOpen.Offset(originalSourceText, line, column);
        RevealSourceMatch(offset, 0);
        var display = DisplayOffset(offset);
        var visibleLine = sourceText.GetLineIndexFromCharacterIndex(display);
        if (visibleLine < 0) return;
        var start = sourceText.GetCharacterIndexFromLineIndex(visibleLine);
        var end = start + sourceText.GetLineText(visibleLine).TrimEnd('\r', '\n').Length;
        sourceText.Select(display, Math.Max(0, end - display));
    }

    private readonly Dictionary<string, string> scopeValues = new(StringComparer.Ordinal);
    private readonly Dictionary<int, string> sourceHints = [];
    private readonly Dictionary<int, (int End, string Value)> hoverValues = [];
    private SourceOverlay sourceValues = null!;
    private bool inlineValues = true;

    private Grid WithSourceValues()
    {
        sourceValues = new SourceOverlay(DrawSourceValues);
        sourceText.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler((_, _) => sourceValues.InvalidateVisual()));
        sourceText.TextChanged += (_, _) => IndexSourceValues();
        sourceText.ToolTipOpening += (_, args) =>
        {
            var offset = sourceText.GetCharacterIndexFromPoint(Mouse.GetPosition(sourceText), false);
            var value = SourceValueAt(offset);
            if (value == null) args.Handled = true;
            else sourceText.ToolTip = value;
        };
        var show = new MenuItem { Header = "Display variable values inline while debugging", IsCheckable = true };
        show.Click += (_, _) => ChangeInlineValues(show.IsChecked);
        sourceTree.ContextMenu!.Opened += (_, _) => show.IsChecked = inlineValues;
        sourceTree.ContextMenu.Items.Add(show);
        return new Grid { Children = { sourceText, sourceValues } };
    }

    private void ChangeInlineValues(bool value)
    {
        ApplyInlineValues(value);
        Target.RememberInspectorPresentation(prefs => prefs.InspectorInlineValues = value);
    }

    private void ApplyInlineValues(bool value)
    {
        if (inlineValues == value) return;
        inlineValues = value;
        sourceValues.InvalidateVisual();
    }

    internal string? SourceValueAt(int offset)
    {
        if (offset < 0 || offset >= sourceText.Text.Length || hoverValues.Count == 0) return null;
        var start = offset;
        while (start > 0 && (char.IsLetterOrDigit(sourceText.Text[start - 1]) || sourceText.Text[start - 1] is '_' or '$')) start--;
        return hoverValues.TryGetValue(start, out var item) && offset < item.End ? item.Value : null;
    }

    // Only read values already supplied by the selected scope. Never run
    // page expressions or invoke accessors in response to pointer movement.
    private void IndexSourceValues()
    {
        sourceHints.Clear();
        hoverValues.Clear();
        sourceValues.InvalidateVisual();
        sourceText.ToolTip = "Read-only source";
        if (scopeValues.Count == 0 || debuggerFrames.SelectedItem is not DeveloperDebugger.Frame frame ||
            frame.Location.Url != selectedSource?.Url || selectedSource?.Script != true ||
            sourceText.Text.Length > 65536) return;
        var through = frame.Location.Line;
        var text = originalSourceText;
        var line = 1;
        var previous = 0;
        var member = false;
        foreach (var token in DeveloperSourcesFormatting.Tokens(text, "js"))
        {
            line += text.AsSpan(previous, token.Start - previous).Count('\n');
            previous = token.Start;
            if (token.Kind == "comment") continue;
            if (!member && token.Kind == "word" && scopeValues.TryGetValue(token.Text, out var description))
            {
                var start = DisplayOffset(token.Start);
                var end = DisplayOffset(token.Start + token.Text.Length);
                if (end > start && sourceText.Text.AsSpan(start, end - start).SequenceEqual(token.Text))
                {
                    hoverValues[start] = (end, description);
                    var displayLine = sourceText.GetLineIndexFromCharacterIndex(start);
                    if (line <= through && displayLine >= 0) sourceHints.TryAdd(displayLine, description);
                }
            }
            member = token.Text is "." or "?.";
        }
    }

    private void DrawSourceValues(DrawingContext drawing)
    {
        if (!inlineValues || sourceHints.Count == 0) return;
        var first = sourceText.GetFirstVisibleLineIndex();
        if (first < 0) return;
        var last = Math.Min(sourceText.LineCount - 1, sourceText.GetLastVisibleLineIndex());
        var dpi = VisualTreeHelper.GetDpi(sourceText).PixelsPerDip;
        for (var line = first; line <= last; line++)
        {
            if (!sourceHints.TryGetValue(line, out var value)) continue;
            var start = sourceText.GetCharacterIndexFromLineIndex(line);
            if (start < 0) continue;
            var end = start + sourceText.GetLineText(line).TrimEnd('\r', '\n').Length;
            if (end > sourceText.Text.Length) continue;
            var caret = sourceText.GetRectFromCharacterIndex(end);
            if (caret.IsEmpty) continue;
            var label = new System.Windows.Media.FormattedText(value, System.Globalization.CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight, new Typeface(sourceText.FontFamily, FontStyles.Italic, FontWeights.Normal, FontStretches.Normal),
                sourceText.FontSize, SystemParameters.HighContrast ? sourceText.Foreground : Brushes.SteelBlue, dpi);
            drawing.DrawText(label, new Point(caret.X + 12, caret.Top));
        }
    }

    private async Task ReadDebuggerScope()
    {
        debuggerProperties.ItemsSource = null;
        scopeValues.Clear();
        IndexSourceValues();
        if (inspectedCore is not { } core || debuggerScopes.SelectedItem is not DeveloperDebugger.Scope scope) return;
        try
        {
            var result = await InspectorProtocol.Call(core, "Runtime.getProperties",
                new { objectId = scope.ObjectId, ownProperties = true, generatePreview = true });
            if (!dead && ReferenceEquals(scope, debuggerScopes.SelectedItem))
            {
                debuggerProperties.ItemsSource = DeveloperDebugger.Properties(result).ToArray();
                if (scope.Name.Split(' ')[0] is not ("local" or "block" or "closure" or "catch") ||
                    !result.TryGetProperty("result", out var properties) || properties.ValueKind != JsonValueKind.Array) return;
                foreach (var item in properties.EnumerateArray().Take(500))
                {
                    if (!item.TryGetProperty("name", out var name) || name.GetString() is not { Length: > 0 and <= 128 } key ||
                        !item.TryGetProperty("value", out var value)) continue;
                    var text = DeveloperConsoleObjects.Describe(value).ReplaceLineEndings(" ");
                    scopeValues[key] = key + " = " + (text.Length > 100 ? text[..100] + "\u2026" : text);
                }
                IndexSourceValues();
            }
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
        foreach (var url in requestBreakpoints.Keys.ToArray()) _ = SetRequestBreakpoint(url, null);
        foreach (var point in domBreakpoints.Keys.ToArray()) _ = SetDOMBreakpoint(point, null, Target.InspectorDocument);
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
        // Explicit debugger commands can pause. Passive script discovery
        // installs the pause policy before enabling the debugger.
        if (inspectedCore is not { } core || dead) throw new InvalidOperationException();
        if (debuggerActivation is null or { IsFaulted: true })
            debuggerActivation = InspectorProtocol.Call(core, "Debugger.enable");
        await debuggerActivation;
        // Search enables Debugger only to obtain script source. It suppresses
        // all pause causes until the user explicitly invokes a debugger action.
        await InspectorProtocol.Call(core, "Debugger.setSkipAllPauses", new { skip = false });
        if (dead) throw new InvalidOperationException();
        return await InspectorProtocol.Call(core, method, arguments);
    }

    private async Task EnableScriptSearch()
    {
        if (inspectedCore is not { } core || dead || debuggerActivation is { IsFaulted: false }) return;
        try
        {
            debuggerActivation = StartPassiveDebugger(core);
            await debuggerActivation;
        }
        catch (Exception error) when (InspectorProtocol.Unavailable(error)) { }
    }

    private async Task<JsonElement> StartPassiveDebugger(CoreWebView2 core)
    {
        await InspectorProtocol.Call(core, "Debugger.setSkipAllPauses", new { skip = true });
        if (dead || inspectedCore != core) throw new InvalidOperationException();
        return await InspectorProtocol.Call(core, "Debugger.enable", new { maxScriptsCacheSize = 16 * 1024 * 1024 });
    }

    private void CloseDebugger()
    {
        if (inspectedCore is not { } core) return;
        if (customFormatters.IsChecked || !customFormatters.IsEnabled)
            _ = Target.ApplyInspectorProtocolSetting(this, core, "Runtime.setCustomObjectFormatterEnabled",
                new { enabled = false }, closing: true);
        if (debuggerActivation is null) return;
        // Queue teardown immediately, before the tab can reopen its inspector.
        if (breakOnException != "none" || changingExceptionPolicy)
            _ = Stop(core, "Debugger.setPauseOnExceptions", new { state = "none" });
        foreach (var url in requestBreakpoints.Keys.Concat(changingRequestBreakpoints).Distinct())
            _ = Stop(core, "DOMDebugger.removeXHRBreakpoint", new { url });
        if (debugger.PauseReason is not null) _ = Stop(core, "Debugger.resume");
        _ = Stop(core, "Debugger.disable");

        static async Task Stop(CoreWebView2 core, string command, object? arguments = null)
        {
            try { await InspectorProtocol.Call(core, command, arguments); }
            catch (Exception error) when (InspectorProtocol.Unavailable(error)) { }
        }
    }
}
