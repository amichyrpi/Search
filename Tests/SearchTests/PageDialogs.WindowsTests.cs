using System.Windows.Automation;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExercisePageDialogs(App app, string origin, CancellationToken token)
    {
        var window = app.OpenWindow(new WindowSession { Width = 900, Height = 650 }, show: false);
        window.ShowInTaskbar = window.ShowActivated = false;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = window.Top = -30000;
        window.Show();
        try
        {
            var owner = window.OpenTab(origin + "/dialog-owner");
            var page = window.GetPage(owner);
            await WaitFor(page, "/dialog-owner", token);
            Border? Card()
            {
                // ScriptDialogOpening can run between dispatcher layout passes.
                // Materialize the ScrollViewer content before testing its buttons.
                page.View.UpdateLayout();
                return VisualChildren(page.View).OfType<Border>().SingleOrDefault(item =>
                    AutomationProperties.GetAutomationId(item) == "PageDialog");
            }
            static Button Action(Border card, string name) => VisualChildren(card).OfType<Button>().Single(item =>
                AutomationProperties.GetName(item) == name);
            async Task<Button> Ready(Border card, string name)
            {
                return await Poll(() => Action(card, name) is { IsEnabled: true } button ? button : null, token,
                    "The accidental-click delay ends.");
            }
            static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var answer = page.Execute("prompt('Choose a colour', 'blue')");
            var first = await Poll(Card, token, "A page prompt appears inside the tab.");
            Check(AutomationProperties.GetName(first) == origin + " asks" && !Action(first, "OK").IsEnabled,
                "Page text does not control the site title, and the answer cannot be clicked immediately.");
            var field = VisualChildren(first).OfType<TextBox>().Single();
            Check(field.Text == "blue", "A prompt starts with the page default.");
            field.Text = "green";
            var ok = await Ready(first, "OK");
            Click(ok);
            Check(await answer.WaitAsync(token) == "\"green\"" && Card() == null, "Prompt delivers the edited answer once.");
            var confirmation = page.Execute("confirm('Continue?')");
            var second = await Poll(Card, token, "A confirm question appears.");
            Click(ok);
            Check(Card() == second && !confirmation.IsCompleted, "A stale response cannot answer the next question.");
            var other = window.OpenTab(origin + "/dialog-other");
            await Idle(window, token);
            Check(!second.IsVisible && !confirmation.IsCompleted, "Switching tabs keeps the question with its origin.");
            window.Select(owner, focus: false);
            await Idle(window, token);
            window.PageAskedToClose(window.GetPage(other));
            Check(second.IsVisible && !confirmation.IsCompleted, "Closing another tab leaves the question alone.");
            Click(await Ready(second, "Cancel"));
            Check(await confirmation.WaitAsync(token) == "false" && Card() == null, "Cancel answers no.");
            var alert = page.Execute("alert('Notice'); true");
            var third = await Poll(Card, token, "An alert opens.");
            Check(!VisualChildren(third).OfType<Button>().Any(item => AutomationProperties.GetName(item) == "Cancel"),
                "An alert has only its acknowledgement.");
            Click(await Ready(third, "OK"));
            Check(await alert.WaitAsync(token) == "true", "Answering an alert releases JavaScript.");
            window.OpenTab();
            window.Select(owner, focus: false);
            await Idle(window, token);
            var held = page.Execute("confirm('Close this page?')");
            var last = await Poll(Card, token, "A final question is held.");
            window.PageAskedToClose(page);
            await Idle(window, token);
            Check(page.IsDisposed && last.Parent == null && !page.CancelPageDialog(),
                "Closing the asking tab drops its question and leaves no pending response.");
            try { await held.WaitAsync(token); }
            catch (Exception error) when (error is InvalidOperationException or System.Runtime.InteropServices.COMException) { }
        }
        finally { window.CloseRequested(); }
    }
}
