using Microsoft.Win32;
using Microsoft.Web.WebView2.Core;
using System.Text;
using System.Text.Json;
using System.Windows.Automation;

namespace Search.Windows;

internal sealed partial class InspectorView
{
    // Copies are local by default. Only drafts made with Override content
    // have a target resource. Workspace copies never have a target.
    private sealed class SourceCopy(string name, string text)
    {
        internal readonly string Name = name;
        internal string Text = text;
        internal string Saved = text;
        internal string? Destination;
        internal DateTime Written;
        internal DeveloperSourcesWorkspace? Workspace;
        internal DeveloperSourcesWorkspace.Document? Opened;
        internal DeveloperSourceOverride? Resource;
        internal string? Applied;
        internal bool Enabled;
        internal string HeaderDraft = "", SavedHeaders = "";
        internal List<DeveloperSourceOverride.Header> AppliedHeaders = [];
        internal bool Dirty => Text != Saved || HeaderDraft != SavedHeaders;
        public override string ToString() => Name;
    }

    // Each inspector has its own grants. No path is persisted, passed to a
    // renderer or read on behalf of a page. The menu exposes disk matches
    // separately so callers can always inspect the bytes actually delivered.
    private readonly List<DeveloperSourcesWorkspace> workspaces = [];
    private string? WorkspaceOrigin => DeveloperSourcesWorkspace.WebOrigin(sourceFrames.FirstOrDefault()?.Url);
    internal Func<string, string?> ChooseWorkspace { get; set; } = null!;
    private bool scanningWorkspace;

    private Button BuildWorkspaceButton()
    {
        ChooseWorkspace = origin =>
        {
            var picker = new OpenFolderDialog { Title = "Add folder to workspace for " + origin };
            return picker.ShowDialog(Window.GetWindow(this)) == true ? picker.FolderName : null;
        };
        var button = Design.Button("Workspace", "Map local project files to this page", () => { });
        AutomationProperties.SetAutomationId(button, "WebInspectorWorkspace");
        button.Click += (_, _) =>
        {
            var menu = new ContextMenu { PlacementTarget = button };
            void Add(string title, string id, Action? action = null, string? tooltip = null)
            {
                var item = new MenuItem { Header = title.Replace("_", "__"), ToolTip = tooltip, IsEnabled = action != null };
                AutomationProperties.SetAutomationId(item, "WebInspectorWorkspace" + id);
                if (action != null) item.Click += (_, _) => action();
                menu.Items.Add(item);
            }
            if (WorkspaceOrigin is not { } origin) Add("Only HTTP and HTTPS pages can have a workspace.", "Unavailable");
            else if (scanningWorkspace) Add("Scanning workspace…", "Scanning");
            else
            {
                Add(origin + " · This inspector only", "Origin");
                Add("Add folder to workspace…", "Add", () =>
                {
                    if (WorkspaceOrigin == origin && ChooseWorkspace(origin) is { } path)
                        _ = ScanWorkspace(path, origin);
                });
                foreach (var folder in workspaces.Where(entry => entry.Origin == origin))
                {
                    menu.Items.Add(new Separator());
                    Add(folder.Folder + (folder.Limited ? " · First 50,000 entries" : ""), "Folder");
                    Add("Refresh folder", "Refresh", () => _ = ScanWorkspace(folder.Folder, origin));
                    Add("Remove folder from workspace", "Remove", () =>
                    {
                        DetachWorkspace(folder);
                        RenderSourceTree();
                        sourceStatus.Text = "Folder removed. Files on disk are unchanged.";
                    });
                    var seen = new HashSet<string>();
                    foreach (var file in AllSources.OrderByDescending(file => file == selectedSource))
                    {
                        if (WorkspaceMatch(file, folder) is not { } path || !seen.Add(path)) continue;
                        Add("Edit " + path, "File", () => _ = OpenWorkspace(folder, path), file.Url);
                        if (seen.Count == 100) { Add("Select a page file to list its match first.", "More"); break; }
                    }
                    if (seen.Count == 0) Add("No matching page files", "Empty");
                }
            }
            button.ContextMenu = menu;
            menu.IsOpen = true;
        };
        return button;
    }

    private string? WorkspaceMatch(SourceFile file, DeveloperSourcesWorkspace folder)
    {
        if (sourceFrames.FirstOrDefault() is not { } frame || file.FrameId != frame.Id ||
            folder.Origin != DeveloperSourcesWorkspace.WebOrigin(frame.Url)) return null;
        var mapped = authored.TryGetValue(file, out var original);
        if (mapped && DeveloperSourcesWorkspace.WebOrigin(original.Parent.Url) != folder.Origin) return null;
        return folder.Match(file.Url, mapped);
    }

