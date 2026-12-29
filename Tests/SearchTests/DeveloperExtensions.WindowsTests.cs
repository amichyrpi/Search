using System.Windows.Automation;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseInspectorExtensions(App app, string origin, CancellationToken token)
    {
        Check(app.IsTest, "Only run extension panels against disposable test data.");
        var prefs = app.Prefs;
        var saved = (prefs.EnableDeveloperTools, prefs.Welcomed, prefs.DeveloperToolsLite);
        prefs.EnableDeveloperTools = prefs.Welcomed = prefs.DeveloperToolsLite = true;
        var space = new Workspace { Profile = "Profile-" + Guid.NewGuid().ToString("N") };
        var fixture = Directory.CreateDirectory(Path.Combine(app.DataPath, "panel-" + Guid.NewGuid().ToString("N"))).FullName;
        File.WriteAllText(Path.Combine(fixture, "manifest.json"), """
            {"manifest_version":3,"name":"Search panel test","version":"1",
             "host_permissions":["http://127.0.0.1/*"],"devtools_page":"tools.html"}
            """);
        File.WriteAllText(Path.Combine(fixture, "tools.html"), "<script src='register.js'></script>");
        File.WriteAllText(Path.Combine(fixture, "panel.html"), "<p>Search panel</p>");
        File.WriteAllText(Path.Combine(fixture, "register.js"), """
            window.probe = 'register';
            (async () => {
                const { panels, inspectedWindow, network } = chrome.devtools;
                network.onNavigated.addListener(url => window.navigationProbe = url);
                let invalid = false;
                try { await panels.create('Invalid', '', 'https://example.invalid/tools.html'); } catch { invalid = true; }
                if (!invalid || !Number.isInteger(inspectedWindow.tabId)) throw Error('origin or tab');
                window.probe = 'create';
                panels.create('Test', '', 'panel.html', panel => {
                    window.firstPanel = panel;
                    window.probe = 'registered';
                    panel.onHidden.addListener(() => window.probe = 'hidden');
                    panel.onShown.addListener(win => {
                        window.probe = 'shown';
                        if (win.document.body.innerText.trim() !== 'Search panel') return;
                        win.chrome.devtools.inspectedWindow.eval('document.documentElement.dataset.inspectorTest', (value, error) => {
                            window.probe = error?.description || value || 'missing';
                        });
                    });
                });
            })().catch(error => window.probe = error.message);
            """);
        CoreWebView2BrowserExtension? native = null;
        var window = app.OpenWindow(new WindowSession { Width = 1080, Height = 720, SpaceId = space.Id, Spaces = [space] }, show: false);
        try
        {
            window.ShowActivated = false;
            window.Show();
            var tab = window.OpenTab(origin + "/devtools-script-search");
            var page = window.GetPage(tab);
            await WaitFor(page, "/devtools-script-search", token);
            native = await page.Core!.Profile.AddBrowserExtensionAsync(fixture).WaitAsync(token);
            app.RegisterExtension(window.CurrentExtensions, native, fixture);
            await page.Execute("document.documentElement.dataset.inspectorTest = 'panelB710'");
            window.ShowWebInspector(page);
            var view = page.Inspector!;
            T? Find<T>(string id) where T : FrameworkElement => VisualChildren(view).OfType<T>()
                .SingleOrDefault(element => AutomationProperties.GetAutomationId(element) == "WebInspector" + id);
            async Task Click(string id)
            {
                var button = Find<Button>(id);
                Check(button?.IsVisible == true, "Missing panel button " + id);
                button!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await Idle(window, token);
            }
            await Idle(window, token);
            if (!Find<DockPanel>("Drawer")!.IsVisible)
            {
                Check(view.TryInspectorKey(Key.Escape, ModifierKeys.None), "Open extension drawer.");
                await Idle(window, token);
            }
            await Click("Extensions");
            Check(Find<WebView2CompositionControl>("ExtensionHost") == null, "Extension DevTools require explicit activation.");
            await Click("OpenExtension");
            async Task AwaitProbe(string value, string probe = "window.probe")
            {
                string? result = null;
                for (var i = 0; i < 160; i++)
                {
                    await Task.Delay(60, token);
                    if (Find<WebView2CompositionControl>("ExtensionHost")?.CoreWebView2 is not { } core) continue;
                    result = await core.ExecuteScriptAsync(probe + " || location.href").WaitAsync(token);
                    if (result == "\"" + value + "\"") return;
                }
                throw new InvalidOperationException("Expected " + value + ", got " + result + " / " + Find<TextBlock>("ExtensionStatus")?.Text + " on " + page.Source);
            }
            await AwaitProbe("panelB710");
            await Click("Rendering");
            await AwaitProbe("hidden");
            await Click("Extensions");
            await AwaitProbe("panelB710");
            var bridge = Find<WebView2CompositionControl>("ExtensionHost")!.CoreWebView2;
            await bridge.ExecuteScriptAsync("""
                const { panels, inspectedWindow } = chrome.devtools;
                panels.elements.onSelectionChanged.addListener(() => {
                    inspectedWindow.eval('$0.tagName', (name, error) => window.elementProbe = error?.description || name);
                });
                panels.sources.onSelectionChanged.addListener(() => window.sourceProbe = 'selected');
                void 0
                """).WaitAsync(token);
            var paragraph = await InspectorProtocol.Call(page.Core, "Runtime.evaluate",
                new { expression = "document.querySelector('p')" });
            var node = await InspectorProtocol.Call(page.Core, "DOM.describeNode",
                new { objectId = paragraph.GetProperty("result").GetProperty("objectId").GetString() });
            await view.Reveal(node.GetProperty("node").GetProperty("backendNodeId").GetInt32());
            await AwaitProbe("P", "window.elementProbe");
            await bridge.ExecuteScriptAsync("""
                chrome.devtools.inspectedWindow.getResources(files => {
                    const doc = files.find(item => item.url.endsWith('/devtools-script-search'));
                    if (!doc) { window.resourceProbe = 'no document'; return; }
                    doc.getContent(async (text, encoding) => {
                        try {
                            if (encoding || !text.includes('Loopback fixture')) throw Error('content');
                            try {
                                await chrome.devtools.panels.openResource(doc.url + '-unlisted', 0);
                                window.resourceProbe = 'unlisted resource accepted';
                                return;
                            } catch { }
                            await chrome.devtools.panels.openResource(doc.url, 0, 4);
                            window.resourceProbe = 'opened';
                        } catch (error) { window.resourceProbe = error.message; }
                    });
                });
                void 0
                """).WaitAsync(token);
            await AwaitProbe("opened", "window.resourceProbe");
            await AwaitProbe("selected", "window.sourceProbe");
            await bridge.ExecuteScriptAsync("""
                const traffic = chrome.devtools.network;
                function finished(entry) {
                    if (!entry.request.url.includes('/inspector-next')) return;
                    window.trafficResult = entry.request.url;
                    traffic.onRequestFinished.removeListener(finished);
                }
                traffic.onRequestFinished.addListener(finished);
                traffic.getHAR(() => window.trafficReady = 'listening');
                void 0
                """).WaitAsync(token);
            await AwaitProbe("listening", "window.trafficReady");
            await page.Execute("""
                const subframe = document.createElement('iframe');
                subframe.src = '/inspector-next?frame=1';
                document.body.append(subframe);
                void fetch('/inspector-next?privateB710', {headers:{'X-Private': 'secretB710'}});
                """);
            await AwaitProbe(origin + "/inspector-next", "window.trafficResult");
            await bridge.ExecuteScriptAsync("""
                traffic.getHAR(log => {
                    const rows = log.entries.filter(entry => entry.request.url.endsWith('/inspector-next'));
                    window.logProbe = rows.length === 1 && rows[0].response.status === 200 &&
                        !JSON.stringify(log).includes('B710') && rows[0].request.headers.length === 0 &&
                        rows[0].response.headers.length === 0 ? 'sanitized' : 'unexpected log';
                });
                void 0
                """).WaitAsync(token);
            await AwaitProbe("sanitized", "window.logProbe");
            await bridge.ExecuteScriptAsync("""
                (async () => {
                    const { panels, inspectedWindow } = chrome.devtools;
                    if (await inspectedWindow.eval('21 * 2', {useContentScriptContext:false}) !== 42) return;
                    for (let i=1; i<8; i++) {
                        const next = await panels.create('Panel '+i, '', 'panel.html');
                        if (i===1) window.secondPanel = next;
                    }
                    try { await panels.create('Overflow', '', 'panel.html'); }
                    catch { await secondPanel.show(); }
                })();
                void 0
                """).WaitAsync(token);
            await AwaitProbe("hidden");
            await bridge.ExecuteScriptAsync("firstPanel.show();void 0").WaitAsync(token);
            await AwaitProbe("panelB710");
            await page.Execute("history.pushState(null, '', '?panel=sameDocumentB710#nav')");
            await AwaitProbe(origin + "/devtools-script-search?panel=sameDocumentB710#nav", "window.navigationProbe");
            await page.Execute("history.pushState(null, '', '#hashOnly')");
            await AwaitProbe(origin + "/devtools-script-search?panel=sameDocumentB710#hashOnly", "window.navigationProbe");
            page.Core.Navigate(origin + "/inspector-next");
            await WaitFor(page, "/inspector-next", token);
            Check(Find<WebView2CompositionControl>("ExtensionHost") == null, "A navigation must revoke the panel.");
            await page.Execute("document.documentElement.dataset.inspectorTest = 'panelReloaded'");
            await Click("OpenExtension");
            await AwaitProbe("panelReloaded");
            await native.EnableAsync(false).WaitAsync(token);
            window.CurrentExtensions.ExtensionPages[native.Id].Enabled = false;
            window.RefreshExtensionViews();
            await Idle(window, token);
            Check(Find<WebView2CompositionControl>("ExtensionHost") == null && Find<Button>("Extensions")?.IsVisible == false,
                "Disabling an extension removes its active panel and hides the empty drawer tab.");
        }
        finally
        {
            if (native != null)
            {
                window.CurrentExtensions.ExtensionPages.Remove(native.Id);
                window.CurrentExtensions.ExtensionFolders.Remove(native.Id);
                await native.RemoveAsync().WaitAsync(token);
            }
            if (!window.IsClosed) window.Close();
            (prefs.EnableDeveloperTools, prefs.Welcomed, prefs.DeveloperToolsLite) = saved;
        }
    }
}
