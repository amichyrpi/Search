namespace Search.Core;

public readonly record struct PinCell(double X, double Y, double Width, double Height);
public enum DropZone { None, Squares, Listed, Loose }

public static class PinDrop
{
    public static DropZone Zone(double x, double y, double width, double? gridBottom, PinCell? listed)
    {
        if (x < -10 || x > width + 10) return DropZone.None;
        if (y < (gridBottom + 5 ?? 0)) return DropZone.Squares;
        return listed is { Height: > 0 } area && y < area.Y + area.Height + 1 ? DropZone.Listed : DropZone.Loose;
    }

    public static int LooseInsertion(int slot, int carrying) => slot > carrying ? slot + 1 : slot;
    public static int LooseSlot(int insertion, int carrying) => insertion > carrying ? insertion - 1 : insertion;

    public static int RowSlot(double y, IReadOnlyList<double> heights, double gap, (int At, double Height)? ghost = null)
    {
        double top = 0;
        for (var index = 0; index < heights.Count; index++)
        {
            if (ghost is { } space && space.At == index)
            {
                if (y < top + space.Height) return index;
                top += space.Height + gap;
            }
            if (y < top + heights[index] / 2) return index;
            top += heights[index] + gap;
        }
        return heights.Count;
    }

    public static int LocalSlot(int proposed, int count, int shared) =>
        Math.Clamp(proposed, shared, Math.Max(shared, count - 1));

    public static int GridSlot(double x, double y, IReadOnlyList<PinCell> cells)
    {
        var best = double.PositiveInfinity;
        var nearest = 0;
        for (var index = 0; index < cells.Count; index++)
        {
            var cell = cells[index];
            var dx = cell.X + cell.Width / 2 - x;
            var dy = cell.Y + cell.Height / 2 - y;
            var distance = dx * dx + dy * dy;
            if (distance >= best) continue;
            best = distance;
            nearest = index;
        }
        return nearest;
    }

    public static double Radius(PinCorner corner, double side) => side * (corner switch
    {
        PinCorner.Sharp => 2, PinCorner.Boxy => 5, PinCorner.Round => 13, _ => 9
    }) / 34;

    public static double Square(Preferences prefs, bool listed)
    {
        double side = prefs.ArcSidebar && !listed ? prefs.RoomyTabs ? 48 : 46 : prefs.RoomyTabs && prefs.RoomySquares ? 44 : 34;
        return listed ? Math.Round(side * .8) : side;
    }

    public static PinCell[] Cells(int count, double room, Preferences prefs, bool listed = false)
    {
        if (count < 1) return [];
        var arc = prefs.ArcSidebar && !listed;
        double gap = arc ? 7 : 4;
        var square = Square(prefs, listed);
        var wide = !listed && prefs.PinSize == PinSize.Large ? 2 : arc ? 1.35 : 1;
        var fits = (int)((room + gap) / (square * wide + gap));
        var columns = Math.Clamp(fits, 1, 4);
        var rows = (count + columns - 1) / columns;
        var widths = new double[rows];
        var counts = new int[rows];
        for (var i = 0; i < rows; i++)
        {
            var n = counts[i] = count / rows + (i < count % rows ? 1 : 0);
            var places = listed && rows > 1 ? columns : !listed && rows == 1 ? Math.Max(n, Math.Min(3, fits)) : n;
            widths[i] = Math.Max(20, (room - (places - 1) * gap) / places);
        }
        var height = Math.Min(square, widths.Min());
        var cells = new List<PinCell>(count);
        for (var row = 0; row < rows; row++)
            for (var column = 0; column < counts[row]; column++)
                cells.Add(new(column * (widths[row] + gap), row * (height + gap), widths[row], height));
        return cells.ToArray();
    }
}

public sealed partial class Browser
{
    public Tab[] PickedPinTargets(Tab anchor) => Selection.Contains(anchor.Id)
        ? SelectionOrder().Where(tab => Selection.Contains(tab.Id)).ToArray() : [];

    private bool CanSetLocalPin(Tab tab, bool pinned) => Space.Tabs.Contains(tab) && !tab.Private &&
        tab.SharedPinUrl is null && tab.Pinned != pinned;

    private static bool IsPinWebPage(Tab tab) => tab.Url != Address.Blank &&
        Uri.TryCreate(tab.Url, UriKind.Absolute, out var address) &&
        (Address.IsWebContent(address) || tab.IsExtensionOptions(address));

