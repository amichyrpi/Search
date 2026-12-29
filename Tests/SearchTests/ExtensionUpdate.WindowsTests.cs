using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Windows.Automation;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private sealed class UpdateStoreFixture(string id) : HttpMessageHandler
    {
        internal int Checks, Downloads;
        internal byte[] Package = [];
        internal TaskCompletionSource<HttpResponseMessage>? Pending;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Check(request.RequestUri is { Scheme: "https", Host: "clients2.google.com" } &&
                request.RequestUri.Query.Contains(id), "The update asks the Store only about the fixture.");
            if (request.RequestUri!.Query.Contains("response=updatecheck"))
            {
                Checks++;
                if (Pending != null) return Pending.Task.WaitAsync(token);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent($"<gupdate><app appid='{id}'><updatecheck status='ok' version='2'/></app></gupdate>")
                });
            }
            Downloads++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Package) });
        }
    }

    private static async Task ExerciseExtensionUpdates(App app, CancellationToken token)
    {
        Check(app.IsTest && app.Runtime.UserDataFolder.Equals(Path.Combine(app.DataPath, "WebView2"),
            StringComparison.OrdinalIgnoreCase), "Extension updates require a disposable runtime.");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(45));
        token = limit.Token;
        using var signingKey = RSA.Create(2048);
        var publicKey = signingKey.ExportSubjectPublicKeyInfo();
        var identity = SHA256.HashData(publicKey)[..16];
        var id = string.Concat(identity.SelectMany(b => new[] { (char)('a' + (b >> 4)), (char)('a' + (b & 15)) }));
        var fixture = new UpdateStoreFixture(id);
        using var transport = new HttpClient(fixture);
        var space = new Workspace { Profile = "Profile-" + Guid.NewGuid().ToString("N") };
        var window = app.OpenWindow(new WindowSession { Spaces = [space], SpaceId = space.Id }, show: false);
        var saved = (app.ExtensionUpdateFixture, app.ReviewExtensionForTest, app.Prefs.SettingsPage);
        app.ExtensionUpdateFixture = transport;
        try
        {
            window.ShowActivated = window.ShowInTaskbar = false;
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            window.Left = window.Top = -30000;
            window.Show();
            var profile = await window.BrowserProfile().WaitAsync(token) ?? throw new InvalidOperationException("No test profile.");
            Check(profile.ProfileName.Equals(space.Profile, StringComparison.OrdinalIgnoreCase) &&
                !(await profile.GetBrowserExtensionsAsync()).Any(item => item.Id == id),
                "The isolated extension update profile must not already have this fixture.");
            var root = Path.Combine(app.DataPath, "Extensions");
            var catalog = window.CurrentExtensions;
            await InstallSignedPackage();
            var folder = catalog.ExtensionFolders[id];
            var original = (await profile.GetBrowserExtensionsAsync()).Single(item => item.Id == id);
            var entry = catalog.ExtensionPages[id];
            catalog.PinExtension(id, true);
            await CheckPopup("1");
            entry.Size = new PopupSize(321, 187);
            app.StartExtensionUpdates();
            var clock = app.ExtensionUpdateClock;
            app.StartExtensionUpdates();
            Check(fixture.Checks == 0 && clock is { IsEnabled: true } && clock.Interval == TimeSpan.FromHours(1) &&
                ReferenceEquals(clock, app.ExtensionUpdateClock), "One hourly timer checks only opted-in installations.");
            var pending = fixture.Pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var first = app.CheckExtensionUpdate(space.Profile, catalog, id, entry);
            await app.CheckExtensionUpdate(space.Profile, catalog, id, entry);
            Check(fixture.Checks == 1, "A pending request cannot be duplicated.");
            pending.SetException(new HttpRequestException("offline fixture"));
            await first.WaitAsync(token);
            Check(entry.Update is { Failures: 1, Checked: null, Retry: not null }, "A failed first check schedules a retry.");
            fixture.Pending = null;
            entry.Update!.Automatic = true;
            app.CheckAutomaticExtensions();
            Check(fixture.Checks == 1, "A scheduled retry cannot run early.");
            entry.Update.Retry = DateTimeOffset.UtcNow;
            app.CheckAutomaticExtensions();
            await Poll(() => entry.Update.Available == "2" ? entry : null, token, "The automatic retry was not scheduled.");
            app.CheckAutomaticExtensions();
            Check(fixture.Checks == 2 && fixture.Downloads == 0 && entry.Update is { Checked: not null, Retry: null, Failures: 0 },
                "A successful check resets backoff, leaves the update for review and avoids another request.");

            var prompts = 0;
            var approve = false;
            Action? duringReview = null;
            app.ReviewExtensionForTest = dialog =>
            {
                prompts++;
                var buttons = VisualChildren(dialog).OfType<Button>().ToList();
                var cancel = buttons.Single(button => AutomationProperties.GetName(button) == "Cancel");
                var confirm = buttons.Single(button => AutomationProperties.GetName(button) == "Update extension");
                Check(cancel.IsDefault && cancel.IsCancel && !confirm.IsDefault &&
                    VisualChildren(dialog).OfType<TextBlock>().Any(label => label.Text.Contains("history")),
                    "The review shows added API access and Return defaults to Cancel.");
                duringReview?.Invoke();
                var choice = approve ? confirm : cancel;
                choice.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, choice));
            };
            Task<string> Review() => window.ReviewExtensionUpdate(catalog, id, entry, () => true).WaitAsync(token);
            fixture.Package = Bundle("3");
            await Review();
            fixture.Package = Bundle("2");
            await window.ReviewExtensionUpdate(catalog, id, entry, () => false);
            Check(fixture.Downloads == 1, "A review cannot open after the owner has left Settings.");
            fixture.Package[^1] ^= 1;
            await Review();
            Check(prompts == 0 && fixture.Downloads == 2 && catalog.ExtensionFolders[id] == folder &&
                original.IsEnabled && entry.Update.Available == "2", "Unexpected versions and damaged signatures leave the original intact.");
            fixture.Package = Bundle("2");
            await original.EnableAsync(false);
            await Review();
            Check(!original.IsEnabled && fixture.Downloads == 2, "A disabled extension stays disabled.");
            await original.EnableAsync(true);
            await Review();
            Check(prompts == 1 && original.IsEnabled && catalog.ExtensionFolders[id] == folder && entry.Update.Available == "2",
                "Cancelling review keeps both the original and the pending update.");
            Check(Directory.EnumerateDirectories(root, id + "-*").Single() == folder,
                "A refused or mismatched update leaves no unregistered staging folders.");
            approve = true;
            var oldManifest = ExtensionStore.ReadManifest(folder);
            var oldScript = File.ReadAllText(Path.Combine(folder, "popup.js"));
            foreach (var failure in new[] { "missing", "missing", "locked target", "locked staging", "changed staging" })
            {
                FileStream? held = null;
                string? staged = null;
                duringReview = () =>
                {
                    staged = Directory.EnumerateDirectories(root, id + "-*").Single(path => path != folder);
                    var manifest = Path.Combine(staged, "manifest.json");
                    if (failure == "missing") Directory.Delete(staged, recursive: true);
                    else if (failure == "changed staging") File.AppendAllText(manifest, " ");
                    else
                    {
                        // Block reads during the final check, allowing cleanup of the rejected version.
                        var path = failure == "locked target" ? Path.Combine(folder, "manifest.json") : manifest;
                        held = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Delete);
                    }
                };
                try { await Review(); }
                finally { held?.Dispose(); duringReview = null; }
                Check(staged != null && !Directory.Exists(staged) && catalog.ExtensionFolders[id] == folder &&
                    ReferenceEquals(catalog.ExtensionPages[id], entry) && entry.Update.Available == "2" &&
                    ExtensionStore.ReadManifest(folder) == oldManifest && File.ReadAllText(Path.Combine(folder, "popup.js")) == oldScript &&
                    (await profile.GetBrowserExtensionsAsync()).Single(item => item.Id == id).IsEnabled,
                    $"A {failure} update must preserve the active package and allow retry.");
            }
            await CheckPopup("1");
            entry.Size = new PopupSize(321, 187);
            var beforeReview = (fixture.Downloads, Prompts: prompts);
            window.ShowSettingsCategory("Extensions");
            var review = await Poll(() => VisualChildren(window).OfType<Button>().FirstOrDefault(button =>
                AutomationProperties.GetAutomationId(button) == "ReviewExtensionUpdate-" + id), token, "Missing Review Update.");
            review.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, review));
            await Poll(() => fixture.Downloads == beforeReview.Downloads + 1 && !app.ExtensionInstalls.Contains((space.Profile, id)) ? window : null,
                token, "Review Update did not finish.");
            var current = catalog.ExtensionPages[id];
            Check(prompts == beforeReview.Prompts + 1 && current is { Version: "2", Enabled: true, Pinned: true, Update: { Automatic: true, Available: null } } &&
                current.Size == entry.Size && catalog.PinnedExtensionIds().Single() == id && catalog.ExtensionFolders[id] != folder &&
                (await profile.GetBrowserExtensionsAsync()).Single(item => item.Id == id).IsEnabled,
                "The reviewed update keeps identity, pin order, popup dimensions and automatic check preferences.");
            Check(ExtensionStore.ReadManifest(folder) == oldManifest && File.ReadAllText(Path.Combine(folder, "popup.js")) == oldScript,
                "A successful update leaves the original files intact for dormant profiles and backups.");
            window.CloseSettings();
            await CheckPopup("2");
            await (await profile.GetBrowserExtensionsAsync()).Single(item => item.Id == id).RemoveAsync();
            catalog.ForgetExtension(id);
            var removedFolder = catalog.ExtensionFolders[id];
            catalog.ExtensionFolders.Remove(id);
            var late = await profile.AddBrowserExtensionAsync(removedFolder).WaitAsync(token);
            Check(!await app.RegisterReplacement(catalog, id, current, late, removedFolder).WaitAsync(token) &&
                !catalog.ExtensionPages.ContainsKey(id) && !catalog.ExtensionFolders.ContainsKey(id) &&
                !(await profile.GetBrowserExtensionsAsync()).Any(item => item.Id == id),
                "A late load cannot restore a removed extension.");
            await ImportSignedPackage();
            await ExerciseUnpackedExtension(app, window, token);
            await ExerciseExtensionRulesAndPins(app, window, space, token);

            async Task ImportSignedPackage()
            {
                using var scratch = new BrowserImportFixtures();
                Directory.CreateDirectory(Path.Combine(scratch.Default, "Extensions"));
                File.WriteAllText(Path.Combine(scratch.Default, "Preferences"), $$$"""
                    {"extensions":{"settings":{"{{{id}}}":{"from_webstore":true} } } }
                    """);
                var browser = ImportBrowsers.InFolder("Fixture Chrome", scratch.Browser)!;
                Check(ImportBrowsers.ExtensionIds(browser.MostRecent).SequenceEqual([id]), "One eligible Store fixture.");
                var before = (app.ReviewExtensionForTest, window.TestBrowserImportSources);
                window.TestBrowserImportSources = () => [browser];
                fixture.Package = Bundle("1");
                Window? importer = null;
                try
                {
                    _ = window.Dispatcher.InvokeAsync(() => window.BringThingsOver(extensionsOnly: true));
                    importer = await Poll(() => app.Windows.OfType<Window>().FirstOrDefault(candidate =>
                        candidate.Owner == window && candidate.Title == "Bring things over"), token, "Missing extension import.");
                    var toggle = VisualChildren(importer).OfType<CheckBox>().Single();
                    var submit = VisualChildren(importer).OfType<Button>().Single(item =>
                        AutomationProperties.GetAutomationId(item) == "BringBrowserData");
                    while (!toggle.IsEnabled) await Task.Delay(20, token);
                    await Idle(importer, token);
                    void VerifySwitch(bool on, string phase)
                    {
                        var track = (Border)toggle.Template.FindName("Track", toggle);
                        var knob = (Border)toggle.Template.FindName("Knob", toggle);
                        var x = knob.TranslatePoint(new Point(), track).X;
                        var expected = on ? track.ActualWidth - knob.ActualWidth - 2 : 2;
                        Check(toggle.IsChecked == on && submit.IsEnabled == on && Math.Abs(x - expected) < .1,
                            $"Extension switch {phase}: checked={toggle.IsChecked}, submit={submit.IsEnabled}, thumb at {x}, expected {expected}.");
                    }
                    VerifySwitch(true, "when opened");
                    var peer = System.Windows.Automation.Peers.UIElementAutomationPeer.CreatePeerForElement(toggle)!;
                    var action = (System.Windows.Automation.Provider.IToggleProvider)peer;
                    action.Toggle();
                    await Task.Delay(600, token);
                    VerifySwitch(false, "after switching off");
                    action.Toggle();
                    await Task.Delay(600, token);
                    VerifySwitch(true, "after switching on");
                    var template = toggle.Template;
                    toggle.Template = null;
                    toggle.Template = template;
                    await Idle(importer, token);
                    VerifySwitch(true, "after the template is rebuilt");
                    importer.Close();
                    await Idle(window, token);
                    _ = window.Dispatcher.InvokeAsync(() => window.BringThingsOver());
                    importer = await Poll(() => app.Windows.OfType<Window>().FirstOrDefault(candidate =>
                        candidate.Owner == window && candidate.Title == "Bring things over"), token, "Missing browser import.");
                    var option = VisualChildren(importer).OfType<CheckBox>().Single(item =>
                        AutomationProperties.GetName(item) == "Extensions");
                    while (!option.IsEnabled) await Task.Delay(20, token);
                    foreach (var item in VisualChildren(importer).OfType<CheckBox>().ToList()) item.IsChecked = item == option;
                    var bring = VisualChildren(importer).OfType<Button>().Single(item =>
                        AutomationProperties.GetAutomationId(item) == "BringBrowserData");
                    var note = VisualChildren(importer).OfType<TextBlock>().Single(item =>
                        AutomationProperties.GetAutomationId(item) == "BrowserImportStatus");
                    foreach (var accept in new[] { false, true })
                    {
                        var reviews = 0;
                        app.ReviewExtensionForTest = prompt =>
                        {
                            reviews++;
                            var buttons = VisualChildren(prompt).OfType<Button>().ToList();
                            var cancel = buttons.Single(button => AutomationProperties.GetName(button) == "Cancel");
                            var add = buttons.Single(button => AutomationProperties.GetName(button) == "Add extension");
                            var text = VisualChildren(prompt).OfType<TextBlock>().Select(block => block.Text).ToArray();
                            Check(prompt.Owner == importer && cancel.IsDefault && cancel.IsCancel && !add.IsDefault &&
                                text.Any(line => line.Contains("Search update fixture")) && text.Any(line => line.Contains("storage")),
                                "The importer shows the signed extension's name and permissions and defaults to Cancel.");
                            var choice = accept ? add : cancel;
                            choice.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, choice));
                        };
                        Check(bring.IsEnabled, "An extension can be brought over without any other data.");
                        bring.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, bring));
                        while (!bring.IsEnabled) await Task.Delay(20, token);
                        Check(reviews == 1 && catalog.ExtensionPages.ContainsKey(id) == accept &&
                            (await profile.GetBrowserExtensionsAsync()).Any(item => item.Id == id) == accept &&
                            note.Text.Contains(accept ? "1 extension installed" : "0 extensions installed"),
                            $"Import should review once and install only on approval ({accept}, {reviews}). " + note.Text);
                    }
                    await (await profile.GetBrowserExtensionsAsync()).Single(item => item.Id == id).RemoveAsync();
                    catalog.ForgetExtension(id);
                    catalog.ExtensionFolders.Remove(id);
                }
                finally
                {
                    importer?.Close();
                    (app.ReviewExtensionForTest, window.TestBrowserImportSources) = before;
                }
            }

            async Task InstallSignedPackage()
            {
                var package = Bundle("1");
                var copies = new UpdateStoreFixture(id) { Package = package };
                using var store = new HttpClient(copies);
                var personal = app.Library("Default");
                var source = ChromeExtensionPackage.Verify(package, id).Unpack(root);
                personal.ExtensionFolders[id] = source;
                personal.ExtensionPages[id] = ExtensionEntry.Read("Search update fixture", ExtensionStore.ReadManifest(source));
                app.ExtensionUpdateFixture = store;
                try
                {
                    var item = window.PersonalExtensions().Single(value => value.Id == id);
                    var status = "";
                    Task<bool> Install(Func<string, bool> approve) =>
                        window.InstallFromPersonal(item, () => true, approve, message => status = message).WaitAsync(token);
                    Check(!await Install(_ =>
                    {
                        var staged = Directory.EnumerateDirectories(root, id + "-*").Single(path => path != source);
                        File.AppendAllText(Path.Combine(staged, "manifest.json"), " ");
                        return true;
                    }) && status.Contains("changed during review") && !catalog.ExtensionPages.ContainsKey(id) &&
                        Directory.EnumerateDirectories(root, id + "-*").Single() == source &&
                        !(await profile.GetBrowserExtensionsAsync()).Any(extension => extension.Id == id),
                        "A changed signed manifest invalidates approval and leaves only the source copy. " + status);
                    Check(await Install(question => question.Contains("Search update fixture")) &&
                        catalog.ExtensionPages[id].Version == "1" && catalog.ExtensionFolders[id] != source,
                        "A fresh review installs an independent signed copy. " + status);
                    var downloads = copies.Downloads;
                    await app.CheckExtensionUpdate("Default", personal, id, personal.ExtensionPages[id]).WaitAsync(token);
                    Check(copies.Checks == 1 && copies.Downloads == downloads &&
                        catalog.ExtensionPages[id] is { Version: "1", Update: { Available: "2", Automatic: false, Checked: null } } &&
                        !ReferenceEquals(catalog.ExtensionPages[id].Update, personal.ExtensionPages[id].Update),
                        "One check offers a linked copy the same review without downloading, enabling checks or installing.");
                    catalog.ExtensionPages[id].Update = null;
                    personal.ForgetExtension(id);
                    personal.ExtensionPages[id] = ExtensionEntry.Read("Search update fixture", ExtensionStore.ReadManifest(source));
                    personal.PinExtension(id, true);
                    app.ExtensionsChanged(personal);
                    Check(!catalog.ExtensionPages[id].Pinned, "Reinstalling the same ID does not inherit a previous copy link.");
                }
                finally
                {
                    app.ExtensionUpdateFixture = transport;
                    personal.ForgetExtension(id);
                    personal.ExtensionFolders.Remove(id);
                    ChromeExtensionPackage.RemoveInstall(root, source);
                }
            }

            async Task CheckPopup(string version)
            {
                await window.ShowExtension(id, side: false).WaitAsync(token);
                var core = await Poll(() => window.OpenExtensionPopup?.Control.CoreWebView2, token, "No extension popup.");
                for (var i = 0; i < 100; i++)
                {
                    var state = await core.ExecuteScriptAsync("document.body?.dataset.ready").WaitAsync(token);
                    if (state == $"\"{version}:kept\"") { window.RunShortcut(Key.Escape, ModifierKeys.None); return; }
                    await Task.Delay(30, token);
                }
                throw new InvalidOperationException("Version " + version + " must keep the original chrome.storage.local settings.");
            }
        }
        finally
        {
            (app.ExtensionUpdateFixture, app.ReviewExtensionForTest, app.Prefs.SettingsPage) = saved;
            window.CloseRequested();
        }

        byte[] Bundle(string version)
        {
            using var zip = new MemoryStream();
            using (var files = new ZipArchive(zip, ZipArchiveMode.Create, leaveOpen: true))
            {
                void Add(string name, string text)
                {
                    using var writer = new StreamWriter(files.CreateEntry(name).Open());
                    writer.Write(text);
                }
                var access = version == "1" ? """["storage"]""" : """["storage","history"]""";
                Add("manifest.json", $$"""
                    {"manifest_version":3,"name":"Search update fixture","version":"{{version}}",
                     "action":{"default_popup":"popup.html"},"permissions":{{access}}}
                    """);
                Add("popup.html", "<!doctype html><body><script src='popup.js'></script>");
                Add("popup.js", """
                    (async () => {
                      const version = chrome.runtime.getManifest().version;
                      if (version === '1') await chrome.storage.local.set({setting:'kept'});
                      const {setting} = await chrome.storage.local.get('setting');
                      document.body.dataset.ready = version + ':' + setting;
                    })();
                    """);
            }
            static byte[] Varint(int value) => value < 128 ? [(byte)value] : [(byte)(value | 128), .. Varint(value >> 7)];
            static byte[] Field(int n, byte[] value) => [.. Varint((n << 3) | 2), .. Varint(value.Length), .. value];
            var signed = Field(1, identity);
            var payload = zip.ToArray();
            byte[] data = [.. "CRX3 SignedData\0"u8, .. BitConverter.GetBytes(signed.Length), .. signed, .. payload];
            var signature = signingKey.SignData(data, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            byte[] header = [.. Field(2, [.. Field(1, publicKey), .. Field(2, signature)]), .. Field(10000, signed)];
            return [.. "Cr24"u8, .. BitConverter.GetBytes(3), .. BitConverter.GetBytes(header.Length), .. header, .. payload];
        }
    }
}
