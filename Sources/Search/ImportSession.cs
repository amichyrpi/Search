using System.Buffers.Binary;
using System.Text;

namespace Search.Core;

/// <summary>Reads open Chromium windows from a local SNSS session file.</summary>
public static class ImportSession
{
    public const int Limit = 300;
    public readonly record struct Token(ulong High, ulong Low);
    public sealed record Page(Uri Url, string Title, bool Pinned, Token? Group);
    public sealed record Group(string Title, bool Collapsed);
    public sealed record Snapshot(IReadOnlyList<Page> Pages, IReadOnlyDictionary<Token, Group> Groups, int Found);
    public readonly record struct Added(int Pins, int Tabs, int Groups);

    private sealed class OpenTab
    {
        internal required int Order;
        internal int? Window, Index, Selected;
        internal bool Pinned;
        internal Token? Group;
        internal SortedDictionary<int, (string Url, string Title)> Entries { get; set; } = new();
    }

    public static Snapshot Read(ReadOnlySpan<byte> data, int limit = Limit)
    {
        var file = new Cursor(data);
        if (!file.Take(4).SequenceEqual("SNSS"u8) || file.Int() is not (1 or 3))
            return new([], new Dictionary<Token, Group>(), 0);

        var tabs = new Dictionary<int, OpenTab>();
        var windows = new Dictionary<int, (int Type, HashSet<int> Tabs)>();
        var metadata = new Dictionary<Token, Group>();
        var nextTab = 0;

        OpenTab Tab(int id)
        {
            if (!tabs.TryGetValue(id, out var item)) tabs[id] = item = new() { Order = nextTab++ };
            return item;
        }

        (int Type, HashSet<int> Tabs) Window(int id)
        {
            if (!windows.TryGetValue(id, out var item)) windows[id] = item = (0, []);
            return item;
        }

        while (file.Short() is ushort size && size > 0 && file.Take(size) is { Length: > 0 } bytes)
        {
            var frame = new Cursor(bytes[1..]);
            switch (bytes[0])
            {
                case 0:
                    if (frame.Int() is int window && frame.Int() is int member)
                    {
                        var tab = Tab(member);
                        if (tab.Window is int old) windows[old].Tabs.Remove(member);
                        tab.Window = window;
                        Window(window).Tabs.Add(member);
                    }
                    break;
                case 2:
                    if (frame.Int() is int positioned && frame.Int() is int index) Tab(positioned).Index = index;
                    break;
                case 6:
                    frame.Take(4);
                    if (frame.Int() is int navigated && frame.Int() is int entry &&
                        frame.Text(wide: false) is string url && frame.Text(wide: true) is string title)
                        Tab(navigated).Entries[entry] = (url, title);
                    break;
                case 7:
                    if (frame.Int() is int showing && frame.Int() is int selected) Tab(showing).Selected = selected;
                    break;
                case 9:
                    if (frame.Int() is int typed && frame.Int() is int type) windows[typed] = (type, Window(typed).Tabs);
                    break;
                case 12:
                    if (frame.Int() is int pinned && frame.Byte() is byte state) Tab(pinned).Pinned = state != 0;
                    break;
                case 16:
                    if (frame.Int() is int closed && tabs.Remove(closed, out var removed) && removed.Window is int owner)
                        windows[owner].Tabs.Remove(closed);
                    break;
                case 17:
                    if (frame.Int() is int closedWindow && windows.TryGetValue(closedWindow, out var contents))
                    {
                        foreach (var id in contents.Tabs) tabs.Remove(id);
                        contents.Tabs.Clear();
                        windows[closedWindow] = (0, contents.Tabs);
                    }
                    break;
                case 24:
                    if (frame.Int() is int pruned && frame.Int() is int start && frame.Int() is int count &&
                        start >= 0 && count > 0 && tabs.TryGetValue(pruned, out var history))
                        Prune(history, start, count);
                    break;
                case 25:
                    if (frame.Int() is int grouped)
                    {
                        frame.Take(4);
                        // Older frames can end at the token. Only an explicit zero ungroups.
                        var memberTab = Tab(grouped);
                        if (frame.GroupToken() is Token token)
                            memberTab.Group = frame.Byte() == 0 ? null : token;
                    }
                    break;
                case 27:
                    frame.Take(4);
                    if (frame.GroupToken() is Token named && frame.Text(wide: true) is string name)
                    {
                        frame.Take(4);
                        metadata[named] = new(name, frame.Int() is int collapsed && collapsed != 0);
                    }
                    break;
            }
        }

        var pages = new List<Page>();
        var groups = new Dictionary<Token, Group>();
        var found = 0;
        var unnamed = 0;
        foreach (var window in windows.Values.Where(item => item.Type == 0))
            foreach (var tab in window.Tabs.Select(id => tabs[id]).OrderBy(tab => tab.Index ?? int.MaxValue).ThenBy(tab => tab.Order))
            {
                if (tab.Entries.Count == 0) continue;
                var current = tab.Selected is int selected && tab.Entries.TryGetValue(selected, out var entry)
                    ? entry : tab.Entries.Last().Value;
                if (ImportArc.Page(current.Url) is not { } address) continue;
                if (++found > limit) continue;
                var group = tab.Pinned ? null : tab.Group;
                if (group is Token token && !groups.ContainsKey(token))
                {
                    var details = metadata.GetValueOrDefault(token);
                    var title = ImportArc.Named(details?.Title, 300) ?? $"Group {++unnamed}";
                    groups.Add(token, new(title, details?.Collapsed ?? false));
                }
                pages.Add(new(address, ImportArc.Named(current.Title, 300) ?? address.IdnHost, tab.Pinned, group));
            }
        return new(pages, groups, found);
    }

