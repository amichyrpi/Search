using System.Windows.Automation;
using System.Windows.Media.Imaging;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseNarrowColumn(App app, CancellationToken token)
    {
        var p = app.Prefs;
        var saved = (p.Layout, p.Sidebar, p.SidebarOnRight, p.SidebarWidth, p.Narrowed, p.NarrowsToIcons,
            p.UsesSpaces, p.SpaceButtons, p.ShowSidebarButton, p.AlwaysShowAddress, p.ArcSidebar, p.InstantMotion,
            p.HideSidebarUntilHover, p.ButtonsAtTop, p.IconCloseInMiddle, p.IconCloseOnEveryTab, p.TabPreviews);
        p.Layout = TabLayout.Sidebar;
        p.Sidebar = SidebarState.Full;
        p.SidebarOnRight = p.Narrowed = p.NarrowsToIcons = p.AlwaysShowAddress = p.ArcSidebar = false;
        p.HideSidebarUntilHover = p.ButtonsAtTop = p.IconCloseInMiddle = p.IconCloseOnEveryTab = p.TabPreviews = false;
        p.UsesSpaces = p.InstantMotion = true;
        p.SidebarWidth = Metrics.side;
        var title = new Tab { Name = "A rather long title for a row of the column", Url = "https://example.invalid/title" };
        var home = new Tab();
        var here = new Workspace { Profile = "Profile-" + Guid.NewGuid().ToString("N"), Tabs = [home, title], ActiveId = home.Id };
        var more = new[] { "Work", "Home", "Read", "Code" }.Select(name => new Workspace { Profile = here.Profile, Name = name });
        var window = app.OpenWindow(new WindowSession { SpaceId = here.Id, Spaces = [here, .. more] }, show: false);
        window.ShowActivated = window.ShowInTaskbar = false;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = window.Top = -8000;
        window.Show();
        Rect Frame(FrameworkElement element) => new(element.TranslatePoint(new Point(), window), element.RenderSize);
        try
        {
            foreach (var spaces in new[] { false, true })
            foreach (var fold in new[] { false, true })
            {
                p.SpaceButtons = spaces;
                p.ShowSidebarButton = fold;
                p.SidebarWidth = Metrics.side;
                window.RefreshPreferences();
                await Idle(window, token);
                for (var width = Metrics.side; width >= Metrics.sideMin; width -= 8)
                {
                    window.ResizeColumn(width);
                    Measure(width, false);
                }
                p.HoldSidebar(Metrics.sideMin);
                window.FinishColumnResize();
                await Idle(window, token);
                Measure(Metrics.sideMin, true);

                void Measure(double width, bool released)
                {
                    window.UpdateLayout();
                    var elements = VisualChildren(window).OfType<FrameworkElement>().Where(item => item.IsVisible).ToArray();
                    Button Find(string name) => elements.OfType<Button>().First(item => AutomationProperties.GetName(item) == name);
                    var label = $"width {width}, spaces={spaces}, fold={fold}, released={released}";
                    var row = Find(title.Label);
                    var frame = Frame(row);
                    Check(Math.Abs(frame.Left - 10) <= 1 && Math.Abs(width - frame.Right - 10) <= 1,
                        $"A long tab retains both ten-point insets at {label}. Found {frame}.");
                    var footer = elements.Single(item => AutomationProperties.GetAutomationId(item) == "SidebarFooter");
                    foreach (var door in VisualChildren(footer).OfType<Button>().Where(button => button.IsVisible))
                    {
                        var box = Frame(door);
                        Check(box.Left >= 8 && box.Right <= width - 8,
                            $"The footer stays inside both insets at {label}. Found {AutomationProperties.GetName(door)} at {box}.");
                    }
                    var tools = new List<string> { "Close", "Back (Ctrl+[)", "Forward (Ctrl+])", "Reload (Ctrl+R)" };
                    if (fold) tools.Add("Fold or show tabs (Ctrl+S)");
                    var boxes = tools.Select(name => Frame(Find(name))).ToArray();
                    for (var i = 0; i < boxes.Length; i++)
                    {
                        var box = boxes[i];
                        Check(box.Left >= 8 && box.Right <= width - 6 &&
                            boxes.Take(i).All(other => Rect.Intersect(box, other).Width <= 1 ||
                                Rect.Intersect(box, other).Height <= 1),
                            $"The navigation controls clear the Windows caption at {label}. Found {string.Join(" / ", boxes)}.");
                    }
                    if (!spaces && !fold)
                    {
                        var text = VisualChildren(row).OfType<TextBlock>().Single(item => item.Text == title.Label);
                        var trail = frame.Right - Frame(text).Left - LastTitleInk(text);
                        Check(text.TextTrimming == TextTrimming.CharacterEllipsis && trail >= 7 && trail <= 18,
                            $"The ellipsis reaches the row end within one glyph of the icon inset at {label}. Found {trail}.");
                    }
                }
            }
            await ExerciseIconColumn(window, here, title, token);
        }
        finally
        {
            window.Close();
            (p.Layout, p.Sidebar, p.SidebarOnRight, p.SidebarWidth, p.Narrowed, p.NarrowsToIcons,
                p.UsesSpaces, p.SpaceButtons, p.ShowSidebarButton, p.AlwaysShowAddress, p.ArcSidebar, p.InstantMotion,
                p.HideSidebarUntilHover, p.ButtonsAtTop, p.IconCloseInMiddle, p.IconCloseOnEveryTab, p.TabPreviews) = saved;
        }
    }

    // Measure the last painted glyph, including the ellipsis, independently of the layout slot.
    private static double LastTitleInk(TextBlock text)
    {
        var box = new Rect(new Point(), text.RenderSize);
        var drawing = new DrawingVisual();
        using (var context = drawing.RenderOpen())
            context.DrawRectangle(new VisualBrush(text) { ViewboxUnits = BrushMappingMode.Absolute, Viewbox = box }, null, box);
        var width = (int)Math.Ceiling(box.Width * 2);
        var height = (int)Math.Ceiling(box.Height * 2);
        var bitmap = new RenderTargetBitmap(width, height, 192, 192, PixelFormats.Pbgra32);
        bitmap.Render(drawing);
        var pixels = new uint[width * height];
        bitmap.CopyPixels(pixels, width * 4, 0);
        for (var x = width - 1; x >= 0; x--)
        for (var y = 0; y < height; y++)
            if ((pixels[y * width + x] >> 24) > 40) return (x + 1) / 2.0;
        throw new InvalidOperationException("The narrowed tab title has no visible text.");
    }
}
