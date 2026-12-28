using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Automation;
using System.Windows.Interop;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private sealed class TransitionCloseObserver
    {
        internal int Calls;
        internal bool Veto = true;
        internal void Closing(object? sender, CancelEventArgs args)
        {
            Calls++;
            args.Cancel = Veto;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference<TransitionCloseObserver> ObserveTransitionClose(BrowserWindow window)
    {
        var observer = new TransitionCloseObserver();
        window.Closing += observer.Closing;
        return new(observer);
    }

    private static async Task ExerciseFullScreenTransition(App app, string origin, CancellationToken token)
    {
        Check(app.IsTest, "Full-screen transitions require a disposable profile.");
        var prefs = app.Prefs;
        var before = (prefs.PreviewMarkdown, prefs.ProfilesInOneWindow, prefs.CloseButton,
            prefs.MenuBarOverPage, prefs.LightsInFullScreen);
        prefs.MenuBarOverPage = prefs.LightsInFullScreen = false;
        prefs.PreviewMarkdown = prefs.ProfilesInOneWindow = true;
        prefs.CloseButton = WindowAction.MinimizeToTray;
        var merge = Guid.NewGuid();
        var window = Create();
        var sibling = Create();
        var drafts = new List<LocalMarkdownView>();
        WeakReference<TransitionCloseObserver>? weak = null;
        try
        {
            var tab = window.OpenTab(origin + "/fullscreen-transition");
            var page = window.GetPage(tab);
            await WaitFor(page, "/fullscreen-transition", token);
            await Idle(window, token);
            var controller = page.Core;
            var handle = new WindowInteropHelper(window).Handle;
            var bounds = window.RestoreBounds;
            await page.Execute("window.transitionDraft = 'still here'");
            weak = ObserveTransitionClose(window);
            var changes = new List<Size>();
            var animated = false;
            void ObserveFrame()
            {
                foreach (var property in new[] { Window.LeftProperty, Window.TopProperty, Window.WidthProperty, Window.HeightProperty })
                    animated |= DependencyPropertyHelper.GetValueSource(window, property).IsAnimated;
            }
            window.SizeChanged += (_, args) =>
            {
                changes.Add(args.NewSize);
                ObserveFrame();
            };
            for (var turn = 0; turn < 2; turn++)
            {
                var old = window.RenderSize;
                changes.Clear();
                window.ExecuteCommand("fullscreen");
                ObserveFrame();
                await Idle(window, token);
                var full = window.RenderSize;
                Check(window.WindowFillsScreen && full != old && new WindowInteropHelper(window).Handle == handle &&
                    window.FullScreenVideo == null, "F11 uses the same browser HWND, without a separate animation window.");
                CheckFrames(old, full);
                changes.Clear();
                window.ExecuteCommand("fullscreen");
                ObserveFrame();
                await Idle(window, token);
                CheckFrames(full, old);
                Check(!window.WindowFillsScreen && window.RestoreBounds == bounds && window.RenderSize == old &&
                    new WindowInteropHelper(window).Handle == handle && !animated && page.Core == controller &&
                    await page.Execute("window.transitionDraft") == "\"still here\"",
                    "Entry and exit leave the native frame, WebView and document intact without a WPF frame animation.");
            }

            var frontDraft = await Draft(window, "front");
            var tuckedDraft = await Draft(sibling, "tucked");
            sibling.Hide();
            sibling.SetProfileMerge(merge, tucked: true);
            window.ExecuteCommand("fullscreen");
            await Idle(window, token);
            // Windows hands full screen to the other profile's existing HWND.
            // Each HWND owns one reveal, and only its own root can be inset.
            static double Inset(BrowserWindow host) => ((FrameworkElement)host.Content).Margin.Top;
            var hiddenWhileFull = false;
            window.IsVisibleChanged += (_, _) => hiddenWhileFull |= !window.IsVisible && window.WindowFillsScreen;
            sibling.IsVisibleChanged += (_, _) => hiddenWhileFull |= !sibling.IsVisible && sibling.WindowFillsScreen;
            var oldBar = window.MenuBarPointerForSmoke(0);
            Check(oldBar != null && window.MenuBarPointerForSmoke(0) == oldBar && Inset(window) > 0,
                "Repeated reveals use one surface and one inset.");
            Check(app.TryJoinProfile(window, sibling.CurrentProfile), "The other profile accepts the full-screen window.");
            await Idle(sibling, token);
            Check(sibling.WindowFillsScreen && !window.IsVisible && Inset(window) == 0 &&
                PresentationSource.FromVisual(oldBar!) == null, "Tucking the old profile removes its surface and inset.");
            var otherBar = sibling.MenuBarPointerForSmoke(0);
            var otherInset = Inset(sibling);
            window.RefreshPreferences();
            Check(otherInset > 0 && otherBar != null && sibling.MenuBarPointerForSmoke(0) == otherBar &&
                Inset(sibling) == otherInset && Inset(window) == 0,
                "Refreshing the previous profile cannot zero the new profile's inset.");
            Check(app.TryJoinProfile(sibling, window.CurrentProfile), "The first profile takes full screen back.");
            await Idle(window, token);
            Check(window.WindowFillsScreen && !sibling.IsVisible && Inset(window) == 0 && Inset(sibling) == 0 &&
                PresentationSource.FromVisual(otherBar!) == null, "Returning full screen leaves no duplicate reveal.");

            Check(!hiddenWhileFull, "Each outgoing profile releases full screen before its HWND is hidden.");
            var prompts = new List<string>();
            frontDraft.ShowFileMessage = (_, _, _) => { prompts.Add("front"); return MessageBoxResult.No; };
            tuckedDraft.ShowFileMessage = (_, _, _) => { prompts.Add("tucked"); return MessageBoxResult.Cancel; };

            GC.Collect(0);
            if (!weak.TryGetTarget(out var observer)) throw new InvalidOperationException("The window lost its Closing subscriber.");
            for (var attempt = 1; attempt <= 2; attempt++)
            {
                window.CloseRequested();
                Check(observer.Calls == attempt && prompts.Count == 0 && !window.AllowExit && window.WindowFillsScreen &&
                    window.IsVisible && !window.IsClosed && !sibling.IsClosed, "A single Closing veto precedes every draft review.");
            }
            observer.Veto = false;
            window.CloseRequested();
            Check(observer.Calls == 3 && prompts.SequenceEqual(["front", "tucked"]) &&
                !window.IsClosed && !sibling.IsClosed && window.WindowFillsScreen && !window.AllowExit &&
                frontDraft.HasChanges && tuckedDraft.HasChanges,
                "A tucked profile's Cancel preserves both unsaved documents and the full-screen owner.");
            prompts.Clear();
            tuckedDraft.ShowFileMessage = (_, _, _) => { prompts.Add("tucked"); return MessageBoxResult.No; };
            window.CloseRequested();
            while (!window.IsClosed || !sibling.IsClosed) await Task.Delay(20, token);
            Check(prompts.SequenceEqual(["front", "tucked"]), "Closing a group reviews each draft exactly once.");

            void CheckFrames(Size start, Size end)
            {
                // A width-only step followed by a height-only step forces two
                // incompatible page layouts, even without an animation clock.
                Check(changes.Count > 0 && changes.All(size => size == start || size == end),
                    $"Full-screen sizing went from {start} to {end} through {string.Join(", ", changes)}.");
            }
        }
        finally
        {
            if (weak != null && weak.TryGetTarget(out var observer)) observer.Veto = false;
            foreach (var draft in drafts) draft.ShowFileMessage = (_, _, _) => MessageBoxResult.No;
            if (!window.IsClosed) window.CloseRequested();
            if (!sibling.IsClosed) sibling.CloseRequested();
            (prefs.PreviewMarkdown, prefs.ProfilesInOneWindow, prefs.CloseButton,
                prefs.MenuBarOverPage, prefs.LightsInFullScreen) = before;
        }

        BrowserWindow Create()
        {
            var space = new Workspace { Profile = "Profile-" + Guid.NewGuid().ToString("N") };
            var target = app.OpenWindow(new WindowSession { Width = 917, Height = 623, SpaceId = space.Id,
                Spaces = [space], MergeId = merge }, show: false);
            target.ShowActivated = target.ShowInTaskbar = false;
            target.WindowStartupLocation = WindowStartupLocation.Manual;
            target.Left = target.Top = -29000;
            target.Show();
            return target;
        }

        async Task<LocalMarkdownView> Draft(BrowserWindow target, string name)
        {
            var path = Path.Combine(app.DataPath, "fullscreen-" + name + ".md");
            await File.WriteAllTextAsync(path, "# Saved", token);
            target.OpenTab(new Uri(path).AbsoluteUri);
            var view = await Poll(() => target.CurrentMarkdown, token, "The Markdown draft did not open.");
            drafts.Add(view);
            await Idle(target, token);
            VisualChildren(view).OfType<TextBox>().Single(box =>
                AutomationProperties.GetName(box) == "Markdown source").Text = "# Changed";
            Check(view.HasChanges, "The transition test holds a live, unsaved document.");
            return view;
        }
    }
}
