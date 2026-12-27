using System.Windows.Automation;
using System.Windows.Controls.Primitives;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static void ExerciseTypedPassword(SavedPasswordsView view)
    {
        view.UpdateLayout();
        var input = VisualChildren(view).OfType<TypedPassword>().Single();
        void Press(string label)
        {
            VisualChildren(input).OfType<Button>().Single(button => AutomationProperties.GetName(button) == label)
                .RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            input.UpdateLayout();
        }

        var hidden = VisualChildren(input).OfType<PasswordBox>().Single();
        Check(input.Password.Length == 0 && !VisualChildren(input).OfType<TextBox>().Any(),
            "An Add form opens with only an empty masked field.");
        const string typed = "M\u00fcller-e\u0308\u00ef\u00e9";
        hidden.Password = typed;
        Press("Show typed password");
        var clear = VisualChildren(input).OfType<TextBox>().Single();
        Check(clear.Text == typed && clear.CaretIndex == typed.Length && !clear.SpellCheck.IsEnabled &&
            !clear.IsUndoEnabled && hidden.Password.Length == 0 && !VisualChildren(input).OfType<PasswordBox>().Any(),
            "Showing a draft preserves each accent, clears the previous field and disables correction and undo history.");
        clear.SelectedText = "!--🔑";
        Press("Hide typed password");
        Check(hidden.Password == typed + "!--🔑" && clear.Text.Length == 0 && !clear.CanUndo,
            "Hiding a draft keeps the typed suffix and leaves no undoable clear text.");
        Press("Show typed password");
        Check(input.Password == typed + "!--🔑", "Showing the draft again preserves the original Unicode spelling.");
        input.Clear();
        Check(input.Password.Length == 0 && clear.Text.Length == 0 && !VisualChildren(input).OfType<TextBox>().Any(),
            "Resetting the editor returns to an empty secure field.");
    }
}