    private Tab[]? PinnableSplit(Tab tab)
    {
        if (SplitOf(tab) is not { Count: >= 2 } split) return null;
        var members = SplitMembers(tab);
        return members.Length == split.Count && members.All(member => CanSetLocalPin(member, pinned: true) &&
            (IsPinWebPage(member) || Address.IsInternal(member.Url))) ? members : null;
    }

    public bool CanPinSplit(Tab tab) => PinnableSplit(tab) != null;

    public bool CanChangePins(Tab[] tabs, bool pinned) => tabs.Length > 0 && (pinned
        ? tabs.Length == 1 && CanPinSplit(tabs[0]) || tabs.All(tab => CanSetLocalPin(tab, pinned: true) && IsPinWebPage(tab))
        : tabs.SelectMany(PinUnit).All(tab => CanSetLocalPin(tab, pinned: false)));

    public bool SetPins(Tab[] tabs, bool pinned, bool listed = false)
    {
        if (listed && !prefs.ShowsPinRows || !CanChangePins(tabs, pinned)) return false;
        Tab[] moving;
        if (pinned)
        {
            var plans = tabs.Select(tab => (Tab: tab, Split: PinnableSplit(tab))).ToArray();
            foreach (var (tab, split) in plans)
                if (split == null) RemoveSplitMember(tab);
            moving = plans.SelectMany(plan => plan.Split ?? [plan.Tab]).Distinct().ToArray();
        }
        else moving = tabs.SelectMany(PinUnit).Distinct().ToArray();
        var previous = moving.Select(tab => tab.GroupId).ToArray();
        if (!pinned) PinTree.Leaving(Space, moving);
        foreach (var tab in moving) tab.SetPin(pinned, listed);
        Space.Tabs.RemoveAll(moving.Contains);
        Space.Tabs.InsertRange(AfterPins(includeRows: !pinned || listed), moving);
        ForgetCloseUndo();
        ForgetSplitUndo();
        RemoveEmptyGroups(previous);
        Selection.Clear();
        return true;
    }

    public bool CanChangePinDisplay(Tab tab) => prefs.ShowsPinRows && tab.Pinned && !tab.Private &&
        tab.SharedPinUrl is null && Space.Tabs.Contains(tab) &&
        (SplitOf(tab) == null || PinUnit(tab).Count > 1);

    public bool ChangePinDisplay(Tab tab, bool listed) => CanChangePinDisplay(tab) && tab.PinnedAsRow != listed &&
        DropTab(tab, listed ? DropZone.Listed : DropZone.Squares, listed ? 0 : int.MaxValue);

    private int AfterPins(bool includeRows) => Space.Tabs.FindLastIndex(tab =>
        tab.SharedPinUrl != null || tab.Pinned && (includeRows || !tab.PinnedAsRow)) + 1;

    public IReadOnlyList<Tab> PinUnit(Tab tab)
    {
        var ids = Space.Splits.Find(split => split.Contains(tab.Id));
        if (ids is null) return [tab];
        var tabs = ids.Select(id => Space.Tabs.Find(item => item.Id == id)).OfType<Tab>().ToList();
        return tabs.Count == ids.Count && (tabs.All(item => item.Pinned) ||
            tabs.All(item => item.SharedPinId != null)) ? tabs : [tab];
    }

    public bool DropTab(Tab tab, DropZone zone, int slot, Guid? folder = null, Tab? afterPin = null) =>
        DropTab(tab, zone, slot, folder, null, afterPin);

    public bool PlaceTab(Tab tab, RowDestination destination) => !tab.IsPin &&
        DropTab(tab, DropZone.Loose, int.MaxValue, destination.Group, destination);

    private bool CarriesLooseSelection(Tab tab) =>
        !tab.IsPin && Selection.Count > 1 && Selection.Contains(tab.Id);

