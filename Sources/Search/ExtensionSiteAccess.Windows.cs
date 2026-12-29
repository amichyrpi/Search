using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows.Automation;
using Microsoft.Web.WebView2.Core;

namespace Search.Windows;

internal static class ExtensionSiteAccessView
{
    internal const string Title = "Site access and compatibility";
    internal const string ProfileControl = "Required site access comes from the extension manifest. Disable the extension in this profile to stop it on all sites.";

    // These decisions belong to the extension's own origin. They say nothing
    // about which sites its scripts can reach. Some runtimes only return web
    // origins, so offer a reset only for decisions WebView2 actually reports.
    internal static async Task SavedPermissions(StackPanel host, CoreWebView2Profile profile, string id, Func<bool> current)
    {
        try
        {
            if (!current() || profile.IsInPrivateModeEnabled) return;
            var saved = await profile.GetNonDefaultPermissionSettingsAsync();
            if (!current()) return;
            host.Children.Clear();
            foreach (var item in saved)
            {
                if (item.PermissionState == CoreWebView2PermissionState.Default ||
                    !Uri.TryCreate(item.PermissionOrigin, UriKind.Absolute, out var origin) ||
                    !ExtensionEntry.Owns(id, origin) || WpfSettings.PermissionName(item.PermissionKind) is not { } name) continue;

                if (host.Children.Count == 0) host.Children.Add(Design.Text("Saved permissions for extension pages", "Ink", 12));
                var row = new DockPanel { Margin = new Thickness(0, 3, 0, 3) };
                var state = item.PermissionState == CoreWebView2PermissionState.Allow ? "Allowed" : "Denied";
                var reset = Design.ActionPill("Reset", $"Reset {name} for this extension", async () =>
                {
                    if (!current() || !row.IsVisible || !host.IsEnabled) return;
                    host.IsEnabled = false;
                    try
                    {
                        await profile.SetPermissionStateAsync(item.PermissionKind, item.PermissionOrigin, CoreWebView2PermissionState.Default);
                        await SavedPermissions(host, profile, id, current);
                    }
                    catch (Exception error) when (error is COMException or InvalidOperationException or ArgumentException or NotImplementedException)
                    {
                        if (current()) Failed();
                    }
                    finally { host.IsEnabled = true; }
                });
                AutomationProperties.SetAutomationId(reset, $"ExtensionReset-{id}-{item.PermissionKind}");
                DockPanel.SetDock(reset, Dock.Right);
                row.Children.Add(reset);
                row.Children.Add(Design.Text($"{name} · {state}", "Muted", 12));
                host.Children.Add(row);
            }
        }
        catch (Exception error) when (error is COMException or InvalidOperationException or NotImplementedException)
        {
            if (current()) Failed();
        }

        void Failed()
        {
            host.Children.Clear();
            host.Children.Add(Design.Text("Saved extension permissions are unavailable.", "Muted", 12));
        }
    }

