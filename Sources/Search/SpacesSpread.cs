using System.Text.Json.Serialization;

namespace Search.Core;

public sealed partial class Preferences
{
    [JsonPropertyName("spaces.spread")] public bool SpacesSpread { get; set; }
    [JsonPropertyName("spaces.spreadPages")] public bool SpacesSpreadPages { get; set; }
    [JsonIgnore] public bool ShowsSpacesSpread => UsesSpaces && SpacesSpread;
}

public enum SpreadPlace { Spaces, Bookmarks, Downloads, Settings, History, Archive }

public static class SpreadLayout
{
    public const double TrayWidth = 84;
    public const double PanelWidth = 200;
    public const double Gap = 10;

    public static double Width(int count, double least, double across, SpreadPlace place)
    {
        var pageWidth = place switch
        {
            SpreadPlace.Bookmarks or SpreadPlace.Archive => 460,
            SpreadPlace.Downloads => 420,
            SpreadPlace.Settings => 600,
            SpreadPlace.History => 480,
            _ => 0
        };
        var step = PanelWidth + Gap;
        var panels = Math.Max(0, count) * step;
        var whole = TrayWidth + (place == SpreadPlace.Spaces ? panels : Math.Max(panels, pageWidth + Gap));
        if (across <= 0) return Math.Max(least, whole);
        var most = Math.Max(0, across - Math.Max(320, Math.Round(across / 2, MidpointRounding.AwayFromZero)));
        if (whole <= most) return Math.Max(least, whole);
        if (place != SpreadPlace.Spaces) return Math.Max(least, most);
        var shown = Math.Max(1, Math.Floor((most - TrayWidth - PanelWidth / 2) / step));
        return Math.Max(least, Math.Min(TrayWidth + shown * step + PanelWidth / 2, most));
    }
}

public sealed partial class Browser
{
    // Predict the object ExchangeSharedPins will install without moving it or
    // creating a WebView. The destination's selected row is mapped by pin URL.
    public Tab? SharedTabInSpread(Workspace destination, string url)
    {
        var local = SharedPinIn(destination, url);
        if (!ReusesSharedPins || destination == Space || destination.SeparateSignIns) return local;
        return ReusableSharedPin(destination, url, local, SharedPinOwner(destination), Space)?.Tab ?? local;
    }

    public bool MoveSpaceInSpread(Workspace source, Workspace target)
    {
        var spaces = Session.Spaces;
        var index = spaces.IndexOf(target);
        if (!SpreadCanEdit(source) || source == target || index < 0 || source.Profile != target.Profile) return false;
        spaces.Remove(source);
        spaces.Insert(index, source);
        return true;
    }

    public TabGroup? NewGroupInSpread(Workspace space)
    {
        if (!SpreadCanEdit(space)) return null;
        var group = new TabGroup { Name = $"Group {space.Groups.Count(item => !item.PinFolder) + 1}" };
        space.Groups.Add(group);
        return group;
    }

    public bool CloseInSpread(Workspace space, Tab tab)
    {
        if (!SpreadCanEdit(space) || tab.IsPin || !space.Tabs.Contains(tab)) return false;
        if (space == Space) CloseOne(tab);
        else
        {
            if (!tab.Private && !Address.IsInternal(tab.Url)) RememberClosed(space, tab, space.Tabs.IndexOf(tab));
            RemoveSpreadTab(space, tab);
            Switcher.Forget(tab.Id);
        }
        RemoveEmptySpreadGroup(space, tab.GroupId);
        return true;
    }

    public bool MoveGroupInSpread(Workspace source, TabGroup group, Workspace target, TabGroup? onto)
    {
        if (!CanMoveGroupInSpread(source, group, target)) return false;
        if (source == target)
        {
            if (onto is null || onto.PinFolder || onto == group || !source.Groups.Contains(onto)) return false;
            var position = source.Groups.IndexOf(onto);
            source.Groups.Remove(group);
            source.Groups.Insert(position, group);
            return true;
        }

        var members = source.Tabs.Where(tab => tab.GroupId == group.Id).ToArray();
        source.Groups.Remove(group);
        group.ParentId = null;
        target.Groups.Add(group);
        TransferSpreadTabs(source, target, members, target.Tabs.Count, group, activate: false);
        return true;
    }

