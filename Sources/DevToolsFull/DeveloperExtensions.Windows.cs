using System.Text.Json;
using System.Text;
using System.Windows.Automation;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace Search.Windows;

internal sealed partial class InspectorView
{
    private sealed record ExtensionTool(string Id, ExtensionEntry Entry, Uri Address)
    {
        public override string ToString() => Entry.Name;
    }

    private bool CanInspectWithExtensions => !dead && Target.CanUseInspector && !Target.Tab.Private &&
        inspectorOwner.ExtensionsAvailable && Target.Source is { Scheme: "https" or "http", UserInfo: "" };
    private readonly Dictionary<ExtensionEntry, string?> legacyTools = new(ReferenceEqualityComparer.Instance);
    private IEnumerable<ExtensionTool> AvailableTools()
    {
        var catalog = inspectorOwner.CurrentExtensions;
        foreach (var (id, entry) in catalog.ExtensionPages)
        {
            if (entry is not { Enabled: true, SiteAccess: { HasDevToolsPage: true, InvalidDevToolsPage: false } access }) continue;
            var path = access.DevToolsPage;
            // Earlier installs recorded only the presence of devtools_page.
            if (path == null && !legacyTools.TryGetValue(entry, out path))
                legacyTools[entry] = path = ExtensionSiteAccessView.Manifest(catalog, id, refresh: true)?.DevToolsPage;
            if (path != null && ExtensionSiteAccess.OwnToolsPage(path) && ExtensionEntry.Page(id, path) is { } address)
                yield return new ExtensionTool(id, entry, address);
        }
    }

    private bool HasExtensionTools => CanInspectWithExtensions && AvailableTools().Any();
    private DockPanel? extensionDrawer;
    private ComboBox? extensionSelector;
    private TextBlock? extensionStatus;
    private ExtensionPanelSession? extensionSession;

