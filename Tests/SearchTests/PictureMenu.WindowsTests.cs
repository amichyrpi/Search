using Microsoft.Web.WebView2.Core;
using System.Text.Json;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExercisePictureMenu(App app, string origin, CancellationToken token)
    {
        Check(app.IsTest && new Uri(origin).IsLoopback, "Use a local menu fixture.");
        var window = app.OpenWindow();
        var separate = app.Prefs.PrivateTabsInSeparateWindow;
        app.Prefs.PrivateTabsInSeparateWindow = false;
        try
        {
            var page = window.GetPage(window.OpenTab(origin + "/picture-page"));
            await WaitFor(page, "/picture-page", token);
            var space = window.SpaceRows.Single(row => row.Tabs.Contains(page.Tab));
            var core = page.Core!;
            await page.Execute("""
                document.body.style.margin = '0';
                document.body.innerHTML = '<img src="/menu-picture.svg"><a href="/private-link" ' +
                    'style="position:absolute;left:100px;top:0;width:80px;height:80px">Link</a>';
                """);
            await WaitForDocumentCheck(page, "document.images[0]?.naturalWidth === 80", "Image loaded.", token);
            async Task<string[]> Menu(int x, string? select = null)
            {
                var ready = new TaskCompletionSource<string[]>(TaskCreationOptions.RunContinuationsAsynchronously);
                void OnMenu(object? sender, CoreWebView2ContextMenuRequestedEventArgs args)
                {
                    args.Handled = true;
                    if (select != null && args.MenuItems.FirstOrDefault(item => item.Label == select) is { } item)
                        args.SelectedCommandId = item.CommandId;
                    ready.TrySetResult(args.MenuItems.Select(item => item.Label).ToArray());
                }
                page.FocusPage();
                await Idle(window, token);
                core.ContextMenuRequested += OnMenu;
                try
                {
                    foreach (var type in new[] { "mousePressed", "mouseReleased" })
                        await core.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent", JsonSerializer.Serialize(new
                            { type, x, y = 30, button = "right", buttons = type == "mousePressed" ? 2 : 0, clickCount = 1 })).WaitAsync(token);
                    return await ready.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
                }
                finally { core.ContextMenuRequested -= OnMenu; }
            }
            var empty = await Menu(260);
            Check(!empty.Contains("Open Image in Split View") && !empty.Contains("Open Link in Private Tab"),
                "Blank page menu stays free of picture and link commands.");
            var link = await Menu(140, "Open Link in Private Tab");
            Check(link.Contains("Open Link in Private Tab") && link.Contains("Open Link in Split View") &&
                !link.Contains("Open Image in Split View"), "A link offers private browsing and split view.");
            var opened = await Poll(() => space.Tabs.Find(tab => tab.Url == origin + "/private-link"), token, "Private tab missing.");
            Check(opened.Private, "A right-click private link gets a private tab.");
            window.Select(page.Tab);
            await Idle(window, token);
            await page.Execute("""
                const linked = document.createElement('a');
                linked.href = '/picture-link';
                document.images[0].replaceWith(linked);
                linked.innerHTML = '<img src="/menu-picture.svg">';
                """);
            await WaitForDocumentCheck(page, "document.images[0]?.naturalWidth === 80", "Linked picture loaded.", token);
            var linkedMenu = await Menu(40);
            Check(linkedMenu.Contains("Open Link in Private Tab") && linkedMenu.Contains("Open Link in Split View"),
                "A linked picture retains link actions.");
            await page.Execute("document.images[0].parentNode.replaceWith(document.images[0])");
            var image = await Menu(40, "Open Image in Split View");
            Check(image.Count(label => label == "Open Image in Split View") == 1 && !image.Contains("Open Link in Private Tab"),
                "The picture has one split command.");
            var other = await Poll(() => space.Tabs.Find(tab => tab.Url == origin + "/menu-picture.svg"), token, "Missing picture pane.");
            Check(!other.Private && space.Panes.Contains(other.Id) && space.Panes.Contains(page.Tab.Id),
                "The image opens beside the original page in the same profile.");
        }
        finally
        {
            app.Prefs.PrivateTabsInSeparateWindow = separate;
            window.CloseRequested();
        }
    }
}
