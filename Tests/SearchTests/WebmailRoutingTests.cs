using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Windows.Automation;

namespace Search.Windows;

internal sealed partial class BrowserWindow
{
    internal void ReturnFromDefaultAppsForTest() => OnActivated(EventArgs.Empty);
}

internal static partial class SmokeTest
{
    private static void ShowMailFixture(BrowserWindow owner)
    {
        owner.ShowActivated = owner.ShowInTaskbar = false;
        owner.WindowStartupLocation = WindowStartupLocation.Manual;
        owner.Left = owner.Top = -30000;
        owner.Show();
    }

    private static async Task ExerciseWebmail(App app, BrowserWindow window, CancellationToken token)
    {
        if (!app.IsTest) throw new InvalidOperationException("Mail routing tests require a test application.");
        const string link = "mailto:one@example.test,two@example.test?subject=Hello%20there&body=One%0D%0ATwo";
        var saved = app.Prefs.EmailLinks;
        var seen = new List<(MailRoute Route, Tab? Source)>();
        var prompts = 0;
        var allow = false;
        app.ConfirmMailForTest = _ => { prompts++; return allow; };
        app.DeliverMailForTest = (route, source) => seen.Add((route, source));
        try
        {
            app.Prefs.EmailLinks = Webmail.Gmail;
            var target = BrowserRegistration.LaunchTarget([BrowserRegistration.LaunchSwitch, link]);
            Check(target == link, "The registered email launch accepts one mailto URL.");
            Check(BrowserRegistration.LaunchTarget([BrowserRegistration.LaunchSwitch, link, "--smoke-test"]) == null,
                "A protocol launch cannot pass another startup option.");
            app.OpenExternal(target!);
            Check(seen.Count == 1 && seen[0].Source == null && seen[0].Route.Delivery == MailDelivery.Compose &&
                seen[0].Route.Target.Host == "mail.google.com" && seen[0].Route.Target.Query.Contains("su=Hello%20there"),
                "Mail from another application reaches the configured provider.");
            var privateSource = new Tab { Private = true, Url = "https://mail-link.example.test/" };
            window.FollowEmailLink(link, privateSource);
            Check(seen.Count == 2 && seen[^1].Source == privateSource && prompts == 0,
                "A clicked email link retains the source tab.");
            window.FollowEmailLink(link, privateSource, userInitiated: false);
            Check(prompts == 1 && seen.Count == 2, "Script requests require consent and can be declined.");
            allow = true;
            window.FollowEmailLink(link, privateSource, userInitiated: false);
            Check(prompts == 2 && seen.Count == 3, "Approving the script request delivers one draft.");
            app.Prefs.EmailLinks = Webmail.WindowsDefault;
            app.DefaultAssociationForTest = (scheme, field) => scheme == "mailto" &&
                field == DefaultBrowser.AssociationString.ProgId ? BrowserRegistration.MailProtocol : null;
            app.OpenExternal(link);
            Check(seen.Count == 4 && seen[^1].Route.Delivery == MailDelivery.PickApp,
                "No webmail with Search still the default asks for another app.");
            app.DefaultAssociationForTest = (scheme, field) => scheme == "mailto" &&
                field == DefaultBrowser.AssociationString.ProgId ? "ExampleMail" : null;
            window.FollowEmailLink("mailto:test@example.test", privateSource);
            Check(seen.Count == 5 && prompts == 2 && seen[^1].Route.Delivery == MailDelivery.SystemApp,
                "A clicked email link opens the Windows mail app directly.");
            window.ExecuteCommand("help.feedback");
            var draft = MailDraft.Parse(seen[^1].Route.Target.AbsoluteUri);
            Check(seen.Count == 6 && draft?.To.Single() == "hello@searchbrowser.app" &&
                draft.Subject.Contains(WhatsNew.AppVersion) && draft.Body.Contains("Windows") && !draft.Body.Contains("example.test"),
                "The feedback command opens an addressed draft with Windows build details and no browsing data.");
            app.Prefs.EmailLinks = Webmail.Gmail;
            Check(window.RunShortcut(Key.F, ModifierKeys.Control | ModifierKeys.Shift), "Feedback is bound to Ctrl+Shift+F.");
            await Idle(window, token);
            Check(seen.Count == 7 && seen[^1].Route.Delivery == MailDelivery.Compose &&
                seen[^1].Route.Target.Host == "mail.google.com", "Ctrl+Shift+F respects the webmail choice.");
            await ExerciseLiveWebmail(app, token);
        }
        finally
        {
            app.Prefs.EmailLinks = saved;
            app.DefaultAssociationForTest = null;
            app.DeliverMailForTest = null;
            app.ConfirmMailForTest = null;
        }
    }

