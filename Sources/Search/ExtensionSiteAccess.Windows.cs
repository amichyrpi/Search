using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows.Automation;
using Microsoft.Web.WebView2.Core;

namespace Search.Windows;

internal static class ExtensionSiteAccessView
{
    internal const string Title = "Site access and compatibility";
    internal const string ProfileControl = "WebView2 lets Search enable or disable this extension for the entire profile. It does not expose controls for granting or revoking this extension's access to individual sites. Required site access comes from the extension manifest; optional site access can only be changed by the extension through its own permission requests.";

    internal static ExtensionSiteAccess? Manifest(ExtensionCatalog library, string id)
    {
        if (library.ExtensionPages.GetValueOrDefault(id)?.SiteAccess is { } saved) return saved;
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
        AddText(ProfileControl);
        if (manifest is null)
        {
            AddText("Manifest details are unavailable for this installation.");
            return details;
        }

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
            try { await ChangeExtension(extension, false, host, library); }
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
            actions.Add((ExtensionSiteAccessView.Title, () =>
            {
                if (!Current()) return;
                details.Content ??= ExtensionSiteAccessView.Details(ExtensionSiteAccessView.Manifest(library, id), extension.IsEnabled);
                details.Visibility = details.IsVisible ? Visibility.Collapsed : Visibility.Visible;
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
            actions.Add(("Remove", () => { if (Current()) _ = ChangeExtension(extension, true, host, library); }));
            row.ContextMenu = Design.Menu(actions);
            Design.ShowMenu(anchor, row.ContextMenu);
        }
    }
}

internal sealed partial class BrowserWindow
{
    internal async void ShowExtensionSiteAccess(string id, FrameworkElement? anchor = null)
    {
        if (!ExtensionButtonsVisible) return;
        var library = CurrentExtensions;
        var tab = Active;
        var url = tab?.Url;
        try
        {
            if (await BrowserProfile() is not { } profile) return;
            var installed = await profile.GetBrowserExtensionsAsync();
            if (closed || !ExtensionButtonsVisible || CurrentExtensions != library || Active != tab || tab?.Url != url) return;
            if (installed.FirstOrDefault(extension => extension.Id == id) is not { } extension) return;

            Uri.TryCreate(url, UriKind.Absolute, out var page);
            var card = new StackPanel();
            AutomationProperties.SetAutomationId(card, "ExtensionSiteAccessCard");
            var title = Design.Text(Address.Clean(extension.Name), "Ink", 15);
            title.Margin = new Thickness(0, 0, 0, 6);
            card.Children.Add(title);
            card.Children.Add(ExtensionSiteAccessView.Details(ExtensionSiteAccessView.Manifest(library, id), extension.IsEnabled, page));
            card.Children.Add(Design.Button("Manage extensions", "Manage extensions", () =>
            {
                DismissOverlay();
                ShowSettingsCategory("Extensions");
            }));
            ShowCard(new ScrollViewer
            {
                Content = card, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                MaxHeight = Math.Min(420, Math.Max(120, ActualHeight - 185))
            }, anchor, width: 365);
        }
        catch (Exception error) when (error is InvalidOperationException or COMException or NotImplementedException)
        {
            Status(error.Message);
        }
    }
}
