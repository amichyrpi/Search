namespace Search.Core;

// Frames are measured before offsetting the dragged tab. A heading has
// Id == Group. A tab outside every group has Group == null.
public readonly record struct RowFrame(Guid Id, Guid? Group, PinCell Bounds, bool Collapsed = false);
public readonly record struct RowDestination(Guid? Group, Guid? Member = null, bool After = false);
public readonly record struct RowPlacement(RowDestination Destination, Guid Line, bool After)
{
    public static RowPlacement? Resolve(IReadOnlyList<RowFrame> rows, Guid source,
        double x, double y, bool vertical, double memberInset = 0)
    {
        double Start(RowFrame row) => vertical ? row.Bounds.Y : row.Bounds.X;
        double End(RowFrame row) => Start(row) + (vertical ? row.Bounds.Height : row.Bounds.Width);
        double Across(RowFrame row) => vertical ? row.Bounds.X : row.Bounds.Y;
        var position = vertical ? y : x;
        var across = vertical ? x : y;
        if (rows.Count == 0) return null;
        var edge = rows.Min(Across);
        if (across < edge || across > rows.Max(row => Across(row) + (vertical ? row.Bounds.Width : row.Bounds.Height)))
            return null;

        var members = rows.Where(row => row.Id != row.Group).OrderBy(Start).ToLookup(row => row.Group);
        Guid? last = null;
        foreach (var heading in rows.Where(row => row.Id == row.Group))
        {
            var group = members[heading.Id];
            // The held row still reserves its space, including the gap just
            // above it. It cannot itself be a destination.
            var foot = group.LastOrDefault(heading);
            last = foot.Id;
            if (position < Start(heading) || position > End(foot)) continue;
            // The gutter beside a member is a way out, even with no loose tabs.
            if (vertical && position > End(heading) && across < edge + memberInset) continue;
            var tail = group.LastOrDefault(row => row.Id != source, heading);
            if (heading.Collapsed || position < End(heading))
                return new(new(heading.Id), tail.Id, true);
            foreach (var row in group)
            {
                if (row.Id == source)
                {
                    if (position >= Start(row) && position <= End(row)) return null;
                    continue;
                }
                if (position < (Start(row) + End(row)) / 2)
                    return new(new(heading.Id, row.Id), row.Id, false);
            }
            if (tail == heading) return new(new(heading.Id), heading.Id, true);
            return new(new(heading.Id, tail.Id, true), tail.Id, true);
        }

        // A gap between groups goes before the first loose tab. Later gaps
        // follow the actual, possibly unequal, bounds of each loose row.
        foreach (var row in members[null])
        {
            if (row.Id == source) continue;
            if (position < (Start(row) + End(row)) / 2)
                return new(new(null, row.Id), row.Id, false);
            last = row.Id;
        }
        return last is { } end ? new(new(null), end, true) : null;
    }
}