    private static async Task ExerciseWindowsDefaultStatus(App app, CancellationToken token)
    {
        Check(app.IsTest && app.RegistrationForTest == null, "Default status uses an isolated Search profile.");
        var savedAssociation = app.DefaultAssociationForTest;
        var saved = (app.Prefs.EmailLinks, app.Prefs.SettingsPage);
        var queried = new HashSet<string>();
        var window = app.OpenWindow(new WindowSession(), show: false);
        try
        {
            app.DefaultAssociationForTest = (scheme, field) =>
            {
                queried.Add(scheme);
                return DefaultBrowser.QueryWindowsHandler(scheme, field);
            };
            var executable = DefaultBrowser.AssociationString.Executable;
            var progId = DefaultBrowser.AssociationString.ProgId;
            bool IsThisCopy(string scheme) => string.Equals(Environment.ProcessPath,
                DefaultBrowser.QueryWindowsHandler(scheme, executable), StringComparison.OrdinalIgnoreCase);
            var browser = BrowserRegistration.HandlesWeb(DefaultBrowser.QueryWindowsHandler("http", progId),
                DefaultBrowser.QueryWindowsHandler("https", progId)) && IsThisCopy("http") && IsThisCopy("https");
            var mail = IsThisCopy("mailto");
            var mailApp = DefaultBrowser.QueryWindowsHandler("mailto", DefaultBrowser.AssociationString.FriendlyAppName);
            app.Prefs.EmailLinks = Webmail.Gmail;
            ShowMailFixture(window);
            window.ShowSettingsCategory("General");
            await Idle(window, token);
            var settings = VisualChildren(window).OfType<WpfSettings>().Single();
            bool HasName(string name) => VisualChildren(settings).Any(item => AutomationProperties.GetName(item) == name);
            Check(queried.SetEquals(["http", "https", "mailto"]), "General queries the live Windows default handlers.");
            Check(HasName(browser ? "Search is the default browser" : "Make Search the default browser") &&
                HasName(mail ? "Search is the default email handler" : "Make Search the default email handler"),
                "General reports the current Windows defaults for this executable.");
            if (!mail && mailApp != null)
                Check(VisualChildren(settings).OfType<TextBlock>()
                    .Any(label => label.Text == $"Email links from other apps go to {mailApp} now"),
                    "General displays the shell's friendly name for the current email app.");
        }
        finally
        {
            window.CloseRequested();
            app.DefaultAssociationForTest = savedAssociation;
            (app.Prefs.EmailLinks, app.Prefs.SettingsPage) = saved;
        }
    }

