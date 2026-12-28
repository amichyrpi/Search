using System.Windows.Automation;
using System.Windows.Media.Imaging;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseSpaceLookPreview(App app, CancellationToken token)
    {
        Check(app.IsTest, "Space previews use a disposable profile.");
        var prefs = app.Prefs;
        var saved = (prefs.Glass, prefs.UsesSpaces, prefs.Look, prefs.PageCard, prefs.Layout, prefs.Sidebar,
            prefs.HomeThemeBehindSidebar, prefs.InstantMotion);
        prefs.Glass = prefs.HomeThemeBehindSidebar = false;
        prefs.UsesSpaces = prefs.InstantMotion = true;
        prefs.Layout = TabLayout.Sidebar;
        prefs.Sidebar = SidebarState.Full;
        var space = new Workspace { Profile = "Profile-" + Guid.NewGuid().ToString("N") };
        var neighbour = new Workspace { Profile = space.Profile, Color = SpacePalette.Colour(2), Name = "Second" };
        var window = app.OpenWindow(new WindowSession { Width = 1040, Height = 750, Spaces = [space, neighbour], SpaceId = space.Id }, show: false);
        window.ShowActivated = window.ShowInTaskbar = false;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = window.Top = -30000;
        window.Show();
        try
        {
            await Idle(window, token);
            space = window.ActiveProfileSpace;
            Grid? Surface(string id) => VisualChildren(window).OfType<Grid>()
                .SingleOrDefault(item => AutomationProperties.GetAutomationId(item) == id);

            foreach (var look in new[] { Look.Dark, Look.Light })
            foreach (var card in new[] { true, false })
            {
                prefs.Look = look;
                prefs.PageCard = card;
                foreach (var strength in Enum.GetValues<SpaceStrength>())
                for (var index = 1; index < SpacePalette.Names.Length; index++)
                {
                    token.ThrowIfCancellationRequested();
                    space.Color = SpacePalette.Colour(index);
                    space.Strength = strength;
                    window.RefreshPreferences();
                    window.ColorSpace();
                    window.UpdateLayout();
                    var preview = Surface("SpaceLookPreview")!;
                    var wash = Surface("WindowSpaceWash");
                    if (SystemParameters.HighContrast)
                    {
                        Check(wash == null && !preview.Children.OfType<Grid>().Any(grid => !grid.IsHitTestVisible),
                            "High contrast suppresses both tints.");
                        continue;
                    }
                    var chrome = (Grid)VisualTreeHelper.GetParent(wash!);
                    var worn = Pixel(chrome.Background, wash!.Background);
                    // Sample the rendered preview away from the icon and the caption.
                    var shown = Pixel(new VisualBrush(preview)
                    {
                        ViewboxUnits = BrushMappingMode.Absolute, Viewbox = new Rect(30, 30, 1, 1)
                    });
                    Check(worn.A == 255 && shown.A == 255 && Math.Abs(worn.R - shown.R) <= 2 &&
                        Math.Abs(worn.G - shown.G) <= 2 && Math.Abs(worn.B - shown.B) <= 2,
                        $"Space preview {shown} should match the window {worn} for {look}, card={card}, {strength}, {SpacePalette.Names[index]}.");
                }
                await Idle(window, token);
            }
            if (!SystemParameters.HighContrast)
            {
                neighbour = window.SpaceRows.First(s => s != space);
                prefs.InstantMotion = false;
                window.RefreshPreferences();
                await Idle(window, token);
                var start = Surface("WindowSpaceWash")!.Background;
                Border? Prior() => VisualChildren(window).OfType<Border>().SingleOrDefault(item =>
                    AutomationProperties.GetAutomationId(item) == "LeavingSpaceWash");
                window.ChangeSpace(neighbour);
                window.UpdateLayout();
                var arriving = Surface("WindowSpaceWash")!.Background;
                if (SystemParameters.ClientAreaAnimation)
                {
                    Check(Prior() is { IsHitTestVisible: false } prior && prior.HasAnimatedProperties &&
                        Pixel(prior.Background) == Pixel(start) && arriving.HasAnimatedProperties,
                        "The old colour travels with the moving rows without covering controls.");
                    await Task.Delay(650, token);
                    await Idle(window, token);
                    Check(Prior() == null && Surface("WindowSpaceWash")!.Background.Opacity > 0,
                        "The incoming tint settles and releases the previous brush.");
                }
                prefs.InstantMotion = true;
                window.ChangeSpace(space);
                Check(Prior() == null && Pixel(Surface("WindowSpaceWash")!.Background) == Pixel(start),
                    "Instant space changes use the final tint immediately.");
            }
            prefs.UsesSpaces = false;
            window.RefreshPreferences();
            Check(Surface("WindowSpaceWash") == null, "Turning off Spaces removes a bold wash from the home space.");
            prefs.UsesSpaces = true;
            window.RefreshPreferences();
            window.CreateSpace(false);
            Check(Surface("WindowSpaceWash") == null, "The new-space card has no tint from the previous space.");
        }
        finally
        {
            window.CloseRequested();
            (prefs.Glass, prefs.UsesSpaces, prefs.Look, prefs.PageCard, prefs.Layout, prefs.Sidebar,
                prefs.HomeThemeBehindSidebar, prefs.InstantMotion) = saved;
            app.PreferencesChanged();
        }

        static Color Pixel(Brush ground, Brush? wash = null)
        {
            var visual = new DrawingVisual();
            var pixel = new Rect(0, 0, 1, 1);
            using (var context = visual.RenderOpen())
            {
                context.DrawRectangle(ground, null, pixel);
                if (wash != null) context.DrawRectangle(wash, null, pixel);
            }
            var image = new RenderTargetBitmap(1, 1, 96, 96, PixelFormats.Pbgra32);
            image.Render(visual);
            var bytes = new byte[4];
            image.CopyPixels(bytes, 4, 0);
            return Color.FromArgb(bytes[3], bytes[2], bytes[1], bytes[0]);
        }
    }
}
