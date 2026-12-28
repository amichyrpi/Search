using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Threading;
using Microsoft.VisualBasic.FileIO;
using Microsoft.Win32;

namespace Search.Windows;

internal sealed partial class BrowserWindow
{
    internal void RecordPasswordImport(int added)
    {
        Library.NoteImport("Passwords CSV", passwords: added);
        app.Dirty();
    }

    private readonly ConditionalWeakTable<Tab, SavedPasswordsView> passwordViews = new();
    internal SavedPasswordsAccess? PasswordsForSmoke { get; set; }

    internal void OpenPasswords()
    {
        if (Active is not { Private: false } settings || Address.InternalRoot(settings.Url) != Address.Settings || PrivateWindow || Transient)
        {
            OpenPasswordsTab();
            return;
        }

        CloseSpacesSpread();
        ClosePeek();
        var state = MarkdownFor(settings);
        state.Back.Push(new Uri(settings.Url));
        state.Forward.Clear();
        ReplaceSurface(settings, state, new Uri(Address.Passwords));
    }

    internal void OpenPasswordsForSite(SavedLoginSite site)
    {
        var tab = OpenPasswordsTab();
        if (PasswordsTabView(tab) is SavedPasswordsView view && view.Profile == site.Profile) view.FilterSite(site);
    }

    private Tab OpenPasswordsTab()
    {
        if (PrivateWindow || Transient) return app.RegularWindow(CurrentProfile).OpenPasswordsTab();
        if (Welcoming) FinishWelcome();
        CloseSpacesSpread();
        DismissOverlay();
        ClosePeek();
        if (findTerm is not null) CloseFind();
        var tab = browser.Space.Tabs.Find(item => item.Url == Address.Passwords && !item.Private) ?? browser.Open(Address.Passwords);
        tab.Title = "Passwords";
        browser.Select(tab);
        Draw();
        return tab;
    }

    private FrameworkElement PasswordsTabView(Tab tab)
    {
        if (tab.Private || PrivateWindow || Transient || app.IsTest && PasswordsForSmoke is null)
            return Design.Text("Saved Search passwords are available in a regular window.", "Muted");

        var profile = CurrentProfile;
        if (passwordViews.TryGetValue(tab, out var saved))
        {
            if (saved.Profile == profile) return saved;
            saved.Conceal();
            passwordViews.Remove(tab);
        }

        var access = app.IsTest ? PasswordsForSmoke! : new SavedPasswordsAccess(
            new WindowsSavedLoginStore(app.DataPath), PasswordProofWindows.Shared.Proof,
            (action, current) => PasswordProofWindows.VerifyAction(this, action, current),
            message => MessageBox.Show(this, message, "Passwords", MessageBoxButton.YesNo,
                MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes, PasswordClipboard.Copy,
            () =>
            {
                var picker = new OpenFileDialog { Title = "Import passwords from a CSV file", Filter = "Passwords CSV|*.csv" };
                return picker.ShowDialog(this) == true ? picker.FileName : null;
            });
        return passwordViews.GetValue(tab, _ => new SavedPasswordsView(this, profile, access,
            () => !closed && (app.IsTest || IsActive) && WindowState != WindowState.Minimized && Active == tab &&
                tab.Url == Address.Passwords && CurrentProfile == profile && !app.IsRetiredProfile(profile)));
    }
}

internal sealed record SavedPasswordsAccess(WindowsSavedLoginStore Store, PasswordProof Proof,
    Func<string, Func<bool>, Task<bool>> Verify, Func<string, bool> Confirm, Action<string> Copy, Func<string?> ChooseImport);

internal sealed class SavedPasswordsView : Grid
{
    private const string Mask = "••••••••••";
    private readonly BrowserWindow owner;
    private readonly SavedPasswordsAccess access;
    private readonly Func<bool> isCurrent;
    private readonly TextBox search = Design.Entry("Search sites and accounts");
    private readonly ListBox sites = new() { DisplayMemberPath = nameof(SavedPasswordEntry.DisplayLabel) };
    private readonly TextBlock message = Design.Text("", "Muted", 12);
    private readonly TextBlock count = Design.Text("", "Muted", 12);
    private readonly TextBlock empty = Design.Text("", "Muted");
    private readonly TextBlock username = Design.Text("", "Ink");
    private readonly TextBlock password = Design.Text(Mask, "Ink");
    private readonly StackPanel details = new();
    private readonly StackPanel editor = new() { Visibility = Visibility.Collapsed };
    private readonly TextBox site = Design.Entry("Site");
    private readonly TextBox account = Design.Entry("Username (optional)");
    private readonly TypedPassword secret = new();
    private readonly DispatcherTimer concealTimer = new() { Interval = TimeSpan.FromSeconds(15) };
    private readonly Button show;
    private readonly Button copy;
    private readonly Button remove;
    private readonly Button removeShown;
    private readonly Button import;
    private IReadOnlyList<SavedPasswordEntry> entries = [];
    private SavedPasswordEntry[] shown = [];
    private SavedPasswordEntry? editing;
    private SavedLoginSite? siteFilter;
    private int unlisted;
    private long revision;
    private bool busy;
    private bool updating;
    private bool revealed;

