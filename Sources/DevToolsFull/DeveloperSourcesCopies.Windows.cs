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
        internal bool Dirty => Text != Saved;
        public override string ToString() => Name;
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
            UpdateCopyStatus(saved == 1 ? "Saved " + pending[0].Destination : $"Saved {saved} local copies.");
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
