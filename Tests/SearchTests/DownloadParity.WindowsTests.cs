using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Windows.Automation;

namespace Search.Windows;

internal static partial class SmokeTest
{
    internal static async Task ExerciseDownloadParity(App app, CancellationToken token)
    {
        var webData = Path.Combine(app.DataPath, "WebView2");
        Check(app.IsTest && app.Runtime.UserDataFolder.Equals(webData, StringComparison.OrdinalIgnoreCase),
            "The download fixture requires a disposable WebView2 environment.");
        for (var folder = new DirectoryInfo(webData); folder != null; folder = folder.Parent)
            Check(!folder.Exists || !folder.Attributes.HasFlag(FileAttributes.ReparsePoint),
                "The download fixture cannot use a redirected folder.");

        CheckDownloadsPlacement();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(60));
        token = limit.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var origin = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}";
        var releaseShared = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseDeletion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = new List<Task>();
        var serving = ServeDownloads();

        var prefs = app.Prefs;
        var previous = (prefs.Welcomed, prefs.UsesSpaces, prefs.DownloadsOpening, prefs.AskToSaveDownloads,
            prefs.WarnDownloadingTwice, prefs.ProfileDownloadFolders);
        prefs.Welcomed = prefs.UsesSpaces = prefs.WarnDownloadingTwice = true;
        prefs.AskToSaveDownloads = false;
        prefs.DownloadsOpening = DownloadsOpening.SidePanel;
        prefs.ProfileDownloadFolders = previous.ProfileDownloadFolders is { } folders ? new(folders) : [];
        var root = Directory.CreateDirectory(Path.Combine(app.DataPath, "download-parity-" + Guid.NewGuid().ToString("N")));
        var (first, firstPage, firstProfile) = OpenProfile("first");
        var (second, secondPage, secondProfile) = OpenProfile("second");
        var repeats = new List<Download>();
        app.Fetches.ConfirmRepeatForTest = file =>
        {
            repeats.Add(file);
            return DownloadRepeat.Cancel;
        };
        try
        {
            await WaitFor(firstPage, "/page", token);
            await WaitFor(secondPage, "/page", token);
            StartDownload(firstPage, origin, "/shared.bin");
            var firstTransfer = await Receiving(firstProfile, "/shared.bin");
            StartDownload(secondPage, origin, "/shared.bin");
            var secondTransfer = await Receiving(secondProfile, "/shared.bin");
            Check(firstTransfer != secondTransfer && app.Fetches.Listed(firstProfile).Single() == firstTransfer &&
                app.Fetches.Listed(secondProfile).Single() == secondTransfer && repeats.Count == 0,
                "Two profiles may download the same address at the same time.");

            StartDownload(firstPage, origin, "/shared.bin");
            await Poll(() => firstTransfer.Spotlit ? firstTransfer : null, token,
                "A repeat in the originating profile should spotlight its running row.");
            await Idle(first, token);
            Check(app.Fetches.Listed(firstProfile).Single() == firstTransfer &&
                app.Fetches.Listed(secondProfile).Single() == secondTransfer &&
                VisualChildren(first).OfType<DownloadsPanel>().Single().Profile == firstProfile &&
                !VisualChildren(second).OfType<DownloadsPanel>().Any(),
                "The active repeat opens and updates Downloads only in the originating profile.");
            Check(CopyMenu(first, firstProfile, "Current downloads"), "A running row offers Copy address.");
            app.ClearHistorySince(firstProfile, firstTransfer.Record.At.AddTicks(1));
            Check(firstTransfer.Record.Url == origin + "/shared.bin", "Transfers before the cutoff retain their address.");
            app.ClearHistorySince(firstProfile, firstTransfer.Record.At);
            Check(firstTransfer.Record.Url == "" && secondTransfer.Record.Url == origin + "/shared.bin" &&
                !CopyMenu(first, firstProfile, "Current downloads"),
                "The inclusive cutoff removes the address and menu action only in the selected profile.");

            releaseShared.SetResult();
            var firstFile = await Finished(first, "/shared.bin");
            var secondFile = await Finished(second, "/shared.bin");
            Check(firstFile.Url == "" && secondFile.Url == origin + "/shared.bin" && firstFile.Path != secondFile.Path &&
                File.ReadAllBytes(firstFile.Path).SequenceEqual(SlowDownload) &&
                File.ReadAllBytes(secondFile.Path).SequenceEqual(SlowDownload),
                "Both profiles save the exact payload and finishing preserves the history deletion.");
            Check(!CopyMenu(first, firstProfile, "Completed"), "The completed row keeps the address hidden.");

            StartDownload(secondPage, origin, "/shared.bin");
            await Poll(() => repeats.FirstOrDefault(), token, "A kept file in the same profile should prompt.");
            Check(repeats.Single() == secondFile &&
                (BrowserWindow.DownloadDragData(secondFile)?.GetData(DataFormats.FileDrop) as string[])?.Single() == secondFile.Path &&
                BrowserWindow.DownloadDragData(secondFile with { Path = secondFile.Path + ".missing" }) == null,
                "The prompt and drag payload identify the retained file in the second profile.");
            StartDownload(firstPage, origin, "/shared.bin");
            var fresh = await Poll(() => first.Library.Downloads.FirstOrDefault(file => file.Url == secondFile.Url), token,
                "Only the other profile still remembered this address.");
            Check(fresh.Path != firstFile.Path && repeats.Count == 1 && second.Library.Downloads.Single() == secondFile,
                "Another profile's completed file cannot block a new download.");

            await secondPage.Execute("""
                const form = Object.assign(document.createElement('form'), { method: 'POST', action: '/shared.bin' });
                const input = Object.assign(document.createElement('input'), { name: 'fixture', value: 'synthetic' });
                form.append(input);
                document.body.append(form);
                setTimeout(() => form.submit(), 0);
                """).WaitAsync(token);
            var formFile = await Poll(() => second.Library.Downloads.FirstOrDefault(file => file.Path != secondFile.Path), token,
                "A form response at a previously downloaded address should still save a new file.");
            Check(repeats.Count == 1 && File.ReadAllText(formFile.Path) == "form payload",
                "The same URL in a POST can return a different file without a repeat warning.");

            prefs.AskToSaveDownloads = true;
            var replacement = Path.Combine(Path.GetDirectoryName(secondFile.Path)!, "chosen.bin");
            app.Fetches.ChooseForTest = dialog =>
            {
                Check(dialog.OverwritePrompt, "The native save dialog asks before replacing an existing file.");
                return replacement;
            };
            await File.WriteAllTextAsync(replacement, "old bytes", token);
            StartDownload(secondPage, origin, "/replace.bin");
            var replaced = await Poll(() => second.Library.Downloads.FirstOrDefault(file => file.Url == origin + "/replace.bin"),
                token, "The approved replacement did not finish.");
            Check(replaced.Path == replacement && File.ReadAllText(replacement) == "replacement payload",
                "An approved replacement keeps the chosen name.");
            using (var locked = File.Open(replacement, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                StartDownload(secondPage, origin, "/replace.bin");
                var fallback = await Poll(() => second.Library.Downloads.FirstOrDefault(file =>
                    file.Url == origin + "/replace.bin" && file.Path != replacement), token,
                    "A file that cannot be replaced should get a free name.");
                Check(Path.GetFileName(fallback.Path) == "chosen (1).bin" && File.ReadAllText(replacement) == "replacement payload" &&
                    File.ReadAllText(fallback.Path) == "replacement payload", "A locked original survives the fallback.");
            }
            prefs.AskToSaveDownloads = false;

            second.ShowDownloads();
            await Idle(second, token);
            var panel = VisualChildren(second).OfType<DownloadsPanel>().Single();
            var filter = VisualChildren(panel).OfType<TextBox>().Single();
            filter.Text = "gone from this list";
            Check(VisualChildren(panel).OfType<TextBlock>().Any(label => label.Text == "No matching downloads"),
                "The list shows an empty search result.");
            filter.Text = "chosen (1)";
            VisualChildren(panel).OfType<Button>().Single(button => AutomationProperties.GetName(button) == "Remove")
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(second.Library.Downloads.All(file => file.Name != "chosen (1).bin") &&
                File.Exists(Path.Combine(Path.GetDirectoryName(replacement)!, "chosen (1).bin")),
                "Removing a filtered row removes only its history record.");
            VisualChildren(panel).OfType<Button>().Single(button => AutomationProperties.GetName(button) == "Clear finished downloads")
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(second.Library.Downloads.Count == 0 && File.Exists(secondFile.Path) && File.Exists(replacement) &&
                first.Library.Downloads.Contains(firstFile) && first.Library.Downloads.Contains(fresh),
                "Clear list keeps the files and the other profile's history.");

            StartDownload(firstPage, origin, "/delete.bin");
            var toDelete = await Receiving(firstProfile, "/delete.bin");
            StartDownload(secondPage, origin, "/delete.bin");
            var survivor = await Receiving(secondProfile, "/delete.bin");
            var staging = Path.GetDirectoryName(toDelete.File!.Partial)!;
            var store = new Store(app.DataPath);
            var key = "library-" + firstProfile;
            var library = Path.Combine(app.DataPath, key + ".json");
            store.Write(key, first.Library);
            store.Write(key, first.Library);
            Check(File.Exists(library) && File.Exists(library + ".bak"), "The target profile has a list and a recovery copy.");
            await app.RemoveProfileAsync(first, firstProfile, "Download to retire", retry: false).WaitAsync(token);
            Check(first.IsClosed && !second.IsClosed && app.IsRetiredProfile(firstProfile) &&
                !app.Fetches.Listed(firstProfile).Any() && !app.Fetches.Running(firstProfile).Any() &&
                !app.Fetches.JustCompleted(firstProfile) && app.Fetches.Running(secondProfile).Single() == survivor,
                "Removing a profile retires only its running download and gauge.");
            await Poll(() => Directory.Exists(staging) ? null : toDelete, token, "The removed transfer left its partial directory behind.");
            app.Fetches.Saved(second, firstProfile, isPrivate: false, firstFile.Path, origin + "/late.pdf");
            Check(app.Library(firstProfile).Downloads.Count == 0 && !File.Exists(library) && !File.Exists(library + ".bak") &&
                File.Exists(firstFile.Path) && !File.Exists(toDelete.Record.Path),
                "A late save cannot recreate the deleted profile's download list or publish its canceled transfer.");
            releaseDeletion.SetResult();
            var survivingFile = await Finished(second, "/delete.bin");
            Check(File.ReadAllBytes(survivingFile.Path).SequenceEqual(SlowDownload) && app.Fetches.JustCompleted(secondProfile),
                "The surviving download finishes and updates its own gauge.");

            var previousTab = second.Active;
            prefs.DownloadsOpening = DownloadsOpening.Floating;
            second.ShowDownloads();
            second.ShowDownloads();
            Check(second.HasFloatingDownloads && second.Active == previousTab, "Show leaves the floating list open beside the selected tab.");
            prefs.DownloadsOpening = DownloadsOpening.Tab;
            second.ShowDownloads();
            var downloadsTab = second.Active;
            second.ShowDownloads();
            Check(downloadsTab?.Url == Address.Downloads && second.Active == downloadsTab && !second.HasFloatingDownloads,
                "Tab mode closes the floating list and reuses the Downloads tab.");
        }
        finally
        {
            limit.Cancel();
            app.Fetches.ChooseForTest = null;
            app.Fetches.ConfirmRepeatForTest = null;
            foreach (var window in new[] { first, second }.Where(window => !window.IsClosed)) window.CloseRequested();
            (prefs.Welcomed, prefs.UsesSpaces, prefs.DownloadsOpening, prefs.AskToSaveDownloads,
                prefs.WarnDownloadingTwice, prefs.ProfileDownloadFolders) = previous;
            try { await serving; }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        }

        (BrowserWindow Window, TabPage Page, string Profile) OpenProfile(string name)
        {
            var profile = "Profile-" + Guid.NewGuid().ToString("N");
            prefs.ProfileDownloadFolders![profile] = Directory.CreateDirectory(Path.Combine(root.FullName, name)).FullName;
            var tab = new Tab { Url = origin + "/page" };
            var space = new Workspace { Profile = profile, Tabs = [tab], ActiveId = tab.Id };
            var window = app.OpenWindow(new WindowSession { SpaceId = space.Id, Spaces = [space] }, show: false);
            window.ShowActivated = window.ShowInTaskbar = false;
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            window.Left = window.Top = -30000;
            window.Show();
            return (window, window.GetPage(tab), profile);
        }

        Task<Transfer> Receiving(string profile, string route) => Poll(() =>
            app.Fetches.Running(profile).SingleOrDefault(item => item.Record.Url == origin + route && item.Received > 0),
            token, "A profile never received bytes for " + route);

        Task<Download> Finished(BrowserWindow window, string route) => Poll(() =>
            window.Library.Downloads.FirstOrDefault(item => item.Name.StartsWith(route[1..^4], StringComparison.Ordinal)),
            token, "A profile never finished " + route);

        static bool CopyMenu(BrowserWindow window, string profile, string group)
        {
            var panel = VisualChildren(window).OfType<DownloadsPanel>().Single(list => list.Profile == profile);
            return VisualChildren(panel).OfType<TextBlock>().Any(label => label.Text == group) &&
                VisualChildren(panel).OfType<DockPanel>().Any(row => row.ContextMenu?.Items.OfType<MenuItem>()
                    .Any(item => Equals(item.Header, "Copy address")) == true);
        }

        async Task ServeDownloads()
        {
            try
            {
                while (!token.IsCancellationRequested)
                {
                    var client = await listener.AcceptTcpClientAsync(token).ConfigureAwait(false);
                    requests.RemoveAll(task => task.IsCompletedSuccessfully);
                    requests.Add(ServeDownload(client));
                }
            }
            finally { await Task.WhenAll(requests).ConfigureAwait(false); }
        }

        async Task ServeDownload(TcpClient client)
        {
            using (client)
            {
                try
                {
                    using var stream = client.GetStream();
                    using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                    if (await reader.ReadLineAsync(token).ConfigureAwait(false) is not { } line) return;
                    var request = line.Split(' ', 3);
                    var contentLength = 0;
                    while (await reader.ReadLineAsync(token).ConfigureAwait(false) is { Length: > 0 } header)
                        if (header.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                            _ = int.TryParse(header["Content-Length:".Length..], out contentLength);
                    if (contentLength > 0)
                    {
                        var body = new char[contentLength];
                        await reader.ReadBlockAsync(body, token).ConfigureAwait(false);
                    }
                    var route = request[1];
                    var hold = request[0] == "GET" ? route switch
                    {
                        "/shared.bin" => releaseShared.Task,
                        "/delete.bin" => releaseDeletion.Task,
                        _ => null
                    } : null;
                    var attachment = route is "/shared.bin" or "/delete.bin" or "/replace.bin";
                    var bytes = hold != null ? SlowDownload : Encoding.ASCII.GetBytes(request[0] == "POST" ? "form payload" :
                        attachment ? "replacement payload" : "<!doctype html><title>Downloads fixture</title><body>Fixture</body>");
                    var type = attachment ? $"application/octet-stream\r\nContent-Disposition: attachment; filename={route[1..]}" : "text/html";
                    var response = $"HTTP/1.1 200 OK\r\nContent-Type: {type}\r\nContent-Length: {bytes.Length}\r\n" +
                        "Cache-Control: no-store\r\nConnection: close\r\n\r\n";
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(response), token).ConfigureAwait(false);
                    if (hold == null) await stream.WriteAsync(bytes, token).ConfigureAwait(false);
                    else
                    {
                        const int firstChunk = 256 * 1024;
                        await stream.WriteAsync(bytes.AsMemory(0, firstChunk), token).ConfigureAwait(false);
                        await hold.WaitAsync(token).ConfigureAwait(false);
                        await stream.WriteAsync(bytes.AsMemory(firstChunk), token).ConfigureAwait(false);
                    }
                }
                catch (Exception error) when (error is IOException or SocketException) { }
            }
        }
    }
}
