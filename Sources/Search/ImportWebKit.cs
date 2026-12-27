using System.Text;
using System.Xml;
using Map = System.Collections.Generic.Dictionary<string, object?>;
using static Search.Core.ImportBrowsers;

namespace Search.Core;

// Safari and Orion profiles copied from another computer are also selectable
// with Choose browser folder. Neither browser stores passwords in these files.
public static class ImportWebKit
{
    public static IEnumerable<Source> Discover(string local, string roaming)
    {
        foreach (var home in new[] { roaming, local }.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!Path.IsPathFullyQualified(home)) continue;
            foreach (var name in new[] { "Orion", "Orion RC", "Safari", @"Apple Computer\Safari" })
                if (InFolder(Path.Combine(home, name)) is { } source) yield return source;
        }
    }

    public static Source? InFolder(string root)
    {
        try
        {
            if (!Path.IsPathFullyQualified(root) || !ImportFile.Regular(root, directory: true)) return null;
            root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
            if (ReadProfile(root, "Safari", "Bookmarks.plist", "History.db") is { } safari)
                return new("Safari", [safari], safari);

            var name = Path.GetFileName(root);
            if (ImportFile.Regular(Path.Combine(root, "favourites.plist")))
            {
                var single = ReadProfile(root, name, "favourites.plist", "history");
                return single == null ? null : new("Orion", [single], single);
            }
            var options = new EnumerationOptions
            {
                IgnoreInaccessible = true, AttributesToSkip = FileAttributes.Hidden | FileAttributes.ReparsePoint
            };
            var names = ProfileNames(root);
            var known = name is "Orion" or "Orion RC" || names.Count > 0;
            var profiles = new List<Profile>();
            foreach (var folder in Directory.EnumerateDirectories(root, "*", options))
            {
                var id = Path.GetFileName(folder);
                if (id.StartsWith("bk_", StringComparison.OrdinalIgnoreCase) || id.StartsWith('.') ||
                    !ImportFile.Regular(folder, directory: true)) continue;
                if (!known && !ImportFile.Regular(Path.Combine(folder, "favourites.plist"))) continue;
                if (ReadProfile(folder, names.GetValueOrDefault(id) ?? id, "favourites.plist", "history") is { } profile)
                    profiles.Add(profile);
            }
            if (profiles.Count == 0) return null;
            var ordered = profiles.OrderByDescending(item => item.Id == "Defaults")
                .ThenBy(item => item.Id, StringComparer.OrdinalIgnoreCase).ToArray();
            return new(name == "Orion RC" ? name : "Orion", ordered, ordered[0]);
        }
        catch (Exception error) when (ImportFile.Unreadable(error)) { return null; }
    }

    private static Profile? ReadProfile(string folder, string name, string marks, string history)
    {
        string? Readable(string file)
        {
            var path = Path.Combine(folder, file);
            try
            {
                if (!File.Exists(path)) return null;
                using var stream = ImportFile.Open(path, ImportFile.SessionLimit);
                return path;
            }
            catch (Exception error) when (ImportFile.Unreadable(error)) { return null; }
        }
        var bookmarks = Readable(marks);
        var visits = Readable(history);
        return bookmarks == null && visits == null ? null :
            new Profile(name, folder, bookmarks, visits, false, false) { WebKitBookmarks = marks };
    }

    private static Dictionary<string, string> ProfileNames(string root)
    {
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            var path = Path.Combine(root, "profiles");
            if (!File.Exists(path)) return names;
            var value = PropertyList.Read(path);
            if (value is List<object?> records) value = records.FirstOrDefault();
            if (value is not Map top) return names;
            if (top.GetValueOrDefault("defaults") is Map defaults && Name(defaults, "name", 60) is { } first)
                names["Defaults"] = first;
            if (top.GetValueOrDefault("profiles") is List<object?> profiles)
                foreach (var item in profiles.OfType<Map>())
                    if (item.GetValueOrDefault("identifier") is string id && Name(item, "name", 60) is { } label)
                        names[id] = label;
        }
        catch (Exception error) when (ImportFile.Unreadable(error)) { }
        return names;
    }

    private static string? Name(Map item, string key, int limit = 300) =>
        ImportArc.Named(item.GetValueOrDefault(key) as string, limit);

    private sealed record Item(string Id, string? Parent, string? Title, string? Url, bool Folder, long Index);

    internal static (IReadOnlyList<BookmarkNode> Nodes, bool Complete) Bookmarks(string path)
    {
        var root = new BookmarkNode("", "");
        var keys = new Library.FolderKeys();
        var remaining = 50000;
        var complete = true;
        var plist = PropertyList.Read(path);
        // An empty dictionary is valid for Orion. A Safari tree must contain
        // Children, even when empty, before it can replace an earlier import.
        var file = Path.GetFileName(path);
        if (!file.Equals("favourites.plist", StringComparison.OrdinalIgnoreCase) &&
            plist is Map safari && safari.GetValueOrDefault("Children") is List<object?> children)
            Safari(children, root, 0);
        else if (!file.Equals("Bookmarks.plist", StringComparison.OrdinalIgnoreCase) && plist is Map or List<object?>)
            Orion(plist);
        else throw Invalid();
        return (root.Children, complete);

        void Page(BookmarkNode parent, string? name, string? address)
        {
            if (ImportFile.BrowserBookmarkPage(address, ref complete) is { } url)
                parent.Items.Add(BookmarkNode.Page(new Bookmark(name ?? url.IdnHost, url.AbsoluteUri, parent.Path)));
        }

        void Safari(List<object?> items, BookmarkNode parent, int depth)
        {
            if (depth >= Library.FolderDepth) { complete = false; return; }
            foreach (var value in items)
            {
                if (--remaining < 0) { complete = false; return; }
                if (value is not Map item) { complete = false; continue; }
                var title = Name(item, "Title");
                switch (item.GetValueOrDefault("WebBookmarkType"))
                {
                    case "WebBookmarkTypeProxy": break;
                    case "WebBookmarkTypeList":
                        if (item.GetValueOrDefault("Children") is not List<object?> kids) { complete = false; break; }
                        if (depth == 0 && title == "BookmarksBar") { Safari(kids, parent, depth + 1); break; }
                        if (depth == 0)
                            title = title switch { "BookmarksMenu" => "Bookmarks Menu", "com.apple.ReadingList" => "Reading List", _ => title };
                        var folder = ImportFile.BrowserFolder(parent, title, keys);
                        Safari(kids, folder, depth + 1);
                        if (folder.Children.Count == 0) parent.Items.Remove(folder);
                        break;
                    case "WebBookmarkTypeLeaf":
                        if (item.GetValueOrDefault("URIDictionary") is Map info) title = Name(info, "title") ?? title;
                        Page(parent, title, item.GetValueOrDefault("URLString") as string);
                        break;
                    default: complete = false; break;
                }
            }
        }

        void Orion(object raw)
        {
            var entries = new Dictionary<string, Item>(StringComparer.Ordinal);
            var records = raw is Map map ? map.Select(pair => (pair.Key, pair.Value)) :
                ((List<object?>)raw).Select(value => ("", value));
            foreach (var (key, value) in records)
            {
                if (--remaining < 0) { complete = false; break; }
                if (value is not Map record || record.GetValueOrDefault("type") is not string type)
                { complete = false; continue; }
                var id = record.GetValueOrDefault("id") as string ?? key;
                var parent = record.GetValueOrDefault("parentId") as string;
                var url = record.GetValueOrDefault("url") as string;
                var index = record.GetValueOrDefault("index") is long n ? n : 0;
                if (id.Length == 0 || !entries.TryAdd(id, new(id, parent, Name(record, "title"), url,
                    type.Equals("folder", StringComparison.OrdinalIgnoreCase), index))) complete = false;
            }
            var tree = entries.Values.OrderBy(item => item.Index).ThenBy(item => item.Id, StringComparer.Ordinal)
                .ToLookup(item => item.Parent != null && item.Id != item.Parent && entries.ContainsKey(item.Parent) ? item.Parent : null);
            var visited = 0;
            Walk(null, root, 0);
            if (visited != entries.Count) complete = false;

            void Walk(string? id, BookmarkNode parent, int depth)
            {
                if (depth >= Library.FolderDepth) { complete = false; return; }
                foreach (var item in tree[id])
                {
                    visited++;
                    if (!item.Folder) { Page(parent, item.Title, item.Url); continue; }
                    if (depth == 0 && item.Title == null) { Walk(item.Id, parent, depth + 1); continue; }
                    var folder = ImportFile.BrowserFolder(parent, item.Title, keys);
                    Walk(item.Id, folder, depth + 1);
                    if (folder.Children.Count == 0) parent.Items.Remove(folder);
                }
            }
        }
    }

    private static InvalidDataException Invalid() => new("Choose a readable Safari or Orion bookmarks file.");

    // Read only the property-list primitives used above. Metadata such as
    // dates and images is skipped. Count references, not just unique objects,
    // so a cyclic or highly shared binary list cannot expand without bound.
    private sealed class PropertyList
    {
        private static readonly Encoding Utf8 = new UTF8Encoding(false, true);
        private static readonly Encoding Utf16 = new UnicodeEncoding(true, false, true);
        private readonly byte[] data;
        private readonly int table, count, offsetSize, refSize;
        private int remaining = 1200000;
        private int textBudget = ImportFile.SessionLimit;

        public static object? Read(string path)
        {
            var bytes = ImportFile.Read(path, ImportFile.SessionLimit);
            try
            {
                if (bytes.AsSpan().StartsWith("bplist00"u8))
                {
                    var list = new PropertyList(bytes);
                    return list.Object(list.Number(bytes.Length - 16, 8), 0);
                }
                using var reader = XmlReader.Create(new MemoryStream(bytes, writable: false), new XmlReaderSettings
                {
                    DtdProcessing = DtdProcessing.Ignore, XmlResolver = null, MaxCharactersInDocument = ImportFile.SessionLimit
                });
                reader.MoveToContent();
                reader.ReadStartElement("plist");
                var budget = 1200000;
                var value = XmlObject(reader, 0, ref budget);
                reader.MoveToContent();
                reader.ReadEndElement();
                if (reader.MoveToContent() != XmlNodeType.None) throw Invalid();
                return value;
            }
            catch (Exception error) when (error is XmlException or OverflowException or FormatException or DecoderFallbackException)
            { throw new InvalidDataException("This property list is damaged.", error); }
        }

        private static object? XmlObject(XmlReader reader, int depth, ref int budget)
        {
            if (--budget < 0 || depth > 150 || reader.MoveToContent() != XmlNodeType.Element) throw Invalid();
            var kind = reader.LocalName;
            if (kind == "string") return reader.ReadElementContentAsString();
            if (kind == "integer") return reader.ReadElementContentAsLong();
            if (kind is "date" or "data" or "real" or "true" or "false") { reader.Skip(); return null; }
            if (kind is not ("array" or "dict")) throw Invalid();
            var empty = reader.IsEmptyElement;
            reader.ReadStartElement();
            var result = kind == "array" ? (object)new List<object?>() : new Map();
            if (empty) return result;
            while (reader.MoveToContent() != XmlNodeType.EndElement)
            {
                if (result is Map map)
                {
                    var key = reader.ReadElementContentAsString("key", "");
                    if (!map.TryAdd(key, XmlObject(reader, depth + 1, ref budget))) throw Invalid();
                }
                else ((List<object?>)result).Add(XmlObject(reader, depth + 1, ref budget));
            }
            reader.ReadEndElement();
            return result;
        }

        private PropertyList(byte[] bytes)
        {
            data = bytes;
            if (data.Length < 40) throw Invalid();
            offsetSize = data[^26];
            refSize = data[^25];
            count = Number(data.Length - 24, 8);
            table = Number(data.Length - 8, 8);
            if (table < 8 || offsetSize is < 1 or > 8 || refSize is < 1 or > 8 ||
                table + (long)count * offsetSize > data.Length - 32) throw Invalid();
        }

        private int Number(int start, int size)
        {
            if (start < 0 || start > data.Length - size) throw Invalid();
            var value = 0;
            foreach (var b in data.AsSpan(start, size)) value = checked(value * 256 + b);
            return value;
        }

        private object? Object(int id, int depth)
        {
            if (id >= count || depth > 150 || --remaining < 0) throw Invalid();
            var start = Number(table + id * offsetSize, offsetSize);
            if (start < 8 || start >= table) throw Invalid();
            var marker = data[start++];
            var kind = marker >> 4;
            var size = marker & 15;
            if (kind == 0) return null;
            if (kind == 1)
            {
                if (size > 3 || table - start < 1 << size) throw Invalid();
                long value = 0;
                foreach (var b in data.AsSpan(start, 1 << size)) value = (value << 8) | b;
                return value;
            }
            if (kind is 2 or 3 or 8) return null;
            if (size == 15)
            {
                if (start >= table || data[start] is < 0x10 or > 0x13) throw Invalid();
                var width = 1 << (data[start++] & 15);
                size = Number(start, width);
                start += width;
            }
            var widthBytes = kind switch { 6 => 2, 10 => refSize, 13 => refSize * 2, _ => 1 };
            if ((long)size * widthBytes > table - start) throw Invalid();
            if (kind == 4) return null;
            if (kind is 5 or 6 or 7)
            {
                var length = size * widthBytes;
                if ((textBudget -= length) < 0) throw Invalid();
                return (kind == 6 ? Utf16 : Utf8).GetString(data, start, length);
            }
            if (size > remaining) throw Invalid();
            object? Member(int index) => Object(Number(start + index * refSize, refSize), depth + 1);
            if (kind == 10)
            {
                var list = new List<object?>();
                for (var i = 0; i < size; i++) list.Add(Member(i));
                return list;
            }
            if (kind == 13)
            {
                var map = new Map();
                for (var i = 0; i < size; i++)
                    if (Member(i) is not string key || !map.TryAdd(key, Member(size + i))) throw Invalid();
                return map;
            }
            throw Invalid();
        }
    }
}
