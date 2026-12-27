using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace Search.Core;

/// <summary>Read only regular files in the chosen profile. Never follow profile links.</summary>
public static class ImportFile
{
    internal const int SessionLimit = 64 * 1024 * 1024;

    internal static FileStream Open(string path, long limit)
    {
        path = Path.GetFullPath(path);
        if (!Regular(path)) throw new InvalidDataException("This import requires a local file without symbolic links.");
        var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        try
        {
            if (OperatingSystem.IsWindows())
            {
                var final = new StringBuilder(32768);
                var length = GetFinalPathNameByHandleW(file.SafeFileHandle, final, (uint)final.Capacity, 0);
                if (length == 0 || length >= final.Capacity ||
                    !final.ToString().Equals(@"\\?\" + path, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("The selected file was redirected.");
            }
            if (!file.CanSeek || file.Length > limit) throw new InvalidDataException("This import file is too large.");
            return file;
        }
        catch { file.Dispose(); throw; }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, StringBuilder path, uint size, uint flags);

    internal static bool Regular(string path, bool directory = false)
    {
        if (OperatingSystem.IsWindows() && (path.StartsWith(@"\\", StringComparison.Ordinal) ||
            path.AsSpan(2).Contains(':'))) return false;
        FileSystemInfo item = directory ? new DirectoryInfo(path) : new FileInfo(path);
        if (!item.Exists || (item.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0) return false;
        for (var dir = directory ? ((DirectoryInfo)item).Parent : ((FileInfo)item).Directory; dir != null; dir = dir.Parent)
            if ((dir.Attributes & FileAttributes.ReparsePoint) != 0) return false;
        return true;
    }

    public static byte[] Read(string path, int limit = ImportArc.MaximumInput)
    {
        using var file = Open(path, limit);
        var size = file.Length;
        if (size > limit) throw new InvalidDataException("This import file is too large.");
        var bytes = new byte[checked((int)size)];
        file.ReadExactly(bytes);
        return bytes;
    }

    internal static bool Unreadable(Exception error) => error is IOException or UnauthorizedAccessException or
        InvalidDataException or JsonException or ArgumentException or NotSupportedException;

    internal static JsonDocument? OptionalJson(string path, int limit = ImportArc.MaximumInput)
    {
        try { return File.Exists(path) ? JsonDocument.Parse(Read(path, limit)) : null; }
        catch (Exception error) when (Unreadable(error)) { return null; }
    }

    public static IReadOnlyList<Bookmark> BrowserBookmarks(string path) =>
        Library.Pages(BrowserBookmarkTree(path)).ToArray();

    public static IReadOnlyList<BookmarkNode> BrowserBookmarkTree(string path)
        => ReadBrowserBookmarks(path).Nodes;

    internal static (IReadOnlyList<BookmarkNode> Nodes, bool Complete) ReadBrowserBookmarks(string path)
    {
        var extension = Path.GetExtension(path).ToLowerInvariant();
        if (extension == ".plist") return ImportWebKit.Bookmarks(path);
        if (extension is ".sqlite" or ".db") return WithDatabase(path, GeckoBookmarks);
        using var document = JsonDocument.Parse(Read(path, SessionLimit), new JsonDocumentOptions { MaxDepth = 150 });
        var roots = ImportArc.Get(document.RootElement, "roots");
        if (roots.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("Choose the Bookmarks file from a Chromium profile or Firefox's places.sqlite.");
        var root = new BookmarkNode("", "");
        var keys = new Library.FolderKeys();
        var seen = 0;
        var recognized = false;
        var complete = true;
        void Walk(JsonElement folder, BookmarkNode parent, int depth)
        {
            var children = ImportArc.Get(folder, "children");
            if (children.ValueKind != JsonValueKind.Array) complete = false;
            foreach (var child in ImportArc.Array(children))
            {
                if (++seen > 200000) { complete = false; return; }
                var name = ImportArc.Text(child, "name");
                switch (ImportArc.Text(child, "type"))
                {
                    case "folder":
                        var target = depth < Library.FolderDepth ? BrowserFolder(parent, name, keys) : parent;
                        Walk(child, target, depth + 1);
                        break;
                    case "url":
                        if (BrowserBookmarkPage(ImportArc.Text(child, "url", 32768), ref complete) is { } url)
                            parent.Items.Add(BookmarkNode.Page(new Bookmark(name ?? url.IdnHost, url.AbsoluteUri, parent.Path)));
                        break;
                    default:
                        complete = false;
                        break;
                }
            }
        }
        foreach (var (name, label) in new[] { ("bookmark_bar", ""), ("other", "Other"), ("synced", "Mobile") })
        {
            if (!roots.TryGetProperty(name, out var item)) continue;
            recognized = true;
            var folder = label.Length == 0 ? root : BrowserFolder(root, label, keys);
            Walk(item, folder, folder == root ? 0 : 1);
            if (folder != root && folder.Children.Count == 0) root.Items.Remove(folder);
        }
        return (root.Children, recognized && complete);
    }

    internal static BookmarkNode BrowserFolder(BookmarkNode parent, string? name, Library.FolderKeys keys)
    {
        var label = Library.FolderName(name ?? "");
        if (label.Length == 0) label = "Folder";
        var folder = new BookmarkNode(label, keys.Claim(parent.Path, label));
        parent.Items.Add(folder);
        return folder;
    }

    internal static Uri? BrowserBookmarkPage(string? address, ref bool complete)
    {
        var page = ImportArc.Page(address);
        // A valid non-web bookmark is deliberately outside this import. A malformed
        // bookmark means the file cannot establish what should be withdrawn.
        if (page == null && (!Uri.TryCreate(address, UriKind.Absolute, out var other) || other.Scheme is "http" or "https"))
            complete = false;
        return page;
    }

    private static (IReadOnlyList<BookmarkNode> Nodes, bool Complete) GeckoBookmarks(Database database)
    {
        var items = database.Rows("""
            SELECT b.id, b.type, b.parent, b.title, p.url, b.guid
            FROM moz_bookmarks b LEFT JOIN moz_places p ON b.fk = p.id
            WHERE b.type IN (1, 2) ORDER BY b.position ASC LIMIT 200001
            """);
        var children = items.Take(200000).ToLookup(row => row.Integer("parent"));
        var folders = new HashSet<long>();
        var root = new BookmarkNode("", "");
        var keys = new Library.FolderKeys();
        var recognized = false;
        var complete = items.Count <= 200000;
        void Walk(long folder, BookmarkNode parent, int depth)
        {
            if (depth > Library.FolderDepth || !folders.Add(folder)) return;
            foreach (var row in children[folder])
            {
                var name = ImportArc.Named(row["title"]);
                if (row.Integer("type") == 2 && row["guid"] != "tags________")
                {
                    if (depth >= Library.FolderDepth || folders.Contains(row.Integer("id"))) complete = false;
                    else Walk(row.Integer("id"), BrowserFolder(parent, name, keys), depth + 1);
                }
                else if (row.Integer("type") == 1 && BrowserBookmarkPage(row["url"], ref complete) is { } url)
                    parent.Items.Add(BookmarkNode.Page(new Bookmark(name ?? url.IdnHost, url.AbsoluteUri, parent.Path)));
            }
        }
        foreach (var (guid, name) in new[] { ("toolbar_____", ""), ("menu________", ""), ("unfiled_____", "Other"), ("mobile______", "Mobile") })
        {
            if (items.Take(200000).FirstOrDefault(row => row["guid"] == guid) is not { } browserRoot) continue;
            recognized = true;
            var target = name.Length == 0 ? root : BrowserFolder(root, name, keys);
            Walk(browserRoot.Integer("id"), target, name.Length == 0 ? 0 : 1);
            if (target != root && target.Children.Count == 0) root.Items.Remove(target);
        }
        return (root.Children, recognized && complete);
    }

    public static int MergeBookmarks(IReadOnlyList<Bookmark> imported, List<Bookmark> bookmarks)
    {
        var known = bookmarks.Select(item => (item.Url, item.Folder)).ToHashSet();
        var count = bookmarks.Count;
        foreach (var item in imported)
            if (known.Add((item.Url, item.Folder))) bookmarks.Add(item);
        return bookmarks.Count - count;
    }

    // Work on a snapshot. The browser may still have the original open in WAL mode.
    internal static T WithDatabase<T>(string path, Func<Database, T> read)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Importing this database requires Windows.");
        var folder = Directory.CreateTempSubdirectory("Search-places-");
        try
        {
            var copy = Path.Combine(folder.FullName, "places.sqlite");
            foreach (var suffix in new[] { "", "-wal", "-shm" })
            {
                if (suffix.Length != 0)
                {
                    try { _ = File.GetAttributes(path + suffix); }
                    catch (FileNotFoundException) { continue; }
                }
                using var input = Open(path + suffix, 2L << 30);
                using var target = new FileStream(copy + suffix, FileMode.CreateNew, FileAccess.Write);
                var remaining = input.Length;
                if (remaining > 2L << 30) throw new InvalidDataException("The browser database is too large.");
                var block = new byte[64 * 1024];
                while (remaining > 0)
                {
                    var take = (int)Math.Min(block.Length, remaining);
                    input.ReadExactly(block.AsSpan(0, take));
                    target.Write(block, 0, take);
                    remaining -= take;
                }
            }
            using (var stream = File.OpenRead(copy))
            {
                Span<byte> header = stackalloc byte[16];
                if (stream.Read(header) != header.Length || !header.SequenceEqual("SQLite format 3\0"u8))
                    throw new InvalidDataException("This import requires an unencrypted SQLite export. The selected file is encrypted or invalid.");
            }
            return Database.Read(copy, read);
        }
        finally { folder.Delete(recursive: true); }
    }

    internal sealed class Database
    {
        private const string Sqlite = "winsqlite3.dll";
        private const int Row = 100;
        private const int Done = 101;

        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport(Sqlite, CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_open_v2([MarshalAs(UnmanagedType.LPUTF8Str)] string path, out nint db, int flags, nint vfs);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport(Sqlite, CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_close(nint db);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport(Sqlite, CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_limit(nint db, int category, int value);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport(Sqlite, CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_prepare_v2(nint db, [MarshalAs(UnmanagedType.LPUTF8Str)] string sql, int size, out nint statement, nint tail);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport(Sqlite, CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_finalize(nint statement);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport(Sqlite, CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_step(nint statement);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport(Sqlite, CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_column_count(nint statement);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport(Sqlite, CallingConvention = CallingConvention.Cdecl)]
        private static extern nint sqlite3_column_name(nint statement, int index);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport(Sqlite, CallingConvention = CallingConvention.Cdecl)]
        private static extern nint sqlite3_column_text(nint statement, int index);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport(Sqlite, CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_column_bytes(nint statement, int index);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport(Sqlite, CallingConvention = CallingConvention.Cdecl)]
        private static extern nint sqlite3_column_blob(nint statement, int index);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport(Sqlite, CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_bind_text(nint statement, int index,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string value, int size, nint destroy);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport(Sqlite, CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_reset(nint statement);

        private readonly nint database;
        private int budget = SessionLimit;

        private Database(nint handle) => database = handle;

        internal static T Read<T>(string copy, Func<Database, T> read)
        {
            var status = sqlite3_open_v2(copy, out var handle, 1, 0); // SQLITE_OPEN_READONLY
            try
            {
                if (status != 0) throw new InvalidDataException("Unable to read the browser database.");
                sqlite3_limit(handle, 0, 1024 * 1024); // SQLITE_LIMIT_LENGTH
                var db = new Database(handle);
                db.Rows("PRAGMA trusted_schema = OFF");
                db.Rows("PRAGMA temp_store = MEMORY");
                return read(db);
            }
            finally { if (handle != 0) sqlite3_close(handle); }
        }

        internal sealed record Fields(Dictionary<string, string> Values)
        {
            internal string? this[string key] => Values.GetValueOrDefault(key);
            internal long Integer(string key) => long.TryParse(this[key], NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : 0;
            internal double? Real(string key) => double.TryParse(this[key], NumberStyles.Float, CultureInfo.InvariantCulture,
                out var value) && double.IsFinite(value) ? value : null;
            internal JsonElement? Colours()
            {
                if (this["theme_colors"] is not { } raw) return null;
                try
                {
                    using var document = JsonDocument.Parse(raw);
                    if (document.RootElement.ValueKind == JsonValueKind.Array) return document.RootElement.Clone();
                }
                catch (JsonException) { }
                return null;
            }
        }

        internal List<Fields> Rows(string sql, bool optional = false)
        {
            if (sqlite3_prepare_v2(database, sql, -1, out var statement, 0) != 0)
            {
                if (optional) return [];
                throw new InvalidDataException("This database does not contain the expected browser tables.");
            }
            try
            {
                var count = sqlite3_column_count(statement);
                var names = Enumerable.Range(0, count).Select(i => Marshal.PtrToStringUTF8(sqlite3_column_name(statement, i))).ToArray();
                var output = new List<Fields>();
                int step;
                while ((step = sqlite3_step(statement)) == Row)
                {
                    var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    for (int i = 0; i < count; i++)
                    {
                        if (names[i] is not ("uuid" or "name" or "icon" or "position" or "created_at" or "theme_colors" or
                            "theme_rotation" or "theme_texture" or "title" or "url" or "folder_parent_uuid" or
                            "is_group" or "is_essential" or "is_folder_collapsed" or "workspace_uuid" or
                            "id" or "type" or "parent" or "guid" or "kind" or "entity_id" or "parent_id" or
                            "space_id" or "custom" or "theme" or "visit_count" or "last_visit_time")) continue;
                        var raw = sqlite3_column_text(statement, i);
                        if (raw == 0) continue;
                        var bytes = sqlite3_column_bytes(statement, i);
                        if (bytes > budget) throw new InvalidDataException("This browser profile is too large.");
                        budget -= bytes;
                        fields[names[i]!] = Marshal.PtrToStringUTF8(raw, bytes)!;
                    }
                    output.Add(new Fields(fields));
                }
                if (step != Done) throw new InvalidDataException("The browser database could not be read completely.");
                return output;
            }
            finally { sqlite3_finalize(statement); }
        }

        internal List<byte[]?> Blobs(string sql, IEnumerable<(string Exact, string Root)> keys, int maximumBytes)
        {
            if (sqlite3_prepare_v2(database, sql, -1, out var statement, 0) != 0)
                throw new InvalidDataException("This database does not contain the expected browser tables.");
            try
            {
                var blobs = new List<byte[]?>();
                foreach (var (exact, root) in keys)
                    blobs.Add(Find(exact) ?? (exact != root ? Find(root) : null));
                return blobs;
            }
            finally { sqlite3_finalize(statement); }

            byte[]? Find(string key)
            {
                if (maximumBytes <= 0) return null;
                if (sqlite3_reset(statement) != 0 || sqlite3_bind_text(statement, 1, key, -1, -1) != 0)
                    throw new InvalidDataException("The browser database lookup could not be prepared.");
                var step = sqlite3_step(statement);
                if (step == Done) return null;
                if (step != Row) throw new InvalidDataException("The browser database lookup could not be read.");
                var raw = sqlite3_column_blob(statement, 0);
                var size = sqlite3_column_bytes(statement, 0);
                if (raw == 0 || size == 0 || size > maximumBytes) return null;
                var bytes = new byte[size];
                Marshal.Copy(raw, bytes, 0, size);
                maximumBytes -= size;
                return bytes;
            }
        }
    }
}