    internal static ExtensionSiteAccess? Manifest(ExtensionCatalog library, string id, bool refresh = false)
    {
        if (!refresh && library.ExtensionPages.GetValueOrDefault(id)?.SiteAccess is { } saved) return saved;
        if (!library.ExtensionFolders.TryGetValue(id, out var folder)) return null;

        try
        {
            var file = new FileInfo(Path.Combine(folder, "manifest.json"));
            if (file is { Exists: true, Length: > 0 and <= 1048576 } && !file.Attributes.HasFlag(FileAttributes.ReparsePoint))
                return ExtensionEntry.Read("", File.ReadAllText(file.FullName)).SiteAccess;
        }
        catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException or ArgumentException) { }
        return null;
    }

    internal static StackPanel Details(ExtensionSiteAccess? manifest, bool enabled, Uri? page = null)
    {
        var details = new StackPanel();
        AddText(enabled ? "Enabled in this profile" : "Disabled in this profile", "Ink");
        if (manifest is null)
        {
            AddText(ProfileControl);
            AddText("Manifest details are unavailable for this installation.");
            return details;
        }

        if (page is { IsAbsoluteUri: true, Scheme: "http" or "https" })
        {
            var requests = manifest.RequestsFor(page);
            var matches = new List<string>();
            if (requests.HasFlag(ExtensionSiteRequests.RequiredHost)) matches.Add("requested host access");
            if (requests.HasFlag(ExtensionSiteRequests.OptionalHost)) matches.Add("optional host access");
            if (requests.HasFlag(ExtensionSiteRequests.ContentScript)) matches.Add("a content script declaration");
            if (requests.HasFlag(ExtensionSiteRequests.ExternalMessaging)) matches.Add("external messaging");
            AddText(matches.Count == 0 ? "No listed website pattern matches this page."
                : "This page matches " + string.Join(", ", matches) + ".", "Ink");
        }
        AddText(ProfileControl);

        if (Declares("nativeMessaging"))
        {
            AddText("Native messaging", "Ink");
            AddText("The extension requests communication with a companion desktop app. WebView2 handles native messaging, and a connection requires a compatible host registered for the extension.");
        }

        if (manifest.LocalFileNotice != null || page is { IsAbsoluteUri: true, IsFile: true })
        {
            AddText("Local files", "Ink");
            AddText(manifest.LocalFileNotice ?? "Website permissions do not determine access to this local file.");
        }

        foreach (var notice in manifest.CompatibilityNotices()) AddText(notice);

        if (manifest.RequiredHosts.Count + manifest.OptionalHosts.Count + manifest.ContentScripts.Count + manifest.ExternalSites.Count == 0)
            AddText("No website patterns are declared in the manifest.");
        else
        {
            AddList("Requested host access", manifest.RequiredHosts);
            AddList("Optional host access", manifest.OptionalHosts);
            AddList("Sites that can message this extension", manifest.ExternalSites);
            if (manifest.RequiredHosts.Count + manifest.OptionalHosts.Count > 0)
                AddText("Host permissions apply to matching origins regardless of the path in the pattern.");
            if (manifest.ContentScripts.Count > 0)
            {
                AddText("Declared content scripts", "Ink");
                foreach (var script in manifest.ContentScripts) AddText(DescribeScript(script), indent: 8);
            }
            AddText("These are manifest declarations, not editable site grants.");
        }

        AddList("Requested extension APIs", manifest.RequiredApis);
        AddList("Optional extension APIs", manifest.OptionalApis);
        if (Declares("activeTab"))
            AddText("activeTab requests temporary access to a tab after a qualifying extension action. WebView2 decides when that access is granted.");

        return details;

        bool Declares(string permission) => manifest.RequiredApis.Contains(permission, StringComparer.Ordinal) ||
            manifest.OptionalApis.Contains(permission, StringComparer.Ordinal);

        void AddList(string heading, IReadOnlyList<string> values)
        {
            if (values.Count == 0) return;
            AddText(heading, "Ink");
            AddText(string.Join("\n", values.Select(Address.Clean)), indent: 8);
        }

        void AddText(string content, string tone = "Muted", double indent = 0)
        {
            var label = Design.Text(content, tone, 12);
            label.TextWrapping = TextWrapping.Wrap;
            label.TextTrimming = TextTrimming.None;
            label.Margin = new Thickness(indent, 0, 0, 4);
            details.Children.Add(label);
        }
    }

    private static string DescribeScript(ExtensionSiteScript script)
    {
        var rows = new List<string> { "Matches  " + Patterns(script.Matches) };
        if (script.ExcludeMatches.Count > 0) rows.Add("Excluded patterns  " + Patterns(script.ExcludeMatches));
        if (script.IncludeGlobs.Count > 0) rows.Add("Included URL filters  " + Patterns(script.IncludeGlobs));
        if (script.ExcludeGlobs.Count > 0) rows.Add("Excluded URL filters  " + Patterns(script.ExcludeGlobs));
        if (script.AllFrames) rows.Add("Includes matching subframes.");
        if (script.MatchAboutBlank) rows.Add("Includes blank frames opened by matching pages.");
        if (script.MatchOriginAsFallback) rows.Add("Includes related frames based on their initiating origin.");
        return string.Join("\n", rows);

        static string Patterns(IEnumerable<string> values) => string.Join(", ", values.Select(Address.Clean));
    }
}

