namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseBlankReturn(App app, string origin, CancellationToken token)
    {
        var pin = new Tab { Pinned = true, Url = origin + "/escape-pin", PutDown = true };
        var page = new Tab { Url = origin + "/escape-page" };
        var space = new Workspace { Profile = "Profile-" + Guid.NewGuid().ToString("N"),
            Tabs = [pin, page], ActiveId = page.Id };
        var window = app.OpenWindow(new WindowSession { Spaces = [space], SpaceId = space.Id });
        try
        {
            await WaitFor(window.GetPage(page), "/escape-page", token);
            foreach (var edit in new[] { false, true })
            {
                var blank = window.OpenTab();
                pin.LastUsed = DateTimeOffset.UtcNow;
                if (edit)
                {
                    window.FocusAddress(true);
                    await Idle(window, token);
                    var field = AddressEditor(window);
                    field.Text = "not finished";
                    Check(window.RunShortcut(Key.Escape, ModifierKeys.None) && window.Active == blank &&
                        blank.Draft == "not finished", "Escape keeps a typed Home draft.");
                    window.FocusAddress(true);
                    await Idle(window, token);
                    AddressEditor(window).Clear();
                }
                Check(window.RunShortcut(Key.Escape, ModifierKeys.None) && window.Active == page &&
                    !space.Tabs.Contains(blank) && !window.HasLivePage(pin) && pin.PutDown,
                    "Escape returns to the recent open page without reviving an adjacent sleeping pin.");
            }
        }
        finally { window.CloseRequested(); }
    }
}
