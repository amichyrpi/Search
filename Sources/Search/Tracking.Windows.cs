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
    // A named worker can use the same script as a different worker starting
    // concurrently. Reserve each target once across all views on the UI thread.
    private static readonly Dictionary<string, Task> StartingSharedWorkers = new(StringComparer.Ordinal);
    private (ulong Id, Uri Address, bool Enabled)? navigation;
    private bool? documentSignal;
    private readonly SemaphoreSlim scriptUpdate = new(1, 1);
    private string? script;
    private (bool Top, bool Frame)? scriptSignal;

    internal void Attach(CoreWebView2 core, Func<bool> enabled,
        Action<CoreWebView2WebResourceRequestedEventArgs, Uri, CoreWebView2WebResourceContext, Uri?> onRequest,
        Action<CoreWebView2WebResourceRequestedEventArgs, string>? onFileRequest = null)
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
        // All HTTP(S) contexts need privacy headers and may match custom rules.
        // Don't stall unrelated blob, data or extension loads on the dispatcher.
        Watch("https:*");
        Watch("http:*");
        if (onFileRequest != null) Watch("file:*");
        void Watch(string pattern) => core.AddWebResourceRequestedFilter(pattern,
            CoreWebView2WebResourceContext.All, CoreWebView2WebResourceRequestSourceKinds.All);
        core.WebResourceRequested += (_, args) =>
        {
            var request = args.Request;
            var address = request.Uri;
            if (address.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
            {
                onFileRequest?.Invoke(args, address);
                return;
            }
            var headers = request.Headers;
            if (args.RequestedSourceKind != CoreWebView2WebResourceRequestSourceKinds.Document)
            {
                PrivacyNavigation.ApplySignal(headers, enabled());
                // A worker can outlive its tab and its requests can arrive in
                // another view. Only apply site rules for an identified source.
                if (WebShield.RequestSource(headers) is { } worker &&
                    Uri.TryCreate(address, UriKind.Absolute, out var resource) && resource.Scheme is "http" or "https")
                    onRequest(args, resource, args.ResourceContext, worker);
                return;
            }
            if (!Uri.TryCreate(address, UriKind.Absolute, out var url) || url.Scheme is not ("http" or "https")) return;
            var context = args.ResourceContext;
            var signal = context == CoreWebView2WebResourceContext.Document &&
                navigation is { } current && PrivacyNavigation.IsMainDocument(args, url, current.Address)
                ? current.Enabled : documentSignal ?? enabled();
            PrivacyNavigation.ApplySignal(headers, signal);
            onRequest(args, url, context, null);
            // WebView2 classifies the shared worker's entry script as a document
            // request of type Other. Ordinary scripts and fetches need no deferral.
            if (context == CoreWebView2WebResourceContext.Other &&
                headers.Contains("Accept") && headers.GetHeader("Accept") == "*/*" && args.Response == null)
                _ = StartSharedWorker(core, args.GetDeferral(), url, signal);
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
                 "filter":[{"type":"worker"},{"type":"service_worker"},{"type":"shared_worker"}]}
                """);
        }
        catch (Exception error) when (WorkerUnavailable(error)) { }
    }

    // A shared worker isn't a child of the creating page in Chromium. Its
    // target exists before the entry script is fetched. Queue the getter during
    // that interval, matching the exact script URL within this browser context
    // so private profiles stay separate. PID is optional and races startup.
    private static async Task StartSharedWorker(CoreWebView2 core, CoreWebView2Deferral deferral, Uri url, bool signal)
    {
        var pending = new List<Task>();
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            var context = core.CallDevToolsProtocolMethodAsync("Target.getTargetInfo", "{}");
            var workers = core.CallDevToolsProtocolMethodAsync("Target.getTargets", """{"filter":[{"type":"shared_worker"}]}""");
            await Task.WhenAll(context, workers).WaitAsync(timeout.Token);
            using var page = JsonDocument.Parse(await context);
            using var targets = JsonDocument.Parse(await workers);
            var browser = page.RootElement.GetProperty("targetInfo").GetProperty("browserContextId").GetString();
            if (string.IsNullOrEmpty(browser)) return;
            foreach (var target in targets.RootElement.GetProperty("targetInfos").EnumerateArray())
            {
                if (target.GetProperty("type").GetString() != "shared_worker" ||
                    target.GetProperty("browserContextId").GetString() != browser ||
                    !Uri.TryCreate(target.GetProperty("url").GetString(), UriKind.Absolute, out var script) ||
                    script != url) continue;
                var targetId = target.GetProperty("targetId").GetString();
                if (targetId == null) continue;
                // Request order is not target order. Two simultaneous constructors
                // can fetch the same URL under different names. Neither response
                // may pass until the getter has been queued on both targets.
                if (!StartingSharedWorkers.TryGetValue(targetId, out var queued))
                {
                    queued = QueueSharedSignal(core, targetId, signal);
                    StartingSharedWorkers.Add(targetId, queued);
                }
                pending.Add(queued);
            }
            await Task.WhenAll(pending).WaitAsync(timeout.Token);
        }
        catch (Exception error) when (WorkerUnavailable(error) || error is OperationCanceledException) { }
        finally
        {
            try { deferral.Complete(); }
            catch (Exception error) when (WorkerUnavailable(error)) { }
        }
    }

    private static async Task QueueSharedSignal(CoreWebView2 core, string targetId, bool signal)
    {
        // Publish this task to the other request handlers before any cleanup.
        await Task.Yield();
        string? session = null;
        Task<string>? install = null;
        try
        {
            using var attachment = JsonDocument.Parse(await core.CallDevToolsProtocolMethodAsync("Target.attachToTarget",
                JsonSerializer.Serialize(new { targetId, flatten = true })));
            session = attachment.RootElement.GetProperty("sessionId").GetString();
            if (session != null)
            {
                install = InstallWorkerSignal(core, session, signal);
                // Allow the worker channel to deliver the queued evaluation
                // before releasing a cached entry script. Some runtimes only
                // acknowledge it after the response, so never block on it.
                await Task.WhenAny(install, Task.Delay(20));
            }
        }
        catch (Exception error) when (WorkerUnavailable(error)) { }
        finally
        {
            // Evaluation can only complete after the deferred responses are released.
            _ = ReleaseSharedWorker(core, targetId, session, install);
        }
    }

    private static async Task ReleaseSharedWorker(CoreWebView2 core, string targetId, string? session, Task? install)
    {
        try
        {
            if (session != null) await FinishWorker(core, session, install);
        }
        finally { StartingSharedWorkers.Remove(targetId); }
    }

    private async Task StartWorker(CoreWebView2 core, string message, Func<bool> enabled)
    {
        try
        {
            using var notification = JsonDocument.Parse(message);
            var root = notification.RootElement;
            var kind = root.GetProperty("targetInfo").GetProperty("type").GetString();
            if (kind is not ("worker" or "service_worker" or "shared_worker") || !root.GetProperty("waitingForDebugger").GetBoolean()) return;
            var session = root.GetProperty("sessionId").GetString();
            if (session == null) return;
            Task? startup = null;
            try
            {
                var signal = kind == "service_worker" ? enabled() : documentSignal ?? enabled();
                // A service worker may need to resume to finish loading its script.
                var install = InstallWorkerSignal(core, session, signal);
                var resume = core.CallDevToolsProtocolMethodForSessionAsync(session, "Runtime.runIfWaitingForDebugger", "{}");
                startup = Task.WhenAll(install, resume);
            }
            finally { await FinishWorker(core, session, startup); }
        }
        catch (Exception error) when (WorkerUnavailable(error)) { }
    }

    private static Task<string> InstallWorkerSignal(CoreWebView2 core, string session, bool signal)
    {
        var expression = $$"""
            void Object.defineProperty(WorkerNavigator.prototype, 'globalPrivacyControl', {
                get: () => {{(signal ? "true" : "false")}}, configurable: true
            })
            """;
        return core.CallDevToolsProtocolMethodForSessionAsync(session, "Runtime.evaluate",
            JsonSerializer.Serialize(new { expression }));
    }

    private static async Task FinishWorker(CoreWebView2 core, string session, Task? startup)
    {
        try
        {
            if (startup != null) await startup.WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (Exception error) when (WorkerUnavailable(error)) { }
        finally
        {
            try { await core.CallDevToolsProtocolMethodAsync("Target.detachFromTarget", JsonSerializer.Serialize(new { sessionId = session })); }
            catch (Exception error) when (WorkerUnavailable(error)) { }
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
                owner.WriteAddressClipboard(new DataObject(DataFormats.UnicodeText, cleaned));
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
