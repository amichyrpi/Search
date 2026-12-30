namespace Search.Core;

// Coordinates are in the scrolling column. A step includes the gap after the row.
public sealed class GroupWindow
{
    public readonly record struct Band(double Start, double End);
    public readonly record struct Slot(int Index, double Above);
    public readonly record struct Range(int Start, int End);

    public static double Room(double height) => double.IsFinite(height) && height > 100 ? height : 1200;
    public static double Step(double room) => room / 6;
    public static bool Needed(double height, double room) => height > 4 * room + Step(room);

    // Keep the opposite edge when reversing direction by up to one viewport.
    public static Range DrawingWindow(int top, Range? previous)
    {
        var needed = new Range(top - 1, top + 8);
        if (previous is not { } last || needed.Start < last.Start - 1 || needed.End > last.End + 1) return needed;
        if (needed.Start < last.Start) return new(needed.Start, Math.Min(last.End, needed.Start + 15));
        if (needed.End > last.End) return new(Math.Max(last.Start, needed.End - 15), needed.End);
        return last;
    }

    public IReadOnlyList<Slot> Slots { get; }
    public double Trailing { get; }
    public double Bottom(double gap, bool ghost) => ghost ? 0 : Slots.Count == 0 ? Math.Max(0, Trailing - gap) : Trailing;

    // A run of ordinary tabs has a fixed stride. Jump straight to each visible
    // band instead of walking from the top of a potentially very long column.
    public static IReadOnlyList<Slot> UniformSlots(int count, double step, double top, double gap,
        IReadOnlyList<Band> bands, int held = -1)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(step);
        if (bands.Count == 0)
        {
            var all = new Slot[count];
            for (var index = 0; index < count; index++) all[index] = new(index, 0);
            return all;
        }
        var ranges = new List<Range>(bands.Count + 1);
        var capacity = 0;
        foreach (var band in bands)
        {
            // Both the top and the face's bottom are inclusive. The gap isn't.
            var start = (int)Math.Clamp(Math.Ceiling((band.Start - top + gap) / step) - 1, 0, count);
            var end = (int)Math.Clamp(Math.Floor((band.End - top) / step) + 1, 0, count);
            if (start >= end) continue;
            ranges.Add(new(start, end));
            capacity += Math.Min(count - capacity, end - start);
        }
        if (held >= 0 && held < count)
        {
            ranges.Add(new(held, held + 1));
            if (capacity < count) capacity++;
        }
        ranges.Sort(static (a, b) => a.Start.CompareTo(b.Start));
        var slots = new List<Slot>(capacity);
        var next = 0;
        foreach (var range in ranges)
            for (var index = Math.Max(next, range.Start); index < range.End; index++)
            {
                slots.Add(new(index, (index - next) * step));
                next = index + 1;
            }
        return slots;
    }

    public GroupWindow(IReadOnlyList<double> steps, double top, double gap, IReadOnlyList<Band> bands, int? held = null)
    {
        var slots = new List<Slot>();
        double omitted = 0;
        for (var index = 0; index < steps.Count; index++)
        {
            var step = steps[index];
            var visible = bands.Count == 0 || held == index;
            for (int i = 0; !visible && i < bands.Count; i++)
                visible = top + step - gap >= bands[i].Start && top <= bands[i].End;
            if (visible)
            {
                slots.Add(new(index, omitted));
                omitted = 0;
            }
            else omitted += step;
            top += step;
        }
        Slots = slots;
        Trailing = omitted;
    }
}