internal sealed partial class WpfSettings
{
    private FrameworkElement InstalledExtension(StackPanel host, ExtensionCatalog library, CoreWebView2BrowserExtension extension)
    {
        var id = extension.Id;
        var name = Address.Clean(extension.Name);
        var entry = library.ExtensionPages.GetValueOrDefault(id);
        var folder = library.ExtensionFolders.GetValueOrDefault(id);
        var managed = entry?.Version != null && ExtensionStore.Managed(ExtensionsDirectory, id, folder);
        var body = new StackPanel();
        var row = new Border { Child = body, Background = Brushes.Transparent, Padding = new Thickness(14, 10, 14, 10) };
        row.MouseEnter += (_, _) => Design.Use(row, Border.BackgroundProperty, "Hover");
        row.MouseLeave += (_, _) => row.Background = Brushes.Transparent;
        AutomationProperties.SetAutomationId(row, "ExtensionRow-" + id);
        var line = new DockPanel();
        body.Children.Add(line);
        var enabled = Design.Toggle("Toggle " + name, extension.IsEnabled);
        AutomationProperties.SetAutomationId(enabled, "ExtensionEnabled-" + id);
        enabled.Checked += ToggleEnabled;
        enabled.Unchecked += ToggleEnabled;
        async void ToggleEnabled(object sender, RoutedEventArgs args)
        {
            if (!Current()) return;
            enabled.IsEnabled = false;
            try
            {
                await app.SetExtensionEnabled(library, extension, entry, enabled.IsChecked == true);
                await FillExtensions(host, library);
            }
            catch (Exception error) when (error is InvalidOperationException or COMException or NotImplementedException or
                IOException or UnauthorizedAccessException)
            {
                message.Text = error.Message;
            }
            finally
            {
                // A successful refresh replaces the entire row. Undo a failed switch in place.
                if (row.IsVisible) enabled.IsChecked = enabled.IsChecked != true;
                enabled.IsEnabled = true;
            }
        }
        DockPanel.SetDock(enabled, Dock.Right);
        line.Children.Add(enabled);

        var details = new ContentControl { Visibility = Visibility.Collapsed, Margin = new Thickness(34, 8, 0, 0) };
        AutomationProperties.SetAutomationId(details, "ExtensionSiteAccess-" + id);
        body.Children.Add(details);
        var more = Design.Button(Design.Text("•••", "Muted", 11), "More for " + name, () => OpenMenu(row));
        AutomationProperties.SetAutomationId(more, "ExtensionMore-" + id);
        more.MinHeight = 0;
        more.Width = more.Height = 26;
        more.Padding = new Thickness(0);
        more.Margin = new Thickness(8, 0, 10, 0);
        DockPanel.SetDock(more, Dock.Right);
        line.Children.Add(more);
        var icon = new Grid { Width = 22, Height = 22, Margin = new Thickness(0, 0, 12, 0) };
        icon.Children.Add(entry != null && browser.ExtensionImage(library, id, entry, 22, false) is { } image
            ? image : Symbols.Draw("puzzlepiece.extension", "Muted", 18));
        line.Children.Add(icon);
        var labels = new StackPanel();
        var title = Design.Text(name, "Ink", 13);
        title.TextTrimming = TextTrimming.CharacterEllipsis;
        labels.Children.Add(title);
        var source = entry?.UnpackedSource is { } original ? $"Copy of {Path.GetFileName(original)}" :
            folder == null ? "This profile" : ChromeExtensionPackage.IsManagedInstall(ExtensionsDirectory, folder)
            ? "Chrome Web Store" : $"From “{Path.GetFileName(Path.TrimEndingDirectorySeparator(folder))}”";
        var detail = Design.Text(entry?.Version is { Length: > 0 } version ? $"Version {version} · {source}" : source, "Muted", 11.5);
        detail.TextTrimming = TextTrimming.CharacterEllipsis;
        detail.ToolTip = entry?.UnpackedSource ?? folder;
        detail.Margin = new Thickness(0, 2, 0, 0);
        labels.Children.Add(detail);
        line.Children.Add(labels);
        if (managed && entry?.Update?.Available is { } offered && ExtensionUpdate.Newer(offered, entry.Version))
        {
            var review = Design.Button($"Review Update…  {offered}", "Review Update", () => RunUpdate(review: true), "Tile");
            AutomationProperties.SetAutomationId(review, "ReviewExtensionUpdate-" + id);
            review.HorizontalAlignment = HorizontalAlignment.Left;
            review.Margin = new Thickness(34, 8, 0, 0);
            body.Children.Add(review);
        }
        row.ContextMenuOpening += (_, args) =>
        {
            args.Handled = true;
            OpenMenu(row);
        };
        return row;

        bool Current() => row.IsVisible && enabled.IsEnabled && browser.ExtensionsAvailable && browser.CurrentExtensions == library;

        async void Reload()
        {
            if (!Current() || entry == null) return;
            row.IsEnabled = false;
            try
            {
                message.Text = "Reloading extension…";
                var result = await browser.ReloadExtension(library, id, entry, () => row.IsVisible);
                if (!host.IsVisible || browser.CurrentExtensions != library) return;
                message.Text = result;
                await FillExtensions(host, library);
            }
            finally { row.IsEnabled = true; }
        }

        async void RunUpdate(bool review)
        {
            if (!Current() || entry == null || !ReferenceEquals(library.ExtensionPages.GetValueOrDefault(id), entry)) return;
            var store = browser.CurrentSignInStore;
            row.IsEnabled = false;
            try
            {
                message.Text = review ? "Verifying update…" : "Checking the Chrome Web Store…";
                var result = review
                    ? await browser.ReviewExtensionUpdate(library, id, entry, () => row.IsVisible && browser.CurrentSignInStore == store)
                    : await app.CheckExtensionUpdate(store, library, id, entry);
                if (!host.IsVisible || browser.CurrentExtensions != library) return;
                message.Text = result;
                await FillExtensions(host, library);
            }
            finally { row.IsEnabled = true; }
        }

        void OpenMenu(FrameworkElement anchor)
        {
            if (!Current()) return;
            var actions = new List<(string, Action?)>();
            if (entry is { Enabled: true } && ReferenceEquals(library.ExtensionPages.GetValueOrDefault(id), entry))
            {
                actions.Add((entry.Pinned ? "Unpin" : "Pin to Toolbar", () =>
                {
                    if (Current()) browser.PinExtension(id, entry, !entry.Pinned);
                }));
                if (ExtensionEntry.Page(id, entry.Options) != null)
                    actions.Add(("Options", () => { if (Current()) _ = browser.ShowExtension(id, true, options: true); }));
                if (browser.CanReloadExtension(library, id, entry)) actions.Add(("Reload", Reload));
            }
            actions.Add((ExtensionSiteAccessView.Title, async () =>
            {
                if (!Current()) return;
                if (details.IsVisible) { details.Visibility = Visibility.Collapsed; return; }
                var panel = ExtensionSiteAccessView.Details(ExtensionSiteAccessView.Manifest(library, id), extension.IsEnabled);
                var saved = new StackPanel();
                panel.Children.Insert(1, saved);
                bool StillOpen() => Current() && details.IsVisible && details.Content == panel &&
                    ReferenceEquals(library.ExtensionPages.GetValueOrDefault(id), entry);
                if (extension.IsEnabled && entry?.SiteAccess is { OptionalHosts.Count: > 0 } access)
                    panel.Children.Insert(1, browser.OptionalSiteGrants(id, access, StillOpen));
                details.Content = panel;
                details.Visibility = Visibility.Visible;
                try
                {
                    if (await browser.BrowserProfile() is { } profile)
                        await ExtensionSiteAccessView.SavedPermissions(saved, profile, id, StillOpen);
                }
                catch (Exception error) when (error is COMException or InvalidOperationException or NotImplementedException)
                {
                    if (StillOpen()) message.Text = error.Message;
                }
            }));
            if (managed && entry != null)
            {
                actions.Add(("Check for Updates", () => RunUpdate(review: false)));
                var automatic = entry.Update?.Automatic == true;
                actions.Add((automatic ? "Stop Automatic Update Checks" : "Check for Updates Automatically", () =>
                {
                    if (!Current() || !ReferenceEquals(library.ExtensionPages.GetValueOrDefault(id), entry)) return;
                    (entry.Update ??= new()).Automatic = !automatic;
                    app.Dirty();
                    if (!automatic) RunUpdate(review: false);
                }));
            }
            actions.Add(("", null));
            actions.Add(("Remove", () => { if (Current()) _ = RemoveExtension(extension, host, library); }));
            row.ContextMenu = Design.Menu(actions);
            Design.ShowMenu(anchor, row.ContextMenu);
        }
    }
}

