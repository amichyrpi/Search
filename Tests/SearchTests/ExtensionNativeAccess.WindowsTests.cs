using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Kind = Microsoft.Web.WebView2.Core.CoreWebView2PermissionKind;
using State = Microsoft.Web.WebView2.Core.CoreWebView2PermissionState;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseExtensionNativeAccess(App app, BrowserWindow window, CoreWebView2Profile profile,
        CancellationToken token)
    {
        Check(app.IsTest && !profile.IsInPrivateModeEnabled, "An isolated regular extension profile is required.");
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        lifetime.CancelAfter(TimeSpan.FromSeconds(35));
        token = lifetime.Token;
        using var first = new TcpListener(IPAddress.Loopback, 0);
        using var second = new TcpListener(IPAddress.Loopback, 0);
        first.Start();
        second.Start();
        static string Origin(TcpListener endpoint) => $"http://127.0.0.1:{((IPEndPoint)endpoint.LocalEndpoint).Port}";
        var origin = Origin(first);
        var alternate = Origin(second);
        var route = "/extension-target-" + Guid.NewGuid().ToString("N");
        var root = Directory.CreateDirectory(Path.Combine(app.DataPath, "native-access-" + Guid.NewGuid().ToString("N")));
        var local = new Uri(Path.Combine(root.FullName, "synthetic-input.html"));
        File.WriteAllText(local.LocalPath, "<!doctype html><title>Synthetic input</title>");
        var folder = root.CreateSubdirectory("package").FullName;
        File.WriteAllText(Path.Combine(folder, "manifest.json"), JsonSerializer.Serialize(new
        {
            manifest_version = 3, name = "Native access fixture", version = "1",
            action = new { default_popup = "popup.html" },
            content_security_policy = new { extension_pages = "script-src 'self' 'wasm-unsafe-eval'; object-src 'self'" },
            commands = new { fixture = new { description = "Synthetic command", suggested_key = new { @default = "Ctrl+Shift+Y" } } },
            permissions = new[] { "scripting", "tabs", "offscreen", "idle", "tabGroups", "identity",
                "declarativeNetRequestWithHostAccess", "webRequest", "webRequestAuthProvider" },
            optional_permissions = new[] { "clipboardRead", "clipboardWrite", "history" },
            optional_host_permissions = new[] { "<all_urls>" },
            background = new { service_worker = "worker.js" },
            web_accessible_resources = new[] { new { resources = new[] { "public.js", "exposed.txt" },
                matches = new[] { "http://127.0.0.1/*" } } },
            declarative_net_request = new { rule_resources = new[] { new { id = "test", enabled = true, path = "rules.json" } } },
            host_permissions = new[] { "http://127.0.0.1/*" },
            content_scripts = new[] { new
            {
                matches = new[] { "http://127.0.0.1" + route, local.AbsoluteUri },
                js = new[] { "mark.js" }, run_at = "document_end"
            } }
        }));
        File.WriteAllText(Path.Combine(folder, "popup.html"), """
            <!doctype html><title>Native access</title><script src="module-check.js"></script>
            """);
        // Run under the installed page's own CSP, without a debugger evaluation.
        File.WriteAllText(Path.Combine(folder, "module-check.js"), """
            const bytes = new Uint8Array([0,97,115,109,1,0,0,0]);
            const instance = new WebAssembly.Instance(new WebAssembly.Module(bytes));
            document.documentElement.dataset.moduleReady = String(instance instanceof WebAssembly.Instance);
            """);
        File.WriteAllText(Path.Combine(folder, "dynamic-a.js"), "document.documentElement.dataset.dynamicA = 'yes';");
        File.WriteAllText(Path.Combine(folder, "dynamic-b.js"), "document.documentElement.dataset.dynamicB = 'yes';");
        WriteExtensionNetworkCases(folder, origin);
        var catalog = window.CurrentExtensions;
        var review = "";
        var status = "";
        Check(await window.InstallUnpacked(folder, () => true, notice => { review = notice; return true; },
            message => status = message).WaitAsync(token), "Could not install synthetic package. " + status);
        var id = UnpackedExtension.PathId(folder);
        var installed = (await profile.GetBrowserExtensionsAsync().WaitAsync(token)).Single(item => item.Id == id);
        var site = "chrome-extension://" + id + "/";
        var server = Task.WhenAll(ServeAccess(first, alternate, token), ServeAccess(second, origin, token));
        var active = window.Active;
        var tabs = new List<TabPage>();
        try
        {
            var manifest = ExtensionSiteAccessView.Manifest(catalog, id)!;
            var details = ExtensionSiteAccessView.Details(manifest, true, local);
            Check(manifest.LocalFileNotice is { } notice && notice.Contains("local files") && review.Contains(notice) &&
                details.Children.OfType<TextBlock>().Any(label => label.Text == notice),
                "The installation review and access details both disclose local-file content scripts.");
            var removalNotice = manifest.CompatibilityNotices().Single(line => line.Contains("sites listed separately"));
            Check(review.Contains(removalNotice) && details.Children.OfType<TextBlock>().Any(label => label.Text == removalNotice),
                "Both surfaces explain potential loss of named host access.");
            var filePage = window.GetPage(window.OpenTab(local.AbsoluteUri));
            tabs.Add(filePage);
            await WaitFor(filePage, "/synthetic-input.html", token);
            var target = window.GetPage(window.OpenTab(origin + route));
            tabs.Add(target);
            await WaitFor(target, route, token);
            var mark = "document.documentElement.dataset.fixture || ''";
            var webMark = await target.Execute(mark);
            var fileMark = await filePage.Execute(mark);
            await window.ShowExtension(id, side: false).WaitAsync(token);
            var core = await Poll(() => window.OpenExtensionPopup?.Control.CoreWebView2, token, "Missing access popup.");
            await Poll(() => core.Source == site + "popup.html" ? core : null, token, "Unexpected test extension.");
            Check(!core.Settings.AreHostObjectsAllowed && !core.Settings.IsWebMessageEnabled &&
                core.Profile.ProfileName == profile.ProfileName, "The fixture uses isolated native extension APIs.");
            core.PermissionRequested += (_, request) =>
            {
                request.SavesInProfile = false;
                request.State = State.Deny;
            };

            async Task<JsonElement> Run(string body)
            {
                await core.ExecuteScriptAsync("window.testResult = null; (async () => {" + body +
                    "})().then(value => window.testResult = value, error => window.testResult = {error:String(error)})").WaitAsync(token);
                for (var attempt = 0; attempt < 200; attempt++)
                {
                    var value = await core.ExecuteScriptAsync("window.testResult").WaitAsync(token);
                    if (value != "null")
                    {
                        using var json = JsonDocument.Parse(value);
                        return json.RootElement.Clone();
                    }
                    await Task.Delay(25, token);
                }
                throw new TimeoutException("The native extension operation did not complete.");
            }

            const string dynamicId = "'probe-removed-content-script'";
            Check((await Run("await chrome.scripting.registerContentScripts([{id:" + dynamicId +
                ",matches:['http://127.0.0.1/*'],js:['dynamic-a.js']}]); return true;")).ValueKind == JsonValueKind.True,
                "Chromium registers the new content script.");
            var dynamicPage = window.GetPage(window.OpenTab(origin + "/dynamic-before", foreground: false));
            tabs.Add(dynamicPage);
            await dynamicPage.StartAsync().WaitAsync(token);
            await WaitFor(dynamicPage, "/dynamic-before", token);
            await WaitForDocumentCheck(dynamicPage, "document.documentElement.dataset.dynamicA === 'yes'",
                "A newly opened page gets a registered content script.", token);
            Check((await Run("await chrome.scripting.updateContentScripts([{id:" + dynamicId +
                ",js:['dynamic-b.js']}]); return true;")).ValueKind == JsonValueKind.True, "Chromium updates the registration.");
            dynamicPage.Core!.Navigate(origin + "/dynamic-updated");
            await WaitFor(dynamicPage, "/dynamic-updated", token);
            await WaitForDocumentCheck(dynamicPage, "!document.documentElement.dataset.dynamicA && document.documentElement.dataset.dynamicB === 'yes'",
                "A new document gets only the replacement content script.", token);
            Check((await Run("await chrome.scripting.unregisterContentScripts({ids:[" + dynamicId +
                "]}); return true;")).ValueKind == JsonValueKind.True, "Chromium unregisters the content script.");
            dynamicPage.Core!.Navigate(origin + "/dynamic-removed");
            await WaitFor(dynamicPage, "/dynamic-removed", token);
            Check(await dynamicPage.Execute("!document.documentElement.dataset.dynamicA && !document.documentElement.dataset.dynamicB") == "true",
                "A document opened after unregister receives neither script.");

            var pageInfo = JsonSerializer.Serialize(new { target = origin + route, file = local.AbsoluteUri });
            var script = await Run($$"""
                const pages = {{pageInfo}}, tabs = await chrome.tabs.query({});
                const find = url => tabs.find(tab => tab.url === url);
                const run = async tab => {
                    if (!tab) return 'hidden';
                    try {
                        const result = await chrome.scripting.executeScript({
                            target:{tabId:tab.id}, func:(value, amount) => value + amount, args:['clip',2]
                        });
                        return result.length === 1 && result[0].frameId === 0 ? result[0].result : 'no result';
                    } catch(error) { return 'refused'; }
                };
                const result = { first:await run(find(pages.target)), again:await run(find(pages.target)),
                    file:await run(find(pages.file)) };
                try { result.fileEnabled = await new Promise(resolve => chrome.extension.isAllowedFileSchemeAccess(resolve)); }
                catch(error) { result.fileEnabled = 'unavailable'; }
                return result;
                """);

            const string query = """
                const state = async name => (await navigator.permissions.query({name})).state;
                return {camera:await state('camera'), microphone:await state('microphone')};
                """;
            var initial = await Run(query);
            var denied = initial;
            var reset = initial;
            var cameraOrigin = site.TrimEnd('/');
            var extensionDecision = true;
            // Some WebView2 builds accept only website origins in this
            // profile API. In that case check the website refusal stays
            // scoped to that website. Never simulate a permission result.
            try { await profile.SetPermissionStateAsync(Kind.Camera, cameraOrigin, State.Deny).WaitAsync(token); }
            catch (ArgumentException)
            {
                cameraOrigin = origin;
                extensionDecision = false;
                await profile.SetPermissionStateAsync(Kind.Camera, cameraOrigin, State.Deny).WaitAsync(token);
            }
            try
            {
                var saved = await profile.GetNonDefaultPermissionSettingsAsync().WaitAsync(token);
                Check(saved.Any(item => item.PermissionKind == Kind.Camera && item.PermissionState == State.Deny &&
                    item.PermissionOrigin.TrimEnd('/') == cameraOrigin), "The disposable origin has a real native camera refusal.");
                denied = await Run(query);
            }
            finally
            {
                await profile.SetPermissionStateAsync(Kind.Camera, cameraOrigin, State.Default);
                reset = await Run(query);
            }
            var http = await Run($$$"""
                const base = '{{{origin}}}';
                const get = path => fetch(base + path, {credentials:'omit',
                    headers:{Authorization:'Fixture inert', 'X-Fixture':'local'}});
                const same = await get('/same'), cross = await get('/cross');
                const result = {same:await same.json(), cross:await cross.json(),
                    cookiesHidden:!same.headers.has('Set-Cookie') && !cross.headers.has('Set-Cookie')};
                const accepted = method => {
                    try { new Request(base, {method}); return true; } catch { return false; }
                };
                result.methods = ['GET','POST','PUT','DELETE','PATCH','OPTIONS','HEAD','PROPFIND'].every(accepted) &&
                    ['CONNECT','TRACE','TRACK','connect','GE T',''].every(method => !accepted(method));
                try { new Request(base, {headers:{'bad name':'value'}}); result.invalidHeader = true; }
                catch { result.invalidHeader = false; }
                return result;
                """);
            // Wait for the loopback requests before testing removal. Some
            // WebView2 releases also drop the explicitly listed host here.
            string? pageCases = null;
            for (var attempt = 0; attempt < 120; attempt++)
            {
                pageCases = await target.Execute("JSON.parse(document.documentElement.dataset.networkCases || 'null')");
                if (pageCases is not (null or "null")) break;
                await Task.Delay(25, token);
            }
            var native = await Run(ExtensionApiCases(origin, route));
            Check(await core.ExecuteScriptAsync("document.documentElement.dataset.moduleReady === 'true'").WaitAsync(token) == "true" &&
                !review.Contains("WebAssembly") && !manifest.CompatibilityNotices().Any(line => line.Contains("WebAssembly")),
                "The installed MV3 page can use WebAssembly when its own CSP permits it, as the Windows review indicates.");
            var runs = await target.Execute("document.documentElement.dataset.runs");
            var report = JsonSerializer.Serialize(new { webMark, fileMark, script, extensionDecision, initial, denied, reset, http, native, runs, pageCases });
            File.WriteAllText(Path.Combine(app.DataPath, "extension-access.json"), report);
            Check(webMark == "\"applied\"" && fileMark is "\"\"" or "\"applied\"",
                "The synthetic content script is installed on its named website. " + report);
            Check(script.TryGetProperty("first", out var firstResult) && firstResult.GetString() == "clip2" &&
                script.GetProperty("again").GetString() == "clip2",
                "Native scripting forwards arguments and returns a top-frame result on both invocations. " + report);
            Check(script.GetProperty("file").GetString() is "refused" or "hidden",
                "Programmatic injection requires its own access to the file. " + report);
            if (fileMark == "\"applied\"")
                Check(script.GetProperty("fileEnabled").ValueKind == JsonValueKind.True && manifest.DeclaresFileUrls &&
                    manifest.RequestsFor(local) == ExtensionSiteRequests.None,
                    "Native file access must be disclosed separately from website matches. " + report);
            Check(initial.TryGetProperty("camera", out var before) &&
                denied.GetProperty("camera").GetString() == (extensionDecision ? "denied" : before.GetString()) &&
                denied.GetProperty("microphone").GetString() == initial.GetProperty("microphone").GetString() &&
                reset.GetProperty("camera").GetString() == before.GetString(),
                "An origin-specific camera decision leaves unrelated permission queries unchanged. " + report);
            Check(http.TryGetProperty("same", out var same) && same.GetProperty("auth").GetBoolean() &&
                same.GetProperty("marker").GetBoolean() && !http.GetProperty("cross").GetProperty("auth").GetBoolean() &&
                http.GetProperty("cookiesHidden").GetBoolean() && http.GetProperty("methods").GetBoolean() &&
                !http.GetProperty("invalidHeader").GetBoolean(),
                "Native fetch validates methods and headers and drops authorization on cross-origin redirects. " + report);
            foreach (var feature in new[] { "auth", "capture", "commands", "devtoolsHidden", "group", "identity",
                "idle", "offscreen", "optional", "socket", "tab" })
                Check(native.TryGetProperty(feature, out var value) && value.ValueKind == JsonValueKind.True,
                    $"Unexpected native extension behavior for {feature}. " + report);
            Check(native.GetProperty("groupQuery").GetProperty("consistent").GetBoolean(),
                "Both query forms restrict tab groups to the named window. " + report);
            var removal = native.GetProperty("removal");
            Check(removal.GetProperty("before").EnumerateArray().Any(item => item.GetString() == "http://127.0.0.1/*") &&
                removal.GetProperty("after").EnumerateArray().All(item => item.GetString() is not ("<all_urls>" or "*://*/*")) &&
                removal.GetProperty("removed").ValueKind == JsonValueKind.True,
                "Removing broad optional access leaves neither all-sites spelling. " + report);
            Check(runs == "\"1\"", "Opening the popup and waking its worker leaves the existing document alone. " + report);
            using var cases = JsonDocument.Parse(pageCases ?? "null");
            var network = cases.RootElement;
            Check(network.ValueKind == JsonValueKind.Object && network.GetProperty("public").GetBoolean() &&
                !network.GetProperty("private").GetBoolean() && network.GetProperty("header").GetString() == "active" &&
                network.GetProperty("group").GetString() == "redirected" && network.GetProperty("exposed").GetString() == "exposed",
                "The page sees only public scripts, and native header and redirect rules apply. " + report);
            window.RunShortcut(Key.Escape, ModifierKeys.None);
            window.Select(target.Tab, focus: false);
            await Idle(window, token);
            var originalTabs = window.TwinSpace.Tabs.ToArray();
            foreach (var address in new[] { "chrome://extensions", "search://settings/extensions" })
            {
                var destination = JsonSerializer.Serialize(address);
                await target.Execute($$"""
                    window.settingsProbe = true;
                    try { window.open({{destination}}); } catch {}
                    try { location.assign({{destination}}); } catch {}
                    """);
                await Task.Delay(350, token);
                Check(window.Active == target.Tab && window.TwinSpace.Tabs.SequenceEqual(originalTabs) &&
                    target.Core?.Source == origin + route && await target.Execute("window.settingsProbe === true") == "true",
                    $"A website cannot navigate itself or open a settings tab using {address}.");
            }
        }
        finally
        {
            lifetime.Cancel();
            await server;
            await installed.RemoveAsync();
            catalog.ForgetExtension(id);
            catalog.ExtensionFolders.Remove(id);
            app.ExtensionsChanged(catalog);
            foreach (var page in tabs.AsEnumerable().Reverse()) window.PageAskedToClose(page);
            if (active != null) window.Select(active, focus: false);
        }
    }

    private static async Task ServeAccess(TcpListener listener, string alternate, CancellationToken token)
    {
        var requests = new List<Task>();
        try
        {
            while (!token.IsCancellationRequested)
                requests.Add(Reply(await listener.AcceptTcpClientAsync(token)));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally { await Task.WhenAll(requests); }

        async Task Reply(TcpClient client)
        {
            using (client)
            using (var stream = client.GetStream())
            using (var input = new StreamReader(stream, Encoding.ASCII))
            {
                try
                {
                    var first = await input.ReadLineAsync(token);
                    if (first?.Split(' ') is not ["GET", var path, _]) return;
                    var auth = false;
                    var marker = false;
                    var rule = false;
                    string? socketKey = null;
                    while (await input.ReadLineAsync(token) is { Length: > 0 } line)
                    {
                        auth |= line.Equals("Authorization: Fixture inert", StringComparison.OrdinalIgnoreCase);
                        marker |= line.Equals("X-Fixture: local", StringComparison.OrdinalIgnoreCase);
                        rule |= line.Equals("X-Fixture-Rule: active", StringComparison.OrdinalIgnoreCase);
                        if (line.StartsWith("Sec-WebSocket-Key: ", StringComparison.OrdinalIgnoreCase)) socketKey = line[19..].Trim();
                    }
                    if (path == "/socket" && socketKey != null)
                    {
                        await EchoWorkerSocket(stream, socketKey, token);
                        return;
                    }
                    var redirect = path is "/same" or "/cross";
                    var location = redirect ? "Location: " + (path == "/cross" ? alternate : "") + "/echo\r\n" : "";
                    var body = path switch
                    {
                        "/echo" => JsonSerializer.Serialize(new { auth, marker }),
                        "/header" => rule ? "active" : "missing",
                        "/redirected/sample" => "redirected",
                        _ => "<!doctype html><title>Loopback</title>"
                    };
                    var type = path == "/echo" ? "application/json" : "text/html";
                    var cookie = path == "/echo" ? "Set-Cookie: synthetic=1; HttpOnly; Path=/echo\r\n" : "";
                    var status = redirect ? "302 Found" : "200 OK";
                    var header = $"HTTP/1.1 {status}\r\n{location}{cookie}Content-Type: {type}\r\nContent-Length: {body.Length}\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n";
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(header + body), token);
                }
                catch (Exception error) when (error is IOException or SocketException or OperationCanceledException or
                    System.Net.WebSockets.WebSocketException) { }
            }
        }
    }
}
