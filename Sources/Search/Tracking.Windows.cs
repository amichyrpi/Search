using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using Microsoft.Web.WebView2.Core;

namespace Search.Windows;

internal static class Tracking
{
    // sites.keep is the inverse of the visible switch. Keep Windows' normal
    // Balanced protection when off. Private profiles always request Strict.
    internal static void Apply(CoreWebView2Profile profile, Preferences prefs)
    {
        try
        {
            var level = profile.IsInPrivateModeEnabled || !prefs.KeepsSignIns
                ? CoreWebView2TrackingPreventionLevel.Strict : CoreWebView2TrackingPreventionLevel.Balanced;
            if (profile.PreferredTrackingPreventionLevel != level)
                profile.PreferredTrackingPreventionLevel = level;
        }
        catch (Exception error) when (error is COMException or NotImplementedException)
        {
            // Older or managed runtimes can retain their own policy. Keep navigation available.
        }
    }
}

// A document keeps the signal it loaded with. Shared and service workers
// can be dispatched to any view in the profile, so use the profile preference.
internal sealed class PrivacySignal
{
    private (ulong Id, Uri Address, bool Enabled)? navigation;
    private bool? documentSignal;
    private readonly SemaphoreSlim scriptUpdate = new(1, 1);
    private string? script;
    private (bool Top, bool Frame)? scriptSignal;

    internal void Attach(CoreWebView2 core, Func<bool> enabled,
        Action<CoreWebView2WebResourceRequestedEventArgs, Uri> onDocumentRequest)
    {
        _ = ObserveWorkerStartup(core, enabled);
        core.NavigationStarting += (_, args) =>
        {
            if (args.Cancel || !Uri.TryCreate(args.Uri, UriKind.Absolute, out var address)) return;
            var signal = args.IsRedirected && navigation is { } current && current.Id == args.NavigationId
                ? current.Enabled : scriptSignal?.Top ?? enabled();
            navigation = (args.NavigationId, address, signal);
        };
        core.ContentLoading += (_, args) =>
        {
            if (navigation is not { } current || current.Id != args.NavigationId) return;
            if (!args.IsErrorPage) documentSignal = current.Enabled;
            navigation = null;
            if (!args.IsErrorPage) _ = Update(core, () => current.Enabled);
        };
        core.NavigationCompleted += (_, args) =>
        {
            if (navigation?.Id == args.NavigationId) navigation = null;
            _ = Update(core, enabled);
        };
        // WebView2 waits on the UI thread for every matching request. Share the
        // request and parsed URL between the privacy header and content filters.
        core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All,
            CoreWebView2WebResourceRequestSourceKinds.All);
        core.WebResourceRequested += (_, args) =>
        {
            var request = args.Request;
            if (!Uri.TryCreate(request.Uri, UriKind.Absolute, out var url) || url.Scheme is not ("http" or "https")) return;
            var headers = request.Headers;
            if (args.RequestedSourceKind != CoreWebView2WebResourceRequestSourceKinds.Document)
            {
                PrivacyNavigation.ApplySignal(headers, enabled());
                return;
            }
            var signal = navigation is { } current && PrivacyNavigation.IsMainDocument(args, url, current.Address)
                ? current.Enabled : documentSignal ?? enabled();
            PrivacyNavigation.ApplySignal(headers, signal);
            onDocumentRequest(args, url);
        };
    }

    // Document-start scripts don't run in workers. Limit DevTools attachment to
    // workers related to this view and release each session as soon as it starts.
    private async Task ObserveWorkerStartup(CoreWebView2 core, Func<bool> enabled)
    {
        try
        {
            core.GetDevToolsProtocolEventReceiver("Target.attachedToTarget").DevToolsProtocolEventReceived +=
                async (_, args) => await StartWorker(core, args.ParameterObjectAsJson, enabled);
            await core.CallDevToolsProtocolMethodAsync("Target.setAutoAttach", """
                {"autoAttach":true,"waitForDebuggerOnStart":true,"flatten":true,
                 "filter":[{"type":"worker"},{"type":"shared_worker"},{"type":"service_worker"}]}
                """);
        }
        catch (Exception error) when (WorkerUnavailable(error)) { }
    }

    private async Task StartWorker(CoreWebView2 core, string message, Func<bool> enabled)
    {
        string? session = null;
        try
        {
            using var notification = JsonDocument.Parse(message);
            var root = notification.RootElement;
            var kind = root.GetProperty("targetInfo").GetProperty("type").GetString();
            if (kind is not ("worker" or "shared_worker" or "service_worker")) return;
            session = root.GetProperty("sessionId").GetString();
            if (session == null || !root.GetProperty("waitingForDebugger").GetBoolean()) return;
            var signal = kind == "service_worker" ? enabled() : documentSignal ?? enabled();
            var expression = $$"""
                void Object.defineProperty(WorkerNavigator.prototype, 'globalPrivacyControl', {
                    get: () => {{(signal ? "true" : "false")}}, configurable: true
                })
                """;
            // A service worker may need to resume to finish loading its script.
            // Queue the getter first, then resume without waiting for evaluation.
            var install = core.CallDevToolsProtocolMethodForSessionAsync(session, "Runtime.evaluate",
                JsonSerializer.Serialize(new { expression }));
            var resume = core.CallDevToolsProtocolMethodForSessionAsync(session, "Runtime.runIfWaitingForDebugger", "{}");
            await Task.WhenAll(install, resume).WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (Exception error) when (WorkerUnavailable(error)) { }
        finally
        {
            if (session != null)
            {
                try { await core.CallDevToolsProtocolMethodAsync("Target.detachFromTarget", JsonSerializer.Serialize(new { sessionId = session })); }
                catch (Exception error) when (WorkerUnavailable(error)) { }
            }
        }
    }

    private static bool WorkerUnavailable(Exception error) => error is InvalidOperationException or COMException
        or NotImplementedException or ArgumentException or JsonException or KeyNotFoundException or TimeoutException;

    internal async Task Update(CoreWebView2 core, Func<bool> enabled, bool preparingNavigation = false)
    {
        await scriptUpdate.WaitAsync();
        try
        {
            if (!preparingNavigation && navigation != null) return;
            var top = enabled();
            // A new top-level load uses the preference. Its predecessor can still
            // create frames, which inherit the committed document's signal.
            var signal = (Top: top, Frame: documentSignal ?? top);
            if (scriptSignal == signal) return;
            var next = await core.AddScriptToExecuteOnDocumentCreatedAsync(DocumentStart(signal.Top, signal.Frame));
            if (script != null) core.RemoveScriptToExecuteOnDocumentCreated(script);
            script = next;
            scriptSignal = signal;
        }
        catch (Exception error) when (error is InvalidOperationException or COMException) { }
        finally { scriptUpdate.Release(); }
    }

    private static string DocumentStart(bool topSignal, bool frameSignal) => $$"""
        (() => {
          if (!/^https?:$/.test(location.protocol) && location.href !== 'about:blank' &&
              !(window !== top && (location.href === 'about:srcdoc' || /^(blob|data):$/.test(location.protocol)))) return;
          let enabled = window === top ? {{(topSignal ? "true" : "false")}} : {{(frameSignal ? "true" : "false")}};
          if (window !== top) {
            try { enabled = top.navigator.globalPrivacyControl ?? enabled; } catch {}
          }
          Object.defineProperty(Navigator.prototype, 'globalPrivacyControl', {
            get: () => enabled, configurable: true
          });
        })();
        """;
}

