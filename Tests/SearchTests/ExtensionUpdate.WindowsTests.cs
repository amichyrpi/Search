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
            var folder = ChromeExtensionPackage.Verify(Bundle("1"), id).Unpack(root);
            var original = await profile.AddBrowserExtensionAsync(folder).WaitAsync(token);
            var catalog = window.CurrentExtensions;
            app.RegisterExtension(catalog, original, folder);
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
            app.ReviewExtensionForTest = dialog =>
            {
                prompts++;
                var buttons = VisualChildren(dialog).OfType<Button>().ToList();
                var cancel = buttons.Single(button => AutomationProperties.GetName(button) == "Cancel");
                var confirm = buttons.Single(button => AutomationProperties.GetName(button) == "Update extension");
                Check(cancel.IsDefault && cancel.IsCancel && !confirm.IsDefault &&
                    VisualChildren(dialog).OfType<TextBlock>().Any(label => label.Text.Contains("history")),
                    "The review shows added API access and Return defaults to Cancel.");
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
            window.ShowSettingsCategory("Extensions");
            var review = await Poll(() => VisualChildren(window).OfType<Button>().FirstOrDefault(button =>
                AutomationProperties.GetAutomationId(button) == "ReviewExtensionUpdate-" + id), token, "Missing Review Update.");
            approve = true;
            review.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, review));
            await Poll(() => fixture.Downloads == 4 && !app.ExtensionInstalls.Contains((space.Profile, id)) ? window : null,
                token, "Review Update did not finish.");
            var current = catalog.ExtensionPages[id];
            Check(prompts == 2 && current is { Version: "2", Enabled: true, Pinned: true, Update: { Automatic: true, Available: null } } &&
                current.Size == entry.Size && catalog.PinnedExtensionIds().Single() == id && catalog.ExtensionFolders[id] != folder &&
                (await profile.GetBrowserExtensionsAsync()).Single(item => item.Id == id).IsEnabled,
                "The reviewed update keeps identity, pin order, popup dimensions and automatic check preferences.");
            window.CloseSettings();
            await CheckPopup("2");
            await (await profile.GetBrowserExtensionsAsync()).Single(item => item.Id == id).RemoveAsync();
            catalog.ForgetExtension(id);
            catalog.ExtensionFolders.Remove(id);
            await ExerciseUnpackedExtension(app, window, token);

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
