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

    internal Task Attach(CoreWebView2 core, Func<bool> enabled,
        Action<CoreWebView2WebResourceRequestedEventArgs, Uri, CoreWebView2WebResourceContext, Uri?> onRequest,
        Action<CoreWebView2WebResourceRequestedEventArgs, string>? onFileRequest = null)
    {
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
        };
        return Task.WhenAll(ObserveWorkerStartup(core, enabled), ObserveSharedWorkers(core));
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

    // Shared workers aren't children of their creating page. On WebView2 the
    // worker's own debugging channel can open after its first instruction.
    // Instead, prepare the entry script while Chromium still holds its response.
    private static async Task ObserveSharedWorkers(CoreWebView2 core)
    {
        try
        {
            core.GetDevToolsProtocolEventReceiver("Fetch.requestPaused").DevToolsProtocolEventReceived +=
                async (_, args) =>
                {
                    if (string.IsNullOrEmpty(args.SessionId))
                        await SharedResponse(core, args.ParameterObjectAsJson);
                };
            await core.CallDevToolsProtocolMethodAsync("Fetch.enable", """
                {"patterns":[{"urlPattern":"http://*","resourceType":"Other","requestStage":"Response"},
                             {"urlPattern":"https://*","resourceType":"Other","requestStage":"Response"}]}
                """);
        }
        catch (Exception error) when (WorkerUnavailable(error)) { }
    }

    private static async Task SharedResponse(CoreWebView2 core, string message)
    {
        string? requestId = null;
        var consumed = false;
        try
        {
            using var paused = JsonDocument.Parse(message);
            var root = paused.RootElement;
            requestId = root.GetProperty("requestId").GetString();
            if (requestId == null || !root.TryGetProperty("networkId", out var network) ||
                network.GetString() is not { Length: 32 } targetId ||
                !root.TryGetProperty("responseStatusCode", out var status) || status.GetInt32() != 200) return;

            var request = root.GetProperty("request");
            var url = request.GetProperty("url").GetString();
            var headers = root.GetProperty("responseHeaders").EnumerateArray().ToArray();
            if (!headers.Any(h => HeaderName(h).Equals("Content-Type", StringComparison.OrdinalIgnoreCase) &&
                WorkerPrivacy.IsJavaScript(h.GetProperty("value").GetString()))) return;

            // Chromium assigns the worker token as the entry request's networkId.
            // Match that exact target, never every worker loading the same URL.
            using var target = JsonDocument.Parse(await core.CallDevToolsProtocolMethodAsync("Target.getTargetInfo",
                JsonSerializer.Serialize(new { targetId })).WaitAsync(TimeSpan.FromSeconds(2)));
            var info = target.RootElement.GetProperty("targetInfo");
            if (info.GetProperty("type").GetString() != "shared_worker" ||
                info.GetProperty("targetId").GetString() != targetId ||
                !Uri.TryCreate(info.GetProperty("url").GetString(), UriKind.Absolute, out var script) ||
                !Uri.TryCreate(url, UriKind.Absolute, out var responseUrl) || script != responseUrl) return;

            // Use the entry request's actual signal. The preference can change
            // while that request is in flight, or differ in another document.
            var signal = request.GetProperty("headers").EnumerateObject()
                .Any(h => h.Name.Equals("Sec-GPC", StringComparison.OrdinalIgnoreCase) && h.Value.GetString() == "1");
            using var stream = JsonDocument.Parse(await core.CallDevToolsProtocolMethodAsync("Fetch.takeResponseBodyAsStream",
                JsonSerializer.Serialize(new { requestId })));
            consumed = true;
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
            var bytes = await SearchRequestsWindows.ReadStream(core, stream.RootElement.GetProperty("stream").GetString()!,
                16 * 1024 * 1024, timeout.Token);
            if (bytes == null) return;

            // The stream is decoded. Preserve the site's policy headers and
            // replace only the transport metadata for the resulting bytes.
            var (data, mayImport) = await Task.Run(() =>
            {
                var body = WorkerPrivacy.WithSignal(bytes, signal);
                var responseHeaders = headers.Where(h => HeaderName(h).ToLowerInvariant() is not
                    ("content-encoding" or "content-length" or "transfer-encoding")).ToList();
                responseHeaders.Add(JsonSerializer.SerializeToElement(new
                {
                    name = "Content-Length", value = body.Length.ToString(System.Globalization.CultureInfo.InvariantCulture)
                }));
                return (JsonSerializer.Serialize(new { requestId, responseCode = 200, responseHeaders, body }),
                    bytes.AsSpan().IndexOf("import"u8) >= 0);
            });
            if (mayImport) await PrepareWorkerImports(core, targetId, signal);
            await core.CallDevToolsProtocolMethodAsync("Fetch.fulfillRequest", data);
            requestId = null;
        }
        catch (Exception error) when (WorkerUnavailable(error) || error is OperationCanceledException or FormatException) { }
        finally
        {
            // After taking the stream, Chromium cannot continue the original
            // response. Never leave a worker paused or deliver a partial script.
            if (requestId != null)
            {
                try
                {
                    if (consumed)
                        await core.CallDevToolsProtocolMethodAsync("Fetch.failRequest",
                            JsonSerializer.Serialize(new { requestId, errorReason = "Aborted" }));
                    else await core.CallDevToolsProtocolMethodAsync("Fetch.continueRequest", JsonSerializer.Serialize(new { requestId }));
                }
                catch (Exception error) when (WorkerUnavailable(error)) { }
            }
        }

        static string HeaderName(JsonElement header) => header.GetProperty("name").GetString()!;
    }

    // Static dependencies run before the entry module. Hold their requests on
    // this worker alone until its JavaScript context has accepted the getter.
    // The context only becomes available after we release the entry response.
    private static async Task PrepareWorkerImports(CoreWebView2 core, string targetId, bool signal)
    {
        string? session = null;
        Task? install = null;
        try
        {
            using var attachment = JsonDocument.Parse(await core.CallDevToolsProtocolMethodAsync("Target.attachToTarget",
                JsonSerializer.Serialize(new { targetId, flatten = true })));
            session = attachment.RootElement.GetProperty("sessionId").GetString();
            if (session == null) return;
            await core.CallDevToolsProtocolMethodForSessionAsync(session, "Fetch.enable",
                """{"patterns":[{"resourceType":"Script","requestStage":"Request"}]}""").WaitAsync(TimeSpan.FromSeconds(2));
            install = InstallWorkerSignal(core, session, signal);
        }
        catch (Exception error) when (WorkerUnavailable(error)) { }
        finally
        {
            // Detaching releases any paused imports, including on timeout.
            if (session != null) _ = FinishWorker(core, session, install);
        }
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

    private static Task<string> InstallWorkerSignal(CoreWebView2 core, string session, bool signal) =>
        core.CallDevToolsProtocolMethodForSessionAsync(session, "Runtime.evaluate",
            JsonSerializer.Serialize(new { expression = WorkerPrivacy.Install(signal) }));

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