internal sealed partial class BrowserWindow
{
    private static string? SiteQuery(Uri page)
    {
        if (page is not { IsAbsoluteUri: true, Scheme: "http" or "https", UserInfo: "" } ||
            page.HostNameType is not (UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6)) return null;
        var host = page.HostNameType == UriHostNameType.IPv6 ? page.Host : page.IdnHost;
        return page.Scheme + "://" + host + "/*";
    }

    internal async Task<bool> HasExtensionHostAccess(string id, Uri page) =>
        SiteQuery(page) is { } query && (await ExtensionPermissions(id, query))?.Contains == true;

    // Keep the script-disabled manifest document, never a cached permission answer.
    // Each panel owns one and releases it on navigation, Stop or inspector close.
    internal sealed class InspectorPermissionReader : IDisposable
    {
        private CoreWebView2Controller? controller;
        private Func<Task<bool>>? check;
        private bool disposed;

        internal bool Attach(CoreWebView2Controller source, Func<Task<bool>> read)
        {
            if (disposed || controller != null) return false;
            controller = source;
            check = read;
            return true;
        }

        internal async Task<bool> Allowed()
        {
            try { return check != null && await check() && !disposed; }
            catch (Exception error) when (InspectorProtocol.Unavailable(error) ||
                error is TimeoutException or OperationCanceledException or NotSupportedException) { return false; }
        }