    internal string Profile { get; }

    internal SavedPasswordsView(BrowserWindow owner, string profile, SavedPasswordsAccess access, Func<bool> isCurrent)
    {
        this.owner = owner;
        this.access = access;
        this.isCurrent = isCurrent;
        Profile = profile;
        AutomationProperties.SetName(this, "Passwords page");
        Design.Use(this, BackgroundProperty, "Ground");

        var body = new DockPanel { Margin = new Thickness(22, 49, 22, 19), MaxWidth = 640 };
        Children.Add(body);
        SizeChanged += (_, args) => body.MaxWidth = OwnPageMetrics.listWidth(640, args.NewSize.Width);
        var header = new StackPanel();
        DockPanel.SetDock(header, Dock.Top);
        body.Children.Add(header);
        var title = Design.Text("Passwords", "Ink", 21);
        title.FontWeight = FontWeights.SemiBold;
        header.Children.Add(title);
        var tools = new DockPanel { Margin = new Thickness(0, 12, 0, 10) };
        header.Children.Add(tools);
        var add = Button("Add", "Add saved login", () => Edit(null));
        add.Margin = new Thickness(8, 0, 0, 0);
        DockPanel.SetDock(add, Dock.Right);
        tools.Children.Add(add);
        tools.Children.Add(search);
        header.Children.Add(editor);
        site.MaxLength = 2048;
        account.MaxLength = 512;
        Field("_Site", site);
        Field("_Username (optional)", account);
        Field("_Password", secret);
        var editActions = Actions(editor);
        editActions.Children.Add(Button("Cancel", "Cancel editing login", CloseEditor));
        editActions.Children.Add(Button("Save", "Save login", Save));

        var footer = new StackPanel { Margin = new Thickness(0, 10, 0, 0) };
        DockPanel.SetDock(footer, Dock.Bottom);
        body.Children.Add(footer);
        var footerActions = Actions(footer);
        import = Button("Import file…", "Import passwords from CSV", () => _ = Import());
        removeShown = Button("Remove all…", "Remove all saved passwords", () => _ = RemoveShown());
        footerActions.Children.Add(import);
        footerActions.Children.Add(removeShown);
        count.Margin = new Thickness(10, 6, 0, 0);
        count.TextWrapping = TextWrapping.Wrap;
        footerActions.Children.Add(count);
        message.TextWrapping = TextWrapping.Wrap;
        AutomationProperties.SetLiveSetting(message, AutomationLiveSetting.Polite);
        footer.Children.Add(message);

        details.Margin = new Thickness(0, 8, 0, 0);
        DockPanel.SetDock(details, Dock.Bottom);
        body.Children.Add(details);
        details.Children.Add(username);
        password.TextTrimming = TextTrimming.CharacterEllipsis;
        details.Children.Add(password);
        var rowActions = Actions(details);
        show = Button("Show", "Show password", () => _ = UsePassword(false));
        copy = Button("Copy", "Copy password", () => _ = UsePassword(true));
        remove = Button("Remove…", "Remove saved login", RemoveSelected);
        rowActions.Children.Add(show);
        rowActions.Children.Add(copy);
        rowActions.Children.Add(Button("Edit", "Edit saved login", () => Edit(Selected)));
        rowActions.Children.Add(remove);

        var results = new Grid();
        results.Children.Add(sites);
        empty.Margin = new Thickness(8);
        empty.TextWrapping = TextWrapping.Wrap;
        results.Children.Add(empty);
        body.Children.Add(results);
        sites.SetResourceReference(BackgroundProperty, "Wash");
        Design.Use(sites, Control.ForegroundProperty, "Ink");
        Design.Use(sites, Control.BorderBrushProperty, "Hairline");
        AutomationProperties.SetName(sites, "Saved sites");
        ScrollViewer.SetHorizontalScrollBarVisibility(sites, ScrollBarVisibility.Disabled);
        search.TextChanged += (_, _) =>
        {
            siteFilter = null;
            RenderList();
        };
        sites.SelectionChanged += (_, _) => { if (!updating) SelectionChanged(); };
        editor.PreviewKeyDown += (_, args) =>
        {
            if (args.Key == Key.Enter && args.OriginalSource is TextBox or PasswordBox) { args.Handled = true; Save(); }
            if (args.Key == Key.Escape) { args.Handled = true; CloseEditor(); }
        };
        concealTimer.Tick += (_, _) => Conceal();
        Loaded += (_, _) =>
        {
            owner.Deactivated += Deactivated;
            access.Proof.SessionUnavailable += SessionUnavailable;
            Refresh();
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, () => { if (Current() && !IsKeyboardFocusWithin) FocusSearch(); });
        };
        Unloaded += (_, _) =>
        {
            owner.Deactivated -= Deactivated;
            access.Proof.SessionUnavailable -= SessionUnavailable;
            Leave();
        };
        IsVisibleChanged += (_, _) => { if (!IsVisible) Leave(); };

