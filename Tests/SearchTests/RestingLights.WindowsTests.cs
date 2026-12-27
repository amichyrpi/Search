using System.Windows.Automation;
using System.Windows.Shell;
using GlyphPath = System.Windows.Shapes.Path;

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
            var size = vertical ? new Size(23, 69) : new Size(69, 23);
            group.Measure(size);
            group.Arrange(new Rect(size));
            group.UpdateLayout();
            Check(group.RenderSize == size, "The caption buttons fit the title band in both orientations.");
            foreach (CaptionButton button in group.Children)
            {
                Check(button.RenderSize == new Size(23, 23) && button.Content is GlyphPath
                    { Width: CaptionButton.GlyphSize, Height: CaptionButton.GlyphSize, StrokeThickness: 1, IsHitTestVisible: false, Stroke: SolidColorBrush } &&
                    AutomationProperties.GetName(button) == button.Action.ToString() &&
                    WindowChrome.GetIsHitTestVisibleInChrome(button),
                    "The Windows caption glyph has a rectangular, accessible hit target.");
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }
            Check(presses.SequenceEqual(actions), "The buttons dispatch minimize, maximize and close in Windows order.");
            var maximize = (GlyphPath)((CaptionButton)group.Children[1]).Content;
            var restore = (GlyphPath)new CaptionButton(CaptionAction.Restore).Content;
            Check(maximize.Data.GetFlattenedPathGeometry().Figures.Count == 1 &&
                restore.Data.GetFlattenedPathGeometry().Figures.Count == 2,
                "Maximize is a single square and Restore shows two overlapping squares.");
        }
    }
}
