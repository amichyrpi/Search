namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseNoisyRehome(string origin, Func<Workspace, BrowserWindow> present, CancellationToken token)
    {
        var profile = "Profile-" + Guid.NewGuid().ToString("N");
        var pin = new Tab { Name = "Sound pin", Url = origin + "/noisy-pin" };
        pin.SetPin(true);
        var tab = new Tab { Name = "Sound page", Url = origin + "/noisy-move" };
        var space = new Workspace { Profile = profile, Tabs = [pin, tab], ActiveId = pin.Id };
        var source = present(space);
        var same = present(new Workspace { Profile = profile });
        var other = present(new Workspace { Profile = profile, SeparateSignIns = true });
        try
        {
            // The local documents are silent. Supply WebView2's audio
            // notification while retaining its actual controller lifecycle.
            var oldPin = source.GetPage(pin);
            await WaitFor(oldPin, "/noisy-pin", token);
            pin.PlayingAudio = true;
            source.PutSoundPinDown(pin);
            Check(pin.PutDown && space.Tabs.Contains(pin) && !pin.PlayingAudio && oldPin.IsDisposed && !source.HasLivePage(pin),
                "Resting a pin leaves its row and releases both the page and the speaker.");

            var page = source.GetPage(tab);
            await WaitFor(page, "/noisy-move", token);
            var controller = page.Core!;
            tab.PlayingAudio = true;
            Check(await source.MoveToExistingWindow([tab], same) && same.GetPage(tab) == page &&
                page.Core == controller && !page.IsDisposed && tab.PlayingAudio,
                "Moving the live page within one sign-in store keeps its speaker.");
            Check(await same.MoveToExistingWindow([tab], other) && page.IsDisposed && !same.HasLivePage(tab) &&
                !tab.PlayingAudio, "Replacing a controller for separate sign-ins clears the old speaker.");
            var replacement = other.GetPage(tab);
            await WaitFor(replacement, "/noisy-move", token);
            Check(replacement.Core != controller && page.RuntimeProfile == profile &&
                replacement.RuntimeProfile != profile && !tab.PlayingAudio,
                "The replacement controller starts quiet under its own sign-ins.");
        }
        finally
        {
            foreach (var host in new[] { source, same, other })
                if (!host.IsClosed) host.CloseRequested();
        }
    }
}

internal sealed partial class BrowserWindow
{
    internal void PutSoundPinDown(Tab tab) => CloseTab(tab, single: true);
}
