using System.Runtime.InteropServices;
using System.Windows.Interop;
using Forms = System.Windows.Forms;

namespace Search.Windows;

internal sealed partial class TabPage
{
    internal void TransferTo(BrowserWindow window)
    {
        CancelPermission();
        ReleaseWebInspector();
        owner.FinishStartup(View);
        owner = window;
        RefreshGlassCanvas();
    }
}

internal sealed partial class BrowserWindow
{
    private bool OffersPinless => !Transient && !little && browser.OffersPinless;

    private bool AcceptsWindowMove(Tab[] tabs, BrowserWindow other) =>
        !closed && !Transient && !little && !other.closed && !other.Transient && !other.little && !other.IsTucked &&
        browser.CanMoveToWindow(tabs, other.browser);

    private MenuItem? WindowMoveMenu(Tab anchor, Tab[] picked)
    {
        Tab[] moving = picked.Length > 1 ? picked : [anchor];
        if (PrivateWindow || Transient || little || moving.Any(tab => tab.IsPin)) return null;
        var targets = app.Windows.OfType<BrowserWindow>().Where(window => window.IsVisible &&
            AcceptsWindowMove(moving, window)).ToArray();
        MenuItem New(string label)
        {
            var item = SectionMenuItem(label, () =>
            {
                if (!closed && browser.Space.Tabs.Count > 1 && browser.Space.Tabs.Contains(anchor) && !anchor.IsPin)
                    MoveToWindow(anchor);
            });
            item.IsEnabled = browser.Space.Tabs.Count > 1;
            return item;
        }
        if (targets.Length == 0) return moving.Length == 1 ? New("Move to new window") : null;
        var menu = new MenuItem { Header = "Move to Window" };
        if (moving.Length == 1)
        {
            menu.Items.Add(New("New Window"));
            menu.Items.Add(new Separator());
        }
        foreach (var target in targets)
        {
            var page = WindowName(target.Active?.Label ?? "Window", target.PrivateWindow || target.Active?.Private == true);
            var suffix = target.PrivateWindow ? "Private" : Prefs.UsesSpaces ? target.browser.Space.Name : null;
            var label = string.IsNullOrEmpty(suffix) ? page : $"{page} — {suffix}";
            menu.Items.Add(SectionMenuItem(label, () => _ = MoveToExistingWindow(moving, target)));
        }
        return menu;
    }

    // Keep a selection intact while checking the live documents. Only a
    // regular page changing sign-in stores needs a new controller.
    internal async Task<bool> MoveToExistingWindow(Tab[] moving, BrowserWindow destination,
        Tab? carried = null, System.Drawing.Point? drop = null)
    {
        if (!AcceptsWindowMove(moving, destination) || carried != null && !moving.Contains(carried)) return false;
        var from = browser.Space;
        if (MirrorsTabs && destination.MirrorsTabs && moving.All(tab => tab.CanHaveTwin))
        {
            app.FlushTwins();
            var shared = destination.SpaceRows.FirstOrDefault(space => App.TwinKey(space) == App.TwinKey(from));
            if (shared != null && moving.All(tab => shared.Tabs.Any(peer => SamePage(tab, peer))))
            {
                var twin = shared.Tabs.First(peer => SamePage(moving[^1], peer));
                if (shared != destination.browser.Space) destination.ChangeSpace(shared, taking: twin);
                else destination.Select(twin);
                destination.Activate();
                return true;
            }
        }
        if (drop is { } location && carried != null && CanMoveDraggedTab(carried, destination))
            return MoveDraggedTab(carried, destination, location);
        var to = destination.browser.Space;
        var targetStore = to.SignInStore(to.Profile);
        var sourceStore = from.SignInStore(from.Profile);
        var reopen = moving.Where(tab => !tab.Private && !from.SharesStore(to)).ToArray();
        var pages = reopen.Select(tab => (Tab: tab, Page: web.GetValueOrDefault(tab.Id)))
            .Select(item => (item.Tab, item.Page, State: item.Page?.SleepState)).ToArray();
        bool StillHere() => AcceptsWindowMove(moving, destination) && browser.Space == from && destination.browser.Space == to &&
            to.SignInStore(to.Profile) == targetStore && from.SignInStore(from.Profile) == sourceStore &&
            pages.All(item => web.GetValueOrDefault(item.Tab.Id) == item.Page && item.Page?.IsDisposed != true &&
                item.Page?.SleepState == item.State);

        var checks = await Task.WhenAll(pages.Where(item => item.Page?.Core != null).Select(item => item.Page!.CheckSleep()));
        if (!StillHere()) return false;
        if (checks.Any(check => check is not { Typed: false }))
        {
            var agreed = app.IsTest ? ConfirmMoveToSeparateSignInsForTest?.Invoke() == true :
                MessageBox.Show(this, $"Pages will reopen with the sign-ins of {to.Name}. Unsaved form entries may be lost. Move anyway?",
                    moving.Length == 1 ? "Move Tab" : "Move Tabs", MessageBoxButton.YesNo, MessageBoxImage.Question,
                    MessageBoxResult.No) == MessageBoxResult.Yes;
            if (!agreed || !StillHere()) return false;
        }
        if (!moving.All(CanTransferTab) || !StillHere()) return false;
        var live = moving.Except(reopen).ToArray();
        if (live.Length > 0 && !TransferTabPages(live, destination)) return false;
        foreach (var tab in reopen)
        {
            ReleasePage(tab);
            tab.Waiting = true;
            tab.Zoom = tab.LegacyZoom = null;
            tab.ScrollX = tab.ScrollY = 0;
        }
        DetachMovedTabs(moving, leaveBlank: true);
        var focus = carried ?? moving[^1];
        var (slot, group) = drop is { } point ? destination.TabDropSlot(focus, point) :
            (destination.browser.WindowArrivalSlot(), (Guid?)null);
        destination.AcceptMovedTabs(moving, focus, slot, group, fromDrag: drop != null, replaceBlank: drop == null);
        destination.Activate();
        return true;
    }

