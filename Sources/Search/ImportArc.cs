using System.Globalization;
using System.Text.Json;

namespace Search.Core;

public static partial class ImportArc
{
    internal const int MaximumSpaces = 200;
    internal const int MaximumTabs = 5000;
    public const int MaximumInput = 32 * 1024 * 1024;
    private static readonly string[] RecencyFiles = ["History", "Bookmarks", "Login Data"];
    private static readonly string[] ChromiumProfileFiles = [.. RecencyFiles, "EncryptedBookmarks2", "Extensions", "Favicons"];

    public static string Symbol(string? emoji, string name, string? arcIcon = null, string? zenIcon = null)
    {
        if (arcIcon != null && ArcIcons.TryGetValue(arcIcon, out var fromArc)) return fromArc;
        if (zenIcon != null && ZenIcons.TryGetValue(zenIcon, out var fromZen)) return fromZen;
        if (emoji != null && EmojiIcons.TryGetValue(emoji.Replace("\ufe0f", ""), out var fromEmoji)) return fromEmoji;
        var terms = System.Text.RegularExpressions.Regex.Split(name.ToLowerInvariant(), @"[^\p{L}\p{N}]+");
        foreach (var (symbol, words) in NameIcons)
            if (words.Any(key => terms.Any(term => term == key || key.Length >= 4 &&
                term.StartsWith(key, StringComparison.Ordinal)))) return symbol;
        return "briefcase";
    }

    public static IReadOnlyList<Workspace> Read(ReadOnlyMemory<byte> data, string? profile = null) =>
        ReadSelection(data, profile).Sidebar.Spaces;

    public sealed record ProfileOption(string Id, string Name);

    public sealed record Selection(ImportSidebars.Sidebar Sidebar, int PinnedCount)
    {
        public int SpaceCount => Sidebar.Spaces.Count;
        public bool HasContent => SpaceCount > 0 || PinnedCount > 0;
        internal IReadOnlyList<FaviconRequest> FaviconRequests { get; init; } = [];
    }

    internal sealed record FaviconRequest(Workspace? Space, string Profile, Uri Page);
    public sealed record CachedFavicon(Workspace? Space, Uri Page, byte[] Bitmap);

    public sealed class Preview
    {
        private readonly byte[] data;
        private readonly IReadOnlyDictionary<string, string> names;
        private readonly IReadOnlyDictionary<string, DirectoryInfo> chromiumProfiles;

        internal Preview(byte[] data, IReadOnlyDictionary<string, string> names, IReadOnlyList<ProfileOption> profiles,
            string? mostRecent, IReadOnlyDictionary<string, DirectoryInfo> chromiumProfiles)
        {
            this.data = data;
            this.names = names;
            this.chromiumProfiles = chromiumProfiles;
            Profiles = profiles;
            MostRecent = mostRecent;
        }

        public IReadOnlyList<ProfileOption> Profiles { get; }
        public string? MostRecent { get; }
        public string? DefaultProfile => MostRecent ?? Profiles.FirstOrDefault(profile => profile.Id == "Default")?.Id ??
            Profiles.FirstOrDefault()?.Id;

        // Read selections from the same file snapshot so the confirmation lands what was previewed.
        public Selection Select(string? profile) => ReadSelection(data, profile, names);

