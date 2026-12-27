using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using static Search.Core.ImportArc;
using static Search.Core.ImportGeckoTabs;

namespace Search.Core;

public static partial class ImportZen
{
    private const int UnpackedLimit = 160 * 1024 * 1024;

    public sealed record Profile(string Folder, string Name, string? Places);
    public sealed record Discovery(IReadOnlyList<Profile> Profiles, Profile? MostRecent);
    public sealed record OpenTab(string? SpaceName, Tab Tab, TabGroup? Group);
    public sealed record Preview(IReadOnlyList<Workspace> Spaces, IReadOnlyList<Tab> Essentials, IReadOnlyList<OpenTab> OpenTabs)
    {
        public int PinnedCount => Spaces.Sum(space => space.Tabs.Count(tab => tab.Pinned)) + Essentials.Count;
    }

    public static Discovery Discover(string roaming)
    {
        if (!Path.IsPathFullyQualified(roaming)) return new([], null);
        var root = Path.Combine(roaming, "zen");
        var profilesRoot = Path.Combine(root, "Profiles");
        if (!ImportFile.Regular(root, directory: true)) return new([], null);
        var info = ProfileIni(root, profilesRoot);
        var found = new Dictionary<string, (Profile Profile, DateTime Seen)>(StringComparer.OrdinalIgnoreCase);
        Find(root);
        Find(profilesRoot);
        var choices = found.Values.OrderByDescending(item => item.Seen)
            .ThenBy(item => item.Profile.Folder, StringComparer.OrdinalIgnoreCase).Select(item => item.Profile).ToArray();
        var recent = info.Recent.Select(id => found.Values.FirstOrDefault(item =>
            Path.GetFileName(item.Profile.Folder).Equals(id, StringComparison.OrdinalIgnoreCase)).Profile)
            .FirstOrDefault(profile => profile != null) ?? choices.FirstOrDefault();
        return new(choices, recent);

        void Find(string parent)
        {
            if (!ImportFile.Regular(parent, directory: true)) return;
            try
            {
                var options = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.Hidden | FileAttributes.ReparsePoint };
                foreach (var folder in Directory.EnumerateDirectories(parent, "*", options).Prepend(parent))
                {
                    if (found.ContainsKey(folder) || !ImportFile.Regular(folder, directory: true)) continue;
                    string? places = Path.Combine(folder, "places.sqlite");
                    if (!ImportFile.Regular(places)) places = null;
                    var files = Sessions(folder).Concat(Stores(folder)).Where(path => ImportFile.Regular(path)).ToList();
                    if (places == null && files.Count == 0) continue;
                    var id = Path.GetFileName(folder);
                    var profile = new Profile(folder, info.Names.GetValueOrDefault(id) ?? id, places);
                    var seen = places == null ? files.Max(File.GetLastWriteTimeUtc) : File.GetLastWriteTimeUtc(places);
                    found.Add(folder, (profile, seen));
                }
            }
            catch (Exception error) when (ImportFile.Unreadable(error)) { }
        }
    }

    private static (Dictionary<string, string> Names, IEnumerable<string> Recent) ProfileIni(params string[] roots)
    {
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var installs = new List<string>();
        var defaults = new List<string>();
        foreach (var root in roots)
        {
            var path = Path.Combine(root, "profiles.ini");
            if (!ImportFile.Regular(path)) continue;
            try
            {
                var section = "";
                var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var raw in Encoding.UTF8.GetString(ImportFile.Read(path, 1 << 20)).TrimStart('\ufeff').Split('\n'))
                {
                    var line = raw.Trim();
                    if (line.StartsWith('[') && line.EndsWith(']'))
                    {
                        SaveSection();
                        section = line[1..^1];
                    }
                    else if (line.Length > 0 && line[0] is not ('#' or ';') && line.IndexOf('=') is > 0 and var equals)
                        fields[line[..equals].Trim()] = line[(equals + 1)..].Trim();
                }
                SaveSection();

                void SaveSection()
                {
                    static string Id(string path) => path.Replace('\\', '/').TrimEnd('/').Split('/')[^1];
                    if (section.StartsWith("Install", StringComparison.OrdinalIgnoreCase) && fields.TryGetValue("Default", out var install))
                        installs.Add(Id(install));
                    else if (section.StartsWith("Profile", StringComparison.OrdinalIgnoreCase) && fields.TryGetValue("Path", out var folder))
                    {
                        var id = Id(folder);
                        if (Named(fields.GetValueOrDefault("Name"), 60) is { } name) names.TryAdd(id, name);
                        if (fields.GetValueOrDefault("Default") == "1") defaults.Add(id);
                    }
                    fields.Clear();
                }
            }
            catch (Exception error) when (ImportFile.Unreadable(error)) { }
        }
        return (names, installs.Concat(defaults));
    }

    public static IReadOnlyList<Workspace> Read(ReadOnlyMemory<byte> file)
    {
        using var session = Parse(file);
        return ReadSession(session.RootElement).Finish();
    }

    private static JsonDocument Parse(ReadOnlyMemory<byte> file)
    {
        if (file.Length > ImportFile.SessionLimit) throw new InvalidDataException("This session file is too large.");
        return JsonDocument.Parse(file.Span.StartsWith("mozLz40\0"u8) ? Decode(file.Span) : file);
    }

    internal static JsonDocument? OptionalSession(string path)
    {
        try { return File.Exists(path) ? Parse(ImportFile.Read(path, ImportFile.SessionLimit)) : null; }
        catch (Exception error) when (ImportFile.Unreadable(error)) { return null; }
    }

    private static ImportGeckoTabs ReadSession(JsonElement session, JsonElement legacy = default, Workspace? unmatched = null)
    {
        var result = new ImportGeckoTabs();
        result.AddSpaces(Get(session, "spaces"));
        if (Get(session, "windows").ValueKind == JsonValueKind.Array || Get(session, "_closedWindows").ValueKind == JsonValueKind.Array)
        {
            var windows = Windows(session);
            foreach (var window in CurrentWindows(session)) result.AddSpaces(Get(window, "spaces"));
            if (result.SpaceCount == 0)
                foreach (var window in windows) result.AddSpaces(Get(window, "spaces"));
            if (result.SpaceCount == 0) result.AddSpaces(Get(legacy, "workspaces"));
            foreach (var window in windows) result.AddWindow(window, unmatched: unmatched);
        }
        else result.AddWindow(session, unmatched: unmatched);
        return result;
    }

    private static IEnumerable<string> Sessions(string root)
    {
        yield return Path.Combine(root, "zen-sessions.jsonlz4");
        var backups = Path.Combine(root, "zen-sessions-backup");
        if (!ImportFile.Regular(backups, directory: true)) yield break;
        yield return Path.Combine(backups, "clean.jsonlz4");
        yield return Path.Combine(backups, "recovery.baklz4");
        foreach (var path in Directory.EnumerateFiles(backups, "zen-sessions-*.jsonlz4")
            .OrderDescending(StringComparer.Ordinal).Take(5)) yield return path;
    }

    internal static IEnumerable<string> Stores(string root) =>
        new[] { "sessionstore-backups/recovery.jsonlz4", "sessionstore.jsonlz4", "sessionstore-backups/recovery.baklz4" }
            .Select(name => Path.Combine(root, name)).Where(path => ImportFile.Regular(path)).OrderByDescending(File.GetLastWriteTimeUtc);

    /// <summary>A profile's live sidebar, clean copy, five most recent backups, places tables or original session.</summary>
    public static IReadOnlyList<Workspace> ReadProfile(string folder) => ReadProfile(folder, unmatched: null).Finish();

    private static ImportGeckoTabs ReadProfile(string folder, Workspace? unmatched)
    {
        var root = Path.GetFullPath(folder);
        if (!ImportFile.Regular(root, directory: true)) throw new InvalidDataException("Select a local Zen profile folder.");
        ImportGeckoTabs? result = null;
        foreach (var path in Sessions(root))
        {
            using var file = OptionalSession(path);
            if (file == null) continue;
            var parsed = ReadSession(file.RootElement, unmatched: unmatched);
            if (parsed.SpaceCount == 0) continue;
            result = parsed;
            break;
        }
        var database = Path.Combine(root, "places.sqlite");
        if (result == null && OperatingSystem.IsWindows() && File.Exists(database))
        {
            try { result = ImportFile.WithDatabase(database, FromPlaces); }
            catch (Exception error) when (ImportFile.Unreadable(error)) { }
        }
        if (result == null || result.OpenCount == 0)
        {
            using var workspaces = result == null ? ImportFile.OptionalJson(Path.Combine(root, "zen-workspaces.json")) : null;
            foreach (var path in Stores(root))
            {
                using var store = OptionalSession(path);
                if (store == null) continue;
                if (result == null)
                {
                    var parsed = ReadSession(store.RootElement, workspaces?.RootElement ?? default, unmatched);
                    if (parsed.SpaceCount == 0 && parsed.OpenCount == 0) continue;
                    result = parsed;
                }
                else foreach (var window in Windows(store.RootElement)) result.AddWindow(window, pins: false, unmatched: unmatched);
                break;
            }
        }
        return result ?? new ImportGeckoTabs();
    }

    /// <summary>Explicit backups target that copy. Selecting a primary file includes the profile recovery paths.</summary>
    public static IReadOnlyList<Workspace> ReadFile(string path) => ReadFile(path, unmatched: null).Finish();

    private static ImportGeckoTabs ReadFile(string path, Workspace? unmatched)
    {
        var full = Path.GetFullPath(path);
        var name = Path.GetFileName(full).ToLowerInvariant();
        if (name is "zen-sessions.jsonlz4" or "places.sqlite" or "zen-workspaces.json" or "sessionstore.jsonlz4")
            return ReadProfile(Path.GetDirectoryName(full)!, unmatched);
        using var file = Parse(ImportFile.Read(full, ImportFile.SessionLimit));
        var folder = Directory.GetParent(full)!;
        if (folder.Name.Equals("sessionstore-backups", StringComparison.OrdinalIgnoreCase) && folder.Parent is { } profile)
            folder = profile;
        using var legacy = Get(file.RootElement, "windows").ValueKind == JsonValueKind.Array ||
                           Get(file.RootElement, "_closedWindows").ValueKind == JsonValueKind.Array
            ? ImportFile.OptionalJson(Path.Combine(folder.FullName, "zen-workspaces.json")) : null;
        return ReadSession(file.RootElement, legacy?.RootElement ?? default, unmatched);
    }

    public static Preview PreviewProfiles(IEnumerable<Profile> profiles) => PreviewSources(profiles.Select(profile => profile.Folder),
        (folder, unmatched) =>
        {
            try { return ReadProfile(folder, unmatched); }
            catch (Exception error) when (ImportFile.Unreadable(error)) { return new ImportGeckoTabs(); }
        });

    public static Preview PreviewFile(string file) => PreviewSources([file], ReadFile);

    private static Preview PreviewSources(IEnumerable<string> paths, Func<string, Workspace?, ImportGeckoTabs> read)
    {
        var spaces = new List<Workspace>();
        var essentials = new Dictionary<string, Tab>(StringComparer.Ordinal);
        var open = new List<OpenTab>();
        foreach (var path in paths)
        {
            var unmatched = new Workspace();
            var parsed = read(path, unmatched);
            spaces.AddRange(parsed.Finish(sidebarOnly: true));
            foreach (var tab in parsed.Essentials) essentials.TryAdd(tab.Url, tab);
            foreach (var (space, tab) in parsed.OpenTabs.Take(MaximumOpen - open.Count))
                open.Add(new OpenTab(ReferenceEquals(space, unmatched) ? null : space.Name, tab,
                    space.Groups.FirstOrDefault(group => group.Id == tab.GroupId)));
        }
        return new Preview(spaces, essentials.Values.ToArray(), open);
    }

    public static ImportSidebars.SpacesResult Bring(Preview source, bool bringSpaces, bool bringTabs, WindowSession destination,
        IEnumerable<Workspace> otherSpaces, Func<string, Library> library, Preferences prefs)
    {
        var current = destination.Spaces.Single(space => space.Id == destination.SpaceId);
        var others = otherSpaces.ToArray();
        var result = new ImportSidebars.SpacesResult(0, 0, 0, null);
        if (bringSpaces && source.Spaces.Count > 0)
        {
            var spaces = source.Spaces.Select(space => new Workspace
            {
                Name = space.Name, Icon = space.Icon, Color = space.Color, Gradient = space.Gradient,
                Tabs = source.Essentials.Concat(space.Tabs.Where(tab => tab.Pinned)).ToList(),
                Groups = space.Groups.Where(group => group.PinFolder).ToList()
            }).ToArray();
            result = ImportSidebars.BrowserSpaces(new(spaces), destination, others, library, prefs);
        }
        if (!bringTabs) return result;

        if (!destination.Spaces.Contains(current)) current = destination.Spaces.Single(space => space.Id == destination.SpaceId);
        var names = destination.Spaces.Concat(others).Where(space => space.Profile == current.Profile)
            .DistinctBy(space => space.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(space => space.Name, StringComparer.OrdinalIgnoreCase);
        var tabs = 0;
        foreach (var target in source.OpenTabs.GroupBy(page => page.SpaceName is { } name ? names.GetValueOrDefault(name) ?? current : current))
        {
            var existing = target.Key;
            var incoming = new Workspace
            {
                Name = existing.Name, Icon = existing.Icon, Color = existing.Color, Gradient = existing.Gradient,
                Tabs = target.Select(page => page.Tab).ToList(),
                Groups = target.Select(page => page.Group).OfType<TabGroup>().DistinctBy(group => group.Id).ToList()
            };
            // Merge into this existing space without creating spaces or changing the window's selection.
            var session = new WindowSession { SpaceId = existing.Id, Spaces = [existing] };
            tabs += ImportSidebars.BrowserSpaces(new([incoming]), session, [], library, prefs).Tabs;
        }
        return result with { Tabs = result.Tabs + tabs };
    }

    internal static Workspace Space(JsonElement source)
    {
        var name = Text(source, "name") ?? "Space";
        var icon = Text(source, "icon");
        var picture = icon?.EndsWith(".svg", StringComparison.OrdinalIgnoreCase) == true
            ? icon[(icon.LastIndexOf('/') + 1)..^4] : null;
        var theme = Get(source, "theme");
        var colours = Array(Get(theme, "gradientColors")).Take(256)
            .OrderByDescending(entry => Flag(entry, "isPrimary")).Select(entry => Rgb(Get(entry, "c")))
            .OfType<string>().Take(3).ToArray();
        var angle = Number(Get(theme, "rotation")) ?? 135;
        return new Workspace
        {
            Name = name,
            Icon = Symbol(picture == null && icon?.Length <= 16 ? icon : null, name, zenIcon: picture),
            Color = colours.Length switch
            {
                0 => "",
                1 => SpacePalette.Colour(Nearest(colours[0])),
                _ => string.Join(", ", colours.Take(2))
            },
            Gradient = SpaceGradient.From(colours, angle, Number(Get(theme, "texture")) > 0)
        };
    }

    private static double? Number(JsonElement item) => item.ValueKind == JsonValueKind.Number &&
        item.TryGetDouble(out var value) && double.IsFinite(value) ? value : null;

    [GeneratedRegex(@"^(?:rgba?\s*\(\s*)?([0-9.]+)[\s,]+([0-9.]+)[\s,]+([0-9.]+)(?:\s*,\s*[0-9.]+)?\s*\)?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex RgbPattern();

    private static string? Rgb(JsonElement item)
    {
        double?[] channels;
        if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: <= 120 } raw)
        {
            var text = raw.Trim();
            if (text.Length == 7 && text[0] == '#' && text.Skip(1).All(char.IsAsciiHexDigit))
                return text.ToUpperInvariant();
            var parts = RgbPattern().Match(text);
            if (!parts.Success) return null;
            channels = parts.Groups.Cast<Group>().Skip(1).Select(part =>
                double.TryParse(part.Value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value)
                    ? (double?)value : null).ToArray();
        }
        else channels = Array(item).Take(3).Select(Number).ToArray();
        if (channels.Length != 3 || channels.Any(value => value is not (>= 0 and <= 255))) return null;
        return "#" + string.Concat(channels.Select(value => ((int)Math.Round(value!.Value, MidpointRounding.AwayFromZero))
            .ToString("X2", CultureInfo.InvariantCulture)));
    }

    public static int Nearest(string hex)
    {
        if (hex.Length != 7 || hex[0] != '#' || !int.TryParse(hex.AsSpan(1), NumberStyles.HexNumber,
            CultureInfo.InvariantCulture, out var rgb)) return 0;
        var r = (rgb >> 16) / 255d;
        var g = (rgb >> 8 & 255) / 255d;
        var b = (rgb & 255) / 255d;
        var high = Math.Max(r, Math.Max(g, b));
        var delta = high - Math.Min(r, Math.Min(g, b));
        if (high == 0 || delta / high < .2 || delta < .08) return 0;
        var hue = (60 * (high == r ? (g - b) / delta : high == g ? 2 + (b - r) / delta : 4 + (r - g) / delta) + 360) % 360;
        var hues = new[] { 218, 146, 33, 353, 270 };
        return 1 + Enumerable.Range(0, hues.Length).MinBy(i => Math.Min(Math.Abs(hues[i] - hue), 360 - Math.Abs(hues[i] - hue)));
    }

    private static ImportGeckoTabs? FromPlaces(ImportFile.Database database)
    {
        var spaces = database.Rows("SELECT * FROM zen_workspaces LIMIT 10000")
            .OrderBy(row => row.Integer("position")).ThenBy(row => row.Integer("created_at")).Take(MaximumSpaces)
            .Select(row => new
            {
                uuid = row["uuid"], name = row["name"], icon = row["icon"],
                theme = new
                {
                    gradientColors = row.Colours(), rotation = row.Real("theme_rotation"), texture = row.Real("theme_texture")
                }
            }).ToArray();
        if (spaces.Length == 0) return null;
        var pins = database.Rows("SELECT * FROM zen_pins LIMIT 10000", optional: true).OrderBy(row => row.Integer("position")).ToList();
        var folders = pins.Where(row => row.Integer("is_group") != 0).Select(row => new
        {
            id = row["uuid"], name = row["title"], parentId = row["folder_parent_uuid"],
            collapsed = row.Integer("is_folder_collapsed") != 0
        });
        var tabs = pins.Where(row => row.Integer("is_group") == 0).Select(row => new
        {
            entries = new[] { new { url = row["url"], title = row["title"] } },
            pinned = true, zenWorkspace = row["workspace_uuid"], groupId = row["folder_parent_uuid"],
            zenEssential = row.Integer("is_essential") != 0
        });
        var result = ReadSession(JsonSerializer.SerializeToElement(new { spaces, folders, tabs }));
        return result.SpaceCount == 0 ? null : result;
    }

    public static byte[] Decode(ReadOnlySpan<byte> file)
    {
        if (file.Length <= 12 || file.Length > ImportFile.SessionLimit || !file.StartsWith("mozLz40\0"u8)) throw Malformed();
        var size = BinaryPrimitives.ReadUInt32LittleEndian(file[8..12]);
        if (size == 0 || size > UnpackedLimit) throw Malformed();
        var output = new byte[size];
        var position = 12;
        var written = 0;
        while (position < file.Length)
        {
            var token = file[position++];
            var literal = Length(file, ref position, token >> 4);
            if (literal > file.Length - position || literal > output.Length - written) throw Malformed();
            file.Slice(position, literal).CopyTo(output.AsSpan(written));
            position += literal;
            written += literal;
            if (position == file.Length) break;
            if (position > file.Length - 2) throw Malformed();
            var distance = BinaryPrimitives.ReadUInt16LittleEndian(file.Slice(position, 2));
            position += 2;
            var count = Length(file, ref position, token & 15) + 4;
            if (distance == 0 || distance > written || count > output.Length - written) throw Malformed();
            for (var i = 0; i < count; i++, written++)
                output[written] = output[written - distance];
        }
        return written == output.Length ? output : throw Malformed();
    }

    private static int Length(ReadOnlySpan<byte> input, ref int position, int length)
    {
        if (length != 15) return length;
        byte next;
        do
        {
            if (position == input.Length || length > UnpackedLimit) throw Malformed();
            next = input[position++];
            length += next;
        } while (next == 255);
        return length;
    }

    private static InvalidDataException Malformed() => new("The Zen session couldn't be decoded.");
}
