namespace Search.Windows;

internal static partial class SmokeTest
{
    // Keep these changes synchronous. Both requests are for the same live
    // page, with the older response still in WebView2's queue.
    private static void ExerciseSpaceFloatRequests(Preferences prefs, BrowserWindow window, TabPage page,
        Workspace first, Workspace second)
    {
        prefs.FloatsOnLeave = false;
        window.ChangeSpace(second);
        Check(window.Capture().SpaceId == second.Id && !window.CheckingForVideo && !page.InPicture,
            "Changing spaces with automatic floating disabled leaves the playing tab alone.");
        prefs.FloatsOnLeave = true;
        window.ChangeSpace(first);
        Check(window.Active == page.Tab && !window.CheckingForVideo && !page.InPicture,
            "Leaving an empty space does not ask a parked page for a video.");

        window.ChangeSpace(second);
        Check(window.CheckingForVideo && window.Players.Holds.Held(page.Tab.Id),
            "The first request holds the source page while WebView2 answers.");
        window.ChangeSpace(second);
        Check(window.CheckingForVideo, "Selecting the current space leaves the request in flight.");
        window.ChangeSpace(first);
        Check(!window.CheckingForVideo, "Returning cancels that request.");
        window.ChangeSpace(second);
        Check(window.CheckingForVideo, "Leaving again starts a fresh request.");
    }
}