    private FrameworkElement BuildExtensionDrawer()
    {
        extensionDrawer = new DockPanel();
        var header = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(5, 2, 5, 2) };
        DockPanel.SetDock(header, Dock.Top);
        extensionDrawer.Children.Add(header);
        extensionSelector = new ComboBox { MaxWidth = 210, MinWidth = 100, VerticalAlignment = VerticalAlignment.Center };
        extensionSelector.SelectionChanged += (_, _) => CloseExtensionTools();
        header.Children.Add(extensionSelector);
        var open = Design.Button("Open", "Allow this extension to inspect and run code on this page", OpenExtensionTools);
        AutomationProperties.SetAutomationId(open, "WebInspectorOpenExtension");
        header.Children.Add(open);
        header.Children.Add(Design.Button("Stop", "Stop this extension panel", CloseExtensionTools));
        extensionStatus = new TextBlock { Margin = new Thickness(10), TextWrapping = TextWrapping.Wrap };
        DockPanel.SetDock(extensionStatus, Dock.Top);
        AutomationProperties.SetAutomationId(extensionStatus, "WebInspectorExtensionStatus");
        extensionDrawer.Children.Add(extensionStatus);
        RefreshExtensionPanels();
        return extensionDrawer;
    }

    internal void RefreshExtensionPanels()
    {
        if (!drawerTabs.TryGetValue(DrawerTab.Extensions, out var button)) return;
        var available = HasExtensionTools;
        button.Visibility = available ? Visibility.Visible : Visibility.Collapsed;
        if (extensionSession is { Current: false }) CloseExtensionTools();
        if (!available && drawerTab == DrawerTab.Extensions)
        {
            drawerTab = DrawerTab.Console;
            if (DrawerOpen) ShowDrawer(drawerTab, focus: false);
        }
        if (extensionSelector == null) return;
        ExtensionTool[] tools = available ? AvailableTools().OrderBy(tool => tool.Entry.Name).ToArray() : [];
        if (extensionSelector.Items.Count == tools.Length && tools.Select((tool, i) =>
            extensionSelector.Items[i] is ExtensionTool old && old.Id == tool.Id && ReferenceEquals(old.Entry, tool.Entry)).All(same => same)) return;
        var id = (extensionSelector.SelectedItem as ExtensionTool)?.Id;
        extensionSelector.ItemsSource = tools;
        extensionSelector.SelectedItem = tools.FirstOrDefault(tool => tool.Id == id) ?? tools.FirstOrDefault();
        CloseExtensionTools();
    }

    private void CloseExtensionTools()
    {
        var session = extensionSession;
        extensionSession = null;
        if (session != null)
        {
            extensionDrawer!.Children.Remove(session.Host);
            session.Dispose();
        }
        if (extensionStatus != null)
        {
            extensionStatus.Visibility = Visibility.Visible;
            extensionStatus.Text = "Opening a panel lets this extension read and run code on the current page until you stop it or navigate.";
        }
    }

    private async void OpenExtensionTools()
    {
        if (!CanInspectWithExtensions || extensionSelector?.SelectedItem is not ExtensionTool tool ||
            inspectedCore is not { } target || Target.Source is not { } source) return;
        CloseExtensionTools();
        extensionStatus!.Text = "Checking site access…";
        var session = extensionSession = new ExtensionPanelSession(this, tool, source, target);
        extensionDrawer!.Children.Add(session.Host);
        try { await session.Start(); }
        catch (Exception error) when (ExtensionPanelSession.Unavailable(error))
        {
            session.Fail("The extension panel could not start.");
        }
    }

    // One opt-in bridge per document. No global port, profile switching or page-side bindings.
    private sealed class ExtensionPanelSession(InspectorView view, ExtensionTool tool, Uri initialPage,
        CoreWebView2 target) : IDisposable
    {
        private readonly Uri address = tool.Address;
        private Uri page = initialPage;
        private readonly long document = view.Target.InspectorDocument;
        private readonly string profile = view.inspectorOwner.CurrentSignInStore;
        private readonly WebView2CompositionControl panel = new() { AllowExternalDrop = false };
        private readonly BrowserWindow.InspectorPermissionReader permission = new();
        private readonly StackPanel tabs = new() { Orientation = Orientation.Horizontal };
        private readonly string group = "SearchPanel-" + Guid.NewGuid().ToString("N");
        private string? globalId;
        private int selected = -1;
        private int pending;
        private bool disposed;
        private bool leaving;
        private string frameId = "", loaderId = "";
        private readonly List<DeveloperNetworkRequest> completed = [];
        private bool sendingNetwork;
        internal bool Listening { get; private set; }
        internal readonly DockPanel Host = new();
        internal bool Current => !disposed && !leaving && view.extensionSession == this && view.CurrentDocument(document) &&
            view.CanInspectWithExtensions && view.Target.Source == page && view.inspectedCore == target &&
            view.inspectorOwner.CurrentSignInStore == profile && tool.Entry.Enabled &&
            ReferenceEquals(view.inspectorOwner.CurrentExtensions.ExtensionPages.GetValueOrDefault(tool.Id), tool.Entry);

        internal static bool Unavailable(Exception error) => InspectorProtocol.Unavailable(error) ||
            error is TimeoutException or OperationCanceledException or NotSupportedException;

        internal void Fail(string reason)
        {
            if (view.extensionSession != this) return;
            view.CloseExtensionTools();
            view.extensionStatus!.Text = reason;
        }

        internal async Task Start()
        {
            var tabId = await view.inspectorOwner.PermittedExtensionTabId(tool.Id, page, target, permission);
            if (!Current || tabId == null)
            {
                Fail("This extension needs access to the site and an active browser tab.");
                return;
            }
            // Pin all future calls to this exact execution context. Navigation invalidates
            // the object even if the new page has the same URL or swaps renderer processes.
            var result = await InspectorProtocol.Call(target, "Runtime.evaluate",
                new { expression = "globalThis", objectGroup = group, userGesture = false });
            if (!Current) { _ = Release(); return; }
            globalId = result.GetProperty("result").GetProperty("objectId").GetString() ?? throw new InvalidOperationException();
            target.NavigationStarting += Navigating;
            var tree = await InspectorProtocol.Call(target, "Page.getFrameTree");
            if (!Current) return;
            var frame = tree.GetProperty("frameTree").GetProperty("frame");
            frameId = frame.GetProperty("id").GetString() ?? "";
            loaderId = frame.GetProperty("loaderId").GetString() ?? "";
            var choices = new ScrollViewer { Content = tabs, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = ScrollBarVisibility.Disabled };
            DockPanel.SetDock(choices, Dock.Top);
            Host.Children.Add(choices);
            Host.Children.Add(panel);
            panel.IsVisibleChanged += VisibilityChanged;
            AutomationProperties.SetAutomationId(panel, "WebInspectorExtensionHost");
            var environment = target.Environment;
            var options = environment.CreateCoreWebView2ControllerOptions();
            options.ProfileName = profile;
            await panel.EnsureCoreWebView2Async(environment, options);
            if (!Current) return;
            var core = panel.CoreWebView2;
            core.Settings.AreHostObjectsAllowed = false;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.AreDefaultScriptDialogsEnabled = false;
            core.ScriptDialogOpening += (_, _) => { };
            core.PermissionRequested += (_, args) =>
            {
                args.SavesInProfile = false;
                args.State = CoreWebView2PermissionState.Deny;
            };
            core.NewWindowRequested += (_, args) => args.Handled = true;
            core.DownloadStarting += (_, args) => args.Cancel = true;
            // A replacement extension document would have no registrations for the
            // panel IDs already held by the host. A fresh Open creates a new host.
            ulong? loading = null;
            core.NavigationStarting += (_, args) =>
            {
                if (!Current || args.Uri != address.AbsoluteUri || loading != null && loading != args.NavigationId)
                    args.Cancel = true;
                else loading = args.NavigationId;
            };
            core.FrameNavigationStarting += (_, args) => args.Cancel = !Current || args.Uri != "about:blank" &&
                (!Uri.TryCreate(args.Uri, UriKind.Absolute, out var child) || !ExtensionEntry.Owns(tool.Id, child) ||
                 !ExtensionSiteAccess.OwnToolsPage(child.PathAndQuery));
            core.WebMessageReceived += Receive;
            using var stream = typeof(InspectorView).Assembly.GetManifestResourceStream("Search.Windows.Assets.DeveloperExtensions.js")!;
            using var reader = new StreamReader(stream);
            var config = JsonSerializer.Serialize(new { id = tool.Id, tabId, address = address.AbsoluteUri,
                theme = view.paintedLook == Look.Light ? "default" : "dark" });
            await core.AddScriptToExecuteOnDocumentCreatedAsync("(" + reader.ReadToEnd() + ")(" + config + ");");
            if (!Current) return;
            view.extensionStatus!.Text = "Waiting for " + tool.Entry.Name + " to register a panel…";
            core.NavigationCompleted += (_, args) =>
            {
                if (!args.IsSuccess && Current && tabs.Children.Count == 0)
                    view.extensionStatus.Text = "The extension could not load its developer tools page.";
            };
            core.ProcessFailed += (_, _) => view.Dispatcher.InvokeAsync(() => Fail("The extension panel stopped. Open it again to retry."));
            core.Navigate(address.AbsoluteUri);
        }

        private void Navigating(object? sender, CoreWebView2NavigationStartingEventArgs args)
        {
            if (disposed || args.Cancel) return;
            leaving = true;
            view.Dispatcher.InvokeAsync(() => { if (!disposed) view.CloseExtensionTools(); });
        }

        internal void SelectionChanged(string selection) => Send(new { selection });

        private static JsonElement PanelLog(IEnumerable<DeveloperNetworkRequest> rows)
        {
            using var log = JsonDocument.Parse(DeveloperHar.Export(rows));
            return log.RootElement.GetProperty("log").Clone();
        }

        internal async void RequestFinished(DeveloperNetworkRequest row)
        {
            if (!Current || !Listening || completed.Count >= 128 ||
                row.PanelMetadata(page, frameId, loaderId) is not { } metadata) return;
            completed.Add(metadata);
            if (sendingNetwork) return;
            sendingNetwork = true;
            try
            {
                // Batch bursts so a page loading many assets doesn't trigger
                // a permission query or a WebView message for each response.
                await Task.Delay(50);
                if (!Current || !Listening) return;
                if (!await permission.Allowed())
                {
                    Fail("The extension no longer has access to this page.");
                    return;
                }
                if (Current && Listening) Send(new { finished = PanelLog(completed).GetProperty("entries") });
            }
            catch (Exception error) when (Unavailable(error)) { }
            finally
            {
                completed.Clear();
                sendingNetwork = false;
            }
        }

        // Only expose entries already present in the top frame's Sources list
        // and covered by the inspected origin. Never fetch the requested URL.
        private async Task ResourceRequest(string method, int request, JsonElement root)
        {
            var result = await InspectorProtocol.Call(target, "Page.getResourceTree");
            if (!Current) return;
            var frames = new List<SourceFrame>();
            var files = new List<SourceFile>();
            ReadSourceFrame(result.GetProperty("frameTree"), null, frames, files, includeChildren: false);
            var budget = 1024 * 1024;
            var origin = page.GetLeftPart(UriPartial.Authority);
            var allowed = new List<SourceFile>();
            foreach (var item in files)
            {
                if (!Uri.TryCreate(item.Url, UriKind.Absolute, out var resource) || resource.UserInfo.Length != 0 ||
                    resource.GetLeftPart(UriPartial.Authority) != origin) continue;
                budget -= Encoding.UTF8.GetByteCount(item.Url);
                if (budget < 0 || allowed.Count >= 1024) break;
                allowed.Add(item);
            }
            if (method == "resources")
            {
                Send(new { request, urls = allowed.Select(file => file.Url).ToArray() });
                return;
            }
            var url = root.GetProperty("url").GetString();
            var file = allowed.FirstOrDefault(entry => entry.Url == url) ?? throw new ArgumentException();
            if (method == "openResource")
            {
                var line = root.GetProperty("line").GetInt32();
                var column = root.GetProperty("column").GetInt32();
                if (line is < 0 or int.MaxValue || column is < 0 or int.MaxValue) throw new ArgumentException();
                view.ShowTool(InspectorTool.Sources);
                view.HideCopies();
                if (view.editingSnippet != null) view.CloseSnippet();
                await view.OpenAtLocation(file, line + 1, column + 1);
                if (view.selectedSource != file) throw new InvalidOperationException();
                Send(new { request });
                return;
            }
            var reply = await InspectorProtocol.Call(target, "Page.getResourceContent", new { frameId = file.FrameId, url });
            if (!Current || reply.GetProperty("content").GetString() is not { Length: <= 1048576 } content ||
                Encoding.UTF8.GetByteCount(content) > 1048576) throw new ArgumentException();
            var encoding = reply.GetProperty("base64Encoded").GetBoolean() ? "base64" : "";
            Send(new { request, content, encoding });
        }

        private async Task<JsonElement> Evaluate(string expression)
        {
            string? nodeId = null;
            try
            {
                var arguments = new List<object> { new { value = expression } };
                if (expression.Contains("$0", StringComparison.Ordinal) &&
                    view.elements.SelectedItem is TreeViewItem { Tag: InspectorNode node })
                {
                    var result = await InspectorProtocol.Call(target, "DOM.resolveNode",
                        new { backendNodeId = node.BackendId, objectGroup = group });
                    nodeId = result.GetProperty("object").GetProperty("objectId").GetString();
                    if (!Current || nodeId == null) throw new InvalidOperationException();
                    // CDP requires the node argument and the pinned global to
                    // belong to the same JS world. Never evaluate in a child frame.
                    arguments.Add(new { objectId = nodeId });
                }
                return await InspectorProtocol.Call(target, "Runtime.callFunctionOn", new
                {
                    objectId = globalId, userGesture = false, returnByValue = true, silent = true,
                    functionDeclaration = "function(source,$0) {const s=JSON.stringify(($0 ? eval(source) : (0,eval)(source)) ?? null); if(s?.length>1048576) throw Error('Result too large'); return s;}",
                    arguments
                }).WaitAsync(TimeSpan.FromSeconds(5));
            }
            finally
            {
                if (nodeId != null)
                {
                    try { await InspectorProtocol.Call(target, "Runtime.releaseObject", new { objectId = nodeId }); }
                    catch (Exception error) when (Unavailable(error)) { }
                }
            }
        }

        internal async void SameDocument(Uri next)
        {
            if (page.GetLeftPart(UriPartial.Authority) != next.GetLeftPart(UriPartial.Authority)) return;
            page = next;
            if (globalId == null || !Current) return;
            if (!await permission.Allowed()) Fail("The extension no longer has access to this page.");
            else if (ReferenceEquals(page, next)) Send(new { navigated = next.AbsoluteUri });
        }

        private void VisibilityChanged(object sender, DependencyPropertyChangedEventArgs args) => Select(selected);

        private void Select(int index)
        {
            if (!Current || index < 0 || index >= tabs.Children.Count) return;
            selected = index;
            for (var i = 0; i < tabs.Children.Count; i++) tabs.Children[i].Opacity = index == i ? 1 : .65;
            Send(new { show = panel.IsVisible ? index : -1 });
        }

        private void Send(object message)
        {
            try
            {
                if (Current && panel.CoreWebView2 is { } core && core.Source == address.AbsoluteUri)
                    core.PostWebMessageAsJson(JsonSerializer.Serialize(message));
            }
            catch (Exception error) when (Unavailable(error)) { }
        }

        private async void Receive(object? sender, CoreWebView2WebMessageReceivedEventArgs args)
        {
            int request = -1;
            try
            {
                if (!Current || args.Source != address.AbsoluteUri || panel.CoreWebView2?.Source != args.Source) return;
                var raw = args.WebMessageAsJson;
                if (raw.Length > 256 * 1024) return;
                using var data = JsonDocument.Parse(raw);
                var root = data.RootElement;
                request = root.GetProperty("request").GetInt32();
                var method = root.GetProperty("method").GetString();
                if (method == "create")
                {
                    var path = root.GetProperty("path").GetString() ?? "";
                    var index = tabs.Children.Count;
                    if (index >= 8 || !ExtensionSiteAccess.OwnToolsPage(path) || ExtensionEntry.Page(tool.Id, path) is not { } uri)
                        throw new ArgumentException();
                    var title = Address.Clean(root.GetProperty("title").GetString() ?? "");
                    if (title.Length == 0) title = "Panel";
                    var label = string.Concat(title.EnumerateRunes().Take(40));
                    var icon = root.GetProperty("icon").GetString();
                    var button = Design.Button(label, title, () => Select(index));
                    view.extensionStatus!.Visibility = Visibility.Collapsed;
                    tabs.Children.Add(button);
                    Send(new { request, index, url = uri.AbsoluteUri });
                    Select(selected < 0 ? index : selected);
                    if (!string.IsNullOrEmpty(icon) && view.inspectorOwner.CurrentExtensions.ExtensionFolders.GetValueOrDefault(tool.Id) is { } folder &&
                        await Task.Run(() => BrowserWindow.ReadExtensionArtwork(folder, icon, 32)) is { } artwork && Current)
                    {
                        var line = new StackPanel { Orientation = Orientation.Horizontal };
                        line.Children.Add(new Image { Source = artwork, Width = 14, Height = 14, Margin = new Thickness(0,0,5,0) });
                        line.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center });
                        button.Content = line;
                    }
                    return;
                }
                if (method == "show")
                {
                    var index = root.GetProperty("index").GetInt32();
                    if (index < 0 || index >= tabs.Children.Count) throw new ArgumentException();
                    Select(index);
                    Send(new { request });
                    return;
                }
                if (method == "listen")
                {
                    Listening = root.GetProperty("enabled").GetBoolean();
                    if (!Listening) completed.Clear();
                    Send(new { request });
                    return;
                }
                if (pending >= 4 || method is not ("eval" or "reload" or "resources" or "openResource" or "content" or "har"))
                    throw new ArgumentException();
                pending++;
                try
                {
                    if (!await permission.Allowed() || !Current)
                    {
                        Fail("The extension no longer has access to this page.");
                        return;
                    }
                    if (method == "har")
                    {
                        // Never include imported HAR, preserved logs for an earlier
                        // document, other origins or requests from embedded frames.
                        var rows = view.networkLog.Requests.Select(row => row.PanelMetadata(page, frameId, loaderId))
                            .OfType<DeveloperNetworkRequest>().TakeLast(128);
                        Send(new { request, log = PanelLog(rows) });
                        return;
                    }
                    if (method == "reload")
                    {
                        await InspectorProtocol.Call(target, "Page.reload", new { ignoreCache = root.GetProperty("ignoreCache").GetBoolean() });
                        Send(new { request });
                        return;
                    }
                    if (method != "eval")
                    {
                        await ResourceRequest(method, request, root);
                        return;
                    }
                    var expression = root.GetProperty("expression").GetString() ?? "";
                    if (Encoding.UTF8.GetByteCount(expression) > 131072) throw new ArgumentException();
                    var reply = await Evaluate(expression);
                    if (reply.TryGetProperty("exceptionDetails", out _) ||
                        !reply.GetProperty("result").TryGetProperty("value", out var value) ||
                        value.GetString() is not { Length: <= 1048576 } json || Encoding.UTF8.GetByteCount(json) > 1048576)
                        throw new ArgumentException();
                    Send(new { request, json });
                }
                finally { pending--; }
            }
            catch (Exception error) when (Unavailable(error) || error is FormatException)
            {
                if (request >= 0) Send(new { request, error = "Extension panel request failed." });
            }
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            permission.Dispose();
            panel.IsVisibleChanged -= VisibilityChanged;
            try { target.NavigationStarting -= Navigating; }
            catch (Exception error) when (Unavailable(error)) { }
            if (globalId != null) _ = Release();
            panel.Dispose();
        }

        private async Task Release()
        {
            try { await InspectorProtocol.Call(target, "Runtime.releaseObjectGroup", new { objectGroup = group }); }
            catch (Exception error) when (Unavailable(error)) { }
        }
    }

    internal void NotifyExtensionNavigation(Uri next) => extensionSession?.SameDocument(next);
}