    public bool CanMoveGroupInSpread(Workspace source, TabGroup group, Workspace target) =>
        SpreadCanEdit(source) && SpreadCanEdit(target) && !group.PinFolder && source.Groups.Contains(group) &&
        (source == target || !target.Groups.Any(item => item.Id == group.Id) &&
            source.Tabs.Where(tab => tab.GroupId == group.Id).All(tab => CanTransferSpreadTab(tab, target)));

    public Tab[] SpreadMoveUnit(Workspace source, Tab tab, bool wholeSplit = true)
    {
        var split = wholeSplit ? source.Splits.Find(members => members.Contains(tab.Id)) : null;
        return split == null ? [tab] : source.Tabs.Where(item => split.Contains(item.Id)).ToArray();
    }

    public bool CanMoveTabInSpread(Workspace source, Tab tab, Workspace target, bool wholeSplit = true) =>
        SpreadCanEdit(source) && SpreadCanEdit(target) && source.Tabs.Contains(tab) &&
        SpreadMoveUnit(source, tab, wholeSplit).All(item => source == target ? !item.IsPin : CanTransferSpreadTab(item, target));

    private static bool CanTransferSpreadTab(Tab tab, Workspace target) => !tab.IsPin && !tab.Private &&
        !Address.IsInternal(tab.Url) && !tab.Url.StartsWith("chrome-extension:", StringComparison.OrdinalIgnoreCase) &&
        !target.Tabs.Exists(item => item.Id == tab.Id);

    public bool MoveTabInSpread(Workspace source, Tab tab, Workspace target, TabGroup? group = null, Tab? onto = null,
        bool wholeSplit = true, bool activate = false)
    {
        if (!CanMoveTabInSpread(source, tab, target, wholeSplit) || onto?.IsPin == true ||
            (onto != null && !target.Tabs.Contains(onto)) ||
            (group != null && (group.PinFolder || !target.Groups.Contains(group)))) return false;
        var moving = SpreadMoveUnit(source, tab, wholeSplit);
        var anchor = onto == null ? [] : SpreadMoveUnit(target, onto);
        if (anchor.Any(moving.Contains)) return false;
        if (source == target)
        {
            var previousGroups = moving.Select(item => item.GroupId).Distinct().ToArray();
            var insertAfter = onto != null && tab.GroupId == group?.Id &&
                source.Tabs.IndexOf(moving[0]) < source.Tabs.IndexOf(anchor[0]);
            foreach (var item in moving) source.Tabs.Remove(item);
            var index = insertAfter ? target.Tabs.IndexOf(anchor[^1]) + 1 : SpreadTabIndex(target, group, anchor.FirstOrDefault());
            foreach (var item in moving) item.GroupId = group?.Id;
            source.Tabs.InsertRange(index, moving);
            foreach (var previous in previousGroups) RemoveEmptySpreadGroup(source, previous);
        }
        else
        {
            TransferSpreadTabs(source, target, moving, SpreadTabIndex(target, group, anchor.FirstOrDefault()), group, activate);
        }
        if (group != null) group.Collapsed = false;
        return true;
    }

    private bool SpreadCanEdit(Workspace space) => !Session.PrivateWindow && Session.Spaces.Contains(space);

    private static void RemoveEmptySpreadGroup(Workspace space, Guid? id)
    {
        if (id.HasValue && !space.Tabs.Any(tab => tab.GroupId == id) && !space.Groups.Any(group => group.ParentId == id))
            space.Groups.RemoveAll(group => group.Id == id && !group.PinFolder);
    }

    private static void RemoveSpreadTab(Workspace space, Tab tab)
    {
        var index = space.Tabs.IndexOf(tab);
        var split = space.Splits.Find(members => members.Contains(tab.Id));
        var partner = split?.FirstOrDefault(id => id != tab.Id);
        if (split != null)
        {
            var shape = space.ShapeFor(split);
            var focus = split.FirstOrDefault(id => space.SplitFocus?.Contains(id) == true);
            RemoveSplit(space, split);
            RestoreSpreadSplit(space, shape, split.Where(id => id != tab.Id).ToHashSet(), focus);
        }
        space.Tabs.RemoveAt(index);
        foreach (var item in space.Tabs.Where(item => item.OpenedFrom == tab.Id)) item.OpenedFrom = null;
        tab.OpenedFrom = null;
        if (space.ActiveId != tab.Id) return;
        var fallback = space.Tabs.Skip(index).FirstOrDefault(item => !item.IsPin && !item.PutDown) ??
            space.Tabs.Take(index).LastOrDefault(item => !item.IsPin && !item.PutDown) ?? space.Tabs.FirstOrDefault();
        space.ActiveId = partner is Guid id && id != Guid.Empty ? id : fallback?.Id;
    }

