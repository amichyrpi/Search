using System.Text.Json;
using static Search.Core.ImportArc;

namespace Search.Core;

/// <summary>Read Firefox sessions and join Zen's separate sidebar and tab files by workspace ID.</summary>
internal sealed class ImportGeckoTabs
{
    internal const int MaximumOpen = 300;
    private readonly Dictionary<string, Workspace> spaces = new(StringComparer.Ordinal);
    private readonly Dictionary<(Workspace, string), TabGroup> folders = [];
    private readonly Dictionary<string, Tab> essentials = new(StringComparer.Ordinal);
    private readonly List<(Workspace Space, Tab Tab)> openTabs = [];
    private int pinCount;
    private int unnamed;

    internal int SpaceCount => spaces.Count;
    internal int OpenCount => openTabs.Count;
    internal IReadOnlyList<(Workspace Space, Tab Tab)> OpenTabs => openTabs;
    internal IEnumerable<Tab> Essentials => essentials.Values;

    internal static bool Flag(JsonElement source, string key)
    {
        var value = Get(source, key);
        return value.ValueKind == JsonValueKind.True || value.ValueKind == JsonValueKind.String && value.GetString() == "true" ||
            value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) && number != 0;
    }

    private static bool Normal(JsonElement window) => window.ValueKind == JsonValueKind.Object &&
        !Flag(window, "isPopup") && !Flag(window, "isPrivate") && !Flag(window, "isTaskbarTab");

    internal static IEnumerable<JsonElement> CurrentWindows(JsonElement store) => Array(Get(store, "windows")).Where(Normal);

    internal static JsonElement[] Windows(JsonElement store)
    {
        var windows = CurrentWindows(store).ToArray();
        if (windows.Any(window => Array(Get(window, "tabs")).Any())) return windows;
        var lastClosed = Array(Get(store, "_closedWindows")).FirstOrDefault(Normal);
        return lastClosed.ValueKind == JsonValueKind.Object ? [lastClosed] : windows;
    }

    private static JsonElement CurrentEntry(JsonElement raw)
    {
        var entries = Array(Get(raw, "entries")).Where(item => item.ValueKind == JsonValueKind.Object).ToArray();
        var index = Get(raw, "index");
        var selected = index.ValueKind == JsonValueKind.Number && index.TryGetInt32(out var step) ? step : entries.Length;
        return entries.Length == 0 ? default : entries[Math.Clamp(selected, 1, entries.Length) - 1];
    }

    // Mozilla numbers history entries from one. Reconstruct the visible page
    // of each tab only, without importing private windows or closed history.
    internal static ImportSession.Snapshot ReadFirefox(string folder, int limit)
    {
        var pages = new List<ImportSession.Page>();
        var groups = new Dictionary<ImportSession.Token, ImportSession.Group>();
        var unnamed = 0;
        var found = 0;
        foreach (var path in ImportZen.Stores(folder))
        {
            using var store = ImportZen.OptionalSession(path);
            if (store == null || store.RootElement.ValueKind != JsonValueKind.Object) continue;
            var ordinal = 0;
            foreach (var window in Windows(store.RootElement))
            {
                var windowId = Fnv($"{Path.GetFileName(folder)}/{ordinal++}");
                var metadata = Index(Array(Get(window, "groups")), "id");
                foreach (var raw in Array(Get(window, "tabs")))
                {
                    if (Flag(raw, "isPrivate") || Flag(raw, "zenIsGlance") || Flag(raw, "zenIsEmpty")) continue;
                    var entry = CurrentEntry(raw);
                    if (Page(Text(entry, "url", 32768)) is not { } address || ++found > limit) continue;
                    var pinned = Flag(raw, "pinned") || Flag(raw, "zenEssential");
                    ImportSession.Token? token = null;
                    if (!pinned && Text(raw, "groupId") is { } id && metadata.TryGetValue(id, out var group) &&
                        !Flag(group, "splitView"))
                    {
                        token = new ImportSession.Token(windowId, Fnv(id));
                        if (!groups.ContainsKey(token.Value))
                            groups.Add(token.Value, new(Text(group, "name") ?? $"Group {++unnamed}", Flag(group, "collapsed")));
                    }
                    pages.Add(new(address, Text(entry, "title") ?? address.IdnHost, pinned, token));
                }
            }
            // An empty but valid session is authoritative. Never revive tabs
            // from an older backup when the user has closed them.
            break;
        }
        return new(pages, groups, found);
    }

    private static ulong Fnv(string id)
    {
        var hash = 0xcbf29ce484222325UL;
        foreach (var value in System.Text.Encoding.UTF8.GetBytes(id))
            hash = unchecked((hash ^ value) * 0x100000001b3UL);
        return hash;
    }

    internal void AddSpaces(JsonElement list)
    {
        foreach (var (id, raw) in Index(Array(list).Where(item => item.ValueKind == JsonValueKind.Object).Take(MaximumSpaces), "uuid"))
        {
            if (spaces.Count >= MaximumSpaces) break;
            if (!spaces.ContainsKey(id)) spaces.Add(id, ImportZen.Space(raw));
        }
    }

    internal void AddWindow(JsonElement window, bool pins = true, bool open = true, Workspace? unmatched = null)
    {
        var first = spaces.Values.FirstOrDefault();
        if (first == null && unmatched == null) return;
        if (first == null) pins = false;
        var folderInfo = Index(Array(Get(window, "folders")), "id");
        var groupInfo = Index(Array(Get(window, "groups")), "id");
        var groups = new Dictionary<(Workspace, string), TabGroup>();
        foreach (var raw in Array(Get(window, "tabs")))
        {
            if ((!pins || pinCount >= MaximumTabs) && (!open || OpenCount >= MaximumOpen)) break;
            var essential = Flag(raw, "zenEssential");
            var pinned = essential || Flag(raw, "pinned");
            if (pinned ? !pins || pinCount >= MaximumTabs : !open || OpenCount >= MaximumOpen) continue;
            if (Flag(raw, "zenIsGlance") || Flag(raw, "zenIsEmpty") || Flag(raw, "isPrivate") ||
                Text(raw, "zenLiveFolderItemId") != null) continue;
            var page = CurrentEntry(raw);
            var initial = pinned ? Get(Get(raw, "_zenPinnedInitialState"), "entry") : default;
            if ((Page(Text(initial, "url", 32768)) ?? Page(Text(page, "url", 32768))) is not { } address) continue;
            var title = Text(initial, "title") ?? Text(page, "title") ?? address.IdnHost;
            var tab = new Tab
            {
                Url = address.AbsoluteUri, Name = Text(raw, "zenStaticLabel"), Title = title,
                Pinned = pinned, PinnedAsRow = pinned && !essential,
                PinHome = pinned ? address.AbsoluteUri : null, PinTitle = pinned ? title : null
            };
            if (essential)
            {
                if (essentials.TryAdd(tab.Url, tab)) pinCount++;
                continue;
            }
            var owner = Text(raw, "zenWorkspace") ?? Text(Get(raw, "attributes"), "zen-workspace-id");
            var space = owner != null && spaces.TryGetValue(owner, out var current) ? current : pinned ? first : unmatched ?? first;
            if (space == null) continue;
            var groupId = Text(raw, "groupId");
            if (pinned)
            {
                var chain = new Stack<(string Id, string Name, bool Collapsed)>();
                var seen = new HashSet<string>(StringComparer.Ordinal);
                var live = false;
                for (var id = groupId; id != null && seen.Count < 64 && seen.Add(id) && folderInfo.TryGetValue(id, out var folder);
                    id = Text(folder, "parentId"))
                {
                    if (Flag(folder, "isLiveFolder")) { live = true; break; }
                    if (!Flag(folder, "splitViewGroup"))
                        chain.Push((id, Text(folder, "name") ?? "Folder", Flag(folder, "collapsed")));
                }
                if (live) continue;
                foreach (var entry in chain)
                {
                    if (!folders.TryGetValue((space, entry.Id), out var known))
                    {
                        known = new TabGroup { Name = entry.Name, ParentId = tab.GroupId, Collapsed = entry.Collapsed, PinFolder = true };
                        space.Groups.Add(known);
                        folders.Add((space, entry.Id), known);
                    }
                    tab.GroupId = known.Id;
                }
                pinCount++;
            }
            else
            {
                if (groupId != null && groupInfo.TryGetValue(groupId, out var group) && !Flag(group, "splitView"))
                {
                    if (!groups.TryGetValue((space, groupId), out var known))
                    {
                        known = new TabGroup { Name = Text(group, "name") ?? $"Group {++unnamed}", Collapsed = Flag(group, "collapsed") };
                        groups.Add((space, groupId), known);
                        space.Groups.Add(known);
                    }
                    tab.GroupId = known.Id;
                }
                openTabs.Add((space, tab));
            }
            space.Tabs.Add(tab);
        }
    }

    internal IReadOnlyList<Workspace> Finish(bool sidebarOnly = false)
    {
        if (sidebarOnly) return spaces.Values.ToArray();
        if (spaces.Count == 0) throw new InvalidDataException("This profile doesn't contain readable Zen workspaces.");
        var room = MaximumTabs - pinCount + essentials.Count;
        foreach (var space in spaces.Values)
        {
            var pins = essentials.Values.Take(room).Select(tab => new Tab
            {
                Url = tab.Url, Title = tab.Title, Name = tab.Name, PinHome = tab.Url, PinTitle = tab.Title, Pinned = true
            }).ToArray();
            space.Tabs.InsertRange(0, pins);
            room -= pins.Length;
            PinTree.Normalize(space);
        }
        return spaces.Values.ToList();
    }
}
