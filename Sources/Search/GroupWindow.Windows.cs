namespace Search.Windows;

internal sealed partial class BrowserWindow
{
    // Keep the whole run's height in the column. Each missing range becomes
    // the margin above its next row, so hit testing still reaches the gutter.
    private sealed class TabRowsWindow : StackPanel
    {
        private readonly BrowserWindow owner;
        private readonly Tab[][] rows;
        private readonly double[] steps;
        private readonly double gap;
        private readonly Func<Tab[], FrameworkElement> build;
        private readonly Dictionary<int, FrameworkElement> shown = [];
        private readonly int active;
        private readonly double activeTop;
        private readonly bool groupRun;
        private GroupWindow.Range? previous;
        private double lastRoom, lastTop;
        private Tab? lastHeld;

        internal TabRowsWindow(BrowserWindow window, Tab[] members, TabGroup? group, int depth, Func<Tab, FrameworkElement> single)
        {
            owner = window;
            groupRun = group != null;
            rows = members.Select(tab => (Tab: tab, Row: owner.SplitRowMembers(tab) ?? [tab]))
                .Where(item => item.Tab == item.Row[0]).Select(item => item.Row).ToArray();
            build = row => row.Length == 1 ? single(row[0]) : owner.MakeSplitRow(row, group, depth);
            var across = !owner.icons && owner.Prefs.SplitsInOneLine;
            var height = owner.icons ? Metrics.iconTile : owner.SidebarRowHeight;
            gap = owner.icons ? 4 : Metrics.tabGap;
            // A split has a one-pixel shell at both edges around the UniformGrid.
            steps = rows.Select(row => (across ? 1 : row.Length) * height +
                (row.Length > 1 ? Metrics.tabGap + 2 : gap)).ToArray();
            active = Array.FindIndex(rows, row => row.Contains(owner.Active));
            activeTop = steps.Take(active).Sum();
            // End the group wash at the face of its last row.
            var lastGap = rows.Length > 0 && rows[^1].Length > 1 ? Metrics.tabGap : gap;
            Height = Math.Max(0, steps.Sum() - lastGap);
            Margin = new Thickness(0, 0, 0, lastGap);
            // The address bar needs its active anchor before the first layout pass.
            if (active >= 0) Realize([new(active, activeTop)]);
        }

        internal void Refresh(ScrollViewer scroller)
        {
            var room = GroupWindow.Room(scroller.ViewportHeight);
            var step = GroupWindow.Step(room);
            var top = TranslatePoint(default, scroller).Y + scroller.VerticalOffset;
            var held = owner.activeTabDrag?.Tab;
            var range = GroupWindow.DrawingWindow((int)Math.Floor(scroller.VerticalOffset / step),
                room == lastRoom ? previous : null);
            if (range == previous && room == lastRoom && top == lastTop && held == lastHeld) return;
            (previous, lastRoom, lastTop, lastHeld) = (range, room, top, held);
            var bands = new List<GroupWindow.Band>();
            if (groupRun ? GroupWindow.Needed(Height, room) : Height > room * 1.5)
            {
                bands.Add(new(range.Start * step, range.End * step));
                if (active >= 0)
                {
                    var padding = groupRun ? room : 0;
                    bands.Add(new(top + activeTop - padding, top + activeTop + steps[active] + padding));
                }
                foreach (var (index, row) in shown)
                    if (row.IsKeyboardFocusWithin || row.IsMouseCaptureWithin)
                    {
                        var y = top + steps.Take(index).Sum();
                        bands.Add(new(y, y + steps[index] - gap));
                    }
            }
            var carried = held == null ? -1 : Array.FindIndex(rows, row => row.Contains(held));
            Realize(new GroupWindow(steps, top, gap, bands, carried).Slots);
        }

        private void Realize(IReadOnlyList<GroupWindow.Slot> slots)
        {
            var keep = slots.Select(slot => slot.Index).ToHashSet();
            foreach (var index in shown.Keys.Where(index => !keep.Contains(index)).ToArray())
            {
                var row = shown[index];
                foreach (var tab in rows[index])
                    if (owner.shortcutRows.TryGetValue(tab.Id, out var item) && (item == row || row.IsAncestorOf(item)))
                        owner.shortcutRows.Remove(tab.Id);
                Children.Remove(row);
                shown.Remove(index);
            }
            var position = 0;
            foreach (var slot in slots)
            {
                if (!shown.TryGetValue(slot.Index, out var row))
                {
                    row = shown[slot.Index] = build(rows[slot.Index]);
                    Children.Insert(position, row);
                }
                var inset = row.Margin;
                row.Margin = new Thickness(inset.Left, slot.Above, inset.Right, inset.Bottom);
                position++;
            }
        }
    }
}
