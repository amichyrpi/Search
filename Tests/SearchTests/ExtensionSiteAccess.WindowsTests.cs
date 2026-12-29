using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls.Primitives;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;

namespace Search.Windows;

internal static partial class SmokeTest
{
    internal static async Task ExerciseExtensionSiteAccess(App app, string origin, CancellationToken token)
    {
        Check(app.IsTest && new Uri(origin) is { Scheme: "http", IsLoopback: true },
            "Extension site access tests require an isolated profile and a loopback fixture.");

        const string name = "Search site access fixture";
        const string allowed = "/extension-site-allowed";
        const string excluded = "/extension-site-allowed-excluded";
        const string outside = "/extension-site-outside";
        const string marker = "document.documentElement.dataset.searchExtensionSiteAccess ?? null";
        var host = new Uri(origin).Host;
        var folder = Directory.CreateDirectory(Path.Combine(app.DataPath, "extension-site-access-" + Guid.NewGuid().ToString("N"))).FullName;
        File.WriteAllText(Path.Combine(folder, "manifest.json"), $$"""
            {
              "manifest_version": 3, "name": "{{name}}", "version": "1",
              "permissions": ["nativeMessaging", "activeTab"],
              "host_permissions": ["http://{{host}}{{allowed}}*"],
              "optional_host_permissions": ["http://localhost/*"],
              "content_scripts": [{"matches":["http://{{host}}{{allowed}}*"],
                                   "exclude_matches":["http://{{host}}{{excluded}}*"],
                                   "run_at":"document_start", "js":["site.js"]}]
            }
            """);
        File.WriteAllText(Path.Combine(folder, "site.js"), """
            document.addEventListener('DOMContentLoaded', () => {
                document.documentElement.dataset.searchExtensionSiteAccess = 'loaded';
            });
            """);

        var window = app.OpenWindow(new WindowSession { Width = 1080, Height = 720 });
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(45));
        var testToken = limit.Token;
        try
        {
            var profile = await window.BrowserProfile().WaitAsync(testToken) ?? throw new InvalidOperationException("Missing test profile.");
            var extension = await profile.AddBrowserExtensionAsync(folder).WaitAsync(testToken);
            var id = extension.Id;
            var library = window.Library;
            var accessId = "ExtensionSiteAccess-" + id;
            try
            {
                app.RegisterExtension(library, extension, folder);

                var matching = await Load(allowed);
                Check(await matching.Execute(marker) == "\"loaded\"", "WebView2 runs the declared content script on a matching page.");
                Check(await window.HasExtensionHostAccess(id, new Uri(origin + allowed)).WaitAsync(testToken) &&
                    !await window.HasExtensionHostAccess(id, new Uri("http://localhost/")).WaitAsync(testToken),
                    "The native permission query distinguishes a required loopback host from a declared optional site.");
                await ExerciseOptionalHost(profile, library);
                Check(await (await Load(excluded)).Execute(marker) == "null", "WebView2 enforces the content script's exclusion.");
                Check(await (await Load(outside)).Execute(marker) == "null", "WebView2 leaves unrelated pages untouched by the content script.");

                window.Select(matching.Tab);
                window.RunShortcut(Key.E, ModifierKeys.Control | ModifierKeys.Alt);
                Button? action;
                while ((action = VisualChildren(window).OfType<Button>().FirstOrDefault(button =>
                    button.IsVisible && AutomationProperties.GetName(button) == "Run " + name)) is null)
                    await Task.Delay(30, testToken);
                var menuItem = (action.Parent as FrameworkElement)?.ContextMenu?.Items.OfType<MenuItem>()
                    .SingleOrDefault(item => Equals(item.Header, ExtensionSiteAccessView.Title));
                Check(menuItem is not null, "The extension launcher offers site access and compatibility details.");
                menuItem!.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                var card = await WaitElement<StackPanel>("ExtensionSiteAccessCard");
                Check(Contains(card, "This page matches requested host access, a content script declaration."),
                    "The extension card describes why the current page matches the manifest.");

                var separate = app.Prefs.PrivateTabsInSeparateWindow;
                try
                {
                    app.Prefs.PrivateTabsInSeparateWindow = false;
                    (await WaitElement<Button>("ExtensionPrivatePage-" + id)).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    var copy = window.GetPage(window.Active!);
                    await WaitFor(copy, allowed, testToken);
                    Check(copy.Tab.Private && copy.Core!.Profile.IsInPrivateModeEnabled && copy.Source == matching.Source &&
                        await copy.Execute(marker) == "null" && await matching.Execute(marker) == "\"loaded\"" &&
                        (await profile.GetBrowserExtensionsAsync().WaitAsync(testToken)).Single(item => item.Id == id).IsEnabled,
                        "A private copy gets no content script while the regular tab and extension remain intact.");
                    window.ExecuteCommand("closeTab");
                    await Idle(window, testToken);
                }
                finally { app.Prefs.PrivateTabsInSeparateWindow = separate; }

                window.ShowSettingsCategory("Extensions");
                async Task<ContentControl> OpenAccess()
                {
                    var row = await WaitElement<Border>("ExtensionRow-" + id);
                    var more = await WaitElement<Button>("ExtensionMore-" + id);
                    Check(more.Width == 26 && Contains(row, "Version 1 · From"), "Installed extensions show the manifest version and source beside a compact menu.");
                    more.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    var menu = row.ContextMenu ?? throw new InvalidOperationException("Missing installed extension menu.");
                    Check(menu.IsOpen && menu.Items.OfType<MenuItem>().Any(item => Equals(item.Header, "Remove")),
                        "The installed extension menu offers removal.");
                    menu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, ExtensionSiteAccessView.Title))
                        .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                    return await WaitElement<ContentControl>(accessId);
                }
                async Task ToggleEnabled()
                {
                    var toggle = await WaitElement<CheckBox>("ExtensionEnabled-" + id);
                    var peer = UIElementAutomationPeer.CreatePeerForElement(toggle);
                    ((IToggleProvider)peer.GetPattern(PatternInterface.Toggle)).Toggle();
                }
                var details = await OpenAccess();
                await Idle(window, testToken);
                Check(Contains(details, "Enabled in this profile") &&
                    Contains(details, "http://" + host + allowed + "*") && Contains(details, "http://localhost/*") &&
                    Contains(details, "Excluded patterns") && Contains(details, "companion desktop app") &&
                    Contains(details, ExtensionSiteAccessView.ProfileControl) &&
                    Contains(details, "Required site access comes from the extension manifest") &&
                    Contains(details, "not editable site grants"),
                    "Extension settings presents manifest declarations and clearly explains that site grants are not editable in WebView2.");
                Check(!typeof(CoreWebView2BrowserExtension).GetMembers(
                        System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public)
                    .Any(member => member.Name.Contains("Permission", StringComparison.OrdinalIgnoreCase) ||
                                   member.Name.Contains("HostAccess", StringComparison.OrdinalIgnoreCase) ||
                                   member.Name.Contains("SiteAccess", StringComparison.OrdinalIgnoreCase)) &&
                    !VisualChildren(details).OfType<FrameworkElement>().Any(element =>
                        element is CheckBox or RadioButton or ComboBox or ButtonBase),
                    "No site grant editor is shown because WebView2 exposes no native per-site permission operation.");

