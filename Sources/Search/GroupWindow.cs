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
