using System.Windows.Automation;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseLooseRow(App app, CancellationToken token)
    {
        var prefs = app.Prefs;
        var saved = prefs.UsesTabGroups;
        var reading = new TabGroup { Name = "Reading", Collapsed = true };
        var front = new Tab { Name = "Loose home" };
        var member = new Tab { Name = "Chapter", Url = "https://example.invalid/chapter", GroupId = reading.Id };
        var pin = new Tab { Name = "Keep this", Url = "https://example.invalid/pin", Pinned = true };
        var space = new Workspace { Profile = "Profile-" + Guid.NewGuid().ToString("N"),
            Tabs = [pin, front, member], ActiveId = front.Id, Groups = [reading] };
        var window = app.OpenWindow(new WindowSession { SpaceId = space.Id, Spaces = [space] }, show: false);
        window.ShowActivated = window.ShowInTaskbar = false;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = window.Top = -8000;
        try
        {
            window.Show();
            await Idle(window, token);
            Button? Row(string label) => VisualChildren(window).OfType<Button>().FirstOrDefault(button =>
                button.IsVisible && AutomationProperties.GetName(button) == label);
            void Refresh()
            {
                window.RefreshPreferences();
                window.UpdateLayout();
            }
            Check(Row(reading.Name) != null && Row(member.Label) == null && Row("Clear loose tabs") == null,
                "A collapsed group keeps its member out of the loose section.");
            prefs.UsesTabGroups = false;
            Refresh();
            Check(Row(reading.Name) == null && Row(member.Label) != null && Row(pin.Label) != null,
                "Hiding tab groups restores the row and keeps the pin visible.");
            prefs.UsesTabGroups = true;
            Refresh();
            Check(reading.Collapsed && Row(member.Label) == null, "Revealing the section restores its collapsed state.");
            member.GroupId = Guid.NewGuid();
            Refresh();
            var clear = Row("Clear loose tabs");
            Check(clear != null && Row(member.Label) != null, "An absent group leaves a visible and clearable loose row.");
            clear!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Idle(window, token);
            Check(!space.Tabs.Contains(member) && space.Tabs.Contains(pin), "Clear removes the loose page and keeps the pin.");
        }
        finally
        {
            prefs.UsesTabGroups = saved;
            window.CloseRequested();
        }
    }
}
