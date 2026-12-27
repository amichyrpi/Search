using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Windows.Automation;

namespace Search.Windows;

internal static partial class SmokeTest
{
    // DownloadLifecycleTests.swift and Tests/download_retry.py, using real WebView2 operations.
    private static async Task ExerciseDownloadLifecycle(App app, CancellationToken token)
    {
        Check(app.IsTest && Path.GetFullPath(app.Prefs.DownloadFolder).StartsWith(
            Path.TrimEndingDirectorySeparator(app.DataPath) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase),
            "The download fixture requires the disposable test directory.");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(60));
        token = limit.Token;
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        var origin = $"http://127.0.0.1:{((IPEndPoint)server.LocalEndpoint).Port}";
        var complete = false;
        var successfulRequests = 0;
        var fullRequest = false;
        var retryCanFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var holdRestart = false;
        var restartRequested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRestart = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var partialRequests = new System.Collections.Concurrent.ConcurrentQueue<(int Offset, bool Cookie)>();
        var permitContinuation = false;

        async Task ServeFixture()
        {
            // WebView2 may preconnect a spare socket before sending the
            // navigation on another one. Never serialize requests on read.
            var requests = new List<Task>();
            try
            {
                while (!token.IsCancellationRequested)
                {
                    var client = await server.AcceptTcpClientAsync(token).ConfigureAwait(false);
                    requests.RemoveAll(task => task.IsCompletedSuccessfully);
                    requests.Add(ServeRequest(client));
                }
            }
            finally { await Task.WhenAll(requests).ConfigureAwait(false); }
        }

