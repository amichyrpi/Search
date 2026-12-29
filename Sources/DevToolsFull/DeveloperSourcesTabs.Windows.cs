using System.Windows.Automation;
using System.Windows.Documents;
using System.Windows.Threading;

namespace Search.Windows;

internal sealed partial class InspectorView
{
    private sealed class OpenFile(SourceFile file)
    {
        internal SourceFile File = file;
        internal bool Pretty, Truncated;
        internal int Start, Length;
        internal double X, Y;
    }

    private readonly List<OpenFile> openFiles = [];
    private readonly StackPanel sourceTabs = new() { Orientation = Orientation.Horizontal };
    private readonly TextBox quickInput = new();
    private readonly ListBox quickList = new() { MaxHeight = 288 };
    private readonly DockPanel quickBox = new() { Visibility = Visibility.Collapsed };
    private Button prettyButton = null!;
    private DeveloperSourcesFormatting? formattedSource;
    private OpenFile? currentFile;
    private string? tabsDocument;
    private int quickRevision;
    private string? outlineText;
    private IReadOnlyList<DeveloperSourcesQuickOpen.Symbol> outline = [];

    private void BuildSourceTabs(DockPanel viewer)
    {
        var row = new WrapPanel();
        DockPanel.SetDock(row, Dock.Top);
        viewer.Children.Add(row);
        var open = Design.Button("Open…", "Quick open (Ctrl+P)", () => ShowQuickOpen(""));
        AutomationProperties.SetAutomationId(open, "WebInspectorSourceOpen");
        row.Children.Add(open);
        prettyButton = Design.Button("{ }", "Pretty-print source", () => _ = ToggleFormatting());
        AutomationProperties.SetAutomationId(prettyButton, "WebInspectorSourceFormat");
        prettyButton.IsEnabled = false;
        row.Children.Add(prettyButton);
        copyButton = Design.Button("Edit copy", "Edit a local copy of this source", EditSourceCopy);
        copyButton.IsEnabled = false;
        sourceText.TextChanged += (_, _) => copyButton.IsEnabled = false;
        AutomationProperties.SetAutomationId(copyButton, "WebInspectorEditSourceCopy");
        row.Children.Add(copyButton);
        row.Children.Add(BuildWorkspaceButton());
        row.Children.Add(BuildOverridesButton());
        var pin = Design.Button("Quick source", "Keep a read-only source view below other panels", ToggleQuickSource);
        AutomationProperties.SetAutomationId(pin, "WebInspectorPinSource");
        row.Children.Add(pin);
        AutomationProperties.SetAutomationId(sourceTabs, "WebInspectorSourceTabs");
        var scrollTabs = new ScrollViewer { Content = sourceTabs, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled };
        DockPanel.SetDock(scrollTabs, Dock.Top);
        viewer.Children.Add(scrollTabs);
    }

    private readonly DockPanel quickSourcePane = new() { Visibility = Visibility.Collapsed };
    private readonly RichTextBox quickSourceText = new()
    {
        IsReadOnly = true, IsUndoEnabled = false, FontFamily = ChromeFonts.Mono,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto
    };
    private readonly TextBlock quickSourceName = Design.Text("", "Ink", 12);
    private readonly CheckBox foldPreview = Design.Tick("Fold blocks", false);

    private void BuildQuickSource(Grid shell)
    {
        Grid.SetRow(quickSourcePane, shell.RowDefinitions.Count);
        shell.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        shell.Children.Add(quickSourcePane);
        var bar = new DockPanel();
        DockPanel.SetDock(bar, Dock.Top);
        var close = Design.Button(Design.Icon("\uE711"), "Close quick source", ToggleQuickSource);
        DockPanel.SetDock(close, Dock.Right);
        bar.Children.Add(close);
        bar.Children.Add(Design.Button("Open\u2026", "Open a file in Sources", () => ShowQuickOpen("")));
        AutomationProperties.SetAutomationId(foldPreview, "WebInspectorFoldSource");
        foldPreview.Checked += (_, _) => RenderQuickSource();
        foldPreview.Unchecked += (_, _) => RenderQuickSource();
        foldPreview.Click += (_, _) => ChangeQuickSourceFold(foldPreview.IsChecked == true);
        bar.Children.Add(foldPreview);
        quickSourceName.TextTrimming = TextTrimming.CharacterEllipsis;
        quickSourceName.Margin = new Thickness(6, 3, 0, 0);
        bar.Children.Add(quickSourceName);
        quickSourcePane.Children.Add(bar);
        StyleList(quickSourceText, "WebInspectorQuickSource", "Quick source");
        quickSourcePane.Children.Add(quickSourceText);
        shell.SizeChanged += (_, _) => quickSourcePane.Height = Math.Min(240, shell.ActualHeight * 0.35);
        sourceText.TextChanged += (_, _) => RenderQuickSource();
    }

