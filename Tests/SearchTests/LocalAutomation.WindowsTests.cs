using System.Diagnostics;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using Microsoft.Web.WebView2.Wpf;

namespace Search.Windows;

internal static partial class SmokeTest
{
    internal static async Task ExerciseLocalAutomation(App app, CancellationToken token)
    {
        const string passingPlan = """
            {"steps":[
              {"op":"open","fixture":"first"},
              {"op":"reload"},
              {"op":"assertTitle","title":"First test page"},
              {"op":"open","fixture":"second"},
              {"op":"assertUrl","url":"search-test://fixtures/second"},
              {"op":"wait","ms":25},
              {"op":"back"},
              {"op":"assertUrl","url":"search-test://fixtures/first"},
              {"op":"forward"},
              {"op":"assertTitle","title":"Second test page"}
            ]}
            """;
        const string cancellablePlan = """
            {"steps":[{"op":"open","fixture":"first"},{"op":"wait","ms":5000}]}
            """;
        var prefs = app.Prefs;
        var previous = prefs.EnableLocalAutomation;
        var window = app.OpenWindow();
        var before = window.Active;
        var folder = Directory.CreateTempSubdirectory("Search-automation-smoke-").FullName;
        var path = Path.Combine(folder, "plan.json");
        var profiles = new List<string>();
        try
        {
            Check(App.ReviewPlanTarget("relative.json") == null &&
                App.ReviewPlanTarget(@"\\server\share\plan.json") == null &&
                App.ReviewPlanTarget(@"W:\plan.json:stream.json") == null &&
                App.ReviewPlanTarget("W:\\test\\evil\nplan.json") == null,
                "The command-line receiver rejects relative, network, alternate-stream and multiline paths.");
            prefs.EnableLocalAutomation = false;
            window.ChooseLocalAutomationPlan();
            Check(!window.CanStartLocalAutomation && window.OwnedWindows.Count == 0,
                "Local automation can't open while the opt-in is off.");

            await SetOptIn(true);
            File.WriteAllText(path, passingPlan);
            var review = await ReviewFromCommandLine();
            Check(!window.IsLocalAutomationRunning && !Tabs(review).IsVisible,
                "A command-line request opens only a review and does not create or approve a test tab.");
            // The approved steps are the snapshot shown during review, even if the file changes.
            File.WriteAllText(path, "{\"steps\":[]}");
            Press(review, "LocalAutomationApprove");
            await WaitForOutcome(review, result => result.StartsWith("Passed ", StringComparison.Ordinal));
            Check(Tabs(review).IsVisible && Tabs(review).Items.Count == 1 && window.Active == before,
                "The run uses a visible test tab and preserves the user's active tab.");
            Check(!window.Capture().Spaces.SelectMany(space => space.Tabs)
                .Any(tab => tab.Url.StartsWith("search-test:", StringComparison.Ordinal)),
                "The isolated test tab isn't added to the browser session.");
            var first = Controller(review);
            Check(!Control(review, "LocalAutomationApprove").IsEnabled, "An approved plan cannot be replayed.");

            var other = app.OpenWindow();
            try
            {
                var previousActive = other.Active;
                other.ChooseLocalAutomationPlan();
                var suite = other.OwnedWindows.OfType<LocalAutomationWindow>().Single();
                Press(suite, "LocalAutomationBenchmarks");
                await WaitForOutcome(suite, result => result == "5 steps ready for review.");
                Check(!other.IsLocalAutomationRunning && Tabs(suite).Items.Count == 0,
                    "Built-in benchmarks require a separate approval before creating a test tab.");
                Press(suite, "LocalAutomationApprove");
                await WaitForOutcome(suite, result => result.StartsWith("Passed ", StringComparison.Ordinal));
                var rows = VisualChildren(suite).OfType<ListBox>().Single(box => box.Name == "LocalAutomationSteps");
                foreach (var expected in new[] { "ranking · 100", "typing · 20", "rowOrder · 40", "finding · 20" })
                    Check(rows.Items.OfType<string>().Any(row => row.Contains(expected + " samples · median ") && row.Contains(" ms · total ")),
                        $"Expected measured benchmark results for {expected}.");
                var second = Controller(suite);
                Check(!string.Equals(first.Environment.UserDataFolder, second.Environment.UserDataFolder, StringComparison.OrdinalIgnoreCase),
                    "Independent review windows must have separate disposable profile folders.");
                review.Hide();
                review.Show();
                Check(first.Source == "search-test://fixtures/second" && second.Source == "search-test://fixtures/first" &&
                    window.Active == before && other.Active == previousActive,
                    "Changing the visible window preserves fixture ownership and both browser selections.");
            }
            finally
            {
                other.CancelLocalAutomation();
                other.Close();
            }
            review.Close();

            File.WriteAllText(path, cancellablePlan);
            var running = ReviewPlan();
            Press(running, "LocalAutomationApprove");
            await WaitForOutcome(running, result => result.StartsWith("Running step 2", StringComparison.Ordinal));
            _ = Controller(running);
            Press(running, "LocalAutomationStop");
            await WaitForOutcome(running, result => result == "Run cancelled.");
            Check(!window.IsLocalAutomationRunning && Tabs(running) is { IsVisible: false, Items.Count: 0 },
                $"Cancelling removes the isolated test tab. Running {window.IsLocalAutomationRunning}, " +
                $"visible {Tabs(running).IsVisible}, tabs {Tabs(running).Items.Count}.");
            running.Close();

            var revoked = ReviewPlan();
            await SetOptIn(false);
            Check(!revoked.IsVisible && !window.IsLocalAutomationRunning && !window.CanStartLocalAutomation,
                "Disabling from About dismisses a pending review.");
            await SetOptIn(true);
            Check(!revoked.IsVisible && window.OwnedWindows.OfType<LocalAutomationWindow>().Count() == 0 &&
                !window.IsLocalAutomationRunning && window.CanStartLocalAutomation,
                "Re-enabling permits a fresh review with no surviving approval.");
            for (var attempt = 0; attempt < 90 && profiles.Any(Directory.Exists); attempt++)
                await Task.Delay(100, token);
            Check(profiles.Distinct(StringComparer.OrdinalIgnoreCase).Count() == 3 && !profiles.Any(Directory.Exists),
                "Each approved run must dispose its own temporary profile after closing or cancelling.");
        }
        finally
        {
            window.CancelLocalAutomation();
            window.Close();
            prefs.EnableLocalAutomation = previous;
            File.Delete(path);
            Directory.Delete(folder);
        }

        async Task SetOptIn(bool enabled)
        {
            window.ShowSettingsCategory("About");
            await Idle(window, token);
            var view = VisualChildren(window).OfType<WpfSettings>().Single();
            var toggle = VisualChildren(view).OfType<CheckBox>().Single(box =>
                AutomationProperties.GetName(box) == "Allow local test plans");
            Check(toggle.IsEnabled && toggle.IsChecked != enabled, "The local test plan switch exposes its current state.");
            toggle.IsChecked = enabled;
            toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(prefs.EnableLocalAutomation == enabled, "About controls the local test plan opt-in.");
            window.CloseSettings();
            await Idle(window, token);
        }

        async Task<LocalAutomationWindow> ReviewFromCommandLine()
        {
            var launch = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true };
            if (Path.GetFileNameWithoutExtension(launch.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                launch.ArgumentList.Add(typeof(App).Assembly.Location);
            launch.ArgumentList.Add("--data-dir");
            launch.ArgumentList.Add(app.DataPath);
            launch.ArgumentList.Add(App.ReviewPlanSwitch);
            launch.ArgumentList.Add(path);
            app.ReviewPlanPathForTest = path;
            try
            {
                using var caller = Process.Start(launch)!;
                await caller.WaitForExitAsync(token);
                Check(caller.ExitCode == 0, "A second Search process submits the plan to the running instance.");
                return await Poll(() => window.OwnedWindows.OfType<LocalAutomationWindow>().SingleOrDefault(), token,
                    "The running browser opens the submitted local plan for review.");
            }
            finally { app.ReviewPlanPathForTest = null; }
        }

        LocalAutomationWindow ReviewPlan()
        {
            window.ChooseLocalAutomationPlan();
            var review = window.OwnedWindows.OfType<LocalAutomationWindow>().Single();
            review.LoadPlanFile(path);
            return review;
        }

        async Task WaitForOutcome(LocalAutomationWindow review, Func<string, bool> matches)
        {
            var outcome = VisualChildren(review).OfType<TextBlock>().Single(element => element.Name == "LocalAutomationOutcome");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            try
            {
                while (!matches(outcome.Text)) await Task.Delay(20, timeout.Token);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                throw new InvalidOperationException($"Unexpected local automation outcome: {outcome.Text}");
            }
        }

        static TabControl Tabs(LocalAutomationWindow review) =>
            VisualChildren(review).OfType<TabControl>().Single(element => element.Name == "LocalAutomationTabs");

        Microsoft.Web.WebView2.Core.CoreWebView2 Controller(LocalAutomationWindow review)
        {
            var tab = (TabItem)Tabs(review).Items[0];
            var web = ((WebView2CompositionControl)tab.Content).CoreWebView2;
            profiles.Add(web.Environment.UserDataFolder);
            Check(web.Profile.IsInPrivateModeEnabled && web.Profile.ProfileName == "LocalAutomation" &&
                !web.Settings.IsScriptEnabled && !web.Settings.AreHostObjectsAllowed && !web.Settings.IsWebMessageEnabled &&
                !web.Profile.IsGeneralAutofillEnabled && !web.Profile.IsPasswordAutosaveEnabled,
                "Benchmark fixtures must use a private controller without scripting, host access or autofill.");
            return web;
        }

        static Button Control(LocalAutomationWindow review, string name) =>
            VisualChildren(review).OfType<Button>().Single(element => element.Name == name);

        static void Press(LocalAutomationWindow review, string name)
        {
            var button = Control(review, name);
            ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke();
        }
    }
}
