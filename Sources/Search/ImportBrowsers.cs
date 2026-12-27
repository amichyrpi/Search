using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using static Search.Core.ImportArc;

namespace Search.Core;

public static class ImportBrowsers
{
    public sealed record Profile(string Name, string Folder, string? Bookmarks, string? History, bool HasSession, bool HasExtensions)
    {
        public string Id => Path.GetFileName(Folder);
        internal string BookmarkSourceKey
        {
            get
            {
                var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Folder));
                return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path)));
            }
        }
        internal bool IsGecko { get; init; }
        internal string? WebKitBookmarks { get; init; }
        public ImportSession.Snapshot ReadSession(int limit = ImportSession.Limit) => IsGecko
            ? ImportGeckoTabs.ReadFirefox(Folder, Math.Clamp(limit, 0, ImportSession.Limit))
            : ImportSession.ReadProfile(Folder, Math.Clamp(limit, 0, ImportSession.Limit));

        public BookmarkRead ReadBookmarks()
        {
            try
            {
                if (!ImportFile.Regular(Folder, directory: true))
                    throw new InvalidDataException("This profile is missing or redirected.");
                var path = Path.Combine(Folder, WebKitBookmarks ?? (IsGecko ? "places.sqlite" : "Bookmarks"));
                var encrypted = WebKitBookmarks == null && !IsGecko && Exists(Path.Combine(Folder, "EncryptedBookmarks2"));
                if (Bookmarks == null && !Exists(path))
                    return new(this, null, encrypted ? "This profile has encrypted bookmarks." : null);
                var (nodes, complete) = ImportFile.ReadBrowserBookmarks(path);
                return new(this, nodes, encrypted ? "This profile has encrypted bookmarks." :
                    complete ? null : "The bookmark file could only be read in part.");
            }
            catch (Exception error) when (ImportFile.Unreadable(error))
            {
                return new(this, null, error.Message);
            }

            static bool Exists(string path)
            {
                try { _ = File.GetAttributes(path); return true; }
                catch (FileNotFoundException) { return false; }
            }
        }
    }

    public sealed record BookmarkRead(Profile Profile, IReadOnlyList<BookmarkNode>? Nodes, string? Error);

    public sealed record Source(string Name, IReadOnlyList<Profile> Profiles, Profile MostRecent)
    {
        public IReadOnlyList<Profile> Select(Profile? profile) => profile == null ? Profiles :
            Profiles.Contains(profile) ? [profile] : [];
    }

    public static IReadOnlyList<Source> Discover(string local, string roaming)
    {
        var known = new (string Name, string Home, string Folder, bool Gecko)[]
        {
            ("Edge", local, @"Microsoft\Edge\User Data", false),
            ("Chrome", local, @"Google\Chrome\User Data", false),
            ("Chrome Beta", local, @"Google\Chrome Beta\User Data", false),
            ("Chrome Dev", local, @"Google\Chrome Dev\User Data", false),
            ("Chrome Canary", local, @"Google\Chrome SxS\User Data", false),
            ("Brave", local, @"BraveSoftware\Brave-Browser\User Data", false),
            ("Vivaldi", local, @"Vivaldi\User Data", false),
            ("Chromium", local, @"Chromium\User Data", false),
            ("Arc", local, @"Packages\TheBrowserCompany.Arc_ttt1ap7aakyb4\LocalCache\Local\Arc\User Data", false),
            ("Opera", roaming, @"Opera Software\Opera Stable", false),
            ("Opera GX", roaming, @"Opera Software\Opera GX Stable", false),
            ("Firefox", roaming, @"Mozilla\Firefox\Profiles", true)
        };
        var sources = new List<Source>();
        foreach (var (name, home, folder, gecko) in known)
            if (Path.IsPathFullyQualified(home) && InFolder(name, Path.Combine(home, folder), gecko) is { } source)
                sources.Add(source);

        var zen = ImportZen.Discover(roaming);
        var profiles = zen.Profiles.Where(profile => profile.Places != null)
            .Select(profile => new Profile(profile.Name, profile.Folder, profile.Places, profile.Places, false, false)
                { IsGecko = true }).ToArray();
        if (profiles.Length > 0) sources.Add(new("Zen", profiles, profiles[0]));
        sources.AddRange(ImportWebKit.Discover(local, roaming));
        return sources;
    }

    public static Source? InFolder(string name, string root, bool gecko = false)
    {
        try
        {
            if (!Path.IsPathFullyQualified(root) || !ImportFile.Regular(root, directory: true)) return null;
            root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
            using var state = gecko ? null : ImportFile.OptionalJson(Path.Combine(root, "Local State"), ImportFile.SessionLimit);
            var profileState = Get(state?.RootElement ?? default, "profile");
            var names = Get(profileState, "info_cache");
            var recent = Array(Get(profileState, "last_active_profiles"))
                .Where(value => value.ValueKind == JsonValueKind.String).Select(value => value.GetString())
                .Prepend(Text(profileState, "last_used")).OfType<string>();
            var options = new EnumerationOptions
            {
                IgnoreInaccessible = true, AttributesToSkip = FileAttributes.Hidden | FileAttributes.ReparsePoint
            };
            var profiles = new List<Profile>();
            foreach (var folder in Directory.EnumerateDirectories(root, "*", options).Prepend(root))
            {
                if (!ImportFile.Regular(folder, directory: true) ||
                    Path.GetFileName(folder) is "Guest Profile" or "System Profile") continue;
                var places = FileIn(folder, "places.sqlite");
                var bookmarks = gecko ? places : FileIn(folder, "Bookmarks");
                var history = gecko ? places : FileIn(folder, "History");
                var session = gecko ? ImportZen.Stores(folder).Any() : ImportSession.HasFile(folder);
                var extensions = !gecko && ImportFile.Regular(Path.Combine(folder, "Extensions"), directory: true);
                if (bookmarks == null && history == null && !session && !extensions) continue;
                var id = Path.GetFileName(folder);
                profiles.Add(new(Text(Get(names, id), "name", 60) ?? id, folder, bookmarks, history, session, extensions) { IsGecko = gecko });
            }
            if (profiles.Count == 0) return null;
            profiles.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Id, b.Id));
            var primary = recent.Join(profiles, id => id, profile => profile.Id, (_, profile) => profile,
                StringComparer.OrdinalIgnoreCase).FirstOrDefault() ??
                profiles.Find(profile => profile.Id.Equals("Default", StringComparison.OrdinalIgnoreCase)) ?? profiles[0];
            return new(name, profiles, primary);
        }
        catch (Exception error) when (ImportFile.Unreadable(error)) { return null; }
    }

    private static string? FileIn(string folder, string name)
    {
        var path = Path.Combine(folder, name);
        return ImportFile.Regular(path) ? path : null;
    }

    public static IReadOnlyList<string> ExtensionIds(Profile profile)
    {
        if (!profile.HasExtensions || !ImportFile.Regular(profile.Folder, directory: true)) return [];
        var settings = new Dictionary<string, Dictionary<string, JsonElement>>(StringComparer.Ordinal);
        foreach (var name in new[] { "Preferences", "Secure Preferences" })
        {
            using var document = ImportFile.OptionalJson(Path.Combine(profile.Folder, name), ImportFile.SessionLimit);
            var entries = Get(Get(document?.RootElement ?? default, "extensions"), "settings");
            if (entries.ValueKind != JsonValueKind.Object) continue;
            foreach (var item in entries.EnumerateObject())
            {
                if (item.Value.ValueKind != JsonValueKind.Object || !StoreId(item.Name)) continue;
                if (!settings.TryGetValue(item.Name, out var fields)) settings[item.Name] = fields = new(StringComparer.Ordinal);
                foreach (var property in item.Value.EnumerateObject())
                    if (!fields.ContainsKey(property.Name)) fields.Add(property.Name, property.Value.Clone());
            }
        }
        if (settings.Count > 0)
            return settings.Where(pair => FromStore(pair.Value)).Select(pair => pair.Key).Order(StringComparer.Ordinal).ToArray();

        // A directory name alone cannot identify the store or distinguish an unpacked extension.
        return [];

        static bool StoreId(string id) => id.Length == 32 && id.All(ch => ch is >= 'a' and <= 'p');
        static bool FromStore(Dictionary<string, JsonElement> fields)
        {
            var location = fields.GetValueOrDefault("location");
            bool Flag(string name) => fields.GetValueOrDefault(name).ValueKind == JsonValueKind.True;
            if ((!Flag("from_webstore") && (location.ValueKind != JsonValueKind.Number ||
                !location.TryGetInt32(out var value) || value != 1)) ||
                Flag("was_installed_by_default") || Flag("was_installed_by_oem")) return false;
            var manifest = fields.GetValueOrDefault("manifest");
            if (Get(manifest, "theme").ValueKind != JsonValueKind.Undefined) return false;
            var update = Text(manifest, "update_url");
            return update == null || Uri.TryCreate(update, UriKind.Absolute, out var address) &&
                (address.IdnHost == "google.com" || address.IdnHost.EndsWith(".google.com", StringComparison.Ordinal));
        }
    }
}
