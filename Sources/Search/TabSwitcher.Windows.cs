using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows.Automation;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace Search.Windows;

internal sealed partial class App
{
    internal BrowserWindow? SwitcherParent(string profile) => windows.AsEnumerable().Reverse().Where(window =>
        !window.IsClosed && !window.Transient && !window.PrivateWindow && window.CurrentProfile == profile)
        .MaxBy(window => window.SwitcherActivation);

    internal IEnumerable<BrowserWindow> SwitcherMoons(string profile) => LittleWindows().Where(window =>
        window.IsVisible && !window.PrivateWindow && !window.WebsitePopup && window.CurrentProfile == profile &&
        window.Active is { Private: false })
        .OrderByDescending(window => window.SwitcherActivation);

    internal void SwitchTo(BrowserWindow window) => ShowFront(window);
}

internal sealed partial class BrowserWindow
{
    private sealed record Card(BrowserWindow Owner, Tab Tab, IReadOnlyList<Tab> Partners)
    {
        private string Profile { get; } = Owner.CurrentProfile;
        private Workspace Space { get; } = Owner.browser.Space;
        private bool Private { get; } = Tab.Private;
        public bool Moon => Owner.LittlePreview;
        public bool Available => !Owner.closed && Owner.CurrentProfile == Profile && Owner.browser.Space == Space &&
            Tab.Private == Private && Space.Tabs.Contains(Tab) && (!Moon || Owner.Active == Tab);
        public IEnumerable<Tab> Members
        {
            get
            {
                yield return Tab;
                foreach (var tab in Partners)
                    if (tab.Private == Private && Space.Tabs.Contains(tab)) yield return tab;
            }
        }
        public string Caption => string.Join(" · ", Members.Select(tab => tab.Label));
    }

    private sealed record CardView(Border Frame, Button Pick, Border? Selection,
        DockPanel Caption, FrameworkElement Visual, Border Picture, Dictionary<Tab, Border>? Partners)
    {
        internal Button? Close;
        private TextBlock? muted, recording;
        private Thickness BadgeMargin => new(Selection != null ? 4 : 6, 0, 0, 0);

        internal void SetMuted(bool visible)
        {
            if (visible && muted == null)
            {
                muted = Design.Icon("\uE74F", "Muted", 9.5);
                muted.Margin = BadgeMargin;
                AutomationProperties.SetName(muted, "Muted");
                DockPanel.SetDock(muted, Dock.Right);
                Caption.Children.Insert(Caption.Children.Count - 1, muted);
            }
            if (muted != null) muted.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        }

        internal void ShowRecording()
        {
            if (recording != null) return;
            recording = Design.Text("\u25C9", "Ink", 10);
            if (!SystemParameters.HighContrast) recording.Foreground = Brushes.Red;
            recording.Margin = BadgeMargin;
            recording.ToolTip = "Using the camera, microphone or screen";
            AutomationProperties.SetName(recording, "On a call or recording");
            DockPanel.SetDock(recording, Dock.Right);
            Caption.Children.Insert(0, recording);
        }
    }

    private sealed record SwitcherPicture(WeakReference<TabPage> Page, string Address, ulong Navigation, BitmapSource Image, long Time);

    private readonly List<Card> cards = [];
    private readonly Dictionary<Card, CardView> switcherViews = [];
    private readonly Dictionary<Card, double> switcherScreens = [];
    private readonly HashSet<Card> switcherRecording = [];
    private readonly Dictionary<Guid, SwitcherPicture> switcherPreviews = [];
    // Give quick taps time to release Ctrl without flashing the panel.
    private readonly DispatcherTimer revealSwitcher = new(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(24) };
    private readonly DispatcherTimer pictureSwitcher = new() { Interval = TimeSpan.FromMilliseconds(120) };
    private Grid? switcherSurface;
    private Size switcherSize;
    private Border? switcherSelection;
    private TranslateTransform? switcherOffset;
    private Button? gridClose;
    private CardView? highlighted;
    private FrameworkElement? switcherKeepHint;
    private bool switcherPicturesStarted;
    private int pickedCard = -1;
    private Point pointerStart;
    private bool pointerMoved;
    internal long SwitcherActivation { get; private set; }

    internal Tab? PickedCard => cyclingRecent ? cards.ElementAtOrDefault(pickedCard)?.Tab : null;
    internal bool SwitcherShown => cyclingRecent && switcherSurface != null;
    internal void MarkSwitcherActivation() => SwitcherActivation = System.Diagnostics.Stopwatch.GetTimestamp();

    private IEnumerable<Card> RecentCards()
    {
        if (Active is not { } active) yield break;
        BrowserWindow? regular = this;
        if (LittlePreview)
        {
            yield return new(this, active, []);
            foreach (var moon in Moons()) yield return moon;
            regular = PrivateWindow || active.Private ? null : app.SwitcherParent(CurrentProfile);
        }
        if (regular is { Active: not null } && regular.Active.Private == active.Private)
            foreach (var tab in regular.browser.SwitcherTabs(tab => tab.Suspended))
            {
                var space = regular.browser.Space;
                yield return new(regular, tab, space.Splits.Count == 0 ? [] : SplitPartners(space, tab));
            }
        if (!LittlePreview)
            foreach (var moon in Moons()) yield return moon;

        static Tab[] SplitPartners(Workspace space, Tab tab)
        {
            var split = space.Splits.Find(pair => pair.FirstOrDefault() == tab.Id);
            return split?.Skip(1).Select(id => space.Tabs.Find(member =>
                member.Id == id && member.Private == tab.Private)).OfType<Tab>().ToArray() ?? [];
        }

        IEnumerable<Card> Moons() => PrivateWindow || active.Private ? [] : app.SwitcherMoons(CurrentProfile)
            .Where(window => window != this)
            .Take(TabSwitcher.LittleLimit - (LittlePreview ? 1 : 0))
            .Select(window => new Card(window, window.Active!, []));
    }