    private void ChangeQuickSourceFold(bool value)
    {
        foldPreview.IsChecked = value;
        Target.RememberInspectorPresentation(prefs => inspectorOwner.Prefs.InspectorFoldQuickSource = value);
        RefreshSourceFoldingPreference();
    }

    private void ToggleQuickSource()
    {
        quickSourcePane.Visibility = quickSourcePane.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
        RenderQuickSource();
    }

    private void RenderQuickSource()
    {
        quickSourceText.Document.Blocks.Clear();
        if (quickSourcePane.Visibility != Visibility.Visible) return;
        quickSourceName.Text = selectedSource?.Url ?? "Select a file in Sources";
        var language = selectedSource?.Language ?? "";
        var text = originalSourceText;
        var line = new Paragraph { Margin = new Thickness(0) };
        var plain = false;
        foreach (var token in DeveloperSourcesFormatting.Preview(text, language, foldPreview.IsChecked == true))
        {
            var brush = token.Kind switch
            {
                "comment" => Brushes.SeaGreen,
                "string" or "regex" => Brushes.IndianRed,
                "fold" => Brushes.SlateGray,
                "word" when token.Text is "function" or "class" or "return" or "if" or "else" or "for" or
                    "const" or "let" or "var" or "new" or "async" or "await" or "throw" or "true" or "false" or "null"
                    => Brushes.MediumPurple,
                "word" when char.IsAsciiDigit(token.Text[0]) => Brushes.SteelBlue,
                _ => null
            };
            var run = new Run(token.Text);
            if (brush != null && !SystemParameters.HighContrast) run.Foreground = brush;
            line.Inlines.Add(run);
            plain |= token.Kind == "plain" && token.Text.Length == text.Length;
        }
        foldPreview.IsEnabled = !plain && text.Length > 0;
        quickSourceText.Document.Blocks.Add(line);
        quickSourceText.ScrollToHome();
    }

