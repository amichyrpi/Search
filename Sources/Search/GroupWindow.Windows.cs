namespace Search.Windows;

internal sealed partial class BrowserWindow
{
    // Keep the whole run's height in the column. Each missing range becomes
    // the margin above its next row, so hit testing still reaches the gutter.
    private sealed class TabRowsWindow : StackPanel
    {
        private readonly BrowserWindow owner;
        private readonly List<Tab[]> rows;
        private readonly List<double> steps;
        private readonly double gap, rowHeight;
        private readonly Func<Tab[], FrameworkElement> build;
        private readonly Dictionary<int, FrameworkElement> shown = [];
        private int active;
        private double activeTop;
        private readonly bool groupRun;
        private GroupWindow.Range? previous;
        private double lastRoom, lastTop;
        private Tab? lastHeld;

        internal TabRowsWindow(BrowserWindow window, Tab[] members, TabGroup? group, int depth, Func<Tab, FrameworkElement> single)
        {
            owner = window;
            groupRun = group != null;
            rows = members.Select(tab => (Tab: tab, Row: owner.SplitRowMembers(tab) ?? [tab]))
                .Where(item => item.Tab == item.Row[0]).Select(item => item.Row).ToList();
            build = row => row.Length == 1 ? single(row[0]) : owner.MakeSplitRow(row, group, depth);
            var across = !owner.icons && owner.Prefs.SplitsInOneLine;
            rowHeight = owner.icons ? Metrics.iconTile : owner.SidebarRowHeight;
            gap = owner.icons ? 4 : Metrics.tabGap;
            // A split has a one-pixel shell at both edges around the UniformGrid.
            steps = rows.Select(row => (across ? 1 : row.Length) * rowHeight +
                (row.Length > 1 ? Metrics.tabGap + 2 : gap)).ToList();
            active = rows.FindIndex(row => row.Contains(owner.Active));
            activeTop = steps.Take(active).Sum();
            // End the group wash at the face of its last row.
            var lastGap = rows.Count > 0 && rows[^1].Length > 1 ? Metrics.tabGap : gap;
            Height = Math.Max(0, steps.Sum() - lastGap);
            Margin = new Thickness(0, 0, 0, lastGap);
            // The address bar needs its active anchor before the first layout pass.
            if (rows.Count <= 10) Realize(new GroupWindow(steps, 0, gap, []).Slots);
            else if (active >= 0) Realize([new(active, activeTop)]);
        }

        internal bool HasOtherWebPage(Tab except) =>
            rows.Any(row => row[0] != except && row[0].Url != Address.Blank && !Address.IsInternal(row[0].Url));

        // Navigation, favicons and dynamic titles should not destroy the
        // sidebar, scroll position, pinned controls or player subscriptions.
        internal bool RefreshRow(Tab tab)
        {
            var index = active >= 0 && rows[active][0] == tab ? active : rows.FindIndex(item => item[0] == tab);
            if (index < 0) return false;
            // Virtualized rows read the current title when they enter the viewport.
            if (!shown.TryGetValue(index, out var row)) return true;
            if (row.IsKeyboardFocusWithin || row.IsMouseCaptureWithin) return false;
            var slot = Children.IndexOf(row);
            owner.ClearHints();
            if (index == active) owner.previousSelection = null;
            Remove(index);
            var replacement = shown[index] = build(rows[index]);
            replacement.Margin = row.Margin;
            Children.Insert(slot, replacement);
            return true;
        }

        internal bool Switch(Tab former, Tab next, ScrollViewer scroller)
        {
            if (groupRun || active < 0 || rows[active][0] != former) return false;
            var index = rows.FindIndex(row => row[0] == next);
            if (index < 0 || index == active) return false;

            owner.RememberSidebarSelection();
            owner.ClearHints();
            Remove(active);
            Remove(index);
            active = index;
            activeTop = steps.Take(active).Sum();
            previous = null;
            Refresh(scroller);
            return true;
        }