                // Simulate another window disabling the same extension after
                // Settings has drawn its checked switch.
                await extension.EnableAsync(false).WaitAsync(testToken);
                Check((await WaitElement<CheckBox>("ExtensionEnabled-" + id)).IsChecked == true,
                    "The settings window still displays its earlier switch value.");
                await ToggleEnabled();
                while ((await profile.GetBrowserExtensionsAsync().WaitAsync(testToken)).Single(item => item.Id == id).IsEnabled ||
                       ReferenceEquals(Find<ContentControl>(accessId), details))
                    await Task.Delay(30, testToken);
                details = await OpenAccess();
                await Idle(window, testToken);
                Check(Contains(details, "Disabled in this profile"),
                    "Unchecking a stale switch keeps the extension disabled in the native profile.");

                Check(await (await Load(allowed + "-after-disable")).Execute(marker) == "null",
                    "A matching page receives no content script while the extension is disabled in this profile.");

                window.ShowSettingsCategory("Extensions");
                await ToggleEnabled();
                while (!(await profile.GetBrowserExtensionsAsync().WaitAsync(testToken)).Single(item => item.Id == id).IsEnabled)
                    await Task.Delay(30, testToken);
                Check(await (await Load(allowed + "-after-enable")).Execute(marker) == "\"loaded\"",
                    "WebView2 runs the declared content script again after the extension is enabled.");