    private bool DropTab(Tab tab, DropZone zone, int slot, Guid? folder, RowDestination? destination, Tab? afterPin = null)
    {
        if (zone == DropZone.None || !Space.Tabs.Contains(tab) || tab.SharedPinUrl is not null) return false;
        var pin = zone != DropZone.Loose;
        // A selected block also travels together between ordinary ungrouped rows.
        var carryPicks = !pin && CarriesLooseSelection(tab);
        var blockMove = carryPicks ||
            destination.HasValue || folder.HasValue || tab.GroupId.HasValue ||
            zone == DropZone.Listed && prefs.PinFolders && Space.Groups.Exists(group => group.PinFolder);
        var split = Space.Splits.Find(ids => ids.Contains(tab.Id));
        if (!pin && folder != null && (tab.Private || !Space.Groups.Exists(group => group.Id == folder && !group.PinFolder))) return false;
        if (folder != null && (pin && split != null || Space.Groups.Exists(group => group.Id == folder && group.IsLive))) return false;
        bool CanPin(Tab item) => !item.Private && item.SharedPinUrl is null &&
            (item.Pinned || !Address.IsInternal(item.Url)) &&
            (!folder.HasValue || SplitOf(item) == null);
        var unit = pin || blockMove ? SplitMembers(tab) : PinUnit(tab).ToArray();
        if (pin && !unit.All(CanPin)) return false;

        var before = blockMove ? MoveScene.Capture(Space) : null;
        var moving = blockMove ? TabsForMove(tab, item => pin ? CanPin(item) : !item.IsPin)
            .SelectMany(SplitMembers).Concat(unit).ToHashSet() : unit.ToHashSet();
        if (pin && !moving.All(CanPin) || moving.Any(item => item.SharedPinUrl != null) ||
            folder != null && moving.Any(item => item.Private)) return false;
        // The guide identifies a stationary row. If it disappeared or changed
        // groups before release, never substitute the tab now at its index.
        Tab? anchor = null;
        if (destination is { Member: Guid id } place)
        {
            var target = Space.Tabs.Find(item => item.Id == id && !item.IsPin && item.GroupId == folder);
            if (target == null || moving.Contains(target)) return false;
            var row = SplitMembers(target);
            anchor = place.After ? row[^1] : row[0];
            if (moving.Contains(anchor)) return false;
        }
        var candidates = Space.Tabs.Where(item => !unit.Contains(item) && item.SharedPinUrl is null && (zone switch
        {
            DropZone.Squares => item.Pinned && (!prefs.ShowsPinRows || !item.PinnedAsRow),
            DropZone.Listed => item.Pinned && item.PinnedAsRow && item.GroupId == folder,
            _ => !item.Pinned && item.GroupId == folder
        })).Where(item => !item.Pinned || PinUnit(item)[0] == item).ToArray();
        var next = candidates.Skip(Math.Max(0, slot)).FirstOrDefault(item => !moving.Contains(item));
        var end = candidates.LastOrDefault(item => !moving.Contains(item));
        var ordered = blockMove ? Space.Tabs.Where(moving.Contains).ToArray() : unit;
        var previous = ordered.Select(item => item.GroupId).ToArray();
        if (afterPin != null && (zone != DropZone.Listed || !candidates.Contains(afterPin) || moving.Contains(afterPin)))
            return false;
        PinTree.Leaving(Space, moving);
        Space.Tabs.RemoveAll(moving.Contains);
        var index = anchor != null ? Space.Tabs.IndexOf(anchor) + (destination?.After == true ? 1 : 0) :
            next != null ? Space.Tabs.IndexOf(next) :
            end != null ? Space.Tabs.IndexOf(PinUnit(end)[^1]) + 1 :
            pin ? AfterPins(includeRows: false) : Space.Tabs.Count;
        if (!pin && folder != null && anchor == null && end == null)
        {
            // Moving every member leaves the heading as the only stationary
            // reference. Keep its place before later groups and loose tabs.
            var later = Space.Groups.SkipWhile(group => group.Id != folder).Skip(1).Select(group => group.Id).ToHashSet();
            var following = Space.Tabs.FindIndex(item => !item.IsPin && (item.GroupId is not Guid id || later.Contains(id)));
            if (following >= 0) index = following;
        }
        foreach (var item in ordered) item.SetPin(pin, zone == DropZone.Listed, folder);
        Space.Tabs.InsertRange(index, ordered);
        // Immediately below a pin means ahead of folders in the same gap.
        if (afterPin != null)
        {
            var key = PinTree.Key(PinUnit(afterPin)[^1]);
            foreach (var heading in Space.Groups.Where(item => item.ParentId == folder && item.AfterPin == key))
                heading.AfterPin = PinTree.Key(ordered[^1]);
        }
        if (zone == DropZone.Listed && prefs.PinFolders) PinTree.Arrange(Space);
        if (!pin && folder != null && Space.Groups.Find(group => group.Id == folder) is { } entered)
            entered.Collapsed = false;
        if (before != null)
        {
            RemoveEmptyGroups(previous);
            RememberTabMove(before, preserveSelection: carryPicks && previous.All(group => group == folder));
        }
        return true;
    }
}
