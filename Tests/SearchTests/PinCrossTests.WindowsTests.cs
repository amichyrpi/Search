using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace Search.Windows;

internal sealed partial class BrowserWindow
{
    internal void PinOptionsForTest(Tab tab) => SetPins([tab], pinned: true);
    internal void CloseOptionsForTest(Tab tab) => CloseTab(tab, single: true, remember: false, deletePin: tab.Pinned);
    internal void CopySharedOptionsForTest(SpacesExport.Pin pin) => OpenSharedCopy(pin);
}

internal static partial class SmokeTest
{
    private static async Task ExercisePinCross(BrowserWindow window, Workspace space, string id, CancellationToken token)
    {
        var catalog = window.CurrentExtensions;
        var entry = catalog.ExtensionPages[id];
        var home = ExtensionEntry.Page(id, entry.Options)!;
        Check(window.OpenExtensionOptions(new ExtensionCatalog(), id, entry) == null &&
            window.OpenExtensionOptions(catalog, id, entry with { }) == null,
            "An old menu cannot open options from a different profile or replacement.");
        entry.Enabled = false;
        try { Check(window.OpenExtensionOptions(catalog, id, entry) == null, "Disabled options cannot open."); }
        finally { entry.Enabled = true; }
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var serving = Serve(listener, limit.Token);
        var site = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/pin-sign-in";
        try
        {
            foreach (var shared in new[] { false, true })
            {
                var tab = window.OpenExtensionOptions(catalog, id, entry) ?? throw new InvalidOperationException("No options tab.");
                var page = window.GetPage(tab);
                await WaitFor(page, "/options.html", token);
                Check(await page.Execute("chrome.runtime.id") == JsonSerializer.Serialize(id) && tab.Title == "P",
                    "The options tab loads the installed extension's own document.");
                window.PinOptionsForTest(tab);
                Check(tab.Pinned && tab.PinHome == home.AbsoluteUri && tab.LivePinId.HasValue && tab.PinTitle == "P",
                    "The tab menu can pin the installed options page.");
                var identity = tab.LivePinId;
                if (shared) window.SharePin(tab);
                var slot = space.Tabs.IndexOf(tab);
                await page.Execute("location.assign(" + JsonSerializer.Serialize(site) + ")");
                await WaitFor(page, "/pin-sign-in", token);
                Check(space.Tabs[slot] == tab && tab.Url == site && PinIconHome.Away(tab) &&
                    (tab.SharedPinUrl ?? tab.PinHome) == home.AbsoluteUri && tab.Pinned == !shared &&
                    (shared ? tab.SharedPinUrl == home.AbsoluteUri &&
                        window.Library.SharedPins.Single(pin => pin.Url == tab.SharedPinUrl).Title == "P" &&
                        window.Library.SyncSharedPinIds?[home.AbsoluteUri] == identity :
                        tab.LivePinId == identity && tab.PinTitle == "P" && tab.SharedPinUrl == null),
                    "A web sign-in keeps the pin's position, title, identity, extension home and space scope.");
                window.Navigate(home.AbsoluteUri);
                Check(tab.Url == site, "Typing an extension URL cannot authorize an options document.");
                window.GoToPinHome(tab);
                await WaitFor(page, "/options.html", token);
                Check(window.Active == tab && tab.Url == home.AbsoluteUri && !PinIconHome.Away(tab) &&
                    await page.Execute("chrome.runtime.id") == JsonSerializer.Serialize(id),
                    "Returning home restores the original extension, including on an every-space pin.");
                if (shared)
                {
                    var pin = window.Library.SharedPins.Single(pin => pin.Url == home.AbsoluteUri);
                    window.CopySharedOptionsForTest(pin);
                    var copy = window.Active!;
                    Check(copy != tab && !copy.IsPin, "A shared options pin opens a separate unpinned copy.");
                    await WaitFor(window.GetPage(copy), "/options.html", token);
                    window.CloseOptionsForTest(copy);
                    window.RemoveSharedPin(pin);
                }
                window.CloseOptionsForTest(tab);
            }
        }
        finally
        {
            limit.Cancel();
            try { await serving; }
            catch (OperationCanceledException) when (limit.IsCancellationRequested) { }
        }
    }
}