    private void DetachWorkspace(DeveloperSourcesWorkspace folder)
    {
        workspaces.Remove(folder);
        foreach (var copy in sourceCopies.Where(copy => copy.Workspace == folder))
        {
            copy.Workspace = null;
            copy.Opened = null;
            copy.Destination = null;
        }
        if (EditingCopy) UpdateCopyStatus();
    }

    private async Task ScanWorkspace(string path, string origin)
    {
        if (scanningWorkspace || savingCopies || dead || WorkspaceOrigin != origin) return;
        scanningWorkspace = true;
        sourceStatus.Text = "Scanning workspace…";
        try
        {
            var folder = await Task.Run(() => DeveloperSourcesWorkspace.Scan(path, origin));
            if (dead || WorkspaceOrigin != origin) return;
            var previous = workspaces.FirstOrDefault(item => item.Origin == origin &&
                string.Equals(item.Folder, folder.Folder, StringComparison.OrdinalIgnoreCase));
            if (previous != null)
            {
                workspaces.Remove(previous);
                foreach (var copy in sourceCopies.Where(copy => copy.Workspace == previous)) copy.Workspace = folder;
            }
            workspaces.Add(folder);
            RenderSourceTree();
            sourceStatus.Text = "Workspace ready. Choose Workspace to edit matching files on disk.";
        }
        catch (Exception error) when (error is IOException or ArgumentException or UnauthorizedAccessException or NotSupportedException)
        { sourceStatus.Text = "Unable to scan this workspace. Choose a readable local folder without links."; }
        finally { scanningWorkspace = false; }
    }

    private async Task OpenWorkspace(DeveloperSourcesWorkspace folder, string path)
    {
        if (dead || WorkspaceOrigin != folder.Origin || !workspaces.Contains(folder)) return;
        try
        {
            var opened = await Task.Run(() => folder.Read(path));
            if (dead || WorkspaceOrigin != folder.Origin || !workspaces.Contains(folder) || savingCopies) return;
            var copy = sourceCopies.FirstOrDefault(item => item.Workspace == folder && item.Opened?.RelativePath == path);
            if (copy == null)
            {
                copy = new SourceCopy("Workspace · " + path, opened.Text)
                {
                    Destination = Path.Combine(folder.Folder, path.Replace('/', Path.DirectorySeparatorChar)),
                    Workspace = folder, Opened = opened
                };
                sourceCopies.Add(copy);
                copyNames.Items.Add(copy);
            }
            else if (!copy.Dirty)
            {
                copy.Opened = opened;
                copy.Text = copy.Saved = opened.Text;
                if (ActiveCopy == copy) copyNames.SelectedIndex = -1;
            }
            copyNames.SelectedItem = copy;
            ShowCopies();
            if (copy.Dirty && copy.Opened != opened)
                UpdateCopyStatus("Disk changed. Close this edit and reopen the workspace file to load it.");
        }
        catch (Exception error) when (error is IOException or ArgumentException or UnauthorizedAccessException or NotSupportedException)
        { sourceStatus.Text = "Could not read the file. Choose a UTF-8 file up to 512 KiB or refresh the workspace."; }
    }

    private readonly CheckBox overrideToggle = Design.Tick("Enable override", false);
    private readonly TextBox overrideHeaders = new()
    {
        AcceptsReturn = true, MinLines = 1, MaxLines = 4, MaxLength = 8192,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Visibility = Visibility.Collapsed
    };
    private readonly TextBlock overrideLabel = Design.Text("", "Ink", 12);
    private readonly DockPanel overrideBar = new() { Visibility = Visibility.Collapsed };
    private bool syncingOverrides, listeningForOverrides, overriding;
    private Button overridesButton = null!;

    private Button BuildOverridesButton()
    {
        overridesButton = Design.Button("Overrides", "Edit a script or stylesheet response in this inspector", ShowOverrides);
        AutomationProperties.SetAutomationId(overridesButton, "WebInspectorOverrides");
        return overridesButton;
    }

    private DeveloperSourceOverride? SelectedOverride()
    {
        if (!copyButton.IsEnabled || selectedSource is not { } file || sourceFrames.FirstOrDefault() is not { } frame ||
            frame.Id != file.FrameId || !sourceFiles.Contains(file) || currentFile?.File != file) return null;
        return DeveloperSourceOverride.Create(frame.Url, file.Url, file.Language);
    }

