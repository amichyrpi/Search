namespace Search.Core;

public static class PinTree
{
    public const int MaxDepth = 5;

    // Keep the first occurrence of an ID. Walk up once per chain so a deepest-first import
    // cannot make the normalization quadratic or exhaust the call stack.
    public static void Normalize(Workspace space)
    {
        space.Groups = space.Groups.DistinctBy(group => group.Id).ToList();
        var groups = space.Groups.ToDictionary(group => group.Id);
        foreach (var group in space.Groups)
            if (group.ParentId is Guid id && (id == group.Id || !groups.TryGetValue(id, out var parent) ||
                parent.IsLive || group.PinFolder != parent.PinFolder)) group.ParentId = null;
        var depth = new Dictionary<Guid, int>();
        foreach (var start in space.Groups)
        {
            if (depth.ContainsKey(start.Id)) continue;
            var path = new Stack<TabGroup>();
            var seen = new HashSet<Guid>();
            var cursor = start;
            while (!depth.ContainsKey(cursor.Id) && seen.Add(cursor.Id))
            {
                path.Push(cursor);
                if (cursor.ParentId is not Guid parent) break;
                cursor = groups[parent];
            }
            if (cursor.ParentId != null && seen.Contains(cursor.Id))
            {
                cursor.ParentId = null;
                depth[cursor.Id] = 1;
            }
            while (path.TryPop(out var entry))
            {
                if (entry.PinFolder && entry.ParentId is Guid parent && depth[parent] >= MaxDepth)
                    entry.ParentId = groups[parent].ParentId;
                depth[entry.Id] = entry.ParentId is Guid p ? depth[p] + 1 : 1;
            }
        }
        foreach (var tab in space.Tabs)
            if (tab.GroupId is Guid id && (!groups.TryGetValue(id, out var group) || group.IsLive)) tab.GroupId = null;
    }

    public static IReadOnlyList<Guid> Ancestors(Workspace space, Guid id)
    {
        var result = new List<Guid>();
        var seen = new HashSet<Guid> { id };
        while (space.Groups.Find(group => group.Id == id)?.ParentId is Guid parent && seen.Add(parent))
        {
            result.Add(parent);
            id = parent;
        }
        return result;
    }

    public static HashSet<Guid> Subtree(Workspace space, Guid id)
    {
        var ids = new HashSet<Guid>();
        if (!space.Groups.Exists(group => group.Id == id)) return ids;
        var byParent = space.Groups.ToLookup(group => group.ParentId);
        var stack = new Stack<Guid>();
        stack.Push(id);
        while (stack.TryPop(out var current))
            if (ids.Add(current))
                foreach (var child in byParent[current]) stack.Push(child.Id);
        return ids;
    }

    public static int Depth(Workspace space, Guid id) => Ancestors(space, id).Count + 1;

    public static bool CanMake(Workspace space, Guid? parent) => parent is null ||
        space.Groups.Exists(folder => folder.PinFolder && !folder.IsLive && folder.Id == parent) && Depth(space, parent.Value) < MaxDepth;

    public static bool CanMove(Workspace space, Guid id, Guid? parent)
    {
        if (!space.Groups.Exists(group => group.Id == id && group.PinFolder)) return false;
        if (parent is null) return true;
        if (!CanMake(space, parent)) return false;
        var moving = Subtree(space, id);
        if (moving.Contains(parent.Value)) return false;
        var height = moving.Max(child => Depth(space, child)) - Depth(space, id) + 1;
        return Depth(space, parent.Value) + height <= MaxDepth;
    }

    internal static Guid Key(Tab pin) => pin.LivePinId ?? pin.Id;

    public static bool Move(Workspace space, Guid id, Guid? parent, Guid? before = null,
        Tab? beside = null, bool after = false)
    {
        if (id == before || !CanMove(space, id, parent)) return false;
        var folder = space.Groups.First(group => group.Id == id);
        var next = space.Groups.Find(group => group.Id == before && group.ParentId == parent && group.PinFolder);
        if (before != null && (next is null || beside != null)) return false;
        var siblings = space.Tabs.Where(tab => tab.Pinned && tab.PinnedAsRow && tab.GroupId == parent).ToList();
        var previous = siblings.LastOrDefault();
        if (beside != null)
        {
            if (!siblings.Contains(beside)) return false;
            // A split occupies one row. Keep the gap outside the entire split.
            var split = space.Splits.Find(ids => ids.Contains(beside.Id));
            bool Hit(Tab tab) => tab == beside || split?.Contains(tab.Id) == true;
            var index = after ? siblings.FindLastIndex(Hit) : siblings.FindIndex(Hit) - 1;
            previous = index < 0 ? null : siblings[index];
        }
        var anchor = next != null ? next.AfterPin : previous == null ? (Guid?)null : Key(previous);
        space.Groups.Remove(folder);
        folder.ParentId = parent;
        folder.AfterPin = anchor;
        if (beside != null && after)
            next = space.Groups.Find(item => item.PinFolder && item.ParentId == parent && item.AfterPin == anchor);
        space.Groups.Insert(next is null ? space.Groups.Count : space.Groups.IndexOf(next), folder);
        Arrange(space);
        return true;
    }

