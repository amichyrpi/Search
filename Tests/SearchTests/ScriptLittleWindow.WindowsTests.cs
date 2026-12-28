namespace Search.Windows;

internal static partial class SmokeTest
{
    private static void ExerciseScriptLittleWindow(App app)
    {
        Check(app.IsTest, "Only test automation eligibility in disposable windows.");
        var saved = app.Prefs.EnableLocalAutomation;
        app.Prefs.EnableLocalAutomation = true;
        var plain = Little(false);
        var hidden = Little(true);
        try
        {
            Check(plain.LittlePreview && plain.Active is { Private: false } && plain.CanStartLocalAutomation,
                "A regular page in a Little window can open the isolated plan reviewer.");
            Check(hidden.LittlePreview && !hidden.PrivateWindow && hidden.Active is { Private: true },
                "The control case is an individual private tab, independent of the window flag.");
            hidden.ChooseLocalAutomationPlan();
            Check(!hidden.CanStartLocalAutomation && hidden.OwnedWindows.Count == 0 &&
                !app.ManagedProfileSpaces().Any(space => space.Id == hidden.ActiveProfileSpace.Id),
                "A private Little page cannot start a plan or contribute its space to the profile picker.");
        }
        finally
        {
            hidden.CloseRequested();
            plain.CloseRequested();
            app.Prefs.EnableLocalAutomation = saved;
        }

        BrowserWindow Little(bool isPrivate)
        {
            var tab = new Tab { Private = isPrivate };
            var space = new Workspace { Tabs = [tab], ActiveId = tab.Id };
            return app.CreateLittle(new WindowSession { Spaces = [space], SpaceId = space.Id });
        }
    }
}
