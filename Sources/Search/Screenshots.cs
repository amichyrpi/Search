using System.Windows.Threading;

namespace Search.Windows;

internal sealed class Screenshots : IDisposable
{
    internal const string SettingKey = "downloads.screenshots";
    private static readonly string[] CapturePrefixes =
    [
        "Screenshot", "Screen Shot", "Capture d’écran", "Capture d'écran", "Bildschirmfoto", "Bildschirmaufnahme",
        "Captura de pantalla", "Schermafbeelding", "Schermopname", "Istantanea schermo", "Screenshot dello schermo",
        "Skärmavbild", "Skärmbild", "Skjermbilde", "Skærmbillede", "Näyttökuva", "Zrzut ekranu", "Captura de Tela",
        "Captura de ecrã", "Снимок экрана", "スクリーンショット", "屏幕截图", "截屏", "螢幕擷取畫面", "螢幕快照", "스크린샷",
    ];

    private readonly Dispatcher dispatcher;
    private readonly Action<string> add;
    private readonly DateTime startedAt = DateTime.UtcNow;
    private readonly HashSet<string> pending = new(StringComparer.OrdinalIgnoreCase);
    private FileSystemWatcher? watch;
    private FileSystemWatcher? parentWatch;
    private bool disposed;

    internal string Folder { get; }
    internal string? WatchError { get; private set; }
    internal event Action? StatusChanged;

    internal Screenshots(string folder, Dispatcher dispatcher, Action<string> add)
    {
        Folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        this.dispatcher = dispatcher;
        this.add = add;
        StartWatching();
    }

    private void StartWatching()
    {
        StopWatching();
        string? status;
        try
        {
            var parent = Path.GetDirectoryName(Folder);
            while (parent is not null && !Directory.Exists(parent)) parent = Path.GetDirectoryName(parent);
            if (parent is not null) WatchParent(parent);
            if (FolderExists()) WatchFiles();
            status = watch is null ? $"Can't find {Folder}." : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            watch?.Dispose();
            watch = null;
            status = $"Can't watch {Folder}. {error.Message}";
        }
        if (WatchError == status) return;
        WatchError = status;
        StatusChanged?.Invoke();
    }