internal sealed partial class TabPage
{
    private readonly PrivacySignal privacySignal = new();
    private bool SendsPrivacySignal() => app.Prefs.GlobalPrivacyControl || Tab.Private;

    private void AddCleanLinkMenu(CoreWebView2 core, CoreWebView2ContextMenuRequestedEventArgs args)
    {
        var target = args.ContextMenuTarget;
        var raw = target.HasLinkUri ? target.LinkUri :
            target.Kind == CoreWebView2ContextMenuTargetKind.Page && !target.IsEditable ? target.PageUri : null;
        if (!Uri.TryCreate(raw, UriKind.Absolute, out var link) || link.Scheme is not ("http" or "https")) return;

        var items = args.MenuItems;
        var after = PageMenuIndex(items, target.HasLinkUri ? "copyLinkLocation" : "reload");
        if (target.HasLinkUri && after < 0) after = PageMenuIndex(items, "copyLink");
        if (after < 0 || !target.HasLinkUri && Shield.CleanLink(link) == link) return;
        var cleaned = Shield.CleanLinkForCopy(link);
        var command = core.Environment.CreateContextMenuItem("Copy Clean Link", null, CoreWebView2ContextMenuItemKind.Command);
        command.CustomItemSelected += (_, _) => owner.Dispatcher.BeginInvoke(() =>
        {
            if (disposed || owner.IsClosed) return;
            try
            {
                Clipboard.SetText(cleaned);
                owner.Status("Clean link copied.");
            }
            catch (COMException) { owner.Status("The clipboard is busy."); }
        });
        items.Insert(after + 1, command);
    }
}

internal sealed partial class BrowserWindow
{
    // Resolve the profile again after the prompt and after asynchronous controller creation.
    // Switching spaces must not clear a different profile from the one the user confirmed.
    internal async Task<bool> ClearProfileCookies(string confirmedProfile)
    {
        if (closed || PrivateWindow || Active?.Private != false || CurrentProfile != confirmedProfile) return false;
        var expectedStore = CurrentSignInStore;
        var profile = await BrowserProfile();
        if (profile == null || profile.IsInPrivateModeEnabled || closed || Active?.Private != false ||
            CurrentProfile != confirmedProfile || CurrentSignInStore != expectedStore || !profile.ProfileName.Equals(expectedStore, StringComparison.OrdinalIgnoreCase))
            return false;
        await app.ClearSessionSignIn(profile, CoreWebView2BrowsingDataKinds.Cookies);
        return true;
    }
}

internal sealed partial class WpfSettings
{
    private async Task ClearCookies()
    {
        var profile = browser.CurrentProfile;
        if (!Confirm("Clear cookies for every site in the current profile? This may sign you out. Other site data and saved passwords will stay.")) return;
        try
        {
            message.Text = await browser.ClearProfileCookies(profile)
                ? "Cookies cleared for this profile."
                : "Cookies were left in place. Open Settings in the profile you want to clear.";
        }
        catch (Exception error) when (error is InvalidOperationException or COMException or NotImplementedException)
        {
            message.Text = error.Message;
        }
    }
}
