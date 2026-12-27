using System.Text.Json;
using System.Text.Json.Serialization;

namespace Search.Core;

public sealed class Store(string directory)
{
    public string DirectoryPath { get; } = Path.GetFullPath(directory);
    public string? ReadWarning { get; private set; }
    private readonly HashSet<string> recoveredLibraries = new(StringComparer.OrdinalIgnoreCase);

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
                if (recovered is Library) recoveredLibraries.Add(path);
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
            if (!keepBackup)
                File.Delete(path + ".bak");
            // After recovering a profile, rotating its corrupt primary over the
            // only readable backup would make the next recovery lose history.
            if (File.Exists(path))
                File.Replace(temp, path, keepBackup && !recoveredLibraries.Contains(path) ? path + ".bak" : null);
            else
                File.Move(temp, path);
            recoveredLibraries.Remove(path);
        }
        finally
        {
            if (File.Exists(temp))
                File.Delete(temp);
        }
    }
}