    private void ShowOverrides()
    {
        var menu = new ContextMenu { PlacementTarget = overridesButton };
        void Add(string label, string id, Action? open, string? tooltip = null)
        {
            var item = new MenuItem { Header = label.Replace("_", "__"), ToolTip = tooltip, IsEnabled = open != null };
            AutomationProperties.SetAutomationId(item, "WebInspectorOverrides" + id);
            if (open != null) item.Click += (_, _) => open();
            menu.Items.Add(item);
        }
        if (SelectedOverride() is { } resource)
            Add("Override content · " + SourceName(resource.Url), "Add", () => EditOverride(resource), resource.Url);
        else Add("Select a same-origin script or stylesheet.", "Unavailable", null);
        foreach (var copy in sourceCopies.Where(item => item.Resource != null))
        {
            var entry = copy.Resource!;
            var state = copy.Enabled ? "On" : copy.Applied == null ? "Draft" : "Off";
            Add($"{state} · {copy.Name}", "File", () => { copyNames.SelectedItem = copy; ShowCopies(); }, entry.Url);
        }
        overridesButton.ContextMenu = menu;
        menu.IsOpen = true;
    }

    private void EditOverride(DeveloperSourceOverride entry)
    {
        if (dead || SelectedOverride()?.Url != entry.Url || WorkspaceOrigin != entry.Origin || savingCopies) return;
        var copy = sourceCopies.FirstOrDefault(item => item.Resource?.Url == entry.Url &&
            item.Resource.ResourceType == entry.ResourceType);
        if (copy == null)
        {
            if (sourceCopies.Count(item => item.Resource != null) >= 16)
            {
                sourceStatus.Text = "Close an override before adding another. This inspector supports up to 16.";
                return;
            }
            copy = new SourceCopy("Override · " + SourceName(entry.Url), originalSourceText)
                { Resource = entry };
            sourceCopies.Add(copy);
            copyNames.Items.Add(copy);
        }
        copyNames.SelectedItem = copy;
        ShowCopies();
    }

    private void BuildOverrideBar()
    {
        DockPanel.SetDock(overrideBar, Dock.Top);
        AutomationProperties.SetAutomationId(overrideToggle, "WebInspectorOverrideEnabled");
        overrideToggle.Click += async (_, _) =>
        {
            if (ActiveCopy is not { Resource: { } entry, Applied: not null } copy) return;
            copy.Enabled = overrideToggle.IsChecked == true && WorkspaceOrigin == entry.Origin;
            var ok = await SyncOverrides();
            UpdateCopyStatus(ok ? "Reload to use the selected override setting." : "Overrides unavailable for this page.");
        };
        overrideBar.Children.Add(overrideToggle);
        overrideLabel.Margin = new Thickness(8, 3, 0, 3);
        overrideLabel.TextTrimming = TextTrimming.CharacterEllipsis;
        AutomationProperties.SetAutomationId(overrideLabel, "WebInspectorOverrideAddress");
        overrideBar.Children.Add(overrideLabel);
        var headers = Design.Button("Headers", "Edit response metadata for this override", () =>
        {
            overrideHeaders.Visibility = overrideHeaders.IsVisible ? Visibility.Collapsed : Visibility.Visible;
            if (overrideHeaders.IsVisible) overrideHeaders.Focus();
        });
        AutomationProperties.SetAutomationId(headers, "WebInspectorOverrideHeadersButton");
        overrideBar.Children.Insert(1, headers);
        copyPane.Children.Add(overrideBar);
        SetEntry(overrideHeaders, "WebInspectorOverrideHeaders", "Response header overrides");
        overrideHeaders.ToolTip = "One name: value per line. Supports X-Debug-*, Content-Language and Server-Timing. Save to apply.";
        overrideHeaders.TextChanged += (_, _) =>
        {
            if (ActiveCopy is not { Resource: not null } copy) return;
            copy.HeaderDraft = overrideHeaders.Text;
            UpdateCopyStatus();
        };
        DockPanel.SetDock(overrideHeaders, Dock.Top);
        copyPane.Children.Add(overrideHeaders);
    }

    private void ShowOverrideStatus()
    {
        var copy = ActiveCopy;
        overrideBar.Visibility = copy?.Resource == null ? Visibility.Collapsed : Visibility.Visible;
        if (copy?.Resource is not { } resource) return;
        overrideLabel.ToolTip = overrideLabel.Text = resource.Url;
        overrideToggle.IsChecked = copy.Enabled;
        overrideToggle.IsEnabled = !syncingOverrides && copy.Applied != null &&
            (copy.Enabled || WorkspaceOrigin == resource.Origin);
    }

