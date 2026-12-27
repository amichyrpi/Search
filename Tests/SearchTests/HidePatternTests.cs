using System.Text.Json;
using System.Windows.Automation;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static string HidePolicyFixture(string path)
    {
        var inline = path == "/hide-policy/inline" ? " style='display:block!important'" : "";
        return "<!doctype html><style>body{--fixture-inline:1}</style>" +
            "<style nonce='fixture'>p{color:#333}</style>" +
            (path == "/hide-policy/strong" ? "<style>#page #wrap div#policy-banner.banner{display:block!important}</style>" : "") +
            $"<main id=page><section id=wrap><div id=policy-banner class=banner{inline}>Policy banner</div></section></main><p>Text</p>";
    }

    private static async Task ExerciseHideElements(App app, string origin, CancellationToken token)
    {
        if (!app.IsTest || !new Uri(origin).IsLoopback) throw new InvalidOperationException("Hide Elements tests require local pages.");
        var prefs = app.Prefs;
        var saved = (prefs.HidingShapes, prefs.PrivateTabsInSeparateWindow);
        prefs.PrivateTabsInSeparateWindow = false;
        prefs.HidingShapes = false;
        var window = app.OpenWindow(new WindowSession { Width = 1040, Height = 730 });
        var host = Curtain.Host(new Uri(origin))!;
        try
        {
            var tab = window.OpenTab(origin + "/hide-pattern");
            var page = window.GetPage(tab);
            await WaitFor(page, "/hide-pattern", token);
            foreach (var (tag, classes, expected) in new[]
            {
                ("DIV", "card tile sponsored", "div.card.tile.sponsored"),
                ("LI", "  product   product--promo  ", "li.product.product--promo"),
                ("DIV", "card css-1x2y3z sc-abc item123456 promo", "div.card.promo"),
                ("DIV", "css-abc", ""),
                ("A", "one two three four five six seven", "a.one.two.three.four.five.six")
            })
            {
                var element = JsonSerializer.Serialize(new { tagName = tag, className = classes });
                Check(await page.Execute("(()=>{\n" + Veiling.Pattern + "\nreturn pattern(" + element + ");})()")
                    == JsonSerializer.Serialize(expected), "Stable classes in " + classes);
            }
            await ExerciseVeilingTabSwitch(window, page, origin, token);
            await ExerciseShaping(app, window, page, host, token);
            await ExerciseDynamicHiding(app, window, page, host, token);
            await ExerciseHidePolicy(app, window, page, origin, host, token);
            await ExercisePrivateVeil(app, window, origin, token);
            await ExerciseHideAcrossWindows(app, window, page, origin, token);
        }
        finally
        {
            if (!window.IsClosed) window.CloseRequested();
            app.Curtain.Restore(host);
            await app.Reveil(host);
            (prefs.HidingShapes, prefs.PrivateTabsInSeparateWindow) = saved;
        }
    }

    private static async Task ExerciseHideAcrossWindows(App app, BrowserWindow window, TabPage page, string origin,
        CancellationToken token)
    {
        const string shown = "document.getElementById('policy-banner').offsetWidth > 0";
        const string hidden = "!(" + shown + ")";
        const string path = "/hide-policy/self";
        var oldPopupWindows = app.Prefs.PopupWindows;
        BrowserWindow? popup = null, little = null;
        try
        {
            app.Prefs.PopupWindows = true;
            var peer = window.GetPage(window.OpenTab(origin + path + "?peer"));
            await WaitFor(peer, path + "?peer", token);
            window.Select(page.Tab);
            page.Core!.Navigate(origin + path);
            await WaitFor(page, path, token);
            var expression = "void window.open('" + path + "?popup', '_blank', 'width=400,height=500')";
            await page.Core.CallDevToolsProtocolMethodAsync("Runtime.evaluate", JsonSerializer.Serialize(new
            {
                expression, userGesture = true
            })).WaitAsync(token);
            for (var attempt = 0; attempt < 160 && popup == null; attempt++)
            {
                popup = app.Windows.OfType<BrowserWindow>().SingleOrDefault(w => w.WebsitePopup && !w.IsClosed);
                if (popup == null) await Task.Delay(35, token);
            }
            if (popup?.Active is not { } popupTab) throw new InvalidOperationException("The sized local fixture popup did not open.");
            var openPopup = popup;
            var child = openPopup.GetPage(popupTab);
            await WaitFor(child, path + "?popup", token);
            Check(await child.Execute(shown) == "true", "The popup initially renders the banner.");
            openPopup.ExecuteCommand("hidden");
            await Idle(openPopup, token);
            await page.PickElement();
            await VeilMouse(page, 40, 15);
            await WaitForDocumentCheck(child, hidden, "The open popup receives the saved hide live.", token);
            await WaitForDocumentCheck(peer, hidden, "Another open tab receives the saved hide live.", token);
            Check(HasReviewRow(), "The open review panel gains the saved row.");

            little = app.OpenLittle(origin + path + "?little", window.CurrentProfile);
            var newcomer = little.GetPage(little.Active!);
            await WaitFor(newcomer, path + "?little", token);
            await WaitForDocumentCheck(newcomer, hidden, "A newly opened small window starts with the saved hide.", token);
            Check(window.RunShortcut(Key.Z, ModifierKeys.Control), "Picker undo is handled by the opener.");
            await WaitForDocumentCheck(child, shown, "Undo restores the banner in the popup.", token);
            await WaitForDocumentCheck(peer, shown, "Undo restores the banner in the background tab.", token);
            await WaitForDocumentCheck(newcomer, shown, "Undo restores the banner in the small window.", token);
            Check(!HasReviewRow(), "The open review panel loses the restored row.");

            bool HasReviewRow() => VisualChildren(openPopup).OfType<Button>().Any(button => button.IsVisible &&
                AutomationProperties.GetName(button) == "Restore Policy banner");
        }
        finally
        {
            popup?.CloseRequested();
            little?.CloseRequested();
            app.Prefs.PopupWindows = oldPopupWindows;
        }
    }

    private static async Task ExerciseShaping(App app, BrowserWindow window, TabPage page, string host, CancellationToken token)
    {
        const string fixture = """
            document.body.innerHTML='<style>#box{position:fixed;left:40px;top:40px;width:160px;height:80px}</style><div id=box>Box</div>'
            """;
        const string changed = """
            (() => {
              const el = document.getElementById('box'), r = el.getBoundingClientRect();
              return !el.style.translate && !el.style.width && r.x === 100 && r.y === 70 && r.width === 200 && r.height === 100;
            })()
            """;
        await page.Execute(fixture);
        Check(window.RunShortcut(Key.H, ModifierKeys.Control | ModifierKeys.Shift), "Ctrl+Shift+H starts the picker.");
        await WaitForDocumentCheck(page, "document.documentElement.style.cursor === 'crosshair'", "The picker is ready.", token);
        await VeilMouse(page, 80, 60, 110, 75);
        await VeilMouse(page, 110, 75, 140, 90);
        await WaitForDocumentCheck(page, """
            (() => {
              const el = document.getElementById('box'), r = el.getBoundingClientRect();
              return !el.style.translate && r.x === 100 && r.y === 70 && r.width === 160;
            })()
            """, "Two quick drags pick up from the last position and keep the result in the site sheet.", token);
        Check(app.Curtain.Veils(host).Single().Shape == new VeilShape(Dx: 60, Dy: 30),
            "Moving with the shortcut requires no preference and saves the displacement.");
        Check(window.RunShortcut(Key.Z, ModifierKeys.Control), "Ctrl+Z is handled by the picker.");
        await WaitForDocumentCheck(page, "document.getElementById('box').getBoundingClientRect().x === 40",
            "Ctrl+Z restores the original position.", token);
        await VeilMouse(page, 80, 60, 82, 61);
        await WaitForDocumentCheck(page, "document.getElementById('box').offsetWidth === 0",
            "A click with slight pointer movement still hides.", token);
        Check(window.RunShortcut(Key.Z, ModifierKeys.Control), "The picker can undo a hide.");
        await WaitForDocumentCheck(page, "document.getElementById('box').offsetWidth === 160",
            "Undo brings a hidden item back.", token);
        page.CancelPicker();
        app.Prefs.HidingShapes = true;
        await page.PickElement();
        await VeilMouse(page, 80, 60, 140, 90);
        await WaitForDocumentCheck(page, """
            (()=>{const el=document.getElementById('box'), r=el.getBoundingClientRect();
            return !el.style.translate && r.left === 100 && r.top === 70 && r.width === 160;})()
            """, "A drag moves the item, leaving its layout width unchanged.", token);
        await VeilMouse(page, 258, 148, 298, 168);
        await WaitForDocumentCheck(page, changed, "Dragging the bottom-right corner resizes the moved item.", token);
        var saved = app.Curtain.Veils(host).Single();
        Check(saved.Shape == new VeilShape(200, 100, 60, 30) && saved.Label.StartsWith("Moved and resized"),
            "Both changes are kept together.");
        await page.Execute("location.href='/hide-resized'");
        await WaitFor(page, "/hide-resized", token);
        await page.Execute(fixture);
        await WaitForDocumentCheck(page, changed, "Both changes survive a new document.", token);
        await page.PickElement();
        Check(window.RunShortcut(Key.Z, ModifierKeys.Control), "Ctrl+Z restores the last reshaped element.");
        await WaitForDocumentCheck(page, """
            (()=>{const r=document.getElementById('box').getBoundingClientRect();
            return r.x === 40 && r.y === 40 && r.width === 160 && r.height === 80;})()
            """, "The stylesheet installed at document start responds to undo.", token);
        await VeilMouse(page, 100, 90);
        await WaitForDocumentCheck(page, "document.getElementById('box').offsetWidth === 0",
            "With shaping enabled a click still hides.", token);
        page.UndoPicking();
        page.CancelPicker();
        app.Prefs.HidingShapes = false;
    }

    private static async Task ExerciseDynamicHiding(App app, BrowserWindow window, TabPage page, string host, CancellationToken token)
    {
        await page.Execute("""
            document.body.innerHTML = '<style>body{margin:0}.card{width:160px;height:55px}</style>' +
              '<div class="card tile sponsored">Offers</div><div class="card tile sponsored">Ads</div>' +
              '<div class="card tile">Books for sale</div><div class="card tile">Shopping cart</div>';
            """);
        await page.PickElement();
        await VeilMouse(page, 50, 25, alt: true);
        await WaitForDocumentCheck(page, """
            [...document.querySelectorAll('.card')].map(e=>e.offsetWidth).join(',') === '0,0,160,160'
            """, "Alt-click hides only all like the sponsored card.", token);
        await VeilMouse(page, 60, 25);
        await WaitForDocumentCheck(page, "document.querySelectorAll('.card')[2].offsetWidth === 0",
            "The guarded product card is hidden.", token);
        await page.Execute("document.body.appendChild(document.querySelectorAll('.card')[2])");
        await WaitForDocumentCheck(page, """
            [...document.querySelectorAll('.card')].map(e=>e.offsetWidth).join(',') === '0,0,160,0'
            """, "A guarded rule follows the exact product, leaving the cart visible.", token);
        Check(app.Curtain.Veils(host).Count == 2, "Two different picks were kept.");
        window.ExecuteCommand("hidden");
        await Idle(window, token);
        Check(!page.Picking, "The review panel closes the picker.");
        var product = app.Curtain.Veils(host)[1];
        await page.PreviewHidden(host, product);
        await WaitForDocumentCheck(page, """
            (() => { const el = document.querySelectorAll('.card')[3];
            return el.offsetWidth === 160 && getComputedStyle(el).outlineWidth === '2px'; })()
            """, "Preview outlines the product after it moves from its original position.", token);
        await page.PreviewHidden(host, null);
        await WaitForDocumentCheck(page, "document.querySelectorAll('.card')[3].offsetWidth === 0",
            "Leaving preview hides the product again.", token);
        Invoke(window, "Restore " + app.Curtain.Veils(host)[1].Label);
        await Idle(window, token);
        await WaitForDocumentCheck(page, """
            (() => { const el = document.querySelectorAll('.card')[3];
            return el.offsetWidth === 160 && !el.hasAttribute('data-office-veiled'); })()
            """,
            "Restoring from the panel brings the product back.", token);
        Check(app.Curtain.Veils(host).Count == 1, "The restored row leaves the list at once.");
        Invoke(window, "Restore all hidden elements");
        await Idle(window, token);
        await WaitForDocumentCheck(page, "[...document.querySelectorAll('.card')].every(e=>e.offsetWidth===160)",
            "Restore all clears the remaining pattern.", token);
        Check(app.Curtain.Veils(host).Count == 0, "The empty site has no more records.");
    }

    private static async Task ExerciseHidePolicy(App app, BrowserWindow window, TabPage page, string origin, string host,
        CancellationToken token)
    {
        string? lastMessage = null;
        window.StatusAnnounced += message => lastMessage = message;
        const string hidden = "getComputedStyle(document.getElementById('policy-banner')).display === 'none'";
        const string shown = "!(" + hidden + ")";
        foreach (var policy in new[] { "plain", "self", "nonce", "strong", "inline" })
        {
            var path = "/hide-policy/" + policy;
            page.Core!.Navigate(origin + path);
            await WaitFor(page, path, token);
            Check(await page.Execute("getComputedStyle(document.body).getPropertyValue('--fixture-inline').trim() !== ''") ==
                (policy is "self" or "nonce" ? "false" : "true"), "The fixture enforces its response policy.");
            await page.PickElement();
            await VeilMouse(page, 40, 15);
            if (policy == "inline")
            {
                for (var attempt = 0; attempt < 80 && !Rejected(); attempt++)
                    await Task.Delay(35, token);
                Check(Rejected() && await page.Execute(shown) == "true" && app.Curtain.Veils(host).Count == 0,
                    "An inline important rule wins and the failed hide is removed from the saved list.");
                page.CancelPicker();
                continue;
            }
            await WaitForDocumentCheck(page, hidden, policy + ": a picked banner disappears live.", token);
            Check(window.Announcement == null && !VisualChildren(window).OfType<TextBlock>().Any(item =>
                item.IsVisible && item.Text.Contains("Ctrl+Z puts it back")), "A successful hide leaves the page free of action banners.");
            page.Core.Navigate(origin + path + "?again");
            await WaitFor(page, path + "?again", token);
            await WaitForDocumentCheck(page, hidden, policy + ": a fresh document starts with the banner hidden.", token);
            Check(!page.Picking && app.Curtain.Veils(host).Single().Selector == "#policy-banner",
                "A successful hide is kept and navigation ends picking.");
            window.ExecuteCommand("hidden");
            await Idle(window, token);
            Invoke(window, "Restore Policy banner");
            await Idle(window, token);
            await WaitForDocumentCheck(page, shown, policy + ": review restores the banner without a reload.", token);
            page.Core.Navigate(origin + path);
            await WaitFor(page, path, token);
            Check(await page.Execute(shown) == "true", policy + ": restoration survives another load.");
        }

        bool Rejected() => lastMessage?.StartsWith("The page keeps that on screen", StringComparison.Ordinal) == true;
    }

    private static async Task VeilMouse(TabPage page, int x, int y, int? toX = null, int? toY = null, bool alt = false)
    {
        async Task Mouse(string type, int px, int py, int buttons)
        {
            var options = JsonSerializer.Serialize(new { type, x = px, y = py, button = "left", buttons,
                clickCount = type == "mouseMoved" ? 0 : 1, modifiers = alt ? 1 : 0 });
            await page.Core!.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent", options);
        }
        await Mouse("mouseMoved", x, y, 0);
        await Mouse("mousePressed", x, y, 1);
        // Stop the intermediate move halfway. WebView2 may deliver the final
        // position only on release, especially when another window has focus.
        if (toX != null || toY != null) await Mouse("mouseMoved", (x + (toX ?? x)) / 2, (y + (toY ?? y)) / 2, 1);
        await Mouse("mouseReleased", toX ?? x, toY ?? y, 0);
    }
}