                // Some WebView2 builds accept only website origins. Never grant
                // access in order to exercise the reset on a supported build.
                const CoreWebView2PermissionKind camera = CoreWebView2PermissionKind.Camera;
                var extensionOrigin = "chrome-extension://" + id;
                var websiteOrigin = "https://" + id;
                var acceptsOrigin = false;
                await profile.SetPermissionStateAsync(camera, websiteOrigin, CoreWebView2PermissionState.Deny).WaitAsync(testToken);
                try
                {
                    try
                    {
                        await profile.SetPermissionStateAsync(camera, extensionOrigin, CoreWebView2PermissionState.Deny).WaitAsync(testToken);
                        acceptsOrigin = true;
                    }
                    catch (ArgumentException) { }
                    window.RunShortcut(Key.E, ModifierKeys.Control | ModifierKeys.Alt);
                    (await WaitElement<Button>("ExtensionAccess-" + id)).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    card = await WaitElement<StackPanel>("ExtensionSiteAccessCard");
                    if (acceptsOrigin)
                    {
                        var reset = await WaitElement<Button>("ExtensionReset-" + id + "-Camera");
                        Check(Contains(card, "Camera · Denied"), "The extension's own camera decision appears separately from host access.");
                        reset.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        while (reset.IsVisible || (await profile.GetNonDefaultPermissionSettingsAsync().WaitAsync(testToken)).Any(setting =>
                            setting.PermissionKind == camera && setting.PermissionOrigin.TrimEnd('/') == extensionOrigin))
                            await Task.Delay(30, testToken);
                    }
                    await Idle(window, testToken);
                    Check((await profile.GetNonDefaultPermissionSettingsAsync().WaitAsync(testToken)).Any(setting =>
                        setting.PermissionKind == camera && setting.PermissionState == CoreWebView2PermissionState.Deny &&
                        setting.PermissionOrigin.TrimEnd('/') == websiteOrigin) && !Contains(card, "Camera · Denied"),
                        "A website with the same host as the extension keeps its own separate camera decision.");
                    (await WaitElement<Button>("ExtensionDisable-" + id)).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    while (library.ExtensionPages[id].Enabled) await Task.Delay(30, testToken);
                    Check(!(await profile.GetBrowserExtensionsAsync().WaitAsync(testToken)).Single(item => item.Id == id).IsEnabled &&
                        await (await Load(allowed + "-after-card-disable")).Execute(marker) == "null",
                        "The launcher disables the extension across the profile and subsequent matching pages stay untouched.");
                }
                finally
                {
                    await profile.SetPermissionStateAsync(camera, websiteOrigin, CoreWebView2PermissionState.Default);
                    if (acceptsOrigin)
                        await profile.SetPermissionStateAsync(camera, extensionOrigin, CoreWebView2PermissionState.Default);
                }
            }
            finally
            {
                await extension.RemoveAsync();
                library.ForgetExtension(id);
                app.ExtensionsChanged(library);
            }
        }
        finally
        {
            window.CloseRequested();
        }

        async Task<T> WaitElement<T>(string automationId) where T : FrameworkElement
        {
            T? element;
            while ((element = Find<T>(automationId)) is null) await Task.Delay(30, testToken);
            return element;
        }

        async Task ExerciseOptionalHost(CoreWebView2Profile profile, ExtensionCatalog library)
        {
            // Only a disposable unpacked extension, with two versions of its own
            // fixture manifest. The second version downgrades its loopback
            // permission to optional. No permission request or gesture is sent.
            var sample = Directory.CreateDirectory(Path.Combine(app.DataPath, "optional-site-" + Guid.NewGuid().ToString("N"))).FullName;
            var pattern = "http://" + host + "/*";
            void Version(bool optional) => File.WriteAllText(Path.Combine(sample, "manifest.json"),
                JsonSerializer.Serialize(new
                {
                    manifest_version = 3, name = "Optional site access fixture", version = optional ? "2" : "1",
                    permissions = new[] { "scripting", "tabs" },
                    action = new { default_popup = "test.html" },
                    host_permissions = optional ? new[] { "http://localhost/*" } : new[] { "http://localhost/*", pattern },
                    optional_host_permissions = optional ? new[] { pattern } : Array.Empty<string>()
                }));
            File.WriteAllText(Path.Combine(sample, "test.html"), "<!doctype html><title>Optional site fixture</title>");
            Version(false);
            var sampleExtension = await profile.AddBrowserExtensionAsync(sample).WaitAsync(testToken);
            var sampleId = sampleExtension.Id;
            try
            {
                app.RegisterExtension(library, sampleExtension, sample);
                Check(await window.HasExtensionHostAccess(sampleId, new Uri(origin)).WaitAsync(testToken),
                    "The disposable extension starts with access to the required loopback origin.");
                Version(true);
                sampleExtension = await profile.AddBrowserExtensionAsync(sample).WaitAsync(testToken);
                app.RegisterExtension(library, sampleExtension, sample);
                Check(sampleExtension.Id == sampleId && await window.HasExtensionHostAccess(sampleId, new Uri(origin)).WaitAsync(testToken),
                    "The upgraded fixture retains a previously allowed host as an optional grant.");
                await Probe("/extension-site-probe-before", true);
                var inspected = window.Active!;
                window.ShowSettingsCategory("Extensions");
                var row = await WaitElement<Border>("ExtensionRow-" + sampleId);
                (await WaitElement<Button>("ExtensionMore-" + sampleId)).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                row.ContextMenu!.Items.OfType<MenuItem>().Single(item => Equals(item.Header, ExtensionSiteAccessView.Title))
                    .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                var settingsAction = await WaitElement<Button>("RemoveOptionalSite-" + sampleId + "-" + pattern);
                Check(Find<Button>("RemoveOptionalSite-" + sampleId + "-http://localhost/*") == null,
                    "Settings exposes the optional grant and protects the required host.");
                window.Select(inspected);
                await Idle(window, testToken);
                window.ShowExtensionSiteAccess(sampleId);
                var button = await WaitElement<Button>("RemoveOptionalSite-" + sampleId + "-" + pattern);
                var grants = await WaitElement<StackPanel>("OptionalSiteGrants-" + sampleId);
                Check(button != settingsAction && Contains(grants, pattern) && Contains(grants, "without another prompt"),
                    "The current-page action names the exact grant and explains the limits of removal.");
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await Poll(() => !button.IsVisible ? grants : null, testToken, "The native permission operation completed.");
                Check(Contains(grants, "Removed optional access") &&
                    !await window.HasExtensionHostAccess(sampleId, new Uri(origin)).WaitAsync(testToken) &&
                    await window.HasExtensionHostAccess(sampleId, new Uri("http://localhost/")).WaitAsync(testToken),
                    "Revocation removes just the optional host and leaves the other required host intact.");
                (await WaitElement<Button>("OptionalSiteOptions-" + sampleId)).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await Poll(() => window.OpenExtensionPopup?.Control.CoreWebView2 is { } view &&
                    view.Source == "chrome-extension://" + sampleId + "/test.html" ? view : null,
                    testToken, "The restoration link opens the extension's own popup.");
                Check(!await window.HasExtensionHostAccess(sampleId, new Uri(origin)).WaitAsync(testToken),
                    "Opening the extension's popup does not restore access by itself.");
                window.RunShortcut(Key.Escape, ModifierKeys.None);
                await Probe("/extension-site-probe-after", false);
            }
            finally
            {
                await sampleExtension.RemoveAsync();
                library.ForgetExtension(sampleId);
                app.ExtensionsChanged(library);
            }

            async Task Probe(string path, bool permitted)
            {
                var target = await Load(path);
                var inspected = await window.PermittedExtensionTabId(sampleId, new Uri(origin + path), target.Core!).WaitAsync(testToken);
                Check(permitted ? inspected >= 0 : inspected == null,
                    "Only a live host grant can expose the native inspected tab ID on " + path + ".");
                await window.ShowExtension(sampleId, side: false).WaitAsync(testToken);
                var popup = await Poll(() => window.OpenExtensionPopup?.Control.CoreWebView2, testToken,
                    "The disposable extension opens its own popup.");
                await Poll(() => popup.Source == "chrome-extension://" + sampleId + "/test.html" ? popup : null,
                    testToken, "The extension popup navigated to the expected document.");
                var expression = $$"""
                    (async () => {
                      const tab = (await chrome.tabs.query({})).find(t => t.url === {{JsonSerializer.Serialize(origin + path)}});
                      if (!tab) return "missing";
                      try {
                        await chrome.scripting.executeScript({target:{tabId:tab.id},
                          func:() => document.documentElement.dataset.optionalSiteProbe = "injected"});
                        return "allowed";
                      } catch { return "refused"; }
                    })()
                    """;
                using var reply = JsonDocument.Parse(await popup.CallDevToolsProtocolMethodAsync("Runtime.evaluate",
                    JsonSerializer.Serialize(new { expression, awaitPromise = true, userGesture = false, returnByValue = true }))
                    .WaitAsync(testToken));
                var outcome = reply.RootElement.GetProperty("result").GetProperty("value").GetString();
                var marked = await target.Execute("document.documentElement.dataset.optionalSiteProbe === 'injected'");
                Check(outcome == (permitted ? "allowed" : "refused") && marked == (permitted ? "true" : "false"),
                    "A fresh page reflects native scripting permission " + path + " (" + outcome + ", " + marked + ").");
                window.RunShortcut(Key.Escape, ModifierKeys.None);
            }
        }

        T? Find<T>(string automationId) where T : FrameworkElement => VisualChildren(window).OfType<T>()
            .FirstOrDefault(element => element.IsVisible && AutomationProperties.GetAutomationId(element) == automationId);

        static bool Contains(DependencyObject scope, string text) => VisualChildren(scope).OfType<TextBlock>()
            .Any(block => block.Text.Contains(text, StringComparison.Ordinal));

        async Task<TabPage> Load(string path)
        {
            var page = window.GetPage(window.OpenTab(origin + path));
            await WaitFor(page, path, testToken);
            return page;
        }
    }
}