    private async Task<bool> SaveOverride(SourceCopy copy, DeveloperSourceOverride resource)
    {
        if (WorkspaceOrigin != resource.Origin || DeveloperSourcesWorkspace.WebOrigin(Target.Source?.AbsoluteUri) != resource.Origin ||
            !Target.CanUseInspector)
        {
            UpdateCopyStatus("Return to " + resource.Origin + " to enable this override.");
            return false;
        }
        if (Encoding.UTF8.GetByteCount(copy.Text) > SourceTextLimit || copy.Text.Contains('\0'))
        {
            UpdateCopyStatus("Overrides must be UTF-8 text up to 512 KiB.");
            return false;
        }
        if (DeveloperSourceOverride.ParseMetadata(copy.HeaderDraft) is not { } metadata)
        {
            UpdateCopyStatus("Use up to 32 ASCII name: value lines for X-Debug-*, Content-Language or Server-Timing.");
            return false;
        }
        var previousHeaders = copy.AppliedHeaders;
        copy.AppliedHeaders = metadata;
        var previous = copy.Applied;
        copy.Applied = copy.Text;
        copy.Enabled = true;
        if (!await SyncOverrides())
        {
            copy.AppliedHeaders = previousHeaders;
            copy.Applied = previous;
            copy.Enabled = false;
            UpdateCopyStatus("Overrides unavailable for this page. The draft stays open.");
            return false;
        }
        copy.SavedHeaders = copy.HeaderDraft;
        copy.Saved = copy.Applied;
        return true;
    }

    private async Task<bool> SyncOverrides()
    {
        if (dead || inspectedCore is not { } core || syncingOverrides) return false;
        syncingOverrides = true;
        copyPane.IsEnabled = false;
        try
        {
            var patterns = sourceCopies.Where(copy => copy.Enabled && copy.Resource != null)
                .Select(copy => new { urlPattern = copy.Resource!.Pattern, resourceType = copy.Resource.ResourceType,
                    requestStage = "Response" }).ToArray();
            if (patterns.Length == 0)
            {
                if (overriding && !await Target.ApplyInspectorProtocolSetting(this, core, "Fetch.disable", new { }))
                    throw new InvalidOperationException();
                overriding = false;
            }
            else
            {
                if (!listeningForOverrides)
                {
                    var before = subscriptions.Count;
                    Subscribe("Fetch.requestPaused", message => _ = ReplyToOverride(core, message.Clone()));
                    listeningForOverrides = subscriptions.Count != before;
                    if (!listeningForOverrides) throw new InvalidOperationException();
                }
                overriding = true;
                if (!await Target.ApplyInspectorProtocolSetting(this, core, "Fetch.enable", new { patterns }))
                    throw new InvalidOperationException();
            }
            return !dead;
        }
        catch (Exception error) when (InspectorProtocol.Unavailable(error))
        {
            foreach (var copy in sourceCopies) copy.Enabled = false;
            StopOverrides();
            return false;
        }
        finally
        {
            syncingOverrides = false;
            copyPane.IsEnabled = !savingCopies;
            overridesButton.Content = overriding ? $"Overrides ({sourceCopies.Count(copy => copy.Enabled)})" : "Overrides";
            ShowOverrideStatus();
        }
    }

    private void StopOverrides()
    {
        if (!overriding || inspectedCore is not { } core) return;
        overriding = false;
        _ = Target.ApplyInspectorProtocolSetting(this, core, "Fetch.disable", new { }, closing: true);
    }