        public void Dispose()
        {
            disposed = true;
            check = null;
            try { controller?.Close(); }
            catch (Exception error) when (error is COMException or InvalidOperationException) { }
            controller = null;
        }
    }

    internal async Task<int?> PermittedExtensionTabId(string id, Uri page, CoreWebView2 core,
        InspectorPermissionReader? reader = null)
    {
        if (SiteQuery(page) is not { } query || !ExtensionButtonsVisible) return null;
        try
        {
            bool Current() => ExtensionButtonsVisible && !core.Profile.IsInPrivateModeEnabled &&
                core.Profile.ProfileName.Equals(CurrentSignInStore, StringComparison.OrdinalIgnoreCase) &&
                core.Source == page.AbsoluteUri;
            if (!Current()) return null;
            using var reply = JsonDocument.Parse(await core.CallDevToolsProtocolMethodAsync("Browser.getWindowForTarget", "{}")
                .WaitAsync(TimeSpan.FromSeconds(2)));
            if (!reply.RootElement.GetProperty("windowId").TryGetInt32(out var windowId) || windowId <= 0 || !Current()) return null;
            var result = await ExtensionPermissions(id, query, windowId: windowId, reader: reader);
            return result is { Contains: true, TabId: >= 0 } && result.TabUrl == page.AbsoluteUri && Current()
                ? result.TabId : null;
        }
        catch (Exception error) when (error is COMException or InvalidOperationException or ArgumentException or
            NotImplementedException or NotSupportedException or TimeoutException or JsonException or KeyNotFoundException) { return null; }
    }

    private sealed record HostPermissions(bool Contains, string[] Origins, JsonElement Manifest, bool Removed, int? TabId, string? TabUrl)
    {
        internal bool CanRemove(ExtensionSiteAccess installed, string pattern) =>
            installed.CanRemoveHost(pattern, Origins) && ExtensionSiteAccess.Read(Manifest)?.CanRemoveHost(pattern, Origins) == true;
    }