    private static int SpreadTabIndex(Workspace space, TabGroup? group, Tab? onto)
    {
        if (onto != null) return space.Tabs.IndexOf(onto);
        if (group == null) return space.Tabs.Count;
        var last = space.Tabs.FindLastIndex(tab => !tab.IsPin && tab.GroupId == group.Id);
        if (last >= 0) return last + 1;
        return space.Tabs.FindLastIndex(tab => tab.IsPin) + 1;
    }

    private void TransferSpreadTabs(Workspace source, Workspace target, Tab[] tabs, int index, TabGroup? group, bool activate)
    {
        if (tabs.Length == 0) return;
        var ids = tabs.Select(tab => tab.Id).ToHashSet();
        var remaining = source.Tabs.Where(tab => !ids.Contains(tab.Id)).Select(tab => tab.Id).ToHashSet();
        var previousGroups = tabs.Select(tab => tab.GroupId).Distinct().ToArray();
        var front = source.Active;
        var destinationFocus = front != null && ids.Contains(front.Id) ? front.Id : tabs[0].Id;
        if (front != null && ids.Contains(front.Id))
        {
            var at = source.Tabs.IndexOf(front);
            bool Available(Tab tab) => remaining.Contains(tab.Id) && !tab.IsPin && !tab.PutDown;
            source.ActiveId = source.Tabs.Skip(at + 1).FirstOrDefault(Available)?.Id ??
                source.Tabs.Take(at).LastOrDefault(Available)?.Id ?? source.Tabs.Find(tab => remaining.Contains(tab.Id))?.Id;
        }

        foreach (var split in source.Splits.Where(split => split.Any(ids.Contains)).ToArray())
        {
            var shape = source.ShapeFor(split);
            var focus = front != null && split.Contains(front.Id) ? front.Id :
                split.FirstOrDefault(id => source.SplitFocus?.Contains(id) == true);
            var carried = RestoreSpreadSplit(target, shape, ids, focus);
            if (carried && shape.Tabs.Contains(destinationFocus) && ids.Contains(focus)) destinationFocus = focus;
            RemoveSplit(source, split);
            RestoreSpreadSplit(source, shape, remaining, focus);
            if (tabs.Length == 1 && front == tabs[0])
                source.ActiveId = split.Where(remaining.Contains).Select(id => (Guid?)id).FirstOrDefault() ?? source.ActiveId;
        }

        if (source == Space || target == Space)
        {
            ForgetCloseUndo();
            ForgetSplitUndo();
        }
        if (source == Space) Selection.ExceptWith(ids);
        source.Tabs.RemoveAll(tab => ids.Contains(tab.Id));
        foreach (var tab in source.Tabs.Where(tab => tab.OpenedFrom is Guid opener && ids.Contains(opener))) tab.OpenedFrom = null;
        foreach (var tab in tabs)
        {
            tab.GroupId = group?.Id;
            if (tab.OpenedFrom is Guid opener && !ids.Contains(opener)) tab.OpenedFrom = null;
        }
        target.Tabs.InsertRange(index, tabs);
        if (activate || target.ActiveId == null) target.ActiveId = destinationFocus;
        foreach (var previous in previousGroups) RemoveEmptySpreadGroup(source, previous);
    }

    private static bool RestoreSpreadSplit(Workspace space, SplitShape shape, IReadOnlySet<Guid> members, Guid? focus)
    {
        var ids = shape.Tabs.Where(members.Contains).ToList();
        if (ids.Count < 2) return false;
        space.Splits.Add(ids);
        space.SetSplitShape(ids.Count == shape.Tabs.Length ? shape : shape.Retain(members));
        if (focus is Guid focused && ids.Contains(focused)) space.RememberSplitFocus(focused);
        return true;
    }
}