    internal void TogglePinless()
    {
        if (!OffersPinless) return;
        EndSwitcher();
        DismissOverlay();
        ReleaseFind();
        browser.TogglePinless();
        Draw();
        app.Dirty();
    }

    internal BrowserWindow? MoveToWindow(Tab tab, System.Drawing.Point? drop = null, bool show = true)
    {
        Tab[] moving = drop == null ? [tab] : browser.WindowDragTabs(tab);
        if (!moving.All(CanTransferTab) || drop != null && !moving.SequenceEqual(browser.WindowDragTabs(tab))) return null;
        if (drop == null && OpenTwinInNewWindow(tab, drop, show) is { } twinWindow) return twinWindow;
        var record = browser.NewWindowRecord(tab, !Transient && !little);
        if (tab.IsPin) record.Pinless = false;
        var placeholder = new Tab { Private = record.PrivateWindow };
        var row = record.Spaces[0];
        row.Tabs.Remove(tab);
        row.Tabs.Add(placeholder);
        row.ActiveId = placeholder.Id;
        var window = app.OpenWindow(record, show: false);
        if (drop is { } location)
        {
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            window.SourceInitialized += (_, _) => window.PlaceAtDrop(location);
        }
        if (!TransferTabPages(moving, window))
        {
            window.browser.Space.Tabs.Clear();
            window.browser.Space.ActiveId = null;
            window.CloseRequested();
            return null;
        }
        DetachMovedTabs(moving, leaveBlank: drop != null);
        window.browser.Space.Tabs.Remove(placeholder);
        window.AcceptMovedTabs(moving, tab, window.browser.Space.Tabs.Count, group: null, fromDrag: drop != null);
        if (show)
        {
            window.Show();
            window.Activate();
        }
        return window;
    }

    // Work in physical coordinates when moving across monitors with different scaling.
    private void PlaceAtDrop(System.Drawing.Point cursor)
    {
        var screen = Forms.Screen.FromPoint(cursor);
        var area = screen.WorkingArea;
        var scale = DropScale(screen);
        // The destination may be narrower in logical units than the primary display.
        MinWidth = Math.Min(MinWidth, area.Width / scale.DpiScaleX);
        MinHeight = Math.Min(MinHeight, area.Height / scale.DpiScaleY);
        var frame = TabDropBounds(area, cursor, new Size(Width, Height), scale, new Point(95, 48), Prefs.SidebarOnRight);
        const uint noZOrder = 0x0004, noActivate = 0x0010;
        PlaceWindow(new WindowInteropHelper(this).Handle, 0, frame.X, frame.Y, frame.Width, frame.Height, noZOrder | noActivate);
    }

    private static DpiScale DropScale(Forms.Screen screen)
    {
        var area = screen.WorkingArea;
        var logical = LittleWorkArea(screen);
        return new DpiScale(area.Width / logical.Width, area.Height / logical.Height);
    }

    internal static System.Drawing.Rectangle TabDropBounds(System.Drawing.Rectangle area, System.Drawing.Point cursor,
        Size size, DpiScale scale, Point hold, bool right = false)
    {
        // Only the size and grip are logical. Desk coordinates can already
        // be negative and must never be rescaled relative to the primary.
        var width = Math.Min(area.Width, (int)Math.Ceiling(size.Width * scale.DpiScaleX));
        var height = Math.Min(area.Height, (int)Math.Ceiling(size.Height * scale.DpiScaleY));
        var inset = (int)Math.Round(hold.X * scale.DpiScaleX);
        var x = Math.Clamp(cursor.X - (right ? width - inset : inset), area.Left, area.Right - width);
        var y = Math.Clamp(cursor.Y - (int)Math.Round(hold.Y * scale.DpiScaleY), area.Top, area.Bottom - height);
        return new System.Drawing.Rectangle(x, y, width, height);
    }

    [DllImport("user32.dll", EntryPoint = "SetWindowPos")]
    private static extern bool PlaceWindow(nint hwnd, nint after, int x, int y, int width, int height, uint flags);
}