    private async Task ReplyToOverride(CoreWebView2 core, JsonElement message)
    {
        if (!message.TryGetProperty("requestId", out var id) || id.GetString() is not { } requestId) return;
        var fulfilled = false;
        try
        {
            if (!overriding || dead || !Target.CanUseInspector) return;
            var document = Target.InspectorDocument;
            var tree = await InspectorProtocol.Call(core, "Page.getFrameTree").WaitAsync(TimeSpan.FromSeconds(2));
            if (!CurrentDocument(document) || !overriding || !Target.CanUseInspector) return;
            var frame = tree.GetProperty("frameTree").GetProperty("frame");
            var origin = DeveloperSourcesWorkspace.WebOrigin(core.Source);
            foreach (var copy in sourceCopies)
            {
                if (!copy.Enabled || copy.Applied == null || copy.Resource is not { } resource ||
                    resource.Origin != origin || !resource.Matches(message, frame) || resource.Headers(message) is not { } headers) continue;
                var body = Convert.ToBase64String(Encoding.UTF8.GetBytes(copy.Applied));
                DeveloperSourceOverride.MergeMetadata(headers, copy.AppliedHeaders);
                var modifiedHeaders = copy.AppliedHeaders.Count > 0;
                var responseHeaders = headers.Select(header => new { name = header.Name, value = header.Value }).ToArray();
                await InspectorProtocol.Call(core, "Fetch.fulfillRequest", new { requestId, responseCode = 200, responseHeaders, body });
                fulfilled = true;
                if (CurrentDocument(document) && message.TryGetProperty("networkId", out var networkId) &&
                    networkId.GetString() is { } key)
                {
                    networkLog.MarkOverride(key, resource.Url, modifiedHeaders);
                    RefreshNetworkSoon();
                }
                return;
            }
        }
        catch (Exception error) when (InspectorProtocol.Unavailable(error) || error is TimeoutException) { }
        finally
        {
            if (!fulfilled && !dead)
            {
                try { await InspectorProtocol.Call(core, "Fetch.continueRequest", new { requestId }); }
                catch (Exception error) when (InspectorProtocol.Unavailable(error)) { }
            }
        }
    }

    private readonly List<SourceCopy> sourceCopies = [];
    private readonly DockPanel copyPane = new() { Visibility = Visibility.Collapsed };
    private readonly SourceCodeTextBox copyEditor = new()
    {
        AcceptsReturn = true, AcceptsTab = true, MaxLength = SourceTextLimit * 2,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Auto
    };
    private readonly ComboBox copyNames = new() { MinWidth = 100, MaxWidth = 300 };
    private readonly TextBlock copyStatus = Design.Text("", "Muted", 12);
    private Button copyButton = null!;
    private bool savingCopies;
    private SourceCopy? ActiveCopy => copyNames.SelectedItem as SourceCopy;
    private bool EditingCopy => copyPane.Visibility == Visibility.Visible;
    internal Func<string, string?> ChooseSourceDestination { get; set; } = null!;

    private void BuildCopyEditor(Grid layer)
    {
        layer.Children.Add(copyPane);
        Design.Use(copyPane, Panel.BackgroundProperty, "Ground");
        var bar = new WrapPanel();
        DockPanel.SetDock(bar, Dock.Top);
        copyPane.Children.Add(bar);
        var back = Design.Button("Files", "Return to source files", () => { HideCopies(); FocusSources(); });
        AutomationProperties.SetAutomationId(back, "WebInspectorSourceCopyBack");
        bar.Children.Add(back);
        AutomationProperties.SetAutomationId(copyNames, "WebInspectorSourceCopies");
        AutomationProperties.SetName(copyNames, "Local source copies");
        copyNames.SelectionChanged += (_, _) =>
        {
            if (ActiveCopy is not { } copy) return;
            overrideHeaders.Visibility = Visibility.Collapsed;
            overrideHeaders.IsUndoEnabled = false;
            overrideHeaders.Text = copy.HeaderDraft;
            overrideHeaders.IsUndoEnabled = true;
            copyEditor.IsUndoEnabled = false;
            copyEditor.Text = copy.Text;
            copyEditor.IsUndoEnabled = true;
            copyEditor.ScrollToHome();
            UpdateCopyStatus();
        };
        bar.Children.Add(copyNames);
        bar.Children.Add(Design.Button("Save", "Save selected copy", () => _ = SaveCopies(false)));
        bar.Children.Add(Design.Button("Save all", "Save all edited copies", () => _ = SaveCopies(true)));
        var close = Design.Button("Close copy", "Remove this copy and any associated override", CloseCopy);
        AutomationProperties.SetAutomationId(close, "WebInspectorSourceCopyClose");
        bar.Children.Add(close);
        BuildOverrideBar();
        copyStatus.TextTrimming = TextTrimming.CharacterEllipsis;
        AutomationProperties.SetAutomationId(copyStatus, "WebInspectorSourceCopyStatus");
        DockPanel.SetDock(copyStatus, Dock.Bottom);
        copyPane.Children.Add(copyStatus);
        StyleList(copyEditor, "WebInspectorSourceCopyText", "Edit a local copy");
        copyEditor.FontFamily = ChromeFonts.Mono;
        copyEditor.TextChanged += (_, _) =>
        {
            if (ActiveCopy is not { } copy) return;
            copy.Text = copyEditor.Text;
            UpdateCopyStatus();
        };
        BuildCopyCommands(bar);
        ChooseSourceDestination = name =>
        {
            var picker = new SaveFileDialog
            {
                Title = "Save copy of " + name, Filter = "Text file|*.txt|All files|*.*", DefaultExt = ".txt",
                FileName = "Source.txt", OverwritePrompt = true
            };
            return picker.ShowDialog(Window.GetWindow(this)) == true ? picker.FileName : null;
        };
    }