    [DllImport("user32.dll", EntryPoint = "IsChild")]
    private static extern bool IsSwitcherChild(nint parent, nint child);

    // Removing the focused editor or swapping a WebView can interrupt the WPF
    // key route between Tab and Ctrl-up. Keep both halves on the same window.
    private void SwitcherMessage(ref System.Windows.Interop.MSG message, ref bool handled)
    {
        const int keyDown = 0x100, keyUp = 0x101;
        const int tab = 0x09, control = 0x11, leftControl = 0xA2, rightControl = 0xA3;
        if (handled || message.message is not (keyDown or keyUp) || closed || !IsActive) return;
        if (message.message == keyDown ? message.wParam != tab :
            !cyclingRecent || message.wParam is not (control or leftControl or rightControl)) return;
        var handle = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        if (message.hwnd != handle && !IsSwitcherChild(handle, message.hwnd)) return;
        if (message.message == keyUp)
        {
            if (!Keyboard.Modifiers.HasFlag(Ctrl)) AcceptSwitcher();
            return;
        }
        handled = SwitcherTabKey(Keyboard.Modifiers, ((long)message.lParam & (1L << 30)) != 0);
    }

    internal bool SwitcherTabKey(ModifierKeys modifiers, bool repeat)
    {
        if (!modifiers.HasFlag(Ctrl) || !IsSwitcherGesture(Key.Tab, modifiers) ||
            (spreadSettings ?? settings)?.KeepsKey(Key.Tab, modifiers) == true) return false;
        // A prior Tab-up may have gone to the previous focus owner. Only
        // suppress repeats when there is actually a gesture in progress.
        if (repeat && cyclingRecent) return true;
        if (spreadSettings != null) CloseSpacesSpread();
        return RunShortcut(Key.Tab, modifiers);
    }

    private void CycleRecent(int direction)
    {
        if (cyclingRecent) { StepCard(direction); return; }
        DismissOverlay();
        ClearHints();
        cards.AddRange(RecentCards());
        if (cards.Count < 2) { cards.Clear(); return; }
        cyclingRecent = switchMode = true;
        pickedCard = direction < 0 ? cards.Count - 1 : 1;
        pointerMoved = false;
        pointerStart = Mouse.GetPosition(root);
        revealSwitcher.Tick += RevealCards;
        revealSwitcher.Start();
        PrepareSwitcher();
    }

    private static int preparedSwitcher;

    private void PrepareSwitcher()
    {
        if (Interlocked.Exchange(ref preparedSwitcher, 1) != 0) return;
        // On the first gesture, use the hold interval to compile the builders.
        // Pass only method handles. No WPF object leaves the dispatcher.
        RuntimeMethodHandle[] builders =
        [
            ((Action)ShowSwitcher).Method.MethodHandle,
            ((Action)BuildSwitcher).Method.MethodHandle,
            ((Func<Card, double, double, double, Border>)BuildSwitcherCard).Method.MethodHandle,
            ((Action<bool>)HighlightCard).Method.MethodHandle,
            ((Func<Card, Button>)SwitcherClose).Method.MethodHandle,
            ((Func<Card, Tab, Border>)SwitcherPictureCell).Method.MethodHandle,
            ((Func<FrameworkElement, double, double, string, Border>)SwitcherPanel).Method.MethodHandle,
            ((Func<double, bool, FrameworkElement>)SwitcherLegend).Method.MethodHandle,
            ((Func<Tab, double, FrameworkElement>)SwitcherMark).Method.MethodHandle,
            ((Action<Border>)StyleSwitcherSelection).Method.MethodHandle
        ];
        ThreadPool.QueueUserWorkItem(static methods =>
        {
            foreach (var method in methods) System.Runtime.CompilerServices.RuntimeHelpers.PrepareMethod(method);
        }, builders, preferLocal: false);
    }

    private void RevealCards(object? sender, EventArgs args) => ShowSwitcher();

    private void EndSwitcher()
    {
        if (!cyclingRecent) return;
        revealSwitcher.Stop();
        revealSwitcher.Tick -= RevealCards;
        pictureSwitcher.Stop();
        pictureSwitcher.Tick -= CaptureSwitcherCards;
        if (switcherSurface != null)
        {
            overlay.SizeChanged -= ResizeSwitcher;
            overlay.Children.Remove(switcherSurface);
        }
        switcherSurface = null;
        switcherSelection = null;
        switcherOffset = null;
        gridClose = null;
        highlighted = null;
        switcherKeepHint = null;
        switcherPicturesStarted = false;
        cards.Clear();
        switcherViews.Clear();
        switcherScreens.Clear();
        switcherRecording.Clear();
        pickedCard = -1;
        cyclingRecent = switchMode = false;
    }

    private void CancelSwitcher(bool restorePage = false)
    {
        var restoreDetachedFocus = Keyboard.FocusedElement is not FrameworkElement { IsVisible: true } element ||
            !element.IsDescendantOf(root);
        DismissOverlay();
        if (restorePage || restoreDetachedFocus) (peek ?? ActivePage)?.FocusPage();
    }