        internal bool Insert(List<Tab> tabs, Tab former, Tab added, ScrollViewer scroller, bool foreground)
        {
            if (groupRun || active < 0 || rows[active][0] != former) return false;
            // Pinned tabs live in their own controls, even when interleaved
            // with ordinary tabs in the session. Validate the projected order
            // before touching any rows. LaunchTab can reuse an existing blank.
            var insertion = -1;
            var matched = 0;
            foreach (var tab in tabs)
            {
                if (tab.Pinned) continue;
                if (matched < rows.Count && rows[matched].Length == 1 && rows[matched][0] == tab)
                    matched++;
                else if (tab == added && insertion < 0) insertion = matched;
                else return false;
            }
            if (matched != rows.Count) return false;
            if (insertion < 0) return foreground && (former == added || Switch(former, added, scroller));

            owner.ClearHints();
            if (foreground) Remove(active);
            foreach (var index in shown.Keys.Where(index => index >= insertion).OrderDescending().ToArray())
            {
                var row = shown[index];
                shown.Remove(index);
                shown.Add(index + 1, row);
            }
            rows.Insert(insertion, [added]);
            var step = rowHeight + gap;
            steps.Insert(insertion, step);
            Height += step;
            if (foreground) active = insertion;
            else if (insertion <= active) active++;
            activeTop = steps.Take(active).Sum();
            previous = null;
            Refresh(scroller);
            return true;
        }

        internal bool RemoveTab(Tab closed, Tab next, ScrollViewer scroller)
        {
            if (groupRun || active < 0 || rows.Count < 2) return false;
            var index = rows.FindIndex(row => row[0] == closed);
            var selection = rows.FindIndex(row => row[0] == next);
            if (index < 0 || selection < 0 || index == selection || index != active && active != selection)
                return false;

            // Closing the last page can create a replacement Home or expose
            // another group. Only splice the exact one-row removal.
            var matched = 0;
            foreach (var tab in owner.browser.Space.Tabs)
            {
                if (tab.Pinned) continue;
                if (matched == index) matched++;
                if (matched >= rows.Count || rows[matched++][0] != tab) return false;
            }
            if (matched == index) matched++;
            if (matched != rows.Count) return false;

            owner.ClearHints();
            if (index == active)
            {
                owner.RememberSidebarSelection();
                Remove(selection);
            }
            Remove(index);
            foreach (var key in shown.Keys.Where(key => key > index).Order().ToArray())
            {
                var row = shown[key];
                shown.Remove(key);
                shown.Add(key - 1, row);
            }
            Height -= steps[index];
            rows.RemoveAt(index);
            steps.RemoveAt(index);
            active = selection > index ? selection - 1 : selection;
            activeTop = steps.Take(active).Sum();
            previous = null;
            Refresh(scroller);
            return true;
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
            var carried = held == null ? -1 : rows.FindIndex(row => row.Contains(held));
            Realize(new GroupWindow(steps, top, gap, bands, carried).Slots);
        }

        private void Realize(IReadOnlyList<GroupWindow.Slot> slots)
        {
            var keep = slots.Select(slot => slot.Index).ToHashSet();
            foreach (var index in shown.Keys.Where(index => !keep.Contains(index)).ToArray())
                Remove(index);
            var position = 0;
            foreach (var slot in slots)
            {
                if (!shown.TryGetValue(slot.Index, out var row))
                {
                    row = shown[slot.Index] = build(rows[slot.Index]);
                    Children.Insert(position, row);
                }
                var inset = row.Margin;
                if (inset.Top != slot.Above)
                    row.Margin = new Thickness(inset.Left, slot.Above, inset.Right, inset.Bottom);
                position++;
            }
        }

        private void Remove(int index)
        {
            if (!shown.Remove(index, out var row)) return;
            if (owner.addressAnchor == row) owner.addressAnchor = null;
            foreach (var tab in rows[index])
                if (owner.shortcutRows.TryGetValue(tab.Id, out var item) && (item == row || row.IsAncestorOf(item)))
                    owner.shortcutRows.Remove(tab.Id);
            Children.Remove(row);
        }
    }
}
