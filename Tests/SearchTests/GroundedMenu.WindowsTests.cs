using System.Text.Json;
using Microsoft.Web.WebView2.Core;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseGroundedMenu(App app, string origin, BrowserWindow window, TabPage source,
        Workspace first, Workspace second, CancellationToken token)
    {
        Check(app.IsTest && new Uri(origin).IsLoopback, "Use only disposable local media fixtures.");
        const string disable = "Disable Picture in Picture on This Site";
        const string enable = "Enable Picture in Picture on This Site";
        var prefs = app.Prefs;
        var before = (prefs.FloatsOnLeave, prefs.FloatStyle, prefs.BookmarksFromMenu);
        var site = window.Library.Site(new Uri(origin));
        var tab = new Tab { Url = origin + "/ground-menu" };
        var space = new Workspace { Profile = first.Profile, Tabs = [tab], ActiveId = tab.Id };
        var peer = app.OpenWindow(new WindowSession { SpaceId = space.Id, Spaces = [space] }, show: false);
        peer.ShowActivated = peer.ShowInTaskbar = false;
        peer.WindowStartupLocation = WindowStartupLocation.Manual;
        peer.Left = peer.Top = -30000;
        peer.Show();
        try
        {
            var page = peer.GetPage(tab);
            await WaitFor(page, "/ground-menu", token);
            prefs.BookmarksFromMenu = true;
            await page.Execute(LocalMovie);
            await page.Execute("""
                testMovie.pause();
                testMovie.style.cssText = "position:fixed;left:200px;top:0;width:180px;height:120px";
                const link = document.createElement('a');
                link.href = '/link-only';
                link.textContent = 'link';
                link.style = 'position:fixed;left:60px;top:0;width:80px;height:50px';
                document.body.append(link);
                """);
            var core = page.Core!;
            var menu = await Menu(20, disable);
            Check(menu.Kind == CoreWebView2ContextMenuTargetKind.Page && menu.Reload >= 0 &&
                Array.IndexOf(menu.Labels, disable) > Array.IndexOf(menu.Labels, "Bookmark this page") &&
                Array.IndexOf(menu.Labels, "Bookmark this page") > menu.Reload,
                "The page menu offers the site command below Reload and Bookmark.");
            await Wait(() => site.NoFloat, "The native page command disables automatic floating for its host.");
            menu = await Menu(80);
            Check(menu.Link && !menu.Labels.Contains(enable), "A link's menu does not change the page's PiP preference.");
            menu = await Menu(260, enable);
            Check(menu.Kind == CoreWebView2ContextMenuTargetKind.Video && menu.Labels.LastOrDefault() == enable,
                "The video menu ends with the inverse site command. " + string.Join(", ", menu.Labels));
            await Wait(() => !site.NoFloat, "The video command turns automatic floating back on.");
            prefs.FloatsOnLeave = false;
            Check(!(await Menu(20)).Labels.Contains(disable), "A site with no automatic PiP has no command.");
            prefs.FloatsOnLeave = true;

            Check(await source.PictureInPicture().WaitAsync(token), "A video is playing in a different window.");
            await Wait(() => source.InPicture && window.FloatingVideoWindow != null, "The source video floated.");
            Choose(disable);
            Check(window.FloatingVideoWindow == null && site.NoFloat, "Another window's site command lands a playing video.");
            await Wait(() => !source.InPicture, "The source stopped reporting the returned picture.");

            foreach (var style in new[] { FloatStyle.Search, FloatStyle.System })
            {
                Choose(enable);
                prefs.FloatStyle = style;
                window.ChangeSpace(second);
                Check(window.CheckingForVideo && window.Players.Holds.Held(source.Tab.Id),
                    $"The {style} request is in flight before the renderer answers.");
                // Change the preference on the same dispatcher turn, before the document
                // can move its surface or request a native system picture.
                Choose(disable);
                Check(site.NoFloat && !window.CheckingForVideo, "Grounding immediately retires the pending request.");
                await Wait(() => !window.Players.Holds.Held(source.Tab.Id), "The cancelled request released its source.");
                Check(window.FloatingVideoWindow == null && !source.InPicture &&
                    await source.Execute("!testMovie.hasAttribute('data-office-float') && !document.pictureInPictureElement") == "true",
                    $"Grounding a pending {style} picture leaves the original video inline.");
                window.ChangeSpace(first);
                await Idle(window, token);
            }

            void Choose(string label)
            {
                var row = peer.VisibleTabButton(tab) ?? throw new InvalidOperationException("Missing fixture tab.");
                var entry = BrowserWindow.PrepareTabMenu(row)!.Items.OfType<MenuItem>().Single(item => Equals(item.Header, label));
                entry.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, entry));
            }

            async Task<(CoreWebView2ContextMenuTargetKind Kind, bool Link, int Reload, string[] Labels)> Menu(int x, string? action = null)
            {
                var shown = new TaskCompletionSource<(CoreWebView2ContextMenuTargetKind, bool, int, string[])>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                core.ContextMenuRequested += Inspect;
                try
                {
                    await Idle(peer, token);
                    await Mouse("mousePressed", 2);
                    await Mouse("mouseReleased", 0);
                    return await shown.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
                }
                finally { core.ContextMenuRequested -= Inspect; }

                Task<string> Mouse(string type, int buttons) => core.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent",
                    JsonSerializer.Serialize(new { type, button = "right", buttons, x, y = 20, clickCount = 1 })).WaitAsync(token);

                void Inspect(object? sender, CoreWebView2ContextMenuRequestedEventArgs args)
                {
                    var items = args.MenuItems.ToList();
                    if (action != null && items.FirstOrDefault(item => item.Label == action) is { } item)
                        args.SelectedCommandId = item.CommandId;
                    args.Handled = true;
                    shown.TrySetResult((args.ContextMenuTarget.Kind, args.ContextMenuTarget.HasLinkUri,
                        TabPage.PageMenuIndex(items, "reload"), items.Select(item => item.Label).ToArray()));
                }
            }
        }
        finally
        {
            peer.CloseRequested();
            (prefs.FloatsOnLeave, prefs.FloatStyle, prefs.BookmarksFromMenu) = before;
        }

        async Task Wait(Func<bool> ready, string message)
        {
            for (var n = 0; n < 200 && !ready(); n++) await Task.Delay(25, token);
            Check(ready(), message);
        }
    }
}