    private bool FolderExists()
    {
        try { return (File.GetAttributes(Folder) & FileAttributes.Directory) != 0; }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return false; }
    }

    private void WatchParent(string directory)
    {
        var source = new FileSystemWatcher(directory) { NotifyFilter = NotifyFilters.DirectoryName };
        parentWatch = source;
        bool AffectsFolder(string path) => Folder.Equals(path, StringComparison.OrdinalIgnoreCase) ||
            Folder.StartsWith(Path.TrimEndingDirectorySeparator(path) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        void ParentChanged(bool moved = false, bool error = false) => _ = dispatcher.BeginInvoke(() =>
        {
            if (disposed || parentWatch != source) return;
            StartWatching();
            // A replacement may already be in place when the dispatcher handles the
            // old folder leaving. Its Created notification belongs to the retired
            // parent watcher, so collect the first files on this callback too.
            if (!error && watch is { } ready) CatchFirstFiles(ready, moved);
        });
        source.Created += (_, args) => { if (AffectsFolder(args.FullPath)) ParentChanged(); };
        source.Deleted += (_, args) => { if (AffectsFolder(args.FullPath)) ParentChanged(moved: true); };
        source.Renamed += (_, args) =>
        {
            if (AffectsFolder(args.FullPath) || AffectsFolder(args.OldFullPath)) ParentChanged(moved: true);
        };
        source.Error += (_, _) => ParentChanged(error: true);
        try { source.EnableRaisingEvents = true; }
        catch
        {
            source.Dispose();
            parentWatch = null;
            throw;
        }
    }

    private void WatchFiles()
    {
        var source = new FileSystemWatcher(Folder) { NotifyFilter = NotifyFilters.FileName };
        watch = source;
        void Arrived(string path)
        {
            if (!IsScreenshotName(Path.GetFileName(path))) return;
            _ = dispatcher.BeginInvoke(() =>
            {
                if (!disposed && watch == source) _ = RecordWhenReady(source, path);
            });
        }
        source.Created += (_, args) => Arrived(args.FullPath);
        source.Renamed += (_, args) => Arrived(args.FullPath);
        source.Error += (_, _) => _ = dispatcher.BeginInvoke(() =>
        {
            if (disposed || watch != source) return;
            StartWatching();
        });
        source.EnableRaisingEvents = true;
    }

    // The first capture can create its Screenshots folder and finish before the file watcher starts.
    private void CatchFirstFiles(FileSystemWatcher source, bool moved)
    {
        try
        {
            // Compare timestamps from the same volume. NTFS can stamp both the new directory
            // and its first capture a fraction of a tick before the process clock at startup.
            var created = Directory.GetCreationTimeUtc(Folder);
            // File creation times can lag DateTime.UtcNow by one Windows
            // clock tick. Allow that skew for a directory renamed into place,
            // without importing its older screenshots.
            if (moved) created = startedAt.AddMilliseconds(-16);
            foreach (var path in Directory.EnumerateFiles(Folder))
                if (IsScreenshotName(Path.GetFileName(path)) && File.GetCreationTimeUtc(path) >= created)
                    _ = RecordWhenReady(source, path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private async Task RecordWhenReady(FileSystemWatcher source, string path)
    {
        if (!pending.Add(path)) return;
        try
        {
            for (var attempt = 0; attempt < 20; attempt++)
            {
                await Task.Delay(150);
                if (disposed || !ReferenceEquals(watch, source)) return;
                try
                {
                    if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Hidden)) != 0) return;
                    using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                    if (file.Length == 0) continue;
                    add(path);
                    return;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
        }
        finally
        {
            if (ReferenceEquals(watch, source)) pending.Remove(path);
        }
    }

    internal static bool IsScreenshotName(string name)
    {
        if (Path.GetExtension(name).ToLowerInvariant() is not
            (".png" or ".jpg" or ".jpeg" or ".heic" or ".tiff" or ".tif" or ".gif" or ".pdf" or ".bmp")) return false;
        var stem = Path.GetFileNameWithoutExtension(name);
        foreach (var prefix in CapturePrefixes)
        {
            if (!stem.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
            var suffix = stem.AsSpan(prefix.Length);
            if (suffix.IsEmpty || !(char.IsWhiteSpace(suffix[0]) || prefix is "屏幕截图" or "截屏" or "螢幕擷取畫面" or "螢幕快照")) continue;
            suffix = suffix.TrimStart();
            if (suffix.Length >= 5 && suffix[4] == '-' && Digits(suffix[..4])) return true;
            if (suffix.Length >= 3 && suffix[0] == '(' && suffix[^1] == ')' && Digits(suffix[1..^1])) return true;
            // Some Windows capture tools use a bare sequence number.
            if (Digits(suffix)) return true;
        }
        return false;
    }

    private static bool Digits(ReadOnlySpan<char> text) => !text.IsEmpty && text.IndexOfAnyExceptInRange('0', '9') < 0;

    internal static Download Record(string path) =>
        new(Path.GetFileName(path), "", path, "Completed", DateTimeOffset.UtcNow) { IsScreenshot = true };

    private void StopWatching()
    {
        watch?.Dispose();
        watch = null;
        parentWatch?.Dispose();
        parentWatch = null;
        pending.Clear();
    }

    public void Dispose()
    {
        disposed = true;
        StopWatching();
    }
}

internal sealed partial class App
{
    internal string? ScreenshotWatchError => screenshots?.WatchError;
    internal event Action? ScreenshotWatchStatusChanged;

    internal string ScreenshotDownloadsFolder(string? folderOverride = null)
    {
        if (folderOverride is not null && Path.IsPathFullyQualified(folderOverride))
        {
            try
            {
                var folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folderOverride));
                if (!IsTest || IsTestScreenshotFolder(folder)) return folder;
            }
            catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException) { }
        }
        return IsTest ? Path.Combine(DataPath, "screenshots") :
            Path.TrimEndingDirectorySeparator(WindowsFolders.Screenshots);
    }

    private bool IsTestScreenshotFolder(string folder)
    {
        var root = Path.TrimEndingDirectorySeparator(DataPath) + Path.DirectorySeparatorChar;
        if (!folder.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return false;
        for (var directory = new DirectoryInfo(folder); directory != null; directory = directory.Parent)
        {
            FileAttributes attributes;
            try { attributes = File.GetAttributes(directory.FullName); }
            catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { continue; }
            if (attributes.HasFlag(FileAttributes.ReparsePoint)) return false;
        }
        return true;
    }

    private void ConfigureScreenshotDownloads(string? folderOverride = null)
    {
        if (!Prefs.ScreenshotsInDownloads)
        {
            if (screenshots is null) return;
            screenshots.Dispose();
            screenshots = null;
            NotifyScreenshotWatchStatus();
            return;
        }
        var folder = ScreenshotDownloadsFolder(folderOverride);
        if (screenshots is { } current && folder.Equals(current.Folder, StringComparison.OrdinalIgnoreCase)) return;
        screenshots?.Dispose();
        screenshots = new Screenshots(folder, Dispatcher, path =>
        {
            if (front is { PrivateWindow: true } || front?.Active?.Private == true) return;
            var profile = front?.CurrentProfile ?? "Default";
            Loot.Add(Library(profile).Downloads, Screenshots.Record(path));
            Fetches.Refresh(profile);
            Dirty();
        });
        screenshots.StatusChanged += NotifyScreenshotWatchStatus;
        NotifyScreenshotWatchStatus();
    }

    private void NotifyScreenshotWatchStatus() => ScreenshotWatchStatusChanged?.Invoke();
}
