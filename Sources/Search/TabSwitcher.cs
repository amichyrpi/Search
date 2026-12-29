namespace Search.Core;

/// <summary>Per-window switcher state. The order stays fixed while Ctrl is held.</summary>
public sealed partial class TabSwitcher
{
    public const int Columns = 5;
    public const double MoonScale = .62;
    private readonly List<Guid> recent = [];
    private readonly List<Guid> used = [];
    private Guid? current;

    public void Visit(Guid? id)
    {
        if (id == current) return;
        if (current is Guid previous) Left(previous);
        current = id;
    }

    public void Left(Guid id)
    {
        recent.Remove(id);
        recent.Insert(0, id);
        OpenedBehind(id);
    }

    public void OpenedBehind(Guid id)
    {
        used.Remove(id);
        used.Insert(0, id);
    }

    public void Forget(Guid id)
    {
        recent.Remove(id);
        used.Remove(id);
        if (current == id) current = null;
    }

    public Guid[] Ordered(IEnumerable<Guid> candidates, Guid? active, bool behindFirst)
    {
        var row = candidates as ICollection<Guid> ?? candidates.ToArray();
        // SwitcherTabs already has a dictionary. Reuse its key lookup instead
        // of copying every candidate twice for at most ten visible cards.
        ICollection<Guid> valid = row is Dictionary<Guid, Tab>.KeyCollection ? row : row.ToHashSet();
        var result = new List<Guid>(Limit);
        if (active is Guid current && valid.Contains(current)) result.Add(current);
        if (!behindFirst)
            foreach (var id in recent)
                if (id != active && valid.Contains(id)) { result.Add(id); break; }
        foreach (var id in used)
        {
            if (valid.Contains(id) && !result.Contains(id)) result.Add(id);
            if (result.Count == Limit) return result.ToArray();
        }
        foreach (var id in row)
        {
            if (!result.Contains(id)) result.Add(id);
            if (result.Count == Limit) break;
        }
        return result.ToArray();
    }

    public static int Move(int index, int count, int step)
    {
        if (count < 1) return -1;
        if (step == Columns) return index + Columns < count ? index + Columns :
            index < Columns && count > Columns ? count - 1 : index;
        if (step == -Columns) return index >= Columns ? index - Columns : index;
        return (index + step + count) % count;
    }

    public static int MoonColumns(int count) => (count + 2) / 3;

    public static int MoonsPerColumn(int count) => count == 0 ? 0 : (count + MoonColumns(count) - 1) / MoonColumns(count);

    public static int MoveMoon(int index, int count, int direction)
    {
        var perColumn = MoonsPerColumn(count);
        var next = index + direction;
        return next >= 0 && next < count && next / perColumn == index / perColumn ? next : index;
    }

    public static double MoonSize(double? screens) => screens is > 0 and < double.PositiveInfinity
        ? .6 + .4 * Math.Clamp(Math.Log2(screens.Value) / 4, 0, 1) : .8;
}

public sealed partial class Browser
{
    internal TabSwitcher Switcher { get; } = new();

    public IReadOnlyList<Tab> SwitcherTabs(Func<Tab, bool>? asleep = null)
    {
        var space = Space;
        if (space.Active is not { } active) return [];
        var current = space.Panes[0];
        var hidden = space.Splits.Count == 0 ? null : space.Splits.SelectMany(split => split.Skip(1)).ToHashSet();
        var row = new Dictionary<Guid, Tab>(space.Tabs.Count);
        foreach (var tab in space.Tabs)
        {
            if (tab.Private != active.Private || Hides(tab) || hidden?.Contains(tab.Id) == true) continue;
            if (tab.Id != current)
            {
                if (prefs.SwitcherLeavesOutPins && tab.IsPin) continue;
                if ((tab.IsPin || tab.GroupId != null) && (tab.PutDown || tab.Waiting || asleep?.Invoke(tab) == true)) continue;
            }
            row.Add(tab.Id, tab);
        }
        return Switcher.Ordered(row.Keys, current, prefs.SwitcherBehindFirst).Select(id => row[id]).ToArray();
    }
}
