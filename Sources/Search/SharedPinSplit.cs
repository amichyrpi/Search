namespace Search.Core;

public sealed partial class Browser
{
    public event Action<string, Guid?, IReadOnlySet<Guid>?>? SharedPinsChanged;
    public event Action<Tab>? SharedPinRemoved;

    public bool CanSharePinnedSplit(Tab tab) => prefs.UsesSpaces && !Session.PrivateWindow &&
        ShareableSplit(tab) is not null;

    private Tab[]? ShareableSplit(Tab tab)
    {
        var members = SplitMembers(tab);
        return SplitOf(tab) is { Count: >= 2 and <= SplitLayout.Limit } split && members.Length == split.Count &&
            members.All(member => member.Pinned && !member.Private && member.SharedPinUrl == null &&
                SharedPinAddress(member.PinHome ?? member.Url, splitMember: true) != null)
            ? members : null;
    }

    public static Uri? SharedPinAddress(string? value, bool splitMember) =>
        ImportArc.Page(value) ?? (splitMember && Uri.TryCreate(value, UriKind.Absolute, out var address) &&
            (address.IsFile || Address.IsInternal(address.AbsoluteUri)) ? address : null);

    public bool SharePinnedSplit(Tab tab)
    {
        if (!CanSharePinnedSplit(tab) || ShareableSplit(tab) is not { } members ||
            library?.Invoke(Space.Profile) is not { } data || SplitOf(tab) is not { } split) return false;
        var shape = Space.ShapeFor(split);
        PinTree.Leaving(Space, members);
        var ids = new Guid[members.Length];
        for (var index = 0; index < members.Length; index++)
        {
            var member = members[index];
            var id = member.SyncPinId ?? member.LivePinId ?? member.Id;
            if (data.SharedPins.Any(pin => pin.Id == id)) id = Guid.NewGuid();
            var pin = new SpacesExport.Pin(member.Name ?? member.PinTitle ?? member.Label,
                SharedPinAddress(member.PinHome ?? member.Url, splitMember: true)!.AbsoluteUri, member.PinnedAsRow)
                { Id = id, Letter = member.PinLetter };
            data.SharedPins.Add(pin);
            ids[index] = id;
            AdoptSharedPin(member, pin);
        }
        (data.SharedSplits ??= []).Add(shape with { Tabs = ids });
        ForgetSplitUndo();
        NotifySharedPinsChanged();
        return true;
    }

    public bool TakeSharedPinOut(SpacesExport.Pin pin, bool keepHere)
    {
        if (Session.PrivateWindow || library?.Invoke(Space.Profile) is not { } data ||
            !data.SharedPins.Contains(pin)) return false;
        var shape = pin.Id is Guid id ? data.SharedSplits?.Find(split => split?.IsValid == true && split.Tabs.Contains(id)) : null;
        var definitions = shape == null ? [pin] :
            shape.Tabs.Select(id => data.SharedPins.Find(item => item.Id == id)).OfType<SpacesExport.Pin>().ToArray();
        var members = definitions.Select(SharedPage).OfType<Tab>().ToArray();
        var ids = definitions.Select(item => item.Id).OfType<Guid>().ToHashSet();
        if (keepHere && members.Length == 0) members = [MakeSharedPage(pin)];
        for (var i = 0; i < members.Length; i++)
        {
            var member = members[i];
            var definition = definitions.First(item => item.Key == member.SharedPinKey);
            member.SetPin(keepHere, definition.Listed);
        }
        MoveOutOfSharedPins(Space, members, keepHere);
        data.SharedPins.RemoveAll(definitions.Contains);
        if (shape != null) data.SharedSplits!.Remove(shape);
        if (data.SharedSplits is { Count: 0 }) data.SharedSplits = null;
        ForgetSplitUndo();
        NotifySharedPinsChanged(keepHere ? Space.Id : null, ids);
        return true;
    }

    private static void MoveOutOfSharedPins(Workspace space, Tab[] members, bool keepHere)
    {
        if (members.Length == 0) return;
        space.Tabs.RemoveAll(members.Contains);
        var index = space.Tabs.FindLastIndex(tab => keepHere ? tab.SharedPinUrl != null : tab.IsPin);
        space.Tabs.InsertRange(index + 1, members);
    }

