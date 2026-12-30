namespace Search.Windows;

internal sealed partial class BrowserWindow
{
    // Keep the whole run's height in the column. Each missing range becomes
    // the margin above its next row, so hit testing still reaches the gutter.
    private sealed class TabRowsWindow : StackPanel
    {
        // Keep changes to the virtualized rows local in the automation tree.
        // The group peer still exposes the actual tab buttons and actions.
        protected override System.Windows.Automation.Peers.AutomationPeer OnCreateAutomationPeer() => new PanelGroupPeer(this);

        private readonly BrowserWindow owner;
        // Most columns have no splits. Store ordinary tabs inline so a redraw
        // doesn't allocate a one-element array and a measured step per tab.
        private readonly record struct Row(Tab First, Tab[]? Split)
        {
            public bool Contains(Tab? tab) => First == tab || Split != null && Array.IndexOf(Split, tab) >= 0;
        }
        private readonly List<Row> rows;
        private readonly List<double>? steps;
        private readonly double gap, rowHeight;
        private readonly Func<Row, FrameworkElement> build;
        private readonly Dictionary<int, FrameworkElement> shown = [];
        private readonly HashSet<int> retained = [];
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
            System.Windows.Automation.AutomationProperties.SetName(this, groupRun ? "Grouped tabs" : "Tabs");
            rows = new(members.Length);
            var hasSplits = owner.browser.Space.Splits.Count > 0;
            foreach (var tab in members)
            {
                var split = hasSplits ? owner.SplitRowMembers(tab) : null;
                if (split == null || tab == split[0]) rows.Add(new(tab, split));
            }
            build = row => row.Split == null ? single(row.First) : owner.MakeSplitRow(row.Split, group, depth);
            var across = !owner.icons && owner.Prefs.SplitsInOneLine;
            rowHeight = owner.icons ? Metrics.iconTile : owner.SidebarRowHeight;
            gap = owner.icons ? 4 : Metrics.tabGap;
            // A split has a one-pixel shell at both edges around the UniformGrid.
            if (hasSplits && rows.Exists(row => row.Split != null))
                steps = rows.ConvertAll(row => row.Split == null ? rowHeight + gap :
                    (across ? 1 : row.Split.Length) * rowHeight + Metrics.tabGap + 2);
            var selected = owner.Active;
            active = rows.FindIndex(row => row.Contains(selected));
            activeTop = Offset(active);
            // End the group wash at the face of its last row.
            var lastGap = rows.Count > 0 && rows[^1].Split != null ? Metrics.tabGap : gap;
            Height = Math.Max(0, Offset(rows.Count) - lastGap);
            Margin = new Thickness(0, 0, 0, lastGap);
            // The address bar needs its active anchor before the first layout pass.
            if (rows.Count <= 10) Realize(Slots(0, [], -1));
            else if (active >= 0) Realize([new(active, activeTop)]);
        }

        private double Offset(int index) => index <= 0 ? 0 :
            steps == null ? index * (rowHeight + gap) : steps.Take(index).Sum();

        private IReadOnlyList<GroupWindow.Slot> Slots(double top, IReadOnlyList<GroupWindow.Band> bands, int held) =>
            steps == null ? GroupWindow.UniformSlots(rows.Count, rowHeight + gap, top, gap, bands, held)
                : new GroupWindow(steps, top, gap, bands, held).Slots;

        internal bool HasOtherWebPage(Tab except) =>
            rows.Any(row => row.First != except && row.First.Url != Address.Blank && !Address.IsInternal(row.First.Url));

        // Navigation, favicons and dynamic titles should not destroy the
        // sidebar, scroll position, pinned controls or player subscriptions.
        internal bool RefreshRow(Tab tab)
        {
            var index = active >= 0 && rows[active].First == tab ? active : rows.FindIndex(item => item.First == tab);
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
            if (groupRun || active < 0 || rows[active].First != former) return false;
            var index = rows.FindIndex(row => row.First == next);
            if (index < 0 || index == active) return false;

            owner.RememberSidebarSelection();
            owner.ClearHints();
            Remove(active);
            Remove(index);
            active = index;
            activeTop = Offset(active);
            previous = null;
            Refresh(scroller);
            return true;
        }

        internal bool Insert(List<Tab> tabs, Tab former, Tab added, ScrollViewer scroller, bool foreground)
        {
            if (groupRun || steps != null || active < 0 || rows[active].First != former) return false;
            // Pinned tabs live in their own controls, even when interleaved
            // with ordinary tabs in the session. Validate the projected order
            // before touching any rows. LaunchTab can reuse an existing blank.
            var insertion = -1;
            var matched = 0;
            foreach (var tab in tabs)
            {
                if (tab.Pinned) continue;
                if (matched < rows.Count && rows[matched].First == tab)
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
            rows.Insert(insertion, new(added, null));
            Height += rowHeight + gap;
            if (foreground) active = insertion;
            else if (insertion <= active) active++;
            activeTop = Offset(active);
            previous = null;
            Refresh(scroller);
            return true;
        }

        internal bool RemoveTab(Tab closed, Tab next, ScrollViewer scroller)
        {
            if (groupRun || steps != null || active < 0 || rows.Count < 2) return false;
            var index = rows.FindIndex(row => row.First == closed);
            var selection = rows.FindIndex(row => row.First == next);
            if (index < 0 || selection < 0 || index == selection || index != active && active != selection)
                return false;

            // Closing the last page can create a replacement Home or expose
            // another group. Only splice the exact one-row removal.
            var matched = 0;
            foreach (var tab in owner.browser.Space.Tabs)
            {
                if (tab.Pinned) continue;
                if (matched == index) matched++;
                if (matched >= rows.Count || rows[matched++].First != tab) return false;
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
            Height -= rowHeight + gap;
            rows.RemoveAt(index);
            active = selection > index ? selection - 1 : selection;
            activeTop = Offset(active);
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
                    // The band end is inclusive. A full stride also realizes the
                    // next offscreen row on every selection, insertion and close.
                    var height = (steps?[active] ?? rowHeight + gap) - gap;
                    bands.Add(new(top + activeTop - padding, top + activeTop + height + padding));
                }
                foreach (var (index, row) in shown)
                    if (row.IsKeyboardFocusWithin || row.IsMouseCaptureWithin)
                    {
                        var y = top + Offset(index);
                        bands.Add(new(y, y + (steps?[index] ?? rowHeight + gap) - gap));
                    }
            }
            var carried = held == null ? -1 : rows.FindIndex(row => row.Contains(held));
            Realize(Slots(top, bands, carried));
        }

        private void Realize(IReadOnlyList<GroupWindow.Slot> slots)
        {
            // Dictionary.Remove preserves the enumerator on .NET 8. Drop
            // departed rows before adding any new ones, without a snapshot.
            retained.Clear();
            foreach (var slot in slots) retained.Add(slot.Index);
            foreach (var index in shown.Keys)
                if (!retained.Contains(index)) Remove(index);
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
            if (rows[index].Split is { } split)
                foreach (var tab in split) Forget(tab);
            else Forget(rows[index].First);
            Children.Remove(row);

            void Forget(Tab tab)
            {
                if (owner.shortcutRows.TryGetValue(tab.Id, out var item) && (item == row || row.IsAncestorOf(item)))
                    owner.shortcutRows.Remove(tab.Id);
            }
        }
    }
}
