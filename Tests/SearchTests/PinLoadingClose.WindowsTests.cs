using System.Net;
using System.Net.Sockets;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseLoadingPinClose(App app, string origin, CancellationToken token)
    {
        using var silent = new TcpListener(IPAddress.Loopback, 0);
        silent.Start();
        var target = new Uri($"http://127.0.0.1:{((IPEndPoint)silent.LocalEndpoint).Port}/waiting");
        var before = new Tab { Url = origin + "/pin-before" };
        var pin = new Tab { Url = origin + "/pin-loading" };
        var displaced = new Tab { Url = origin + "/pin-displaced" };
        pin.SetPin(true, row: true);
        displaced.SetPin(true);
        var space = new Workspace { Profile = "Profile-" + Guid.NewGuid().ToString("N"),
            Tabs = [pin, displaced, before], ActiveId = before.Id };
        var window = app.OpenWindow(new WindowSession { Spaces = [space], SpaceId = space.Id }, show: false);
        try
        {
            PresentTwinWindow(window);
            await WaitFor(window.GetPage(before), "/pin-before", token);
            window.Select(pin, focus: false);
            var closing = window.GetPage(pin);
            await WaitFor(closing, "/pin-loading", token);
            closing.Navigate(target);
            using var outstanding = await silent.AcceptTcpClientAsync(token);
            await Poll(() => closing.Loading && closing.DocumentLoad != null ? closing : null, token,
                "The silent server should leave the pinned row loading.");
            window.ExecuteCommand("closeTab");
            Check(pin.IsPin && pin.PutDown && space.Tabs.Contains(pin) && !window.HasLivePage(pin) &&
                closing.IsDisposed && !closing.Loading && closing.DocumentLoad == null,
                "Closing a loading pin keeps its row and immediately removes both loading indicators.");
            outstanding.Close();
            await Task.Delay(300, token);
            Check(!closing.Loading && closing.DocumentLoad == null && !window.HasLivePage(pin),
                "A late connection failure cannot restart the closed pin's spinner.");

            window.Select(displaced, focus: false);
            var parking = window.GetPage(displaced);
            await WaitFor(parking, "/pin-displaced", token);
            parking.Navigate(target);
            await Poll(() => parking.Loading && parking.DocumentLoad != null ? parking : null, token,
                "The second pin should have a pending navigation before it is displaced.");
            window.Select(before, focus: false);
            Check(await window.PutToSleep(displaced, manual: true) == "still loading",
                "Ordinary sleep leaves an unfinished navigation alone.");
            displaced.Waiting = true;
            await parking.SleepDisplacedPin().WaitAsync(token);
            Check(parking.Core!.IsSuspended && !parking.Loading && parking.DocumentLoad == null,
                "Parking a displaced pin mid-load stops the spinner while preserving its renderer.");
        }
        finally { window.CloseRequested(); }
    }
}
