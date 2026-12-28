using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Windows.Interop;
using Microsoft.Web.WebView2.Core;

namespace Search.Windows;

internal static partial class SmokeTest
{
    /// <summary>Characterizes native extension downloads with regular/private tab orderings.</summary>
    internal static async Task ExerciseExtensionDownloadPrivacy(App app, CancellationToken token)
    {
        Check(app.IsTest, "Extension download privacy needs a disposable smoke environment.");
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        lifetime.CancelAfter(TimeSpan.FromSeconds(35));
        token = lifetime.Token;
        var root = Directory.CreateDirectory(Path.Combine(app.DataPath, "extension-download-privacy-" + Guid.NewGuid().ToString("N")));
        var folder = Directory.CreateDirectory(Path.Combine(root.FullName, "extension")).FullName;
        var destination = Directory.CreateDirectory(Path.Combine(root.FullName, "regular-downloads")).FullName;
        var manifest = """
            {"manifest_version":3,"name":"Download privacy witness","version":"1",
             "permissions":["downloads"]}
            """;
        File.WriteAllText(Path.Combine(folder, "manifest.json"), manifest);
        File.WriteAllText(Path.Combine(folder, "witness.html"), "<!doctype html><title>Download privacy witness</title>");

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var origin = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}";
        var privateCookieSeen = new ConcurrentDictionary<string, bool>(StringComparer.Ordinal);
        var server = Serve();
        var profileName = "Profile-" + Guid.NewGuid().ToString("N");
        var firstTab = new Tab { Url = origin + "/regular-first" };
        var space = new Workspace { Profile = profileName, Tabs = [firstTab], ActiveId = firstTab.Id };
        var window = app.OpenWindow(new WindowSession { Spaces = [space], SpaceId = space.Id }, show: false);
        window.WindowStartupLocation = System.Windows.WindowStartupLocation.Manual;
        window.Left = window.Top = -30000;
        window.ShowActivated = false;
        window.ShowInTaskbar = false;
        window.Show();