    internal void AcceptSwitcher()
    {
        if (!cyclingRecent) return;
        var chosen = cards.ElementAtOrDefault(pickedCard);
        if (chosen?.Available != true) { CancelSwitcher(); return; }
        var window = chosen.Owner;
        // Don't bounce keyboard focus through the outgoing WebView when
        // leaving an editor. Select will focus the destination after layout.
        if (window == this && !chosen.Members.Contains(Active))
            DismissOverlay(restorePageFocus: false);
        else CancelSwitcher(restorePage: window == this);
        if (window != this) app.SwitchTo(window);
        var tab = chosen.Partners.Count == 0 ? chosen.Tab : chosen.Members.MaxBy(member => member.LastUsed) ?? chosen.Tab;
        window.Select(tab);
    }

    private void StepCard(int direction)
    {
        if (Math.Abs(direction) == TabSwitcher.Columns)
        {
            var peers = cards.Where(item => item.Moon == cards[pickedCard].Moon).ToList();
            var index = peers.IndexOf(cards[pickedCard]);
            var next = cards[pickedCard].Moon ? TabSwitcher.MoveMoon(index, peers.Count, Math.Sign(direction)) :
                TabSwitcher.Move(index, peers.Count, direction);
            pickedCard = cards.IndexOf(peers[next]);
        }
        else pickedCard = TabSwitcher.Move(pickedCard, cards.Count, direction);
        if (!SwitcherShown) ShowSwitcher();
        else HighlightCard();
    }

