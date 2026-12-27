using System.Windows.Automation;
using Microsoft.Win32;

namespace Search.Windows;

internal sealed partial class BrowserWindow
{
    internal void ImportZenSession()
    {
        if (PrivateWindow || Transient) { app.RegularWindow(CurrentProfile).ImportZenSession(); return; }
        var profile = CurrentProfile;
        var space = browser.Space;
        var roaming = app.IsTest ? app.DataPath : Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var dialog = new ZenImportDialog(this, roaming);
        if (dialog.ShowDialog() != true || dialog.Preview is not { } preview || closed) return;
        if (profile != CurrentProfile || space != browser.Space)
        {
            Status("The selected space changed during import. Open the Zen import again.");
            return;
        }
        var result = LandImport(() => ImportZen.Bring(preview, dialog.BringSpaces, dialog.BringTabs, browser.Session,
            app.OtherSpaces(this), app.Library, Prefs));
        static string Count(int n, string noun) => n == 1 ? $"1 {noun}" : $"{n:N0} {noun}s";
        Status(result.Spaces + result.Pins + result.Tabs == 0 ? "Zen's spaces and tabs were already here." :
            $"Imported {Count(result.Spaces, "new space")}, {Count(result.Pins, "pin")} and {Count(result.Tabs, "tab")}.");
    }

    private sealed class ZenImportDialog : Window
    {
        private readonly TextBlock summary = Design.Text("Looking for Zen profiles…");
        private readonly ComboBox profiles = new() { Visibility = Visibility.Collapsed, MaxDropDownHeight = 260 };
        private readonly CheckBox spaces = new() { IsChecked = true };
        private readonly CheckBox tabs = new();
        private readonly Button browse;
        private readonly Button bring;
        private ImportZen.Discovery? installed;
        private bool dismissed;

        internal ImportZen.Preview? Preview { get; private set; }
        internal bool BringSpaces => spaces.IsEnabled && spaces.IsChecked == true;
        internal bool BringTabs => tabs.IsEnabled && tabs.IsChecked == true;

        internal ZenImportDialog(BrowserWindow owner, string roaming)
        {
            Owner = owner;
            Title = "Import Zen session";
            Width = 480;
            SizeToContent = SizeToContent.Height;
            ResizeMode = ResizeMode.NoResize;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            ShowInTaskbar = false;
            Design.Apply(this, owner.Prefs.Look);
            Design.Use(this, BackgroundProperty, "Ground");

            var form = new StackPanel { Margin = new Thickness(18, 12, 18, 16) };
            Content = form;
            summary.TextWrapping = TextWrapping.Wrap;
            AutomationProperties.SetAutomationId(summary, "ZenImportSummary");
            form.Children.Add(summary);
            profiles.Margin = new Thickness(0, 10, 0, 0);
            AutomationProperties.SetName(profiles, "Zen profile");
            SearchPicker.Apply(profiles);
            form.Children.Add(profiles);
            AddChoice(spaces, "Spaces and pinned tabs");
            AddChoice(tabs, "Open tabs and groups");

            var buttons = new DockPanel { Margin = new Thickness(0, 12, 0, 0) };
            form.Children.Add(buttons);
            browse = Design.ActionPill("Choose file…", "Choose Zen session file", PickFile);
            DockPanel.SetDock(browse, Dock.Left);
            buttons.Children.Add(browse);
            var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            buttons.Children.Add(actions);
            var cancel = Design.ActionPill("Cancel", "Cancel", () => DialogResult = false);
            cancel.IsCancel = true;
            bring = Design.ActionPill("Bring them in", "Bring them in", () => DialogResult = true, filled: true);
            bring.IsDefault = true;
            actions.Children.Add(cancel);
            actions.Children.Add(bring);

            Closed += (_, _) => dismissed = true;
            Loaded += async (_, _) =>
            {
                SetBusy(true);
                installed = await Task.Run(() => ImportZen.Discover(roaming));
                if (dismissed) return;
                var usual = installed.MostRecent;
                if (usual == null)
                {
                    summary.Text = "No Zen profiles were found. Choose a Zen session file to preview it.";
                    SetBusy(false);
                    return;
                }
                foreach (var profile in installed.Profiles)
                    profiles.Items.Add(new ComboBoxItem { Tag = profile, Content = profile == usual ? $"Most recent: {profile.Name}" : profile.Name });
                profiles.Items.Add(new ComboBoxItem { Content = "All profiles" });
                profiles.SelectedItem = profiles.Items.OfType<ComboBoxItem>().First(item => Equals(item.Tag, usual));
                profiles.Visibility = installed.Profiles.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
                await Load(() => ImportZen.PreviewProfiles([usual]));
            };
            profiles.SelectionChanged += async (_, _) =>
            {
                if (!profiles.IsEnabled || installed == null || profiles.SelectedItem is not ComboBoxItem item) return;
                var selected = item.Tag is ImportZen.Profile profile ? [profile] : installed.Profiles;
                await Load(() => ImportZen.PreviewProfiles(selected));
            };
            SetBusy(false);

            void AddChoice(CheckBox box, string label)
            {
                box.Content = label;
                box.Margin = new Thickness(0, 9, 0, 0);
                AutomationProperties.SetName(box, label);
                Design.Use(box, Control.ForegroundProperty, "Ink");
                box.Checked += (_, _) => UpdateBring();
                box.Unchecked += (_, _) => UpdateBring();
                form.Children.Add(box);
            }
        }

        private void PickFile()
        {
            var picker = new OpenFileDialog
            {
                Title = "Choose a Zen session, workspace file or places.sqlite",
                Filter = "Zen profile files|*.jsonlz4;*.baklz4;*.json;places.sqlite",
                InitialDirectory = installed?.MostRecent?.Folder
            };
            if (picker.ShowDialog(this) != true) return;
            profiles.Visibility = Visibility.Collapsed;
            _ = Load(() => ImportZen.PreviewFile(picker.FileName));
        }

        private async Task Load(Func<ImportZen.Preview> read)
        {
            Preview = null;
            SetBusy(true);
            summary.Text = "Counting Zen's spaces, pins and open tabs…";
            try
            {
                var preview = await Task.Run(read);
                if (dismissed) return;
                Preview = preview;
                static string Count(int n, string noun) => n == 1 ? $"1 {noun}" : $"{n:N0} {noun}s";
                var open = preview.OpenTabs.Count;
                summary.Text = preview.Spaces.Count + preview.PinnedCount + open == 0 ?
                    "No readable Zen spaces or open tabs were found for this selection." :
                    $"{Count(preview.Spaces.Count, "space")}, {preview.PinnedCount:N0} pinned, {Count(open, "open tab")}";
            }
            catch (Exception error) when (CannotReadSidebar(error))
            {
                if (!dismissed) summary.Text = "Couldn't read this Zen session. " + error.Message;
            }
            finally { if (!dismissed) SetBusy(false); }
        }

        private void SetBusy(bool busy)
        {
            browse.IsEnabled = profiles.IsEnabled = !busy;
            spaces.IsEnabled = !busy && Preview is { Spaces.Count: > 0 };
            tabs.IsEnabled = !busy && Preview is { OpenTabs.Count: > 0 };
            UpdateBring();
        }

        private void UpdateBring() => bring.IsEnabled = BringSpaces || BringTabs;
    }
}
