using System.Windows.Automation;
using System.Windows.Documents;

namespace Search.Windows;

internal sealed partial class BrowserWindow
{
    private readonly Dictionary<object, FrameworkElement> shortcutRows = [];
    private readonly Dictionary<Guid, FrameworkElement> shortcutSpaces = [];
    private readonly List<(AdornerLayer Layer, NumberHint Hint)> numberHints = [];
    private readonly Dictionary<Guid, Action<int?>> spaceFaces = [];
    private readonly List<Action<int?>> numberedSpaces = [];
    private ModifierKeys? hintedModifiers;
    private System.Windows.Threading.DispatcherTimer? hintDelay;

    private sealed class NumberHint : Adorner
    {
        private readonly Border badge;

        internal NumberHint(FrameworkElement row, int number, ModifierKeys modifiers) : base(row)
        {
            IsHitTestVisible = false;
            var text = Design.Text(number.ToString(), "Ink", 11);
            text.FontWeight = FontWeights.Medium;
            text.TextAlignment = TextAlignment.Center;
            text.VerticalAlignment = VerticalAlignment.Center;
            Typography.SetNumeralAlignment(text, FontNumeralAlignment.Tabular);
            if (!SystemParameters.HighContrast) text.Opacity = .65;
            badge = new Border { Child = text };
            AutomationProperties.SetName(badge, (modifiers == Ctrl ? "Ctrl+" : "Ctrl+Alt+") + number);
            AddVisualChild(badge);
        }

        protected override int VisualChildrenCount => 1;
        protected override Visual GetVisualChild(int index) => index == 0 ? badge : throw new ArgumentOutOfRangeException(nameof(index));
        protected override Size MeasureOverride(Size constraint)
        {
            badge.Measure(new Size(15, 15));
            return AdornedElement.RenderSize;
        }
        protected override Size ArrangeOverride(Size size)
        {
            badge.Arrange(new Rect(Math.Max(0, size.Width - 17), Math.Max(0, (size.Height - 15) / 2), 15, 15));
            return size;
        }
    }

    private void ClearHints()
    {
        hintDelay?.Stop();
        foreach (var (layer, hint) in numberHints)
        {
            ReservePullRequestShortcut(hint.AdornedElement, false);
            layer.Remove(hint);
        }
        numberHints.Clear();
        foreach (var face in numberedSpaces) face(null);
        numberedSpaces.Clear();
        hintedModifiers = null;
    }

    private void ResetShortcutRows()
    {
        ClearHints();
        shortcutRows.Clear();
        pinSleepUpdates.Clear();
        shortcutSpaces.Clear();
        spaceFaces.Clear();
    }

    private int CountSharedTargets => PrivateWindow || browser.HidesPins || Prefs.TabKeyPins == TabKeyPins.None ? 0 : SharedPinEntries.Length;
    private IReadOnlyList<Browser.NumberTarget> TabTargets() =>
        browser.NumberedTabs(tab => tab.Suspended);

    internal IReadOnlyDictionary<object, int> ShortcutNumbers(ModifierKeys held)
    {
        var numbers = new Dictionary<object, int>();
        if (!Prefs.ShowsTabShortcuts) return numbers;
        var spacesFirst = Prefs.UsesSpaces && Prefs.SpacesOnControl;
        if (held == (spacesFirst ? Ctrl | Alt : Ctrl))
        {
            var tabs = TabTargets();
            var shared = CountSharedTargets;
            var count = shared + tabs.Count;
            for (var n = 1; n <= Math.Min(count, 9); n++)
            {
                var slot = Browser.NumberIndex(n, count);
                object key = slot < shared ? SharedPinEntries[slot].Key : tabs[slot - shared].Id;
                numbers.TryAdd(key, n);
            }
        }
        else if (Prefs.UsesSpaces && !PrivateWindow && held == (spacesFirst ? Ctrl : Ctrl | Alt))
        {
            for (var i = 0; i < Math.Min(9, SpaceRows.Count); i++)
            {
                if (Prefs.Shortcuts.ContainsKey("spaces." + (i + 1))) continue;
                numbers[SpaceRows[i].Id] = i + 1;
            }
        }
        return numbers;
    }

    internal int NumberHintsShowing => numberHints.Count + numberedSpaces.Count;

    // A quick Ctrl chord shouldn't mount nine adorners just to tear them
    // down on Tab. A held modifier still gets the numbered destinations.
    private void ScheduleHints(ModifierKeys held)
    {
        if (hintedModifiers == held) return;
        if (cyclingRecent || !Prefs.ShowsTabShortcuts || held != Ctrl && held != (Ctrl | Alt))
        {
            ClearHints();
            return;
        }
        if (hintedModifiers != null) { UpdateHints(held); return; }
        if (hintDelay == null)
        {
            hintDelay = new() { Interval = TimeSpan.FromMilliseconds(110) };
            hintDelay.Tick += (_, _) =>
            {
                hintDelay.Stop();
                if (IsActive && !closed) UpdateHints(Keyboard.Modifiers);
            };
        }
        hintDelay.Start();
    }

    internal void UpdateHints(ModifierKeys held)
    {
        if (hintedModifiers == held) return;
        ClearHints();
        if (cyclingRecent || !Prefs.ShowsTabShortcuts || held != Ctrl && held != (Ctrl | Alt)) return;
        hintedModifiers = held;
        foreach (var (id, number) in ShortcutNumbers(held))
        {
            if (id is Guid key && shortcutSpaces.GetValueOrDefault(key) is { IsVisible: true } &&
                spaceFaces.TryGetValue(key, out var face))
            {
                face(number);
                numberedSpaces.Add(face);
                continue;
            }
            var anchor = shortcutRows.GetValueOrDefault(id);
            if (anchor?.IsVisible != true || AdornerLayer.GetAdornerLayer(anchor) is not { } layer) continue;
            var hint = new NumberHint(anchor, number, held);
            layer.Add(hint);
            ReservePullRequestShortcut(hint.AdornedElement, true);
            numberHints.Add((layer, hint));
        }
    }

    private void RestoreHints()
    {
        if (!IsActive || !Prefs.ShowsTabShortcuts || !Keyboard.Modifiers.HasFlag(Ctrl)) return;
        _ = Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, () =>
        {
            if (IsActive && !closed) UpdateHints(Keyboard.Modifiers);
        });
    }
}
