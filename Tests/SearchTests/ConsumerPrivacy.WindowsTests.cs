using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private const string PrivacyDecoratedQuery = "?fbclid=before&mc_eid=recipient&_hsenc=contact&keep=1&utm_source=campaign&si=share";

    private static async Task ExerciseConsumerPrivacy(App app, CancellationToken token)
    {
        if (!app.IsTest) throw new InvalidOperationException("Privacy tests require the test profile.");
        CheckPrivacyNavigationPolicy();

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(60));
        token = limit.Token;
        var retryReady = false;
        var tlsAttempts = 0;
        var redirectRequested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRedirect = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var aliases = Environment.GetEnvironmentVariable("SEARCH_PRIVACY_LOOPBACK_ALIASES") == "1";
        var received = new ConcurrentQueue<string>();
        var workerObservations = new List<string>();
        var delayedStarts = new List<string>();
        var serving = ServePrivacyRequests(listener, () => Volatile.Read(ref retryReady),
            aliases ? () => Interlocked.Increment(ref tlsAttempts) : null, HoldRedirect, received, token);
        var origin = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}";
        var prefs = app.Prefs;
        var saved = (prefs.GlobalPrivacyControl, prefs.StripTracking, prefs.TriesHTTPSFirst, prefs.PrivateTabsInSeparateWindow,
            prefs.AskToSaveDownloads, prefs.DownloadFolder);
        var downloads = Directory.CreateDirectory(Path.Combine(app.DataPath, "privacy-downloads")).FullName;
        prefs.DownloadFolder = downloads;
        prefs.AskToSaveDownloads = false;
        prefs.GlobalPrivacyControl = prefs.StripTracking = prefs.TriesHTTPSFirst = true;
        prefs.PrivateTabsInSeparateWindow = false;
        var space = new Workspace { Profile = "Profile-" + Guid.NewGuid().ToString("N") };
        var window = app.OpenWindow(new WindowSession { Width = 1040, Height = 730, Spaces = [space], SpaceId = space.Id }, show: false);
        window.ShowActivated = false;
        window.Show();
        const string cleaned = "?keep=1&utm_source=campaign&si=share";
        const string decorated = PrivacyDecoratedQuery;
        try
        {
            var tab = window.OpenTab(origin + "/privacy-start" + decorated + "#section");
            var page = window.GetPage(tab);
            try { await WaitFor(page, "/privacy-start" + cleaned + "#section", token); }
            catch (OperationCanceledException error)
            {
                throw new InvalidOperationException($"Privacy fixture timed out opening {page.Core?.Source} (loading: {page.Loading}).", error);
            }
            var firstRequest = await page.Execute("window.privacyRequest?.target ?? document.title");
            Check(JsonSerializer.Deserialize<string>(firstRequest ?? "null") == "/privacy-start" + cleaned &&
                !received.Contains("/privacy-start" + decorated),
                $"The first browser-issued request should strip click IDs and keep campaign fields. Received {firstRequest}.");
            await Signal(page, enabled: true);
            await FrameSignal(enabled: true);
            await DownloadSignal(page, "on", enabled: true);

            await page.Execute($$"""
                document.body.innerHTML = '<a href="/privacy-link{{WebUtility.HtmlEncode(decorated)}}#section" style="position:fixed;inset:0">Follow link</a>';
                """);
            await CheckCleanLinkMenu(page);
            await ClickPrivacyLink(page);
            await WaitFor(page, "/privacy-link" + cleaned + "#section", token);
            Check(await page.Execute("privacyRequest.target === " + JsonSerializer.Serialize("/privacy-link" + cleaned)) == "true" &&
                await page.Execute("new URL(document.referrer).pathname") == "\"/privacy-start\"" &&
                !received.Contains("/privacy-link" + decorated),
                "A clicked link arrives at the cleaned URL with its native referrer.");
            page.Back();
            await WaitFor(page, "/privacy-start" + cleaned + "#section", token);

            await page.Execute($$"""
                const form = document.createElement('form');
                form.action = '/privacy-post{{decorated}}';
                form.method = 'post';
                const field = document.createElement('input');
                field.name = 'message';
                field.value = 'hello';
                form.append(field);
                document.body.append(form);
                form.submit();
                """);
            await WaitFor(page, "/privacy-post" + cleaned, token);
            Check(await page.Execute("privacyRequest.method === 'POST' && privacyRequest.body === 'message=hello' && " +
                "privacyRequest.contentType === 'application/x-www-form-urlencoded' && " +
                "new URL(document.referrer).pathname === '/privacy-start'") == "true" &&
                received.Contains("/privacy-post" + cleaned) && !received.Contains("/privacy-post" + decorated),
                "Cleaning a POST action preserves its method, body, content type and referrer.");

            page.Navigate(new Uri(origin + "/privacy-redirect"));
            await WaitFor(page, "/privacy-redirected" + cleaned, token);
            Check(await page.Execute("privacyRequest.target === " + JsonSerializer.Serialize("/privacy-redirected" + cleaned)) == "true" &&
                !received.Contains("/privacy-redirected" + decorated),
                "An HTTP redirect reaches its destination without the ad-click identifier.");

            // Exercise the full navigation list through a page-initiated load.
            // A key can retain one literal byte, but not another occurrence, an
            // encoded spelling or a value outside that range.
            const string retained = "?gclid=255&hsctatracking=keep&UTM_Source=campaign&si=shared&keep=%41&keep=a%2Bb";
            const string identifiers = "&__hsfp=x&__hssc=x&__hstc=x&__s=x&_hsenc=x&_openstat=x&hs%43taTracking=x&mkt_tok=x&s_cid=x" +
                "&%6Dc_eid=x&ml_subscriber=x&ml_subscriber_hash=x&oly_anon_id=x&oly_enc_id=x&rb_clickid=x&vero_conv=x&vero_id=x&wickedid=x" +
                "&dclid&fbclid=256&gbraid=x&gclid=123&msclkid=%31%32%33&ttclid=x&twclid=x&wbraid=x&yclid=";
            const string corpus = "/privacy-rules" + retained + identifiers;
            await page.Execute("location.href = " + JsonSerializer.Serialize(corpus + "#section"));
            await WaitForDocumentCheck(page, "window.privacyRequest?.target === " + JsonSerializer.Serialize("/privacy-rules" + retained) +
                " && location.hash === '#section'", "All navigation rules apply before the first network request.", token);
            Check(received.Where(path => path.StartsWith("/privacy-rules?", StringComparison.Ordinal))
                .SequenceEqual(new[] { "/privacy-rules" + retained }), "The complete decorated query never reached the server.");

            const string escaped = "/privacy-escapes?keep=%41&mark=%7e&utm_source=campaign";
            page.Navigate(new Uri(origin + escaped + "&gclid=click#section"));
            await WaitForDocumentCheck(page, "window.privacyRequest?.target === " + JsonSerializer.Serialize(escaped),
                "The HTTP request keeps the spelling of escaped values when a click ID is stripped.", token);
            const string signed = "/privacy-signed?gclid=click&%73ignature=abc&keep=%41";
            page.Navigate(new Uri(origin + signed));
            await WaitForDocumentCheck(page, "window.privacyRequest?.target === '/privacy-signed?%73ignature=abc&keep=%41'",
                "Navigation strips the click ID from a signed URL and preserves surviving query bytes.", token);
            var filterState = (prefs.Shield, prefs.UsesCustomFilters, prefs.CustomFilters);
            try
            {
                prefs.Shield = prefs.UsesCustomFilters = true;
                prefs.CustomFilters = "/privacy-worker-blocked";
                await app.Filters.Update(prefs, cacheOnly: true).WaitAsync(token);
                await WorkerSignals(page, "on", documentEnabled: true, profileEnabled: true);
                Check(!received.Contains("/privacy-worker-blocked"), "Filtered worker requests never reach the server.");
            }
            finally
            {
                (prefs.Shield, prefs.UsesCustomFilters, prefs.CustomFilters) = filterState;
                await app.Filters.Update(prefs, cacheOnly: true).WaitAsync(token);
            }

            await SetPrivacySignal(false);
            prefs.StripTracking = prefs.TriesHTTPSFirst = false;
            window.RefreshPreferences();
            await Signal(page, enabled: true);
            await FrameSignal(enabled: true);
            await WorkerSignals(page, "on-document-off-pref", documentEnabled: true, profileEnabled: false, reuseDedicated: true);
            page.Reload();
            await WaitForDocumentCheck(page, "navigator.globalPrivacyControl === false && privacyRequest.gpc === ''",
                "Reloading an open tab adopts the new GPC preference.", token);
            await page.Execute("location.href = " + JsonSerializer.Serialize(corpus));
            await WaitForDocumentCheck(page, "window.privacyRequest?.target === " + JsonSerializer.Serialize(corpus),
                "Turning off click removal preserves the entire query on the next script navigation.", token);
            page.Navigate(new Uri(origin + "/privacy-off" + decorated));
            await WaitFor(page, "/privacy-off" + decorated, token);
            await Signal(page, enabled: false);
            await FrameSignal(enabled: false);
            await WorkerSignals(page, "off", documentEnabled: false, profileEnabled: false);
            await CheckSharedWorkerIsolation();
            await DownloadSignal(page, "off", enabled: false);

            var retryPath = origin + "/privacy-download-retry";
            page.Navigate(new Uri(retryPath));
            var failed = await Poll(() => app.Fetches.Listed(window.CurrentProfile).FirstOrDefault(item =>
                item.Record.Url == retryPath && item.CanRetry), token, "The truncated download did not become retryable.");
            prefs.GlobalPrivacyControl = true;
            Volatile.Write(ref retryReady, true);
            await app.Fetches.Retry(window, failed, Path.Combine(downloads, "retry.txt")).WaitAsync(token);
            await CheckDownload(retryPath, enabled: true);
            prefs.GlobalPrivacyControl = false;

            page.Navigate(new Uri(origin + "/privacy-off" + decorated));
            await WaitFor(page, "/privacy-off" + decorated, token);
            window.Select(tab, focus: false);
            window.ShowWebPanel(tab);
            var panelCore = await WaitPanel("/privacy-off" + decorated);
            Check(await panelCore.ExecuteScriptAsync("privacyRequest.gpc === '' && navigator.globalPrivacyControl === false") == "true",
                "A website panel obeys the disabled GPC preference.");
            prefs.GlobalPrivacyControl = prefs.StripTracking = true;
            window.RefreshPreferences();
            Check(await panelCore.ExecuteScriptAsync("navigator.globalPrivacyControl === false") == "true",
                "An already loaded website panel keeps its GPC value when the setting changes.");
            await panelCore.ExecuteScriptAsync("fetch('/privacy-resource?panel-before-reload').then(r=>r.text()).then(s=>window.panelFetch=s)");
            while (await panelCore.ExecuteScriptAsync("window.panelFetch") == "null") await Task.Delay(25, token);
            Check(await panelCore.ExecuteScriptAsync("window.panelFetch") == "\"\"",
                "An already loaded website panel keeps its request header until its next navigation.");
            await PanelFrameSignal(panelCore, enabled: false);
            await panelCore.ExecuteScriptAsync("location.href = '/privacy-panel" + decorated + "'");
            Check(ReferenceEquals(panelCore, await WaitPanel("/privacy-panel" + decorated)) &&
                received.Contains("/privacy-panel" + decorated),
                "A panel created with click removal off keeps its configuration on later navigations.");
            Check(await panelCore.ExecuteScriptAsync("privacyRequest.gpc === '1' && privacyOnLoad === true") == "true",
                "An open website panel takes the updated GPC preference on its next navigation.");

            Check(window.CloseWebPanel(), "The original website panel closes.");
            window.ShowWebPanel(tab);
            var reopened = await WaitPanel("/privacy-off" + cleaned);
            Check(!ReferenceEquals(panelCore, reopened) && received.Contains("/privacy-off" + cleaned),
                "A newly created panel removes click IDs on its initial request using the current preference.");
            panelCore = reopened;
            prefs.GlobalPrivacyControl = prefs.StripTracking = false;
            window.RefreshPreferences();
            await PanelFrameSignal(panelCore, enabled: true);
            var reloadPanel = VisualChildren(window).OfType<Button>().Single(button =>
                System.Windows.Automation.AutomationProperties.GetName(button) == "Reload side panel");
            reloadPanel.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, reloadPanel));
            await CheckPanelScript(panelCore, "window.privacyOnLoad === false && window.privacyRequest?.gpc === ''",
                "Reloading the open panel uses the current preference for both the header and the first script.");
            await PanelFrameSignal(panelCore, enabled: false);
            await panelCore.ExecuteScriptAsync("location.href = '/privacy-panel-after-toggle" + decorated + "#anchor'");
            Check(ReferenceEquals(panelCore, await WaitPanel("/privacy-panel-after-toggle" + cleaned + "#anchor")) &&
                received.Contains("/privacy-panel-after-toggle" + cleaned) && !received.Contains("/privacy-panel-after-toggle" + decorated),
                "A panel created with click removal on keeps stripping after the preference is turned off.");
            await CheckPanelScript(panelCore, "window.privacyOnLoad === false && window.privacyRequest?.gpc === ''",
                "Click filtering in a panel is independent of its live GPC preference.");

            await CheckNewTabClickFiltering();

            var privateTab = window.OpenTab(origin + "/privacy-private" + decorated, isPrivate: true);
            var privatePage = window.GetPage(privateTab);
            await WaitFor(privatePage, "/privacy-private" + cleaned, token);
            await Signal(privatePage, enabled: true);
            await WorkerSignals(privatePage, "private", documentEnabled: true, profileEnabled: true);
            await Signal(page, enabled: false);

            var crossOrigin = $"http://localhost:{((IPEndPoint)listener.LocalEndpoint).Port}";
            page.Navigate(new Uri(origin + "/privacy-cross-origin-redirect"));
            await WaitFor(page, "/privacy-cross-origin-destination" + decorated + "#section", token);
            Check(page.Core!.Source == crossOrigin + "/privacy-cross-origin-destination" + decorated + "#section",
                "With click removal off, a redirect to another origin keeps its click ID and fragment.");
            await Signal(page, enabled: false);
            await WorkerSignals(page, "cross-origin-off", documentEnabled: false, profileEnabled: false);
            await SetPrivacySignal(true);
            prefs.StripTracking = true;
            window.RefreshPreferences();
            await WorkerSignals(page, "off-document-on-pref", documentEnabled: false, profileEnabled: true, reuseDedicated: true);
            page.Reload();
            await WaitFor(page, "/privacy-cross-origin-destination" + cleaned + "#section", token);
            Check(received.Count(target => target == "/privacy-cross-origin-destination" + decorated) == 1,
                "Reloading an open tab applies the enabled click-ID preference before the request.");
            // Both documents have the same cleaned URL. The old one can still
            // report readyState=complete until the redirect starts.
            await page.Execute("window.beforePrivacyRedirect = true");
            page.Navigate(new Uri(origin + "/privacy-cross-origin-redirect"));
            await WaitForDocumentCheck(page, "!!window.privacyRequest && !window.beforePrivacyRedirect",
                "The second cross-origin redirect must commit a new document.", token);
            await WaitFor(page, "/privacy-cross-origin-destination" + cleaned + "#section", token);
            Check(page.Core!.Source == crossOrigin + "/privacy-cross-origin-destination" + cleaned + "#section" &&
                JsonSerializer.Deserialize<string>(await page.Execute("privacyRequest.target") ?? "null") == "/privacy-cross-origin-destination" + cleaned,
                "With click removal on, the destination server sees the cleaned address across origins.");
            await Signal(page, enabled: true);
            await WorkerSignals(page, "cross-origin-on", documentEnabled: true, profileEnabled: true);
            page.Navigate(new Uri(origin + "/privacy-held-redirect"));
            await redirectRequested.Task.WaitAsync(token);
            prefs.GlobalPrivacyControl = false;
            window.RefreshPreferences();
            await page.UpdateDocumentScript().WaitAsync(token);
            releaseRedirect.SetResult();
            await WaitFor(page, "/privacy-held-destination" + cleaned, token);
            Check(page.Core!.Source == crossOrigin + "/privacy-held-destination" + cleaned,
                "The pending navigation completes at the other origin after the GPC preference changes.");
            await Signal(page, enabled: true);
            await WorkerSignals(page, "held-redirect", documentEnabled: true, profileEnabled: false);
            prefs.GlobalPrivacyControl = prefs.StripTracking = false;

            if (aliases)
            {
                // The focused runner maps search-privacy.invalid to this listener and blocks other names.
                var port = ((IPEndPoint)listener.LocalEndpoint).Port;
                var http = $"http://search-privacy.invalid:{port}";
                window.Select(tab, focus: false);
                var core = page.Core!;
                var completed = new List<string>();
                core.NavigationCompleted += (_, args) => completed.Add($"{core.Source} {args.WebErrorStatus}");
                prefs.TriesHTTPSFirst = true;
                page.Navigate(new Uri(http + "/privacy-fallback" + decorated));
                await WaitForHTTP("/privacy-fallback" + decorated);
                Check(core.Source == http + "/privacy-fallback" + decorated && Volatile.Read(ref tlsAttempts) > 0,
                    "HTTPS-first tries TLS before opening the original HTTP URL on the same port.");
                var prior = Volatile.Read(ref tlsAttempts);
                await page.Execute("location.href = '/privacy-script-upgrade'");
                await WaitForHTTP("/privacy-script-upgrade");
                Check(Volatile.Read(ref tlsAttempts) > prior, "HTTPS-first covers a script-triggered top-level HTTP navigation.");
                var explicitHTTPS = $"https://search-privacy.invalid:{port}/privacy-explicit-https";
                page.Navigate(new Uri(explicitHTTPS));
                await WaitFor(page, "/privacy-explicit-https", token);
                Check(core.Source == explicitHTTPS && await page.Execute("typeof privacyRequest") == "\"undefined\"",
                    "An explicitly requested HTTPS URL keeps its error instead of retrying over HTTP.");
                prior = Volatile.Read(ref tlsAttempts);
                prefs.TriesHTTPSFirst = false;
                page.Navigate(new Uri(http + "/privacy-no-upgrade"));
                await WaitFor(page, "/privacy-no-upgrade", token);
                Check(core.Source == http + "/privacy-no-upgrade" && prior == Volatile.Read(ref tlsAttempts),
                    "Disabling HTTPS-first leaves subsequent explicit HTTP addresses as asked.");

                async Task WaitForHTTP(string path)
                {
                    using var attempt = CancellationTokenSource.CreateLinkedTokenSource(token);
                    attempt.CancelAfter(TimeSpan.FromSeconds(8));
                    try
                    {
                        await WaitForDocumentCheck(page, "location.protocol === 'http:' && " +
                            "window.privacyRequest?.target === " + JsonSerializer.Serialize(path),
                            "The HTTP-only host did not load.", attempt.Token);
                    }
                    catch (InvalidOperationException error)
                    {
                        throw new InvalidOperationException($"Expected HTTP fallback for {path} after {tlsAttempts} TLS attempts. " +
                            string.Join(", ", completed), error);
                    }
                }
            }

            await File.WriteAllLinesAsync(Path.Combine(app.DataPath, "privacy-workers.txt"), workerObservations, token);
            // Finish every phase before reporting a late shared worker so a
            // failed run still identifies each affected script and preference.
            Check(delayedStarts.Count == 0, "Shared workers ran before GPC installation: " + string.Join(", ", delayedStarts));

            async Task SetPrivacySignal(bool enabled)
            {
                var active = window.Active;
                window.ShowSettingsCategory("Privacy");
                await Idle(window, token);
                var settings = VisualChildren(window).OfType<WpfSettings>().Single();
                var toggle = VisualChildren(settings).OfType<CheckBox>().Single(box =>
                    System.Windows.Automation.AutomationProperties.GetName(box) is
                        "Send Global Privacy Control" or "Tell sites not to sell or share your data");
                Check(toggle.IsEnabled && toggle.IsChecked == !enabled,
                    "The visible Global Privacy Control setting reflects the saved value.");
                toggle.IsChecked = enabled;
                toggle.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
                await Idle(window, token);
                Check(prefs.GlobalPrivacyControl == enabled, "The Global Privacy Control setting saves the new value.");
                if (active is not null) window.Select(active, focus: false);
            }

            async Task CheckNewTabClickFiltering()
            {
                async Task SetClickRemoval(bool enabled)
                {
                    window.ShowSettingsCategory("Privacy");
                    await Idle(window, token);
                    var settings = VisualChildren(window).OfType<WpfSettings>().Single();
                    var toggle = VisualChildren(settings).OfType<CheckBox>().Single(box =>
                        System.Windows.Automation.AutomationProperties.GetName(box) == "Remove click trackers from links");
                    Check(toggle.IsEnabled && toggle.IsChecked == !enabled, "The Privacy switch reflects the saved selection.");
                    toggle.IsChecked = enabled;
                    toggle.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
                    await Idle(window, token);
                    Check(prefs.StripTracking == enabled && !prefs.GlobalPrivacyControl,
                        "The Settings switch only changes click-ID removal.");
                }

                var lazy = prefs.LazyTabs;
                try
                {
                    prefs.LazyTabs = true;
                    var waiting = window.OpenPageLink(tab, new Uri(origin + "/privacy-deferred" + decorated + "#anchor"),
                        foreground: false, controlClick: false);
                    Check(waiting.Waiting && !window.HasLivePage(waiting) && !received.Contains("/privacy-deferred" + decorated),
                        "A background link waits without an initial request while click removal is disabled.");
                    await SetClickRemoval(true);
                    window.Select(waiting, focus: false);
                    var awake = window.GetPage(waiting);
                    await WaitFor(awake, "/privacy-deferred" + cleaned + "#anchor", token);
                    Check(received.Contains("/privacy-deferred" + cleaned) && !received.Contains("/privacy-deferred" + decorated),
                        "A waiting tab reads the current click-removal switch when its WebView is created.");

                    var expression = "void window.open('/privacy-child" + decorated + "#anchor', '_blank')";
                    await awake.Core!.CallDevToolsProtocolMethodAsync("Runtime.evaluate",
                        JsonSerializer.Serialize(new { expression, userGesture = true })).WaitAsync(token);
                    var child = await Poll(() => window.Active != waiting ? window.Active : null, token,
                        "The site did not open a child tab.");
                    var childPage = window.GetPage(child);
                    await WaitFor(childPage, "/privacy-child" + cleaned + "#anchor", token);
                    Check(await childPage.Execute("window.opener !== null && privacyRequest.gpc === ''") == "true" &&
                        received.Contains("/privacy-child" + cleaned) && !received.Contains("/privacy-child" + decorated),
                        "A script-opened tab keeps its opener and strips click IDs before the first request with GPC off.");
                    await SetClickRemoval(false);
                    window.Select(child, focus: false);
                    await childPage.Execute("location.href = '/privacy-child-off" + decorated + "'");
                    await WaitFor(childPage, "/privacy-child-off" + decorated, token);
                    Check(received.Contains("/privacy-child-off" + decorated),
                        "A tab opened by a site follows the changed switch on its next navigation.");
                }
                finally
                {
                    prefs.LazyTabs = lazy;
                    prefs.StripTracking = false;
                    window.Select(tab, focus: false);
                    window.RefreshPreferences();
                }
            }

            async Task CheckSharedWorkerIsolation()
            {
                // Start another document with a different preference. A new named worker
                // must not change the getter on a running worker with the same script URL.
                await SetPrivacySignal(true);
                var other = window.GetPage(window.OpenTab(origin + "/privacy-new-document"));
                try
                {
                    await WaitFor(other, "/privacy-new-document", token);
                    await ReadWorker(page, "old", false);
                    await ReadWorker(other, "new", true);
                    await ReadWorker(page, "old", false);
                    await ReadModule(page, "off", false);
                    await ReadModule(other, "on", true);
                    await other.Execute("""
                        void fetch('/privacy-worker-isolation').then(r => r.text()).then(s =>
                          window.ordinaryFetch = s.startsWith('/* original */'));
                        """);
                    await WaitForDocumentCheck(other, "window.ordinaryFetch === true",
                        "A fetch of the same JavaScript URL receives the original bytes.", token);
                }
                finally
                {
                    await page.Execute("window.persistentPort?.close()");
                    if (window.Active == other.Tab) window.ExecuteCommand("closeTab");
                    window.Select(page.Tab, focus: false);
                    await SetPrivacySignal(false);
                }

                async Task ReadModule(TabPage target, string name, bool enabled)
                {
                    await target.Execute($$"""
                        window.modulePort = new SharedWorker('/privacy-module-entry', {type:'module', name:'{{name}}'}).port;
                        modulePort.onmessage = event => window.moduleObservation = event.data;
                        """);
                    await WaitForDocumentCheck(target, "window.moduleObservation !== undefined",
                        "A shared module worker loaded its relative import.", token);
                    var report = await target.Execute("window.moduleObservation");
                    Check(report == (enabled ? "[true,true]" : "[false,false]"),
                        $"A statically imported module and its entry script see GPC {name}. Got {report}.");
                    await target.Execute("modulePort.close()");
                }

                async Task ReadWorker(TabPage target, string name, bool enabled)
                {
                    await target.Execute($$"""
                        window.workerReport = null;
                        window.persistentPort ??= new SharedWorker('/privacy-worker-isolation', '{{name}}').port;
                        persistentPort.onmessage = event => window.workerReport = event.data;
                        persistentPort.postMessage('read');
                        """);
                    await WaitForDocumentCheck(target, "window.workerReport !== null",
                        "The named worker responded.", token);
                    var report = await target.Execute("window.workerReport");
                    Check(report == (enabled ? "[true,true,true,true]" : "[false,false,true,true]"),
                        $"Shared worker {name} keeps its own initial and live GPC, strict mode and CSP. Got {report}.");
                }
            }

            async Task WorkerSignals(TabPage checkedPage, string phase, bool documentEnabled, bool profileEnabled,
                bool reuseDedicated = false)
            {
                var dedicatedWorker = reuseDedicated ? "window.privacyDedicatedWorker" : $"new Worker('/privacy-dedicated-worker?{phase}')";
                await checkedPage.Execute($$"""
                    window.privacyWorkers = {};
                    (async () => {
                        const worker = {{dedicatedWorker}};
                        window.privacyDedicatedWorker = worker;
                        worker.onmessage = event => privacyWorkers.dedicated = event.data;
                        worker.onerror = event => privacyWorkers.dedicated = {error: event.message || 'Worker load failed'};
                        worker.postMessage('/privacy-resource?dedicated-{{phase}}');
                    })().catch(error => privacyWorkers.dedicated = {error: String(error)});
                    // Two names, one URL. Both workers must receive the getter
                    // before running their respective classic and module scripts.
                    for (const [name, type] of [['shared', 'classic'], ['sharedModule', 'module']]) {
                        try {
                            const worker = new SharedWorker('/privacy-shared-worker?{{phase}}', { name: name + '-{{phase}}', type });
                            worker.onerror = event => privacyWorkers[name] = {error: event.message || 'Shared worker load failed'};
                            worker.port.onmessage = event => {
                                privacyWorkers[name] = event.data;
                                worker.port.close();
                            };
                            worker.port.postMessage('/privacy-resource?' + name + '-{{phase}}');
                        } catch (error) {
                            privacyWorkers[name] = {error: String(error)};
                        }
                    }
                    (async () => {
                        const registration = await navigator.serviceWorker.register('/privacy-service-worker?{{phase}}',
                            { scope: '/privacy-worker-scope/{{phase}}/' });
                        let result;
                        try {
                            const worker = registration.installing || registration.waiting || registration.active;
                            await new Promise((resolve, reject) => {
                                function checkState() {
                                    if (worker.state === 'activated') resolve();
                                    if (worker.state === 'redundant') reject(new Error('Service worker became redundant'));
                                }
                                worker.addEventListener('statechange', checkState);
                                checkState();
                            });
                            const channel = new MessageChannel();
                            result = await new Promise(resolve => {
                                channel.port1.onmessage = event => resolve(event.data);
                                worker.postMessage('/privacy-resource?service-{{phase}}', [channel.port2]);
                            });
                            channel.port1.close();
                        } finally {
                            await registration.unregister();
                        }
                        privacyWorkers.service = result;
                    })().catch(error => privacyWorkers.service = {error: String(error)});
                    """);
                try
                {
                    await WaitForDocumentCheck(checkedPage, "Object.keys(window.privacyWorkers ?? {}).length === 4",
                        $"All four workers report their GPC observations ({phase}).", token);
                }
                catch (InvalidOperationException failure)
                {
                    throw new InvalidOperationException(failure.Message + " " + await checkedPage.Execute("privacyWorkers"), failure);
                }
                using var results = JsonDocument.Parse(await checkedPage.Execute("privacyWorkers") ?? "null");
                CheckWorker("dedicated", documentEnabled, documentEnabled);
                // WebView2 routes the shared worker's entry script through the document.
                // Fetches from shared and service workers can reach any view in the profile.
                CheckWorker("shared", documentEnabled, profileEnabled);
                CheckWorker("sharedModule", documentEnabled, profileEnabled);
                CheckWorker("service", profileEnabled, profileEnabled);

                void CheckWorker(string kind, bool scriptEnabled, bool fetchEnabled)
                {
                    var result = results.RootElement.GetProperty(kind);
                    Check(!result.TryGetProperty("error", out _), $"{kind} worker failed ({phase}): {result}.");
                    Check(result.GetProperty("filtered").GetInt32() == (phase == "on" ? 403 : 200),
                        $"{kind} worker must follow the current filter setting ({phase}). Got {result}.");
                    Check(result.GetProperty("script").GetString() == (scriptEnabled ? "1" : "") &&
                        result.GetProperty("fetch").GetString() == (fetchEnabled ? "1" : ""),
                        $"{kind} worker script and fetch have the expected Sec-GPC headers ({phase}). Got {result}.");
                    var first = result.GetProperty("firstSignal");
                    var live = result.GetProperty("liveSignal");
                    var expected = scriptEnabled ? JsonValueKind.True : JsonValueKind.False;
                    Check(live.ValueKind == expected, $"{kind} worker keeps the GPC value during fetch ({phase}). Got {result}.");
                    if (kind is "shared" or "sharedModule" && first.ValueKind == JsonValueKind.String && first.GetString() == "absent")
                        delayedStarts.Add($"{phase} {kind}");
                    else Check(first.ValueKind == expected, $"{kind} worker exposes GPC at startup ({phase}). Got {result}.");
                    workerObservations.Add($"{phase} {kind}: {result}");
                }
            }

            async Task DownloadSignal(TabPage checkedPage, string phase, bool enabled)
            {
                var target = origin + "/privacy-download-" + phase;
                checkedPage.Navigate(new Uri(target));
                await CheckDownload(target, enabled);
            }

            async Task ClickPrivacyLink(TabPage checkedPage, string button = "left")
            {
                foreach (var type in new[] { "mousePressed", "mouseReleased" })
                    await checkedPage.Core!.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent",
                        JsonSerializer.Serialize(new { type, x = 20, y = 20, button, clickCount = 1 })).WaitAsync(token);
            }

            async Task CheckCleanLinkMenu(TabPage checkedPage)
            {
                var menu = new TaskCompletionSource<string[]>(TaskCreationOptions.RunContinuationsAsynchronously);
                var copied = new TaskCompletionSource<DataObject>(TaskCreationOptions.RunContinuationsAsynchronously);
                window.WriteAddressClipboard = data => copied.TrySetResult(data);
                var core = checkedPage.Core!;
                EventHandler<CoreWebView2ContextMenuRequestedEventArgs> requested = (_, args) =>
                {
                    if (args.MenuItems.FirstOrDefault(item => item.Label == "Copy Clean Link") is { } command)
                        args.SelectedCommandId = command.CommandId;
                    args.Handled = true;
                    menu.TrySetResult(args.MenuItems.Select(item => item.Label).ToArray());
                };
                core.ContextMenuRequested += requested;
                try
                {
                    await ClickPrivacyLink(checkedPage, "right");
                    var entries = await menu.Task.WaitAsync(token);
                    Check(entries.Contains("Copy Clean Link"), "A page link offers Copy Clean Link in WebView2's own menu.");
                    var data = await copied.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
                    var bytes = Encoding.Unicode.GetBytes(origin + "/privacy-link?keep=1&si=share#section\0");
                    Check(ReadFormat(data, DataFormats.UnicodeText, -1, bytes.Length).SequenceEqual(bytes),
                        "The native command copies the clicked link as exact UTF-16 bytes to a private OLE object.");
                }
                finally { core.ContextMenuRequested -= requested; }
            }

            async Task CheckDownload(string target, bool enabled)
            {
                var item = await Poll(() => window.Library.Downloads.FirstOrDefault(item => item.Url == target), token,
                    $"The privacy download did not complete ({target}).");
                Check(await File.ReadAllTextAsync(item.Path, token) == (enabled ? "gpc=1" : "gpc="),
                    $"The download request sends the expected GPC header ({target}).");
            }

            async Task FrameSignal(bool enabled)
            {
                var header = enabled ? "1" : "";
                var onLoad = enabled ? "true" : "false";
                await page.Execute($$"""
                    document.getElementById('privacy-frame')?.remove();
                    document.getElementById('privacy-srcdoc')?.remove();
                    const inline = document.createElement('iframe');
                    inline.id = 'privacy-srcdoc';
                    inline.srcdoc = '<script>window.firstSignal = navigator.globalPrivacyControl<\/script>';
                    document.body.append(inline);
                    const frame = document.createElement('iframe');
                    frame.id = 'privacy-frame';
                    frame.src = '/privacy-frame{{decorated}}';
                    document.body.append(frame);
                    """);
                try
                {
                    await WaitForDocumentCheck(page, $$"""
                        (() => {
                            const frame = document.getElementById('privacy-frame')?.contentWindow;
                            return document.getElementById('privacy-srcdoc')?.contentWindow.firstSignal === {{onLoad}} &&
                                frame?.privacyRequest?.target === '/privacy-frame{{decorated}}' &&
                                frame.privacyRequest.gpc === '{{header}}' && frame.privacyOnLoad === {{onLoad}};
                        })()
                        """, $"A subframe keeps its address and matches the GPC preference ({enabled}).", token);
                }
                catch (InvalidOperationException failure)
                {
                    var details = await page.Execute("""
                        (() => {
                            const frame = document.getElementById('privacy-frame')?.contentWindow;
                            return [frame?.location.href, frame?.privacyRequest, frame?.privacyOnLoad];
                        })()
                        """);
                    throw new InvalidOperationException(failure.Message + " " + details, failure);
                }
            }

            async Task Signal(TabPage checkedPage, bool enabled)
            {
                var header = enabled ? "1" : "";
                var onLoad = enabled ? "true" : "false";
                Check(await checkedPage.Execute($"navigator.globalPrivacyControl === {onLoad} && privacyOnLoad === {onLoad} && privacyRequest.gpc === '{header}'") == "true",
                    "The first inline script and the main document request agree on GPC.");
                await checkedPage.Execute("""
                    window.privacyFetch = null;
                    fetch('/privacy-resource').then(response => response.text()).then(value => window.privacyFetch = value)
                        .catch(error => window.privacyFetch = String(error));
                    """);
                await WaitForDocumentCheck(checkedPage, "typeof window.privacyFetch === 'string'",
                    "The document finished its same-origin fetch.", token);
                var observed = await checkedPage.Execute("window.privacyFetch");
                Check(observed == JsonSerializer.Serialize(header),
                    $"A same-origin fetch sends the expected GPC header ({enabled}). Got {observed}.");
            }

            async Task<CoreWebView2> WaitPanel(string target)
            {
                string? current = null;
                for (var attempt = 0; attempt < 160; attempt++)
                {
                    var panel = VisualChildren(window).OfType<WebView2CompositionControl>()
                        .FirstOrDefault(view => System.Windows.Automation.AutomationProperties.GetName(view) == "Side panel website");
                    if (panel?.CoreWebView2 is { } core)
                    {
                        current = core.Source;
                        if (current == origin + target &&
                            await core.ExecuteScriptAsync("typeof privacyRequest === 'object'").WaitAsync(token) == "true") return core;
                    }
                    await Task.Delay(35, token);
                }
                throw new InvalidOperationException($"Expected the website panel at {target}. Panel source: {current}; tab: {tab.Url}.");
            }

            async Task PanelFrameSignal(CoreWebView2 panel, bool enabled)
            {
                var frameURL = $"http://localhost:{((IPEndPoint)listener.LocalEndpoint).Port}/privacy-panel-frame";
                await panel.ExecuteScriptAsync($$"""
                    (() => {
                        const url = new URL({{JsonSerializer.Serialize(frameURL)}});
                        const frame = document.createElement('iframe');
                        window.privacyPanelFrame = null;
                        window.addEventListener('message', event => {
                            if (event.origin === url.origin && event.source === frame.contentWindow)
                                window.privacyPanelFrame = event.data;
                        });
                        frame.src = url;
                        document.body.append(frame);
                    })();
                    """).WaitAsync(token);
                await CheckPanelScript(panel, "window.privacyPanelFrame?.header !== undefined", "The cross-origin frame reports its signal.");
                using var result = JsonDocument.Parse(await panel.ExecuteScriptAsync("window.privacyPanelFrame").WaitAsync(token));
                Check(result.RootElement.GetProperty("header").GetString() == (enabled ? "1" : "") &&
                    result.RootElement.GetProperty("firstScript").GetBoolean() == enabled,
                    $"A new cross-origin frame uses its panel's loaded GPC value ({enabled}). Got {result.RootElement}.");
            }

            async Task CheckPanelScript(CoreWebView2 panel, string script, string failure)
            {
                for (var attempt = 0; attempt < 160; attempt++)
                {
                    if (await panel.ExecuteScriptAsync(script).WaitAsync(token) == "true") return;
                    await Task.Delay(35, token);
                }
                throw new InvalidOperationException(failure);
            }
        }
        finally
        {
            if (!window.IsClosed) window.CloseRequested();
            app.Fetches.ForgetFolder(space.Id);
            (prefs.GlobalPrivacyControl, prefs.StripTracking, prefs.TriesHTTPSFirst, prefs.PrivateTabsInSeparateWindow,
                prefs.AskToSaveDownloads, prefs.DownloadFolder) = saved;
            await limit.CancelAsync();
            try { await serving; }
            catch (OperationCanceledException) { }
        }

        Task HoldRedirect(CancellationToken requestToken)
        {
            redirectRequested.TrySetResult();
            return releaseRedirect.Task.WaitAsync(requestToken);
        }
    }

    private static void CheckPrivacyNavigationPolicy()
    {
        var prefs = new Preferences();
        Check(prefs.GlobalPrivacyControl && prefs.StripTracking && prefs.TriesHTTPSFirst, "All three privacy preferences default on.");
        var decorated = new Uri("http://search.invalid:8123/landing?%66bclid=1&UTM_Source=campaign&gclid=2&keep=a%2Bb#section");
        var clean = new Uri("http://search.invalid:8123/landing?UTM_Source=campaign&keep=a%2Bb#section");
        var secure = new Uri("https://search.invalid:8123/landing?UTM_Source=campaign&keep=a%2Bb#section");
        var policy = new PrivacyNavigation();
        Check(policy.Prepare(decorated, prefs).AbsoluteUri == secure.AbsoluteUri,
            "HTTPS-first preserves the port, fragment and the spelling of surviving query fields.");
        policy.Starting(secure, 1, redirected: false, newDocument: true);
        Check(policy.Complete(2, secure, 0, NavigationFailure.Refused) == null &&
            policy.Complete(1, secure, 0, NavigationFailure.Refused)?.AbsoluteUri == clean.AbsoluteUri &&
            policy.Complete(1, secure, 0, NavigationFailure.Refused) == null,
            "A refused upgrade retries its own cleaned HTTP address once.");
        policy.Prepare(decorated, prefs);
        policy.Starting(secure, 3, redirected: false, newDocument: true);
        policy.CertificateError(secure);
        Check(policy.Complete(3, secure, 0, NavigationFailure.Refused) == null, "A certificate failure precludes fallback.");
        policy.Prepare(secure, prefs);
        policy.Starting(secure, 4, redirected: false, newDocument: true);
        Check(policy.Complete(4, secure, 0, NavigationFailure.TLSProtocol) == null,
            "Explicit HTTPS stays HTTPS after a TLS protocol failure.");
        policy.Prepare(secure, prefs, guessed: true);
        policy.Starting(secure, 6, redirected: false, newDocument: true);
        Check(policy.Complete(6, secure, 0, NavigationFailure.TLSProtocol)?.AbsoluteUri == clean.AbsoluteUri,
            "A guessed address can retry after a confirmed TLS protocol failure.");
        policy.Prepare(decorated, prefs);
        policy.Starting(secure, 5, redirected: false, newDocument: true);
        var other = new Uri(secure, "/redirected");
        policy.Starting(other, 5, redirected: true, newDocument: true);
        Check(policy.Complete(5, other, 0, NavigationFailure.Refused) == null, "An HTTPS server redirect discards the original fallback.");
        Check(policy.Prepare(CaptivePortal.LoginPage, prefs) == CaptivePortal.LoginPage &&
            policy.Prepare(new Uri("http://dev.localhost:8123/"), prefs).Scheme == "http",
            "Captive-portal and local addresses use the requested scheme.");
        prefs.TriesHTTPSFirst = prefs.StripTracking = false;
        Check(policy.Prepare(decorated, prefs) == decorated &&
            policy.Prepare(decorated, prefs, privateBrowsing: true).AbsoluteUri == clean.AbsoluteUri,
            "The toggles preserve the requested URL with both off, while private browsing still strips click IDs.");
    }

    private static async Task ServePrivacyRequests(TcpListener listener, Func<bool> retryReady, Action? observeTls,
        Func<CancellationToken, Task> holdRedirect, ConcurrentQueue<string> received, CancellationToken token)
    {
        var requests = new List<Task>();
        try
        {
            while (!token.IsCancellationRequested)
            {
                var client = await listener.AcceptTcpClientAsync(token).ConfigureAwait(false);
                requests.RemoveAll(task => task.IsCompletedSuccessfully);
                requests.Add(ServePrivacyRequest(client, retryReady, observeTls, holdRedirect, received, token));
            }
        }
        finally { await Task.WhenAll(requests).ConfigureAwait(false); }
    }

    private static async Task ServePrivacyRequest(TcpClient client, Func<bool> retryReady, Action? observeTls,
        Func<CancellationToken, Task> holdRedirect, ConcurrentQueue<string> received, CancellationToken token)
    {
        using (client)
        {
            try
            {
                using var stream = client.GetStream();
                if (observeTls != null)
                {
                    var first = new byte[1];
                    if (await client.Client.ReceiveAsync(first, SocketFlags.Peek, token).ConfigureAwait(false) == 0) return;
                    if (first[0] == 0x16)
                    {
                        observeTls();
                        var tlsHeader = new byte[5];
                        await stream.ReadExactlyAsync(tlsHeader, token).ConfigureAwait(false);
                        var recordLength = (tlsHeader[3] << 8) | tlsHeader[4];
                        await stream.ReadExactlyAsync(new byte[recordLength], token).ConfigureAwait(false);
                        await stream.WriteAsync("HTTP/1.1 400 Bad Request\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray(), token)
                            .ConfigureAwait(false);
                        return;
                    }
                }
                using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                if (await reader.ReadLineAsync(token).ConfigureAwait(false) is not { } request) return;
                var fields = request.Split(' ', 3);
                if (fields.Length != 3) return;
                var signals = new List<string>();
                var length = 0;
                var host = "";
                var contentType = "";
                while (await reader.ReadLineAsync(token).ConfigureAwait(false) is { Length: > 0 } header)
                {
                    if (header.StartsWith("Sec-GPC:", StringComparison.OrdinalIgnoreCase)) signals.Add(header[8..].Trim());
                    if (header.StartsWith("Host:", StringComparison.OrdinalIgnoreCase)) host = header[5..].Trim();
                    if (header.StartsWith("Content-Type:", StringComparison.OrdinalIgnoreCase)) contentType = header[13..].Trim();
                    if (header.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                        int.TryParse(header["Content-Length:".Length..], out length);
                }
                var body = new char[length];
                if (length > 0) await reader.ReadBlockAsync(body, token).ConfigureAwait(false);
                var gpc = string.Join(",", signals);
                var target = fields[1];
                received.Enqueue(target);
                var info = JsonSerializer.Serialize(new { target, method = fields[0], body = new string(body), contentType, gpc });
                var route = target.Split('?', 2)[0];
                if (route is "/privacy-redirect" or "/privacy-cross-origin-redirect" or "/privacy-held-redirect")
                {
                    if (route == "/privacy-held-redirect") await holdRedirect(token).ConfigureAwait(false);
                    var destination = route switch
                    {
                        "/privacy-held-redirect" => "http://localhost:" + host.Split(':')[^1] + "/privacy-held-destination",
                        "/privacy-cross-origin-redirect" => "http://localhost:" + host.Split(':')[^1] + "/privacy-cross-origin-destination",
                        _ => "/privacy-redirected"
                    };
                    var fragment = route == "/privacy-cross-origin-redirect" ? "#section" : "";
                    var redirect = "HTTP/1.1 302 Found\r\n" +
                        $"Location: {destination}{PrivacyDecoratedQuery}{fragment}\r\n" +
                        "Content-Length: 0\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n";
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(redirect), token)
                        .ConfigureAwait(false);
                    return;
                }
                var type = "text/plain";
                var attachment = "";
                string content;
                switch (route)
                {
                    case "/privacy-panel-frame":
                        type = "text/html";
                        content = $$"""
                            <!doctype html><script>
                                parent.postMessage({header: '{{gpc}}', firstScript: navigator.globalPrivacyControl}, '*');
                            </script>
                            """;
                        break;
                    case "/privacy-resource":
                        content = gpc;
                        break;
                    case "/privacy-module-entry":
                        type = "text/javascript";
                        content = """
                            import {initial} from './privacy-module-import';
                            const Object = null, WorkerNavigator = null, globalThis = null;
                            const live = navigator.globalPrivacyControl;
                            self.onconnect = e => e.ports[0].postMessage([initial, live]);
                            """;
                        break;
                    case "/privacy-module-import":
                        type = "text/javascript";
                        content = "export const initial = navigator.globalPrivacyControl;";
                        break;
                    case "/privacy-worker-isolation":
                        type = "application/javascript; charset=utf-8";
                        attachment = "Content-Security-Policy: script-src 'self'\r\n";
                        content = """
                            /* original */
                            'use strict';
                            const first = navigator.globalPrivacyControl;
                            const strict = (function() { return this === undefined; })();
                            let protectedByCsp = false;
                            try { new Function('return 1'); } catch (e) { protectedByCsp = e instanceof EvalError; }
                            self.onconnect = ({ports: [port]}) => {
                                port.onmessage = () => port.postMessage([first, navigator.globalPrivacyControl, strict, protectedByCsp]);
                            };
                            """;
                        break;
                    case "/privacy-dedicated-worker":
                    case "/privacy-shared-worker":
                    case "/privacy-service-worker":
                        type = "text/javascript";
                        content = $$"""
                            const readSignal = () => 'globalPrivacyControl' in navigator ? navigator.globalPrivacyControl : 'absent';
                            const firstSignal = readSignal();
                            async function report(url, port) {
                                try {
                                    const response = await fetch(url);
                                    const filtered = (await fetch('/privacy-worker-blocked', {cache:'no-store'})).status;
                                    port.postMessage({script: '{{gpc}}', fetch: await response.text(), filtered,
                                        firstSignal, liveSignal: readSignal()});
                                } catch (error) {
                                    port.postMessage({error: String(error)});
                                }
                            }
                            self.onconnect = event => {
                                const port = event.ports[0];
                                port.onmessage = message => report(message.data, port);
                            };
                            self.onmessage = event => {
                                if (event.ports.length) event.waitUntil(report(event.data, event.ports[0]));
                                else report(event.data, self);
                            };
                            """;
                        break;
                    case "/privacy-download-on":
                    case "/privacy-download-off":
                    case "/privacy-download-retry":
                        attachment = $"Content-Disposition: attachment; filename={route[1..]}.txt\r\n";
                        content = "gpc=" + gpc;
                        break;
                    default:
                        type = "text/html";
                        content = "<!doctype html><meta charset=utf-8><title>Privacy fixture</title><script>" +
                            $"window.privacyRequest = {info}; window.privacyOnLoad = navigator.globalPrivacyControl === true;" +
                            "</script><body>Privacy fixture</body>";
                        break;
                }
                var bytes = Encoding.UTF8.GetBytes(content);
                if (route == "/privacy-worker-isolation")
                {
                    using var output = new MemoryStream();
                    using (var gzip = new System.IO.Compression.GZipStream(output, System.IO.Compression.CompressionLevel.Fastest))
                        gzip.Write(bytes);
                    bytes = output.ToArray();
                    attachment += "Content-Encoding: gzip\r\n";
                }
                var advertisedLength = route == "/privacy-download-retry" && !retryReady() ? bytes.Length + 65536 : bytes.Length;
                var headers = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: {type}\r\n" +
                    $"{attachment}Content-Length: {advertisedLength}\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n");
                await stream.WriteAsync(headers, token).ConfigureAwait(false);
                await stream.WriteAsync(bytes, token).ConfigureAwait(false);
            }
            catch (Exception error) when (error is IOException or SocketException) { }
        }
    }
}