    private static readonly (string Title, string Text)[] SourceIndentations =
        [("2 spaces", "  "), ("4 spaces", "    "), ("8 spaces", "        "), ("Tab character", "\t")];
    private bool detectSourceIndentation = true;
    private int sourceIndentation = 1;

    private void SetSourceTabFocus(bool value)
    {
        copyEditor.AcceptsTab = !value;
        Target.RememberInspectorPresentation(prefs => prefs.InspectorSourceTabMovesFocus = value);
    }

    private void SetDetectSourceIndentation(bool value)
    {
        detectSourceIndentation = value;
        Target.RememberInspectorPresentation(prefs => prefs.InspectorDetectSourceIndentation = value);
    }

    private void SetSourceIndentation(int index)
    {
        sourceIndentation = index;
        Target.RememberInspectorPresentation(prefs => prefs.InspectorSourceIndentation = SourceIndentations[index].Text);
    }

    private void ApplySourceEditingPreferences(Preferences prefs)
    {
        copyEditor.AcceptsTab = !prefs.InspectorSourceTabMovesFocus;
        detectSourceIndentation = prefs.InspectorDetectSourceIndentation;
        var index = Array.FindIndex(SourceIndentations, item => item.Text == prefs.InspectorSourceIndentation);
        sourceIndentation = index < 0 ? 1 : index;
    }

    private readonly HashSet<int> extraCarets = [];
    private bool insertingAtCarets;

    private void BuildCopyCommands(Panel bar)
    {
        var commands = Design.Button("Editor", "Editor commands and indentation", () => { });
        var menu = new ContextMenu { PlacementTarget = commands };
        commands.Click += (_, _) => menu.IsOpen = true;
        bar.Children.Add(commands);
        var comment = new MenuItem { Header = "Toggle comment", InputGestureText = "Ctrl+/" };
        var detect = new MenuItem { Header = "Detect indentation", IsCheckable = true, IsChecked = true };
        var tabFocus = new MenuItem { Header = "Tab moves focus", IsCheckable = true };
        var indentation = new MenuItem { Header = "Default indentation" };
        for (var index = 0; index < SourceIndentations.Length; index++)
        {
            var choiceIndex = index;
            var choice = new MenuItem { Header = SourceIndentations[index].Title, IsCheckable = true };
            choice.Click += (_, _) => SetSourceIndentation(choiceIndex);
            indentation.Items.Add(choice);
        }
        menu.Opened += (_, _) =>
        {
            detect.IsChecked = detectSourceIndentation;
            tabFocus.IsChecked = !copyEditor.AcceptsTab;
            for (var index = 0; index < indentation.Items.Count; index++)
                ((MenuItem)indentation.Items[index]).IsChecked = index == sourceIndentation;
        };
        detect.Click += (_, _) => SetDetectSourceIndentation(detect.IsChecked);
        tabFocus.Click += (_, _) => SetSourceTabFocus(tabFocus.IsChecked);
        menu.Items.Add(comment);
        menu.Items.Add(detect);
        menu.Items.Add(indentation);
        menu.Items.Add(tabFocus);
        var overlay = new SourceOverlay(draw =>
        {
            foreach (var offset in extraCarets)
            {
                var rect = copyEditor.GetRectFromCharacterIndex(offset);
                if (!rect.IsEmpty) draw.DrawRectangle(copyEditor.Foreground, null, new Rect(rect.X, rect.Y, 1.5, rect.Height));
            }
        });
        comment.Click += (_, _) => Comment();
        copyPane.Children.Add(new Grid { Children = { copyEditor, overlay } });
        copyEditor.ToolTip = "Alt+click adds or removes an insertion point. Click normally to clear extra carets.";
        copyEditor.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler((_, _) => overlay.InvalidateVisual()));
        copyEditor.SelectionChanged += (_, _) => ClearCarets();
        copyEditor.TextChanged += (_, _) => { ClearCarets(); overlay.InvalidateVisual(); };
        copyEditor.IsVisibleChanged += (_, _) => ClearCarets();
        copyNames.SelectionChanged += (_, _) => ClearCarets();
        copyEditor.PreviewMouseLeftButtonDown += (_, args) =>
        {
            if (Keyboard.Modifiers != ModifierKeys.Alt || copyEditor.SelectionLength != 0) { ClearCarets(); return; }
            var at = copyEditor.GetCharacterIndexFromPoint(args.GetPosition(copyEditor), true);
            if (at < 0 || at == copyEditor.CaretIndex) return;
            args.Handled = true;
            copyEditor.Focus();
            if (!extraCarets.Remove(at) && extraCarets.Count < 64) extraCarets.Add(at);
            overlay.InvalidateVisual();
        };
        copyEditor.PreviewTextInput += (_, args) =>
        {
            if (extraCarets.Count == 0 || args.Text.Length == 0 || args.Text.Any(char.IsControl)) return;
            args.Handled = true;
            InsertAtSourceCarets(args.Text);
        };
        copyEditor.PreviewKeyDown += (_, args) =>
        {
            if (args.Key == Key.OemQuestion && Keyboard.Modifiers == ModifierKeys.Control)
            {
                args.Handled = true;
                Comment();
            }
            else if (args.Key == Key.Tab && Keyboard.Modifiers == ModifierKeys.None &&
                     copyEditor.AcceptsTab && copyEditor.SelectionLength == 0)
            {
                args.Handled = true;
                var text = copyEditor.Text;
                var fallback = SourceIndentations[sourceIndentation].Text;
                var unit = detectSourceIndentation ? DeveloperSourcesFormatting.Indentation(text, fallback) : fallback;
                var column = copyEditor.CaretIndex - (text.AsSpan(0, copyEditor.CaretIndex).LastIndexOf('\n') + 1);
                InsertAtSourceCarets(unit == "\t" ? unit : unit[(column % unit.Length)..]);
            }
        };