    public Tab? SharedPage(SpacesExport.Pin pin) => SharedPinIn(Space, pin.Key);

    public bool UpdateSharedPin(Tab tab, Func<SpacesExport.Pin, SpacesExport.Pin> update)
    {
        if (tab.SharedPinKey is not { } key || !Space.Tabs.Contains(tab) || library?.Invoke(Space.Profile) is not { } data) return false;
        var index = data.SharedPins.FindIndex(pin => pin.Key == key);
        if (index < 0) return false;
        data.SharedPins[index] = update(data.SharedPins[index]);
        NotifySharedPinsChanged();
        return true;
    }

    private void NotifySharedPinsChanged(Guid? localSpace = null, IReadOnlySet<Guid>? returning = null)
    {
        ReconcileSharedPins(localSpace, returning);
        SharedPinsChanged?.Invoke(Space.Profile, localSpace, returning);
    }

    // The library shape uses pin IDs. Each row keeps its own tab IDs, active
    // page and last-focused pane, even when it uses a separate sign-in store.
    public bool ReconcileSharedPins(Guid? localSpace = null, IReadOnlySet<Guid>? returning = null)
    {
        if (Session.PrivateWindow || library == null) return false;
        var changed = false;
        foreach (var space in Session.Spaces)
        {
            var data = library(space.Profile);
            if (!space.Tabs.Any(tab => tab.SharedPinId != null) && !data.SharedPins.Any(pin => pin.Id != null)) continue;
            changed |= ReconcileSharedPins(space, data, space.Id == localSpace ? returning : null);
        }
        return changed;
    }

    private bool ReconcileSharedPins(Workspace space, Library data, IReadOnlySet<Guid>? returning)
    {
        var definitions = data.SharedPins.Where(pin => pin.Id != null && SharedPinAddress(pin.Url, splitMember: true) != null)
            .DistinctBy(pin => pin.Id).ToArray();
        var live = definitions.Select(pin => pin.Id!.Value).ToHashSet();
        var gone = space.Tabs.Where(tab => tab.SharedPinId is Guid id && !live.Contains(id)).ToArray();
        var kept = returning is { Count: > 0 }
            ? gone.Where(tab => returning.Contains(tab.SharedPinId!.Value)).ToArray() : [];
        foreach (var tab in kept) tab.SetPin(true, tab.PinnedAsRow);
        MoveOutOfSharedPins(space, kept, keepHere: true);
        var dropped = gone.Except(kept).ToArray();
        var removed = dropped.Select(tab => tab.Id).ToHashSet();
        var byPin = new Dictionary<Guid, Tab>();
        var changed = gone.Length != 0;
        foreach (var pin in definitions)
        {
            var id = pin.Id!.Value;
            var tab = SharedPinIn(space, pin.Key);
            if (tab == null)
            {
                tab = space.Tabs.Find(item => !item.Private && item.Pinned && (item.SyncPinId ?? item.LivePinId ?? item.Id) == id);
                if (tab == null) space.Tabs.Add(tab = MakeSharedPage(pin));
                else AdoptSharedPin(tab, pin);
                changed = true;
            }
            if ((tab.SharedPinUrl, tab.Name, tab.PinnedAsRow, tab.PinLetter) != (pin.Url, pin.Title, pin.Listed, pin.Letter))
            {
                (tab.SharedPinUrl, tab.Name, tab.PinnedAsRow, tab.PinLetter) = (pin.Url, pin.Title, pin.Listed, pin.Letter);
                tab.PinTitle = pin.Title;
                changed = true;
            }
            byPin.Add(id, tab);
        }

        var managed = byPin.Values.Select(tab => tab.Id).ToHashSet();
        managed.UnionWith(removed);
        var desired = new List<SplitShape>();
        var assigned = new HashSet<Guid>();
        foreach (var shape in data.SharedSplits ?? [])
        {
            if (shape?.IsValid != true) continue;
            var present = shape.Tabs.Where(byPin.ContainsKey).Where(id => !assigned.Contains(id)).ToHashSet();
            if (present.Count < 2) continue;
            var target = present.Count == shape.Tabs.Length ? shape : shape.Retain(present);
            desired.Add(target with { Tabs = target.Tabs.Select(id => byPin[id].Id).ToArray() });
            assigned.UnionWith(present);
        }
        foreach (var split in space.Splits.Where(split => split.All(managed.Contains) ||
                     split.Any(removed.Contains)).ToArray())
        {
            var index = desired.FindIndex(shape => shape.Tabs.Any(split.Contains));
            if (index < 0)
            {
                RemoveSplit(space, split);
                changed = true;
                continue;
            }
            var shape = desired[index];
            desired.RemoveAt(index);
            var before = space.ShapeFor(split);
            if (split.SequenceEqual(shape.Tabs) && before.Axis == shape.Axis &&
                before.Lanes.SequenceEqual(shape.Lanes) && before.Along.SequenceEqual(shape.Along) &&
                before.Across.SequenceEqual(shape.Across)) continue;
            space.ForgetSplitShape(split);
            foreach (var id in split)
            {
                space.SplitWidths.Remove(id);
                if (!shape.Tabs.Contains(id)) space.SplitFocus.Remove(id);
            }
            split.Clear();
            split.AddRange(shape.Tabs);
            space.SetSplitShape(shape, exact: true);
            changed = true;
        }
        foreach (var shape in desired)
        {
            // A definition owns its panes. A stale local split cannot also use them.
            foreach (var conflict in space.Splits.Where(split => split.Any(shape.Tabs.Contains)).ToArray())
                RemoveSplit(space, conflict);
            space.Splits.Add(shape.Tabs.ToList());
            space.SetSplitShape(shape, exact: true);
            changed = true;
        }
        foreach (var tab in dropped)
        {
            space.Tabs.Remove(tab);
            Selection.Remove(tab.Id);
            Switcher.Forget(tab.Id);
            SharedPinRemoved?.Invoke(tab);
        }
        if (space.ActiveId is Guid active && removed.Contains(active))
            space.ActiveId = (space.Tabs.FirstOrDefault(tab => !tab.IsPin) ?? space.Tabs.FirstOrDefault())?.Id;
        var order = data.SharedPins.Select(pin => SharedPinIn(space, pin.Key)).OfType<Tab>().Distinct().ToArray();
        if (!space.Tabs.Take(order.Length).SequenceEqual(order))
        {
            space.Tabs.RemoveAll(order.Contains);
            space.Tabs.InsertRange(0, order);
            changed = true;
        }
        return changed;
    }