        void Field(string text, Control field)
        {
            var label = new Label { Content = text, Target = field, Padding = new Thickness(0, 0, 0, 3) };
            Design.Use(label, Control.ForegroundProperty, "Ink");
            AutomationProperties.SetLabeledBy(field, label);
            field.Margin = new Thickness(0, 0, 0, 6);
            editor.Children.Add(label);
            editor.Children.Add(field);
        }
    }

    private SavedPasswordEntry? Selected => sites.SelectedItem as SavedPasswordEntry;
    private bool Current() => IsLoaded && IsVisible && isCurrent();
    internal void FocusSearch() => search.Focus();

    internal void FilterSite(SavedLoginSite target)
    {
        search.Text = target.Origin;
        siteFilter = target;
        sites.SelectedItem = null;
        RenderList();
    }

    private void Leave()
    {
        revision++;
        Conceal();
        CloseEditor();
    }

    private void Deactivated(object? sender, EventArgs args)
    {
        secret.Mask();
        Conceal();
    }

    private void SessionUnavailable()
    {
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Send, () =>
        {
            revision++;
            Conceal();
            CloseEditor();
        });
    }

    internal void Conceal()
    {
        if (!revealed) return;
        concealTimer.Stop();
        revealed = false;
        password.Text = Mask;
        show.Content = "Show";
        AutomationProperties.SetName(show, "Show password");
    }

    private void Refresh()
    {
        try { entries = access.Store.List(Profile, out unlisted); }
        catch (Exception error) when (WindowsSavedLoginStore.Unavailable(error))
        {
            entries = [];
            unlisted = 0;
            Announce("Search couldn’t list the saved passwords.");
        }
        RenderList();
    }

    private void RenderList()
    {
        var selected = Selected;
        var query = search.Text.Trim();
        shown = entries.Where(entry => siteFilter is { } target ? entry.Site == target :
            entry.Site.Origin.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            entry.Site.Http?.Realm?.Contains(query, StringComparison.OrdinalIgnoreCase) == true ||
            entry.UserName?.Contains(query, StringComparison.OrdinalIgnoreCase) == true)
            .OrderBy(entry => entry.Site.Origin, StringComparer.OrdinalIgnoreCase)
            .ThenBy(entry => entry.UserName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(entry => entry.UserName, StringComparer.Ordinal).ToArray();
        updating = true;
        sites.ItemsSource = shown;
        if (selected != null && shown.Contains(selected)) sites.SelectedItem = shown.First(entry => entry == selected);
        updating = false;
        sites.Visibility = shown.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        empty.Visibility = shown.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        empty.Text = entries.Count == 0 && unlisted == 0 ? "No saved Search passwords." : "No matching sites or accounts.";
        count.Text = entries.Count == 1 ? "1 password" : $"{entries.Count} passwords";
        count.Text += unlisted == 0 ? "" : " · Fill an older login once to add it to this list.";
        var removal = query.Length == 0 ? "Remove all" : $"Remove {shown.Length}";
        removeShown.Content = removal + "…";
        AutomationProperties.SetName(removeShown, removal + (query.Length != 0 && shown.Length == 1 ? " saved password" : " saved passwords"));
        SelectionChanged();
    }

    private void SelectionChanged()
    {
        revision++;
        Conceal();
        CloseEditor();
        details.Visibility = Selected is null ? Visibility.Collapsed : Visibility.Visible;
        username.Text = Selected?.AccountLabel ?? "";
        SetActions();
    }

    private void SetActions()
    {
        show.IsEnabled = copy.IsEnabled = remove.IsEnabled = !busy && Selected != null;
        removeShown.IsEnabled = !busy && shown.Length != 0;
        import.IsEnabled = !busy;
    }

    private void Edit(SavedPasswordEntry? entry)
    {
        if (!Current() || busy) return;
        Conceal();
        revision++;
        editing = entry;
        site.Text = entry?.Site.Origin ?? siteFilter?.Origin ?? "";
        site.IsReadOnly = entry != null;
        account.Text = entry?.UserName ?? "";
        secret.Clear();
        editor.Visibility = Visibility.Visible;
        if (entry is null) site.Focus();
        else secret.FocusInput();
    }

    private void CloseEditor()
    {
        if (editor.Visibility == Visibility.Collapsed) return;
        revision++;
        secret.Clear();
        account.Clear();
        site.Clear();
        editing = null;
        editor.Visibility = Visibility.Collapsed;
    }

    private void Save()
    {
        if (!Current() || busy || editor.Visibility != Visibility.Visible) return;
        var input = site.Text.Trim();
        var address = input.Contains("://", StringComparison.Ordinal) ? input : "https://" + input;
        if (input.Any(char.IsControl) || !Uri.TryCreate(address, UriKind.Absolute, out var uri) ||
            SavedLoginSite.For(Profile, uri, regular: true) is not { } target)
        {
            Announce("Enter a valid HTTPS site.");
            return;
        }

        try
        {
            var login = new SavedLogin(editing is null ? account.Text.Trim() : account.Text, secret.Password);
            if (!login.IsValid) { Announce("Enter a valid username and password."); return; }
            switch (access.Store.Save(editing?.Site ?? target, login, editing))
            {
                case SavedPasswordWriteResult.Duplicate:
                    Announce("This site already has a saved login with that username.");
                    return;
                case SavedPasswordWriteResult.Changed:
                    CloseEditor();
                    Refresh();
                    Announce("The saved login changed. Select it again to edit it.");
                    return;
            }
            access.Proof.Invalidate();
            CloseEditor();
            Refresh();
            Announce("Login saved in Search.");
        }
        catch (Exception error) when (WindowsSavedLoginStore.Unavailable(error))
        {
            Announce("Search couldn’t save this login.");
        }
    }

    private async Task UsePassword(bool toClipboard)
    {
        if (!toClipboard && revealed) { Conceal(); return; }
        if (!Current() || busy || Selected is not { } target) return;
        Conceal();
        await WithProof((toClipboard ? "copy" : "show") + " the saved Search password for " + target.DisplayLabel, () =>
        {
            if (access.Store.Read(target) is not { IsValid: true } login)
            {
                Refresh();
                Announce("The saved login is no longer available.");
            }
            else if (toClipboard)
            {
                access.Copy(login.Password);
                Announce("Password copied.");
            }
            else
            {
                password.Text = login.Password;
                revealed = true;
                show.Content = "Hide";
                AutomationProperties.SetName(show, "Hide password");
                concealTimer.Start();
            }
        });
    }

    internal async Task Import()
    {
        if (!Current() || busy) return;
        Conceal();
        CloseEditor();
        if (access.ChooseImport() is not { } path || !Current()) return;
        var requestRevision = revision;
        busy = true;
        SetActions();
        var added = 0;
        try
        {
            var (rows, skipped) = await Task.Run(() => ReadFile(path, Profile));
            if (!Current() || revision != requestRevision) return;
            foreach (var (target, login) in rows)
            {
                if (access.Store.Save(target, login) != SavedPasswordWriteResult.Saved) { skipped++; continue; }
                added++;
            }
            Announce($"Imported {added} {(added == 1 ? "password" : "passwords")}." +
                (skipped > 0 ? $" Skipped {skipped} existing or unsupported logins." : ""));
        }
        catch (Exception error) when (WindowsSavedLoginStore.Unavailable(error) ||
            error is ArgumentException or MalformedLineException or NotSupportedException)
        {
            if (Current() && revision == requestRevision)
                Announce(added == 0 ? "Search couldn’t import this passwords file." : $"Search imported {added} passwords before the import stopped.");
        }
        finally
        {
            if (added > 0)
            {
                owner.RecordPasswordImport(added);
                access.Proof.Invalidate();
                Refresh();
            }
            busy = false;
            SetActions();
        }
    }

    private static (List<(SavedLoginSite, SavedLogin)> Rows, int Skipped) ReadFile(string path, string profile)
    {
        var bytes = ImportFile.Read(path);
        try
        {
            using var stream = new MemoryStream(bytes, writable: false);
            using var csv = new TextFieldParser(stream, new UTF8Encoding(false, true))
            {
                Delimiters = [","], HasFieldsEnclosedInQuotes = true, TrimWhiteSpace = false
            };
            var header = csv.ReadFields() ?? [];
            var columns = header.Select(value => value.Trim().ToLowerInvariant()).ToArray();
            var site = Array.FindIndex(columns, name => name is "url" or "origin" or "website" or "login_uri");
            var username = Array.FindIndex(columns, name => name is "username" or "user" or "login_username");
            var password = Array.FindIndex(columns, name => name is "password" or "login_password");
            if (site < 0 || username < 0 || password < 0) throw new InvalidDataException("Missing password CSV columns.");

            var rows = new List<(SavedLoginSite, SavedLogin)>();
            var skipped = 0;
            while (csv.ReadFields() is { } fields)
            {
                if (fields.Length != header.Length || !Uri.TryCreate(fields[site].Trim(), UriKind.Absolute, out var address) ||
                    SavedLoginSite.For(profile, address, regular: true) is not { } target)
                {
                    skipped++;
                    continue;
                }
                var login = new SavedLogin(fields[username], fields[password]);
                if (login.IsValid) rows.Add((target, login));
                else skipped++;
            }
            return (rows, skipped);
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private void RemoveSelected()
    {
        if (!Current() || busy || Selected is not { } target) return;
        Conceal();
        var selectionRevision = revision;
        if (!access.Confirm("Remove this saved Search login?\n\n" + target.DisplayLabel) ||
            !Current() || revision != selectionRevision) return;
        Remove([target]);
    }

    private async Task RemoveShown()
    {
        if (!Current() || busy || shown.Length == 0) return;
        Conceal();
        var selectionRevision = revision;
        var targets = shown;
        var number = targets.Length == 1 ? "1 password" : $"{targets.Length} passwords";
        if (!access.Confirm($"Remove {number} shown here from Search? This can’t be undone.") ||
            !Current() || revision != selectionRevision) return;
        await WithProof("remove " + number + " from Search", () => Remove(targets));
    }

    private void Remove(SavedPasswordEntry[] targets)
    {
        var removed = 0;
        foreach (var target in targets)
        {
            try { if (access.Store.Remove(target)) removed++; }
            catch (Exception error) when (WindowsSavedLoginStore.Unavailable(error)) { }
        }
        if (removed > 0) access.Proof.Invalidate();
        CloseEditor();
        Refresh();
        Announce(removed == targets.Length ? $"Removed {removed} {(removed == 1 ? "password" : "passwords")}." :
            $"Removed {removed} of {targets.Length} saved passwords.");
    }

    private async Task WithProof(string action, Action use)
    {
        var requestRevision = revision;
        bool StillHere() => Current() && revision == requestRevision;
        busy = true;
        SetActions();
        try
        {
            if (!await access.Proof.ManageAsync(StillHere, () => access.Verify(action, StillHere), use) && StillHere())
                Announce("Windows Hello didn’t verify this action.");
        }
        catch (Exception error) when (WindowsSavedLoginStore.Unavailable(error) || error is ExternalException)
        {
            if (StillHere()) Announce("Search couldn’t complete this action.");
        }
        finally
        {
            busy = false;
            SetActions();
        }
    }

    private void Announce(string text)
    {
        message.Text = text;
        UIElementAutomationPeer.CreatePeerForElement(message)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    private static Button Button(string text, string name, Action click)
    {
        var button = Design.Button(text, name, click, "Tile");
        button.Margin = new Thickness(0, 0, 5, 5);
        return button;
    }

    private static WrapPanel Actions(Panel parent)
    {
        var actions = new WrapPanel { Margin = new Thickness(0, 4, 0, 4) };
        parent.Children.Add(actions);
        return actions;
    }
}

internal static class PasswordClipboard
{
    private const string Marker = "Search Saved Password Copy";

    internal static void Copy(string password)
    {
        var marker = Guid.NewGuid().ToByteArray();
        var data = new DataObject();
        data.SetData(DataFormats.UnicodeText, password);
        data.SetData("ExcludeClipboardContentFromMonitorProcessing", new MemoryStream(new byte[4], writable: false));
        data.SetData(Marker, new MemoryStream(marker, writable: false));
        Clipboard.SetDataObject(data, true);
        _ = Expire(marker, GetClipboardSequenceNumber());
    }

    private static async Task Expire(byte[] marker, uint sequence)
    {
        await Task.Delay(TimeSpan.FromSeconds(90));
        var format = RegisterClipboardFormat(Marker);
        if (format == 0) return;
        for (var attempt = 0; attempt < 10 && GetClipboardSequenceNumber() == sequence; attempt++)
        {
            if (OpenClipboard(IntPtr.Zero))
            {
                try
                {
                    // Keep the clipboard locked across the ownership check and clear.
                    if (GetClipboardSequenceNumber() == sequence && HasMarker(format, marker)) EmptyClipboard();
                }
                finally { CloseClipboard(); }
                return;
            }
            await Task.Delay(250);
        }
    }

    private static bool HasMarker(uint format, byte[] marker)
    {
        var memory = GetClipboardData(format);
        if (memory == IntPtr.Zero || GlobalSize(memory) < (nuint)marker.Length) return false;
        var address = GlobalLock(memory);
        if (address == IntPtr.Zero) return false;
        try
        {
            var value = new byte[marker.Length];
            Marshal.Copy(address, value, 0, value.Length);
            return value.AsSpan().SequenceEqual(marker);
        }
        finally { GlobalUnlock(memory); }
    }

    [DllImport("user32.dll")] private static extern uint GetClipboardSequenceNumber();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern uint RegisterClipboardFormat(string format);
    [DllImport("user32.dll")] private static extern bool OpenClipboard(IntPtr window);
    [DllImport("user32.dll")] private static extern bool CloseClipboard();
    [DllImport("user32.dll")] private static extern bool EmptyClipboard();
    [DllImport("user32.dll")] private static extern IntPtr GetClipboardData(uint format);
    [DllImport("kernel32.dll")] private static extern nuint GlobalSize(IntPtr memory);
    [DllImport("kernel32.dll")] private static extern IntPtr GlobalLock(IntPtr memory);
    [DllImport("kernel32.dll")] private static extern bool GlobalUnlock(IntPtr memory);
}
