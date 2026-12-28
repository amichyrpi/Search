using System.Windows.Automation;

namespace Search.Windows;

internal static partial class SmokeTest
{
    internal static async Task ExerciseOneWindow(App app, string origin, CancellationToken token)
    {
        Check(app.IsTest && new Uri(origin).IsLoopback &&
            Path.GetFullPath(app.Runtime.UserDataFolder).Equals(Path.Combine(app.DataPath, "WebView2"), StringComparison.OrdinalIgnoreCase),
            "One window exercises a dedicated WebView2 environment with a loopback server.");
        var prefs = app.Prefs;
        var before = (prefs.ProfilesInOneWindow, prefs.UsesSpaces, prefs.SaveHistory, prefs.KeepsSignIns, prefs.RestoreSession,
            prefs.Layout, prefs.Sidebar, prefs.HideSidebarUntilHover, prefs.WrapSpaces, prefs.ShowsPlayer, prefs.OneWindowProfileOrder);
        var canCloseLast = app.NextRegularWindow() == null;
        prefs.ProfilesInOneWindow = false;
        prefs.UsesSpaces = prefs.SaveHistory = prefs.KeepsSignIns = prefs.RestoreSession = true;
        prefs.Layout = TabLayout.Sidebar;
        prefs.Sidebar = SidebarState.Full;
        prefs.ShowsPlayer = true;
        prefs.HideSidebarUntilHover = prefs.WrapSpaces = false;
        var personal = ProfileSpace("Personal", "/one-window-personal");
        var work = ProfileSpace("Work", "/one-window-work");
        var otherWork = new Workspace { Name = "Projects", Profile = work.Profile };
        var left = Open([personal]);
        var right = Open([work, otherWork]);
        var opened = new List<BrowserWindow> { left, right };
        try
        {
            Check(left.IsVisible && right.IsVisible && !app.TryJoinProfile(left, work.Profile),
                "With the preference off, the two profiles have independent windows.");
            await ExerciseProfileFrame(Open([new Workspace()]), token);
            var first = left.GetPage(left.Active!);
            var second = right.GetPage(right.Active!);
            await WaitFor(first, "/one-window-personal", token);
            await WaitFor(second, "/one-window-work", token);
            var firstController = first.Core!;
            var secondController = second.Core!;
            Check(firstController.Profile.ProfileName == personal.Profile && secondController.Profile.ProfileName == work.Profile,
                "Each page is attached to its own WebView2 profile.");
            await first.Execute("document.cookie='owner=Personal; Path=/'; localStorage.owner='Personal'; window.oneWindowMarker=17;");
            await second.Execute("document.cookie='owner=Work; Path=/'; localStorage.owner='Work'; window.oneWindowMarker=29;");
            await first.Execute("""
                const canvas = document.createElement('canvas');
                const video = document.createElement('video');
                document.body.append(canvas, video);
                video.muted = true;
                video.srcObject = canvas.captureStream(10);
                video.play();
                canvas.getContext('2d').fillRect(0, 0, 10, 10);
                """);
            Check(await first.Execute("document.querySelector('video').paused") == "false",
                "The silent loopback media is playing before the profile switch.");
            first.Tab.PlayingAudio = true; // Supply notification for a silent fixture.

            prefs.ProfilesInOneWindow = true;
            var spaces = app.OneWindowSpaces(left).ToList();
            var workIndex = spaces.IndexOf(work);
            Check(workIndex > spaces.IndexOf(personal) && spaces[workIndex + 1] == otherWork,
                "Cross-profile shortcuts enumerate spaces in profile order.");
            if (workIndex < 9)
                Check(left.RunShortcut((Key)((int)Key.D1 + workIndex),
                    prefs.SpacesOnControl ? ModifierKeys.Control : ModifierKeys.Control | ModifierKeys.Alt),
                    "The numbered space shortcut selects a space in another profile.");
            else
                left.ExecuteCommand("spaces." + (workIndex + 1));
            await Idle(right, token);
            Check(left.IsTucked && !left.IsVisible && !left.ShowInTaskbar && right.IsVisible && right.ShowInTaskbar &&
                right.ActiveProfileSpace == work && left.ProfileMergeId == right.ProfileMergeId &&
                Math.Abs(right.Left - left.Left) < 1 && Math.Abs(right.Top - left.Top) < 1 &&
                right.Width == left.Width && right.Height == left.Height,
                "A cross-profile space shortcut swaps the visible window at the same bounds and tucks its predecessor.");
            Check(await second.Execute("document.cookie === 'owner=Work' && localStorage.owner === 'Work' && window.oneWindowMarker === 29") == "true",
                "The incoming controller keeps its isolated cookie, storage and live document.");
            Invoke(right, "Pause " + first.Tab.Label);
            for (var attempt = 0; attempt < 30 && await first.Execute("document.querySelector('video').paused") != "true"; attempt++)
                await Task.Delay(30, token);
            Check(await first.Execute("document.querySelector('video').paused") == "true",
                "The visible profile can pause media in the tucked profile's existing document.");
            await Idle(right, token);
            Invoke(right, "Go to playing tab " + first.Tab.Label);
            await Idle(left, token);
            Check(left.IsVisible && right.IsTucked && left.Active == first.Tab,
                "Selecting a tucked player row returns to its owning profile and tab.");
            first.Tab.PlayingAudio = false;
            Check(app.TryJoinProfile(left, work.Profile), "The profile command returns to Work.");
            await Idle(right, token);

            var tabList = VisualChildren(right).OfType<ScrollViewer>()
                .Single(item => AutomationProperties.GetName(item) == "Tab list");
            var step = new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.XButton1)
                { RoutedEvent = Mouse.PreviewMouseDownEvent };
            tabList.RaiseEvent(step);
            await Idle(left, token);
            Check(step.Handled && left.IsVisible && right.IsTucked,
                "A space step past the first space of a profile returns to the preceding profile.");
            Check(app.OpenChosenLink(new Uri(origin + "/one-window-routed"), otherWork.Id, little: false) &&
                right.IsVisible && left.IsTucked && right.ActiveProfileSpace == otherWork &&
                right.Active?.Url == origin + "/one-window-routed",
                "A chosen external link opens under the correct profile and space in the merged window.");
            await WaitFor(right.GetPage(right.Active!), "/one-window-routed", token);
            right.ChangeSpace(work);
            Check(!right.CarryColumn(personal, -1, false, true), "A windowed profile leaves its rows in place.");
            await ExerciseProfileGlide(right, left, prefs, token);
            right.ExecuteCommand("fullscreen");
            Check(right.WindowFillsScreen, "The active profile enters browser full screen.");
            await ExerciseColumnCarry(right, left, work, personal, otherWork, prefs, token);
            Check(app.TryJoinProfile(right, personal.Profile), "The profile command returns to the first profile in full screen.");
            await Idle(left, token);
            Check(left.WindowFillsScreen && !right.WindowFillsScreen && left.IsVisible && !right.IsVisible &&
                first.Core == firstController && second.Core == secondController &&
                await first.Execute("document.cookie === 'owner=Personal' && localStorage.owner === 'Personal' && window.oneWindowMarker === 17") == "true",
                "Full-screen switching retains both controllers and the original document.");
            left.ExecuteCommand("fullscreen");

            var group = app.SavedWindows().Where(window => window.MergeId == left.ProfileMergeId).ToArray();
            Check(group.Length == 2 && group.Count(window => !window.Tucked) == 1 &&
                group.Single(window => !window.Tucked).SpaceId == personal.Id,
                "Session capture keeps both records and remembers the front profile.");

            var separate = Open([new Workspace { Profile = "Profile-" + Guid.NewGuid().ToString("N") }]);
            opened.Add(separate);
            left.CloseRequested();
            Check(left.IsClosed && right.IsClosed && !separate.IsClosed, "Closing a group closes only its profile windows.");
            separate.ExecuteCommand("reopen");
            var reopened = app.NextRegularWindow(personal.Profile) ??
                throw new InvalidOperationException("Reopen from another profile did not restore the merged window.");
            opened.Add(reopened);
            Check(reopened.IsVisible && reopened.CurrentProfile == personal.Profile &&
                app.SavedWindows().Count(window => window.MergeId == reopened.ProfileMergeId && window.Tucked) == 1 &&
                app.OneWindowSpaces(reopened).Where(space => space.Profile == personal.Profile || space.Profile == work.Profile)
                    .Select(space => space.Id).SequenceEqual(new[] { personal.Id, work.Id, otherWork.Id }),
                "Reopening a closed group restores its active profile and tucked sibling.");

            prefs.ProfilesInOneWindow = false;
            app.UnmergeProfileWindows();
            var standalone = app.NextRegularWindow(work.Profile)!;
            opened.Add(standalone);
            Check(reopened.IsVisible && standalone.IsVisible && reopened.ProfileMergeId == null && standalone.ProfileMergeId == null &&
                !app.TryJoinProfile(reopened, work.Profile), "Turning off the option reveals the tucked window on its own.");

            if (canCloseLast)
            {
                separate.CloseRequested();
                prefs.ProfilesInOneWindow = true;
                Check(app.TryJoinProfile(reopened, work.Profile), "Separate profile windows can join again.");
                standalone.CloseRequested();
                Check(app.NextRegularWindow() == null && app.SavedWindows().Count == 2,
                    "The last merged window is kept with both profile records when closed.");
                var last = app.OpenWindow(show: false);
                opened.Add(last);
                var tucked = app.NextRegularWindow(personal.Profile)!;
                opened.Add(tucked);
                Check(last.CurrentProfile == work.Profile && !last.IsTucked && tucked.IsTucked &&
                    last.ProfileMergeId == tucked.ProfileMergeId, "New Window restores the last whole group and its front profile.");
                app.CloseProfileWindows(new ProfileRemoval(last.CurrentProfile, "Work", []));
                Check(last.IsClosed && tucked.IsVisible && tucked.ProfileMergeId == null,
                    "Removing the visible profile promotes the remaining member.");
            }
        }
        finally
        {
            foreach (var window in opened.Where(window => !window.IsClosed).ToArray())
                if (!window.IsClosed) window.CloseRequested();
            (prefs.ProfilesInOneWindow, prefs.UsesSpaces, prefs.SaveHistory, prefs.KeepsSignIns, prefs.RestoreSession,
                prefs.Layout, prefs.Sidebar, prefs.HideSidebarUntilHover, prefs.WrapSpaces, prefs.ShowsPlayer,
                prefs.OneWindowProfileOrder) = before;
        }

