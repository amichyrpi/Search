using System.Runtime.InteropServices;
using System.Windows.Automation;
using Microsoft.Web.WebView2.Core;

namespace Search.Windows;

internal sealed partial class WpfSettings
{
    private const string ProfileExtensionsTitle = "Separate extensions by profile";
    private bool MultipleExtensionProfiles => app.ManagedProfileSpaces()
        .Any(space => space.SeparateSignIns || App.ProfileName(space.Profile) != "Default");

    private string ProfileExtensionsDetail(bool available)
    {
        if (!available) return "Available with another profile or a space with separate sign-ins.";
        var personal = app.PersonalProfileName;
        if (Prefs.ProfileExtensions != app.SeparateProfileExtensions)
            return Prefs.ProfileExtensions
                ? $"Restart Search to stop offering copies from {personal} and pause shared pins and update notices. WebView2 keeps each profile's extension runtime separate."
                : $"Restart Search to offer copies from {personal} and resume shared pins and update notices. WebView2 keeps each profile's extension runtime separate.";
        return app.SeparateProfileExtensions
            ? "WebView2 keeps each profile's extension runtime separate. Install extensions in each profile; each installation keeps its own data and permissions. Changes take effect after restart."
            : $"WebView2 keeps each profile's extension runtime separate. Approve copies from {personal} in other profiles or spaces with separate sign-ins. New copies share toolbar pin changes and update notices. Data and permissions stay separate. Changes take effect after restart.";
    }

    private FrameworkElement ProfileExtensionsToggle(bool available)
    {
        var toggle = Design.Toggle(ProfileExtensionsTitle, Prefs.ProfileExtensions);
        toggle.IsEnabled = available;
        AutomationProperties.SetAutomationId(toggle, "profiles.extensions");
        AutomationProperties.SetHelpText(toggle, ProfileExtensionsDetail(available));
        toggle.Click += (_, _) =>
        {
            Prefs.ProfileExtensions = toggle.IsChecked == true;
            Changed();
            Render();
        };
        return toggle;
    }

    private void ProfileExtensionsRow(bool available) => Row(ProfileExtensionsTitle, ProfileExtensionsToggle(available),
        presentation: ("puzzlepiece.extension", ProfileExtensionsDetail(available)));

    private FrameworkElement ProfileExtensionsLine()
    {
        var line = new StackPanel();
        line.Children.Add(LabeledSettingLine(ProfileExtensionsTitle, ProfileExtensionsToggle(true)));
        var detail = Design.Text(ProfileExtensionsDetail(true), "Muted", 11.5);
        detail.TextWrapping = TextWrapping.Wrap;
        line.Children.Add(detail);
        return line;
    }

