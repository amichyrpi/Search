namespace Search.Core;

public sealed class ExtensionPinDrag
{
    private (double X, double Y)? start;
    private bool dragged;

    public void Begin(double x, double y)
    {
        start = (x, y);
        dragged = false;
    }

    public bool Travel(double x, double y)
    {
        if (start is not { } origin) return false;
        var dx = x - origin.X;
        var dy = y - origin.Y;
        return dragged |= dx * dx + dy * dy >= 16;
    }

    public bool End()
    {
        start = null;
        var consumed = dragged;
        dragged = false;
        return consumed;
    }
}

public static class ExtensionPins
{
    public static string[] Ordered(string[] ids, string[] order)
    {
        var pinned = ids.ToHashSet(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        return order.Concat(ids).Where(id => pinned.Contains(id) && seen.Add(id)).ToArray();
    }

    public static string[] Moving(string id, int index, string[] shown, string[] all)
    {
        var from = Array.IndexOf(shown, id);
        if (from < 0 || index < 0 || index >= shown.Length || index == from) return all;
        var moved = shown.ToHashSet(StringComparer.Ordinal);
        var now = shown.ToList();
        now.RemoveAt(from);
        now.Insert(index, id);
        var next = 0;
        return all.Select(old => moved.Contains(old) && next < now.Count ? now[next++] : old).ToArray();
    }

    public static string[] Pinning(string id, bool pin, string[] pinned)
    {
        var others = pinned.Where(item => item != id);
        return (pin ? others.Append(id) : others).ToArray();
    }

    public static int Target(double x, double y, IReadOnlyList<ExtensionCell> cells)
    {
        var target = -1;
        var nearest = double.PositiveInfinity;
        for (var index = 0; index < cells.Count; index++)
        {
            var cell = cells[index];
            var dx = cell.X + cell.Width / 2 - x;
            var dy = cell.Y + cell.Height / 2 - y;
            var distance = dx * dx + dy * dy;
            if (distance >= nearest) continue;
            nearest = distance;
            target = index;
        }
        return target;
    }
}

public readonly record struct ExtensionCell(double X, double Y, double Width, double Height)
{
    public double Right => X + Width;
    public double Bottom => Y + Height;
}

public static class ExtensionSlot
{
    public const double Size = 26;
    public const double Step = Size + 2;

    public static ExtensionCell[] Cells(int count, int perRow = int.MaxValue)
    {
        var across = Math.Max(1, perRow);
        return Enumerable.Range(0, count).Select(index =>
            new ExtensionCell(index % across * Step, index / across * Step, Size, Size)).ToArray();
    }
}

public static class ExtensionsAtAddress
{
    public const double Height = 28;
    public const double Gap = 8;
    public const double Narrowest = 40;
    private const int Most = 5;
    // Address text, its padding, three gaps and the site card button.
    private const double AddressRoom = 96 + 10 + 4 + 3 * 6 + 22;

    public static bool Offered(Preferences prefs, bool iconColumn) =>
        prefs.Layout == TabLayout.Sidebar && !iconColumn && prefs.AlwaysShowAddress && !prefs.AddressAbovePage;

    public static bool Shown(Preferences prefs, bool iconColumn) => prefs.ExtensionsAtAddress && Offered(prefs, iconColumn);

    public static int Beside(double width) =>
        Math.Max(0, (int)Math.Floor((width - AddressRoom + ExtensionSlot.Step - ExtensionSlot.Size) / ExtensionSlot.Step));

    public static ExtensionCell[] Cells(int count, double width)
    {
        if (count == 0) return [];
        var fits = Math.Clamp((int)Math.Floor((width + Gap) / (Narrowest + Gap)), 1, Most);
        var rows = (count + fits - 1) / fits;
        var cells = new ExtensionCell[count];
        var index = 0;
        for (var row = 0; row < rows; row++)
        {
            var across = count / rows + (row < count % rows ? 1 : 0);
            var cell = (width - (across - 1) * Gap) / across;
            for (var column = 0; column < across; column++)
                cells[index++] = new ExtensionCell(column * (cell + Gap), row * (Height + Gap), cell, Height);
        }
        return cells;
    }
}
