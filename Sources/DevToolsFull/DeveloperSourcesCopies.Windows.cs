using Microsoft.Win32;
using System.Windows.Automation;

namespace Search.Windows;

internal sealed partial class InspectorView
{
    // A copy is kept in this inspector until closed. Its URL is a display
    // label only. Destinations always come from a native save dialog.
    private sealed class SourceCopy(string name, string text)
    {
        internal readonly string Name = name;
        internal string Text = text;
        internal string Saved = text;
        internal string? Destination;
        internal DateTime Written;
        internal DeveloperSourcesWorkspace? Workspace;
        internal DeveloperSourcesWorkspace.Document? Opened;
        internal bool Dirty => Text != Saved;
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

    private readonly List<SourceCopy> sourceCopies = [];
    private readonly DockPanel copyPane = new() { Visibility = Visibility.Collapsed };
    private readonly TextBox copyEditor = new()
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
            copyEditor.IsUndoEnabled = false;
            copyEditor.Text = copy.Text;
            copyEditor.IsUndoEnabled = true;
            copyEditor.ScrollToHome();
            UpdateCopyStatus();
        };
        bar.Children.Add(copyNames);
        bar.Children.Add(Design.Button("Save", "Save selected copy", () => _ = SaveCopies(false)));
        bar.Children.Add(Design.Button("Save all", "Save all edited copies", () => _ = SaveCopies(true)));
        bar.Children.Add(Design.Button("Close copy", "Remove this copy from the editor", CloseCopy));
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
        copyPane.Children.Add(copyEditor);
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

    private void EditSourceCopy()
    {
        if (copyButton.IsEnabled && currentFile is { } tab)
        {
            var copy = new SourceCopy(SourceName(tab.File.Url), sourceText.Text);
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
        var pending = sourceCopies.Count(copy => copy.Dirty);
        copyStatus.Text = message ?? (pending > 0 ? $"{pending} unsaved · " : "") +
            (ActiveCopy?.Destination ?? "Local copy · Save before closing the inspector. Changes stay off the page.");
        copyStatus.ToolTip = copyStatus.Text;
    }

    private void CloseCopy()
    {
        if (ActiveCopy is not { } copy || savingCopies) return;
        if (copy.Dirty && MessageBox.Show(Window.GetWindow(this), "Discard the unsaved changes in this local copy?",
            "Sources", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        sourceCopies.Remove(copy);
        copyNames.Items.Remove(copy);
        if (sourceCopies.Count > 0) copyNames.SelectedIndex = 0;
        else { copyEditor.Clear(); HideCopies(); FocusSources(); }
    }

    private async Task SaveCopies(bool all)
    {
        if (dead || savingCopies || sourceCopies.Count == 0) return;
        ShowCopies();
        if (ActiveCopy is not { } current) return;
        var pending = all ? sourceCopies.Where(copy => copy.Dirty).ToArray() : [current];
        if (pending.Length == 0) { UpdateCopyStatus("No unsaved changes."); return; }
        savingCopies = true;
        copyPane.IsEnabled = false;
        try
        {
            var saved = 0;
            foreach (var copy in pending)
            {
                if (dead) return;
                var path = copy.Destination;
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