    internal StackPanel OptionalSiteGrants(string id, ExtensionSiteAccess manifest, Func<bool> current, Uri? page = null)
    {
        var host = new StackPanel { Margin = new Thickness(0, 4, 0, 6) };
        var entry = CurrentExtensions.ExtensionPages.GetValueOrDefault(id);
        AutomationProperties.SetAutomationId(host, "OptionalSiteGrants-" + id);
        bool Open() => host.IsVisible && current();
        host.Loaded += async (_, _) =>
        {
            if (!Open()) return;
            host.Children.Clear();
            Note("Checking optional site access…");
            var permissions = await ExtensionPermissions(id);
            if (Open()) Show(permissions);
        };
        return host;

        void Show(HostPermissions? permissions, string? removed = null)
        {
            host.Children.Clear();
            if (permissions == null || ExtensionSiteAccess.Read(permissions.Manifest) is not { } live)
            {
                Note("Search couldn’t check optional site access.");
                return;
            }
            if (removed != null)
                Note($"Removed optional access to {removed}. Reload open pages to clear earlier changes.", "Ink");
            var any = false;
            foreach (var pattern in permissions.Origins)
            {
                if (page != null && !ExtensionSitePatterns.Matches(pattern, page, usePath: false) ||
                    !manifest.CanRemoveHost(pattern, permissions.Origins) || !live.CanRemoveHost(pattern, permissions.Origins)) continue;
                if (!any)
                {
                    Note("Optional site access granted in this profile", "Ink");
                    Note("Removal stops current access. The extension may request it again without another prompt.");
                }
                any = true;
                var row = new DockPanel { Margin = new Thickness(0, 3, 0, 3) };
                var button = Design.ActionPill("Remove", "Remove optional access to " + pattern, async () =>
                {
                    if (!Open() || !host.IsEnabled || !row.IsVisible) return;
                    host.IsEnabled = false;
                    try
                    {
                        var result = await ExtensionPermissions(id, pattern, () => Open() && row.IsVisible);
                        if (!Open()) return;
                        if (result != null) Show(result, pattern);
                        else
                        {
                            host.Children.Clear();
                            Note("Search couldn’t verify the change. Reopen site access to check this grant.");
                        }
                    }
                    finally { host.IsEnabled = true; }
                });
                AutomationProperties.SetAutomationId(button, "RemoveOptionalSite-" + id + "-" + pattern);
                DockPanel.SetDock(button, Dock.Right);
                row.Children.Add(button);
                var label = Design.Text(pattern, "Muted", 12);
                label.TextWrapping = TextWrapping.Wrap;
                label.VerticalAlignment = VerticalAlignment.Center;
                row.Children.Add(label);
                host.Children.Add(row);
            }
            if (any && page != null) return;
            if (!any && removed == null)
                Note(page == null ? "No individual optional site grants to remove." : "No separate optional grant for this site.");
            if (removed != null) Note("The extension may request this access again without another prompt.");
            if (entry == null) return;
            var options = ExtensionEntry.Page(id, entry.Options) != null;
            if (!options && (ActionFor(entry) is not { Enabled: true } action || ExtensionEntry.Page(id, action.Popup) == null)) return;
            Note("To restore access, use the extension’s own permission controls if available.");
            var title = options ? "Open extension options" : "Open extension popup";
            var open = Design.Button(title, title, () =>
            {
                if (Open() && entry.Enabled && ReferenceEquals(CurrentExtensions.ExtensionPages.GetValueOrDefault(id), entry))
                    _ = ShowExtension(id, side: options, options: options);
            });
            AutomationProperties.SetAutomationId(open, "OptionalSiteOptions-" + id);
            host.Children.Add(open);
        }

        void Note(string message, string tone = "Muted")
        {
            var label = Design.Text(message, tone, 12);
            label.TextWrapping = TextWrapping.Wrap;
            host.Children.Add(label);
        }
    }

