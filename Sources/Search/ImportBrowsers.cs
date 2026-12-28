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
        var sources = new List<Source>();
        void Find(string name, string home, bool gecko, params string[] folders)
        {
            if (!Path.IsPathFullyQualified(home)) return;
            var matches = folders.Select(folder => Path.Combine(home, folder))
                .Where(root => ImportFile.Regular(root, directory: true))
                .Select(root => InFolder(name, root, gecko)).OfType<Source>().ToArray();
            if (matches.Length == 0) return;
            var profiles = matches.SelectMany(match => match.Profiles)
                .DistinctBy(profile => profile.Folder, StringComparer.OrdinalIgnoreCase).ToArray();
            sources.Add(new(name, profiles, matches[0].MostRecent));
        }

        Find("Edge", local, false, "Microsoft/Edge/User Data");
        Find("Chrome", local, false, "Google/Chrome/User Data");
        Find("Chrome Beta", local, false, "Google/Chrome Beta/User Data");
        Find("Chrome Dev", local, false, "Google/Chrome Dev/User Data");
        Find("Chrome Canary", local, false, "Google/Chrome SxS/User Data");
        Find("Brave", local, false, "BraveSoftware/Brave-Browser/User Data");
        Find("Vivaldi", local, false, "Vivaldi/User Data");
        Find("Chromium", local, false, "Chromium/User Data");
        Find("Arc", local, false, "Packages/TheBrowserCompany.Arc_ttt1ap7aakyb4/LocalCache/Local/Arc/User Data");
        Find("Opera", roaming, false, "Opera Software/Opera Stable");
        Find("Opera GX", roaming, false, "Opera Software/Opera GX Stable");
        // Accept both Windows User Data roots and directly copied profiles.
        Find("Naver Whale", local, false, "Naver/Whale/User Data", "Naver/Whale");
        Find("Thorium", local, false, "Thorium/User Data", "Thorium");
        Find("Island", local, false, "Island/User Data", "Island");
        Find("Yandex", local, false, "Yandex/YandexBrowser/User Data", "Yandex/YandexBrowser");
        Find("ChatGPT Atlas", local, false, "com.openai.atlas/browser-data/host");
        Find("Firefox", roaming, true, "Mozilla/Firefox/Profiles", "Mozilla/Firefox");
        Find("LibreWolf", roaming, true, "LibreWolf/Profiles", "LibreWolf");
        Find("Floorp", roaming, true, "Floorp/Profiles", "Floorp");
        Find("Waterfox", roaming, true, "Waterfox/Profiles", "Waterfox");
        Find("Mullvad Browser", roaming, true, "MullvadBrowser/Profiles", "MullvadBrowser");

        var zen = ImportZen.Discover(roaming);
        var profiles = zen.Profiles.Select(profile => new Profile(profile.Name, profile.Folder,
                profile.Places, profile.Places, ImportZen.Stores(profile.Folder).Any(), false) { IsGecko = true })
            .Where(profile => profile.Bookmarks != null || profile.HasSession).ToArray();
        if (profiles.Length > 0)
            sources.Add(new("Zen", profiles, profiles.FirstOrDefault(profile =>
                profile.Folder == zen.MostRecent?.Folder) ?? profiles[0]));
        sources.AddRange(ImportWebKit.Discover(local, roaming));
        return sources;
    }

    public sealed record FolderDiscovery(Source? Source, Exception? Error)
    {
        public string? Message => (Source, Error) switch
        {
            (null, null) => "No browser profile was found in this folder.",
            (_, null) => null,
            (not null, _) => "Some profiles could not be read. Check folder access to include all of them.",
            (_, DirectoryNotFoundException or FileNotFoundException) => "The browser data folder was not found.",
            (_, UnauthorizedAccessException) => "Windows has not allowed Search to read this folder. Check access and choose it again.",
            _ => "Search could not read this folder. Choose a local browser folder without symbolic links."
        };
    }

    public static Source? InFolder(string name, string root, bool gecko = false) =>
        DiscoverFolder(name, root, gecko).Source;

    public static FolderDiscovery DiscoverFolder(string name, string root, bool gecko = false) =>
        DiscoverFolder(name, root, gecko, static (directory, options) =>
            directory.EnumerateFileSystemInfos("*", options));

    internal static FolderDiscovery DiscoverFolder(string name, string root, bool gecko,
        Func<DirectoryInfo, EnumerationOptions, IEnumerable<FileSystemInfo>> entries)
    {
        try
        {
            if (!Path.IsPathFullyQualified(root))
                return new(null, new InvalidDataException("Choose a local profile folder."));
            root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
            if (OperatingSystem.IsWindows() && (root.StartsWith(@"\\", StringComparison.Ordinal) || root.AsSpan(2).Contains(':')))
                return new(null, new InvalidDataException("Choose a local profile folder."));
            if (!ImportFile.Regular(root, directory: true))
            {
                // Exists suppresses both missing and access-denied errors.
                _ = File.GetAttributes(root);
                return new(null, new InvalidDataException("The selected folder is redirected or unavailable."));
            }
            using var state = gecko ? null : ImportFile.OptionalJson(Path.Combine(root, "Local State"), ImportFile.SessionLimit);
            var profileState = Get(state?.RootElement ?? default, "profile");
            var names = Get(profileState, "info_cache");
            var recent = Array(Get(profileState, "last_active_profiles"))
                .Where(value => value.ValueKind == JsonValueKind.String).Select(value => value.GetString())
                .Prepend(Text(profileState, "last_used")).OfType<string>();
            var options = new EnumerationOptions
            {
                IgnoreInaccessible = false, AttributesToSkip = FileAttributes.Hidden | FileAttributes.ReparsePoint
            };
            var profiles = new List<Profile>();
            Exception? failure = null;
            try
            {
                AddProfile(root);
                foreach (var folder in entries(new DirectoryInfo(root), options).OfType<DirectoryInfo>())
                    AddProfile(folder.FullName);
            }
            catch (Exception error) when (ImportFile.Unreadable(error)) { failure ??= error; }
            if (profiles.Count == 0) return new(null, failure);
            profiles.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Id, b.Id));
            var primary = recent.Join(profiles, id => id, profile => profile.Id, (_, profile) => profile,
                StringComparer.OrdinalIgnoreCase).FirstOrDefault() ??
                profiles.Find(profile => profile.Id.Equals("Default", StringComparison.OrdinalIgnoreCase)) ?? profiles[0];
            return new(new(name, profiles, primary), failure);

            void AddProfile(string folder)
            {
                var id = Path.GetFileName(folder);
                if (id.Equals("Guest Profile", StringComparison.OrdinalIgnoreCase) ||
                    id.Equals("System Profile", StringComparison.OrdinalIgnoreCase)) return;
                try
                {
                    if (!ImportFile.Regular(folder, directory: true))
                    {
                        _ = File.GetAttributes(folder);
                        return;
                    }
                    // Windows can allow known files but deny listing their parent.
                    // Keep the first error and continue probing these exact names.
                    if (folder != root)
                    {
                        try { _ = entries(new DirectoryInfo(folder), options).Any(); }
                        catch (Exception error) when (ImportFile.Unreadable(error)) { failure ??= error; }
                    }
                    var bookmarks = FileIn(folder, gecko ? "places.sqlite" : "Bookmarks");
                    var history = gecko ? bookmarks : FileIn(folder, "History");
                    var session = gecko ? ImportZen.Stores(folder).Any() : ImportSession.HasFile(folder);
                    var extensions = !gecko && ImportFile.Regular(Path.Combine(folder, "Extensions"), directory: true);
                    if (bookmarks == null && history == null && !session && !extensions) return;
                    profiles.Add(new(Text(Get(names, id), "name", 60) ?? id, folder, bookmarks, history, session, extensions) { IsGecko = gecko });
                }
                catch (Exception error) when (ImportFile.Unreadable(error)) { failure ??= error; }
            }
        }
        catch (Exception error) when (ImportFile.Unreadable(error)) { return new(null, error); }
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
