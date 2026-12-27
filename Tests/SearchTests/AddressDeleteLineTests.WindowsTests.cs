using System.Windows.Documents;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static void ExerciseAddressDeleteLine(BrowserWindow window, TextBox field)
    {
        const ModifierKeys line = ModifierKeys.Control | ModifierKeys.Shift;
        Check(window.AddressKey(Key.Back, line) && field.Text == "" && field.SelectionLength == 0,
            "Deleting the line takes the typed text and the suggested suffix together.");
        field.Text = "hello world";
        field.CaretIndex = field.Text.Length;
        Check(window.AddressKey(Key.Back, line) && field.Text == "",
            "Deleting the line also works without a completion.");
        field.Text = "left right";
        field.CaretIndex = 5;
        Check(window.AddressKey(Key.Back, line) && field.Text == "right" && field.CaretIndex == 0,
            "Text after the insertion point survives.");
        field.Text = "open app";
        field.CaretIndex = field.Text.Length;
        Check(!window.AddressKey(Key.Back, ModifierKeys.Control), "Word deletion stays with the Windows editor.");
        EditingCommands.DeletePreviousWord.Execute(null, field);
        Check(field.Text == "open ", "Ctrl+Backspace only deletes the last word.");
    }
}
