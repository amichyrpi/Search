using Microsoft.Web.WebView2.Core;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseExtensionPopupWindow(BrowserWindow window, string id, CoreWebView2 parent,
        CancellationToken token)
    {
        var before = window.Capture().Spaces.SelectMany(space => space.Tabs).Select(tab => (tab.Id, tab.IsPin)).ToArray();
        var pins = window.Library.SharedPins.Select(pin => pin.Key).ToArray();
        var destination = ExtensionEntry.Page(id, "quirks.html")!;
        await parent.ExecuteScriptAsync("""
            void chrome.windows.create({url:chrome.runtime.getURL("quirks.html"),type:"popup",
                width:360,height:320,focused:false}).catch(error => window.popupError = String(error));
            """).WaitAsync(token);
        var popup = await Poll(() => window.ExtensionWindow?.Control.CoreWebView2, token, "Missing extension popup window.");
        await Poll(() => popup.Source == destination.AbsoluteUri ? popup : null, token, "Wrong extension popup page.");
        var host = window.ExtensionWindow!.Host!;
        var screen = System.Windows.Forms.Screen.FromHandle(new System.Windows.Interop.WindowInteropHelper(window).Handle);
        var area = screen.WorkingArea;
        var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(host);
        Check(Math.Abs((host.Left + host.ActualWidth / 2) * dpi.DpiScaleX - (area.Left + area.Width / 2.0)) <= 2 &&
            Math.Abs((host.Top + host.ActualHeight / 2) * dpi.DpiScaleY - (area.Top + area.Height / 2.0)) <= 2,
            "An extension popup without a requested position is centred on the owner's working area.");
        Check(host.IsVisible && !host.ShowInTaskbar && host.Owner == window &&
            popup.Profile.ProfileName == parent.Profile.ProfileName && !popup.Profile.IsInPrivateModeEnabled &&
            !popup.Settings.IsWebMessageEnabled && !popup.Settings.AreHostObjectsAllowed,
            "The popup is an isolated transient child bound to the initiating regular profile.");
        await popup.ExecuteScriptAsync("""
            (async () => {
                const current = await chrome.windows.getCurrent();
                const tab = await chrome.tabs.getCurrent();
                if (current.type !== 'popup' || tab.pinned) throw Error('Wrong initial window state');
                for (const pinned of [true,true,false,true]) {
                    await chrome.tabs.update(tab.id, {pinned});
                    if ((await chrome.tabs.getCurrent()).pinned !== pinned) throw Error('Pin state lost');
                }
                window.pinResult = 'passed';
            })().catch(error => window.pinResult = String(error));
            """).WaitAsync(token);
        string result = "";
        for (int attempt = 0; attempt < 160; attempt++)
        {
            result = await popup.ExecuteScriptAsync("window.pinResult").WaitAsync(token);
            if (result != "null") break;
            await Task.Delay(30, token);
        }
        Check(result == "\"passed\"", "Native pin updates and popup type are visible to the extension. " + result);
        Check(before.SequenceEqual(window.Capture().Spaces.SelectMany(space => space.Tabs).Select(tab => (tab.Id, tab.IsPin))) &&
            pins.SequenceEqual(window.Library.SharedPins.Select(pin => pin.Key)),
            "A native extension pin and popup never enter Search sessions or shared pins.");
        host.Close();
        Check(window.ExtensionWindow == null, "Closing a popup window disposes the isolated controller.");
        // WebView2 reports both create APIs through NewWindowRequested. It
        // does not expose the requested pin bit to the host. Exercise the
        // actual update/get APIs on the created extension tab as well.
        await parent.ExecuteScriptAsync("""
            void chrome.tabs.create({active:false,pinned:true,url:chrome.runtime.getURL("quirks.html")});
            """).WaitAsync(token);
        var transient = await Poll(() => window.ExtensionWindow?.Control.CoreWebView2, token, "Missing transient extension tab.");
        await Poll(() => transient.Source == destination.AbsoluteUri ? transient : null, token, "Unexpected transient tab address.");
        await transient.ExecuteScriptAsync("""
            (async () => {
                const own = await chrome.tabs.getCurrent();
                await chrome.tabs.update(own.id, {pinned:true});
                window.temporaryPin = (await chrome.tabs.getCurrent()).pinned;
            })();
            """).WaitAsync(token);
        for (int attempt = 0; attempt < 120 && await transient.ExecuteScriptAsync("window.temporaryPin") != "true"; attempt++)
            await Task.Delay(25, token);
        Check(await transient.ExecuteScriptAsync("window.temporaryPin") == "true" &&
            before.SequenceEqual(window.Capture().Spaces.SelectMany(space => space.Tabs).Select(tab => (tab.Id, tab.IsPin))) &&
            pins.SequenceEqual(window.Library.SharedPins.Select(pin => pin.Key)),
            "An extension-created tab can pin itself for this run without persisting user pins.");
        window.ExtensionWindow!.Host!.Close();
        var entry = window.CurrentExtensions.ExtensionPages[id];
        var address = ExtensionEntry.Page(id, entry.Popup)!;
        await window.ShowExtensionWindow(id, entry, address);
        var own = window.ExtensionWindow;
        Check(own?.Host is { IsVisible: true }, "The extension menu can open its own popup in a separate window.");
        await window.ShowExtensionWindow(id, entry, address);
        Check(window.ExtensionWindow == own, "A second request reuses the existing same-extension window.");
        await window.ShowExtensionWindow(id, entry, new Uri("https://example.test/"));
        Check(window.ExtensionWindow == own, "An unrelated origin cannot replace an extension popup.");
        own!.Host!.Close();
    }
}
