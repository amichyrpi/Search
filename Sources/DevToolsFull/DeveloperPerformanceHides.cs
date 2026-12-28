namespace Search.Core;

/// <summary>Presentation state for one recording. Event indices and the captured trace stay stable.</summary>
internal sealed class DeveloperPerformanceHides
{
    private readonly DeveloperPerformanceEvent[] events;
    private readonly int[] parents;
    private readonly int[] branchEnds;
    private readonly HashSet<string> functions = new(StringComparer.Ordinal);
    private readonly HashSet<int> revealed = [];
    private readonly HashSet<int> children = [];
    private readonly HashSet<int> repeating = [];

    internal HashSet<int> Hidden { get; } = [];
    internal int[] Depths { get; }
    internal bool IsEmpty => functions.Count == 0 && children.Count == 0 && repeating.Count == 0;

    internal DeveloperPerformanceHides(DeveloperPerformanceEvent[] events)
    {
        this.events = events;
        parents = new int[events.Length];
        branchEnds = new int[events.Length];
        Depths = new int[events.Length];
        var stack = new Stack<int>();
        for (var index = 0; index < events.Length; index++)
        {
            var item = events[index];
            Depths[index] = item.Depth;
            parents[index] = -1;
            if (!OnCallTrack(item)) continue;
            while (stack.TryPeek(out var candidate) &&
                (events[candidate].Depth >= item.Depth || events[candidate].End + .001 < item.End))
                branchEnds[stack.Pop()] = index;
            if (stack.TryPeek(out var parent)) parents[index] = parent;
            stack.Push(index);
        }
        while (stack.Count > 0) branchEnds[stack.Pop()] = events.Length;
    }

    private static bool OnCallTrack(DeveloperPerformanceEvent item) =>
        item.Duration > 0 && item.Category is not ("Loading" or "Timings") && !item.HeapBytes.HasValue;

    internal bool CanHideFunction(int index) => OnCallTrack(events[index]);
    internal bool CanHideChildren(int index) => Descendants(index).Any(child => !Hidden.Contains(child));
    internal bool CanHideRepeating(int index) => Descendants(index).Any(child =>
        !Hidden.Contains(child) && events[child].Activity == events[index].Activity);
    internal bool CanResetChildren(int index) => children.Contains(index) || repeating.Contains(index) ||
        Descendants(index).Any(child => children.Contains(child) || repeating.Contains(child) || Hidden.Contains(child));

    internal void HideFunction(int index)
    {
        var activity = events[index].Activity;
        functions.Add(activity);
        revealed.RemoveWhere(entry => events[entry].Activity == activity);
        Update();
    }

    internal void HideChildren(int index, bool repeatsOnly)
    {
        (repeatsOnly ? repeating : children).Add(index);
        Update();
    }

    internal void ResetChildren(int index)
    {
        children.Remove(index);
        repeating.Remove(index);
        foreach (var child in Descendants(index))
        {
            children.Remove(child);
            repeating.Remove(child);
            if (functions.Contains(events[child].Activity)) revealed.Add(child);
        }
        Update();
    }

    internal void Reset()
    {
        functions.Clear();
        revealed.Clear();
        children.Clear();
        repeating.Clear();
        Update();
    }

    private IEnumerable<int> Descendants(int index)
    {
        // Call-track events are contiguous within each branch. Skip any
        // interleaved marks or resource entries that never entered the stack.
        for (var i = index + 1; i < branchEnds[index]; i++)
            if (parents[i] >= index) yield return i;
    }

    private void Update()
    {
        Hidden.Clear();
        if (IsEmpty)
        {
            for (var i = 0; i < events.Length; i++) Depths[i] = events[i].Depth;
            return;
        }
        var ancestry = new Stack<int>();
        var suppressed = new Dictionary<string, int>(StringComparer.Ordinal);
        var visible = new int[events.Length];
        var collapsed = 0;
        for (var index = 0; index < events.Length; index++)
        {
            var item = events[index];
            if (!OnCallTrack(item)) continue;
            var parent = parents[index];
            while (ancestry.TryPeek(out var top) && top != parent)
            {
                ancestry.Pop();
                if (children.Contains(top)) collapsed--;
                if (repeating.Contains(top)) ChangeRepeat(events[top].Activity, -1);
            }
            var activity = item.Activity;
            var ancestor = parent < 0 ? -1 : visible[parent];
            if (collapsed > 0 || suppressed.ContainsKey(activity) || functions.Contains(activity) && !revealed.Contains(index))
            {
                Hidden.Add(index);
                visible[index] = ancestor;
            }
            else
            {
                Depths[index] = ancestor < 0 ? 0 : Depths[ancestor] + 1;
                visible[index] = index;
            }
            ancestry.Push(index);
            if (children.Contains(index)) collapsed++;
            if (repeating.Contains(index)) ChangeRepeat(activity, 1);
        }

        void ChangeRepeat(string activity, int delta)
        {
            var count = suppressed.GetValueOrDefault(activity) + delta;
            if (count == 0) suppressed.Remove(activity);
            else suppressed[activity] = count;
        }
    }
}
