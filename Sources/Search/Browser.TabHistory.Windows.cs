using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows.Automation;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;

namespace Search.Windows;

internal sealed partial class TabPage
{
    internal sealed record HistoryEntry(int Id, Uri Url, string Title, int SavedSteps = 0);

    internal bool HasHistory(bool back) => Core is { IsSuspended: false } core &&
        Tab.Url != Address.Blank && !Address.IsInternal(Tab.Url) && ((back ? core.CanGoBack : core.CanGoForward) ||
            !IsPeek && owner.SavedSteps(Tab, back).Any());

    internal static async Task<HistoryEntry[]> ReadHistory(CoreWebView2 core, bool back)
    {
        try
        {
            using var history = JsonDocument.Parse(await core.CallDevToolsProtocolMethodAsync("Page.getNavigationHistory", "{}"));
            var root = history.RootElement;
            if (!root.TryGetProperty("currentIndex", out var current) || !current.TryGetInt32(out var index) ||
                !root.TryGetProperty("entries", out var entries) || entries.ValueKind != JsonValueKind.Array ||
                index < 0 || index >= entries.GetArrayLength()) return [];

            var side = back ? entries.EnumerateArray().Take(index).Reverse() : entries.EnumerateArray().Skip(index + 1);
            var result = new List<HistoryEntry>();
            foreach (var entry in side)
            {
                if (!entry.TryGetProperty("id", out var id) || !id.TryGetInt32(out var entryId) ||
                    !entry.TryGetProperty("url", out var address) ||
                    !Uri.TryCreate(address.GetString(), UriKind.Absolute, out var url)) continue;
                url = Address.WithoutCredentials(url);
                var title = entry.TryGetProperty("title", out var label) ? label.GetString()?.Trim() : null;
                result.Add(new(entryId, url, string.IsNullOrEmpty(title)
                    ? (url.Host.Length == 0 ? url.AbsoluteUri : url.IdnHost)
                    : title));
            }
            return result.ToArray();
        }
        catch (Exception error) when (HistoryUnavailable(error)) { return []; }
    }

    internal static async Task GoToHistoryEntry(CoreWebView2 core, int entryId)
    {
        try
        {
            await core.CallDevToolsProtocolMethodAsync("Page.navigateToHistoryEntry", JsonSerializer.Serialize(new { entryId }));
        }
        catch (Exception error) when (HistoryUnavailable(error)) { }
    }

    private static bool HistoryUnavailable(Exception error) =>
        error is InvalidOperationException or ArgumentException or COMException or JsonException or OperationCanceledException;
}

internal sealed partial class BrowserWindow
{
    // WebView2 has no history-clone operation. Reuse the native-document
    // boundary stacks. Only the current URL loads when duplicating, and a
    // later Back or Forward loads the requested destination on demand.
    internal async Task DuplicateTab(Tab original)
    {
        var space = browser.Space;
        var address = original.Url;
        var front = Active;
        var profile = CurrentProfile;
        var page = web.GetValueOrDefault(original.Id);
        var navigation = page?.MarkdownNavigationId;
        var native = page == null ? null : await Snapshot(page);
        if (closed || browser.Space != space || Active != front || CurrentProfile != profile ||
            !space.Tabs.Contains(original) || original.Url != address || page?.IsDisposed == true ||
            page?.MarkdownNavigationId != navigation) return;
        var back = SavedSteps(original, true).Reverse().Concat(native?.Back ?? []).ToArray();
        var forward = SavedSteps(original, false).Reverse().Concat(native?.Forward ?? []).ToArray();
        var copy = OpenTab(address, original.Private, privateStoreId: original.Private ? original.PrivateStoreId ?? original.Id : null);
        if (copy == original || copy.Private != original.Private || Address.IsInternal(address) ||
            back.Length + forward.Length == 0) return;
        var destination = app.Windows.OfType<BrowserWindow>().FirstOrDefault(w => w.Active == copy);
        if (destination == null || destination.CurrentProfile != profile) return;
        var state = destination.MarkdownFor(copy);
        foreach (var url in back) state.Back.Push(url);
        foreach (var url in forward) state.Forward.Push(url);
        destination.DrawChrome();
    }

    internal IEnumerable<Uri> SavedSteps(Tab tab, bool back) =>
        markdownStates.TryGetValue(tab, out var state) ? state.Steps(back) : [];

    internal async Task<TabPage.HistoryEntry[]> HistoryEntries(TabPage page, CoreWebView2 core, bool back)
    {
        var native = await TabPage.ReadHistory(core, back);
        if (page.IsPeek) return native;
        return native.Concat(SavedSteps(page.Tab, back).Select((url, index) =>
            new TabPage.HistoryEntry(0, url, url.Host.Length == 0 ? url.AbsoluteUri : url.IdnHost, index + 1))).ToArray();
    }

    private readonly List<(Button Button, bool Back)> historyButtons = [];
    private ContextMenu? tabHistoryMenu;
    private int tabHistoryRequest;

