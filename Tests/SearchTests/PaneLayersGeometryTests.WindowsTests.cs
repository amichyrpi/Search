namespace Search.Windows;

internal sealed partial class BrowserWindow
{
    internal Grid GeometryStage => stage;
    internal Grid GeometrySurface => stageSurface;
    internal void CloseGeometryPage(Tab tab) => CloseTab(tab, single: true);
}

internal static partial class SmokeTest
{
    private static async Task ExercisePaneLayersGeometry(App app, string origin, CancellationToken token)
    {
        var prefs = app.Prefs;
        var saved = (prefs.FloatingNewTab, prefs.NewTabsPrivate, prefs.InstantMotion);
        prefs.FloatingNewTab = true;
        prefs.NewTabsPrivate = prefs.InstantMotion = false;
        var home = new Tab();
        var space = new Workspace { Profile = "Profile-" + Guid.NewGuid().ToString("N"), Tabs = [home], ActiveId = home.Id };
        var window = app.OpenWindow(new WindowSession { SpaceId = space.Id, Spaces = [space] }, show: false);
        window.ShowActivated = window.ShowInTaskbar = false;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = window.Top = -8000;
        window.Width = 1420;
        window.Height = 800;
        var stage = window.GeometryStage;
        var surface = window.GeometrySurface;
        var layouts = 0;
        var frames = 0;
        string? failure = null;
        var phase = "opening Home";
        void Sample()
        {
            if (failure != null || !surface.IsLoaded) return;
            foreach (var visual in VisualChildren(surface).OfType<UIElement>().Prepend(surface))
            {
                var size = visual.RenderSize;
                if (double.IsFinite(size.Width) && size.Width >= 0 && double.IsFinite(size.Height) && size.Height >= 0)
                    continue;
                failure = $"{visual.GetType().Name} was sized {size} while {phase}.";
                return;
            }
        }
        void Arranged(object? sender, EventArgs args) { layouts++; Sample(); }
        void Rendering(object? sender, EventArgs args) { frames++; Sample(); }
        async Task Settled(Tab tab)
        {
            await Idle(window, token);
            window.UpdateLayout();
            Check(failure == null, failure ?? "");
            var host = stage.Children.OfType<Border>().Single();
            Check(window.Active == tab && Equals(host.Tag, tab.Id) && host.RenderSize == stage.RenderSize &&
                stage.ActualWidth > 0 && stage.ActualHeight > 0 && host.Child?.RenderSize == stage.RenderSize,
                $"After {phase} the current page fills its stage. Found {host.RenderSize}, content {host.Child?.RenderSize}, stage {stage.RenderSize}.");
        }
        try
        {
            surface.LayoutUpdated += Arranged;
            CompositionTarget.Rendering += Rendering;
            window.Show();
            await Settled(home);
            phase = "opening the editable page";
            var first = window.OpenTab(origin + "/layer-edit");
            var editor = window.GetPage(first);
            await WaitFor(editor, "/layer-edit", token);
            await editor.Execute("document.body.innerHTML='<input autofocus>'; document.querySelector('input').focus()");
            await Settled(first);
            phase = "opening a second page";
            var second = window.OpenTab(origin + "/layer-second");
            await WaitFor(window.GetPage(second), "/layer-second", token);
            await Settled(second);
            phase = "returning to the editable page";
            window.Select(first);
            await Settled(first);
            phase = "showing the floating address field";
            window.LaunchNewTab();
            await Settled(first);
            Check(window.Launching && window.AddressEditorOpen && space.Tabs.Count == 3,
                "The floating field opens over the page without replacing it.");
            phase = "dismissing the floating address field";
            window.RunShortcut(Key.Escape, ModifierKeys.None);
            await Settled(first);
            Check(!window.AddressEditorOpen && !window.Launching, "Escape dismisses the floating field.");
            phase = "closing the background page";
            window.CloseGeometryPage(second);
            await Settled(first);
            phase = "closing the front page";
            window.CloseGeometryPage(first);
            await Settled(home);
            Check(layouts >= 6 && frames > 0 && !window.HasLivePage(first) && !window.HasLivePage(second),
                $"The layout and render observers follow all transitions and both controllers detach. Layouts {layouts}, frames {frames}.");
        }
        finally
        {
            CompositionTarget.Rendering -= Rendering;
            surface.LayoutUpdated -= Arranged;
            window.CloseRequested();
            (prefs.FloatingNewTab, prefs.NewTabsPrivate, prefs.InstantMotion) = saved;
        }
    }
}