    // Read the browser's extension API from the installed manifest, never
    // from a website or a running extension UI that can override the API.
    private async Task<HostPermissions?> ExtensionPermissions(string id, string? query = null, Func<bool>? revokeIfCurrent = null,
        int? windowId = null, InspectorPermissionReader? reader = null)
    {
        if (!ExtensionButtonsVisible || ExtensionEntry.Page(id, "manifest.json") is not { } address ||
            CurrentExtensions.ExtensionPages.GetValueOrDefault(id) is not { Enabled: true } entry) return null;
        var library = CurrentExtensions;
        var store = CurrentSignInStore;
        bool Current() => ExtensionButtonsVisible && CurrentExtensions == library && CurrentSignInStore == store &&
            !app.IsRetiredProfileStore(store) && entry.Enabled && ReferenceEquals(library.ExtensionPages.GetValueOrDefault(id), entry) &&
            revokeIfCurrent?.Invoke() != false;
        if (revokeIfCurrent != null && !app.ExtensionInstalls.Add((store, id))) return null;
        CoreWebView2Controller? controller = null;
        try
        {
            controller = await CreateSettingsProfile(store);
            if (!Current()) return null;
            var core = controller.CoreWebView2;
            core.Settings.IsScriptEnabled = false;
            core.Settings.AreHostObjectsAllowed = false;
            core.Settings.IsWebMessageEnabled = false;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.AreDefaultScriptDialogsEnabled = false;
            var profile = core.Profile;
            if (profile.IsInPrivateModeEnabled || !profile.ProfileName.Equals(store, StringComparison.OrdinalIgnoreCase) ||
                !(await profile.GetBrowserExtensionsAsync()).Any(item => item.Id == id && item.IsEnabled) || !Current()) return null;
            var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            core.NavigationStarting += (_, args) =>
            {
                if (args.Uri != address.AbsoluteUri || args.IsRedirected || !Current()) args.Cancel = true;
            };
            core.FrameNavigationStarting += (_, args) => args.Cancel = true;
            core.NewWindowRequested += (_, args) => args.Handled = true;
            core.DownloadStarting += (_, args) => args.Cancel = true;
            core.PermissionRequested += (_, args) =>
            {
                args.SavesInProfile = false;
                args.State = CoreWebView2PermissionState.Deny;
            };
            core.NavigationCompleted += (_, args) => ready.TrySetResult(args.IsSuccess);
            core.Navigate(address.AbsoluteUri);
            if (!await ready.Task.WaitAsync(TimeSpan.FromSeconds(4)) || !Current() || core.Source != address.AbsoluteUri) return null;
            var before = await Read(remove: false);
            if (reader != null && revokeIfCurrent == null && before is { Contains: true, TabId: >= 0 } &&
                reader.Attach(controller, async () => await Read(remove: false) is { Contains: true } live &&
                    live.TabId == before.TabId))
                controller = null;
            if (revokeIfCurrent == null) return before;
            if (!Current() || query == null || before is not { Contains: true } || entry.SiteAccess is not { } manifest ||
                !before.CanRemove(manifest, query)) return null;
            var after = await Read(remove: true);
            return after is { Removed: true, Contains: false } && !after.Origins.Contains(query) &&
                !before.Origins.Where(pattern => pattern != query).Except(after.Origins).Any() ? after : null;

            async Task<HostPermissions?> Read(bool remove)
            {
                if (!Current() || core.Source != address.AbsoluteUri) return null;
                var expression = $$"""
                (async () => {
                    if (location.href !== {{JsonSerializer.Serialize(address.AbsoluteUri)}} ||
                        chrome.runtime.id !== {{JsonSerializer.Serialize(id)}}) return null;
                    const query = {{JsonSerializer.Serialize(query)}};
                    const {version, host_permissions, optional_host_permissions, permissions,
                           optional_permissions, content_scripts} = chrome.runtime.getManifest();
                    if (version !== {{JsonSerializer.Serialize(entry.Version)}}) return null;
                    const api = chrome.permissions, target = {origins:[query]};
                    const removed = {{JsonSerializer.Serialize(remove)}} && await api.remove(target);
                    const review = {{JsonSerializer.Serialize(query == null || revokeIfCurrent != null)}};
                    const origins = review ? (await api.getAll()).origins : [];
                    const contains = query !== null && await api.contains(target);
                    const windowId = {{JsonSerializer.Serialize(windowId)}};
                    let tab;
                    if (contains && windowId !== null) {
                        const tabs = await chrome.tabs.query({windowId,active:true});
                        if (tabs.length === 1 && tabs[0].windowId === windowId && tabs[0].incognito === false &&
                            Number.isInteger(tabs[0].id) && tabs[0].id >= 0) tab = tabs[0];
                    }
                    if (!Array.isArray(origins) || !origins.every(value => typeof value === 'string')) return null;
                    return { Contains:contains, Origins:origins, Removed:removed, TabId:tab?.id, TabUrl:tab?.url, Manifest:review ? {
                        host_permissions, optional_host_permissions, permissions, optional_permissions,
                        content_scripts:content_scripts?.map(item => ({matches:item.matches}))
                    } : null };
                })()
                """;
                using var reply = JsonDocument.Parse(await core.CallDevToolsProtocolMethodAsync("Runtime.evaluate",
                    JsonSerializer.Serialize(new { expression, awaitPromise = true, userGesture = false, returnByValue = true, silent = true }))
                    .WaitAsync(TimeSpan.FromSeconds(3)));
                if (!Current() || core.Source != address.AbsoluteUri || reply.RootElement.TryGetProperty("exceptionDetails", out _) ||
                    !reply.RootElement.GetProperty("result").TryGetProperty("value", out var value)) return null;
                return value.Deserialize<HostPermissions>();
            }
        }
        catch (Exception error) when (error is COMException or InvalidOperationException or ArgumentException or
            NotImplementedException or NotSupportedException or TimeoutException or JsonException or KeyNotFoundException or
            OperationCanceledException or IOException or UnauthorizedAccessException) { return null; }
        finally
        {
            if (revokeIfCurrent != null) app.ExtensionInstalls.Remove((store, id));
            try { controller?.Close(); }
            catch (Exception error) when (error is COMException or InvalidOperationException) { }
        }
    }

