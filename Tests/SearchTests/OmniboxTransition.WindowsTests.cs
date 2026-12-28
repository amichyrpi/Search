namespace Search.Windows;

internal sealed partial class BrowserWindow
{
    internal (Point Center, Point Pane, Point Window) AddressGeometry()
    {
        var field = addressSurface!;
        var pane = paneBorders.Single(item => Equals(item.Tag, Active!.Id));
        Point Middle(FrameworkElement element) =>
            element.TranslatePoint(new Point(element.ActualWidth / 2, element.ActualHeight / 2), root);
        return (Middle(field), Middle(pane), Middle(root));
    }
}

internal static partial class SmokeTest
{
    private static async Task ExerciseOmniboxTransitions(string origin, CancellationToken token,
        Func<WindowSession, BrowserWindow> launch, Preferences prefs)
    {
        var saved = (prefs.FloatingNewTab, prefs.SplitsOnDrop, prefs.SplitsSideBySide, prefs.FieldOnWindow,
            prefs.SidebarOnRight, prefs.SidebarWidth, prefs.InstantMotion);
        var page = new Tab { Url = origin + "/omnibox-page" };
        var blank = new Tab();
        var space = new Workspace { Tabs = [page, blank], ActiveId = page.Id, Profile = "Profile-" + Guid.NewGuid().ToString("N") };
        prefs.SidebarWidth = 180;
        prefs.FloatingNewTab = prefs.SplitsSideBySide = prefs.InstantMotion = true;
        var window = launch(new WindowSession { Width = 1200, Height = 680, SpaceId = space.Id, Spaces = [space] });
        try
        {
            await WaitFor(window.GetPage(page), "/omnibox-page", token);
            foreach (var split in new[] { false, true })
            {
                prefs.SplitsOnDrop = split;
                window.RefreshPreferences();
                await Idle(window, token);
                for (int attempt = 0; attempt < 2; attempt++)
                {
                    window.LaunchNewTab();
                    await Idle(window, token);
                    Check(window.Launching && window.Active == page && space.Tabs.Count == 2 &&
                        AddressEditor(window).IsKeyboardFocused, "Reopening the floating field keeps the original tab.");
                    Check(window.RunShortcut(Key.Escape, ModifierKeys.None), "Escape handles a floating launch.");
                    await Idle(window, token);
                    Check(!window.AddressEditorOpen && window.Active == page && space.Tabs.Count == 2,
                        "Dismissing the launch neither opens nor selects another tab.");
                }
            }

            foreach (var right in new[] { false, true })
            {
                prefs.SidebarOnRight = right;
                double? firstY = null;
                foreach (var centered in new[] { false, true })
                {
                    window.Select(page);
                    prefs.FieldOnWindow = centered;
                    window.RefreshPreferences();
                    window.Select(blank);
                    await Idle(window, token);
                    var (field, pane, frame) = window.AddressGeometry();
                    firstY ??= field.Y;
                    Check(Math.Abs(field.X - (centered ? frame.X : pane.X)) <= 2 &&
                        (pane.X - frame.X) * (right ? -1 : 1) > 60 && Math.Abs(field.Y - firstY.Value) <= 2,
                        $"Field position for right={right} centered={centered}: field {field}, pane {pane}, frame {frame}.");
                }
            }

            var editor = AddressEditor(window);
            Check(editor.IsKeyboardFocused, "Home is ready to type.");
            TextCompositionManager.StartComposition(new TextComposition(InputManager.Current, editor, "q"));
            Check(blank.Draft == "q", "Home accepts the first character.");
            window.Select(page);
            space.Splits = [[page.Id, blank.Id]];
            window.Select(blank);
            await Idle(window, token);
            var (position, half, center) = window.AddressGeometry();
            Check(Math.Abs(position.X - half.X) <= 2 && position.X > center.X + 30,
                $"Window centering yields to the active split: field {position}, pane {half}, frame {center}.");
        }
        finally
        {
            window.CloseRequested();
            (prefs.FloatingNewTab, prefs.SplitsOnDrop, prefs.SplitsSideBySide, prefs.FieldOnWindow,
                prefs.SidebarOnRight, prefs.SidebarWidth, prefs.InstantMotion) = saved;
        }
    }
}
