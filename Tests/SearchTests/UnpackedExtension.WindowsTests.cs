using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Windows.Automation;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseUnpackedExtension(App app, BrowserWindow window, CancellationToken token)
    {
        var profile = await window.BrowserProfile().WaitAsync(token) ?? throw new InvalidOperationException("No profile.");
        var folder = Directory.CreateDirectory(Path.Combine(app.DataPath, "Unpacked café 東京")).FullName;
        var destination = Directory.CreateDirectory(Path.Combine(app.DataPath, "Extension downloads")).FullName;
        profile.DefaultDownloadFolderPath = destination;
        Check(Path.TrimEndingDirectorySeparator(profile.DefaultDownloadFolderPath) == destination,
            "The extension download fixture requires the disposable profile folder.");
        var manifest = Path.Combine(folder, "manifest.json");
        const string contents = """
            {"manifest_version":3,"name":"Download witness","version":"1",
             "action":{"default_popup":"popup.html"},"permissions":["downloads","storage"]}
            """;
        File.WriteAllText(manifest, contents);
        File.WriteAllText(Path.Combine(folder, "popup.html"), "<!doctype html><body>Ready</body>");
        var id = UnpackedExtension.PathId(folder);
        var status = "";
        var catalog = window.CurrentExtensions;
        Task<bool> Install(Func<string, bool> approve) => window.InstallUnpacked(folder, () => true,
            approve, message => status = message).WaitAsync(token);
        var reviewed = false;
        Check(!await Install(prompt =>
        {
            reviewed = prompt.Contains("Download witness") && prompt.Contains("downloads") && prompt.Contains(folder);
            return false;
        }) && reviewed && !catalog.ExtensionPages.ContainsKey(id), "Review shows the source, name and permissions. Cancel installs nothing.");
        try
        {
            await Install(_ => { File.WriteAllText(manifest, contents + " "); return true; });
            Check(false, "A changed manifest cannot install under a stale review.");
        }
        catch (InvalidDataException error) when (error.Message.Contains("changed during review")) { }
        File.WriteAllText(manifest, """
            {"manifest_version":3,"name":"Broken fixture","version":"1","key":"AQID",
             "permissions":["notARealPermission"],"background":{"service_worker":"missing.js"},
             "content_scripts":[{"matches":["https://fixture.invalid/*"],"js":["missing.js"]}]}
            """);
        try
        {
            await Install(_ => true);
            Check(false, "WebView2 must reject a missing content script.");
        }
        catch (InvalidDataException error) when (error.InnerException is { } native)
        {
            Check(error.Message.Contains("WebView2") && error.Message.Contains($"0x{native.HResult:X8}") &&
                !string.IsNullOrWhiteSpace(native.Message), "A native load failure retains its source, code and diagnostic.");
        }
        Check(!app.ExtensionInstalls.Contains((profile.ProfileName, id)) &&
            !Directory.EnumerateDirectories(Path.Combine(app.DataPath, "Unpacked"), id + "-*").Any() &&
            !catalog.ExtensionPages.Values.Any(item => item.UnpackedSource == folder) &&
            !(await profile.GetBrowserExtensionsAsync()).Any(item => item.Name == "Broken fixture"),
            "A rejected copy leaves no registration, staging directory or pending load.");
        File.WriteAllText(manifest, contents);
        Check(await Install(_ => true) && catalog.ExtensionFolders.GetValueOrDefault(id) == folder,
            "An ordinary unpacked folder keeps its native path ID. " + status);
        try
        {
            Check(!await Install(_ => throw new InvalidOperationException("A duplicate must not reach review.")),
                "Loading the same folder twice is refused.");
            await window.ShowExtension(id, side: false).WaitAsync(token);
            var core = await Poll(() => window.OpenExtensionPopup?.Control.CoreWebView2, token, "Missing download popup.");
            await Poll(() => core.Source?.StartsWith("chrome-extension://" + id + "/") == true ? core : null, token,
                "The popup is in the reviewed extension origin.");
            Check(await core.ExecuteScriptAsync("typeof chrome.downloads?.download") == "\"function\"",
                "The installed WebView2 runtime does not expose chrome.downloads.download.");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var serving = Serve(listener, timeout.Token, addressHistoryAndCard: true);
            var origin = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}";
            var oldPicker = app.Fetches.ChooseForTest;
            try
            {
                foreach (var (route, name, expected) in new[] {
                    ("/refused.html", "refused.html", "refused.html"),
                    ("/typed-redirect", "Invoices/march.html", "Invoices/march.html"),
                    ("/direct", "report.html", "report.html"), ("/ordinary.html", "", "ordinary.html") })
                {
                    var request = name == "" ? JsonSerializer.Serialize(new { url = origin + route, saveAs = false }) :
                        JsonSerializer.Serialize(new { url = origin + route, filename = name, saveAs = false });
                    var path = Path.Combine(destination, expected.Replace('/', Path.DirectorySeparatorChar));
                    var prompted = false;
                    app.Fetches.ChooseForTest = dialog =>
                    {
                        Check(!prompted && dialog.FileName == Path.GetFileName(path) &&
                            dialog.Title.Contains("Download witness") && dialog.Title.Contains(expected),
                            "The chooser names the extension and the proposed file and subfolder.");
                        prompted = true;
                        if (route == "/refused.html") return null;
                        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                        return path;
                    };
                    await core.ExecuteScriptAsync($$"""
                        window.result = '';
                        chrome.downloads.download({{request}}, id => {
                          if (chrome.runtime.lastError) window.result = chrome.runtime.lastError.message;
                          else {
                            const poll = () => chrome.downloads.search({id}, ([item]) => {
                              if (item?.state === 'complete') window.result = 'done:' + item.finalUrl;
                              else if (item?.state === 'interrupted') window.result = item.error;
                              else setTimeout(poll, 25);
                            });
                            poll();
                          }
                        });
                        """).WaitAsync(timeout.Token);
                    var result = "";
                    for (var i = 0; i < 90 && result == ""; i++)
                    {
                        await Task.Delay(30, timeout.Token);
                        result = JsonSerializer.Deserialize<string>(await core.ExecuteScriptAsync("window.result")) ?? "";
                    }
                    if (route == "/refused.html")
                    {
                        Check(prompted && result == "USER_CANCELED" && !File.Exists(path),
                            $"Declining an extension download must leave no file. Got {result}.");
                        continue;
                    }
                    var final = route == "/typed-redirect" ? "/typed-final" : route;
                    Check(prompted && result.StartsWith("done:") && result.EndsWith(final) &&
                        File.Exists(path) && File.ReadAllText(path).Contains("Local test page"),
                        $"Expected extension download {expected}, got {result} (prompted={prompted}) and {string.Join(", ", Directory.GetFiles(destination, "*", SearchOption.AllDirectories))}.");
                }
            }
            finally
            {
                app.Fetches.ChooseForTest = oldPicker;
                timeout.Cancel();
                try { await serving; }
                catch (OperationCanceledException) when (timeout.IsCancellationRequested) { }
            }
            await core.ExecuteScriptAsync("localStorage.setItem('reloadWitness', 'preserved')").WaitAsync(token);
            window.RunShortcut(Key.Escape, ModifierKeys.None);
            await ExerciseReload();
        }
        finally
        {
            window.RunShortcut(Key.Escape, ModifierKeys.None);
            await (await profile.GetBrowserExtensionsAsync()).Single(item => item.Id == id).RemoveAsync();
            catalog.ForgetExtension(id);
            catalog.ExtensionFolders.Remove(id);
        }

        File.WriteAllText(manifest, contents.Replace("\"version\":\"1\"", "\"version\":\"1\",\"key\":\"AQID\""));
        Check(await Install(prompt => prompt.Contains("copy")), "A keyed folder loads only as a reviewed local copy.");
        var (copiedId, copiedFolder) = catalog.ExtensionFolders.Single(pair =>
            Path.GetFileName(pair.Value).StartsWith(id + "-", StringComparison.Ordinal));
        try
        {
            Check(copiedId == UnpackedExtension.PathId(copiedFolder) &&
                catalog.ExtensionPages[copiedId].UnpackedSource == folder &&
                !window.CanReloadExtension(catalog, copiedId, catalog.ExtensionPages[copiedId]) &&
                !File.ReadAllText(Path.Combine(copiedFolder, "manifest.json")).Contains("AQID") &&
                File.ReadAllText(manifest).Contains("AQID"), "WebView2 sees the copy's path identity, and the source is unchanged.");
            Check(!await Install(_ => throw new InvalidOperationException("The same keyed source should be recognized.")),
                "A copied package cannot be added twice under different identities.");
        }
        finally
        {
            await (await profile.GetBrowserExtensionsAsync()).Single(item => item.Id == copiedId).RemoveAsync();
            catalog.ForgetExtension(copiedId);
            catalog.ExtensionFolders.Remove(copiedId);
            var other = app.Library("Default").ExtensionsFor("Default", "Separate fixture");
            other.ExtensionFolders[copiedId] = copiedFolder;
            try
            {
                await app.RemoveUnpackedCopy(copiedId, copiedFolder);
                Check(Directory.Exists(copiedFolder), "Another sign-in store still owns the code.");
            }
            finally { other.ExtensionFolders.Remove(copiedId); }
            await app.RemoveUnpackedCopy(copiedId, copiedFolder);
            Check(!Directory.Exists(copiedFolder) && File.Exists(manifest),
                "Only the private copy is removed when its last owner is gone.");
        }

        async Task ExerciseReload()
        {
            var before = app.ReviewExtensionForTest;
            var prompts = 0;
            var accept = false;
            app.ReviewExtensionForTest = dialog =>
            {
                prompts++;
                var buttons = VisualChildren(dialog).OfType<Button>().ToList();
                var cancel = buttons.Single(button => AutomationProperties.GetName(button) == "Cancel");
                var confirm = buttons.Single(button => AutomationProperties.GetName(button) == "Reload extension");
                Check(cancel.IsCancel && cancel.IsDefault && !confirm.IsDefault &&
                    VisualChildren(dialog).OfType<TextBlock>().Any(label => label.Text.Contains("history")),
                    "Reload identifies new permissions and defaults to Cancel.");
                var button = accept ? confirm : cancel;
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, button));
            };
            try
            {
                var original = catalog.ExtensionPages[id];
                catalog.PinExtension(id, true);
                original.Size = new PopupSize(309, 207);
                var active = (await profile.GetBrowserExtensionsAsync()).Single(item => item.Id == id);
                Task<string> Reload() => window.ReloadExtension(catalog, id, catalog.ExtensionPages[id], () => true).WaitAsync(token);
                await active.EnableAsync(false);
                await Reload();
                Check(!active.IsEnabled && prompts == 0 && ReferenceEquals(catalog.ExtensionPages[id], original),
                    "Reload must not re-enable a disabled extension.");
                await active.EnableAsync(true);
                // Deliver the native add after a second window has switched the extension off.
                // The old entry carries the completed switch even when WebView2 returns an enabled add.
                await active.EnableAsync(false);
                original.Enabled = false;
                var late = await profile.AddBrowserExtensionAsync(folder).WaitAsync(token);
                Check(late.IsEnabled && await app.RegisterReplacement(catalog, id, original, late, folder).WaitAsync(token) &&
                    !catalog.ExtensionPages[id].Enabled &&
                    !(await profile.GetBrowserExtensionsAsync()).Single(item => item.Id == id).IsEnabled,
                    "A late reload cannot switch a disabled extension back on.");
                await late.EnableAsync(true);
                var reenabled = catalog.ExtensionPages[id];
                reenabled.Enabled = true;
                var first = Reload();
                var second = Reload();
                Check((await second).Contains("already in progress"), "A second reload cannot start another native add.");
                var result = await first;
                Check(prompts == 0 && !ReferenceEquals(catalog.ExtensionPages[id], reenabled),
                    "An unchanged live extension reloads without a new permission prompt. " + result);
                Check((await profile.GetBrowserExtensionsAsync()).Single(item => item.Id == id).IsEnabled &&
                    catalog.ExtensionPages[id].Enabled, "Overlapping reloads leave exactly one enabled registration.");
                var current = catalog.ExtensionPages[id];
                File.WriteAllText(Path.Combine(folder, "new.html"), "<!doctype html><body>Changed</body>");
                var changed = contents.Replace("popup.html", "new.html").Replace("\"storage\"", "\"storage\",\"history\"")
                    .Replace("\"version\":\"1\"", "\"version\":\"2\"");
                File.WriteAllText(manifest, changed);
                result = await Reload();
                Check(prompts == 1 && ReferenceEquals(catalog.ExtensionPages[id], current),
                    "Declining a new permission keeps the old registration. " + result);

                window.ShowSettingsCategory("Extensions");
                var row = await Poll(() => VisualChildren(window).OfType<Border>().FirstOrDefault(item =>
                    AutomationProperties.GetAutomationId(item) == "ExtensionRow-" + id), token, "Missing reload row.");
                var more = VisualChildren(row).OfType<Button>().Single(item =>
                    AutomationProperties.GetAutomationId(item) == "ExtensionMore-" + id);
                more.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, more));
                var menu = row.ContextMenu ?? throw new InvalidOperationException("Missing extension context menu.");
                var reload = menu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "Reload"));
                menu.IsOpen = false;
                accept = true;
                reload.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                await Poll(() => !app.ExtensionInstalls.Contains((profile.ProfileName, id)) ? window : null,
                    token, "Reload didn't finish.");
                var updated = catalog.ExtensionPages[id];
                Check(prompts == 2 && updated is { Enabled: true, Pinned: true, Version: "2", Popup: "new.html" } &&
                    updated.Size == original.Size && updated.SiteAccess?.RequiredApis.Contains("history") == true,
                    "The Settings action refreshes the popup and permissions without losing pin or size.");
                window.CloseSettings();
                await window.ShowExtension(id, side: false).WaitAsync(token);
                var popup = await Poll(() => window.OpenExtensionPopup?.Control.CoreWebView2, token, "Missing new popup.");
                await Poll(() => popup.Source?.EndsWith("/new.html") == true ? popup : null, token, "Old popup after reload.");
                Check(await popup.ExecuteScriptAsync("localStorage.getItem('reloadWitness')") == "\"preserved\"",
                    "WebView2 kept the same extension origin and its local storage.");
            }
            finally { app.ReviewExtensionForTest = before; }
        }
    }
}