    private TabPage? HistoryPage(Tab? pane = null)
    {
        if (closed) return null;
        if (pane == null) return peek ?? ActivePage;
        if (!browser.Space.Panes.Contains(pane.Id)) return null;
        if (peekFrom == pane.Id) return peek;
        if (Prefs.KeepPeeksOpen && PeeksFor(pane).LastOrDefault() is { } preview) return preview;
        return web.GetValueOrDefault(pane.Id);
    }

    private IEnumerable<(string Name, Action? Run)> HistoryMenuCommands()
    {
        var page = HistoryPage();
        if (page?.HasHistory(back: true) == true)
            yield return ("Show Back History", () => ExecuteCommand(AddressCommands.BackHistory));
        if (page?.HasHistory(back: false) == true)
            yield return ("Show Forward History", () => ExecuteCommand(AddressCommands.ForwardHistory));
    }

    private void HistoryClick(bool back, Tab? pane = null)
    {
        var modifiers = Keyboard.Modifiers;
        if (modifiers.HasFlag(ModifierKeys.Control))
        {
            if (HistoryPage(pane) is { } page) _ = OpenHistoryStep(page, back, modifiers);
            return;
        }
        if (pane != null) FocusPane(pane);
        _ = StepPage(back, peek ?? ActivePage);
    }

    internal async Task OpenHistoryStep(TabPage page, bool back, ModifierKeys modifiers, TabPage.SwipeHistoryEntry? picked = null)
    {
        if (page.Core is not { } core || !page.HasHistory(back)) return;
        var source = page.IsPeek ? browser.Space.Tabs.Find(tab => tab.Id == peekFrom) : page.Tab;
        if (source == null || source.Private != page.Tab.Private || HistoryPage(source) != page) return;
        var front = Active;
        var navigation = page.MarkdownNavigationId;
        var current = core.Source;
        var entries = await HistoryEntries(page, core, back);
        var target = picked == null ? entries.FirstOrDefault() : entries.FirstOrDefault(entry =>
            entry.Id == picked.Id && entry.SavedSteps == picked.SavedSteps && entry.Url.AbsoluteUri == picked.Url);
        // The native history list is asynchronous. Don't act on a different
        // document, a switched tab or a page transferred into another window.
        if (closed || page.IsDisposed || page.Core != core || Active != front || HistoryPage(source) != page ||
            page.MarkdownNavigationId != navigation || core.Source != current ||
            target?.Url is not { } url || !Address.IsWebContent(url) ||
            url.AbsoluteUri == Address.Blank) return;
        OpenPageLink(source, url, modifiers.HasFlag(ModifierKeys.Shift), controlClick: false);
    }

