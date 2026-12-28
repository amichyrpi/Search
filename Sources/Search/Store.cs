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
        // Existing profiles that predate a saved placement keep the original top strip.
        if (!preferences.HasTabLayout && (preferences.Welcomed ||
            new[] { "session.json", "windows.json", "pins.json" }.Any(name => File.Exists(Path.Combine(DirectoryPath, name)))))
            preferences.Layout = TabLayout.AcrossTop;
        return preferences;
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
        }
        finally
        {
            if (File.Exists(temp))
                File.Delete(temp);
        }
    }
}
