using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Interop;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Wpf;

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
        var releaseReplacement = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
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
            var answer = CheckDownloadRepeatDialog(second, file, "Cancel");
            repeats.Add(file);
            return answer;
        };
        try
        {
            CheckDownloadMark(root.FullName);
            await WaitFor(firstPage, "/page", token);
            await WaitFor(secondPage, "/page", token);
            firstPage.Core!.Profile.DefaultDownloadFolderPath = root.FullName;
            secondPage.Core!.Profile.DefaultDownloadFolderPath = root.FullName;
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
            var clearedMark = File.ReadAllText(firstFile.Path + ":Zone.Identifier");
            var savedMark = File.ReadAllText(secondFile.Path + ":Zone.Identifier");
            Check(clearedMark.Contains("ZoneId=", StringComparison.Ordinal) &&
                !clearedMark.Contains(origin, StringComparison.Ordinal) &&
                savedMark.Contains("HostUrl=" + secondFile.Url, StringComparison.Ordinal),
                "Publishing preserves the zone mark, and only the download whose history remains carries its origin.");

            await CheckNativeDownloadDrops(second, secondPage, secondFile, root.FullName, token);
            Check(CheckDownloadRepeatDialog(second, secondFile, "Show in File Explorer") == DownloadRepeat.Reveal &&
                CheckDownloadRepeatDialog(second, secondFile, "Download Again") == DownloadRepeat.Again &&
                CheckDownloadRepeatDialog(second, secondFile, null) == DownloadRepeat.Cancel,
                "The repeat dialog returns the chosen action and closing it cancels.");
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

            var formChoice = Path.Combine(root.FullName, "form-result.bin");
            var promptedForForm = false;
            app.Fetches.ChooseForTest = dialog =>
            {
                promptedForForm = true;
                return formChoice;
            };
            await secondPage.Execute("""
                const form = Object.assign(document.createElement('form'), { method: 'POST', action: '/shared.bin' });
                const input = Object.assign(document.createElement('input'), { name: 'fixture', value: 'synthetic' });
                const button = Object.assign(document.createElement('button'), { type: 'submit', textContent: 'Save report' });
                button.style.cssText = 'position:fixed;inset:0 auto auto 0;width:150px;height:60px;z-index:100';
                form.append(input, button);
                document.body.replaceChildren(form);
                """).WaitAsync(token);
            foreach (var type in new[] { "mousePressed", "mouseReleased" })
                await secondPage.Core!.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent",
                    $$"""{"type":"{{type}}","x":20,"y":20,"button":"left","clickCount":1}""").WaitAsync(token);
            var formFile = await Poll(() => second.Library.Downloads.FirstOrDefault(file => file.Path != secondFile.Path), token,
                "A form response should save a new file after an explicit destination choice.");
            Check(promptedForForm && formFile.Path == formChoice &&
                repeats.Count == 1 && File.ReadAllText(formFile.Path) == "form payload",
                "A POST download asks where to save and bypasses the duplicate GET warning.");

            prefs.AskToSaveDownloads = true;
            var replacement = Path.Combine(Path.GetDirectoryName(secondFile.Path)!, "chosen.bin");
            var recycled = new List<string>();
            app.Fetches.RecycleDownloadForTest = path =>
            {
                var previousFile = Path.Combine(root.FullName, Guid.NewGuid().ToString("N") + ".bin");
                // Stand in for the shell with a same-volume move inside the fixture.
                File.Move(path, previousFile);
                recycled.Add(previousFile);
            };
            app.Fetches.ChooseForTest = dialog =>
            {
                Check(dialog.OverwritePrompt, "The native save dialog asks before replacing an existing file.");
                return replacement;
            };
            await File.WriteAllTextAsync(replacement, "old bytes", token);
            StartDownload(secondPage, origin, "/replace.bin");
            var replaced = await Poll(() => second.Library.Downloads.FirstOrDefault(file => file.Url == origin + "/replace.bin"),
                token, "The approved replacement did not finish.");
            Check(replaced.Path == replacement && File.ReadAllText(replacement) == "replacement payload" &&
                File.ReadAllText(recycled.Single()) == "old bytes", "An approved replacement keeps the chosen name and the original file.");
            using (var locked = File.Open(replacement, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                StartDownload(secondPage, origin, "/replace.bin");
                var fallback = await Poll(() => second.Library.Downloads.FirstOrDefault(file =>
                    file.Url == origin + "/replace.bin" && file.Path != replacement), token,
                    "A file that cannot be replaced should get a free name.");
                Check(Path.GetFileName(fallback.Path) == "chosen (1).bin" && File.ReadAllText(replacement) == "replacement payload" &&
                    File.ReadAllText(fallback.Path) == "replacement payload" && recycled.Count == 1,
                    "A locked original survives the fallback.");
            }

            var unused = Path.Combine(root.FullName, "unused.bin");
            app.Fetches.ChooseForTest = _ => unused;
            StartDownload(secondPage, origin, "/replace.bin");
            await Poll(() => second.Library.Downloads.FirstOrDefault(file => file.Path == unused), token,
                "A download to an empty destination should keep the selected name.");
            Check(recycled.Count == 1, "A download to an empty destination does not recycle anything.");

            app.Fetches.ChooseForTest = _ => replacement;
            StartDownload(secondPage, origin, "/replace-late.bin");
            await Receiving(secondProfile, "/replace-late.bin");
            File.WriteAllText(replacement, "The destination changed during the download.");
            releaseReplacement.SetResult();
            var changed = await Poll(() => second.Library.Downloads.FirstOrDefault(file => file.Url == origin + "/replace-late.bin"),
                token, "Changing an approved destination should save the transfer under a free name.");
            Check(changed.Path != replacement && File.ReadAllBytes(changed.Path).SequenceEqual(SlowDownload) &&
                File.ReadAllText(replacement) == "The destination changed during the download." && recycled.Count == 1,
                "The file the user did not approve survives a concurrent change.");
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
            app.Fetches.RecycleDownloadForTest = null;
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
                        "/replace-late.bin" => releaseReplacement.Task,
                        _ => null
                    } : null;
                    var attachment = route is "/shared.bin" or "/delete.bin" or "/replace.bin" or "/replace-late.bin";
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

    private static void CheckDownloadMark(string folder)
    {
        var path = Path.Combine(folder, "download-mark.pdf");
        File.WriteAllText(path, "%PDF-1.4");
        var stream = path + ":Zone.Identifier";
        DownloadMark.Apply(path);
        Check(File.ReadAllLines(stream).SequenceEqual(new[] { "[ZoneTransfer]", "ZoneId=3" }),
            "A newly saved file is marked without an origin address.");

        File.WriteAllLines(stream, ["[ZoneTransfer]", "ZoneId=4", "Fixture=preserved", "ReferrerUrl=https://private.example/"]);
        DownloadMark.Apply(path, "https://someone:secret@example.com/files/a.pdf?v=2");
        var marked = File.ReadAllLines(stream);
        Check(marked.Contains("HostUrl=https://example.com/files/a.pdf?v=2") && marked.Contains("ZoneId=4") &&
            marked.Contains("Fixture=preserved") && !marked.Any(line => line.StartsWith("ReferrerUrl=", StringComparison.Ordinal)),
            "A regular download keeps its zone and records the source without credentials or a referrer.");

        foreach (var source in new[] { "blob:https://example.com/fixture", "data:text/plain,hello", null })
        {
            File.WriteAllLines(stream, marked);
            DownloadMark.Apply(path, source);
            Check(File.ReadAllLines(stream).SequenceEqual(new[] { "[ZoneTransfer]", "ZoneId=4", "Fixture=preserved" }) &&
                File.ReadAllText(path) == "%PDF-1.4", "A private or page-local download keeps its zone and file contents without a URL.");
        }
    }

    private static DownloadRepeat CheckDownloadRepeatDialog(BrowserWindow owner, Download file, string? action)
    {
        Exception? failure = null;
        var observed = false;
        var inspect = owner.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () =>
        {
            var dialog = owner.OwnedWindows.OfType<Window>().SingleOrDefault(window => window.IsVisible);
            try
            {
                Check(dialog is { ShowInTaskbar: false } && dialog.Owner == owner &&
                    VisualChildren(dialog).OfType<TextBlock>().Any(label => label.Text.Contains(file.Name, StringComparison.Ordinal)),
                    "The visible repeat dialog belongs to the downloading window and identifies its file.");
                var buttons = VisualChildren(dialog!).OfType<Button>().ToDictionary(AutomationProperties.GetName);
                Check(buttons["Cancel"].IsCancel, "The repeat dialog gives Escape the Cancel action.");
                observed = true;
                if (action == null) dialog!.Close();
                else ((IInvokeProvider)new ButtonAutomationPeer(buttons[action]).GetPattern(PatternInterface.Invoke)).Invoke();
            }
            catch (Exception error)
            {
                failure = error;
                dialog?.Close();
            }
        });
        var answer = owner.AskDownloadAgain(file);
        inspect.Abort();
        if (failure != null) throw new InvalidOperationException("The repeat download dialog fixture failed.", failure);
        Check(observed, "The repeat download dialog did not enter its modal loop.");
        return answer;
    }

    private static async Task CheckNativeDownloadDrops(BrowserWindow browser, TabPage page, Download file,
        string folder, CancellationToken token)
    {
        var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jR1sAAAAASUVORK5CYII=");
        var path = Path.Combine(folder, "Capture d’écran (10).png");
        await File.WriteAllBytesAsync(path, png, token);
        var screenshot = Screenshots.Record(path);
        var web = VisualChildren(page.View).OfType<WebView2CompositionControl>().Single();
        await page.Execute("""
            document.body.innerHTML = '<div id="drop-zone" style="position:fixed;inset:0 0 50%"></div>' +
                '<input type="file" id="file-input" style="position:fixed;inset:50% 0 0;width:100%;height:50%">';
            const read = async file => {
                const bytes = new Uint8Array(await file.arrayBuffer());
                return [file.name, bytes.length, bytes[0], bytes[bytes.length - 1]];
            };
            const zone = document.querySelector('#drop-zone');
            window.dragEvents = [];
            for (const type of ['dragenter', 'dragover', 'drop']) {
                document.addEventListener(type, event => window.dragEvents.push(type + ':' + event.target.id), true);
            }
            zone.addEventListener('dragover', event => event.preventDefault());
            zone.addEventListener('drop', async event => {
                event.preventDefault();
                window.dropped = await read(event.dataTransfer.files[0]);
            });
            document.querySelector('#file-input').addEventListener('change', async event => {
                window.picked = await read(event.target.files[0]);
            });
            """).WaitAsync(token);
        await Idle(browser, token);

        Check(!web.AllowExternalDrop && web.IsVisible && web.ActualWidth > 0 && web.ActualHeight > 0,
            "The live composition view starts with outside drops disabled.");
        browser.DragDownload(web, file, data =>
        {
            Check(web.AllowExternalDrop, "A Search download drag temporarily enables its page drop targets.");
            DeliverDownloadDrop(web, new Point(web.ActualWidth / 2, web.ActualHeight / 4), data);
        });
        Check(!web.AllowExternalDrop, "Dropping a completed download restores the page's normal drop policy.");
        await CheckPageDrop("window.dropped", file.Name, SlowDownload);

        browser.DragDownload(web, screenshot, data =>
            DeliverDownloadDrop(web, new Point(web.ActualWidth / 2, web.ActualHeight * .75), data));
        await CheckPageDrop("window.picked", screenshot.Name, png);

        var target = new Border { Background = Brushes.Transparent, AllowDrop = true };
        var receivingWindow = new Window
        {
            ShowInTaskbar = false, ShowActivated = false, Width = 260, Height = 160, Content = target,
            WindowStartupLocation = WindowStartupLocation.Manual, Top = -30000, Left = -30000
        };
        string[]? received = null;
        target.DragOver += (_, args) =>
        {
            args.Effects = DragDropEffects.Copy;
            args.Handled = true;
        };
        target.Drop += (_, args) => received = args.Data.GetData(DataFormats.FileDrop) as string[];
        receivingWindow.Show();
        try
        {
            receivingWindow.UpdateLayout();
            browser.DragDownload(web, screenshot, data =>
                DeliverDownloadDrop(target, new Point(target.ActualWidth / 2, target.ActualHeight / 2), data));
            Check(received is [var original] && original == screenshot.Path && File.ReadAllBytes(original).SequenceEqual(png),
                "A separate native window receives the screenshot's original path and bytes as a Windows file drop.");
        }
        finally { receivingWindow.Close(); }

        async Task CheckPageDrop(string result, string name, byte[] bytes)
        {
            for (var attempt = 0; attempt < 100; attempt++)
            {
                var json = await page.Execute(result + " ?? null").WaitAsync(token);
                if (json is not (null or "null"))
                {
                    using var response = System.Text.Json.JsonDocument.Parse(json);
                    var values = response.RootElement;
                    Check(values[0].GetString() == name && values[1].GetInt32() == bytes.Length &&
                        values[2].GetInt32() == bytes[0] && values[3].GetInt32() == bytes[^1],
                        "WebView2 received the name and contents of the dropped local file.");
                    return;
                }
                await Task.Delay(50, token);
            }
            throw new InvalidOperationException($"WebView2 did not receive {result}; " +
                $"AllowDrop={web.AllowDrop}; events={await page.Execute("window.dragEvents").WaitAsync(token)}.");
        }
    }

    // Invoke the WPF window's OLE target with the same IDataObject a native drag supplies.
    // This exercises WPF hit-testing and WebView2 without moving the system pointer.
    private static void DeliverDownloadDrop(FrameworkElement element, Point position, DataObject data)
    {
        var host = (HwndSource)PresentationSource.FromVisual(element);
        var type = typeof(DragDrop).Assembly.GetType("System.Windows.OleDropTarget", throwOnError: true)!;
        var target = Activator.CreateInstance(type, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            binder: null, args: [host.Handle], culture: null)!;
        var contract = type.GetInterfaces().Single(item => item.Name == "IOleDropTarget");
        var point = element.PointToScreen(position);
        var root = (UIElement)host.RootVisual;
        var hit = root.InputHitTest(root.PointFromScreen(point));
        Check(hit == element || hit is DependencyObject child && element.IsAncestorOf(child),
            $"The simulated drop point hits the fixture's target (hit {hit}, wanted {element}).");
        var screenPosition = (long)(int)point.Y << 32 | (uint)(int)point.X;
        const int leftButton = 1;
        const int copy = (int)DragDropEffects.Copy;
        Call("OleDragEnter", [(System.Runtime.InteropServices.ComTypes.IDataObject)data, leftButton, screenPosition, copy]);
        try
        {
            var ready = new DispatcherFrame();
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
            Exception? failure = null;
            var accepted = false;
            var attempts = 0;
            timer.Tick += (_, _) =>
            {
                try
                {
                    object[] over = [leftButton, screenPosition, copy];
                    Call("OleDragOver", over);
                    accepted = ((int)over[^1] & copy) != 0;
                }
                catch (Exception error) { failure = error; }
                if (accepted || failure != null || ++attempts == 40) ready.Continue = false;
            };
            timer.Start();
            try { Dispatcher.PushFrame(ready); }
            finally { timer.Stop(); }
            if (failure != null) throw new InvalidOperationException("The native target could not update the drag.", failure);
            Check(accepted, "The native target did not accept a file copy.");
            Call("OleDrop", [(System.Runtime.InteropServices.ComTypes.IDataObject)data, 0, screenPosition, copy]);
        }
        catch
        {
            Call("OleDragLeave", []);
            throw;
        }

        void Call(string method, object[] arguments) => Check((int)contract.GetMethod(method)!.Invoke(target, arguments)! == 0,
            "The native drop target failed " + method + ".");
    }
}