    private static Tab MakeSharedPage(SpacesExport.Pin pin) => new()
    {
        Url = pin.Url, SharedPinUrl = pin.Url, SharedPinId = pin.Id, Name = pin.Title, PinTitle = pin.Title,
        Title = pin.Title, PinnedAsRow = pin.Listed, PinLetter = pin.Letter, LastUsed = DateTimeOffset.MinValue
    };

    private static void AdoptSharedPin(Tab tab, SpacesExport.Pin pin)
    {
        tab.Pinned = false;
        tab.PinHome = null;
        tab.GroupId = null;
        tab.SharedPinUrl = pin.Url;
        tab.SharedPinId = pin.Id;
        tab.PinnedAsRow = pin.Listed;
    }

    private Guid[] SharedIds(IEnumerable<Guid> tabs) => tabs
        .Select(id => Space.Tabs.Find(tab => tab.Id == id)?.SharedPinId).OfType<Guid>().ToArray();

    private void WriteSharedSplitChanges(Guid[] ids)
    {
        if (ids.Length == 0 || library?.Invoke(Space.Profile) is not { } data) return;
        var pins = data.SharedPins.Select(pin => pin.Id).OfType<Guid>().ToHashSet();
        var written = data.SharedSplits?.ToList() ?? [];
        written.RemoveAll(shape => shape?.IsValid != true || shape.Tabs.Any(ids.Contains));
        foreach (var split in Space.Splits)
        {
            var members = SharedIds(split);
            if (members.Length != split.Count || !members.Any(ids.Contains) || !members.All(pins.Contains)) continue;
            var shape = Space.ShapeFor(split);
            written.Add(shape with { Tabs = members });
            var first = data.SharedPins.FindIndex(pin => pin.Id is Guid id && members.Contains(id));
            var order = members.Select(id => data.SharedPins.First(pin => pin.Id == id)).ToArray();
            data.SharedPins.RemoveAll(order.Contains);
            data.SharedPins.InsertRange(first, order);
        }
        data.SharedSplits = written.Count == 0 ? null : written;
        NotifySharedPinsChanged();
    }
}