    private void ProfileRows(bool showExtensions)
    {
        Row("Profiles", Design.Button(Design.Text("New Profile…"), "New profile space", () =>
        {
            browser.CreateSpace(true);
            Render();
        }), below: showExtensions ? ProfileExtensionsLine() : null);
        foreach (var removal in app.PendingProfileRemovals)
        {
            var retry = Design.ActionPill("Retry", "Finish deleting " + removal.Name, () =>
                FinishProfileRemoval(removal.Profile, removal.Name, retry: true));
            Row(removal.Name, retry, subrow: "Deletion is incomplete.");
        }
        var profiles = app.ManagedProfileSpaces()
            .GroupBy(space => App.ProfileName(space.Profile), StringComparer.OrdinalIgnoreCase).ToArray();
        if (profiles.Length < 2 && !profiles.Any(profile => ProfileRemoval.CanRemove(profile.Key))) return;
        for (var index = 0; index < profiles.Length; index++)
        {
            var profile = profiles[index];
            var id = profile.Key;
            var library = app.Library(id);
            var name = library.ProfileLabel ?? (id == "Default" ? "Personal" : profile.First().Name);
            var current = string.Equals(browser.CurrentProfile, id, StringComparison.OrdinalIgnoreCase);
            var actions = new WrapPanel();
            var position = index;
            Arrow(-1, "chevron.up", "up");
            Arrow(1, "chevron.down", "down");
            if (!current) Pill("Open", "Open " + name, () => app.ActivateProfile(id), "OpenProfile" + id);
            Pill("Rename…", "Rename " + name, () =>
            {
                if (browser.AskText("Rename Profile", name)?.Trim() is not { Length: > 0 } label || label == name) return;
                library.ProfileLabel = label;
                app.SpacesChanged();
                Render();
            });
            if (ProfileRemoval.CanRemove(id))
                Pill("Delete…", "Delete " + name, () => FinishProfileRemoval(id, name, retry: false), "DeleteProfile" + id);
            Row(name + (current ? " — this window" : ""), actions, subrow: string.Join(", ", profile.Select(s => s.Name)));

            void Pill(string label, string help, Action run, string? automationId = null)
            {
                var button = Design.ActionPill(label, help, run);
                if (automationId != null) AutomationProperties.SetAutomationId(button, automationId);
                button.Margin = new Thickness(6, 0, 0, 0);
                actions.Children.Add(button);
            }

            void Arrow(int step, string icon, string direction)
            {
                var target = position + step;
                var button = Design.Button(Symbols.Draw(icon, "Muted", 11), $"Move {name} {direction}", () =>
                {
                    if (target < 0 || target >= profiles.Length) return;
                    // Keep the chooser and Settings in the same profile order.
                    var order = Prefs.OneWindowProfileOrder.Concat(profiles.Select(p => p.Key))
                        .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                    var from = order.IndexOf(id);
                    var to = order.IndexOf(profiles[target].Key);
                    if (from < 0 || to < 0) return;
                    (order[from], order[to]) = (order[to], order[from]);
                    Prefs.OneWindowProfileOrder = order;
                    app.SpacesChanged();
                    Render();
                });
                AutomationProperties.SetAutomationId(button, "ProfileOrder" + id + direction);
                button.Width = button.Height = button.MinHeight = 24;
                button.Padding = new Thickness(0);
                button.Margin = new Thickness(0, 0, 4, 0);
                button.IsEnabled = target >= 0 && target < profiles.Length;
                actions.Children.Add(button);
            }
        }
    }

    private async void FinishProfileRemoval(string profile, string name, bool retry)
    {
        await browser.RequestProfileRemoval(profile, name, retry);
        if (!browser.IsClosed) Render();
    }
}

internal sealed partial class App
{
    private const string ProfileRemovalsFile = "profile-removals";
    private readonly List<ProfileRemoval> pendingProfileRemovals = [];
    private readonly HashSet<string> retiredProfiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> retiredProfileStores = new(StringComparer.OrdinalIgnoreCase);
    private bool removingProfile;

    internal IReadOnlyList<ProfileRemoval> PendingProfileRemovals => pendingProfileRemovals;
    internal bool IsRetiredProfile(string profile) => retiredProfiles.Contains(profile);
    internal bool IsRetiredProfileStore(string storeName) => retiredProfileStores.Contains(storeName);

    private readonly Dictionary<string, StoredProfile> profileLayouts = new(StringComparer.OrdinalIgnoreCase);

    internal void LoadProfileLayouts(IEnumerable<WindowSession> sessions) =>
        LoadProfileLayouts(sessions, store.Read<List<StoredProfile>>("profiles", () => []));

    private void LoadProfileLayouts(IEnumerable<WindowSession> sessions, IEnumerable<StoredProfile> profiles)
    {
        profileLayouts.Clear();
        foreach (var layout in profiles)
            if (layout?.Open(true) != null && !IsRetiredProfile(layout.Profile))
                profileLayouts.TryAdd(layout.Profile, layout);

        // Recover layouts created before profiles had their own file.
        var previous = sessions.Concat(RecentlyClosedWindows.Entries.OrderByDescending(row => row.At)
            .Select(row => row.Session)).SelectMany(OneWindow.Members);
        foreach (var session in previous.Where(item => !item.PrivateWindow))
            foreach (var layout in StoredProfile.Capture(session.Spaces, session.SpaceId))
                if (!IsRetiredProfile(layout.Profile)) profileLayouts.TryAdd(layout.Profile, layout);
    }

    private void RememberProfileLayout(BrowserWindow window)
    {
        if (window.PrivateWindow || window.Transient) return;
        foreach (var layout in StoredProfile.Capture(window.SpaceRows, window.ActiveProfileSpace.Id))
            if (!IsRetiredProfile(layout.Profile)) profileLayouts[layout.Profile] = layout;
    }

    internal void SaveProfileLayouts()
    {
        foreach (var window in windows.OrderBy(window => window == front))
            RememberProfileLayout(window);
        store.Autosave("profiles", profileLayouts.Values.ToArray(), keepBackup: pendingProfileRemovals.Count == 0);
    }