    private static void Prune(OpenTab tab, int start, int count)
    {
        var end = (long)start + count;
        int? Move(int index) => index < start ? index : index >= end ? index - count : null;
        var kept = new SortedDictionary<int, (string Url, string Title)>();
        foreach (var (index, entry) in tab.Entries)
            if (Move(index) is int next) kept.Add(next, entry);
        tab.Entries = kept;
        if (tab.Selected is int current) tab.Selected = Move(current) ?? (start > 0 ? start - 1 : null);
    }

    public static bool HasFile(string folder) => NewestFile(folder) != null ||
        ImportFile.Regular(Path.Combine(folder, "Current Session"));

    public static Snapshot ReadProfile(string folder, int limit)
    {
        foreach (var path in new[] { NewestFile(folder), Path.Combine(folder, "Current Session") })
        {
            if (path == null) continue;
            try { return Read(ImportFile.Read(path, ImportFile.SessionLimit), limit); }
            catch (Exception error) when (ImportFile.Unreadable(error)) { }
        }
        return new([], new Dictionary<Token, Group>(), 0);
    }

    private static string? NewestFile(string folder)
    {
        var directory = Path.Combine(folder, "Sessions");
        try
        {
            if (!ImportFile.Regular(directory, directory: true)) return null;
            return new DirectoryInfo(directory).EnumerateFiles("Session_*")
                .Where(file => file.Name.StartsWith("Session_", StringComparison.Ordinal) && ImportFile.Regular(file.FullName))
                .OrderByDescending(file => file.LastWriteTimeUtc).ThenByDescending(file => file.Name, StringComparer.Ordinal)
                .FirstOrDefault()?.FullName;
        }
        catch (Exception error) when (ImportFile.Unreadable(error)) { return null; }
    }

    public static Added Bring(IEnumerable<Snapshot> snapshots, Workspace space)
    {
        var pins = 0;
        var tabs = 0;
        var groups = 0;
        var homes = space.Tabs.Where(tab => tab.IsPin).Select(tab => tab.SharedPinUrl ?? tab.PinHome ?? tab.Url)
            .ToHashSet(StringComparer.Ordinal);
        var open = space.Tabs.Where(tab => !tab.IsPin && !tab.Private).Select(tab => tab.Url).ToHashSet(StringComparer.Ordinal);
        var groupIds = space.Groups.Where(group => !group.PinFolder).DistinctBy(group => group.Name)
            .ToDictionary(group => group.Name, group => group.Id, StringComparer.Ordinal);
        foreach (var snapshot in snapshots)
            foreach (var page in snapshot.Pages)
            {
                var url = page.Url.AbsoluteUri;
                if (!(page.Pinned ? homes : open).Add(url)) continue;
                var tab = new Tab { Url = url, Title = page.Title };
                if (page.Pinned)
                {
                    tab.SetPin(true);
                    pins++;
                }
                else
                {
                    if (page.Group is Token token && snapshot.Groups.TryGetValue(token, out var details))
                    {
                        if (!groupIds.TryGetValue(details.Title, out var id))
                        {
                            var group = new TabGroup { Name = details.Title, Collapsed = details.Collapsed };
                            space.Groups.Add(group);
                            groupIds.Add(group.Name, id = group.Id);
                            groups++;
                        }
                        tab.GroupId = id;
                    }
                    tabs++;
                }
                space.Tabs.Add(tab);
            }
        return new(pins, tabs, groups);
    }

    private ref struct Cursor(ReadOnlySpan<byte> remaining)
    {
        private ReadOnlySpan<byte> bytes = remaining;

        public ReadOnlySpan<byte> Take(int size)
        {
            if (bytes.Length < size) return [];
            var part = bytes[..size];
            bytes = bytes[size..];
            return part;
        }

        public byte? Byte() => Take(1) is { Length: 1 } part ? part[0] : null;
        public ushort? Short() => BinaryPrimitives.TryReadUInt16LittleEndian(Take(2), out var value) ? value : null;
        public int? Int() => BinaryPrimitives.TryReadInt32LittleEndian(Take(4), out var value) ? value : null;

        public Token? GroupToken()
        {
            var part = Take(16);
            return part.Length == 16
                ? new(BinaryPrimitives.ReadUInt64LittleEndian(part), BinaryPrimitives.ReadUInt64LittleEndian(part[8..]))
                : null;
        }

        public string? Text(bool wide)
        {
            if (Int() is not int count || count < 0 || count > bytes.Length / (wide ? 2 : 1)) return null;
            var size = count * (wide ? 2 : 1);
            var part = Take(size);
            Take((4 - size % 4) % 4);
            return (wide ? Encoding.Unicode : Encoding.UTF8).GetString(part);
        }
    }
}