    private static async Task ExerciseLiveWebmail(App app, CancellationToken token)
    {
        const string mail = "mailto:a@example.com,user+tag@example.com?cc=c@example.com&subject=Hi%20%26%20bye&body=line%201%0D%0Aline%202";
        const string mailSetting = "Make Search open email links";
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(35));
        token = limit.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var serving = Serve(listener, token);
        var origin = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}";
        // App.ProfileName normalizes arbitrary labels to Default. Use a real
        // profile key so an existing Default window cannot receive this draft.
        var profile = "Profile-" + Guid.NewGuid().ToString("N");
        var space = new Workspace { Profile = profile };
        var window = app.OpenWindow(new WindowSession { Spaces = [space], SpaceId = space.Id }, show: false);
        var prefs = app.Prefs;
        var saved = (prefs.OpenLinksInLittle, prefs.AsksSpaceForLinks, prefs.LinksFindTabs, prefs.PrivateTabsInSeparateWindow,
            prefs.NewTabPosition, prefs.SettingsPage, prefs.EmailLinks);
        var savedHandlers = (app.RegistrationForTest, app.ComposePageForTest, app.DefaultAssociationForTest, app.DeliverMailForTest);
        var initialLittleWindows = app.LittleWindows();
        BrowserWindow? privateWindow = null;
        var deliveries = new List<(MailRoute Route, Tab? Source)>();
        app.DeliverMailForTest = (route, source) => deliveries.Add((route, source));
        app.ComposePageForTest = target => new Uri(origin + "/mail-compose" + target.Query);
        const string executable = @"W:\Test Programs\Search.exe";
        const string capabilities = @"Software\Clients\StartMenuInternet\SearchBrowser\Capabilities";
        const string associations = capabilities + @"\URLAssociations";
        var registry = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var launches = new List<string>();
        string? Read(string key, string name) => registry.GetValueOrDefault(key + "|" + name);
        app.RegistrationForTest = new(executable, Read, entry => registry[entry.Key + "|" + entry.Name] = entry.Value,
            uri =>
            {
                Check(Read(@"Software\RegisteredApplications", BrowserRegistration.ApplicationName) == capabilities &&
                    Read(associations, "http") == BrowserRegistration.Protocol &&
                    Read(associations, "https") == BrowserRegistration.Protocol &&
                    Read(associations, "mailto") == (launches.Count == 0 ? null : BrowserRegistration.MailProtocol),
                    "The requested capabilities are registered before opening Default apps.");
                launches.Add(uri);
            });
        try
        {
            prefs.OpenLinksInLittle = prefs.AsksSpaceForLinks = prefs.LinksFindTabs = prefs.PrivateTabsInSeparateWindow = false;
            prefs.NewTabPosition = NewTabPlacement.End;
            app.DefaultAssociationForTest = (scheme, field) => scheme != "mailto" ? null : field switch
            {
                DefaultBrowser.AssociationString.ProgId => "FixtureMail",
                DefaultBrowser.AssociationString.FriendlyAppName => "Fixture Mail",
                _ => null
            };
            ShowMailFixture(window);
            window.ShowSettingsCategory("General");
            await Idle(window, token);
            var settings = VisualChildren(window).OfType<WpfSettings>().Single();
            prefs.EmailLinks = Webmail.WindowsDefault;
            settings.Refresh();
            await Idle(window, token);
            Check(!HasName(mailSetting) && HasName("Make Search the default browser"),
                "General offers the default browser action and hides the email action while Your mail app is selected.");
            Check(registry.Count == 0 && launches.Count == 0, "Opening General never registers handlers.");
            ClickDefault("Make Search the default browser");
            window.ReturnFromDefaultAppsForTest();
            await Idle(window, token);
            Check(launches.Count == 1 && HasName("Make Search the default browser"),
                "Returning without a selection keeps Make default available.");
            var picker = VisualChildren(settings).OfType<Button>().Single(button =>
                AutomationProperties.GetName(button) == "Email links open in");
            picker.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, picker));
            await Idle(window, token);
            var gmail = picker.ContextMenu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "Gmail"));
            gmail.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, gmail));
            picker.ContextMenu.IsOpen = false;
            await Idle(window, token);
            Check(prefs.EmailLinks == Webmail.Gmail && HasName(mailSetting) &&
                HasName("Make Search the default email handler") &&
                VisualChildren(settings).OfType<TextBlock>().Any(label => label.Text == "Email links from other apps go to Fixture Mail now"),
                "Choosing Gmail offers registration and identifies the current Windows email app.");
            Check(launches.Count == 1 && Read(associations, "mailto") == null,
                "Selecting a webmail provider does not offer a Windows handler until requested.");
            ClickDefault("Make Search the default email handler");
            Check(launches.Count == 2 && launches.All(uri => uri == "ms-settings:defaultapps?registeredAppUser=Search%20Browser"),
                "Both actions open the per-user Default apps page for Search.");
            var handler = @"W:\Older Copy\Search.exe";
            var readsAfterPicker = 0;
            app.DefaultAssociationForTest = (scheme, field) =>
            {
                readsAfterPicker++;
                return field switch
                {
                    DefaultBrowser.AssociationString.ProgId => Read(associations, scheme),
                    DefaultBrowser.AssociationString.Executable => scheme == "http" ? executable : handler,
                    DefaultBrowser.AssociationString.FriendlyAppName => "Older Search",
                    _ => null
                };
            };
            window.ReturnFromDefaultAppsForTest();
            await Idle(window, token);
            Check(DefaultBrowser.PickMailApp, "Forwarded email cannot return to an older copy of Search.");
            Check(HasName("Make Search the default email handler") && HasName("Make Search the default browser"),
                "Another copy handling HTTPS and mail keeps both actions available.");
            Check(VisualChildren(window).OfType<TextBlock>()
                .Any(label => label.Text == "Email links from other apps go to Older Search now"),
                $"Returning from Default Apps shows the friendly name of the current email handler. Shell reads: {readsAfterPicker}.");
            handler = executable.ToUpperInvariant();
            window.ReturnFromDefaultAppsForTest();
            await Idle(window, token);
            Check(HasName("Search is the default email handler") && HasName("Search is the default browser") &&
                VisualChildren(window).OfType<TextBlock>().Any(label => label.Text == "Email links from other apps open here"),
                "Settings shows when Windows already sends email links to Search.");
            window.CloseSettings();

            app.OpenExternal(BrowserRegistration.LaunchTarget([BrowserRegistration.LaunchSwitch, mail])!);
            Check(deliveries.Count == 1 && deliveries[0].Source == null && window.Active is { Private: false } active &&
                IsCompose(active) && IsGmailDraft(deliveries[0].Route.Target),
                "An external mail activation opens a populated compose draft in the regular window.");

            var inline = window.OpenTab(origin + "/regular", isPrivate: true);
            var neighbor = window.OpenTab(origin + "/mail-neighbor", foreground: false);
            await ClickMail(window, inline, targetBlank: false);
            CheckBeside(inline, neighbor, "A click in a private tab opens one ordinary compose tab beside it.");
            var previousCompose = window.Active!;
            await ClickMail(window, inline, targetBlank: true);
            CheckBeside(inline, previousCompose, "A target-blank email link inserts one tab without leaving a blank popup.");
            previousCompose = window.Active!;
            await ClickMail(window, inline, targetBlank: false, embedded: true);
            CheckBeside(inline, previousCompose, "A click on an email link in a frame opens one draft beside the source.");

            prefs.PrivateTabsInSeparateWindow = true;
            privateWindow = app.OpenPrivateWindow(profile, origin + "/regular", focus: false, show: false);
            ShowMailFixture(privateWindow);
            var privateTab = privateWindow.Active!;
            var before = space.Tabs.Count;
            await ClickMail(privateWindow, privateTab, targetBlank: false);
            var regularDraft = window.Active!;
            Check(space.Tabs.Count == before + 1 && IsCompose(regularDraft) && !regularDraft.Private &&
                window.GetPage(regularDraft).RuntimeProfile == profile && window.CurrentSignInStore == profile &&
                privateWindow.SpaceRows.Single().Tabs.SequenceEqual([privateTab]) && privateTab.Url == origin + "/regular",
                "A private window opens the draft in the regular window with its signed-in store.");

            before = space.Tabs.Count;
            prefs.EmailLinks = Webmail.WindowsDefault;
            app.OpenExternal(mail);
            Check(deliveries[^1].Route.Delivery == MailDelivery.PickApp && space.Tabs.Count == before,
                "With Search still the default, an external link requests an app picker without opening a tab.");

            prefs.OpenLinksInLittle = true;
            prefs.EmailLinks = Webmail.Outlook;
            app.OpenExternal(mail);
            var little = app.LittleWindows().Except(initialLittleWindows).Single();
            Check(little.Active is { } preview && IsCompose(preview) && space.Tabs.Count == before &&
                deliveries[^1].Route.Target.Host == "outlook.live.com" && deliveries[^1].Source == null,
                "An external webmail draft follows the small-window preference.");
            window.ExecuteCommand("help.feedback");
            Check(space.Tabs.Count == before + 1 && window.Active is { } feedback && IsCompose(feedback) &&
                deliveries[^1].Route.Target.Query.Contains("hello%40searchbrowser.app", StringComparison.Ordinal) &&
                app.LittleWindows().Except(initialLittleWindows).SequenceEqual([little]),
                "Send Feedback opens a compose tab even with small windows enabled.");
        }
        finally
        {
            (app.RegistrationForTest, app.ComposePageForTest, app.DefaultAssociationForTest, app.DeliverMailForTest) = savedHandlers;
            foreach (var little in app.LittleWindows().Except(initialLittleWindows)) little.CloseRequested();
            privateWindow?.CloseRequested();
            window.CloseRequested();
            (prefs.OpenLinksInLittle, prefs.AsksSpaceForLinks, prefs.LinksFindTabs, prefs.PrivateTabsInSeparateWindow,
                prefs.NewTabPosition, prefs.SettingsPage, prefs.EmailLinks) = saved;
            await limit.CancelAsync();
            try { await serving; }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        }

        bool HasName(string name) => VisualChildren(window).OfType<FrameworkElement>()
            .Any(element => AutomationProperties.GetName(element) == name);

        void ClickDefault(string name)
        {
            var button = VisualChildren(window).OfType<Button>().Single(item => AutomationProperties.GetName(item) == name);
            Check(button.IsEnabled && button.IsVisible, name);
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, button));
        }

        bool IsCompose(Tab tab) => tab.Url.StartsWith(origin + "/mail-compose?", StringComparison.Ordinal);

        static bool IsGmailDraft(Uri uri) => uri.Host == "mail.google.com" &&
            Uri.UnescapeDataString(uri.Query).Contains(
                "to=a@example.com,user+tag@example.com&cc=c@example.com&su=Hi & bye&body=line 1\nline 2", StringComparison.Ordinal);

        void CheckBeside(Tab source, Tab after, string behavior)
        {
            var index = space.Tabs.IndexOf(source);
            Check(window.Active is { Private: false, OpenedFrom: null } compose && IsCompose(compose) &&
                space.Tabs[index + 1] == compose && space.Tabs[index + 2] == after &&
                source.Url == origin + "/regular" && deliveries[^1].Source == source &&
                IsGmailDraft(deliveries[^1].Route.Target) && app.LittleWindows().SequenceEqual(initialLittleWindows), behavior);
        }

        async Task ClickMail(BrowserWindow owner, Tab tab, bool targetBlank, bool embedded = false)
        {
            owner.Select(tab);
            var page = owner.GetPage(tab);
            await WaitFor(page, "/regular", token);
            var href = WebUtility.HtmlEncode(mail);
            var target = targetBlank ? "_blank" : "_self";
            var anchor = $"<a href=\"{href}\" target=\"{target}\" style=\"position:fixed;inset:0;display:block\">Write</a>";
            var content = embedded
                ? $"<iframe srcdoc=\"{WebUtility.HtmlEncode(anchor)}\" style=\"position:fixed;inset:0;border:0;width:100%;height:100%\"></iframe>"
                : anchor;
            await page.Execute($"document.body.innerHTML = {JsonSerializer.Serialize(content)}");
            if (embedded)
            {
                for (var attempt = 0; await page.Execute("Boolean(document.querySelector('iframe').contentDocument.querySelector('a'))") != "true"; attempt++)
                {
                    Check(attempt < 120, "The email fixture's frame loads its link.");
                    await Task.Delay(25, token);
                }
            }
            var before = deliveries.Count;
            foreach (var type in new[] { "mousePressed", "mouseReleased" })
                await page.Core!.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent",
                    JsonSerializer.Serialize(new { type, x = 25, y = 25, button = "left", clickCount = 1 })).WaitAsync(token);
            for (var attempt = 0; deliveries.Count == before && attempt < 120; attempt++)
                await Task.Delay(25, token);
            await Idle(owner, token);
            Check(deliveries.Count == before + 1, "A WebView2 email click delivers exactly one compose draft.");
        }
    }
}