        async Task ServeRequest(TcpClient client)
        {
            using (client)
            {
                try
                {
                    await using var stream = client.GetStream();
                    using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                    if (await reader.ReadLineAsync(token).ConfigureAwait(false) is not { } line) return;
                    var route = line.Split(' ')[1];
                    var offset = 0;
                    var ranged = false;
                    var sameProfile = false;
                    while (await reader.ReadLineAsync(token).ConfigureAwait(false) is { Length: > 0 } header)
                    {
                        if (header.StartsWith("Range:", StringComparison.OrdinalIgnoreCase)) ranged = true;
                        if (header.StartsWith("Range: bytes=", StringComparison.OrdinalIgnoreCase))
                            _ = int.TryParse(header["Range: bytes=".Length..].Split('-', 2)[0], out offset);
                        if (header.StartsWith("Cookie:", StringComparison.OrdinalIgnoreCase) && header.Contains("probe=1")) sameProfile = true;
                    }
                    if (route == "/private-download")
                    {
                        const string body = "Search download fixture";
                        await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\n" +
                            "Content-Type: application/octet-stream\r\nContent-Disposition: attachment; filename=private-download.txt\r\n" +
                            $"Content-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}"), token).ConfigureAwait(false);
                        return;
                    }
                    if (route == "/resume.bin")
                    {
                        await ServeSlowDownload(stream, Math.Clamp(offset, 0, SlowDownload.Length - 1), token).ConfigureAwait(false);
                        return;
                    }
                    if (route == "/interrupted.bin")
                    {
                        partialRequests.Enqueue((offset, sameProfile));
                        var status = offset > 0 ? "206 Partial Content" : "200 OK";
                        var range = offset > 0 ? $"Content-Range: bytes {offset}-{SlowDownload.Length - 1}/{SlowDownload.Length}\r\n" : "";
                        var headers = Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nContent-Type: application/octet-stream\r\n" +
                            "Content-Disposition: attachment; filename=interrupted.bin\r\nAccept-Ranges: bytes\r\nETag: \"stable\"\r\n" +
                            $"{range}Content-Length: {SlowDownload.Length - offset}\r\nConnection: close\r\n\r\n");
                        await stream.WriteAsync(headers, token).ConfigureAwait(false);
                        var end = Volatile.Read(ref permitContinuation) ? SlowDownload.Length : 256 * 1024;
                        while (offset < end)
                        {
                            var chunk = Math.Min(64 * 1024, end - offset);
                            await stream.WriteAsync(SlowDownload.AsMemory(offset, chunk), token).ConfigureAwait(false);
                            offset += chunk;
                            await Task.Delay(20, token).ConfigureAwait(false);
                        }
                        return;
                    }
                    if (route == "/pause.bin" && Volatile.Read(ref holdRestart))
                    {
                        restartRequested.TrySetResult();
                        await releaseRestart.Task.WaitAsync(token).ConfigureAwait(false);
                    }
                    if (route is not ("/failure.bin" or "/pause.bin" or "/cancel.bin" or "/delete-space.bin" or
                        "/pick-one.bin" or "/pick-two.bin" or "/pick-cancel.bin"))
                    {
                        await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Type: text/html\r\n" +
                            "Set-Cookie: probe=1; Path=/; HttpOnly; Max-Age=1800\r\nContent-Length: 4\r\nConnection: close\r\n\r\nTest"), token);
                        return;
                    }
                    var restart = route == "/failure.bin" && Volatile.Read(ref complete);
                    if (restart)
                    {
                        fullRequest = !ranged && sameProfile;
                        Interlocked.Increment(ref successfulRequests);
                    }
                    var head = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: application/octet-stream\r\n" +
                        $"Content-Disposition: attachment; filename={route[1..]}\r\nContent-Length: {SlowDownload.Length}\r\n" +
                        "Connection: close\r\n\r\n");
                    await stream.WriteAsync(head, token).ConfigureAwait(false);
                    // Deliberately break the first response. Only the test's explicit
                    // Retry gets a complete stream, even if Chromium tries to recover.
                    var bytes = route == "/failure.bin" && !restart ? 256 * 1024 : SlowDownload.Length;
                    for (var sent = 0; sent < bytes; sent += 64 * 1024)
                    {
                        await stream.WriteAsync(SlowDownload.AsMemory(sent, 64 * 1024), token).ConfigureAwait(false);
                        if (restart && sent == 0) await retryCanFinish.Task.WaitAsync(token).ConfigureAwait(false);
                        await Task.Delay(restart ? 12 : 32, token).ConfigureAwait(false);
                    }
                }
                catch (Exception error) when (error is IOException or SocketException) { }
            }
        }

        var serving = ServeFixture();
        var tab = new Tab { Url = origin + "/page" };
        var space = new Workspace
        {
            Profile = "Profile-" + Guid.NewGuid().ToString("N"), SeparateSignIns = true, Tabs = [tab], ActiveId = tab.Id
        };
        var window = app.OpenWindow(new WindowSession { SpaceId = space.Id, Spaces = [space] }, show: false);
        window.ShowActivated = window.ShowInTaskbar = false;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = window.Top = -30000;
        window.Show();
        var page = window.GetPage(tab);
        var profile = space.Profile;
        var before = app.Prefs.DownloadsOpening;
        app.Prefs.DownloadsOpening = DownloadsOpening.Tab;
        try
        {
            await WaitFor(page, "/page", token);
            page.Core!.Profile.DefaultDownloadFolderPath = app.Prefs.DownloadFolder;
            Check(page.RuntimeProfile == space.SignInStore(profile) && page.RuntimeProfile != profile,
                "The lifecycle fixture uses an independent sign-in store within its profile.");
            await ExerciseRefusedDownloadFolder(app, window, page, origin, token);
            var starts = app.DownloadsStarted;
            StartDownload(page, origin, "/resume.bin");
            var resumable = await Poll(() => app.Fetches.Listed(profile).FirstOrDefault(item =>
                item.Received >= 64 * 1024 && item.IsRunning), token, "The resume fixture did not start.");
            app.Fetches.Pause(resumable);
            await Poll(() => resumable.IsPaused ? resumable : null, token, "The range-capable download did not pause.");
            var resumedPath = resumable.Record.Path;
            app.ClearHistorySince(profile, resumable.Record.At);
            app.Fetches.Resume(resumable);
            app.Fetches.Resume(resumable);
            await Poll(() => window.Library.Downloads.FirstOrDefault(item => item.Path == resumedPath), token,
                "The resumed download did not complete at its original path.");
            Check(app.DownloadsStarted == starts + 1, "A pause and resume count as one new download.");
            Check(window.Library.Downloads.Single().Url == "" && !app.Fetches.Listed(profile).Any() &&
                (await File.ReadAllBytesAsync(resumedPath, token)).SequenceEqual(SlowDownload),
                "Resuming a paused download keeps its destination and bytes while preserving the address deletion.");
            window.Library.Downloads.Clear();

            StartDownload(page, origin, "/interrupted.bin");
            var interrupted = await Poll(() => app.Fetches.Listed(profile).SingleOrDefault(item =>
                item.State == TransferState.Failed), token, "The truncated ranged response did not stop.");
            var controls = new DownloadsPanel(app, window, profile, () => { });
            controls.Measure(new Size(400, 480));
            controls.Arrange(new Rect(0, 0, 400, 480));
            var buttons = VisualChildren(controls).OfType<Button>().Select(AutomationProperties.GetName).ToArray();
            Check(interrupted.CanResume && interrupted.CanRetry && !string.IsNullOrEmpty(interrupted.Failure) &&
                buttons.Contains("Resume") && buttons.Contains("Retry"),
                "After a truncated ranged response both Resume and Retry remain available.");
            var interruptedPath = interrupted.Record.Path;
            var bytesKept = interrupted.Received;
            var stagedPath = interrupted.Operation.ResultFilePath;
            Check(bytesKept == 256 * 1024 && stagedPath == interrupted.File?.Partial &&
                File.Exists(stagedPath) && !File.Exists(interruptedPath),
                "Only the partial file exists while the connection is unavailable.");
            Volatile.Write(ref permitContinuation, true);
            StartDownload(page, origin, "/interrupted.bin");
            var second = await Poll(() => window.Library.Downloads.FirstOrDefault(), token,
                "A fresh download from the same URL did not complete.");
            Check(second.Name == "interrupted (1).bin" && partialRequests.Last().Offset == 0 &&
                app.Fetches.Listed(profile).Single() == interrupted && interrupted.CanResume &&
                interrupted.Received == bytesKept && File.Exists(stagedPath) && !File.Exists(interruptedPath),
                "A fresh download of the same URL leaves the interrupted file and its destination reserved.");
            var beforeResume = partialRequests.Count;
            app.Fetches.Resume(interrupted);
            app.Fetches.Resume(interrupted);
            await Poll(() => interrupted.State == TransferState.Downloading ? interrupted : null, token,
                "The interrupted row did not resume.");
            Check(app.Fetches.Listed(profile).Single() == interrupted && interrupted.Record.Path == interruptedPath &&
                interrupted.Received >= bytesKept, "Resume keeps the interrupted row, bytes and destination.");
            await Poll(() => window.Library.Downloads.FirstOrDefault(item => item.Path == interruptedPath), token,
                "The interrupted download did not complete.");
            Check(partialRequests.Count == beforeResume + 1 && partialRequests.Last().Offset == bytesKept &&
                partialRequests.All(request => request.Cookie) && !app.Fetches.Listed(profile).Any() &&
                !File.Exists(stagedPath) && (await File.ReadAllBytesAsync(second.Path, token)).SequenceEqual(SlowDownload) &&
                (await File.ReadAllBytesAsync(interruptedPath, token)).SequenceEqual(SlowDownload),
                "One ranged request using the original sign-ins completes the file byte for byte.");
            window.Library.Downloads.Clear();

            StartDownload(page, origin, "/pause.bin");
            var paused = await Poll(() => app.Fetches.Listed(profile).FirstOrDefault(item =>
                item.Received >= 64 * 1024 && item.IsRunning), token, "The pause fixture did not start.");
            app.Fetches.Pause(paused);
            app.Fetches.Pause(paused);
            await Poll(() => paused.IsPaused ? paused : null, token, "A repeated pause should still stop the original row.");
            var panel = new DownloadsPanel(app, window, profile, () => { });
            panel.Measure(new Size(400, 480));
            panel.Arrange(new Rect(0, 0, 400, 480));
            var meter = VisualChildren(panel).OfType<Border>().Single(border => border.Width == 68 && border.Height == 3);
            Check(meter is CapsuleBorder && meter.Child is CapsuleBorder fill && fill.RenderTransform.Value.IsIdentity &&
                paused.Fraction is > 0 and < 1 && Math.Abs(fill.Width - 68 * paused.Fraction.Value) < .001,
                "A paused download resizes its fill instead of stretching the round ends.");
            var partial = paused.Operation.ResultFilePath;
            Check(partial != paused.Record.Path && File.Exists(partial) && !File.Exists(paused.Record.Path),
                "The browser can cancel its own partial file without touching the chosen destination.");
            await using (var other = new FileStream(paused.Record.Path, FileMode.CreateNew, FileAccess.Write))
                await other.WriteAsync(new byte[] { 11, 12, 13 }, token);
            app.Fetches.Resume(paused);
            Check(paused.State == TransferState.Failed && !paused.CanResume && paused.CanRetry,
                "Resume won't overwrite a different file placed there while paused. Retry can select a new name.");
            var replacement = paused.Record.Path;
            Volatile.Write(ref holdRestart, true);
            var pendingRetry = app.Fetches.Retry(window, paused);
            await restartRequested.Task.WaitAsync(token);
            var pendingPath = paused.Record.Path;
            Check(pendingPath != replacement && paused.State == TransferState.Resuming && paused.Pending != null &&
                !paused.CanRetry && !paused.CanResume && !paused.CanPause && !paused.Label(true).Contains("/s"),
                "A pending restart has no stale speed or duplicate start action.");
            app.Fetches.Dismiss(paused);
            app.Fetches.Dismiss(paused);
            releaseRestart.SetResult();
            await pendingRetry.WaitAsync(token);
            await Idle(window, token);
            await Poll(() => !Directory.Exists(Path.GetDirectoryName(partial)) ? paused : null, token,
                "WebView2 didn't remove its own paused partial file.");
            Check(!app.Fetches.Listed(profile).Any() && paused.Pending == null && paused.Helper == null &&
                (await File.ReadAllBytesAsync(replacement, token)).SequenceEqual(new byte[] { 11, 12, 13 }),
                "Cancel releases the pending restart and leaves the replacement file alone.");

            StartDownload(page, origin, "/cancel.bin");
            var cancelling = await Poll(() => app.Fetches.Listed(profile).FirstOrDefault(item => item.Received >= 65536), token,
                "The cancellation fixture did not start.");
            var cancellingFolder = Path.GetDirectoryName(cancelling.Operation.ResultFilePath);
            app.Fetches.Pause(cancelling);
            app.Fetches.Dismiss(cancelling);
            await Poll(() => !Directory.Exists(cancellingFolder) ? cancelling : null, token,
                "A cancel during pause left its partial download behind.");
            Check(!app.Fetches.Listed(profile).Any() && !File.Exists(cancelling.Record.Path),
                "Cancel during pause removes the transfer before any late callback.");

            StartDownload(page, origin, "/delete-space.bin");
            await Poll(() => app.Fetches.Listed(profile).FirstOrDefault(item => item.Received >= 65536), token,
                "The space-deletion fixture did not start.");
            app.Fetches.ForgetFolder(space.Id);
            Check(!app.Fetches.Listed(profile).Any() && window.Library.Downloads.Count == 0,
                "Deleting a space cancels its own unfinished transfers.");

            starts = app.DownloadsStarted;
            StartDownload(page, origin, "/failure.bin");
            var failed = await Poll(() => app.Fetches.Listed(profile).FirstOrDefault(item => item.State == TransferState.Failed),
                token, "A broken response should keep a failed row.");
            Check(failed.CanRetry && !string.IsNullOrEmpty(failed.Failure), "A failed GET offers a reason and a fresh retry.");
            app.ClearHistory(profile);
            window.ShowDownloads();
            window.Select(tab, focus: false);
            window.ExecuteCommand("closeTab");
            await Idle(window, token);
            Check(window.Active?.Url == Address.Downloads && !window.HasLivePage(tab) &&
                VisualChildren(window).OfType<Button>().Any(button => AutomationProperties.GetName(button) == "Retry"),
                "Retry remains available after the originating page closes.");

            Volatile.Write(ref complete, true);
            var restarting = app.Fetches.Retry(window, failed);
            await app.Fetches.Retry(window, failed);
            await restarting.WaitAsync(token);
            Check(app.Fetches.Listed(profile).Single() == failed && failed.IsRunning && failed.Failure == null,
                "A repeated retry keeps a single running row and resets its error. " + failed.Failure);
            var collision = failed.Record.Path;
            Check(Path.GetFileName(collision) == "failure.bin", "Retry can reclaim the original file name.");
            await using (var other = new FileStream(collision, FileMode.CreateNew, FileAccess.Write))
                await other.WriteAsync(new byte[] { 99 }, token);
            retryCanFinish.SetResult();
            var result = await Poll(() => window.Library.Downloads.FirstOrDefault(), token,
                "The replacement transfer did not complete.");
            Check(app.DownloadsStarted == starts + 1, "Retry does not announce a second new download.");
            Check(Volatile.Read(ref successfulRequests) == 1, "The Retry command only starts one request.");
            Check(fullRequest, "Retry starts at zero and carries the original space's separate sign-in marker.");
            Check((await File.ReadAllBytesAsync(result.Path, token)).SequenceEqual(SlowDownload),
                "The retried download saves all bytes.");
            Check(Path.GetFileName(result.Path) == "failure (1).bin" &&
                (await File.ReadAllBytesAsync(collision, token)).SequenceEqual(new byte[] { 99 }),
                "A file arriving while the retry is in progress keeps its name and contents.");
            Check(result.Url == "" && !app.Fetches.Listed(profile).Any(),
                "The successful retry preserves the earlier history deletion and retires its live row.");
            Check(!File.Exists(pendingPath) && window.Library.Downloads.Count == 1,
                "The cancelled pending restart cannot publish a file or return to Downloads.");

            starts = app.DownloadsStarted;
            var privateTab = window.OpenTab(origin + "/private", isPrivate: true);
            var privatePage = window.GetPage(privateTab);
            await WaitFor(privatePage, "/private", token);
            privatePage.Core!.Profile.DefaultDownloadFolderPath = app.Prefs.DownloadFolder;
            await CheckPrivateDownload(window, privatePage, app, origin, token);
            Check(app.DownloadsStarted == starts + 1, "Private downloads count once without a history entry.");
            var pdf = Path.Combine(app.Prefs.DownloadFolder, "private.pdf");
            File.WriteAllText(pdf, "%PDF-1.4");
            string? announcement = null;
            void Heard(string message) => announcement = message;
            window.StatusAnnounced += Heard;
            try { app.Fetches.Saved(window, profile, true, pdf, origin + "/private"); }
            finally { window.StatusAnnounced -= Heard; }
            Check(announcement == "Saved private.pdf" && window.Library.Downloads.Count == 1,
                "A private PDF is announced to assistive technology and stays out of history.");
            app.Fetches.Saved(window, profile, false, pdf, origin + "/public");
            Check(window.Library.Downloads.Single(file => file.Path == pdf).Url == origin + "/public",
                "A regular saved PDF keeps its source address.");
        }
        finally
        {
            limit.Cancel();
            app.Prefs.DownloadsOpening = before;
            app.Fetches.ForgetFolder(space.Id);
            window.CloseRequested();
            app.ClearHistory(profile);
            try { await serving; }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        }
    }

    private static async Task ExerciseRefusedDownloadFolder(App app, BrowserWindow window, TabPage page,
        string origin, CancellationToken token)
    {
        var pickerTitle = "Save download fixture";
        var dialogs = Environment.GetEnvironmentVariable("SEARCH_SMOKE_DOWNLOAD_DIALOGS") == "1" ? new NativeDialogs() : null;
        var prefs = app.Prefs;
        var initial = (prefs.ProfileDownloadFolders, prefs.AskToSaveDownloads, app.Fetches.ChooseForTest);
        var root = Directory.CreateDirectory(Path.Combine(app.DataPath, "refused-" + Guid.NewGuid().ToString("N"))).FullName;
        var blocked = Path.Combine(root, "blocked");
        File.WriteAllText(blocked, "a file cannot be a directory");
        var chosen = Path.Combine(root, "chosen.bin");
        var profile = window.CurrentProfile;
        var asked = 0;
        try
        {
            prefs.ProfileDownloadFolders = new() { [profile] = blocked };
            prefs.AskToSaveDownloads = false;
            app.Fetches.ChooseForTest = picker =>
            {
                asked++;
                Check(picker.OverwritePrompt && picker.InitialDirectory == blocked && asked <= 2,
                    "The automatic destination failed. Only the rejected and accepted saves should ask.");
                if (dialogs == null) return asked == 1 ? null : chosen;
                picker.Title = pickerTitle;
                picker.InitialDirectory = root;
                picker.AddToRecent = false;
                return picker.ShowDialog(window) == true ? picker.FileName : null;
            };
            async Task Choose(string name, string? path)
            {
                void Start() => StartDownload(page, origin, "/" + name);
                if (dialogs == null) Start();
                else await dialogs.Run(pickerTitle, Start, token, path, expectedName: name);
            }
            await Choose("pick-cancel.bin", null);
            await Poll(() => asked == 1 ? window : null, token, "A rejected destination did not ask where to save.");
            await Idle(window, token);
            Check(!app.Fetches.Listed(profile).Any() && app.Fetches.FolderFor(window) == blocked &&
                !File.Exists(chosen), "Cancel preserves the original download setting and creates no transfer.");
            await Choose("pick-one.bin", chosen);
            await Poll(() => window.Library.Downloads.FirstOrDefault(item => item.Path == chosen), token,
                "The chosen download never reached its selected destination.");
            Check(app.Fetches.FolderFor(window) == root, "A replacement for a refused folder is remembered for that profile.");
            StartDownload(page, origin, "/pick-two.bin");
            var next = await Poll(() => window.Library.Downloads.FirstOrDefault(item => item.Name == "pick-two.bin"), token,
                "The next download should follow the chosen folder.");
            Check(asked == 2 && next.Path == Path.Combine(root, "pick-two.bin") &&
                (await File.ReadAllBytesAsync(chosen, token)).SequenceEqual(SlowDownload) &&
                (await File.ReadAllBytesAsync(next.Path, token)).SequenceEqual(SlowDownload) &&
                File.ReadAllText(blocked) == "a file cannot be a directory",
                "The accepted folder is used again without another question or touching the blocking file.");
            window.Library.Downloads.Clear();
        }
        finally
        {
            (prefs.ProfileDownloadFolders, prefs.AskToSaveDownloads, app.Fetches.ChooseForTest) = initial;
        }
    }
}