    internal async void ShowExtensionSiteAccess(string id, FrameworkElement? anchor = null)
    {
        if (!ExtensionButtonsVisible) return;
        var request = ++extensionRequest;
        var library = CurrentExtensions;
        var entry = library.ExtensionPages.GetValueOrDefault(id);
        var tab = Active;
        var target = peek ?? ActivePage;
        var page = target?.Source;
        var before = overlay.Children.Cast<UIElement>().FirstOrDefault();
        bool Current() => request == extensionRequest && ExtensionButtonsVisible && CurrentExtensions == library &&
            Active == tab && (peek ?? ActivePage) == target && target?.Source?.AbsoluteUri == page?.AbsoluteUri &&
            ReferenceEquals(library.ExtensionPages.GetValueOrDefault(id), entry);
        bool Opening() => Current() && overlay.Children.Cast<UIElement>().FirstOrDefault() == before;
        try
        {
            if (await BrowserProfile() is not { IsInPrivateModeEnabled: false } profile || !Opening()) return;
            var installed = await profile.GetBrowserExtensionsAsync();
            if (!Opening()) return;
            if (installed.FirstOrDefault(extension => extension.Id == id) is not { } extension) return;

            var card = new StackPanel();
            bool StillOpen() => Current() && card.IsVisible && card.IsDescendantOf(overlay);
            AutomationProperties.SetAutomationId(card, "ExtensionSiteAccessCard");
            var title = Design.Text(Address.Clean(extension.Name), "Ink", 15);
            title.Margin = new Thickness(0, 0, 0, 6);
            card.Children.Add(title);
            if (page is { Scheme: "http" or "https", UserInfo: "" })
            {
                var site = Design.Text(page.GetLeftPart(UriPartial.Authority), "Muted", 12);
                site.TextTrimming = TextTrimming.CharacterEllipsis;
                card.Children.Add(site);
                var open = Design.Button("Open in a private tab without extensions", "Open in a private tab without extensions", () =>
                {
                    if (StillOpen()) OpenTab(page.AbsoluteUri, isPrivate: true);
                });
                AutomationProperties.SetAutomationId(open, "ExtensionPrivatePage-" + id);
                card.Children.Add(open);
            }
            if (extension.IsEnabled)
            {
                var disable = Design.Button("Disable in this profile", "Disable in this profile", Disable);
                AutomationProperties.SetAutomationId(disable, "ExtensionDisable-" + id);
                card.Children.Add(disable);
                if (page is { Scheme: "http" or "https" } && entry?.SiteAccess is { } access &&
                    access.OptionalHosts.Any(pattern => ExtensionSitePatterns.Matches(pattern, page, usePath: false)))
                    card.Children.Add(OptionalSiteGrants(id, access, StillOpen, page));
            }
            var saved = new StackPanel();
            saved.Loaded += async (_, _) => await ExtensionSiteAccessView.SavedPermissions(saved, profile, id, StillOpen);
            card.Children.Add(saved);
            card.Children.Add(ExtensionSiteAccessView.Details(ExtensionSiteAccessView.Manifest(library, id), extension.IsEnabled, page));
            card.Children.Add(Design.Button("Manage extensions", "Manage extensions", ManageExtensions));
            ShowExtensionCard(new ScrollViewer
            {
                Content = card, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                MaxHeight = Math.Min(420, Math.Max(120, ActualHeight - 185))
            }, anchor, width: 365, id: id);

            async void Disable()
            {
                if (!StillOpen() || !card.IsEnabled) return;
                card.IsEnabled = false;
                try
                {
                    await app.SetExtensionEnabled(library, extension, entry, false);
                    if (StillOpen()) DismissOverlay();
                    if (Current()) Status("Extension disabled in this profile. Reload open pages to clear earlier changes.");
                }
                catch (Exception error) when (error is COMException or InvalidOperationException or NotImplementedException)
                {
                    if (StillOpen()) Status(error.Message);
                }
                finally { card.IsEnabled = true; }
            }
        }
        catch (Exception error) when (error is InvalidOperationException or COMException or NotImplementedException)
        {
            if (Current()) Status(error.Message);
        }
    }
}