        public IReadOnlyList<CachedFavicon> ReadFavicons(Selection selection)
        {
            if (!OperatingSystem.IsWindows()) return [];
            var requests = selection.FaviconRequests;
            var files = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var profile in requests.Select(item => item.Profile).Distinct(StringComparer.Ordinal))
                if (chromiumProfiles.TryGetValue(profile, out var folder))
                {
                    var path = Path.Combine(folder.FullName, "Favicons");
                    if (File.Exists(path)) files.Add(profile, path);
                }
            var bitmaps = new Dictionary<(string Profile, string Page), byte[]>();
            var budget = 16 << 20;
            foreach (var group in requests.Where(item => files.ContainsKey(item.Profile))
                .DistinctBy(item => (item.Profile, item.Page.AbsoluteUri)).Take(256).GroupBy(item => item.Profile))
            {
                if (budget <= 0) break;
                var pages = group.Select(item => item.Page).ToArray();
                try
                {
                    var entries = ImportFile.WithDatabase(files[group.Key], db => db.Blobs("""
                        SELECT b.image_data FROM icon_mapping m
                        JOIN favicon_bitmaps b ON b.icon_id = m.icon_id
                        WHERE m.page_url = ?1 AND b.width BETWEEN 16 AND 256 AND b.height BETWEEN 1 AND 256
                            AND typeof(b.image_data) = 'blob' AND length(b.image_data) BETWEEN 61 AND 524288
                        ORDER BY b.width DESC, b.height DESC LIMIT 1
                        """, pages.Select(FaviconKeys), budget));
                    for (var index = 0; index < pages.Length; index++)
                        if (entries[index] is { } bitmap)
                        {
                            bitmaps.Add((group.Key, pages[index].AbsoluteUri), bitmap);
                            budget -= bitmap.Length;
                        }
                }
                catch (Exception error) when (ImportFile.Unreadable(error))
                {
                    // A missing, locked or unsupported favicon cache is optional.
                }
            }
            var icons = new List<CachedFavicon>();
            foreach (var (space, profile, page) in requests)
                if (bitmaps.TryGetValue((profile, page.AbsoluteUri), out var bitmap)) icons.Add(new(space, page, bitmap));
            return icons;
        }

