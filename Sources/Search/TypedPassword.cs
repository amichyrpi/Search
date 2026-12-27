using System.Windows.Automation;

namespace Search.Windows;

// Only newly typed values belong here. Revealing an existing login goes
// through the separate proof-gated read in SavedPasswordsView.
internal sealed class TypedPassword : UserControl
{
    private readonly PasswordBox hidden = new()
    {
        MaxLength = 4096, MinHeight = 28, Padding = new Thickness(7, 4, 7, 4),
        VerticalContentAlignment = VerticalAlignment.Center
    };
    private readonly TextBox plain = Design.Entry("Password");
    private readonly DockPanel row = new();
    private readonly Button eye;
    private bool shown;

    internal TypedPassword()
    {
        Focusable = false;
        IsTabStop = false;
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        AutomationProperties.SetName(hidden, "Password");
        Design.Use(hidden, ForegroundProperty, "Ink");
        Design.Use(hidden, BackgroundProperty, "Ground");
        Design.Use(hidden, BorderBrushProperty, "Hairline");
        Design.Use(hidden, PasswordBox.CaretBrushProperty, "Ink");
        hidden.FontFamily = plain.FontFamily = new FontFamily("Consolas");
        hidden.FontSize = plain.FontSize = 12.5;
        plain.MaxLength = hidden.MaxLength;
        plain.IsUndoEnabled = false;
        plain.SpellCheck.IsEnabled = false;
        plain.InputScope = new InputScope { Names = { new InputScopeName(InputScopeNameValue.Password) } };
        eye = Design.Button(Symbols.Draw("eye", "Muted", 12), "Show typed password", Toggle);
        eye.Margin = new Thickness(4, 0, 0, 0);
        DockPanel.SetDock(eye, Dock.Right);
        row.Children.Add(eye);
        row.Children.Add(hidden);
        Content = row;
    }

    internal string Password => shown ? plain.Text : hidden.Password;

    internal void FocusInput()
    {
        ApplyTemplate();
        (shown ? (Control)plain : hidden).Focus();
    }

    protected override void OnAccessKey(AccessKeyEventArgs e) => FocusInput();

    private void Toggle()
    {
        if (shown) Mask();
        else
        {
            plain.Text = hidden.Password;
            hidden.Clear();
            Replace(hidden, plain, true);
            plain.CaretIndex = plain.Text.Length;
        }
        FocusInput();
    }

    internal void Mask()
    {
        if (!shown) return;
        hidden.Password = plain.Text;
        plain.Clear();
        Replace(plain, hidden, false);
    }

    internal void Clear()
    {
        plain.Clear();
        Mask();
        hidden.Clear();
    }

    private void Replace(Control current, Control next, bool reveal)
    {
        shown = reveal;
        row.Children.Remove(current);
        row.Children.Add(next);
        var label = reveal ? "Hide typed password" : "Show typed password";
        eye.Content = Symbols.Draw(reveal ? "eye.slash" : "eye", "Muted", 12);
        eye.ToolTip = label;
        AutomationProperties.SetName(eye, label);
    }
}
