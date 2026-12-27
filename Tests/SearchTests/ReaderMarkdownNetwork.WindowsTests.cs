using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Search.Windows;

internal static partial class SmokeTest
{
    internal static async Task ExerciseReaderMarkdownNetwork(App app, CancellationToken token)
    {
        Check(app.IsTest, "Reader and Markdown network fixtures need a disposable Search profile.");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(45));
        var fixture = limit.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var origin = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}";
        var requests = new ConcurrentQueue<(string Path, bool SignedIn)>();
        var lateArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseLate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lateSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var prose = string.Concat(Enumerable.Repeat("<p>" + string.Concat(Enumerable.Repeat("The original article contains verifiable prose. ", 12)) + "</p>", 6));
        var server = Serve();
        var prefs = app.Prefs;
        var before = (prefs.PreviewMarkdown, prefs.ReadsTwins, prefs.Look);
        var folder = Directory.CreateTempSubdirectory("search-reader-network-");
        var local = Path.Combine(folder.FullName, "Local résumé.html");
        var window = app.OpenWindow(new WindowSession { Width = 1080, Height = 720 }, show: false);
        window.ShowActivated = false;
        window.ShowInTaskbar = false;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = window.Top = -30000;
        window.Show();
        try
        {
            prefs.PreviewMarkdown = prefs.ReadsTwins = true;
            prefs.Look = Look.Light;
            var tab = window.OpenTab(origin + "/reader-network");
            var page = window.GetPage(tab);
            await WaitFor(page, "/reader-network", fixture);
            await Task.WhenAll(page.ToggleReader(), page.ToggleReader()).WaitAsync(fixture);
            await Expect("document.querySelector('#office-reader h1')?.textContent === 'Signed-in reader' && " +
                "document.querySelector('#office-reader a')?.pathname === '/exports/details'",
                "Reader follows a same-origin HTTP redirect and resolves links relative to the final authenticated copy.");
            Check(requests.Count(item => item.Path == "/twin-start" && item.SignedIn) == 1 &&
                requests.Count(item => item.Path == "/exports/twin.txt" && item.SignedIn) == 1,
                "Two Reader toggles share one authenticated request and redirect.");

            page.Navigate(new Uri(origin + "/markdown-start#caf%C3%A9"));
            const string note = "/exports/notes.MD?rev=2";
            await WaitFor(page, note + "#caf%C3%A9", fixture);
            await Expect("""
                document.title === 'Café' && document.querySelector('main > h1')?.id === 'café' &&
                document.querySelector('main a')?.pathname === '/exports/details' &&
                document.body.textContent.includes('<script>bad()</script>') &&
                getComputedStyle(document.querySelector('main')).maxInlineSize === '708px' &&
                getComputedStyle(document.body).fontSize === '16px'
                """, "The real Markdown response renders in place, including its stylesheet under a restrictive page policy.");
            Check(requests.Count(item => item.Path == note) == 1 && requests.Contains((note, true)) &&
                window.CurrentMarkdown == null && tab.Url == origin + note + "#caf%C3%A9" && !page.Reading,
                "The remote preview reuses the loaded response in the existing tab and stays read-only.");

            page.Navigate(new Uri(origin + "/late.md"));
            await lateArrived.Task.WaitAsync(fixture);
            page.Navigate(new Uri(origin + "/fresh.md"));
            await WaitFor(page, "/fresh.md", fixture);
            releaseLate.TrySetResult();
            await lateSent.Task.WaitAsync(fixture);
            await Expect("document.title === 'Fresh' && document.querySelector('main > h1')?.textContent === 'Fresh'",
                "A superseded remote response cannot replace the active document.");
            await page.ReloadWithDeveloperMode();
            await Expect("document.title === 'Fresh reload' && document.querySelector('main > h1')?.textContent === 'Fresh reload'",
                "Reload of the exact URL displays the body from the new navigation.");
            Check(requests.Count(item => item.Path == "/fresh.md") == 2,
                "Each fresh preview comes from its own single HTTP response.");

            File.WriteAllText(local, $"<meta charset='utf-8'><title>Local page</title>" +
                $"<link rel='alternate' type='text/markdown' href='{origin}/local-twin.md'>" +
                $"<h1>Local article</h1><article>{prose}</article><aside>Source sidebar</aside>");
            var file = new Uri(local);
            page.Navigate(file);
            await WaitFor(page, file.AbsoluteUri, fixture);
            await page.ToggleReader().WaitAsync(fixture);
            await Expect("document.querySelector('#office-reader h1')?.textContent === 'Local article' && !document.querySelector('aside')",
                "Reading mode extracts a user-opened local HTML article.");
            Check(requests.All(item => item.Path != "/local-twin.md"),
                "Reading a local file does not request its network alternate.");
            await page.ToggleReader().WaitAsync(fixture);
            await Expect("!document.querySelector('#office-reader') && document.querySelector('aside')?.textContent === 'Source sidebar'",
                "Exit reloads the local HTML document.");

            async Task Expect(string expression, string failure)
            {
                var until = DateTime.UtcNow.AddSeconds(8);
                while (await page.Execute($"Boolean({expression})") != "true")
                {
                    Check(DateTime.UtcNow < until, failure + " Current URL: " + page.Source);
                    await Task.Delay(25, fixture);
                }
            }
        }
        finally
        {
            window.CloseRequested();
            (prefs.PreviewMarkdown, prefs.ReadsTwins, prefs.Look) = before;
            File.Delete(local);
            folder.Delete();
            await limit.CancelAsync();
            await server;
        }

        async Task Serve()
        {
            var clients = new List<Task>();
            try
            {
                while (!fixture.IsCancellationRequested)
                    clients.Add(Respond(await listener.AcceptTcpClientAsync(fixture).ConfigureAwait(false)));
            }
            catch (OperationCanceledException) when (fixture.IsCancellationRequested) { }
            finally { await Task.WhenAll(clients).ConfigureAwait(false); }
        }

        async Task Respond(TcpClient client)
        {
            var path = "";
            using (client)
            try
            {
                using var stream = client.GetStream();
                using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                var request = await reader.ReadLineAsync(fixture).ConfigureAwait(false);
                if (request?.StartsWith("GET ", StringComparison.Ordinal) != true) return;
                path = request.Split(' ', 3)[1];
                var signedIn = false;
                while (await reader.ReadLineAsync(fixture).ConfigureAwait(false) is { Length: > 0 } line)
                    signedIn |= line.StartsWith("Cookie:", StringComparison.OrdinalIgnoreCase) && line.Contains("reader-fixture=yes", StringComparison.Ordinal);
                requests.Enqueue((path, signedIn));
                if (path == "/late.md")
                {
                    lateArrived.TrySetResult();
                    await releaseLate.Task.WaitAsync(fixture).ConfigureAwait(false);
                }
                var (status, type, body, extra) = path switch
                {
                    "/reader-network" => ("200 OK", "text/html", "<link rel='alternate' type='text/markdown' href='/twin-start'>" +
                        "<h1>Original</h1><article>" + prose + "</article>", "Set-Cookie: reader-fixture=yes; HttpOnly; Path=/\r\n"),
                    "/twin-start" when signedIn => ("302 Found", "text/plain", "", "Location: /exports/twin.txt\r\n"),
                    "/exports/twin.txt" when signedIn => ("200 OK", "text/plain", "# Signed-in reader\n\n[Details](details)", ""),
                    "/markdown-start" => ("302 Found", "text/plain", "", "Location: /exports/notes.MD?rev=2\r\n"),
                    "/exports/notes.MD?rev=2" when signedIn => ("200 OK", "text/plain", "# Café\n\n[Details](details)\n\n<script>bad()</script>",
                        "Content-Security-Policy: style-src 'none'; script-src 'none'\r\n"),
                    "/late.md" => ("200 OK", "text/markdown", "# Old response", ""),
                    "/fresh.md" => ("200 OK", "text/x-markdown", requests.Count(item => item.Path == path) == 1 ? "# Fresh" : "# Fresh reload", ""),
                    _ => ("404 Not Found", "text/plain", "", "")
                };
                var bytes = Encoding.UTF8.GetBytes(body);
                await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nContent-Type: {type}; charset=utf-8\r\n" +
                    $"Content-Length: {bytes.Length}\r\nCache-Control: no-store\r\nConnection: close\r\n{extra}\r\n"), fixture).ConfigureAwait(false);
                await stream.WriteAsync(bytes, fixture).ConfigureAwait(false);
            }
            catch (IOException) { }
            catch (OperationCanceledException) when (fixture.IsCancellationRequested) { }
            finally { if (path == "/late.md") lateSent.TrySetResult(); }
        }
    }
}
