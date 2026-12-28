using System.Runtime.CompilerServices;
using System.Windows.Automation;
using System.Windows.Threading;

namespace Search.Windows;

internal sealed partial class BrowserWindow
{
    private sealed record ArchiveSurface(Library Library, Grid View, TextBox Search);
    private readonly ConditionalWeakTable<Tab, ArchiveSurface> archiveTabs = new();

    private void AddArchive(Panel panel)
    {
        if (PrivateWindow || Transient || Prefs.CloseAfterHours <= 0) return;
        var archive = Design.Button("Archived Tabs…", "Archived Tabs", ShowArchive, "Tile");
        DockPanel.SetDock(archive, Dock.Top);
        archive.Margin = new Thickness(8, 2, 8, 5);
        panel.Children.Add(archive);
    }

    internal void ShowArchive()
    {
        if (PrivateWindow || Transient) { app.RegularWindow(CurrentProfile).ShowArchive(); return; }
        if (TakeBySpacesSpread(SpreadPlace.Archive)) return;
        var tab = OpenNativeTab(Address.ArchivedTabs, Address.ArchivedTabs);
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            if (!closed && Active == tab && archiveTabs.TryGetValue(tab, out var surface))
                surface.Search.Focus();
        });
    }

    private Grid ArchiveTabView(Tab tab)
    {
        var library = Library;
        if (archiveTabs.TryGetValue(tab, out var saved))
        {
            if (saved.Library == library) return saved.View;
            archiveTabs.Remove(tab);
        }

        var panel = BuildArchiveListing(() => CloseTab(tab, single: true), () => { }, out var filter);
        var page = new Grid();
        AutomationProperties.SetName(page, "Archived Tabs page");
        Design.Use(page, Panel.BackgroundProperty, "Ground");
        page.Children.Add(panel);
        page.SizeChanged += (_, args) => panel.MaxWidth = OwnPageMetrics.listWidth(600, args.NewSize.Width);
        archiveTabs.Add(tab, new(library, page, filter));
        return page;
    }

    private DockPanel BuildArchivePanel(Action dismiss, Action beforeOpen) =>
        BuildArchiveListing(dismiss, beforeOpen, out _);

    private void WatchArchive(DockPanel body, Library library, Func<bool> isCurrent, Action refresh)
    {
        // Automatic tab closing updates the shared list in place. Check it only while this panel is visible.
        Archived[] snapshot = [];
        DateTimeOffset? expires = null;
        bool? closesTabs = null;
        WatchHistorySurface(body, () =>
        {
            if (!isCurrent()) return;
            var now = DateTimeOffset.UtcNow;
            var enabled = Prefs.CloseAfterHours > 0;
            if (closesTabs == enabled && (expires == null || now <= expires.Value) &&
                library.ArchivedTabs.SequenceEqual(snapshot)) return;

            closesTabs = enabled;
            snapshot = library.ArchivedTabs.ToArray();
            var oldest = snapshot.LastOrDefault(item => item.Closed >= now - Archive.Lifetime);
            expires = oldest?.Closed + Archive.Lifetime;
            refresh();
        });
    }
}