        BrowserWindow Open(List<Workspace> spaces)
        {
            var window = app.OpenWindow(new WindowSession { Spaces = spaces, Left = -30000, Top = -30000 }, show: false);
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            window.Left = window.Top = -30000;
            window.ShowActivated = false;
            window.Show();
            return window;
        }

        Workspace ProfileSpace(string name, string path)
        {
            var tab = new Tab { Url = origin + path };
            return new Workspace
            {
                Name = name, Profile = "Profile-" + Guid.NewGuid().ToString("N"),
                ActiveId = tab.Id, Tabs = [tab]
            };
        }
    }

    private static async Task ExerciseProfileFrame(BrowserWindow window, CancellationToken token)
    {
        try
        {
            await Idle(window, token);
            var before = new Rect(window.Left, window.Top, window.Width, window.Height);
            window.HoldProfileFrame(50);
            window.HoldProfileFrame(3000);
            window.Left += 60;
            window.Top += 40;
            window.Width -= 80;
            window.Height -= 60;
            await Task.Delay(150, token);
            await Idle(window, token);
            Check(window.ProfileFrameHeld && new Rect(window.Left, window.Top, window.Width, window.Height) == before,
                "A renewed profile frame rejects a stale resize and survives the earlier deadline.");
            window.HoldProfileFrame(80);
            await Poll(() => window.ProfileFrameHeld ? null : window, token, "A profile frame should expire.");
            window.Width -= 80;
            await Idle(window, token);
            Check(window.Width == before.Width - 80, "Resizing after the profile reveal is unrestricted.");
            window.HoldProfileFrame();
            var handle = new System.Windows.Interop.WindowInteropHelper(window).Handle;
            SendMessage(handle, 0x0231, 0, 0);
            window.Height -= 40;
            SendMessage(handle, 0x0232, 0, 0);
            Check(!window.ProfileFrameHeld && window.Height == before.Height - 40,
                "Entering a native size/move loop always hands the window back to the user.");
            window.HoldProfileFrame();
        }
        finally { window.CloseRequested(); }
        Check(!window.ProfileFrameHeld, "Closing a profile removes the pending frame observer.");
    }

    private static async Task ExerciseProfileGlide(BrowserWindow work, BrowserWindow personal,
        Preferences prefs, CancellationToken token)
    {
        var saved = prefs.InstantMotion;
        try
        {
            foreach (var reduced in new[] { false, true })
            {
                prefs.InstantMotion = reduced;
                await Step(work, personal, -1);
                await Step(personal, work, 1);
            }
        }
        finally { prefs.InstantMotion = saved; }

        async Task Step(BrowserWindow from, BrowserWindow to, int step)
        {
            ScrollViewer List(BrowserWindow window) => VisualChildren(window).OfType<ScrollViewer>()
                .Single(item => AutomationProperties.GetName(item) == "Tab list");
            var old = List(from);
            from.ExecuteCommand(step < 0 ? "spaces.previous" : "spaces.next");
            Check(from.IsTucked && to.IsVisible && !to.IsTucked && !from.ScrollTabs(old, 120, 0, false),
                "Only the visible profile can take the next space gesture.");
            var rows = (FrameworkElement)List(to).Content;
            if (prefs.InstantMotion || !SystemParameters.ClientAreaAnimation)
                Check(rows.RenderTransform.Value.OffsetX == 0, "Reduced motion leaves arriving profile rows at rest.");
            else
            {
                var start = rows.RenderTransform.Value.OffsetX;
                Check(step * start > 0 && step * start <= prefs.SidebarWidth * .4 + 1,
                    $"The next profile enters from its side, up to 40% of the column away. Offset {start}, step {step}.");
                await Poll(() => Math.Abs(rows.RenderTransform.Value.OffsetX) < .1 ? rows : null, token,
                    "The moving profile rows should settle.");
            }
            await Idle(to, token);
        }
    }

    private static async Task ExerciseColumnCarry(BrowserWindow from, BrowserWindow to, Workspace work,
        Workspace personal, Workspace other, Preferences prefs, CancellationToken token)
    {
        var saved = (prefs.InstantMotion, prefs.SidebarOnRight);
        try
        {
            prefs.InstantMotion = true;
            Check(!from.CarryColumn(personal, -1, false, true), "Instant motion skips the outgoing picture.");
            prefs.InstantMotion = false;
            Check(!from.CarryColumn(personal, -1, false, false), "Reduced system motion skips the outgoing picture.");
            foreach (var right in new[] { false, true })
            {
                prefs.SidebarOnRight = right;
                from.RefreshPreferences();
                await Idle(from, token);
                var list = VisualChildren(from).OfType<ScrollViewer>()
                    .Single(item => AutomationProperties.GetName(item) == "Tab list");
                var root = (Panel)from.Content;
                var origin = list.TranslatePoint(new Point(), root);
                Check(from.CarryColumn(personal, -1, false, true), "A full-screen profile carries its sidebar rows.");
                var clip = from.CarriedColumn ?? throw new InvalidOperationException("The column picture is missing.");
                Check(clip.ClipToBounds && !clip.IsHitTestVisible && clip.Child is Image
                    { Source: System.Windows.Media.Imaging.BitmapSource, RenderTransform: TranslateTransform { HasAnimatedProperties: true } }
                    && list.Opacity == 0 && Math.Abs(clip.Height - list.ActualHeight) <= 1 &&
                    Math.Abs(clip.Margin.Top - origin.Y) <= 1 && clip.Width > list.ActualWidth &&
                    Math.Abs(right ? root.ActualWidth - clip.Width - clip.Margin.Left : clip.Margin.Left) <= 1,
                    "The outgoing rows are clipped to their side between the toolbar and footer.");
                Check(from.CarryColumn(personal, -1, false, true) && from.CarriedColumn == clip && !from.IsTucked,
                    "Another switch while the rows are parked leaves the first picture alone.");
                from.ChangeSpace(other);
                await Idle(from, token);
                Check(from.CarriedColumn == null && list.Opacity == 1 && !from.IsTucked && from.ActiveProfileSpace == other,
                    "A different selection cancels the queued switch and restores the parked rows.");
                from.ChangeSpace(work);
            }
            await Idle(from, token);
            Check(from.CarryColumn(personal, -1, true, true) && !from.IsTucked, "The profile switch waits one turn.");
            await Idle(to, token);
            Check(from.IsTucked && !to.IsTucked && to.WindowFillsScreen && to.ActiveProfileSpace == personal,
                "The next turn switches to the requested full-screen profile.");
            await Poll(() => to.CarriedColumn == null ? to : null, token, "The outgoing column picture should retire.");
            Check(to.CarryColumn(work, 1, false, true), "The forward switch carries the other column.");
            await Idle(from, token);
            Check(!from.IsTucked && from.WindowFillsScreen && from.ActiveProfileSpace == work,
                "Reversing the step restores the original profile.");
        }
        finally
        {
            (prefs.InstantMotion, prefs.SidebarOnRight) = saved;
        }
    }
}