    private bool SwitcherKey(Key key, ModifierKeys mods)
    {
        if (!cyclingRecent) return false;
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift) return false;
        if (key == Key.Escape) { CancelSwitcher(); return true; }
        if (key == Key.Enter) { AcceptSwitcher(); return true; }
        if (key == Key.Tab && (mods & ~Shift) == Ctrl) { StepCard(mods.HasFlag(Shift) ? -1 : 1); return true; }
        if ((mods & ~Shift) == Ctrl && key is Key.Left or Key.Right or Key.Up or Key.Down)
        {
            StepCard(key switch { Key.Left => -1, Key.Right => 1, Key.Up => -TabSwitcher.Columns, _ => TabSwitcher.Columns });
            return true;
        }
        if (Prefs.SwitcherKeys && mods == Ctrl && key is Key.W or Key.R or Key.M or Key.O)
        {
            var card = cards[pickedCard];
            if (!card.Available) { CancelSwitcher(); return true; }
            switch (key)
            {
                case Key.W: RemoveCard(card); break;
                case Key.O when card.Moon:
                    CancelSwitcher();
                    card.Owner.KeepLittlePage();
                    break;
                case Key.R:
                    foreach (var tab in card.Members)
                        if (card.Owner.Active != tab || !card.Owner.ReloadMarkdown())
                            card.Owner.web.GetValueOrDefault(tab.Id)?.Reload();
                    break;
                case Key.M:
                    foreach (var tab in card.Members) card.Owner.ToggleMute(tab);
                    if (switcherViews.TryGetValue(card, out var view))
                        view.SetMuted(card.Members.Any(tab => tab.Muted));
                    break;
            }
            return true;
        }
        CancelSwitcher();
        return false;
    }

    private void RemoveCard(Card card)
    {
        var index = cards.IndexOf(card);
        if (index < 0 || !card.Available) return;
        var home = cards[0];
        var selected = cards[pickedCard];
        var ring = cards.ToArray();
        if (card.Moon)
        {
            if (card.Owner == this) CancelSwitcher();
            card.Owner.CloseRequested();
        }
        else
        {
            var members = card.Members.OrderBy(tab => tab == card.Owner.Active).ToArray();
            if (members.Length == 1) CloseMember(members[0]);
            else card.Owner.browser.CloseTogether(() =>
            {
                foreach (var tab in members) CloseMember(tab);
            }, TabCloseAction.Selected);

            void CloseMember(Tab tab)
            {
                if (card.Owner.browser.Space.Tabs.Contains(tab) && !card.Owner.PutAway(tab))
                    card.Owner.CloseTab(tab, single: true);
            }
        }
        if (closed) return;
        if (card == home && (!card.Available || card.Tab.PutDown))
        {
            CancelSwitcher(restorePage: true);
            return;
        }

        // A background pin or grouped tab put down keeps its card for this gesture.
        var remaining = ring.Where(item => item.Available).ToArray();
        if (remaining.Length < 2) { CancelSwitcher(restorePage: true); return; }
        var next = remaining.Contains(selected) ? selected :
            ring.Skip(index + 1).Concat(ring.Take(index)).First(remaining.Contains);
        var running = cyclingRecent;
        cards.Clear();
        cards.AddRange(remaining);
        pickedCard = cards.IndexOf(next);
        cyclingRecent = switchMode = true;
        if (!running)
        {
            pointerStart = Mouse.GetPosition(root);
            pointerMoved = false;
        }
        ShowSwitcher();
    }

    private void HighlightCard(bool animate = true)
    {
        var chosen = cards[pickedCard];
        if (!switcherViews.TryGetValue(chosen, out var current) || ReferenceEquals(highlighted, current)) return;
        if (highlighted != null) SetSelected(highlighted, false);
        highlighted = current;
        SetSelected(current, true);

        void SetSelected(CardView view, bool selected)
        {
            var opacity = selected ? 1d : 0d;
            if (view.Selection != null && (double)view.Selection.GetAnimationBaseValue(OpacityProperty) != opacity)
            {
                var from = view.Selection.Opacity;
                view.Selection.BeginAnimation(OpacityProperty, null);
                view.Selection.Opacity = opacity;
                if (animate && !Prefs.InstantMotion && SystemParameters.ClientAreaAnimation)
                    view.Selection.BeginAnimation(OpacityProperty, new DoubleAnimation(from, view.Selection.Opacity,
                        TimeSpan.FromMilliseconds(140)) { FillBehavior = FillBehavior.Stop });
            }
            // Small windows have independent positions and variable widths.
            if (selected && chosen.Moon && view.Close == null)
            {
                view.Close = SwitcherClose(chosen);
                ((Grid)view.Frame.Child).Children.Add(view.Close);
            }
            if (view.Close != null) view.Close.Visibility = selected ? Visibility.Visible : Visibility.Collapsed;
            AutomationProperties.SetItemStatus(view.Pick, selected ? "Selected" : "");
        }
        if (switcherSelection != null && switcherOffset != null && gridClose != null)
        {
            var slide = animate && switcherSelection.Visibility == Visibility.Visible;
            if (gridClose.IsMouseCaptured) gridClose.ReleaseMouseCapture();
            switcherSelection.Visibility = gridClose.Visibility = chosen.Moon ? Visibility.Hidden : Visibility.Visible;
            if (!chosen.Moon)
            {
                var frame = current.Frame;
                var x = Grid.GetColumn(frame) * (frame.Width + 8);
                var y = Grid.GetRow(frame) * (frame.Height + 8);
                // Move one hit target without rebuilding the button template
                // or remeasuring two cards on each keystroke.
                var offset = (TranslateTransform)gridClose.RenderTransform;
                // This hit target already holds the last destination. A
                // horizontal step needn't update either vertical transform.
                if (!slide || offset.X != x)
                {
                    offset.X = x;
                    Design.Slide(switcherOffset, TranslateTransform.XProperty, x, glide: true, animate: slide, maxDurationMs: 200);
                }
                if (!slide || offset.Y != y)
                {
                    offset.Y = y;
                    Design.Slide(switcherOffset, TranslateTransform.YProperty, y, glide: true, animate: slide, maxDurationMs: 200);
                }
                gridClose.CommandParameter = chosen;
                var label = "Close " + chosen.Tab.Label;
                if (AutomationProperties.GetName(gridClose) != label) AutomationProperties.SetName(gridClose, label);
                if (gridClose.ToolTip as string != label) gridClose.ToolTip = label;
            }
        }
        if (switcherKeepHint != null) switcherKeepHint.Visibility = chosen.Moon ? Visibility.Visible : Visibility.Hidden;
        if (!switcherPicturesStarted)
        {
            pictureSwitcher.Stop();
            pictureSwitcher.Start();
        }
    }

    private void ShowSwitcher()
    {
        revealSwitcher.Stop();
        if (!cyclingRecent || cards.Count == 0) return;
        if (switcherSurface == null)
        {
            var surface = new WindowLayer("Tab switcher") { Background = new SolidColorBrush(Color.FromArgb(31, 0, 0, 0)), ClipToBounds = true };
            AutomationProperties.SetAutomationId(surface, "TabSwitcher");
            surface.PreviewMouseMove += (_, args) =>
            {
                var point = args.GetPosition(root);
                if (!pointerMoved && Math.Abs(point.X - pointerStart.X) + Math.Abs(point.Y - pointerStart.Y) <= 2) return;
                pointerMoved = true;
                var hit = cards.FindIndex(card => switcherViews.TryGetValue(card, out var view) &&
                    new Rect(view.Frame.TranslatePoint(default, root), view.Frame.RenderSize).Contains(point));
                if (hit < 0 || hit == pickedCard) return;
                pickedCard = hit;
                HighlightCard();
            };
            surface.MouseLeftButtonDown += (_, args) =>
            {
                if (args.OriginalSource != surface) return;
                args.Handled = true;
                CancelSwitcher(restorePage: true);
            };
            switcherSurface = surface;
            overlay.Background = Brushes.Transparent;
            overlay.Children.Add(surface);
            overlay.Visibility = Visibility.Visible;
            overlay.SizeChanged += ResizeSwitcher;
            pictureSwitcher.Tick += CaptureSwitcherCards;
        }
        BuildSwitcher();
    }

    private void ResizeSwitcher(object? sender, SizeChangedEventArgs args)
    {
        if (switcherSize != root.RenderSize) BuildSwitcher();
    }

    private void BuildSwitcher()
    {
        if (switcherSurface == null || !cyclingRecent) return;
        switcherSize = root.RenderSize;
        var planet = cards.Where(card => !card.Moon).ToArray();
        var moons = cards.Where(card => card.Moon).ToArray();
        var columns = Math.Min(TabSwitcher.Columns, planet.Length);
        var rows = (planet.Length + TabSwitcher.Columns - 1) / TabSwitcher.Columns;
        var moonColumns = TabSwitcher.MoonColumns(moons.Length);
        var perColumn = TabSwitcher.MoonsPerColumn(moons.Length);
        var hostWidth = root.ActualWidth > 0 ? root.ActualWidth : ActualWidth;
        var hostHeight = root.ActualHeight > 0 ? root.ActualHeight : ActualHeight;
        var twoPanels = planet.Length > 0 && moons.Length > 0;
        var moonRoom = moonColumns == 0 ? 0 : 16 + (moonColumns - 1) * 6 + (twoPanels ? 14 : 0);
        var width = Math.Min(176, (hostWidth - 64 - Math.Max(0, columns - 1) * 8 - moonRoom) /
            Math.Max(1, columns + TabSwitcher.MoonScale * moonColumns));
        // Wide, short windows can run out of height before they run out of width.
        if (rows != 0)
            width = Math.Min(width, ((hostHeight - 40 - (rows - 1) * 8 - (Prefs.SwitcherKeys ? 52 : 0)) / rows - 39) / .62 + 16);
        if (perColumn != 0)
            width = Math.Min(width, ((hostHeight - 32 - (perColumn - 1) * 6) / perColumn - 32) / (.62 * TabSwitcher.MoonScale));
        width = Math.Max(40, width);
        var previewHeight = (width - 16) * .62;
        var cardHeight = previewHeight + 39;
        var moonWidth = width * TabSwitcher.MoonScale;
        var panels = new StackPanel
        {
            Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        switcherViews.Clear();
        switcherSelection = null;
        switcherOffset = null;
        gridClose = null;
        highlighted = null;
        switcherKeepHint = null;
        if (planet.Length > 0)
        {
            var content = new StackPanel();
            var grid = new Grid { HorizontalAlignment = HorizontalAlignment.Left, ClipToBounds = true };
            for (var n = 0; n < columns; n++)
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(width + (n + 1 < columns ? 8 : 0)) });
            for (var n = 0; n < rows; n++)
                grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(cardHeight + (n + 1 < rows ? 8 : 0)) });
            switcherOffset = new TranslateTransform();
            switcherSelection = new Border
            {
                Width = width, Height = cardHeight, CornerRadius = new CornerRadius(8),
                RenderTransform = switcherOffset, IsHitTestVisible = false,
                HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top
            };
            AutomationProperties.SetAutomationId(switcherSelection, "TabSwitcherSelection");
            StyleSwitcherSelection(switcherSelection);
            Grid.SetColumnSpan(switcherSelection, columns);
            Grid.SetRowSpan(switcherSelection, rows);
            grid.Children.Add(switcherSelection);
            for (var n = 0; n < planet.Length; n++)
            {
                var card = BuildSwitcherCard(planet[n], width, previewHeight, cardHeight);
                Grid.SetColumn(card, n % TabSwitcher.Columns);
                Grid.SetRow(card, n / TabSwitcher.Columns);
                grid.Children.Add(card);
            }
            gridClose = SwitcherClose(planet[0]);
            gridClose.RenderTransform = new TranslateTransform();
            Grid.SetColumnSpan(gridClose, columns);
            Grid.SetRowSpan(gridClose, rows);
            grid.Children.Add(gridClose);
            content.Children.Add(grid);
            if (Prefs.SwitcherKeys)
            {
                var moonsWidth = moonWidth * moonColumns + moonRoom;
                content.Children.Add(SwitcherLegend(Math.Max(72, hostWidth - moonsWidth - 64), moons.Length > 0));
            }
            panels.Children.Add(SwitcherPanel(content, 12, 12, "TabSwitcherGrid"));
        }
        if (moons.Length > 0)
        {
            var columnsPanel = new StackPanel { Orientation = Orientation.Horizontal };
            for (var column = 0; column < moonColumns; column++)
            {
                var stack = new StackPanel { Width = moonWidth, VerticalAlignment = VerticalAlignment.Center };
                if (column > 0) stack.Margin = new Thickness(6, 0, 0, 0);
                foreach (var moon in moons.Skip(column * perColumn).Take(perColumn))
                {
                    var screens = moon.Owner.web.GetValueOrDefault(moon.Tab.Id)?.PageScreens ?? switcherScreens.GetValueOrDefault(moon);
                    var size = Math.Max(24, moonWidth * TabSwitcher.MoonSize(screens));
                    var card = BuildSwitcherCard(moon, size, Math.Max(6, (size - 12) * .62), double.NaN);
                    card.HorizontalAlignment = HorizontalAlignment.Center;
                    if (stack.Children.Count != 0) card.Margin = new Thickness(0, 6, 0, 0);
                    stack.Children.Add(card);
                }
                columnsPanel.Children.Add(stack);
            }
            var content = new StackPanel();
            content.Children.Add(columnsPanel);
            if (planet.Length == 0 && Prefs.SwitcherKeys) content.Children.Add(SwitcherLegend(hostWidth - 64, true));
            var panel = SwitcherPanel(content, 8, 10, "TabSwitcherMoons");
            if (twoPanels) panel.Margin = new Thickness(14, 0, 0, 0);
            panels.Children.Add(panel);
        }
        switcherSurface.Children.Clear();
        switcherSurface.Children.Add(panels);
        HighlightCard(animate: false);
    }

    private Border SwitcherPanel(FrameworkElement content, double padding, double radius, string id)
    {
        var panel = new Border { Child = content, Padding = new Thickness(padding - 1), CornerRadius = new CornerRadius(radius),
            BorderThickness = new Thickness(1), VerticalAlignment = VerticalAlignment.Center };
        Design.Use(panel, Border.BackgroundProperty, "Ground");
        Design.Use(panel, Border.BorderBrushProperty, "Hairline");
        AutomationProperties.SetAutomationId(panel, id);
        PanelGround(panel);
        return panel;
    }

    private static void StyleSwitcherSelection(Border selection)
    {
        if (SystemParameters.HighContrast)
        {
            selection.BorderThickness = new Thickness(1);
            Design.Use(selection, Border.BorderBrushProperty, "Ink");
        }
        else Design.Use(selection, Border.BackgroundProperty, "Faint");
    }

    private FrameworkElement SwitcherLegend(double width, bool hasMoons)
    {
        var legend = new WrapPanel { Margin = new Thickness(0, 10, 0, 0), MaxWidth = width, HorizontalAlignment = HorizontalAlignment.Left };
        AutomationProperties.SetAutomationId(legend, "TabSwitcherKeys");
        Hint("W", "Close");
        Hint("R", "Reload");
        Hint("M", "Mute");
        if (hasMoons) switcherKeepHint = Hint("O", "Open in Search");
        return legend;

        FrameworkElement Hint(string key, string action)
        {
            var hint = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 14, 0) };
            var shortcut = Design.Text("Ctrl+" + key, "Ink", 10.5);
            shortcut.FontWeight = FontWeights.Medium;
            shortcut.Margin = new Thickness(0, 0, 4, 0);
            hint.Children.Add(shortcut);
            hint.Children.Add(Design.Text(action, "Muted", 10.5));
            legend.Children.Add(hint);
            return hint;
        }
    }

    private Border SwitcherPictureCell(Card card, Tab tab)
    {
        var cell = new Border { ClipToBounds = true };
        AutomationProperties.SetAutomationId(cell, "TabSwitcherPicture");
        Design.Use(cell, Border.BackgroundProperty, "Hover");
        cell.Child = card.Owner.SwitcherPreview(tab) is { } image
            ? new Image { Source = image, Stretch = Stretch.UniformToFill }
            : card.Owner.SwitcherMark(tab, card.Moon ? 18 : 26);
        return cell;
    }

    private Border BuildSwitcherCard(Card card, double width, double previewHeight, double height)
    {
        var moon = card.Moon;
        var inset = moon ? 6 : 8;
        // Most cards have one picture. Only split views need a lookup
        // for independent previews arriving after the panel has opened.
        var picture = SwitcherPictureCell(card, card.Tab);
        Dictionary<Tab, Border>? partners = null;
        FrameworkElement visual = picture;
        if (card.Partners.Count > 0)
        {
            partners = new(card.Partners.Count);
            var panes = new Grid();
            panes.ColumnDefinitions.Add(new ColumnDefinition());
            panes.Children.Add(visual);
            foreach (var partner in card.Partners)
            {
                panes.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2) });
                panes.ColumnDefinitions.Add(new ColumnDefinition());
                var cell = partners[partner] = SwitcherPictureCell(card, partner);
                Grid.SetColumn(cell, panes.ColumnDefinitions.Count - 1);
                panes.Children.Add(cell);
            }
            visual = panes;
        }
        var corner = moon ? 4 : 5;
        if (moon)
        {
            var titlebar = new Border { Height = 5, VerticalAlignment = VerticalAlignment.Top };
            Design.Use(titlebar, Border.BackgroundProperty, "Hairline");
            var outline = new Border { BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(corner), IsHitTestVisible = false };
            Design.Use(outline, Border.BorderBrushProperty, "Hairline");
            visual.Margin = new Thickness(0, 5, 0, 0);
            visual = new Grid { Children = { titlebar, visual, outline } };
        }
        visual.Height = previewHeight;
        visual.SizeChanged += (_, args) =>
            visual.Clip = new RectangleGeometry(new Rect(default, args.NewSize), corner, corner);

        var caption = new DockPanel { Margin = new Thickness(0, moon ? 5 : 7, 0, 0) };
        if (!moon && Prefs.SiteIcons && card.Tab.Url != Address.Blank)
        {
            var mark = card.Owner.SwitcherMark(card.Tab, 13);
            mark.Margin = new Thickness(0, 0, 6, 0);
            caption.Children.Add(mark);
        }
        var title = card.Partners.Count == 0 ? card.Tab.Label : card.Caption;
        var label = Design.Text(title, "Ink", moon ? 10.5 : 11.5);
        caption.Children.Add(label);
        var body = new StackPanel { Margin = new Thickness(inset), VerticalAlignment = VerticalAlignment.Top, ClipToBounds = true };
        body.Children.Add(visual);
        body.Children.Add(caption);

        var pick = new SwitcherButton(body);
        AutomationProperties.SetName(pick, (moon ? "Switch to the small window " : "Switch to ") + title);
        pick.Click += (_, _) =>
        {
            var index = cards.IndexOf(card);
            if (index < 0) return;
            pickedCard = index;
            AcceptSwitcher();
        };
        FrameworkElement content = pick;
        Border? selection = null;
        if (moon)
        {
            selection = new Border { CornerRadius = new CornerRadius(6), IsHitTestVisible = false, Opacity = 0 };
            StyleSwitcherSelection(selection);
            content = new Grid { Children = { selection, pick } };
        }
        var frame = new Border
        {
            Child = content, Width = width, Height = height, HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top, ClipToBounds = true
        };
        AutomationProperties.SetAutomationId(frame, moon ? "TabSwitcherMoonCard" : "TabSwitcherCard");
        var view = switcherViews[card] = new CardView(frame, pick, selection, caption, visual, picture, partners);
        if (card.Tab.Muted || card.Partners.Count > 0 && card.Partners.Any(tab => tab.Muted)) view.SetMuted(true);
        if (switcherRecording.Contains(card)) view.ShowRecording();
        return frame;
    }

    private Button SwitcherClose(Card card)
    {
        var moon = card.Moon;
        var inset = moon ? 6 : 8;
        var closeSize = moon ? 14 : 16;
        Button close = null!;
        close = Design.Button(Design.Icon("\uE711", "Ink", closeSize / 2.0), "Close " + card.Tab.Label,
            () => { if (close.IsVisible && close.CommandParameter is Card target) RemoveCard(target); }, "Ground");
        close.CommandParameter = card;
        Design.Use(close, Control.BorderBrushProperty, "Hairline");
        close.Focusable = close.IsTabStop = false;
        close.Padding = new Thickness(0);
        close.Tag = new CornerRadius(closeSize / 2.0);
        close.MinHeight = close.Width = close.Height = closeSize;
        close.Margin = new Thickness(inset + 3, inset + 3, 0, 0);
        close.HorizontalAlignment = HorizontalAlignment.Left;
        close.VerticalAlignment = VerticalAlignment.Top;
        AutomationProperties.SetAutomationId(close, "TabSwitcherClose");
        return close;
    }

    // The entire card is one hit target. Host the existing visual directly
    // while keeping Button click routing and its accessibility peer.
    private sealed class SwitcherButton : Button
    {
        private readonly FrameworkElement body;

        internal SwitcherButton(FrameworkElement body)
        {
            Focusable = IsTabStop = false;
            Template = null;
            Content = this.body = body;
            AddVisualChild(body);
        }

        protected override int VisualChildrenCount => body == null ? 0 : 1;
        protected override Visual GetVisualChild(int index) =>
            index == 0 && body != null ? body : throw new ArgumentOutOfRangeException(nameof(index));

        protected override Size MeasureOverride(Size constraint)
        {
            body.Measure(constraint);
            return body.DesiredSize;
        }

        protected override Size ArrangeOverride(Size size)
        {
            body.Arrange(new Rect(size));
            return size;
        }

        protected override void OnRender(DrawingContext dc) =>
            dc.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));
    }

    private FrameworkElement SwitcherMark(Tab tab, double size)
    {
        if (tab.Private) return Design.Icon("\uE72E", "Muted", size * .65);
        if (Prefs.SiteIcons && web.GetValueOrDefault(tab.Id)?.Favicon is { } icon)
            return new Image { Source = icon, Width = size, Height = size };
        var rune = tab.Label.EnumerateRunes().FirstOrDefault().ToString();
        var mark = Design.Text(string.IsNullOrWhiteSpace(rune) || rune == "\0" ? "+" : rune.ToUpperInvariant(), "Muted", size * .7);
        mark.HorizontalAlignment = HorizontalAlignment.Center;
        return mark;
    }

    private readonly DispatcherTimer previewWarmup = new(DispatcherPriority.ApplicationIdle);
    private readonly HashSet<TabPage> warmingPreviews = [];
    private long previewAfter;

    private void DeferSwitcherPreview()
    {
        // Starting CapturePreview while a long page is moving competes with
        // Chromium for the current frame. No timer churn on a wheel burst.
        previewAfter = Environment.TickCount64 + 350;
    }

    private void ScheduleSwitcherPreview()
    {
        previewWarmup.Stop();
        if (closed || PrivateWindow || !IsVisible || Active?.Private != false) return;
        var panes = browser.Space.Panes;
        if (panes.Count == 1 && ActivePage == null) return;
        previewWarmup.Interval = TimeSpan.FromMilliseconds(panes.Count > 1 ? 120 : 450);
        previewWarmup.Start();
    }

    private async Task WarmSwitcherPreview()
    {
        if (closed || !IsVisible || PrivateWindow) return;
        var remaining = previewAfter - Environment.TickCount64;
        if (remaining > 0)
        {
            previewWarmup.Interval = TimeSpan.FromMilliseconds(remaining);
            previewWarmup.Start();
            return;
        }
        var space = browser.Space;
        if (space.Tabs.Count > 1) PrepareSwitcher();
        var panes = space.Panes;
        // A faster pane can still be showing the initial frame while its
        // neighbour starts. Warm the split together after both have painted.
        if (panes.Count > 1 && panes.Any(id => web.GetValueOrDefault(id) is
            { IsDisposed: false, Tab.Private: false } page && (page.Loading || page.SleepDocument == 0))) return;
        await Task.WhenAll(panes.Select(Warm));

        async Task Warm(Guid id)
        {
            if (web.GetValueOrDefault(id) is not { IsDisposed: false, Loading: false, Tab.Private: false } target ||
                target.SleepDocument == 0 || switcherPreviews.ContainsKey(id) || !warmingPreviews.Add(target)) return;
            var navigation = target.SleepDocument;
            var address = target.Tab.Url;
            try
            {
                var capture = await target.PrepareSwitcherPreview(refresh: panes.Count > 1);
                if (!closed && !target.IsDisposed && browser.Space == space && web.GetValueOrDefault(id) == target &&
                    target.SleepDocument == navigation && target.Tab.Url == address)
                    RememberSwitcherDeparture(id, capture);
            }
            finally { warmingPreviews.Remove(target); }
        }
    }

    internal void RememberSwitcherDeparture(Guid id, BitmapSource? image)
    {
        if (image == null || PrivateWindow || web.GetValueOrDefault(id) is not { } page || page.Tab.Private ||
            !browser.Space.Tabs.Contains(page.Tab)) return;
        switcherPreviews[id] = new(new(page), page.Tab.Url, page.SleepDocument, image, System.Diagnostics.Stopwatch.GetTimestamp());
        if (switcherPreviews.Count > TabSwitcher.Limit)
            switcherPreviews.Remove(switcherPreviews.MinBy(item => item.Value.Time).Key);
    }

    internal void ForgetSwitcherPreview(Guid id) => switcherPreviews.Remove(id);

    internal void ForgetSwitcherPreview(TabPage page)
    {
        if (switcherPreviews.TryGetValue(page.Tab.Id, out var picture) &&
            (!picture.Page.TryGetTarget(out var previous) || previous == page))
            ForgetSwitcherPreview(page.Tab.Id);
    }

    private BitmapSource? SwitcherPreview(Tab tab)
    {
        if (tab.Private || PrivateWindow || tab.PutDown || web.GetValueOrDefault(tab.Id) is not { } page) return null;
        return switcherPreviews.TryGetValue(tab.Id, out var picture) && picture.Page.TryGetTarget(out var target) && target == page &&
            picture.Address == tab.Url && picture.Navigation == page.SleepDocument ? picture.Image : page.PreviewImage;
    }

    private async void CaptureSwitcherCards(object? sender, EventArgs args)
    {
        pictureSwitcher.Stop();
        if (switcherSurface is not { } surface || switcherPicturesStarted) return;
        switcherPicturesStarted = true;
        var selected = cards[pickedCard];
        var order = cards.OrderByDescending(card => card == selected).ToArray();

        // A preview arriving while the highlight is moving must not replace
        // the panel, reset the animation or capture the whole WPF visual tree.
        async Task Picture(Card card, Tab tab)
        {
            var owner = card.Owner;
            if (owner.PrivateWindow || tab.Private || !owner.browser.Space.Panes.Contains(tab.Id) ||
                owner.web.GetValueOrDefault(tab.Id) is not { } page) return;
            var navigation = page.SleepDocument;
            var url = tab.Url;
            var image = owner.SwitcherPreview(tab) ?? await page.PrepareSwitcherPreview();
            if (image == null || switcherSurface != surface || !card.Available || page.IsDisposed ||
                page.SleepDocument != navigation || tab.Url != url || owner.web.GetValueOrDefault(tab.Id) != page ||
                !switcherViews.TryGetValue(card, out var view)) return;
            var cell = card.Tab == tab ? view.Picture : view.Partners?.GetValueOrDefault(tab);
            if (cell == null) return;
            owner.RememberSwitcherDeparture(tab.Id, image);
            if (cell.Child is not Image current || current.Source != image)
                cell.Child = new Image { Source = image, Stretch = Stretch.UniformToFill };
        }

        async Task Read(Card card)
        {
            if (switcherSurface != surface || !card.Available) return;
            var members = card.Members.Select(tab => card.Owner.web.GetValueOrDefault(tab.Id)).OfType<TabPage>().ToArray();
            var states = await Task.WhenAll(members.Select(page => page.ReadSwitcherState(card.Moon && page.PageScreens == null)));
            if (switcherSurface != surface || !card.Available || !switcherViews.TryGetValue(card, out var view)) return;
            if (states.Any(state => state.Recording))
            {
                switcherRecording.Add(card);
                view.ShowRecording();
            }
            if (card.Moon && states.FirstOrDefault().Screens is double screens)
            {
                switcherScreens[card] = screens;
                if (view.Frame.Parent is StackPanel column)
                {
                    var width = Math.Max(24, column.Width * TabSwitcher.MoonSize(screens));
                    view.Frame.Width = width;
                    view.Visual.Height = Math.Max(6, (width - 12) * .62);
                }
            }
        }
        var reading = new List<Task>();
        foreach (var card in order)
        {
            if (switcherSurface != surface) break;
            if (card.Available)
                foreach (var tab in card.Members) reading.Add(Picture(card, tab));
            reading.Add(Read(card));
            await Task.Delay(40);
        }
        await Task.WhenAll(reading);
    }
}