        void ClearCarets()
        {
            if (insertingAtCarets || extraCarets.Count == 0) return;
            extraCarets.Clear();
            overlay.InvalidateVisual();
        }

        void Comment()
        {
            ClearCarets();
            var text = copyEditor.Text;
            var start = copyEditor.SelectionStart;
            var end = start + copyEditor.SelectionLength;
            if (end > start && text[end - 1] == '\n') end--;
            start = text.AsSpan(0, start).LastIndexOf('\n') + 1;
            var stop = text.IndexOf('\n', end);
            end = stop < 0 ? text.Length : stop;
            if (end > start && text[end - 1] == '\r') end--;
            var name = (ActiveCopy?.Name ?? "").Split('?', '#')[0].ToLowerInvariant();
            var language = name.EndsWith(".css") ? "css" : name.EndsWith(".html") || name.EndsWith(".htm") ? "html" : "js";
            var edited = DeveloperSourcesFormatting.ToggleComment(text[start..end], language);
            if (text.Length + edited.Length - (end - start) > copyEditor.MaxLength) return;
            copyEditor.Select(start, end - start);
            copyEditor.SelectedText = edited;
            copyEditor.Select(start, edited.Length);
            copyEditor.Focus();
        }
    }

    private void InsertAtSourceCarets(string value)
    {
        var primary = copyEditor.CaretIndex;
        var points = extraCarets.Append(primary).Distinct().Order().ToArray();
        if ((long)value.Length * points.Length + copyEditor.Text.Length > copyEditor.MaxLength) return;
        insertingAtCarets = true;
        try
        {
            using (copyEditor.DeclareChangeBlock())
            {
                for (var i = points.Length - 1; i >= 0; i--)
                {
                    copyEditor.Select(points[i], 0);
                    copyEditor.SelectedText = value;
                }
                extraCarets.Clear();
                for (var i = 0; i < points.Length; i++)
                {
                    var next = points[i] + (i + 1) * value.Length;
                    if (points[i] == primary) copyEditor.CaretIndex = next;
                    else extraCarets.Add(next);
                }
            }
        }
        finally { insertingAtCarets = false; }
    }

    private void EditSourceCopy()
    {
        if (copyButton.IsEnabled && currentFile is { } tab)
        {
            var copy = new SourceCopy(SourceName(tab.File.Url), originalSourceText);
            sourceCopies.Add(copy);
            copyNames.Items.Add(copy);
            copyNames.SelectedItem = copy;
        }
        ShowCopies();
    }

    private void ShowCopies()
    {
        if (sourceCopies.Count == 0) return;
        if (editingSnippet != null) CloseSnippet();
        ShowTool(InspectorTool.Sources);
        copyPane.Visibility = Visibility.Visible;
        if (ActiveCopy == null) copyNames.SelectedIndex = 0;
        UpdateCopyStatus();
        copyEditor.Focus();
    }

    private void HideCopies() => copyPane.Visibility = Visibility.Collapsed;

    private void UpdateCopyStatus(string? message = null)
    {
        ShowOverrideStatus();
        if (ActiveCopy?.Resource != null) message ??= ActiveCopy.Dirty || ActiveCopy.Applied == null
            ? "Save (Ctrl+S) to enable these edits in this tab. The page can read and run saved content."
            : ActiveCopy.Enabled ? "Override active in this tab. Reload to apply. Close copy to remove it."
                : "Override disabled. Reload to use the network response.";
        var pending = sourceCopies.Count(copy => copy.Dirty);
        copyStatus.Text = message ?? (pending > 0 ? $"{pending} unsaved · " : "") +
            (ActiveCopy?.Destination ?? "Local copy · Save before closing the inspector. Changes stay off the page.");
        copyStatus.ToolTip = copyStatus.Text;
    }

    private void CloseCopy()
    {
        if (ActiveCopy is not { } copy || savingCopies || syncingOverrides) return;
        if (copy.Dirty && MessageBox.Show(Window.GetWindow(this), "Discard the unsaved changes in this local copy?",
            "Sources", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        sourceCopies.Remove(copy);
        copyNames.Items.Remove(copy);
        if (copy.Enabled) _ = SyncOverrides();
        if (sourceCopies.Count > 0) copyNames.SelectedIndex = 0;
        else { copyEditor.Clear(); HideCopies(); FocusSources(); }
    }

    private async Task SaveCopies(bool all)
    {
        if (dead || savingCopies || syncingOverrides || sourceCopies.Count == 0) return;
        ShowCopies();
        if (ActiveCopy is not { } current) return;
        // A bulk disk save must never turn an override on.
        var pending = all ? sourceCopies.Where(copy => copy.Resource == null && copy.Dirty).ToArray() : [current];
        if (pending.Length == 0) { UpdateCopyStatus("No unsaved local copies. Save overrides individually."); return; }
        savingCopies = true;
        copyPane.IsEnabled = false;
        try
        {
            var saved = 0;
            foreach (var copy in pending)
            {
                if (dead) return;
                var path = copy.Destination;
                if (copy.Resource is { } resource)
                {
                    if (await SaveOverride(copy, resource))
                        UpdateCopyStatus("Override saved for this tab. Reload to apply. Close copy to remove it.");
                    return;
                }
                if (copy.Workspace is { } folder && copy.Opened is { } opened)
                {
                    if (WorkspaceOrigin != folder.Origin || !workspaces.Contains(folder))
                    {
                        UpdateCopyStatus("Return to " + folder.Origin + " to save this workspace file.");
                        return;
                    }
                    var edited = copy.Text;
                    try
                    {
                        copy.Opened = await Task.Run(() => folder.Save(opened, edited));
                    }
                    catch (IOException)
                    {
                        UpdateCopyStatus("Workspace file changed or unavailable. Check the disk file before saving.");
                        return;
                    }
                    copy.Saved = edited;
                    saved++;
                    continue;
                }
                if (path == null || !File.Exists(path) || File.GetLastWriteTimeUtc(path) != copy.Written)
                    path = ChooseSourceDestination(copy.Name);
                if (path == null || dead) { UpdateCopyStatus("Save cancelled. Unsaved copies remain open."); return; }
                if (sourceCopies.Any(other => other != copy && string.Equals(path, other.Destination, StringComparison.OrdinalIgnoreCase)))
                {
                    UpdateCopyStatus("Another copy uses this file. Choose a different destination.");
                    return;
                }
                var text = copy.Text;
                await File.WriteAllTextAsync(path, text);
                copy.Written = File.GetLastWriteTimeUtc(path);
                copy.Destination = path;
                copy.Saved = text;
                saved++;
            }
            var note = pending.Any(copy => copy.Workspace != null) ? " Reload after your server picks up workspace edits." : "";
            UpdateCopyStatus((saved == 1 ? "Saved " + pending[0].Destination : $"Saved {saved} local copies.") + note);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            UpdateCopyStatus("Could not save this copy. Unsaved changes remain open.");
        }
        finally
        {
            copyPane.IsEnabled = true;
            savingCopies = false;
        }
    }
}
