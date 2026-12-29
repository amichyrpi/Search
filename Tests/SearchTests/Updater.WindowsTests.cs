using global::Windows.ApplicationModel;

namespace Search.Windows;

internal static partial class SmokeTest
{
    // Take the architecture-specific .update produced by the installer build.
    // Exercise the real staging and launcher decision without executing the payload.
    private static async Task ExerciseDesktopUpdate(App app)
    {
        if (!app.IsTest || Environment.GetEnvironmentVariable("SEARCH_CHECK_UPDATE_PAYLOAD") is not { Length: > 0 } file ||
            Environment.GetEnvironmentVariable("SEARCH_CHECK_UPDATE_BUILD") is not { } build ||
            GitHubUpdates.Parse(build) is not { Beta: > 0 } next)
            throw new InvalidOperationException("Set SEARCH_CHECK_UPDATE_PAYLOAD and SEARCH_CHECK_UPDATE_BUILD for a disposable update test.");
        var root = Path.Combine(app.DataPath, "update-" + Guid.NewGuid().ToString("N"));
        var store = Directory.CreateDirectory(Path.Combine(root, ".search-updates")).FullName;
        var current = Path.Combine(store, "current");
        var bytes = await File.ReadAllBytesAsync(file);
        var candidate = new GitHubUpdates.Release("v" + build, next.Version, next.Beta, bytes.Length, "");
        var original = next.Version.ToString();
        File.WriteAllLines(current, [original, "existing"]);
        var before = File.ReadAllBytes(current);
        // Simulate an interrupted switch after extraction. Windows permits
        // the launcher to read the pointer but prevents its replacement.
        var interrupted = false;
        using (File.Open(current, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            try { DesktopUpdate.Install(root, candidate, bytes, default); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { interrupted = true; }
        }
        var staged = Path.Combine(store, build, "Search.exe");
        Check(interrupted && File.Exists(staged) && File.ReadAllBytes(current).SequenceEqual(before) &&
            DesktopUpdate.NextExecutable(root, original) == null && !Directory.EnumerateFiles(store, "*.tmp").Any(),
            "An interrupted activation leaves the original launcher selected and cleans up its temporary pointer.");
        var activation = DesktopUpdate.Install(root, candidate, bytes, default);
        Check(DesktopUpdate.NextExecutable(root, original) == staged && DesktopUpdate.NextExecutable(root, build) == null,
            "Retry activates only the complete new version and never loops through the launcher.");
        Check(activation.LaunchTarget(original) == staged, "Restart validates the selected payload again.");
        File.WriteAllBytes(current, before);
        Check(!activation.Rollback() && File.ReadAllBytes(current).SequenceEqual(before),
            "An old startup monitor cannot undo a different selection.");
        activation = DesktopUpdate.Install(root, candidate, bytes, default);
        // This smoke executable exits with code 2 before opening any data
        // directory when a test is missing its mandatory disposable path.
        var failed = new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false };
        failed.ArgumentList.Add("--smoke-test");
        Check(!App.TryUpdatedStart(failed) && activation.Rollback() && !File.Exists(current) &&
            DesktopUpdate.FailedStartup(root, build) && !DesktopUpdate.FailedStartup(root, original),
            "A real early process failure restores the original launch choice and blocks automatic retries of that build.");
        // Model an earlier installed version with the same file set. The launcher
        // only inspects the pointer and fingerprint here, never executes this copy.
        var priorBuild = "1.0.0-beta1";
        var priorPath = Path.Combine(store, priorBuild);
        var priorFiles = Path.Combine(store, build);
        DesktopUpdate.Install(root, candidate, bytes, default);
        var hash = File.ReadAllLines(current)[1];
        Directory.Move(priorFiles, priorPath);
        File.WriteAllLines(current, [priorBuild, hash]);
        activation = DesktopUpdate.Install(root, candidate, bytes, default);
        Check(activation.Rollback() && DesktopUpdate.NextExecutable(root, "1.0.0") == Path.Combine(priorPath, "Search.exe"),
            "A failed upgrade restores the previous validated installation.");
        activation = DesktopUpdate.Install(root, candidate, bytes, default);
        File.Delete(Path.Combine(priorPath, "Search.dll"));
        Check(activation.Rollback() && !File.Exists(current), "An incomplete prior build falls back to the original launcher.");
        DesktopUpdate.Install(root, candidate, bytes, default);
        File.AppendAllText(Path.Combine(store, build, "README.md"), "changed");
        Check(DesktopUpdate.NextExecutable(root, original) == null,
            "An altered installation is no longer an eligible launch target.");
    }

    internal static async Task ExerciseUpdater()
    {
        var prefs = new Preferences { InstallsUpdates = false };
        var portable = new WindowsUpdater(() => prefs, null);
        await portable.CheckAsync();
        await portable.InstallAsync();
        Check(portable.State.Stage == UpdateStage.Unavailable && !portable.State.CanInstall && !portable.ShouldShowNotice &&
            portable.State.LastChecked is null && portable.State.Message == WindowsUpdater.PortableMessage,
            "Portable Search explains that it has no update provider.");

        var staged = 0;
        var restarts = 0;
        var github = new WindowsUpdater(() => prefs, new WindowsUpdateProvider("Windows betas from GitHub.", true,
            _ => Task.FromResult(new WindowsUpdateCheck(UpdateStage.Available, "New beta", "1.0.30 beta10",
                (_, _, _) => { staged++; return Task.FromResult(WindowsUpdateInstall.Completed); })), GitHub: true),
            restartDesktop: () => { restarts++; return Task.CompletedTask; });
        await github.CheckAsync(manual: false);
        Check(staged == 0 && github.State.CanInstall && github.InstallAction == "Update Search" && github.ShouldShowNotice,
            "Manual GitHub updates wait for the user to choose Update Search.");
        await github.InstallAsync();
        await github.CheckAsync(manual: false);
        Check(staged == 1 && restarts == 1 && github.State.Stage == UpdateStage.Ready && github.ShouldShowNotice && !github.State.CanInstall,
            "GitHub installs once, requests an automatic restart and leaves Restart available if the app stays open.");
        var outcome = WindowsUpdateInstall.Failed;
        var automatic = new WindowsUpdater(() => new Preferences { InstallsUpdates = true },
            new WindowsUpdateProvider("GitHub", true, _ => Task.FromResult(new WindowsUpdateCheck(UpdateStage.Available,
                "Beta", "1.0.31 beta4", (silent, _, _) => Task.FromResult(silent ? outcome : WindowsUpdateInstall.Failed))), GitHub: true),
            restartDesktop: () => { restarts++; return Task.CompletedTask; });
        await automatic.CheckAsync(manual: false);
        Check(restarts == 1 && automatic.State.CanInstall, "A failed install leaves Search running and allows a retry.");
        outcome = WindowsUpdateInstall.Completed;
        await automatic.CheckAsync(manual: true);
        await automatic.CheckAsync(manual: false);
        Check(restarts == 2 && automatic.State.Stage == UpdateStage.Ready, "An automatic install also requests exactly one restart.");
        var retry = new WindowsUpdater(() => new Preferences { InstallsUpdates = true },
            new WindowsUpdateProvider("GitHub", true, _ => Task.FromResult(new WindowsUpdateCheck(UpdateStage.Available,
                "Startup failed", "1.0.31 beta4", (_, _, _) => { staged++; return Task.FromResult(WindowsUpdateInstall.Completed); },
                ManualRetry: true)), GitHub: true));
        await retry.CheckAsync(manual: false);
        await retry.CheckAsync();
        Check(staged == 1 && retry.State.CanInstall, "Checking cannot silently reinstall a failed build.");
        await retry.InstallAsync();
        Check(staged == 2, "An explicit retry remains available after rollback.");
        var restart = App.DesktopRestart(@"W:\Search test data");
        Check(restart.FileName == App.DesktopEntry && !restart.UseShellExecute &&
            restart.ArgumentList.SequenceEqual(["--data-dir", @"W:\Search test data"]) &&
            App.DesktopRestart(null).ArgumentList.Count == 0, "Restart keeps the profile and never replays launch URLs.");

        var enterprise = WindowsUpdateSources.AppInstallerResult(PackageUpdateAvailability.Required);
        Check(enterprise.Stage == UpdateStage.Available && enterprise.Install is null &&
            WindowsUpdateSources.AppInstallerResult(PackageUpdateAvailability.Unknown).Stage == UpdateStage.Failed &&
            WindowsUpdateSources.IsAppInstallerSource(new Uri("https://example.invalid/Search.appinstaller")) &&
            !WindowsUpdateSources.IsAppInstallerSource(new Uri("http://example.invalid/Search.appinstaller")) &&
            !WindowsUpdateSources.IsAppInstallerSource(new Uri("https://user@example.invalid/Search.appinstaller")),
            "Existing App Installer installations can report availability without supplying an installer to Search.");

        var installed = new Version(1, 0, 30, 0);
        var newer = new Version(1, 0, 31, 0);
        Check(WindowsUpdateSources.IsCurrentStorePackage("Search_pub", installed, "search_pub", newer) &&
            WindowsUpdateSources.IsCurrentStorePackage("Search_pub", installed, "Search_pub", installed) &&
            !WindowsUpdateSources.IsCurrentStorePackage("Search_pub", installed, "Search_other", newer) &&
            !WindowsUpdateSources.IsCurrentStorePackage("Search_pub", installed, "Search_pub", new Version(1, 0, 29, 0)),
            "Store updates must be for the installed package family and cannot name an older version.");

        var checkedResult = new TaskCompletionSource<WindowsUpdateCheck>(TaskCreationOptions.RunContinuationsAsynchronously);
        var checks = 0;
        var installs = new List<bool>();
        var result = WindowsUpdateInstall.Failed;
        var offered = new WindowsUpdateCheck(UpdateStage.Available, "Search 1.0.31.0 is available.", "1.0.31.0",
            (silent, _, _) => { installs.Add(silent); return Task.FromResult(result); });
        var provider = new WindowsUpdateProvider("Fake Windows Store", true, _ =>
        {
            checks++;
            return checkedResult.Task;
        });
        var updater = new WindowsUpdater(() => prefs, provider);
        var pending = updater.CheckAsync();
        await updater.CheckAsync();
        await updater.InstallAsync();
        Check(checks == 1 && updater.State.IsBusy && installs.Count == 0, "Update checks and installs are single-flight.");
        checkedResult.SetResult(offered);
        await pending;
        Check(updater.State.CanInstall && updater.ShouldShowNotice && updater.State.LastChecked is not null && installs.Count == 0,
            "With automatic installation off, a check offers the update for manual installation.");

        updater.DismissNotice();
        Check(!updater.ShouldShowNotice && updater.State.CanInstall && prefs.HiddenUpdateVersion == offered.Version,
            "Dismissing the notice keeps manual installation available and saves the known version.");

        prefs.InstallsUpdates = true;
        await updater.CheckAsync(manual: false);
        await updater.CheckAsync(manual: false);
        Check(installs.SequenceEqual([true]) && updater.State.CanInstall,
            "A failed automatic installation can be retried manually during the background retry delay.");
        result = WindowsUpdateInstall.Completed;
        await updater.InstallAsync();
        var afterInstall = checks;
        await updater.CheckAsync();
        await updater.InstallAsync();
        Check(installs.SequenceEqual([true, false]) && checks == afterInstall && updater.State.Stage == UpdateStage.Ready &&
            !updater.State.CanInstall && !updater.ShouldShowNotice,
            "A completed update stays ready and cannot be installed twice in this run.");

        prefs.InstallsUpdates = false;
        var next = offered with { Version = null };
        var unknown = new WindowsUpdater(() => prefs, provider with { Check = _ => Task.FromResult(next) });
        await unknown.CheckAsync();
        unknown.DismissNotice();
        await unknown.CheckAsync();
        Check(!unknown.ShouldShowNotice && prefs.HiddenUpdateVersion == offered.Version,
            "When the target version is unknown, dismissal only lasts for this run.");
        next = new(UpdateStage.UpToDate, "No update available");
        await unknown.CheckAsync();
        next = offered with { Version = null };
        await unknown.CheckAsync();
        Check(unknown.ShouldShowNotice, "The notice returns when a new offer follows a successful check with no update.");

        next = new(UpdateStage.Failed, "Check failed");
        await unknown.CheckAsync();
        Check(unknown.State.Stage == UpdateStage.Failed && !unknown.State.CanInstall && !unknown.ShouldShowNotice,
            "Failed checks do not claim Search is up to date or allow stale offers to install.");
    }
}
