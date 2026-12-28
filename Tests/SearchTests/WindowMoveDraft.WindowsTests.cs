namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseWindowMove(App app, string origin, Func<Workspace, BrowserWindow> present,
        CancellationToken token)
    {
        var before = app.Prefs.NewTabPosition;
        app.Prefs.NewTabPosition = NewTabPlacement.BesideCurrent;
        var profile = "WindowMove-" + Guid.NewGuid().ToString("N");
        var spare = new Tab { Name = "Spare", Url = origin + "/move-unedited" };
        var clean = new Tab { Name = "Clean page", Url = origin + "/move-clean" };
        var draft = new Tab { Name = "Edited page", Url = origin + "/move-draft" };
        var hidden = new Tab { Url = origin + "/move-private", Private = true };
        var shared = new Tab { Url = origin + "/move-shared" };
        var original = new Workspace { Profile = profile, Tabs = [spare, clean, draft, hidden, shared], ActiveId = clean.Id };
        var first = new Tab { Name = "Window destination" };
        var last = new Tab { Name = "Last" };
        var separate = new Workspace { Profile = profile, SeparateSignIns = true, Name = "Other sign-ins",
            Tabs = [first, last], ActiveId = first.Id };
        var same = new Workspace { Profile = profile, Tabs = [new Tab()] };
        var source = present(original);
        var target = present(separate);
        var peer = present(same);
        try
        {
            var cleanPage = source.GetPage(clean);
            await WaitFor(cleanPage, "/move-clean", token);
            Check(!await source.MoveToExistingWindow([clean], source),
                "A move into the same window leaves its page untouched.");
            var closing = present(new Workspace { Profile = profile, SeparateSignIns = true });
            try
            {
                var pending = source.MoveToExistingWindow([clean], closing);
                closing.CloseRequested();
                Check(!await pending && original.Tabs.Contains(clean) && !cleanPage.IsDisposed,
                    "A destination closed during the page check cannot take the tab.");
            }
            finally { if (!closing.IsClosed) closing.CloseRequested(); }
            var draftPage = await Edit(draft, "/move-draft");
            var asked = 0;
            source.ConfirmMoveToSeparateSignInsForTest = () => { asked++; return false; };
            Check(!await source.MoveToExistingWindow([clean, draft], target) && asked == 1 &&
                original.Tabs.SequenceEqual([spare, clean, draft, hidden, shared]) && separate.Tabs.SequenceEqual([first, last]) &&
                !draftPage.IsDisposed && !cleanPage.IsDisposed && await HasText(draftPage),
                "Rejecting one draft warning keeps the entire selection, both controllers and the text.");
            source.ConfirmMoveToSeparateSignInsForTest = () => { asked++; return true; };
            source.ExtendDragSelection(clean);
            await Idle(source, token);
            var menu = BrowserWindow.PrepareTabMenu(source.VisibleTabButton(draft)!)!;
            var move = menu.Items.OfType<MenuItem>().Single(item => item.Header as string == "Move to Window");
            var other = move.Items.OfType<MenuItem>().Single(item => item.Header is string title &&
                title.StartsWith(first.Label, StringComparison.Ordinal));
            other.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, other));
            for (int i = 0; i < 160 && original.Tabs.Contains(draft); i++) await Task.Delay(25, token);
            Check(asked == 2 && separate.Tabs.SequenceEqual([first, clean, draft, last]) && target.Active == draft &&
                !original.Tabs.Contains(draft) && !original.Tabs.Contains(clean),
                "The tab menu moves the selection together after the destination's active page.");
            var rebuilt = target.GetPage(draft);
            await WaitFor(rebuilt, "/move-draft", token);
            Check(rebuilt != draftPage && rebuilt.Core != draftPage.Core && !await HasText(rebuilt),
                "Switching sign-in stores opens a fresh controller.");
            source.ConfirmMoveToSeparateSignInsForTest = () => { asked++; return false; };
            var privatePage = await Edit(hidden, "/move-private");
            Check(await source.MoveToExistingWindow([hidden], target) && asked == 2 && target.GetPage(hidden) == privatePage &&
                await HasText(privatePage), "Private pages keep their live controller and draft across regular sign-in stores.");
            var sharedPage = await Edit(shared, "/move-shared");
            Check(await source.MoveToExistingWindow([shared], peer) && asked == 2 && peer.GetPage(shared) == sharedPage &&
                same.Tabs.SequenceEqual([shared]) && await HasText(sharedPage),
                "A shared-store move preserves the draft and replaces a lone pristine blank.");
            source.Select(spare);
            var sparePage = source.GetPage(spare);
            await WaitFor(sparePage, "/move-unedited", token);
            await Idle(source, token);
            // The desktop suite also uses WindowFromPoint at release. The
            // previous move brought the overlapping shared-store peer forward.
            peer.Hide();
            target.Activate();
            await Idle(target, token);
            var point = target.DragStagePoint(.75, .5);
            Drag(source, spare, route => { route.Over(target, point); route.Release(); });
            for (int i = 0; i < 160 && original.Tabs.Contains(spare); i++) await Task.Delay(25, token);
            Check(asked == 2, "A clean drag to a different store does not need a warning.");
            Check(target.Active == spare && target.GetPage(spare) != sparePage,
                $"A clean drag reopens in the destination (target={target.Active?.Label}, inSource={original.Tabs.Contains(spare)}).");
            Check(source.Active?.Url == Address.Blank,
                $"A drag that emptied the source opens a new tab there (source={source.Active?.Label}, count={original.Tabs.Count}).");
        }
        finally
        {
            app.Prefs.NewTabPosition = before;
            source.ConfirmMoveToSeparateSignInsForTest = null;
            foreach (var window in new[] { source, target, peer }) if (!window.IsClosed) window.CloseRequested();
        }

        async Task<TabPage> Edit(Tab tab, string path)
        {
            source.Activate();
            source.Select(tab);
            var page = source.GetPage(tab);
            await WaitFor(page, path, token);
            await page.Execute("document.body.innerHTML='<textarea></textarea>'; document.querySelector('textarea').focus()");
            await page.Core!.CallDevToolsProtocolMethodAsync("Input.insertText", """{"text":"local draft"}""").WaitAsync(token);
            Check(await page.CheckSleep() is { Typed: true }, "The editor reports a trusted input event.");
            return page;
        }

        static async Task<bool> HasText(TabPage page) =>
            await page.Execute("document.querySelector('textarea')?.value") == "\"local draft\"";
    }
}
