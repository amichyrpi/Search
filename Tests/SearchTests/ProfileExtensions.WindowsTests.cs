using System.Windows.Automation;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseProfileExtensions(App app, string baseUrl, CancellationToken token, string? phase = null)
    {
        Check(app.IsTest && new Uri(baseUrl).IsLoopback &&
            string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WEBVIEW2_USER_DATA_FOLDER")),
            "Use only disposable WebView2 profiles and a loopback fixture.");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(110));
        token = limit.Token;
        var saved = (app.Prefs.UsesSpaces, app.Prefs.ProfilesInOneWindow, app.Prefs.SettingsPage, app.Prefs.ProfileExtensions,
            app.Prefs.PrivateTabsInSeparateWindow);
        app.Prefs.UsesSpaces = true;
        app.Prefs.ProfilesInOneWindow = false;
        app.Prefs.PrivateTabsInSeparateWindow = false;
        var firstLaunch = phase is null or "shared";
        var separated = phase == "separate";
        var home = new Workspace();
        var account = new Workspace { Name = "Work", Profile = phase == null ? "Profile-" + Guid.NewGuid().ToString("N") :
            "Profile-0ca6287ac200414689e11fc642652cf5" };
        var workSignIns = new Workspace { Name = "Other sign-ins", Profile = account.Profile, SeparateSignIns = true };
        var host = app.OpenWindow(new WindowSession { Spaces = [home], SpaceId = home.Id });
        BrowserWindow? work = null;
        var disk = new Store(app.DataPath);
        try
        {
            Check(app.SeparateProfileExtensions == separated && app.Prefs.ProfileExtensions == separated,
                "Startup reads the saved profile extension preference, which defaults to off.");
            host.ShowSettingsCategory("Spaces & Pins");
            await Idle(host, token);
            var settings = VisualChildren(host).OfType<WpfSettings>().Single();
            var search = VisualChildren(settings).OfType<TextBox>().Single(item => AutomationProperties.GetName(item) == "Find a setting");
            if (phase == "shared")
            {
                Check(!VisualChildren(settings).OfType<CheckBox>().Any(IsSeparation), "The Profiles row hides the setting for Personal alone.");
                host.ShowSettingsCategory("Extensions");
                await Idle(host, token);
                Check(!VisualChildren(host).OfType<CheckBox>().Any(IsSeparation),
                    "The Extensions page also hides the setting until another profile exists.");
                host.ShowSettingsCategory("Spaces & Pins");
                await Idle(host, token);
                settings = VisualChildren(host).OfType<WpfSettings>().Single();
                search = VisualChildren(settings).OfType<TextBox>().Single(item => AutomationProperties.GetName(item) == "Find a setting");
                search.Text = "Separate extensions";
                while (!VisualChildren(settings).OfType<CheckBox>().Any(IsSeparation)) await Task.Delay(20, token);
                Check(!VisualChildren(settings).OfType<CheckBox>().Single(IsSeparation).IsEnabled,
                    "Settings search explains why the setting needs another profile.");
                search.Text = "";
            }
            app.Library(account.Profile).ProfileLabel = "Work";
            work = app.OpenWindow(new WindowSession { Spaces = [account, workSignIns], SpaceId = account.Id });
            search.Text = "Separate extensions";
            while (!VisualChildren(settings).OfType<CheckBox>().Any(item => IsSeparation(item) && item.IsEnabled))
                await Task.Delay(20, token);
            var toggle = VisualChildren(settings).OfType<CheckBox>().Single(IsSeparation);
            Check(toggle.IsChecked == separated, "Settings search shows the current preference.");
            Check(AutomationProperties.GetHelpText(toggle).Contains("WebView2 keeps each profile's extension runtime separate.", StringComparison.Ordinal),
                "The profile setting explains that Windows offers approved copies instead of a shared extension runtime.");
            search.Text = "";
            while (VisualChildren(settings).Contains(toggle)) await Task.Delay(20, token);
            toggle = VisualChildren(settings).OfType<CheckBox>().Single(IsSeparation);
            Check(VisualChildren(settings).OfType<Button>().Any(item => AutomationProperties.GetName(item) == "New profile space"),
                "The profile extension toggle and New Profile action appear together.");

            var homeRuntime = await host.BrowserProfile().WaitAsync(token) ?? throw new InvalidOperationException("Missing Personal profile.");
            var workRuntime = await work.BrowserProfile().WaitAsync(token) ?? throw new InvalidOperationException("Missing Work profile.");
            var homeCatalog = host.CurrentExtensions;
            var workCatalog = work.CurrentExtensions;
            Check(!ReferenceEquals(homeCatalog, workCatalog) && homeRuntime.ProfileName != workRuntime.ProfileName,
                "The sharing preference retains different native profiles and catalogs.");
            string id;
            if (firstLaunch)
            {
                id = await AddFixture("Profile witness", "profileOwner", "profile-extensions-" + account.Profile);
                await AddFixture("Personal only", "personalOnly", "personal-only-" + account.Profile);
                homeCatalog.PinExtension(id, true);
            }
            else id = homeCatalog.ExtensionPages.Single(item => item.Value.Name == "Profile witness").Key;

            work.ShowSettingsCategory("Extensions");
            await Idle(work, token);
            var sharing = VisualChildren(work).OfType<Expander>().SingleOrDefault(item =>
                AutomationProperties.GetAutomationId(item) == "InstallExtensionsFromPersonal");
            Check((sharing != null) == !separated, "A restart applies whether Work can install from Personal.");
            Check(VisualChildren(work).OfType<CheckBox>().Single(IsSeparation).IsChecked == separated,
                "Extensions settings also shows the profile separation choice.");

            if (firstLaunch)
            {
                var personal = await Visit(host, "/personal", "personal");
                while (await personal.Execute("document.documentElement.dataset.personalOnly") != "\"personal\"")
                    await Task.Delay(30, token);
                try
                {
                    Check(await personal.Execute("document.cookie = 'personalFixture=yes; Path=/'; document.cookie.includes('personalFixture=yes')") == "true",
                        "Personal has an active session cookie before checking the Work profile.");
                    var unapproved = await Visit(work, "/before-approval", null);
                    Check(await unapproved.Execute("!document.cookie.includes('personalFixture=')") == "true",
                        "Work has its own website cookies while sharing is available.");
                }
                finally
                {
                    await personal.Execute("document.cookie = 'personalFixture=; Max-Age=0; Path=/'");
                }
                work.ShowSettingsCategory("Extensions");
                await Idle(work, token);
                sharing = VisualChildren(work).OfType<Expander>().Single(item =>
                    AutomationProperties.GetAutomationId(item) == "InstallExtensionsFromPersonal");
                sharing.IsExpanded = true;
                while (!VisualChildren(sharing).OfType<Button>().Any(button => AutomationProperties.GetName(button) == "Install Profile witness"))
                    await Task.Delay(20, token);

                var source = work.PersonalExtensions().Single(item => item.Id == id);
                var consentAsked = false;
                Check(!await Copy(source, question =>
                {
                    consentAsked = question.Contains("in Work") && question.Contains("http://127.0.0.1/*") &&
                        question.Contains("storage") && question.Contains("toolbar pin changes and update notices");
                    return false;
                }) && consentAsked && (await workRuntime.GetBrowserExtensionsAsync().WaitAsync(token)).All(item => item.Id != id),
                    "The prompt identifies Work and the declared permissions. Declining leaves it uninstalled.");
                var targetIsCurrent = true;
                Check(!await work.InstallFromPersonal(source, () => targetIsCurrent,
                    _ => { targetIsCurrent = false; return true; }, _ => { }).WaitAsync(token),
                    "Consent expires if the destination changes while reviewing the prompt.");
                Check(await Copy(source, _ => true), "Approval installs the extension in Work.");
                Check(!await Copy(source, _ => throw new InvalidOperationException("A duplicate should never prompt.")),
                    "An existing destination installation is left alone.");
                await Visit(work, "/work", "work");
                await Visit(host, "/personal-again", "personal");
                Check(homeCatalog.ExtensionPages[id].Pinned && workCatalog.ExtensionPages[id].Pinned &&
                    workCatalog.PinnedExtensionIds().Contains(id), "Approval also links the toolbar pin.");
                work.PinExtension(id, workCatalog.ExtensionPages[id], false);
                Check(!homeCatalog.ExtensionPages[id].Pinned && !workCatalog.ExtensionPages[id].Pinned,
                    "Unpinning an approved copy updates Personal too.");
                host.PinExtension(id, homeCatalog.ExtensionPages[id], true);
                Check(workCatalog.ExtensionPages[id].Pinned, "Personal can pin the copy again.");
                Check(work.ChangePersonalExtensionLink(source, false, () => true, _ => false) &&
                    work.PersonalExtensionLinked(source) == false, "Unlinking keeps the installation.");
                work.PinExtension(id, workCatalog.ExtensionPages[id], false);
                Check(homeCatalog.ExtensionPages[id].Pinned &&
                    !work.ChangePersonalExtensionLink(source, true, () => true, _ => false) && !workCatalog.ExtensionPages[id].Pinned,
                    "Independent copies stay independent after a declined link.");
                Check(work.ChangePersonalExtensionLink(source, true, () => true, question => question.Contains("in Work")) &&
                    workCatalog.ExtensionPages[id].Pinned, "An existing installation can link without reinstalling.");
                await Visit(work, "/work-after-relink", "work");
                await work.ShowExtension(id, false).WaitAsync(token);
                Check(work.OpenExtensionPopup?.Control.CoreWebView2?.Profile.ProfileName == workRuntime.ProfileName,
                    "The extension popup uses the destination profile.");
                work.RunShortcut(Key.Escape, ModifierKeys.None);
                await SetWorkEnabled(false);
                await Visit(work, "/disabled", null);
                await Visit(host, "/personal-still-enabled", "personal");

                work.ChangeSpace(workSignIns);
                Check((await work.BrowserProfile().WaitAsync(token))?.ProfileName == workSignIns.SignInStore(account.Profile) &&
                    work.CanInstallFromPersonal && !work.CurrentExtensions.ExtensionPages.ContainsKey(id),
                    "A space with separate sign-ins needs its own approval.");
                await Visit(work, "/separate-sign-ins", null);
                var separateCatalog = work.CurrentExtensions;
                Check(!await Copy(source, _ => { work.ChangeSpace(account); return true; }) &&
                    !separateCatalog.ExtensionPages.ContainsKey(id), "Switching stores in one profile invalidates approval.");
                work.ChangeSpace(workSignIns);
                Check(await Copy(source, question => question.Contains("Other sign-ins") && question.Contains("separate sign-ins")) &&
                    separateCatalog.ExtensionPages[id] is { Enabled: true, Pinned: true } && !workCatalog.ExtensionPages[id].Enabled,
                    "An approved space has linked pins and independent enablement.");
                await Visit(work, "/space-owner", "space-owner");
                work.PinExtension(id, separateCatalog.ExtensionPages[id], false);
                Check(!workCatalog.ExtensionPages[id].Pinned && !homeCatalog.ExtensionPages[id].Pinned,
                    "A space can unpin the approved group even when another copy is disabled.");
                await RemoveFixtures(work, "Profile witness");
                host.PinExtension(id, homeCatalog.ExtensionPages[id], true);
                Check(!separateCatalog.ExtensionPages.ContainsKey(id) && separateCatalog.ExtensionCopyGroups?.ContainsKey(id) != true,
                    "Removing the space copy also removes its link.");
                work.ChangeSpace(account);
                await SetWorkEnabled(true);
                await Visit(work, "/private", null, isPrivate: true);
                Check(!work.CanInstallFromPersonal, "Private tabs cannot install copies.");
                await SetWorkEnabled(false);
            }
            else
            {
                var source = new BrowserWindow.PersonalExtension(id, "Profile witness", homeCatalog.ExtensionFolders[id]);
                if (separated)
                {
                    Check(!await Copy(source, _ => throw new InvalidOperationException("Separation should prevent prompting.")),
                        "Separation blocks the Personal installation entry point.");
                    Check(!workCatalog.ExtensionPages[id].Enabled && workCatalog.ExtensionPages[id].Pinned &&
                        homeCatalog.ExtensionPages[id] is { Enabled: true, Pinned: true },
                        "The last shared pin and local enablement survive restart.");
                    await Visit(work, "/still-disabled", null);
                    await SetWorkEnabled(true);
                    work.PinExtension(id, workCatalog.ExtensionPages[id], false);
                    Check(!workCatalog.ExtensionPages[id].Pinned && homeCatalog.ExtensionPages[id].Pinned,
                        "When separated, changes to linked pins stay local.");
                }
                await Visit(work, "/work-after-restart", "work");
                await Visit(host, "/personal-after-restart", "personal");
                if (phase == "restored")
                {
                    Check(workCatalog.ExtensionPages[id].Pinned, "Resuming sharing restores Personal's pin after restart.");
                    await RemoveFixtures(work, "Profile witness");
                    await Visit(work, "/work-removed", null);
                    await Visit(host, "/personal-after-work-removal", "personal");
                }
            }

            if (phase is "shared" or "separate")
            {
                host.ShowSettingsCategory("Spaces & Pins");
                await Idle(host, token);
                var setting = VisualChildren(host).OfType<CheckBox>().Single(IsSeparation);
                setting.IsChecked = !separated;
                setting.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check(app.Prefs.ProfileExtensions == !separated && app.SeparateProfileExtensions == separated &&
                    VisualChildren(host).OfType<CheckBox>().Where(IsSeparation).Any(item =>
                        AutomationProperties.GetHelpText(item).StartsWith("Restart Search", StringComparison.Ordinal)),
                    "Toggling updates the preference and restart notice while keeping the current session’s behavior.");
                disk.Write("preferences", app.Prefs);
                disk.Write("library-Default", app.Library("Default"));
                disk.Write("library-" + account.Profile, app.Library(account.Profile));
            }

            async Task<string> AddFixture(string name, string attribute, string folder)
            {
                var directory = Directory.CreateDirectory(Path.Combine(app.DataPath, folder)).FullName;
                File.WriteAllText(Path.Combine(directory, "manifest.json"), $$"""
                    {"manifest_version":3,"name":"{{name}}","version":"1","permissions":["storage"],
                     "host_permissions":["http://127.0.0.1/*"],"background":{"service_worker":"worker.js"},
                     "content_scripts":[{"matches":["http://127.0.0.1/*"],"js":["content.js"]}],
                     "action":{"default_popup":"popup.html"} }
                    """);
                File.WriteAllText(Path.Combine(directory, "popup.html"), "<!doctype html><title>Fixture</title>");
                File.WriteAllText(Path.Combine(directory, "content.js"), $$"""
                    chrome.runtime.sendMessage(location.pathname.slice(1), owner => {
                        document.documentElement.dataset.{{attribute}} = owner;
                    });
                    """);
                File.WriteAllText(Path.Combine(directory, "worker.js"), """
                    chrome.runtime.onMessage.addListener((name, sender, respond) => {
                        chrome.storage.local.get('owner', ({owner}) => {
                            if (owner) respond(owner);
                            else chrome.storage.local.set({owner: name}, () => respond(name));
                        });
                        return true;
                    });
                    """);
                var item = await homeRuntime.AddBrowserExtensionAsync(directory).WaitAsync(token);
                app.RegisterExtension(homeCatalog, item, directory);
                return item.Id;
            }

            Task<bool> Copy(BrowserWindow.PersonalExtension extension, Func<string, bool> confirm) =>
                work.InstallFromPersonal(extension, () => true, confirm, _ => { }).WaitAsync(token);

            async Task SetWorkEnabled(bool enabled)
            {
                var item = (await workRuntime.GetBrowserExtensionsAsync().WaitAsync(token)).Single(item => item.Id == id);
                await item.EnableAsync(enabled).WaitAsync(token);
                workCatalog.ExtensionPages[id].Enabled = enabled;
            }

            async Task<TabPage> Visit(BrowserWindow window, string path, string? owner, bool isPrivate = false)
            {
                var page = window.GetPage(window.OpenTab(baseUrl + path, isPrivate));
                await WaitFor(page, path, token);
                const string probe = "document.documentElement.dataset.profileOwner || ''";
                if (owner == null)
                {
                    await Task.Delay(350, token);
                    Check(await page.Execute(probe) == "\"\"", $"No extension effects on {path}.");
                }
                else while (await page.Execute(probe) != "\"" + owner + "\"") await Task.Delay(30, token);
                if (window == work)
                    Check(await page.Execute("!document.documentElement.dataset.personalOnly") == "true",
                        "The Personal-only extension never reaches Work pages.");
                return page;
            }
        }
        finally
        {
            if (phase == null)
            {
                await RemoveFixtures(host, "Profile witness", "Personal only");
                if (work != null)
                {
                    work.ShowSettingsCategory("Extensions");
                    await RemoveFixtures(work, "Profile witness");
                }
            }
            work?.CloseRequested();
            host.CloseRequested();
            (app.Prefs.UsesSpaces, app.Prefs.ProfilesInOneWindow, app.Prefs.SettingsPage, app.Prefs.ProfileExtensions,
                app.Prefs.PrivateTabsInSeparateWindow) = saved;
        }

        static bool IsSeparation(CheckBox item) => AutomationProperties.GetAutomationId(item) == "profiles.extensions";

        static async Task RemoveFixtures(BrowserWindow window, params string[] names)
        {
            if (await window.BrowserProfile() is not { IsInPrivateModeEnabled: false } profile) return;
            foreach (var item in await profile.GetBrowserExtensionsAsync())
            {
                if (!names.Contains(item.Name)) continue;
                var id = item.Id;
                await item.RemoveAsync();
                window.CurrentExtensions.ForgetExtension(id);
                window.CurrentExtensions.ExtensionFolders.Remove(id);
            }
        }
    }
}
