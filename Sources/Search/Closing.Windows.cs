using CloseRules = Search.Core.Closing;

namespace Search.Windows;

internal sealed partial class App
{
    internal bool VisibleElsewhere(BrowserWindow owner, Guid id) =>
        windows.Any(window => window != owner && window.IsVisible && !window.IsClosed &&
            window.ShowingTab(id));
}

internal sealed partial class BrowserWindow
{
    internal bool ShowingTab(Guid id) => browser.Space.Panes.Contains(id);

    private IEnumerable<(BrowserWindow Window, Workspace Space, Tab Tab)> RetirementTabs(Workspace space, Tab tab)
    {
        yield return (this, space, tab);
        if (!MirrorsTabs || tab.TwinId is not Guid id) yield break;
        var key = App.TwinKey(space);
        foreach (var window in app.TwinWindows.Where(window => window != this))
            foreach (var row in window.SpaceRows.Where(row => App.TwinKey(row) == key))
                foreach (var peer in row.Tabs.Where(peer => peer.TwinId == id && SamePage(tab, peer)))
                    yield return (window, row, peer);
    }

    internal async Task CloseLeftAlone(DateTimeOffset now)
    {
        if (PrivateWindow || Transient || Prefs.CloseAfterHours <= 0) return;
        var changed = false;
        foreach (var space in browser.Session.Spaces.ToArray())
        {
            bool Available(Tab tab) => RetirementTabs(space, tab).All(CanRetire);
            bool CanRetire((BrowserWindow Window, Workspace Space, Tab Tab) member)
            {
                var (window, row, tab) = member;
                if (window == this)
                {
                    if (row == browser.Space && ShowingTab(tab.Id) || app.VisibleElsewhere(this, tab.Id)) return false;
                }
                else if (row == window.browser.Space && window.IsVisible && window.ShowingTab(tab.Id)) return false;
                return CloseRules.Due(tab, Prefs, now) && window.BusyTab(row, tab) == null;
            }

            var due = CloseRules.Candidates(space, Prefs, now, Available).ToArray();
            foreach (var together in due)
            {
                if (closed || app.IsExiting || Prefs.CloseAfterHours <= 0) break;
                // Removing a mirrored row removes its other copies too. Ask
                // their live pages and honor the most recent visit in any window.
                var participants = together.SelectMany(tab => RetirementTabs(space, tab)).ToHashSet();
                bool WholeSplits() => participants.GroupBy(member => member.Space).All(row =>
                {
                    var ids = row.Select(member => member.Tab.Id).ToHashSet();
                    return row.Key.Splits.All(split => !split.Any(ids.Contains) || split.All(ids.Contains));
                });
                if (!WholeSplits()) continue;
                var before = participants.Select(member =>
                {
                    var page = member.Window.web.GetValueOrDefault(member.Tab.Id);
                    return (Member: member, Page: page, State: page?.SleepState, member.Tab.LastLook, member.Tab.Url);
                }).ToArray();
                var allowed = true;
                foreach (var (_, page, _, _, _) in before)
                {
                    if (page == null) continue;
                    if (await page.CheckSleep() is not { Typed: false, Busy: null }) { allowed = false; break; }
                }
                // A form can be edited, a link opened or the split rearranged
                // while another frame is answering. Commit the whole unit once.
                if (!allowed || closed || app.IsExiting || !browser.Session.Spaces.Contains(space) ||
                    !CloseRules.StillTogether(space, together) ||
                    !participants.SetEquals(together.SelectMany(tab => RetirementTabs(space, tab))) ||
                    !WholeSplits() ||
                    !before.All(snapshot => snapshot.Member.Tab.LastLook == snapshot.LastLook &&
                        snapshot.Member.Tab.Url == snapshot.Url && snapshot.Page?.SleepState == snapshot.State &&
                        snapshot.Member.Window.web.GetValueOrDefault(snapshot.Member.Tab.Id) == snapshot.Page &&
                        CanRetire(snapshot.Member))) continue;
                var library = app.Library(space.Profile);
                foreach (var tab in together) library.ArchiveTab(tab, now);
                browser.Retire(space, together);
                foreach (var tab in together) ReleasePage(tab);
                changed = true;
            }
        }
        if (!changed || closed) return;
        DrawChrome();
        app.Dirty();
    }
}