    private Grid WithQuickOpen(Grid content)
    {
        BuildQuickSource(content);
        var layer = new Grid();
        layer.Children.Add(content);
        var backdrop = new Grid { Background = Brushes.Transparent };
        backdrop.SetBinding(VisibilityProperty, new System.Windows.Data.Binding(nameof(Visibility)) { Source = quickBox });
        backdrop.MouseLeftButtonDown += (_, args) =>
        {
            if (args.OriginalSource != backdrop) return;
            args.Handled = true;
            QuickKey(Key.Escape);
        };
        var card = new Border
        {
            Child = quickBox, CornerRadius = new CornerRadius(7), BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Top, MaxWidth = 560, Margin = new Thickness(12, 6, 12, 6),
            Padding = new Thickness(4)
        };
        Design.Use(card, Border.BackgroundProperty, "Ground");
        Design.Use(card, Border.BorderBrushProperty, "Hairline");
        backdrop.Children.Add(card);
        layer.Children.Add(backdrop);
        SetEntry(quickInput, "WebInspectorQuickInput", "Open file, > command, ! snippet, : line, @ symbol or ? help", hasPlaceholder: true);
        var inputRow = new Grid();
        inputRow.Children.Add(quickInput);
        inputRow.Children.Add(Design.Placeholder(quickInput, "Search files or type ? for help"));
        DockPanel.SetDock(inputRow, Dock.Top);
        quickBox.Children.Add(inputRow);
        StyleList(quickList, "WebInspectorQuickResults", "Quick open results");
        var line = new FrameworkElementFactory(typeof(StackPanel));
        line.SetValue(StackPanel.OrientationProperty, Orientation.Horizontal);
        foreach (var field in new[] { nameof(SourceChoice.Category), nameof(SourceChoice.Label), nameof(SourceChoice.Shortcut) })
        {
            var label = new FrameworkElementFactory(typeof(TextBlock));
            label.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding(field));
            label.SetValue(MarginProperty, new Thickness(3, 2, 5, 2));
            if (field != nameof(SourceChoice.Label)) label.SetValue(OpacityProperty, 0.72);
            line.AppendChild(label);
        }
        quickList.ItemTemplate = new DataTemplate { VisualTree = line };
        quickBox.Children.Add(quickList);
        quickInput.TextChanged += (_, _) => RefreshQuickOpen();
        quickBox.PreviewKeyDown += (_, args) =>
        {
            if (args.Key is Key.Escape or Key.Enter or Key.Down or Key.Up)
            {
                args.Handled = true;
                QuickKey(args.Key);
            }
        };
        quickList.PreviewMouseLeftButtonUp += (_, args) =>
        {
            if (args.OriginalSource is DependencyObject child && ItemsControl.ContainerFromElement(quickList, child) is ListBoxItem item)
            {
                quickList.SelectedItem = item.Content;
                QuickKey(Key.Enter);
            }
        };
        return layer;
    }

    private bool SourceEditorKey(Key key, ModifierKeys modifiers)
    {
        if (quickBox.IsVisible && modifiers == ModifierKeys.None && key is Key.Up or Key.Down or Key.Enter or Key.Escape)
        {
            QuickKey(key);
            return true;
        }
        switch (key, modifiers)
        {
            case (Key.E, ModifierKeys.Control) when sourceText.IsKeyboardFocusWithin && sourceText.SelectionLength > 0:
                var selectionStart = OriginalOffset(sourceText.SelectionStart);
                var selectionEnd = OriginalOffset(sourceText.SelectionStart + sourceText.SelectionLength);
                var selection = originalSourceText[selectionStart..Math.Max(selectionStart, selectionEnd)];
                sourceSearchAll.IsChecked = false;
                sourceRegex.IsChecked = false;
                sourceQuery.Text = selection;
                return true;
            case (Key.F, ModifierKeys.Control):
                sourceSearchAll.IsChecked = false;
                FindSource(InspectorFind.Field);
                return true;
            case (Key.O or Key.P, ModifierKeys.Control): ShowQuickOpen(""); return true;
            case (Key.O, ModifierKeys.Control | ModifierKeys.Shift): ShowQuickOpen("@"); return true;
            case (Key.G, ModifierKeys.Control) when sourceQuery.Text.Length == 0: ShowQuickOpen(":"); return true;
            case (Key.W, ModifierKeys.Alt) when currentFile is not null: CloseSourceTab(currentFile); return true;
            case (Key.PageUp or Key.PageDown, ModifierKeys.Control) when openFiles.Count > 0:
                var index = currentFile is null ? (key == Key.PageDown ? -1 : 0) : openFiles.IndexOf(currentFile);
                var next = (index + (key == Key.PageDown ? 1 : -1) + openFiles.Count) % openFiles.Count;
                SelectSourceItem(openFiles[next].File);
                return true;
            default: return false;
        }
    }

    private void ShowQuickOpen(string prefix)
    {
        if (sourceFiles.Length == 0) _ = RefreshSources();
        quickBox.Visibility = Visibility.Visible;
        if (quickInput.Text == prefix) RefreshQuickOpen();
        else quickInput.Text = prefix;
        quickInput.Focus();
        quickInput.CaretIndex = prefix.Length;
    }

    private sealed record SourceChoice(string Label, SourceFile? File = null, int? Line = null, int? Column = null,
        int? Offset = null, Action? Run = null, string Category = "", string Shortcut = "")
    {
        public override string ToString() => Label;
    }

    private void RefreshQuickOpen()
    {
        if (quickBox.Visibility != Visibility.Visible) return;
        var query = quickInput.Text;
        IEnumerable<SourceChoice> rows;
        if (query.StartsWith('?'))
        {
            rows = new[] { ("Open file", ""), ("Run command", ">"), ("Run snippet", "!"),
                ("Go to line", ":"), ("Go to symbol", "@") }.Select(mode =>
                    new SourceChoice(mode.Item1, Run: () => ShowQuickOpen(mode.Item2),
                        Category: mode.Item2 == "" ? "…" : mode.Item2));
        }
        else if (query.StartsWith('>')) rows = Filter(CommandRows().Append(new SourceChoice(
            quickSourcePane.Visibility == Visibility.Visible ? "Close quick source" : "Show quick source",
            Run: ToggleQuickSource, Category: "Drawer")), query[1..].Trim());
        else if (query.StartsWith('!'))
        {
            rows = snippets.Items.Count == 0 ? [new SourceChoice("No snippets yet. Choose Create new snippet in Run command.")] :
                Filter(snippets.Items.Select(item => new SourceChoice(item.Name, Run: () => RunSnippet(item),
                    Category: "Snippet")), query[1..].Trim());
        }
        else if ((query.StartsWith(':') || query.StartsWith('@')) && selectedSource == null)
            rows = [new SourceChoice("No file is open")];
        else if (query.StartsWith(':'))
        {
            var pieces = query[1..].Split(':');
            var count = 1 + sourceProjection.Text.Count(character => character == '\n');
            var col = pieces.Length > 1 && int.TryParse(pieces[1], out var column) ? Math.Max(1, column) : 1;
            var line = int.TryParse(pieces[0], out var n) ? Math.Clamp(n, 1, count) : 0;
            rows = line == 0 ? [new SourceChoice($"Enter a line from 1 to {count}.")] :
                [new SourceChoice($"Go to line {line}, column {col}",
                    Offset: OriginalOffset(DeveloperSourcesQuickOpen.Offset(sourceProjection.Text, line, col)))];
        }
        else if (query.StartsWith('@'))
        {
            if (outlineText != originalSourceText)
            {
                outlineText = originalSourceText;
                outline = DeveloperSourcesQuickOpen.Outline(outlineText, selectedSource?.Language ?? "");
            }
            rows = outline.Count == 0 ? [new SourceChoice("No symbols in this file")] :
                Filter(outline.Select(symbol => new SourceChoice(symbol.Name, Offset: symbol.Offset)), query[1..].Trim());
        }
        else
        {
            var location = DeveloperSourcesQuickOpen.Location(query.Trim());
            // An empty query has no ranking. Let Take stop after one page
            // instead of parsing and sorting every URL in a large map.
            var matches = FileChoices();
            if (location.Name.Length != 0) matches = matches.OrderByDescending(item => item.Score);
            rows = matches.Select(item => item.Choice);

            IEnumerable<(SourceChoice Choice, int Score)> FileChoices()
            {
                foreach (var file in AllSources)
                {
                    var name = SourceName(file.Url);
                    var score = DeveloperSourcesQuickOpen.Score(location.Name, name) ??
                        DeveloperSourcesQuickOpen.Score(location.Name, file.Url) / 2;
                    if (score is int rank)
                        yield return (new SourceChoice(name + "   " + file.Url, file, location.Line, location.Column), rank);
                }
                foreach (var snippet in snippets.Items)
                    if (DeveloperSourcesQuickOpen.Score(location.Name, snippet.Name) is int rank)
                        yield return (new SourceChoice(snippet.Name, Run: () => EditSnippet(snippet), Category: "Snippets"), rank);
            }
        }
        quickList.ItemsSource = rows.Take(500).DefaultIfEmpty(new SourceChoice("No results found")).ToArray();
        quickList.SelectedIndex = 0;
        quickList.ScrollIntoView(quickList.SelectedItem);

        static IEnumerable<SourceChoice> Filter(IEnumerable<SourceChoice> items, string term) =>
            items.Select(item => (item, score: DeveloperSourcesQuickOpen.Score(term, item.Label)))
                .Where(pair => pair.score != null).OrderByDescending(pair => pair.score).Select(pair => pair.item);
    }

    private void QuickKey(Key key)
    {
        if (key is Key.Up or Key.Down)
        {
            if (quickList.Items.Count == 0) return;
            quickList.SelectedIndex = Math.Clamp(quickList.SelectedIndex + (key == Key.Up ? -1 : 1), 0, quickList.Items.Count - 1);
            quickList.ScrollIntoView(quickList.SelectedItem);
            return;
        }
        var choice = quickList.SelectedItem as SourceChoice;
        if (key == Key.Enter && choice is { Run: null, File: null, Offset: null }) return;
        quickBox.Visibility = Visibility.Collapsed;
        quickList.ItemsSource = null;
        outlineText = null;
        outline = [];
        if (key != Key.Enter || choice is null) { FocusTool(); return; }
        if (choice.Run != null)
        {
            choice.Run();
            if (!IsKeyboardFocusWithin && !quickBox.IsVisible) FocusTool();
            return;
        }
        ShowTool(InspectorTool.Sources);
        HideCopies();
        if (editingSnippet != null) CloseSnippet();
        sourceText.Focus();
        if (choice.File is { } file) _ = OpenAtLocation(file, choice.Line, choice.Column);
        else if (choice.Offset is int offset && offset <= originalSourceText.Length) RevealSourceMatch(offset, 0);
    }

    private async Task OpenAtLocation(SourceFile file, int? line, int? column)
    {
        var revision = ++quickRevision;
        if (selectedSource != file || sourceText.Text.Length == 0) await OpenSource(file);
        if (dead || revision != quickRevision || selectedSource != file || line == null) return;
        var offset = DeveloperSourcesQuickOpen.Offset(originalSourceText, line.Value, column ?? 1);
        RevealSourceMatch(offset, 0);
    }

    // Recorded and imported links are only lookups into this inspected
    // document. Never navigate, fetch or open a filesystem path from a trace.
    private (SourceFile File, DeveloperSourceLocation Location)? LinkedSource(DeveloperSourceLocation location,
        string? frameId = null, bool sanitized = false)
    {
        if (!DeveloperSourceLocation.HasSource(location.Url)) return null;
        var file = sourceFiles.FirstOrDefault(item => item.Url == location.Url && item.FrameId == frameId)
            ?? sourceFiles.FirstOrDefault(item => item.Url == location.Url);
        if (file == null && sanitized)
        {
            var matches = sourceFiles.Where(item => DeveloperPerformanceProfile.Url(item.Url) == location.Url).Take(2).ToArray();
            if (matches.Length == 1) file = matches[0];
        }
        if (file == null) return null;
        var generated = location with { Url = file.Url };
        if (!sourceLinks.TryGetValue(file, out var map)) return (file, generated);
        var linked = map.Linked(generated);
        if (linked.Url != generated.Url)
        {
            var original = authored.FirstOrDefault(pair => pair.Value.Parent == file && pair.Key.Url == linked.Url &&
                pair.Value.Text != null).Key;
            if (original != null) return (original, linked);
        }
        return (file, generated with { Ignored = linked.Ignored });
    }

    private async Task<bool> OpenLinkedSource(DeveloperSourceLocation source, InspectorTool panel, string? frameId = null)
    {
        var document = Target.InspectorDocument;
        if (sourceFiles.Length == 0) await RefreshSources();
        if (!CurrentDocument(document) || tool != panel || !Target.CanUseInspector ||
            LinkedSource(source, frameId, panel == InspectorTool.Performance) is not { } target) return false;
        ShowTool(InspectorTool.Sources);
        HideCopies();
        if (editingSnippet != null) CloseSnippet();
        sourceText.Focus();
        await OpenAtLocation(target.File, target.Location.Line, target.Location.Column);
        return CurrentDocument(document) && selectedSource == target.File;
    }

    private void RememberSourcePosition()
    {
        if (currentFile is not { } tab || sourceText.Text.Length == 0) return;
        tab.Start = OriginalOffset(sourceText.SelectionStart);
        tab.Length = Math.Max(0, OriginalOffset(sourceText.SelectionStart + sourceText.SelectionLength) - tab.Start);
        tab.X = sourceText.HorizontalOffset;
        tab.Y = sourceText.VerticalOffset;
    }

    private void ResetSourceTabs()
    {
        RememberSourcePosition();
        currentFile = null;
        formattedSource = null;
        prettyButton.IsEnabled = false;
        sourceTabs.Children.Clear();
        quickBox.Visibility = Visibility.Collapsed;
        quickList.ItemsSource = null;
        outlineText = null;
        outline = [];
        quickRevision++;
    }

    private void SyncSourceTabs()
    {
        if (sourceFrames.FirstOrDefault()?.Url != tabsDocument) openFiles.Clear();
        tabsDocument = sourceFrames.FirstOrDefault()?.Url;
        foreach (var tab in openFiles.ToArray())
        {
            if (sourceItems.ContainsKey(tab.File)) continue;
            if (tab.File.ScriptId is null &&
                sourceFiles.FirstOrDefault(file => file.Url == tab.File.Url && file.FrameId == tab.File.FrameId) is { } updated)
                tab.File = updated;
            else openFiles.Remove(tab);
        }
        RenderSourceTabs();
        RefreshQuickOpen();
    }

    private void ActivateSourceTab(SourceFile file)
    {
        RememberSourcePosition();
        currentFile = openFiles.Find(tab => file.ScriptId is null && tab.File.ScriptId is null
            ? tab.File.Url == file.Url : tab.File == file);
        if (currentFile is null) openFiles.Add(currentFile = new OpenFile(file));
        currentFile.File = file;
        formattedSource = null;
        prettyButton.IsEnabled = false;
        RenderSourceTabs();
    }

    private void RenderSourceTabs()
    {
        sourceTabs.Children.Clear();
        foreach (var tab in openFiles)
        {
            var name = SourceName(tab.File.Url);
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            var select = Design.Button(name, name, () => SelectSourceItem(tab.File), tab == currentFile ? "Wash" : null);
            select.ToolTip = tab.File.Url;
            var close = Design.Button("×", "Close " + name, () => CloseSourceTab(tab));
            close.Padding = new Thickness(4, 0, 4, 0);
            row.Children.Add(select);
            row.Children.Add(close);
            row.PreviewMouseDown += (_, args) =>
            {
                if (args.ChangedButton != MouseButton.Middle) return;
                args.Handled = true;
                CloseSourceTab(tab);
            };
            var menu = new ContextMenu();
            void Action(string title, Action run)
            {
                var item = new MenuItem { Header = title };
                item.Click += (_, _) => run();
                menu.Items.Add(item);
            }
            Action("Close", () => CloseSourceTab(tab));
            Action("Close others", () => CloseSourceTabs(openFiles.Where(item => item != tab)));
            Action("Close to the right", () => CloseSourceTabs(openFiles.Skip(openFiles.IndexOf(tab) + 1)));
            Action("Close all", () => CloseSourceTabs(openFiles));
            row.ContextMenu = menu;
            sourceTabs.Children.Add(row);
            if (tab == currentFile) row.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => row.BringIntoView());
        }
    }

    private void CloseSourceTab(OpenFile tab) => CloseSourceTabs([tab]);

    private void CloseSourceTabs(IEnumerable<OpenFile> tabs)
    {
        var index = currentFile is null ? 0 : openFiles.IndexOf(currentFile);
        var removed = tabs.ToHashSet();
        openFiles.RemoveAll(removed.Contains);
        if (currentFile is not null && removed.Contains(currentFile))
        {
            if (selectedSource is { } selected && sourceItems.TryGetValue(selected, out var item)) item.IsSelected = false;
            currentFile = null;
            selectedSource = null;
            formattedSource = null;
            sourceTextRevision++;
            sourceText.Clear();
            sourceStatus.Text = "Select a file to view its source.";
            prettyButton.IsEnabled = false;
            CloseConditionEditor();
            if (openFiles.Count != 0) SelectSourceItem(openFiles[Math.Clamp(index, 0, openFiles.Count - 1)].File);
        }
        RenderSourceTabs();
    }

    private async Task ToggleFormatting()
    {
        if (currentFile is not { } tab || sourceText.Text.Length == 0) return;
        var revision = ++sourceTextRevision;
        var selection = OriginalOffset(sourceText.SelectionStart);
        var end = OriginalOffset(sourceText.SelectionStart + sourceText.SelectionLength);
        prettyButton.IsEnabled = false;
        try
        {
            if (formattedSource is not null)
            {
                formattedSource = null;
            }
            else
            {
                var result = await Task.Run(() => new DeveloperSourcesFormatting(originalSourceText, tab.File.Language));
                if (dead || revision != sourceTextRevision) return;
                formattedSource = result;
            }
            foldedSourceLines.Clear();
            sourceProjection = DeveloperSourcesFoldProjection.Create(formattedSource?.Text ?? originalSourceText,
                tab.File.Language, foldedSourceLines);
            sourceText.Text = sourceProjection.Text;
            lineNumbers.SetFoldLines(inspectorOwner.Prefs.InspectorFoldQuickSource
                ? sourceProjection.Folds.Select(item => SourceLineForFormattedOffset(item.Start)) : []);
            tab.Pretty = formattedSource is not null;
            UpdateSourceMarkers();
            UpdateFormatButton();
            sourceText.UpdateLayout();
            RevealSourceMatch(selection, Math.Max(0, end - selection));
            if (sourceSearchAll.IsChecked != true && sourceQuery.Text.Length > 0) FindInOpenSource(false, true);
            RefreshQuickOpen();
        }
        catch (InvalidOperationException)
        {
            if (!dead && revision == sourceTextRevision)
            {
                sourceStatus.Text = "Formatted source exceeds the preview limit.";
                UpdateFormatButton();
            }
        }
    }

    private void UpdateFormatButton()
    {
        copyButton.IsEnabled = currentFile is { Truncated: false };
        prettyButton.IsEnabled = sourceText.Text.Length > 0;
        prettyButton.Content = formattedSource is null ? "{ }" : "Raw";
        prettyButton.ToolTip = formattedSource is null ? "Pretty-print source" : "Show original source";
    }
}
