using System.Windows.Automation;
using System.Windows.Shell;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static void ExerciseCaptionButtons()
    {
        foreach (var vertical in new[] { false, true })
        {
            var group = new CaptionButtons(vertical);
            Design.Apply(group, Look.Dark);
            var presses = new List<CaptionAction>();
            var actions = new[] { CaptionAction.Minimize, CaptionAction.Maximize, CaptionAction.Close };
            foreach (var action in actions)
                group.Add(action, action.ToString(), () => presses.Add(action));
            group.SetActive(true);
            var size = vertical ? new Size(32, 96) : new Size(138, 32);
            group.Measure(size);
            group.Arrange(new Rect(size));
            group.UpdateLayout();
            Check(group.RenderSize == size, "The caption buttons fit the title band in both orientations.");
            foreach (CaptionButton button in group.Children)
            {
                Check(button.RenderSize == new Size(vertical ? 32 : 46, 32) && button.Content is TextBlock
                    { FontSize: 10, IsHitTestVisible: false, Foreground: SolidColorBrush } glyph &&
                    glyph.FontFamily.Source == "Segoe Fluent Icons, Segoe MDL2 Assets" &&
                    AutomationProperties.GetName(button) == button.Action.ToString() &&
                    WindowChrome.GetIsHitTestVisibleInChrome(button),
                    "The Windows caption glyph has a rectangular, accessible hit target.");
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }
            Check(presses.SequenceEqual(actions), "The buttons dispatch minimize, maximize and close in Windows order.");
            var buttons = group.Children.Cast<CaptionButton>().Append(new CaptionButton(CaptionAction.Restore)).ToList();
            var codes = buttons.Select(button => ((TextBlock)button.Content).Text[0]).ToArray();
            Check(codes.SequenceEqual(new[] { '\uE921', '\uE922', '\uE8BB', '\uE923' }) &&
                buttons.Select(button => button.NativeHit).SequenceEqual([8, 9, 20, 9]),
                "Windows caption characters and non-client roles include distinct maximize and restore glyphs.");
            var family = OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000) ? "Segoe Fluent Icons" : "Segoe MDL2 Assets";
            Check(new Typeface(family).TryGetGlyphTypeface(out var face) &&
                codes.All(code => face.CharacterToGlyphMap.TryGetValue(code, out var glyph) && glyph != 0),
                "The installed Windows symbol font covers every caption action.");
        }
    }
}