    internal IEnumerable<Workspace> ManagedProfileSpaces()
    {
        var open = LinkSpaces().ToArray();
        var ids = open.Select(space => space.Profile).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var closed = ClosedProfileSpaces().Where(space => ProfileRemoval.CanRemove(space.Profile) &&
            !ids.Contains(space.Profile)).DistinctBy(space => (space.Profile, space.Id));
        return open.Concat(closed).OrderBy(space =>
        {
            var position = Prefs.OneWindowProfileOrder.IndexOf(space.Profile);
            return position >= 0 ? position : space.Profile == "Default" ? -1 : int.MaxValue;
        });
    }

    private void RestoreProfileRemovals(List<WindowSession> session, IEnumerable<ProfileRemoval> removals)
    {
        pendingProfileRemovals.AddRange(removals
            .Where(item => item != null && ProfileRemoval.CanRemove(item.Profile) && item.Spaces != null && item.ObservedStores != null));
        foreach (var removal in pendingProfileRemovals)
        {
            RetireProfile(removal);
            var ids = removal.RemovedSpaceIds(session.SelectMany(OneWindow.Members).SelectMany(window => window.Spaces)
                .Concat(RememberedProfileSpaces(RecentlyClosedWindows)));
            removal.PrunePreferences(Prefs, ids);
            removal.PruneWindows(session);
            RecentlyClosedWindows.RemoveProfile(removal);
            purgeSessionBackup = true;
        }
    }

    private static IEnumerable<Workspace> RememberedProfileSpaces(ClosedWindows history) =>
        history.Entries.SelectMany(entry => OneWindow.Members(entry.Session)).SelectMany(session => session.Spaces);

    internal IEnumerable<Workspace> ClosedProfileSpaces() =>
        profileLayouts.Values.SelectMany(layout => layout.Open(true)?.Spaces ?? [])
            .Concat(closedWindows.SelectMany(OneWindow.Members).SelectMany(session => session.Spaces))
            .Concat(RememberedProfileSpaces(RecentlyClosedWindows)).Where(space => !IsRetiredProfile(space.Profile));

    private IEnumerable<Workspace> ProfileRemovalSpaces() =>
        windows.SelectMany(window => window.SpaceRows)
            .Concat(ClosedProfileSpaces());

    private IEnumerable<Workspace> StoredProfileRemovalSpaces() =>
        store.Read<List<WindowSession>>("session", () => []).Concat(store.ReadBackup<List<WindowSession>>("session", () => []))
            .SelectMany(OneWindow.Members).SelectMany(session => session.Spaces)
            .Concat(RememberedProfileSpaces(store.Read("closed-windows", () => new ClosedWindows())))
            .Concat(RememberedProfileSpaces(store.ReadBackup("closed-windows", () => new ClosedWindows())));

    private void RetireProfile(ProfileRemoval removal)
    {
        profileLayouts.Remove(removal.Profile);
        retiredProfiles.Add(removal.Profile);
        retiredProfileStores.UnionWith(removal.Stores());
    }

