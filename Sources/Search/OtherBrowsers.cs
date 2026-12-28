using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using System.Windows.Media;
using Microsoft.Web.WebView2.Core;
using Microsoft.Win32;

namespace Search.Windows;

internal static class OtherBrowsers
{
    internal sealed record Destination(string Name, string Executable);

    internal static Uri? AddressFor(string? address, bool enabled, bool persistent)
    {
        if (!enabled || !persistent || !Uri.TryCreate(address, UriKind.Absolute, out var url) ||
            url.Scheme is not ("http" or "https") || url.Host.Length == 0 || url.UserInfo.Length != 0 ||
            address!.Any(char.IsControl)) return null;
        return url;
    }

    internal static IReadOnlyList<Destination> Choices(IEnumerable<Destination> destinations) =>
        destinations.Where(item => !string.IsNullOrWhiteSpace(item.Name) &&
                !string.Equals(Path.GetFileName(item.Executable), "Search.exe", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(item.Executable, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase))
            .DistinctBy(item => item.Executable, StringComparer.OrdinalIgnoreCase)
            .OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();

    // Enumerate browser registrations, not every application associated with a
    // particular site. Never run a shell command or substitute the page URL
    // into the registry command template.
    internal static IReadOnlyList<Destination> Installed()
    {
        var found = new List<Destination>();
        foreach (var hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            try
            {
                using var root = RegistryKey.OpenBaseKey(hive, view);
                using var clients = root.OpenSubKey(@"Software\Clients\StartMenuInternet");
                if (clients == null) continue;
                foreach (var id in clients.GetSubKeyNames())
                {
                    using var client = clients.OpenSubKey(id);
                    using var schemes = client?.OpenSubKey(@"Capabilities\URLAssociations");
                    if (schemes?.GetValue("https") is not string || schemes.GetValue("http") is not string) continue;
                    using var open = client?.OpenSubKey(@"shell\open\command");
                    if (open?.GetValue(null) is not string command || Executable(command) is not { } executable ||
                        !File.Exists(executable)) continue;
                    var name = client?.GetValue(null) as string;
                    if (string.IsNullOrWhiteSpace(name) || name.StartsWith('@')) name = Path.GetFileNameWithoutExtension(executable);
                    found.Add(new(name, executable));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                // A managed installation may restrict one of the registry views.
            }
        }
        return Choices(found);
    }

    internal static string? Executable(string command)
    {
        var value = command.Trim();
        if (value.StartsWith('"'))
        {
            var end = value.IndexOf('"', 1);
            if (end < 2) return null;
            value = value[1..end];
        }
        if (value.Length < 7 || !char.IsAsciiLetter(value[0]) || value[1] != ':' || value[2] != '\\' ||
            !value.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || value.Contains('"')) return null;
        return value;
    }

    internal static ProcessStartInfo Request(Destination app, Uri address) =>
        new(app.Executable) { UseShellExecute = false, ArgumentList = { address.AbsoluteUri } };
}

internal sealed partial class BrowserWindow
{
    internal IReadOnlyList<OtherBrowsers.Destination>? TestBrowsers { get; set; }
    internal ProcessStartInfo? TestBrowserRequest { get; private set; }

    private IReadOnlyList<OtherBrowsers.Destination> Browsers() =>
        app.IsTest ? TestBrowsers ?? [] : OtherBrowsers.Installed();

    private Uri? ExternalAddress(Tab? tab, string? url) => OtherBrowsers.AddressFor(url,
        Prefs.OffersOtherBrowsers, !closed && !PrivateWindow && !Transient && tab is { Private: false });

    private void HandOff(OtherBrowsers.Destination target, Uri address)
    {
        var request = OtherBrowsers.Request(target, address);
        if (app.IsTest) { TestBrowserRequest = request; return; }
        try { Process.Start(request)?.Dispose(); }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
        {
            Status("Couldn’t open " + target.Name + ".");
        }
    }

    private void AddBrowserMenu(ContextMenu menu, Tab? tab, Func<string?> currentUrl, int at)
    {
        // Bookmark menus can outlive a tab or a setting change. Resolve the
        // source and the list only when the user actually opens the menu.
        MenuItem? group = null;
        menu.Opened += (_, _) =>
        {
            if (group != null) menu.Items.Remove(group);
            var source = tab ?? Active;
            if (ExternalAddress(source, currentUrl()) is not { } address) return;
            var choices = Browsers();
            if (choices.Count == 0) return;
            group = new MenuItem { Header = "Open in Another Browser" };
            foreach (var target in choices)
            {
                var item = new MenuItem { Header = target.Name };
                item.Click += (_, _) =>
                {
                    if ((tab ?? Active) == source && browser.Space.Tabs.Contains(source!) &&
                        ExternalAddress(source, currentUrl())?.AbsoluteUri == address.AbsoluteUri)
                        HandOff(target, address);
                };
                group.Items.Add(item);
            }
            menu.Items.Insert(Math.Min(at, menu.Items.Count), group);
        };
    }

    internal void AddAddressMenu(TabPage page, CoreWebView2 core, CoreWebView2ContextMenuRequestedEventArgs args)
    {
        var target = args.ContextMenuTarget;
        if (target.IsEditable || page.Profile != CurrentProfile || page.IsDisposed) return;
        var original = page.Tab.Url;
        var document = page.ResetNavigation;
        bool Current() => !closed && !page.IsDisposed && page.Profile == CurrentProfile &&
            page.Core == core && page.ResetNavigation == document && page.Tab.Url == original && (page == peek || browser.Space.Panes.Contains(page.Tab.Id));

        var items = args.MenuItems;
        if (target.HasLinkUri && ExternalAddress(page.Tab, target.LinkUri) is { } link && !core.Profile.IsInPrivateModeEnabled)
        {
            var choices = Browsers();
            if (choices.Count > 0)
            {
                var group = core.Environment.CreateContextMenuItem("Open Link in Another Browser", null,
                    CoreWebView2ContextMenuItemKind.Submenu);
                foreach (var choice in choices)
                {
                    var item = core.Environment.CreateContextMenuItem(choice.Name, null, CoreWebView2ContextMenuItemKind.Command);
                    item.CustomItemSelected += (_, _) => Dispatcher.BeginInvoke(() =>
                    {
                        if (Current() && ExternalAddress(page.Tab, link.AbsoluteUri) != null) HandOff(choice, link);
                    });
                    group.Children.Add(item);
                }
                var open = TabPage.PageMenuIndex(items, "openLinkInNewWindow");
                items.Insert(open < 0 ? 0 : open + 1, group);
            }
        }
        // Keep Chromium's native Copy/Save commands, including for blob
        // images that only the originating frame can access. New panes need a
        // URL that a different document can load independently.
        if (target.HasLinkUri && WebAddress(target.LinkUri) is { } href)
        {
            if (!page.Tab.Private && !PrivateWindow && !core.Profile.IsInPrivateModeEnabled)
                Insert("Open Link in Private Tab", "openLinkInNewWindow", () => OpenTab(href.AbsoluteUri, isPrivate: true));
            if (CanSplit()) Insert("Open Link in Split View", "openLinkInNewTab", () => OpenBeside(href));
        }
        if (target.Kind == CoreWebView2ContextMenuTargetKind.Image)
        {
            // Some runtimes omit SourceUri even on plain <img> elements.
            // Capture the hit before the menu opens, never after the page scrolls.
            var source = target.HasSourceUri ? Task.FromResult<string?>(target.SourceUri) :
                target.FrameUri == target.PageUri ? page.PictureAt(core, args.Location) : null;
            if (source != null && (!target.HasSourceUri || WebAddress(target.SourceUri) != null))
            {
                if (TabPage.PageMenuIndex(items, "openImageInNewTab") < 0)
                    Insert("Open Image in New Tab", "openImageInNewWindow", () => _ = OpenImage(false));
                if (CanSplit())
                    Insert("Open Image in Split View", "openImageInNewTab", () => _ = OpenImage(true));

                async Task OpenImage(bool split)
                {
                    if (await source is not { } raw || !Current() || WebAddress(raw) is not { } image) return;
                    if (split) OpenBeside(image);
                    else OpenTab(image.AbsoluteUri, isPrivate: page.Tab.Private, privateStoreId: page.Tab.PrivateStoreId);
                }
            }
        }

        static Uri? WebAddress(string raw) =>
            Uri.TryCreate(raw, UriKind.Absolute, out var address) && address.Scheme is "http" or "https" &&
            address.Host.Length != 0 && address.UserInfo.Length == 0 ? address : null;

        bool CanSplit() => !Transient && !WebsitePopup && !little && page != peek && browser.CanAddSplitPane(page.Tab);

        void OpenBeside(Uri address)
        {
            if (!CanSplit()) return;
            var other = browser.Open(address.AbsoluteUri, page.Tab.Private, select: false);
            other.PrivateStoreId = page.Tab.PrivateStoreId;
            PairWithLink(page.Tab, other);
        }

        void Insert(string label, string after, Action action)
        {
            var item = core.Environment.CreateContextMenuItem(label, null, CoreWebView2ContextMenuItemKind.Command);
            item.CustomItemSelected += (_, _) => Dispatcher.BeginInvoke(() => { if (Current()) action(); });
            var at = TabPage.PageMenuIndex(items, after);
            items.Insert(at + 1, item);
        }

        if (!Prefs.GoToSelection || !target.HasSelection || SelectedAddress.Url(target.SelectionText) is not { } selected)
            return;
        var index = TabPage.PageMenuIndex(items, "searchWeb");
        if (index < 0)
        {
            index = TabPage.PageMenuIndex(items, target.HasLinkUri ? "copyLink" : "copy");
            if (index < 0) return;
            index++;
            if (index < items.Count && items[index].Label == "Copy Clean Link") index++;
        }
        var command = core.Environment.CreateContextMenuItem(SelectedAddress.Title(selected).Replace("&", "&&"),
            null, CoreWebView2ContextMenuItemKind.Command);
        command.CustomItemSelected += (_, _) => Dispatcher.BeginInvoke(() =>
        {
            if (!Current() || !Prefs.GoToSelection) return;
            if (page == peek) OpenTab(selected.AbsoluteUri, isPrivate: page.Tab.Private);
            else OpenPageLink(page.Tab, selected, foreground: true, controlClick: false);
        });
        items.Insert(index, command);
    }
}

internal sealed partial class TabPage
{
    internal async Task<string?> PictureAt(CoreWebView2 core, System.Drawing.Point point)
    {
        try
        {
            var scale = VisualTreeHelper.GetDpi(control);
            var x = (int)Math.Round(point.X / (scale.DpiScaleX * control.ZoomFactor));
            var y = (int)Math.Round(point.Y / (scale.DpiScaleY * control.ZoomFactor));
            var json = await core.ExecuteScriptAsync($$"""
                (() => {
                    let image = document.elementFromPoint({{x}}, {{y}});
                    for (let depth = 0; image?.shadowRoot && depth < 32; depth++) {
                        const child = image.shadowRoot.elementFromPoint({{x}}, {{y}});
                        if (!child || child === image) break;
                        image = child;
                    }
                    return image instanceof HTMLImageElement ? image.currentSrc : null;
                })()
                """).WaitAsync(TimeSpan.FromSeconds(1));
            return JsonSerializer.Deserialize<string>(json);
        }
        catch (Exception ex) when (ex is InvalidOperationException or JsonException or TimeoutException
            or System.Runtime.InteropServices.COMException or OperationCanceledException) { return null; }
    }
}