        CoreWebView2Controller? controller = null;
        CoreWebView2BrowserExtension? extension = null;
        CoreWebView2Profile? profile = null;
        var tabs = new List<TabPage>();
        var results = new Dictionary<string, object?>();
        string? oldDestination = null;
        try
        {
            profile = await window.BrowserProfile().WaitAsync(token) ?? throw new InvalidOperationException("Missing isolated regular profile.");
            Check(profile.ProfileName == profileName && !profile.IsInPrivateModeEnabled,
                "The fixture uses its own disposable regular profile.");
            oldDestination = profile.DefaultDownloadFolderPath;
            profile.DefaultDownloadFolderPath = destination;
            Check(Path.GetFullPath(profile.DefaultDownloadFolderPath) == Path.GetFullPath(destination),
                "The regular profile writes only to the fixture download folder.");

            extension = await profile.AddBrowserExtensionAsync(folder).WaitAsync(token);
            using var host = new HwndSource(new HwndSourceParameters("Extension download privacy fixture"));
            var options = app.Runtime.CreateCoreWebView2ControllerOptions();
            options.ProfileName = profile.ProfileName;
            controller = await app.Runtime.CreateCoreWebView2ControllerAsync(host.Handle, options).WaitAsync(token);
            controller.IsVisible = false;
            var core = controller.CoreWebView2;
            var loaded = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            void Loaded(object? sender, CoreWebView2NavigationCompletedEventArgs args) => loaded.TrySetResult(args.IsSuccess);
            core.NavigationCompleted += Loaded;
            try
            {
                core.Navigate($"chrome-extension://{extension.Id}/witness.html");
                Check(await loaded.Task.WaitAsync(token), "The native regular profile controller loads the benign extension.");
            }
            finally { core.NavigationCompleted -= Loaded; }
            var availability = await core.ExecuteScriptAsync("typeof chrome.downloads?.download").WaitAsync(token);

            async Task<JsonElement> Download(string label)
            {
                if (availability != "\"function\"")
                {
                    using var unavailable = JsonDocument.Parse(JsonSerializer.Serialize(new
                    {
                        error = "chrome.downloads.download typeof " + JsonSerializer.Deserialize<string>(availability)
                    }));
                    return unavailable.RootElement.Clone();
                }
                var name = "privacy-" + label + ".txt";
                var request = JsonSerializer.Serialize(new { url = origin + "/" + label, filename = name, saveAs = false });
                var script = $$"""
                    window.result = null;
                    (async () => {
                      const result = await new Promise(resolve => chrome.downloads.download({{request}}, id => {
                        if (chrome.runtime.lastError) resolve({error:chrome.runtime.lastError.message});
                        else resolve({id});
                      }));
                      if (result.error) return result;
                      for (let attempt = 0; attempt < 160; attempt++) {
                        const [item] = await new Promise(resolve => chrome.downloads.search({id:result.id}, resolve));
                        if (item?.state === 'complete' || item?.state === 'interrupted') return {id:result.id, item};
                        await new Promise(resolve => setTimeout(resolve, 25));
                      }
                      return {id:result.id, error:'Timed out waiting for downloads.search'};
                    })().then(value => window.result = value, error => window.result = {error:String(error)});
                    """;
                await core.ExecuteScriptAsync(script).WaitAsync(token);
                for (var attempt = 0; attempt < 200; attempt++)
                {
                    var raw = await core.ExecuteScriptAsync("window.result").WaitAsync(token);
                    if (raw != "null")
                    {
                        using var json = JsonDocument.Parse(raw);
                        return json.RootElement.Clone();
                    }
                    await Task.Delay(25, token);
                }
                throw new TimeoutException("The native extension download callback did not settle.");
            }

            var regularFirst = window.GetPage(firstTab);
            tabs.Add(regularFirst);
            await WaitFor(regularFirst, "/regular-first", token);
            var privateFront = window.GetPage(window.OpenTab(origin + "/private-front", isPrivate: true));
            tabs.Add(privateFront);
            await WaitFor(privateFront, "/private-front", token);
            Check(window.Active?.Private == true, "The private tab is in front while a regular tab remains open.");
            Check(await privateFront.Execute("""
                document.cookie = 'privateDownloadWitness=yes; Path=/';
                document.cookie.includes('privateDownloadWitness=yes')
                """) == "true", "The private tab has a real cookie for the fixture origin.");
            var privateFrontResult = await Download("private-front");
            var privateFrontObservation = Verify(privateFrontResult, "private-front");
            results["privateFront"] = privateFrontObservation.Report;

            var regularFront = window.GetPage(window.OpenTab(origin + "/regular-front"));
            tabs.Add(regularFront);
            await WaitFor(regularFront, "/regular-front", token);
            Check(window.Active?.Private != true, "A regular tab is in front for the second download.");
            var regularFrontResult = await Download("regular-front");
            var regularFrontObservation = Verify(regularFrontResult, "regular-front");
            results["regularFront"] = regularFrontObservation.Report;

            foreach (var page in tabs.Where(page => !page.Tab.Private).ToArray())
            {
                window.PageAskedToClose(page);
                tabs.Remove(page);
            }
            Check(tabs.Count == 1 && tabs[0].Tab.Private && window.CurrentTabs.All(tab => tab.Private),
                "The private-only case has no regular browser tabs.");
            var onlyPrivateResult = await Download("only-private");
            var onlyPrivateObservation = Verify(onlyPrivateResult, "only-private");
            results["onlyPrivate"] = onlyPrivateObservation.Report;

            var report = JsonSerializer.Serialize(new
            {
                nativeDownloadAvailability = availability,
                regularProfile = profile.ProfileName,
                regularMode = profile.IsInPrivateModeEnabled,
                privateProfile = privateFront.Core?.Profile.ProfileName,
                privateMode = privateFront.Core?.Profile.IsInPrivateModeEnabled,
                destination,
                cases = results
            }, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(Path.Combine(root.FullName, "report.json"), report);
            Check(availability == "\"function\"",
                "Native chrome.downloads.download availability was recorded exactly. " + report);
            Check(privateFront.Core?.Profile.IsInPrivateModeEnabled == true &&
                privateFrontObservation.Verified && regularFrontObservation.Verified,
                "With a regular tab available, native downloads save the complete loopback body into the regular profile. " + report);
            Check(onlyPrivateObservation.Verified || onlyPrivateObservation.Error != null,
                "The private-only case either completes in the regular profile or reports its exact native error. " + report);
            Check(new[] { "private-front", "regular-front" }.All(label =>
                privateCookieSeen.TryGetValue(label, out var seen) && !seen) &&
                (!onlyPrivateObservation.Verified || privateCookieSeen.TryGetValue("only-private", out var onlySeen) && !onlySeen),
                "Native extension downloads do not send the private tab's cookie, even when it is in front.");
        }
        finally
        {
            lifetime.Cancel();
            try { await server; }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
            controller?.Close();
            if (extension != null) await extension.RemoveAsync();
            if (profile != null && oldDestination != null) profile.DefaultDownloadFolderPath = oldDestination;
            window.CloseRequested();
        }

        (object Report, bool Verified, string? Error) Verify(JsonElement result, string label)
        {
            var expectedName = "privacy-" + label + ".txt";
            var path = Path.Combine(destination, expectedName);
            var downloaded = File.Exists(path);
            var content = downloaded ? File.ReadAllText(path) : null;
            var expectedContent = "Local extension download fixture: " + label;
            var error = result.TryGetProperty("error", out var surfacedError) ? surfacedError.GetString() : null;
            var item = result.TryGetProperty("item", out var surfacedItem) ? surfacedItem : default;
            var nativeState = item.ValueKind == JsonValueKind.Object && item.TryGetProperty("state", out var state)
                ? state.GetString() : null;
            var nativeFilename = item.ValueKind == JsonValueKind.Object && item.TryGetProperty("filename", out var filename)
                ? filename.GetString() : null;
            var verified = downloaded && content == expectedContent && nativeState == "complete" &&
                Path.GetFullPath(path).StartsWith(Path.GetFullPath(destination) + Path.DirectorySeparatorChar,
                    StringComparison.OrdinalIgnoreCase) &&
                (nativeFilename == null || Path.GetFullPath(nativeFilename) == Path.GetFullPath(path));
            return (new { surfaced = result.GetRawText(), error, nativeState, nativeFilename, downloaded, content, path, verified },
                verified, error);
        }

        async Task Serve()
        {
            try
            {
                while (!token.IsCancellationRequested)
                {
                    using var client = await listener.AcceptTcpClientAsync(token);
                    using var stream = client.GetStream();
                    using var request = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                    var firstLine = await request.ReadLineAsync(token);
                    if (firstLine == null) continue;
                    var route = firstLine.Split(' ', StringSplitOptions.RemoveEmptyEntries).ElementAtOrDefault(1) ?? "/unknown";
                    var label = route.TrimStart('/');
                    var sentPrivateCookie = false;
                    while (await request.ReadLineAsync(token) is { Length: > 0 } line)
                        sentPrivateCookie |= line.StartsWith("Cookie:", StringComparison.OrdinalIgnoreCase) &&
                            line.Contains("privateDownloadWitness=yes", StringComparison.Ordinal);
                    privateCookieSeen.AddOrUpdate(label, sentPrivateCookie, (_, previous) => previous || sentPrivateCookie);
                    var body = Encoding.UTF8.GetBytes("Local extension download fixture: " + label);
                    var header = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
                    await stream.WriteAsync(header, token);
                    await stream.WriteAsync(body, token);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (ObjectDisposedException) when (token.IsCancellationRequested) { }
        }
    }
}
