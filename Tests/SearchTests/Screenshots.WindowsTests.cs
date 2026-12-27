using System.Windows.Automation;
using System.Windows.Media.Imaging;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseScreenshotWatcher(App app, CancellationToken token)
    {
        foreach (var name in new[] { "Screenshot (1).png", "Screenshot 2026-12-26 104510.PNG",
                     "Capture d’écran 2026-12-26 à 10.45.10.jpg", "Screen Shot 2019-01-02 at 10.00.00.png",
                     "Bildschirmfoto 2026-12-26 um 10.45.10.png", "截屏2026-12-26.png" })
            Check(Screenshots.IsScreenshotName(name), $"Recognized screenshot name: {name}");
        foreach (var name in new[] { "Screenshot.png", "Screenshot tips 2026.png", "Screenshot (1).mp4",
                     "Holiday.jpg", "Screenshots of the app.png", "Screenshot2026-12-26.png", ".Screenshot (1).png" })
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
            File.WriteAllBytes(Path.Combine(existingFolder, ".Screenshot (2).png"), [2]);
            File.AppendAllText(old, "updated while watching");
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
            Check(watcher.WatchError is not null, "The absent screenshot folder is reported while its parent is watched.");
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
            Check(watcher.WatchError is null && recorded.Count == 2 && !recorded.Contains(prior),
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

        var hotFolder = Directory.CreateDirectory(Path.Combine(root, "active")).FullName;
        var swapped = new List<string>();
        using (var watcher = new Screenshots(hotFolder, app.Dispatcher, swapped.Add))
        {
            // Keep the dispatcher busy through the swap and first write. Both
            // directory notifications can be queued before the watcher restarts.
            Directory.Move(hotFolder, Path.Combine(root, "previous"));
            Directory.CreateDirectory(hotFolder);
            var oldShot = Path.Combine(hotFolder, "Screenshot (7).png");
            File.WriteAllBytes(oldShot, [1]);
            File.SetCreationTimeUtc(oldShot, DateTime.UtcNow.AddDays(-1));
            var path = Path.Combine(hotFolder, "Screenshot 2026-12-27 112233.png");
            using (var writer = File.Open(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                var png = new PngBitmapEncoder();
                png.Frames.Add(BitmapFrame.Create(BitmapSource.Create(1, 1, 96, 96, PixelFormats.Bgra32, null,
                    new byte[] { 10, 20, 30, 255 }, 4)));
                png.Save(writer);
                await Task.Delay(350, token);
                Check(swapped.Count == 0, "A capture being written cannot be dragged yet.");
            }
            await Poll(() => swapped.Contains(path) ? path : null, token,
                "The first capture after replacing the watched directory did not arrive.");
            Check(swapped.SequenceEqual([path]) && watcher.WatchError is null,
                "Folder replacement lists only the new, finished PNG at its original path.");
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
        prefs.ScreenshotsInDownloads = false;
        var window = app.OpenWindow(new WindowSession { SpaceId = space.Id, Spaces = [space] }, show: false);
        window.ShowActivated = window.ShowInTaskbar = false;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = window.Top = -30000;
        window.Show();
        try
        {
            var folder = Directory.CreateDirectory(Path.Combine(root, "alternate")).FullName;
            var alternate = Directory.CreateDirectory(Path.Combine(root, "changed")).FullName;
            var old = Path.Combine(folder, "Screenshot (21).png");
            File.WriteAllBytes(old, [1]);
            prefs.ScreenshotFolder = folder + Path.DirectorySeparatorChar;
            app.PreferencesChanged();
            window.ShowSettingsCategory("General");
            await Idle(window, token);
            var settings = VisualChildren(window).OfType<WpfSettings>().Single();
            var search = VisualChildren(settings).OfType<TextBox>().Single(box => AutomationProperties.GetName(box) == "Find a setting");
            search.Text = Screenshots.SettingKey;
            CheckBox? ScreenshotToggle() => VisualChildren(settings).OfType<CheckBox>().SingleOrDefault(box =>
                AutomationProperties.GetName(box) == "Show screenshots in Downloads");
            var toggle = await Poll(ScreenshotToggle, token, "Settings did not find the screenshot switch by its key.");
            Check(!new Preferences().ScreenshotsInDownloads && toggle.IsChecked == false, "Screenshots in Downloads starts unchecked.");
            toggle.IsChecked = true;
            toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Idle(window, token);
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

            await Idle(window, token);
            TextBlock? Status() => VisualChildren(settings).OfType<TextBlock>().SingleOrDefault(label =>
                AutomationProperties.GetAutomationId(label) == "ScreenshotFolderStatus");
            var oldStatus = Status();
            search.Text = "Show screenshots in Downloads";
            await Poll(() => Status() is { } status && status != oldStatus ? status : null, token,
                "Settings did not keep the folder status beside a matching screenshot setting.");
            Directory.Move(alternate, Path.Combine(root, "temporarily gone"));
            await Poll(() => Status() is { IsVisible: true } status && status.Text.Contains(alternate, StringComparison.Ordinal) ? status : null,
                token, "Settings did not report that the watched folder was moved.");
            Directory.CreateDirectory(alternate);
            await Poll(() => Status() is { Visibility: Visibility.Collapsed } status && app.ScreenshotWatchError is null ? status : null,
                token, "Settings did not clear the folder error after the watcher recovered.");

            File.WriteAllBytes(Path.Combine(alternate, "Screenshot (27).png"), [7]);
            toggle = ScreenshotToggle()!;
            toggle.IsChecked = false;
            toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            File.WriteAllBytes(Path.Combine(alternate, "Screenshot (26).png"), [6]);
            await Task.Delay(350, token);
            Check(!prefs.ScreenshotsInDownloads && window.Library.Downloads.Count == 2, "Turning the setting off stops new captures.");
            VisualChildren(settings).OfType<Button>().Single(button =>
                AutomationProperties.GetName(button) == "Use the Windows Screenshots folder").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(prefs.ScreenshotFolder.Length == 0 && app.ScreenshotDownloadsFolder() == Path.Combine(app.DataPath, "screenshots"),
                "Reset restores the default capture folder inside the test directory.");
        }
        finally
        {
            (prefs.ScreenshotsInDownloads, prefs.ScreenshotFolder, prefs.Welcomed) = saved;
            app.PreferencesChanged();
            window.CloseRequested();
        }
    }
}
