using System.Text.Json;
using System.Text.Json.Serialization;

namespace Search.Core;

public sealed class Store(string directory)
{
    public string DirectoryPath { get; } = Path.GetFullPath(directory);
    public string? ReadWarning { get; private set; }
    private readonly HashSet<string> recoveredFiles = new(StringComparer.OrdinalIgnoreCase);

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public Preferences ReadPreferences()
    {
        var preferences = Read("preferences", Preferences.FreshInstall);
        appearanceVersion = PreferencesVersion();
        // Existing profiles that predate a saved placement keep the original top strip.
        if (!preferences.HasTabLayout && (preferences.Welcomed ||
            new[] { "session.json", "windows.json", "pins.json" }.Any(name => File.Exists(Path.Combine(DirectoryPath, name)))))
            preferences.Layout = TabLayout.AcrossTop;
        return preferences;
    }

    private (DateTime Time, long Size)? appearanceVersion;

    private (DateTime, long)? PreferencesVersion()
    {
        try
        {
            var file = new FileInfo(Path.Combine(DirectoryPath, "preferences.json"));
            if (file.Exists && (file.Attributes & FileAttributes.ReparsePoint) == 0)
                return (file.LastWriteTimeUtc, file.Length);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        return null;
    }

    // On activation follow only appearance changes. Do not deserialize the
    // complete preferences object or reconfigure security settings on a live
    // page. A newer build's unfamiliar values must leave each choice alone.
    internal bool FollowAppearance(Preferences prefs)
    {
        if (PreferencesVersion() is not { } version || version == appearanceVersion ||
            version.Item2 is <= 0 or > 4 * 1024 * 1024) return false;
        try
        {
            using var stream = File.OpenRead(Path.Combine(DirectoryPath, "preferences.json"));
            using var document = JsonDocument.Parse(stream);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;
            var defaults = Preferences.FreshInstall();
            var changed = false;
            void Take<T>(string key, T current, T fallback, Action<T> assign) where T : struct
            {
                var next = fallback;
                if (root.TryGetProperty(key, out var item))
                {
                    if (typeof(T).IsEnum && item.ValueKind != JsonValueKind.String) return;
                    try { next = item.Deserialize<T>(Options); }
                    catch (JsonException) { return; }
                    if (typeof(T).IsEnum && !Enum.IsDefined(typeof(T), next)) return;
                    if (next is double width && (!double.IsFinite(width) || width < Metrics.sideMin || width > Metrics.sideMax)) return;
                }
                if (current.Equals(next)) return;
                assign(next);
                changed = true;
            }
            Take(nameof(prefs.Look), prefs.Look, defaults.Look, value => prefs.Look = value);
            Take(nameof(prefs.Layout), prefs.Layout, defaults.Layout, value => prefs.Layout = value);
            Take(nameof(prefs.Sidebar), prefs.Sidebar, defaults.Sidebar, value => prefs.Sidebar = value);
            Take(nameof(prefs.SidebarOnRight), prefs.SidebarOnRight, defaults.SidebarOnRight, value => prefs.SidebarOnRight = value);
            Take(nameof(prefs.SidebarWidth), prefs.SidebarWidth, defaults.SidebarWidth, value => prefs.SidebarWidth = value);
            Take(nameof(prefs.RoomyTabs), prefs.RoomyTabs, defaults.RoomyTabs, value => prefs.RoomyTabs = value);
            Take(nameof(prefs.RoomySquares), prefs.RoomySquares, defaults.RoomySquares, value => prefs.RoomySquares = value);
            Take(nameof(prefs.NavigationOnLeft), prefs.NavigationOnLeft, defaults.NavigationOnLeft, value => prefs.NavigationOnLeft = value);
            Take(nameof(prefs.InstantMotion), prefs.InstantMotion, defaults.InstantMotion, value => prefs.InstantMotion = value);
            Take(nameof(prefs.PageCard), prefs.PageCard, defaults.PageCard, value => prefs.PageCard = value);
            Take(nameof(prefs.ShowBookmarksBar), prefs.ShowBookmarksBar, defaults.ShowBookmarksBar, value => prefs.ShowBookmarksBar = value);
            Take("tabs.shortcuts", prefs.ShowsTabShortcuts, defaults.ShowsTabShortcuts, value => prefs.ShowsTabShortcuts = value);
            appearanceVersion = version;
            return changed;
        }
        catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException) { return false; }
    }

    public T Read<T>(string name, Func<T> fallback)
    {
        var path = Path.Combine(DirectoryPath, name + ".json");
        try
        {
            using var stream = File.OpenRead(path);
            return JsonSerializer.Deserialize<T>(stream, Options) ?? fallback();
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
        catch (JsonException)
        {
            ReadWarning = $"Search recovered from an unreadable {name} file.";
            try
            {
                using var stream = File.OpenRead(path + ".bak");
                var recovered = JsonSerializer.Deserialize<T>(stream, Options);
                if (recovered is not null) recoveredFiles.Add(path);
                return recovered ?? fallback();
            }
            catch (Exception error) when (error is JsonException or IOException) { }
        }

        return fallback();
    }

    public T ReadBackup<T>(string name, Func<T> fallback)
    {
        try
        {
            using var stream = File.OpenRead(Path.Combine(DirectoryPath, name + ".json.bak"));
            return JsonSerializer.Deserialize<T>(stream, Options) ?? fallback();
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException or JsonException)
        {
            return fallback();
        }
    }

    internal void PurgeRecoveryFiles(string name)
    {
        if (!Directory.Exists(DirectoryPath)) return;
        var prefix = name + ".json.";
        var cutoff = DateTime.UtcNow.AddMinutes(-1);
        // Only clean Store.Write's temporary files for this specific record.
        // Another process may still be writing a fresh one.
        foreach (var file in new DirectoryInfo(DirectoryPath).EnumerateFiles("*.tmp"))
        {
            if (file.Name.Length != prefix.Length + 32 + 4 ||
                !file.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
                !file.Name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) ||
                !Guid.TryParseExact(file.Name.AsSpan(prefix.Length, 32), "N", out _) ||
                (file.Attributes & FileAttributes.ReparsePoint) != 0 || file.LastWriteTimeUtc >= cutoff) continue;
            try { file.Delete(); }
            // An exclusive writer can still be active after the cutoff on slow disks.
            catch (IOException error) when ((error.HResult & 0xffff) is 32 or 33) { }
        }
        File.Delete(Path.Combine(DirectoryPath, name + ".json.bak"));
    }

    public void Write<T>(string name, T value, bool keepBackup = true)
    {
        Directory.CreateDirectory(DirectoryPath);
        var path = Path.Combine(DirectoryPath, name + ".json");
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = File.Open(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, value, Options);
                stream.Flush(flushToDisk: true);
            }
            if (!keepBackup) PurgeRecoveryFiles(name);
            // After recovering a file, rotating its corrupt primary over the
            // only readable backup would make the next recovery lose history.
            if (File.Exists(path))
                File.Replace(temp, path, keepBackup && !recoveredFiles.Contains(path) ? path + ".bak" : null);
            else
                File.Move(temp, path);
            recoveredFiles.Remove(path);
            if (name == "preferences") appearanceVersion = PreferencesVersion();
        }
        finally
        {
            if (File.Exists(temp))
                File.Delete(temp);
        }
    }
}