internal sealed partial class TabPage
{
    internal async Task<(bool Recording, double? Screens)> ReadSwitcherState(bool moon)
    {
        if (disposed || Core is not { IsSuspended: false } core || Loading) return default;
        var navigation = SleepDocument;
        var call = $"['on a call','recording the screen'].includes(globalThis.{sleepProbe}?.()?.[1])";
        var screens = moon ? "document.scrollingElement?.scrollHeight / Math.max(1, innerHeight)" : "null";
        try
        {
            PruneMediaFrames();
            var result = await Task.WhenAll(mediaFrames.Values.Select(frame => frame.Run(call))
                .Prepend(core.ExecuteScriptAsync($"[{call}, {screens}]"))).WaitAsync(TimeSpan.FromSeconds(2));
            if (disposed || navigation != SleepDocument) return default;
            using var json = JsonDocument.Parse(result[0]);
            var fields = json.RootElement;
            if (fields.ValueKind != JsonValueKind.Array || fields.GetArrayLength() != 2) return default;
            var recording = Tab.Capture != CaptureDevices.None || fields[0].ValueKind == JsonValueKind.True || result.Skip(1).Contains("true");
            double? ratio = fields[1].ValueKind == JsonValueKind.Number && fields[1].TryGetDouble(out var value) &&
                value > 0 && double.IsFinite(value) ? value : null;
            return (recording, ratio);
        }
        catch (Exception error) when (error is JsonException or TimeoutException or InvalidOperationException or
            ArgumentException or COMException or NotSupportedException) { return default; }
    }
}
