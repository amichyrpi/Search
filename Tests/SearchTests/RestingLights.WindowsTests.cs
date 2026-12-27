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
            var presses = new List<CaptionAction>();
            var actions = new[] { CaptionAction.Minimize, CaptionAction.Maximize, CaptionAction.Close };
            foreach (var action in actions)
                group.Add(action, action.ToString(), () => presses.Add(action));
            var size = vertical ? new Size(23, 69) : new Size(69, 23);
            group.Measure(size);
            group.Arrange(new Rect(size));
            group.UpdateLayout();
            Check(group.RenderSize == size, "The caption buttons fit the title band in both orientations.");
            foreach (CaptionButton button in group.Children)
            {
                Check(button.RenderSize == new Size(23, 23) && button.FontSize == 10 &&
                    button.FontFamily.Source == "Segoe MDL2 Assets" &&
                    AutomationProperties.GetName(button) == button.Action.ToString() &&
                    WindowChrome.GetIsHitTestVisibleInChrome(button),
                    "The Windows caption glyph has a rectangular, accessible hit target.");
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }
            Check(presses.SequenceEqual(actions), "The buttons dispatch minimize, maximize and close in Windows order.");
        }
    }
}