        private static (string Exact, string Root) FaviconKeys(Uri page)
        {
            var address = new UriBuilder(page) { Host = page.IdnHost }.Uri;
            return (address.AbsoluteUri, address.GetLeftPart(UriPartial.Authority) + "/");
        }
    }

    public static string? FindWindowsSidebar(string localAppData)
    {
        if (!Path.IsPathFullyQualified(localAppData)) return null;
        const string filename = "StorableSidebar.json";
        var newest = new FileInfo(Path.Combine(localAppData, "Arc", filename));
        try
        {
            var packages = Path.Combine(localAppData, "Packages");
            if (Directory.Exists(packages))
                foreach (var package in Directory.EnumerateDirectories(packages, "TheBrowserCompany.Arc_*").Order(StringComparer.OrdinalIgnoreCase))
                {
                    var candidate = new FileInfo(Path.Combine(package, "LocalCache", "Local", "Arc", filename));
                    if (candidate.Exists && candidate.Length is > 0 and <= MaximumInput &&
                        (!newest.Exists || newest.Length is 0 or > MaximumInput ||
                         candidate.LastWriteTimeUtc > newest.LastWriteTimeUtc))
                        newest = candidate;
                }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // Access to another app's package can be unavailable. The user can choose a file.
        }
        return newest.Exists && newest.Length is > 0 and <= MaximumInput ? newest.FullName : null;
    }

    public static ImportSidebars.Sidebar ReadFile(string path, string? profile = null)
    {
        var full = Path.GetFullPath(path);
        return ReadSelection(ImportFile.Read(full), profile, LocalState(UserDataFor(full)).Names).Sidebar;
    }

    public static Preview PreviewFile(string path)
    {
        var full = Path.GetFullPath(path);
        var data = ImportFile.Read(full);
        using var json = JsonDocument.Parse(data);
        var main = MainContainer(json.RootElement);
        var userData = UserDataFor(full);
        var chromiumProfiles = ChromiumProfiles(userData).Where(folder => folder.Name is not ("Guest Profile" or "System Profile"))
            .ToDictionary(folder => folder.Name, StringComparer.Ordinal);
        var ids = ArcSpaces(main).Select(space => Profile(Get(space, "profile")))
            .Concat(FavoriteContainers(main).Select(container => container.Profile))
            .Concat(chromiumProfiles.Keys)
            .Where(id => id is not ("Guest Profile" or "System Profile"))
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var (names, recent) = LocalState(userData);
        var profiles = ids.Select(id => new ProfileOption(id, names.GetValueOrDefault(id) ??
            (id == userData?.Name ? "Arc" : id))).ToArray();
        var mostRecent = recent.FirstOrDefault(id => ids.Contains(id, StringComparer.Ordinal)) ??
            LastTouchedProfile(ids.Where(chromiumProfiles.ContainsKey).Select(id => chromiumProfiles[id]));
        return new Preview(data, names, profiles, mostRecent, chromiumProfiles);
    }

    private static DirectoryInfo? UserDataFor(string path) =>
        Path.GetFileName(path).Equals("StorableSidebar.json", StringComparison.OrdinalIgnoreCase)
            ? new DirectoryInfo(Path.Combine(Path.GetDirectoryName(path)!, "User Data")) : null;

    private static IReadOnlyList<DirectoryInfo> ChromiumProfiles(DirectoryInfo? userData)
    {
        var profiles = new List<DirectoryInfo>();
        if (userData is not { Exists: true } || userData.Attributes.HasFlag(FileAttributes.ReparsePoint)) return profiles;
        var options = new EnumerationOptions { AttributesToSkip = FileAttributes.Hidden | FileAttributes.ReparsePoint, IgnoreInaccessible = true };
        try
        {
            foreach (var folder in userData.EnumerateDirectories("*", options).Prepend(userData))
                if (ChromiumProfileFiles.Any(name => Path.Exists(Path.Combine(folder.FullName, name)))) profiles.Add(folder);
        }
        catch (Exception error) when (ImportFile.Unreadable(error)) { }
        return profiles.DistinctBy(folder => folder.Name, StringComparer.Ordinal).ToArray();
    }

    private static (Dictionary<string, string> Names, List<string> Recent) LocalState(DirectoryInfo? userData)
    {
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        var recent = new List<string>();
        if (userData != null)
        {
            using var state = ImportFile.OptionalJson(Path.Combine(userData.FullName, "Local State"), 16 << 20);
            var profile = Get(state?.RootElement ?? default, "profile");
            var cache = Get(profile, "info_cache");
            if (cache.ValueKind == JsonValueKind.Object)
                foreach (var item in cache.EnumerateObject())
                    if (Text(item.Value, "name", 60) is { } name) names[item.Name] = name;
            if (Text(profile, "last_used") is { } last) recent.Add(last);
            foreach (var active in Array(Get(profile, "last_active_profiles")))
                if (active.ValueKind == JsonValueKind.String && Named(active.GetString()) is { } id) recent.Add(id);
        }
        return (names, recent);
    }

    private static string? LastTouchedProfile(IEnumerable<DirectoryInfo> folders)
    {
        var latest = DateTime.MinValue;
        string? profile = null;
        foreach (var folder in folders)
            foreach (var file in RecencyFiles)
            {
                try
                {
                    var item = new FileInfo(Path.Combine(folder.FullName, file));
                    if (!item.Exists || item.LastWriteTimeUtc <= latest) continue;
                    latest = item.LastWriteTimeUtc;
                    profile = folder.Name;
                }
                catch (Exception error) when (ImportFile.Unreadable(error)) { }
            }
        return profile;
    }

    private static Selection ReadSelection(ReadOnlyMemory<byte> data, string? wanted,
        IReadOnlyDictionary<string, string>? names = null)
    {
        if (data.Length > MaximumInput) throw new InvalidDataException("This sidebar file is too large.");
        using var json = JsonDocument.Parse(data);
        var main = MainContainer(json.RootElement);
        var items = Index(Array(Get(main, "items")), "id");
        var profiles = new ImportSidebars.Profiles();
        var favorites = new Dictionary<string, List<Tab>>(StringComparer.Ordinal);
        var favoriteProfiles = new Dictionary<Tab, string>(ReferenceEqualityComparer.Instance);
        var faviconRequests = new List<FaviconRequest>();
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var spaces = new List<Workspace>();
        var total = 0;
        foreach (var source in ArcSpaces(main))
        {
            var profile = Profile(Get(source, "profile"));
            if (wanted != null && wanted != profile) continue;
            var workspace = new Workspace { Name = Text(source, "title") ?? "Space",
                Profile = profiles.Get(profile, names?.GetValueOrDefault(profile) ?? profile) };
            var icon = Get(Get(source, "customInfo"), "iconType");
            workspace.Icon = Symbol(Text(icon, "emoji_v2"), workspace.Name, arcIcon: Text(icon, "icon"));
            var pinned = Container(source, "newContainerIDs") ?? Container(source, "containerIDs");
            if (pinned != null) ReadItems(workspace, items, pinned, null, visited, 0, ref total);
            PinTree.Normalize(workspace);
            spaces.Add(workspace);
            foreach (var tab in workspace.Tabs) RequestIcon(workspace, profile, tab);
        }
        var allFavorites = new List<Tab>();
        foreach (var (profile, container) in FavoriteContainers(main))
        {
            if (wanted != null && wanted != profile) continue;
            foreach (var entry in Array(Get(items.GetValueOrDefault(container), "childrenIds")))
            {
                if (total + allFavorites.Count >= MaximumTabs) break;
                if (entry.ValueKind == JsonValueKind.String && entry.GetString() is { } id && visited.Add(id) &&
                    ArcTab(items.GetValueOrDefault(id), pinned: true, favorite: true) is { } pin)
                {
                    var target = profiles.Get(profile, names?.GetValueOrDefault(profile) ?? profile);
                    if (!favorites.TryGetValue(target, out var pins)) favorites[target] = pins = [];
                    pins.Add(pin);
                    allFavorites.Add(pin);
                    favoriteProfiles.Add(pin, profile);
                }
            }
        }
        var pinnedPages = total;
        var usedFavorites = new HashSet<Tab>(ReferenceEqualityComparer.Instance);
        foreach (var workspace in spaces)
        {
            // A space uses its own profile's favorites when it has any, and otherwise uses the selected sidebar's list.
            var pins = favorites.GetValueOrDefault(workspace.Profile) ?? allFavorites;
            var tiles = new List<Tab>();
            foreach (var pin in pins.DistinctBy(tab => tab.Url).Take(MaximumTabs - total))
            {
                usedFavorites.Add(pin);
                RequestIcon(workspace, favoriteProfiles[pin], pin);
                tiles.Add(new Tab { Url = pin.Url, Name = pin.Name, Title = pin.Title, PinHome = pin.Url, PinTitle = pin.Title, Pinned = true });
            }
            workspace.Tabs.InsertRange(0, tiles);
            total += tiles.Count;
        }
        var looseFavorites = spaces.Count == 0 ? allFavorites.DistinctBy(tab => tab.Url).ToArray() : null;
        if (looseFavorites != null)
            foreach (var pin in looseFavorites) RequestIcon(null, favoriteProfiles[pin], pin);
        // A shared favorite appears only once in the preview even when it will land in multiple spaces.
        var pinnedCount = pinnedPages + (looseFavorites?.Length ?? usedFavorites.Count);
        return new Selection(new(spaces, profiles.Names) { LooseFavorites = looseFavorites }, pinnedCount)
        {
            FaviconRequests = faviconRequests
        };

        void RequestIcon(Workspace? space, string profile, Tab tab)
        {
            if (Page(tab.Url) is { } address) faviconRequests.Add(new(space, profile, address));
        }
    }

    private static JsonElement MainContainer(JsonElement root)
    {
        var main = Array(Get(Get(root, "sidebar"), "containers"))
            .FirstOrDefault(container => Get(container, "spaces").ValueKind == JsonValueKind.Array);
        return main.ValueKind == JsonValueKind.Object ? main :
            throw new InvalidDataException("The file doesn't contain an Arc sidebar.");
    }

    private static IEnumerable<JsonElement> ArcSpaces(JsonElement main) =>
        Array(Get(main, "spaces")).Where(value => value.ValueKind == JsonValueKind.Object).Take(MaximumSpaces);

    private static IEnumerable<(string Profile, string Container)> FavoriteContainers(JsonElement main)
    {
        var top = Array(Get(main, "topAppsContainerIDs")).ToArray();
        for (var index = 0; index + 1 < top.Length; index++)
            if (top[index].ValueKind == JsonValueKind.Object && top[index + 1].ValueKind == JsonValueKind.String)
                yield return (Profile(top[index]), top[index + 1].GetString()!);
    }

    private static void ReadItems(Workspace space, Dictionary<string, JsonElement> items, string id, Guid? parent,
        HashSet<string> visited, int depth, ref int count)
    {
        if (depth >= 64 || depth == 0 && !visited.Add(id)) return;
        foreach (var child in Array(Get(items.GetValueOrDefault(id), "childrenIds")))
        {
            if (count >= MaximumTabs) break;
            if (child.ValueKind != JsonValueKind.String || child.GetString() is not { } key || !visited.Add(key) ||
                !items.TryGetValue(key, out var item)) continue;
            if (ArcTab(item, pinned: true, favorite: false) is { } tab)
            {
                tab.GroupId = parent;
                space.Tabs.Add(tab);
                count++;
            }
            else if (Get(Get(item, "data"), "list").ValueKind != JsonValueKind.Undefined)
            {
                var folder = new TabGroup { Name = Text(item, "title") ?? "Folder", ParentId = parent, PinFolder = true };
                var before = count;
                ReadItems(space, items, key, folder.Id, visited, depth + 1, ref count);
                if (before != count) space.Groups.Add(folder);
            }
        }
    }

    private static Tab? ArcTab(JsonElement item, bool pinned, bool favorite)
    {
        var tab = Get(Get(item, "data"), "tab");
        if (Page(Text(tab, "savedURL", 32768)) is not { } url) return null;
        var label = Text(item, "title");
        var saved = Text(tab, "savedTitle");
        var title = saved ?? label ?? url.IdnHost;
        return new Tab { Url = url.AbsoluteUri, Title = title, PinTitle = title, Name = label == saved ? null : label,
            Pinned = pinned, PinHome = pinned ? url.AbsoluteUri : null, PinnedAsRow = pinned && !favorite };
    }

    private static string Profile(JsonElement value)
    {
        var custom = Get(value, "custom");
        return Text(Get(custom, "_0"), "directoryBasename") ?? Text(custom, "directoryBasename") ?? "Default";
    }

    private static string? Container(JsonElement space, string property)
    {
        var entries = Array(Get(space, property)).ToArray();
        for (var index = 0; index + 1 < entries.Length; index++)
        {
            var label = entries[index];
            if (entries[index + 1].ValueKind == JsonValueKind.String && (label.ValueKind == JsonValueKind.String &&
                label.GetString() == "pinned" || Get(label, "pinned").ValueKind != JsonValueKind.Undefined))
                return entries[index + 1].GetString();
        }
        return null;
    }

    internal static Dictionary<string, JsonElement> Index(IEnumerable<JsonElement> items, string key) =>
        items.Take(MaximumTabs * 4).Where(item => Text(item, key) is not null)
            .DistinctBy(item => Text(item, key)).ToDictionary(item => Text(item, key)!, StringComparer.Ordinal);

    internal static JsonElement Get(JsonElement source, string key) =>
        source.ValueKind == JsonValueKind.Object && source.TryGetProperty(key, out var result) ? result : default;

    internal static IEnumerable<JsonElement> Array(JsonElement value) =>
        value.ValueKind == JsonValueKind.Array ? value.EnumerateArray() : [];

    internal static string? Text(JsonElement source, string key, int limit = 300)
    {
        var value = Get(source, key);
        return value.ValueKind == JsonValueKind.String ? Named(value.GetString(), limit) : null;
    }

    internal static string? Named(string? text, int limit = 300)
    {
        if (text == null) return null;
        text = Address.Clean(text).Trim();
        if (text.Length == 0) return null;
        if (text.Length <= limit) return text;
        if (limit > 300) return null;
        var chars = StringInfo.ParseCombiningCharacters(text);
        return chars.Length <= limit ? text : text[..chars[limit]];
    }

    public static Uri? Page(string? input)
    {
        if (input is not { Length: > 0 and <= 32768 } || input.Any(char.IsControl) ||
            !Uri.TryCreate(input, UriKind.Absolute, out var url) || url.Scheme is not ("http" or "https") || url.Host.Length == 0)
            return null;
        // Uri defers internationalised hostname validation until IdnHost is first accessed.
        try { return url.IdnHost.Length == 0 ? null : Address.WithoutCredentials(url); }
        catch (UriFormatException) { return null; }
    }
}