    // When pins leave, their headings stay in place, in the order seen on
    // screen. Several consecutive pins can leave in the same selection.
    internal static void Leaving(Workspace space, IEnumerable<Tab> moving)
    {
        if (!space.Groups.Any(group => group.AfterPin != null)) return;
        var pins = moving.Where(pin => pin.PinnedAsRow).ToHashSet();
        var following = space.Groups.Where(group => group.PinFolder && group.AfterPin != null)
            .ToLookup(group => (group.ParentId, group.AfterPin));
        var reanchored = new List<TabGroup>();
        foreach (var siblings in space.Tabs.Where(tab => tab.PinnedAsRow).GroupBy(tab => tab.GroupId))
        {
            Guid? previous = null;
            foreach (var pin in siblings)
            {
                if (!pins.Contains(pin)) { previous = Key(pin); continue; }
                foreach (var folder in following[(pin.GroupId, Key(pin))])
                {
                    folder.AfterPin = previous;
                    reanchored.Add(folder);
                }
            }
        }
        if (reanchored.Count == 0) return;
        var moved = reanchored.ToHashSet();
        space.Groups.RemoveAll(moved.Contains);
        space.Groups.AddRange(reanchored);
    }

    public static void Remove(Workspace space, TabGroup group)
    {
        if (!space.Groups.Remove(group)) return;
        foreach (var tab in space.Tabs.Where(tab => tab.GroupId == group.Id)) tab.GroupId = group.ParentId;
        foreach (var child in space.Groups.Where(child => child.ParentId == group.Id))
        {
            child.ParentId = group.ParentId;
            child.AfterPin ??= group.AfterPin;
        }
        if (group.PinFolder) Arrange(space);
    }

    internal readonly record struct Line(int Depth, TabGroup? Tint, TabGroup? Folder = null,
        Tab? Pin = null, FeedItem? Post = null);

    // The column and tab keys walk the same tree. Only the column hides
    // folded rows. A hidden heading cannot override its visible parent's tint.
    internal static IEnumerable<Line> Lines(Workspace space, IEnumerable<Tab> pins,
        Func<Tab, TabGroup, bool>? keepFolded = null, bool localGaps = true)
    {
        var folders = space.Groups.Where(group => group.PinFolder).ToArray();
        var children = folders.ToLookup(group => group.ParentId);
        var parents = folders.Where(group => !group.IsLive).Select(group => group.Id).ToHashSet();
        var rows = pins.ToLookup(tab => tab.GroupId is Guid id && parents.Contains(id) ? tab.GroupId : null);
        var visited = new HashSet<Guid>();
        IEnumerable<Line> Walk(Guid? parent, int depth, TabGroup? tint, TabGroup? folded)
        {
            var siblings = rows[parent];
            var keys = localGaps && children[parent].Any(group => group.AfterPin != null)
                ? siblings.Select(Key).ToHashSet() : null;
            var headings = children[parent].ToLookup(group =>
                group.AfterPin is Guid key && keys?.Contains(key) == true ? group.AfterPin : null);
            IEnumerable<Line> Draw(TabGroup group)
            {
                if (!visited.Add(group.Id)) yield break;
                var colour = folded == null && group.FolderColour is int index &&
                    index > 0 && index < SpacePalette.Names.Length ? group : tint;
                if (folded == null) yield return new(depth, colour, Folder: group);
                if (group.IsLive)
                {
                    if (folded == null && !group.Collapsed && keepFolded != null)
                        foreach (var post in group.Items ?? []) yield return new(depth + 1, colour, Post: post);
                    yield break;
                }
                var hidden = folded ?? (group.Collapsed && keepFolded != null ? group : null);
                foreach (var line in Walk(group.Id, depth + 1, colour, hidden)) yield return line;
            }
            foreach (var group in headings[null])
                foreach (var line in Draw(group)) yield return line;
            foreach (var tab in siblings)
            {
                if (folded == null || keepFolded!(tab, folded)) yield return new(depth, tint, Pin: tab);
                foreach (var group in headings[Key(tab)])
                    foreach (var line in Draw(group)) yield return line;
            }
        }
        foreach (var line in Walk(null, 0, null, null)) yield return line;
        foreach (var orphan in rows.Where(row => row.Key is Guid key && !visited.Contains(key)))
            foreach (var tab in orphan) yield return new(0, null, Pin: tab);
    }

    public static IEnumerable<Tab> Ordered(Workspace space, IEnumerable<Tab> pins) =>
        Lines(space, pins).Select(line => line.Pin).OfType<Tab>();

    internal static void Arrange(Workspace space)
    {
        if (!space.Groups.Any(group => group.PinFolder)) return;
        Arrange(space, space.Tabs, localGaps: true);
    }

    internal static void Arrange(Workspace space, List<Tab> tabs, bool localGaps)
    {
        var listed = tabs.Where(tab => tab.Pinned && tab.PinnedAsRow);
        var ordered = Lines(space, listed, localGaps: localGaps).Select(line => line.Pin).OfType<Tab>().ToArray();
        for (int i = 0, j = 0; i < tabs.Count; i++)
            if (tabs[i] is { Pinned: true, PinnedAsRow: true }) tabs[i] = ordered[j++];
    }
}

public sealed partial class Browser
{
    public IReadOnlyList<Tab> FolderPages(Guid group)
    {
        if (!prefs.PinFolderPeek || Space.Groups.Find(item => item.Id == group) is not { Collapsed: true, IsLive: false } folder ||
            folder.PinFolder && (!prefs.PinFolders || !prefs.ShowsPinRows)) return [];
        var visible = Space.Panes;
        return Space.Tabs.Where(tab => tab.GroupId == group && tab.Pinned == folder.PinFolder)
            .OrderByDescending(tab => visible.Contains(tab.Id) ? DateTimeOffset.MaxValue : tab.Looked ? tab.LastUsed : (DateTimeOffset?)null)
            .ToArray();
    }
}
