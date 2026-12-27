namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseScreenshotWatcher(App app, CancellationToken token)
    {
        foreach (var name in new[] { "Screenshot (1).png", "Screenshot 2026-12-26 104510.PNG",
                     "Capture d’écran (17).png", "Bildschirmfoto 2026-12-26 um 10.45.10.png", "截屏2026-12-26.png" })
            Check(Screenshots.IsScreenshotName(name), $"Recognized screenshot name: {name}");
        foreach (var name in new[] { "Screenshot.png", "Screenshot tips 2026.png", "Screenshot (1).mp4",
                     "Holiday.jpg", "Screenshot 2026 notes.png", ".Screenshot (1).png" })
            Check(!Screenshots.IsScreenshotName(name), $"Ignored unrelated file name: {name}");

        var root = Path.Combine(app.DataPath, "screenshot-watch-" + Guid.NewGuid().ToString("N"));
        var existingFolder = Directory.CreateDirectory(Path.Combine(root, "existing folder")).FullName;
        var old = Path.Combine(existingFolder, "Screenshot (1).png");
        File.WriteAllBytes(old, [1]);
        var recorded = new List<string>();
        using (var watcher = new Screenshots(existingFolder, app.Dispatcher, recorded.Add))
        {
            Check(watcher.Folder == existingFolder && watcher.WatchError is null, "The watcher uses the supplied custom folder.");
            File.WriteAllBytes(Path.Combine(existingFolder, "Holiday.jpg"), [2]);
            File.WriteAllBytes(Path.Combine(existingFolder, "Screenshot (2).mp4"), [2]);
            var incoming = Path.Combine(existingFolder, ".writing.tmp");
            var final = Path.Combine(existingFolder, "Capture d’écran (2).png");
            File.WriteAllBytes(incoming, [3]);
            File.Move(incoming, final);
            await Poll(() => recorded.Contains(final) ? final : null, token, "The renamed screenshot did not arrive.");
            await Task.Delay(350, token);
            Check(recorded.SequenceEqual(new[] { final }), "Only the new screenshot was listed, once and at its final path.");
            var record = Screenshots.Record(final);
            Check(record.IsScreenshot && record.Url == "" && record.Name == Path.GetFileName(final) && File.Exists(final),
                "A screenshot is attributed and keeps its original local path.");
            Check(BrowserWindow.DownloadDragData(record)?.GetData(DataFormats.FileDrop) is string[] files &&
                files.SequenceEqual(new[] { final }), "Dragging a screenshot offers the original file to a drop target.");
            Check(BrowserWindow.DownloadDragData(record with { Path = final + ".missing" }) is null &&
                BrowserWindow.DownloadDragData(record with { Status = "Downloading" }) is null,
                "A missing or unfinished download has no drag payload.");
        }

        File.WriteAllBytes(Path.Combine(existingFolder, "Screenshot (3).png"), [4]);
        var newFolder = Path.Combine(root, "new folder");
        var first = Path.Combine(newFolder, "Screenshot 2026-12-26 104510.png");
        using (var watcher = new Screenshots(newFolder, app.Dispatcher, recorded.Add))
        {
            Directory.CreateDirectory(newFolder);
            // Simulate a coarse file-system clock before the dispatcher receives the folder event.
            Directory.SetCreationTimeUtc(newFolder, DateTime.UtcNow.AddSeconds(-1));
            var folderCreated = Directory.GetCreationTimeUtc(newFolder);
            var prior = Path.Combine(newFolder, "Screenshot (4).png");
            File.WriteAllBytes(prior, [4]);
            File.SetCreationTimeUtc(prior, folderCreated.AddMinutes(-3));
            File.WriteAllBytes(first, [5]);
            File.SetCreationTimeUtc(first, folderCreated);
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(token);
            wait.CancelAfter(TimeSpan.FromSeconds(10));
            await Poll(() => recorded.Contains(first) ? first : null, wait.Token, "The capture that created the watched folder was missed.");
            await Task.Delay(350, token);
            Check(recorded.Count == 2 && !recorded.Contains(prior),
                "Only the new capture arrives, once, without an older file or activity from the stopped watcher.");
        }

        var staging = Directory.CreateDirectory(Path.Combine(root, "staging")).FullName;
        var stale = Path.Combine(staging, "Screenshot (5).png");
        File.WriteAllBytes(stale, [6]);
        File.SetCreationTimeUtc(stale, DateTime.UtcNow.AddDays(-1));
        var movedFolder = Path.Combine(root, "moved folder");
        var movedShot = Path.Combine(movedFolder, "Screenshot (6).png");
        using (var watcher = new Screenshots(movedFolder, app.Dispatcher, recorded.Add))
        {
            var incoming = Path.Combine(staging, Path.GetFileName(movedShot));
            File.WriteAllBytes(incoming, [7]);
            File.SetCreationTimeUtc(incoming, DateTime.UtcNow.AddMilliseconds(-5));
            Directory.Move(staging, movedFolder);
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(token);
            wait.CancelAfter(TimeSpan.FromSeconds(10));
            await Poll(() => recorded.Contains(movedShot) ? movedShot : null, wait.Token,
                "The new screenshot was missed when its containing folder was renamed into place.");
            Check(recorded.Count == 3, "Moving a folder into place skips captures made before watching started.");
        }

        await CheckScreenshotSetting(app, root, token);
    }

    private static async Task CheckScreenshotSetting(App app, string root, CancellationToken token)
    {
        Check(app.IsTest, "Screenshot settings use a disposable profile.");
        var prefs = app.Prefs;
        var saved = (prefs.ScreenshotsInDownloads, prefs.ScreenshotFolder, prefs.Welcomed);
        var profile = "Profile-" + Guid.NewGuid().ToString("N");
        var space = new Workspace { Profile = profile };
        prefs.Welcomed = true;
        var window = app.OpenWindow(new WindowSession { SpaceId = space.Id, Spaces = [space] }, show: false);
        try
        {
            var folder = Directory.CreateDirectory(Path.Combine(root, "alternate")).FullName;
            var alternate = Directory.CreateDirectory(Path.Combine(root, "changed")).FullName;
            var old = Path.Combine(folder, "Screenshot (21).png");
            File.WriteAllBytes(old, [1]);
            prefs.ScreenshotFolder = folder + Path.DirectorySeparatorChar;
            prefs.ScreenshotsInDownloads = true;
            app.PreferencesChanged();
            Check(app.ScreenshotDownloadsFolder(prefs.ScreenshotFolder) == folder && app.ScreenshotWatchError == null,
                "The setting uses the normalized alternate capture folder.");
            Check(app.ScreenshotDownloadsFolder(Path.GetDirectoryName(app.DataPath)) == Path.Combine(app.DataPath, "screenshots"),
                "A test cannot configure the watcher outside its disposable data directory.");
            var first = Path.Combine(folder, "Screenshot (22).png");
            File.WriteAllBytes(first, [2]);
            await Poll(() => window.Library.Downloads.FirstOrDefault(item => item.Path == first), token,
                "The alternate folder's screenshot was not listed in the front profile.");

            var alreadyThere = Path.Combine(alternate, "Screenshot (23).png");
            File.WriteAllBytes(alreadyThere, [3]);
            prefs.ScreenshotFolder = alternate;
            app.PreferencesChanged();
            File.WriteAllBytes(Path.Combine(folder, "Screenshot (24).png"), [4]);
            var second = Path.Combine(alternate, "Screenshot (25).png");
            File.WriteAllBytes(second, [5]);
            var capture = await Poll(() => window.Library.Downloads.FirstOrDefault(item => item.Path == second), token,
                "The setting did not follow the newly selected capture folder.");
            Check(capture.IsScreenshot && capture.Url.Length == 0 &&
                window.Library.Downloads.Select(item => item.Path).SequenceEqual([second, first]),
                "Changing the capture folder lists only new arrivals and keeps their original paths.");

            prefs.ScreenshotsInDownloads = false;
            app.PreferencesChanged();
            File.WriteAllBytes(Path.Combine(alternate, "Screenshot (26).png"), [6]);
            await Task.Delay(350, token);
            Check(window.Library.Downloads.Count == 2, "Turning the setting off stops new captures.");
        }
        finally
        {
            (prefs.ScreenshotsInDownloads, prefs.ScreenshotFolder, prefs.Welcomed) = saved;
            app.PreferencesChanged();
            window.CloseRequested();
        }
    }
}