    private void HookHistoryButton(Button button, bool back, Tab? pane = null)
    {
        var hold = new DispatcherTimer(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(350) };
        var origin = new Point();
        TabPage? pressedPage = null;
        var consumed = false;
        void CancelHold()
        {
            hold.Stop();
            pressedPage = null;
        }
        if (pane == null) button.Loaded += (_, _) => historyButtons.Add((button, back));
        button.Unloaded += (_, _) =>
        {
            CancelHold();
            if (pane == null) historyButtons.Remove((button, back));
        };
        button.PreviewMouseLeftButtonDown += (_, args) =>
        {
            CancelHold();
            consumed = false;
            if (!button.IsEnabled || HistoryPage(pane) is not { } page || !page.HasHistory(back)) return;
            origin = args.GetPosition(button);
            pressedPage = page;
            hold.Start();
        };
        bool WithinPress(Point point) => new Rect(button.RenderSize).Contains(point) &&
            Math.Abs(point.X - origin.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(point.Y - origin.Y) < SystemParameters.MinimumVerticalDragDistance;
        button.PreviewMouseMove += (_, args) =>
        {
            if (pressedPage != null && !WithinPress(args.GetPosition(button))) CancelHold();
        };
        button.PreviewMouseLeftButtonUp += (_, args) =>
        {
            CancelHold();
            if (consumed) args.Handled = true;
            consumed = false;
        };
        button.MouseLeave += (_, _) => CancelHold();
        button.LostMouseCapture += (_, _) => CancelHold();
        hold.Tick += (_, _) =>
        {
            var page = pressedPage;
            CancelHold();
            if (!button.IsVisible || !button.IsEnabled || page != HistoryPage(pane) || page?.HasHistory(back) != true) return;
            consumed = true;
            if (button.IsMouseCaptured) button.ReleaseMouseCapture();
            _ = ShowTabHistory(back, pane, button, fromHold: true);
        };
        button.ContextMenuOpening += (_, args) =>
        {
            if (HistoryPage(pane)?.HasHistory(back) != true) return;
            args.Handled = true;
            _ = ShowTabHistory(back, pane, button);
        };
        button.PreviewMouseRightButtonUp += (_, args) =>
        {
            if (HistoryPage(pane)?.HasHistory(back) != true) return;
            args.Handled = true;
            _ = ShowTabHistory(back, pane, button);
        };
    }

    internal async Task<ContextMenu?> ShowTabHistory(bool back, Tab? pane = null, Button? button = null, bool fromHold = false)
    {
        if (HistoryPage(pane) is not { Core: { } core } page || !page.HasHistory(back)) return null;
        var request = ++tabHistoryRequest;
        if (tabHistoryMenu != null) tabHistoryMenu.IsOpen = false;
        var active = Active;
        var entries = await HistoryEntries(page, core, back);
        bool IsCurrent() => Active == active && HistoryPage(pane) == page && page.Core == core;
        if (request != tabHistoryRequest || !IsCurrent() || entries.Length == 0) return null;

        var source = page.IsPeek ? pane ?? browser.Space.Tabs.Find(tab => tab.Id == peekFrom) : page.Tab;
        var anchor = HistoryAnchor(pane ?? Active, back, button);
        if (anchor == null && !page.View.IsVisible) return null;
        var menu = new ContextMenu();
        foreach (var entry in entries)
        {
            var label = Design.Text(entry.Title);
            label.MaxWidth = 380;
            label.TextTrimming = TextTrimming.CharacterEllipsis;
            var icon = !page.Tab.Private && Prefs.SiteIcons && Address.IsBookmark(entry.Url.AbsoluteUri)
                ? app.TileIcons.Cached(page.Profile, entry.Url) : null;
            var item = new MenuItem
            {
                Header = label, ToolTip = entry.Url.AbsoluteUri,
                Icon = icon is null ? Symbols.Draw("globe", size: 15) : new Image { Source = icon, Width = 16, Height = 16 }
            };
            AutomationProperties.SetName(item, entry.Title);
            item.Click += async (_, _) =>
            {
                var modifiers = Keyboard.Modifiers;
                if (request != tabHistoryRequest || !IsCurrent()) return;
                // A page can replace the forward branch while the menu is open.
                var latest = await HistoryEntries(page, core, back);
                if (request != tabHistoryRequest || !IsCurrent() ||
                    !latest.Any(candidate => candidate.Id == entry.Id && candidate.SavedSteps == entry.SavedSteps && candidate.Url.AbsoluteUri == entry.Url.AbsoluteUri)) return;
                if (modifiers.HasFlag(ModifierKeys.Control) && Address.IsWebContent(entry.Url) &&
                    entry.Url.AbsoluteUri != Address.Blank && source != null && source.Private == page.Tab.Private)
                {
                    OpenPageLink(source, entry.Url, modifiers.HasFlag(ModifierKeys.Shift), controlClick: false);
                    return;
                }
                if (pane != null) FocusPane(pane);
                if (HistoryPage(pane) != page || page.Core != core) return;
                if (entry.SavedSteps > 0) await StepPage(back, page, entry.SavedSteps);
                else await TabPage.GoToHistoryEntry(core, entry.Id);
            };
            menu.Items.Add(item);
        }
        tabHistoryMenu = menu;
        menu.Closed += (_, _) => { if (tabHistoryMenu == menu) tabHistoryMenu = null; };
        if (fromHold)
        {
            // A held button already consumed mouse-down. A release over a history row picks it.
            var picking = true;
            menu.PreviewMouseLeftButtonDown += (_, _) => picking = false;
            menu.PreviewMouseLeftButtonUp += (_, args) =>
            {
                if (!picking) return;
                picking = false;
                var hit = args.OriginalSource as DependencyObject;
                var item = hit == null ? null : ItemsControl.ContainerFromElement(menu, hit) as MenuItem;
                if (item == null && menu.InputHitTest(args.GetPosition(menu)) is DependencyObject visible)
                    item = ItemsControl.ContainerFromElement(menu, visible) as MenuItem;
                if (item is not { IsEnabled: true }) return;
                args.Handled = true;
                menu.IsOpen = false;
                item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, item));
            };
        }
        if (anchor == null) menu.PlacementRectangle = new Rect(8, 8, 0, 0);
        Design.ShowMenu(anchor ?? page.View, menu, fromHold ? PlacementMode.MousePoint : PlacementMode.Bottom);
        return menu;
    }

    private Button? HistoryAnchor(Tab? tab, bool back, Button? requested)
    {
        bool OnScreen(Button? button) => button is { IsVisible: true, ActualWidth: > 0, ActualHeight: > 0 } &&
            root.IsAncestorOf(button) && new Rect(root.RenderSize).Contains(
                button.TransformToAncestor(root).TransformBounds(new Rect(button.RenderSize)));
        if (OnScreen(requested)) return requested;
        if (tab != null && paneToolbars.GetValueOrDefault(tab.Id) is { } strip)
        {
            var button = back ? strip.Back : strip.Forward;
            if (OnScreen(button)) return button;
        }
        if (tab != Active) return null;
        return historyButtons.FirstOrDefault(item => item.Back == back && OnScreen(item.Button)).Button;
    }
}