    internal async Task RemoveProfileAsync(BrowserWindow owner, string profile, string name, bool retry)
    {
        if (!ProfileRemoval.CanRemove(profile) || removingProfile || IsExiting || owner.IsClosed) return;
        removingProfile = true;
        await SignInGate.WaitAsync();
        try
        {
            if (IsExiting || owner.IsClosed) return;
            var removal = pendingProfileRemovals.Find(item => item.Owns(profile));
            var target = new ProfileRemoval(profile, name, []);
            if (removal == null && (retry || IsRetiredProfile(profile) || !LinkSpaces().Concat(ClosedProfileSpaces())
                    .Any(space => target.Owns(space.Profile)))) return;
            if (removal == null && (!windows.ToArray().All(window => window.ConfirmProfileDocuments(target)) || IsExiting)) return;
            var known = StoredProfileRemovalSpaces().ToList();
            if (removal == null)
            {
                known.AddRange(ProfileRemovalSpaces());
                var otherStores = known.Where(space => !target.Owns(space.Profile))
                    .Select(space => space.SignInStore(ProfileName(space.Profile))).ToHashSet(StringComparer.OrdinalIgnoreCase);
                removal = ProfileRemoval.Capture(profile, name, known) with
                {
                    // A popup can still use a separate store after its space has closed.
                    ObservedStores = windows.SelectMany(window => window.LiveProfileStores(target))
                        .Where(storeName => !otherStores.Contains(storeName)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray()
                };
                store.Write(ProfileRemovalsFile, pendingProfileRemovals.Append(removal).ToArray(), keepBackup: false);
                pendingProfileRemovals.Add(removal);
                RetireProfile(removal);
            }

            var spaces = removal.RemovedSpaceIds(ProfileRemovalSpaces().Concat(known));
            Fetches.ForgetProfile(removal, spaces);
            CloseProfileWindows(removal);
            removal.PruneWindows(closedWindows);
            RecentlyClosedWindows.RemoveProfile(removal);
            removal.PrunePreferences(Prefs, spaces);
            foreach (var key in sharedSites.Keys.Where(removal.Owns).ToArray()) sharedSites.Remove(key);
            foreach (var key in SignInVersions.Keys.Where(key => removal.Owns(key.Profile)).ToArray()) SignInVersions.Remove(key);
            if (sharedSites.Values.All(sites => sites.Count == 0)) sharedSignInTimer?.Stop();
            libraries.Remove(profile);
            purgeLibraryBackups.Remove(profile);
            TileIcons.Forget(profile);
            ForgetProfileArchives(removal);
            SpacesChanged();

            SaveProfileLayouts();
            store.Write("preferences", Prefs, keepBackup: false);
            store.Write("session", Prefs.RestoreSession ? SavedWindows() : [], keepBackup: false);
            store.Write("closed-windows", RecentlyClosedWindows, keepBackup: false);
            RecentlyClosedWindows.Saved();
            DeleteProfileFile("library-" + profile);
            DeleteProfileFile("shared-signins-" + profile);
            if (folderSync != null) await folderSync.ForgetLocalProfileAsync(profile);
            if (IsExiting) return;

            var host = NextRegularWindow() ?? throw new InvalidOperationException("Open a Search window to finish deleting the profile.");
            foreach (var storeName in removal.Stores())
            {
                foreach (var window in windows.ToArray()) await window.ReleaseProfileSettings(storeName);
                if (IsExiting) return;
                if (windows.Any(window => !window.IsClosed && window.HasSignInStorePage(storeName)))
                    throw new InvalidOperationException("A Search page is still using one of this profile's sign-in stores.");
                await host.DeleteProfileStore(storeName);
            }

            store.Write(ProfileRemovalsFile, pendingProfileRemovals.Where(item => item != removal).ToArray(), keepBackup: false);
            pendingProfileRemovals.Remove(removal);
            if (!host.IsClosed) host.Status($"Deleted “{name}”.");
        }
        catch (Exception error) when (!IsTest && ProfileRemovalError(error))
        {
            var message = pendingProfileRemovals.Any(item => item.Owns(profile))
                ? $"Search couldn't finish deleting “{name}”. Use Retry under Spaces & Pins.\n\n{error.Message}"
                : $"Search couldn't delete “{name}”.\n\n{error.Message}";
            var host = !owner.IsClosed && owner.IsVisible ? owner : NextRegularWindow();
            if (host is { IsVisible: true } && !IsExiting)
                MessageBox.Show(host, message, "Delete profile", MessageBoxButton.OK, MessageBoxImage.Error);
            else if (!IsExiting)
                MessageBox.Show(message, "Delete profile", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            SignInGate.Release();
            removingProfile = false;
        }
    }

    private void DeleteProfileFile(string name)
    {
        var file = Path.Combine(DataPath, name + ".json");
        File.Delete(file);
        store.PurgeRecoveryFiles(name);
    }

    internal static bool ProfileRemovalError(Exception error) => error is IOException or UnauthorizedAccessException or
        InvalidOperationException or ArgumentException or COMException or NotSupportedException or NotImplementedException;

    internal void CloseProfileWindows(ProfileRemoval removal)
    {
        if (GlobalField is { } launcher && removal.Owns(launcher.Profile)) launcher.Dismiss(false, keepDraft: false);
        var affected = windows.Where(window => window.SpaceRows.Any(space => removal.Owns(space.Profile))).ToArray();
        var closing = affected.Where(window => window.SpaceRows.All(space => removal.Owns(space.Profile))).ToHashSet();
        if (closing.Any(window => window.CanMergeProfiles) && !ProfileWindows.Any(window => !closing.Contains(window)))
            OpenWindow(new WindowSession { Spaces = [new Workspace()] });

        foreach (var window in affected.Where(window => !closing.Contains(window))) window.RemoveProfileSpaces(removal);
        var groups = closing.Where(window => window.ProfileMergeId != null).GroupBy(window => window.ProfileMergeId)
            .Select(group => (Head: group.FirstOrDefault(window => !window.IsTucked),
                Kept: ProfileSiblings(group.First()).Where(window => !closing.Contains(window)).ToArray())).ToArray();
        foreach (var (head, kept) in groups)
            if (head != null && kept.Length != 0 && kept.All(window => window.IsTucked))
                JoinProfileWindows(head, kept[0]);

        foreach (var window in closing)
        {
            if (window.IsClosed) continue;
            closingProfileWindows.Add(window);
            window.CloseForProfileRemoval();
            if (!window.IsClosed)
            {
                closingProfileWindows.Remove(window);
                throw new InvalidOperationException("A Search window couldn't close.");
            }
        }
        foreach (var (_, kept) in groups)
        {
            if (kept.Length == 1) kept[0].SetProfileMerge(null, tucked: false);
            kept.FirstOrDefault(window => !window.IsTucked)?.RefreshPlayers();
        }
        if (front?.IsClosed == true) front = NextRegularWindow();
    }
}

internal sealed partial class BrowserWindow
{
    private bool discardingProfile;

    internal async Task RequestProfileRemoval(string profile, string name, bool retry = false)
    {
        if (!ProfileRemoval.CanRemove(profile) || closed || app.IsTest || app.IsExiting) return;
        if (!retry && MessageBox.Show(this,
                $"Delete “{name}”?\n\nThis closes its windows and deletes its spaces, tabs, pins, history, bookmarks, sign-ins and site data from this PC.",
                "Delete profile", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;
        await app.RemoveProfileAsync(this, profile, name, retry);
    }

    internal bool ConfirmProfileDocuments(ProfileRemoval removal) =>
        SpaceRows.Where(space => removal.Owns(space.Profile)).SelectMany(space => space.Tabs).ToArray().All(CanCloseDocument);

    internal IEnumerable<string> LiveProfileStores(ProfileRemoval removal) =>
        web.Values.Concat(peekStacks.Values.SelectMany(stack => stack))
            .Where(page => !page.IsDisposed && !page.Tab.Private && removal.Owns(page.Profile)).Select(page => page.RuntimeProfile);

    internal void CloseForProfileRemoval()
    {
        discardingProfile = true;
        try { CloseRequested(); }
        finally { discardingProfile = false; }
    }

    internal void RemoveProfileSpaces(ProfileRemoval removal)
    {
        var spaces = SpaceRows.Where(space => removal.Owns(space.Profile)).ToArray();
        if (spaces.Contains(browser.Space))
            ChangeLocalSpace(SpaceRows.First(space => !removal.Owns(space.Profile)));
        foreach (var tab in spaces.SelectMany(space => space.Tabs)) ReleasePage(tab);
        browser.ForgetCloseUndo();
        browser.ForgetSplitUndo();
        removal.PruneSpaces(browser.Session);
        RefreshSpaceChrome();
    }

    internal async Task ReleaseProfileSettings(string profile)
    {
        searchRequests.Reset();
        foreach (var key in settingsProfiles.Keys.Where(key => string.Equals(key, profile, StringComparison.OrdinalIgnoreCase)).ToArray())
        {
            if (!settingsProfiles.Remove(key, out var initializer)) continue;
            try { (await initializer).Close(); }
            catch (Exception error) when (App.ProfileRemovalError(error)) { }
        }
    }

    internal async Task DeleteProfileStore(string storeName)
    {
        const int DeletePending = unchecked((int)0x8007012F);
        CoreWebView2Controller controller;
        // Match the WPF tabs' controller type when opening a store in the running browser process.
        try { controller = await CreateSettingsProfile(storeName, composition: true); }
        // The runtime has already accepted deletion and will retry removal of its files.
        catch (Exception error) when (error.HResult == DeletePending) { return; }
        try
        {
            var profile = controller.CoreWebView2.Profile;
            if (profile.IsInPrivateModeEnabled || !string.Equals(profile.ProfileName, storeName, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The selected sign-in store changed.");
            profile.Delete();
        }
        finally
        {
            try { controller.Close(); }
            catch (Exception error) when (App.ProfileRemovalError(error)) { }
        }
    }
}
