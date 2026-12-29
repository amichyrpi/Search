using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows.Automation;
using Microsoft.Win32;
using Forms = System.Windows.Forms;

namespace Search.Windows;

internal sealed partial class BrowserWindow
{
    internal Func<IReadOnlyList<ImportBrowsers.Source>>? TestBrowserImportSources { get; set; }

    internal static ImportBrowsers.FolderDiscovery BrowserFolder(string path)
    {
        if (ImportWebKit.InFolder(path) is { } webkit) return new(webkit, null);
        var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(path));
        var chromium = ImportBrowsers.DiscoverFolder(name, path);
        if (chromium.Source != null) return chromium;
        var gecko = ImportBrowsers.DiscoverFolder(name, path, gecko: true);
        return gecko.Source != null || chromium.Error == null ? gecko : chromium;
    }

    internal void BringThingsOver() => BringThingsOver(extensionsOnly: false);

    internal void BringThingsOver(bool extensionsOnly)
    {
        if (PrivateWindow || Transient)
        {
            app.RegularWindow(CurrentProfile).BringThingsOver(extensionsOnly);
            return;
        }
        new BrowserImportDialog(this, extensionsOnly).ShowDialog();
    }

    internal bool ApplyImportedSettings(SettingsTransfer transfer, Window owner, Func<bool> stillHere)
    {
        var protections = transfer.ProtectionsTurnedOff(Prefs);
        var changes = transfer.Preview(Prefs);
        var notice = changes.Count == 0 ? "Your settings already match the supported choices in this file." :
            "Review the changes before importing:\n\n" + string.Join("\n", changes);
        if (transfer.CustomFilters != null) notice += "\n\nCustom rules in the file replace your current rules.";
        if (protections.Count > 0) notice += "\n\nThis turns off " + string.Join(", ", protections) + ".";
        if (!ConfirmPreview(notice) || !stillHere()) return false;
        var subscriptions = transfer.NewSubscriptions(Prefs);
        var add = subscriptions.Length > 0 && Confirm(
            $"Also add {subscriptions.Length} filter subscription(s)? Search downloads rules from these providers when custom filters are enabled.\n\n" +
            string.Join("\n", subscriptions.Take(8)) + (subscriptions.Length > 8 ? "\n…" : ""));
        if (!stillHere()) return false;
        transfer.Apply(Prefs, add);
        app.PreferencesChanged();
        return true;

        bool Confirm(string question) => MessageBox.Show(owner, question, "Search",
            MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;

        bool ConfirmPreview(string question)
        {
            var dialog = new Window
            {
                Owner = owner, Title = "Import Search settings", Width = 480, Height = 470,
                MinWidth = 380, MinHeight = 300, WindowStartupLocation = WindowStartupLocation.CenterOwner,
                ResizeMode = ResizeMode.CanResize, ShowInTaskbar = false
            };
            Design.Use(dialog, BackgroundProperty, "Ground");
            var body = new DockPanel { Margin = new Thickness(18) };
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            DockPanel.SetDock(buttons, Dock.Bottom);
            var cancel = Design.ActionPill("Cancel", "Cancel import", () => dialog.DialogResult = false);
            cancel.IsCancel = cancel.IsDefault = true;
            cancel.Margin = new Thickness(0, 14, 8, 0);
            var apply = Design.ActionPill("Import", "Apply settings", () => dialog.DialogResult = true, filled: true);
            apply.Margin = new Thickness(0, 14, 0, 0);
            buttons.Children.Add(cancel);
            buttons.Children.Add(apply);
            body.Children.Add(buttons);
            var description = Design.Text(question);
            description.TextWrapping = TextWrapping.Wrap;
            description.Margin = new Thickness(0, 0, 12, 0);
            body.Children.Add(new ScrollViewer
            {
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Content = description
            });
            dialog.Content = body;
            return dialog.ShowDialog() == true;
        }
    }

    internal bool ExportSettingsFile(Window owner)
    {
        var picker = new SaveFileDialog { Filter = "Search settings JSON|*.json", FileName = "Search Settings.json", DefaultExt = ".json" };
        if (picker.ShowDialog(owner) != true) return false;
        SettingsTransfer.Capture(Prefs).WriteFile(picker.FileName);
        return true;
    }

    internal static (SettingsTransfer? Settings, SpacesExport.Bundle? Spaces) SearchExport(string path)
    {
        if (!Path.GetExtension(path).Equals(".json", StringComparison.OrdinalIgnoreCase)) return default;
        byte[] file;
        string? format;
        try
        {
            file = ImportFile.Read(path, SpacesExport.Limit);
            var bytes = file.AsMemory();
            if (bytes.Span.StartsWith(Encoding.UTF8.Preamble)) bytes = bytes[Encoding.UTF8.Preamble.Length..];
            using var json = JsonDocument.Parse(bytes);
            format = json.RootElement.ValueKind == JsonValueKind.Object &&
                json.RootElement.TryGetProperty("format", out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString() : null;
        }
        catch (Exception error) when (WelcomeImport.Unreadable(error)) { return default; }
        return format switch
        {
            SettingsTransfer.FileFormat => (SettingsTransfer.Read(file), null),
            SpacesExport.Format => (null, SpacesExport.Read(file)),
            _ => default
        };
    }

    private sealed class BrowserImportDialog : Window
    {
        private readonly BrowserWindow owner;
        private readonly Workspace destination;
        private readonly Library library;
        private readonly bool extensionsOnly;
        private readonly List<ImportBrowsers.Source> sources = [];
        private readonly Dictionary<ImportBrowsers.Source, ImportBrowsers.Profile?> selections = new();
        private readonly ComboBox browser = Picker("Source browser");
        private readonly ComboBox profile = Picker("Source profile");
        private readonly ComboBox extensionTarget = Picker("Install extensions in");
        private readonly CheckBox bookmarks;
        private readonly CheckBox replaceBookmarks;
        private readonly CheckBox history;
        private readonly CheckBox tabs;
        private readonly CheckBox extensions;
        private readonly TextBlock status = Design.Text("", "Muted", 12);
        private readonly TextBlock preview = Design.Text("", "Muted", 12);
        private readonly TextBlock previous = Design.Text("", "Muted", 12);
        private readonly StackPanel options = new();
        private readonly Border profileLine;
        private readonly Border replaceLine;
        private readonly Border targetLine;
        private readonly Border previousLine;
        private readonly Border optionsCard;
        private readonly WrapPanel files = new();
        private readonly Button bring;
        private bool busy;
        private bool dismissed;
        private bool updating;
        private int generation;
        private ImportSession.Snapshot[] sessions = [];
        private string[] extensionIds = [];

        private sealed record Destination(string Name, string Profile, string Store);

        internal BrowserImportDialog(BrowserWindow owner, bool extensionsOnly)
        {
            this.owner = owner;
            this.extensionsOnly = extensionsOnly;
            destination = owner.browser.Space;
            library = owner.Library;
            Owner = owner;
            Title = "Bring things over";
            Width = 560;
            SizeToContent = SizeToContent.Height;
            MaxHeight = Math.Max(340, SystemParameters.WorkArea.Height - 54);
            ShowInTaskbar = false;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            Design.Apply(this, owner.Prefs.Look);
            Design.Use(this, BackgroundProperty, "Ground");

            var frame = new DockPanel();
            var actions = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(18, 10, 18, 12) };
            DockPanel.SetDock(actions, Dock.Bottom);
            frame.Children.Add(actions);
            var rule = Design.Line();
            rule.Margin = new Thickness(0);
            DockPanel.SetDock(rule, Dock.Bottom);
            frame.Children.Add(rule);
            var form = new StackPanel { Margin = new Thickness(18, 12, 18, 0) };
            frame.Children.Add(new ScrollViewer { Content = form, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
            Content = frame;
            var head = Design.Text(Title, "Ink", 21);
            form.Children.Add(head);
            form.Children.Add(Design.Text("The other browser’s files are read-only.", "Muted", 12));
            form.Children.Add(Labeled("Browser", browser, first: true));
            previous.TextWrapping = TextWrapping.Wrap;
            previous.Margin = new Thickness(0, 2, 0, 0);
            AutomationProperties.SetAutomationId(previous, "PreviousBrowserImport");
            previousLine = Labeled("Brought before", null, previous, first: true);
            previousLine.Visibility = Visibility.Collapsed;
            options.Children.Add(previousLine);
            profileLine = Labeled("Profile", profile);
            options.Children.Add(profileLine);
            bookmarks = Option("Bookmarks", !extensionsOnly);
            replaceBookmarks = Design.Toggle("Replace earlier bookmarks from the selected profiles", false);
            replaceLine = Labeled("Replace earlier bookmarks from the selected profiles", replaceBookmarks);
            if (!extensionsOnly) options.Children.Add(replaceLine);
            history = Option("History", !extensionsOnly);
            tabs = Option("Open tabs & tab groups", false);
            extensions = Option("Extensions", extensionsOnly);
            targetLine = Labeled("Install extensions in", extensionTarget);
            options.Children.Add(targetLine);
            optionsCard = WpfSettings.SettingsCard(options);
            optionsCard.Visibility = Visibility.Collapsed;
            form.Children.Add(optionsCard);
            preview.Margin = new Thickness(0, 6, 0, 0);
            form.Children.Add(preview);

            var current = new Destination("Current profile", owner.CurrentProfile, owner.CurrentSignInStore);
            var destinations = owner.app.ManagedProfileSpaces().GroupBy(space => App.ProfileName(space.Profile), StringComparer.OrdinalIgnoreCase)
                .Where(group => !group.Key.Equals(current.Store, StringComparison.OrdinalIgnoreCase))
                .Select(group => new Destination(owner.app.Library(group.Key).ProfileLabel ??
                    (group.Key == "Default" ? "Personal" : group.First().Name), group.Key, group.Key));
            extensionTarget.DisplayMemberPath = nameof(Destination.Name);
            extensionTarget.ItemsSource = destinations.Prepend(current).ToArray();
            extensionTarget.SelectedIndex = 0;

            files.Margin = new Thickness(0, 10, 0, 4);
            FileAction("Choose browser folder…", ChooseFolder);
            if (!extensionsOnly)
            {
                FileAction("File…", ChooseFile);
                FileAction("Passwords CSV…", () =>
                {
                    if (!SameDestination) { DestinationChanged(); return; }
                    var profile = owner.CurrentProfile;
                    RunAfterClose(() =>
                    {
                        if (owner.closed || owner.app.IsExiting || owner.CurrentProfile != profile ||
                            !ReferenceEquals(destination, owner.browser.Space) || !ReferenceEquals(library, owner.Library)) return;
                        var tab = owner.OpenPasswordsTab();
                        _ = owner.Dispatcher.InvokeAsync(() =>
                        {
                            if (!owner.closed && owner.Active == tab && owner.CurrentProfile == profile &&
                                owner.passwordViews.TryGetValue(tab, out var passwords) && passwords.Profile == profile)
                                _ = passwords.Import();
                        }, System.Windows.Threading.DispatcherPriority.ContextIdle);
                    });
                });
                FileAction("Replace Bookmarks…", () => RunAfterClose(owner.ReplaceBookmarksFromFile));
                FileAction("Arc spaces…", () => RunAfterClose(() => owner.ImportSpaces(false)));
                FileAction("Zen spaces…", () => RunAfterClose(owner.ImportZenSession));
                FileAction("Export Settings…", ExportSettings);
            }
            form.Children.Add(files);
            if (!extensionsOnly && library.LastImport("Passwords CSV") is { } passwords)
                form.Children.Add(Design.Text("From CSV · " + passwords.Summary(), "Muted", 12));
            status.Margin = new Thickness(0, 4, 0, 8);
            status.TextWrapping = preview.TextWrapping = TextWrapping.Wrap;
            AutomationProperties.SetAutomationId(status, "BrowserImportStatus");
            AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
            form.Children.Add(status);

            var close = Design.ActionPill("Close", "Close", Close);
            close.IsCancel = true;
            actions.Children.Add(close);
            bring = Design.ActionPill("Bring them in", "Bring them in", () => _ = Bring(), filled: true);
            AutomationProperties.SetAutomationId(bring, "BringBrowserData");
            actions.Children.Add(bring);
            bring.Margin = new Thickness(8, 0, 0, 0);
            browser.SelectionChanged += (_, _) => SelectBrowser();
            profile.SelectionChanged += (_, _) => { if (!updating) _ = SelectProfiles(); };
            Loaded += (_, _) => _ = Discover();
            Closed += (_, _) => dismissed = true;
            SetBusy(false);

            CheckBox Option(string label, bool selected)
            {
                var check = Design.Toggle(label, selected);
                if (!extensionsOnly || label == "Extensions")
                {
                    var help = label switch
                    {
                        "Open tabs & tab groups" => "Tabs load when you select them.",
                        "Extensions" => "Review each extension before adding it.",
                        "History" => "Keeps the visits already in Search.",
                        _ => "Adds new bookmarks and keeps your own."
                    };
                    options.Children.Add(Labeled(label, check, Design.Text(help, "Muted", 12), first: extensionsOnly));
                }
                check.Checked += (_, _) => Refresh();
                check.Unchecked += (_, _) => Refresh();
                return check;
            }

            void FileAction(string label, Action action)
            {
                var button = Design.ActionPill(label, label, action);
                button.Margin = new Thickness(0, 0, 5, 5);
                files.Children.Add(button);
            }
        }

        private bool SameDestination => !dismissed && !owner.closed && !owner.app.IsExiting &&
            ReferenceEquals(destination, owner.browser.Space) && ReferenceEquals(library, owner.Library);

        private IReadOnlyList<ImportBrowsers.Profile> Selected => browser.SelectedItem is ImportBrowsers.Source source &&
            profile.SelectedItem is ComboBoxItem item ? source.Select(item.Tag as ImportBrowsers.Profile) : [];

        private static ComboBox Picker(string name)
        {
            var box = new ComboBox { MinWidth = 210, MaxWidth = 300, HorizontalAlignment = HorizontalAlignment.Right };
            SearchPicker.Apply(box);
            AutomationProperties.SetName(box, name);
            return box;
        }

        private static Border Labeled(string name, FrameworkElement? control, TextBlock? detail = null, bool first = false)
        {
            var row = new DockPanel();
            if (control != null)
            {
                control.VerticalAlignment = VerticalAlignment.Center;
                DockPanel.SetDock(control, Dock.Right);
                row.Children.Add(control);
            }
            var title = Design.Text(name);
            title.TextWrapping = TextWrapping.Wrap;
            var labels = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) };
            labels.Children.Add(title);
            if (detail != null)
            {
                detail.TextWrapping = TextWrapping.Wrap;
                labels.Children.Add(detail);
            }
            row.Children.Add(labels);
            var line = new Border
            {
                Child = row, Padding = new Thickness(14, 9, 14, 9),
                BorderThickness = new Thickness(0, first ? 0 : 1, 0, 0)
            };
            Design.Use(line, Border.BorderBrushProperty, "Hairline");
            return line;
        }

        private async Task Discover()
        {
            SetBusy(true);
            status.Text = "Looking for browser profiles…";
            try
            {
                var testSources = owner.TestBrowserImportSources;
                var installed = await Task.Run(() => owner.app.IsTest ? testSources?.Invoke() ?? [] :
                    ImportBrowsers.Discover(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData)));
                if (!dismissed) ShowSources(installed);
            }
            catch (Exception error) when (WelcomeImport.Unreadable(error))
            {
                if (!dismissed) status.Text = error.Message;
            }
            finally { if (!dismissed) SetBusy(false); }
        }

        private void ShowSources(IEnumerable<ImportBrowsers.Source> added, ImportBrowsers.Source? preferred = null)
        {
            sources.AddRange(added);
            browser.DisplayMemberPath = nameof(ImportBrowsers.Source.Name);
            browser.ItemsSource = sources.ToArray();
            browser.SelectedItem = preferred ?? sources.FirstOrDefault(source =>
                !extensionsOnly || source.Profiles.Any(item => item.HasExtensions));
            optionsCard.Visibility = browser.SelectedItem == null ? Visibility.Collapsed : Visibility.Visible;
            if (browser.SelectedItem == null)
                status.Text = "Choose a browser’s data folder or bring in an export.";
        }

        private void RefreshPreviousImport()
        {
            previous.Text = !extensionsOnly && browser.SelectedItem is ImportBrowsers.Source source &&
                library.LastImport(source.Name) is { } record ? record.Summary() : "";
            previousLine.Visibility = previous.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            profileLine.Visibility = browser.SelectedItem is ImportBrowsers.Source { Profiles.Count: > 1 }
                ? Visibility.Visible : Visibility.Collapsed;
            var first = true;
            foreach (var row in options.Children.OfType<Border>())
            {
                if (row.Visibility == Visibility.Collapsed) continue;
                row.BorderThickness = new Thickness(0, first ? 0 : 1, 0, 0);
                first = false;
            }
        }

        private void SelectBrowser()
        {
            RefreshPreviousImport();
            updating = true;
            profile.Items.Clear();
            if (browser.SelectedItem is ImportBrowsers.Source source)
            {
                var repeated = source.Profiles.GroupBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase)
                    .Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet(StringComparer.CurrentCultureIgnoreCase);
                foreach (var item in source.Profiles)
                {
                    var name = repeated.Contains(item.Name) || item.Name.Equals("All profiles", StringComparison.CurrentCultureIgnoreCase)
                        ? $"{item.Name} ({item.Id})" : item.Name;
                    profile.Items.Add(new ComboBoxItem { Tag = item,
                        Content = item == source.MostRecent && source.Profiles.Count > 1 ? "Most recent: " + name : name });
                }
                if (source.Profiles.Count > 1) profile.Items.Add(new ComboBoxItem { Content = "All profiles" });
                var saved = selections.GetValueOrDefault(source, source.MostRecent);
                profile.SelectedItem = profile.Items.OfType<ComboBoxItem>().FirstOrDefault(item => Equals(item.Tag, saved));
            }
            updating = false;
            _ = SelectProfiles();
        }

        private async Task SelectProfiles()
        {
            var revision = ++generation;
            replaceBookmarks.IsChecked = false;
            sessions = [];
            extensionIds = [];
            preview.Text = "";
            status.Text = "";
            var selected = Selected;
            if (browser.SelectedItem is ImportBrowsers.Source source && profile.SelectedItem is ComboBoxItem item)
                selections[source] = item.Tag as ImportBrowsers.Profile;
            Refresh();
            if (selected.Count == 0) return;
            try
            {
                var (snapshots, ids) = await Task.Run(() =>
                {
                    var remaining = ImportSession.Limit;
                    var result = new List<ImportSession.Snapshot>();
                    foreach (var item in selected.Where(item => item.HasSession && !extensionsOnly))
                    {
                        var read = item.ReadSession(remaining);
                        remaining -= read.Pages.Count;
                        result.Add(read);
                    }
                    return (result.ToArray(), selected.SelectMany(ImportBrowsers.ExtensionIds).Distinct().Order().ToArray());
                });
                if (dismissed || generation != revision) return;
                sessions = snapshots;
                extensionIds = ids;
                var count = sessions.Sum(item => item.Pages.Count);
                var found = sessions.Sum(item => item.Found);
                var details = new List<string>();
                if (count > 0)
                    details.Add(found > count ? $"{count:N0} of {found:N0} open tabs and pins" :
                        count == 1 ? "1 open tab or pin" : $"{count:N0} open tabs and pins");
                if (ids.Length > 0) details.Add(ids.Length == 1 ? "1 Chrome Web Store extension" : $"{ids.Length:N0} Chrome Web Store extensions");
                preview.Text = string.Join(" · ", details);
                Refresh();
            }
            catch (Exception error) when (WelcomeImport.Unreadable(error))
            {
                if (!dismissed && generation == revision) status.Text = error.Message;
            }
        }

        private void SetBusy(bool value)
        {
            busy = value;
            browser.IsEnabled = profile.IsEnabled = files.IsEnabled = !value;
            Refresh();
        }

        private void Refresh()
        {
            var selected = Selected;
            var canReplace = !busy && !extensionsOnly && library.CanReplaceBrowserBookmarks(selected);
            bookmarks.IsEnabled = !busy && !extensionsOnly && (canReplace || selected.Any(item => item.Bookmarks != null));
            replaceBookmarks.IsEnabled = canReplace && Checked(bookmarks);
            if (!busy && !replaceBookmarks.IsEnabled) replaceBookmarks.IsChecked = false;
            history.IsEnabled = !busy && !extensionsOnly && selected.Any(item => item.History != null);
            tabs.IsEnabled = !busy && sessions.Any(item => item.Pages.Count > 0);
            extensions.IsEnabled = !busy && !ProxyWindows.Active && extensionIds.Length > 0;
            extensionTarget.IsEnabled = Checked(extensions);
            if (!busy) replaceLine.Visibility = canReplace && bookmarks.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
            targetLine.Visibility = extensions.IsChecked == true && extensionTarget.Items.Count > 1
                ? Visibility.Visible : Visibility.Collapsed;
            bring.IsEnabled = Checked(bookmarks) || Checked(history) || Checked(tabs) || Checked(extensions);
        }

        private static bool Checked(CheckBox control) => control.IsEnabled && control.IsChecked == true;

        private async void ChooseFolder()
        {
            using var dialog = new Forms.FolderBrowserDialog { Description = "Choose the browser data folder or one of its profiles" };
            if (dialog.ShowDialog(new FormsOwner(new System.Windows.Interop.WindowInteropHelper(this).Handle)) != Forms.DialogResult.OK) return;
            var path = dialog.SelectedPath;
            SetBusy(true);
            try
            {
                var result = await Task.Run(() => BrowserFolder(path));
                if (dismissed) return;
                if (result.Source is { } source) ShowSources([source], source);
                if (result.Message is { } message) status.Text = message;
            }
            catch (Exception error) when (WelcomeImport.Unreadable(error)) { if (!dismissed) status.Text = error.Message; }
            finally { if (!dismissed) SetBusy(false); }
        }

        private sealed record FormsOwner(nint Handle) : Forms.IWin32Window;

        private async void ChooseFile()
        {
            var picker = new OpenFileDialog { Title = "Bring Things Over", Filter = WelcomeImport.FileFilter };
            if (picker.ShowDialog(this) != true) return;
            var path = picker.FileName;
            var kind = (WelcomeImport.FileKind)picker.FilterIndex;
            SetBusy(true);
            try
            {
                var (settings, spaces, incoming) = await Task.Run(() =>
                {
                    var search = kind == WelcomeImport.FileKind.BrowserData ? SearchExport(path) : default;
                    return (search.Settings, search.Spaces, search == default ? WelcomeImport.ReadFile(path, kind) : null);
                });
                if (!SameDestination) { if (!dismissed) DestinationChanged(); return; }
                if (settings != null)
                {
                    if (owner.ApplyImportedSettings(settings, this, () => SameDestination))
                    {
                        Design.Apply(this, owner.Prefs.Look);
                        status.Text = "Settings imported.";
                    }
                }
                else if (spaces != null)
                {
                    var result = owner.LandImport(() => ImportSidebars.SearchSpaces(spaces, owner.browser.Session,
                        owner.app.OtherSpaces(owner), owner.app.Library, showSharedPins: true));
                    status.Text = Count(result.Spaces, "space added", "spaces added") + " " +
                        Count(result.Pins, "pin added", "pins added") + " " + Count(result.Tabs, "tab added", "tabs added");
                }
                else if (incoming != null) status.Text = owner.ApplyWelcomeImport(library, incoming);
            }
            catch (Exception error) when (WelcomeImport.Unreadable(error)) { if (!dismissed) status.Text = error.Message; }
            finally { if (!dismissed) SetBusy(false); }
        }

        private void ExportSettings()
        {
            try { if (owner.ExportSettingsFile(this)) status.Text = "Settings exported."; }
            catch (Exception error) when (WelcomeImport.Unreadable(error)) { status.Text = error.Message; }
        }

        private async Task Bring()
        {
            if (busy) return;
            if (!SameDestination) { DestinationChanged(); return; }
            if (browser.SelectedItem is not ImportBrowsers.Source source) return;
            var selected = Selected;
            var wantsBookmarks = Checked(bookmarks);
            var replacesBookmarks = Checked(replaceBookmarks);
            var wantsHistory = Checked(history);
            var snapshots = Checked(tabs) ? sessions : [];
            var ids = Checked(extensions) ? extensionIds : [];
            var target = extensionTarget.SelectedItem as Destination;
            SetBusy(true);
            status.Text = "Bringing things in…";
            try
            {
                var (marks, imports) = await Task.Run(() =>
                    (wantsBookmarks ? selected.Select(item => item.ReadBookmarks()).ToArray() : [],
                     wantsHistory ? selected.Select(item => WelcomeImport.Read(null, item.History)).ToArray() : []));
                if (!SameDestination) { if (!dismissed) DestinationChanged(); return; }
                var messages = new List<string>();
                if (wantsBookmarks)
                {
                    var result = library.ImportBrowserBookmarks(source.Name, marks, replacesBookmarks);
                    if (marks.Any(item => item.Nodes != null))
                        library.NoteImport(source.Name, bookmarks: result.Added, removed: result.Removed);
                    if (result.Removed > 0 || marks.Any(item => item.Nodes is { Count: > 0 })) owner.BookmarksChanged();
                    messages.Add(Count(result.Added, "bookmark added", "bookmarks added"));
                    if (result.Kept) messages.Add("Earlier bookmarks were kept because some selected bookmarks could not be read.");
                    if (result.Removed > 0) messages.Add(Count(result.Removed, "earlier bookmark removed", "earlier bookmarks removed"));
                    foreach (var read in marks.Where(item => item.Error != null))
                        messages.Add($"Bookmarks from {read.Profile.Name}: {read.Error}");
                }
                if (wantsHistory)
                {
                    var visits = imports.SelectMany(item => item.History ?? []).OrderByDescending(item => item.At)
                        .Take(Search.Core.ImportHistory.BrowserLimit);
                    var count = library.ImportHistory(visits);
                    if (imports.Any(item => item.History != null)) library.NoteImport(source.Name, places: count);
                    messages.Add(Count(count, "history entry added or updated", "history entries added or updated"));
                }
                if (snapshots.Length > 0)
                {
                    var added = ImportSession.Bring(snapshots, destination);
                    library.NoteImport(source.Name, tabs: added.Tabs, pins: added.Pins);
                    if (added.Pins + added.Tabs > 0) owner.app.SpacesChanged();
                    messages.Add(Count(added.Tabs, "open tab added", "open tabs added") + ", " +
                        Count(added.Pins, "pin added", "pins added"));
                }
                messages.AddRange(imports.SelectMany(item => item.Errors));
                if (wantsBookmarks || wantsHistory || snapshots.Length > 0)
                {
                    RefreshPreviousImport();
                    owner.app.Dirty();
                }
                if (ids.Length > 0 && target != null)
                {
                    bool TargetAvailable() => SameDestination && !ProxyWindows.Active &&
                        !owner.app.IsRetiredProfile(target.Profile) && !owner.app.IsRetiredProfileStore(target.Store);
                    var added = 0;
                    if (TargetAvailable())
                    {
                        var runtime = await owner.StoreProfileAsync(target.Store);
                        var targetLibrary = owner.app.ExtensionLibrary(target.Profile, target.Store);
                        foreach (var id in ids)
                        {
                            if (!TargetAvailable()) break;
                            if (await owner.AddStoreExtension(runtime, targetLibrary, id, this, TargetAvailable, () => IsActive,
                                text => status.Text = text)) added++;
                        }
                    }
                    messages.Add(Count(added, "extension installed", "extensions installed"));
                }
                if (!dismissed) status.Text = string.Join(" ", messages);
            }
            catch (Exception error) when (WelcomeImport.Unreadable(error) || error is COMException or InvalidOperationException)
            {
                if (!dismissed) status.Text = error.Message;
            }
            finally
            {
                if (!dismissed)
                {
                    replaceBookmarks.IsChecked = false;
                    SetBusy(false);
                }
            }
        }

        private void DestinationChanged() => status.Text = "The destination space changed. Open the import again from the space you want to use.";

        private void RunAfterClose(Action run)
        {
            Close();
            owner.Dispatcher.BeginInvoke(run);
        }

        private static string Count(int count, string singular, string plural) =>
            count == 1 ? $"1 {singular}." : $"{count:N0} {plural}.";
    }
}
