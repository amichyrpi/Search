using System.Windows.Automation;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExercisePrivateVeil(App app, BrowserWindow window, string origin, CancellationToken token)
    {
        var host = Curtain.Host(new Uri(origin))!;
        var saved = new Veil("#saved", "Saved banner");
        var other = new Veil("#other", "Other banner");
        Check(app.Curtain.Hide(saved, host) && app.Curtain.Hide(other, host), "Seed two previously saved rules.");
        await app.Reveil(host);
        var page = window.GetPage(window.OpenTab(origin + "/hide-private", isPrivate: true));
        await WaitFor(page, "/hide-private", token);
        await WaitForDocumentCheck(page, "['saved', 'other'].every(id => document.getElementById(id).offsetWidth === 0)",
            "Private pages inherit saved hides at document start.", token);
        await page.PickElement();
        await VeilMouse(page, 60, 15);
        const string privateHidden = "document.getElementById('card').offsetWidth === 0";
        await WaitForDocumentCheck(page, privateHidden,
            "A private pick affects this document.", token);
        Check(window.RunShortcut(Key.Z, ModifierKeys.Control), "Private picker handles undo.");
        await WaitForDocumentCheck(page, "!(" + privateHidden + ")", "Undo brings back the private pick.", token);
        Check(window.RunShortcut(Key.Z, ModifierKeys.Control) && page.HiddenHere(host).SequenceEqual([saved, other]),
            "Private picker undo leaves saved rules in place.");
        await VeilMouse(page, 60, 15);
        await WaitForDocumentCheck(page, privateHidden, "Re-pick the private card.", token);

        window.ExecuteCommand("hidden");
        await Idle(window, token);
        Check(!page.Picking && !VisualChildren(window).OfType<Button>().Any(button => button.IsVisible &&
            AutomationProperties.GetName(button) == "Restore Private card"), "Review shows only saved rules.");
        await page.PreviewHidden(host, saved);
        await WaitForDocumentCheck(page, "document.getElementById('saved').offsetWidth > 0 && " + privateHidden,
            "Hovering a saved rule previews it while the private pick stays hidden.", token);
        await page.PreviewHidden(host, null);
        await WaitForDocumentCheck(page, "document.getElementById('saved').offsetWidth === 0",
            "Leaving the row reapplies the saved rule.", token);
        Invoke(window, "Restore " + saved.Label);
        await Idle(window, token);
        Check(page.HiddenHere(host).SequenceEqual([other]), "Restoring from private review removes the saved entry.");
        await WaitForDocumentCheck(page, "document.getElementById('saved').offsetWidth > 0 && " + privateHidden,
            "Restore brings back only the saved banner.", token);
        Invoke(window, "Restore all hidden elements");
        await Idle(window, token);
        Check(app.Curtain.Veils(host).Count == 0, "Restore all removes the remaining saved rule.");
        await WaitForDocumentCheck(page, "document.getElementById('other').offsetWidth > 0 && " + privateHidden,
            "Restore all leaves the private pick on this document.", token);

        page.Core!.Navigate(origin + "/hide-private?new");
        await WaitFor(page, "/hide-private?new", token);
        await WaitForDocumentCheck(page, "['saved', 'other', 'card'].every(id => document.getElementById(id).offsetWidth > 0)",
            "Private picks end at a new document and restored rules stay gone.", token);
        Check(!page.Picking && app.Curtain.Veils(host).Count == 0, "No private picks reached the store.");
        page.Core.GoBack();
        await WaitFor(page, "/hide-private", token);
        await WaitForDocumentCheck(page, "!(" + privateHidden + ")", "Back does not revive private picks.", token);
    }
}
