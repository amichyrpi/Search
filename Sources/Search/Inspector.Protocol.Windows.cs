using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;

namespace Search.Windows;

internal sealed partial class TabPage
{
    internal InspectorView? Inspector { get; private set; }
    internal bool WebInspectorOpen => Inspector is not null;
    internal long InspectorDocument { get; private set; }
    internal bool CanInspect => !disposed && app.Prefs.EnableDeveloperTools && Core is { IsSuspended: false } &&
        Source is { Scheme: "http" or "https" or "file" };

    internal bool CanUseInspector => owner.CanInspectPage(this);
    internal DeveloperSnippets InspectorSnippets() => Tab.Private ? new() :
        app.Library(Profile).InspectorSnippets ??= new();

    internal void RememberInspectorSnippets()
    {
        if (!Tab.Private) app.Dirty();
    }

    internal void RememberInspectorZoom(double value)
    {
        if (Tab.Private) return;
        app.Prefs.InspectorZoom = value;
        app.Dirty();
    }

    internal void RememberInspectorToolOrder(IEnumerable<InspectorTool> order)
    {
        if (Tab.Private) return;
        app.Prefs.InspectorToolOrder = order.Select(tool => tool.ToString()).ToArray();
        app.Dirty();
    }

    internal string[] InspectorWatches => DeveloperDebugger.LoadWatches(app.Prefs, Tab.Private);
    internal bool GroupSourcesByAuthored
    {
        get => app.Prefs.GroupSourcesByAuthored;
        set
        {
            if (Tab.Private) return;
            app.Prefs.GroupSourcesByAuthored = value;
            app.Dirty();
        }
    }

    internal bool JavaScriptSourceMaps => app.Prefs.DeveloperJavaScriptSourceMaps;
    internal bool CSSSourceMaps => app.Prefs.DeveloperCSSSourceMaps;

    internal void RememberInspectorSourceMaps(bool javascript, bool enabled)
    {
        if (Tab.Private) return;
        if (javascript) app.Prefs.DeveloperJavaScriptSourceMaps = enabled;
        else app.Prefs.DeveloperCSSSourceMaps = enabled;
        app.Dirty();
        app.RefreshWebInspectors();
    }

    internal void RememberInspectorWatches(IEnumerable<string> expressions)
    {
        if (Tab.Private) return;
        app.Prefs.InspectorWatches = expressions.ToArray();
        app.Dirty();
    }

    internal void RememberInspectorDock(InspectorDock placement, double? extent = null)
    {
        if (Tab.Private) return;
        app.Prefs.DeveloperDock = placement;
        if (extent is double requested)
        {
            if (placement == InspectorDock.Bottom) app.Prefs.DeveloperDockHeight = requested;
            else app.Prefs.DeveloperDockWidth = requested;
        }
        app.Dirty();
    }

    internal InspectorView? OpenWebInspector()
    {
        if (!CanInspect || Core is not { } core) return null;
        if (Inspector is not null) return Inspector;
        Inspector = new InspectorView(owner, this, app.Prefs);
        Inspector.StartProtocol(core);
        return Inspector;
    }

    internal void ReleaseWebInspector()
    {
        if (Inspector is not { } inspector) return;
        Inspector = null;
        ReleaseDeveloperLite();
        owner.ForgetWebInspector(inspector);
        inspector.CloseProtocol();
    }

    // WebView2 can give us new managed wrappers on each MenuItems read.
    // Finding by object identity can return -1 and abort later menu handlers.
    internal static int PageMenuIndex(IList<CoreWebView2ContextMenuItem> items, string name)
    {
        for (var index = 0; index < items.Count; index++)
            if (items[index].Name == name) return index;
        return -1;
    }

    internal void HookWebInspector(CoreWebView2 core)
    {
        core.ContextMenuRequested += (_, args) =>
        {
            if (args.Handled) return;
            var items = args.MenuItems;
            var index = PageMenuIndex(items, "inspectElement");
            if (!CanUseInspector)
            {
                if (index >= 0) items.RemoveAt(index);
                return;
            }
            var entry = core.Environment.CreateContextMenuItem("Inspect Element", null, CoreWebView2ContextMenuItemKind.Command);
            var location = args.Location;
            var document = InspectorDocument;
            var scale = VisualTreeHelper.GetDpi(control);
            var zoom = control.ZoomFactor;
            var x = (int)Math.Round(location.X / (scale.DpiScaleX * zoom));
            var y = (int)Math.Round(location.Y / (scale.DpiScaleY * zoom));
            entry.CustomItemSelected += (_, _) => owner.Dispatcher.BeginInvoke(
                () => owner.InspectWebElement(this, document, x, y));
            if (index >= 0) items.RemoveAt(index);
            items.Insert(index >= 0 ? index : items.Count, entry);
        };
        core.SourceChanged += (_, args) =>
        {
            if (disposed) return;
            if (!SupportsDeveloperLite) ReleaseDeveloperLite();
            Inspector?.Recorder.SourceChanged(args.IsNewDocument);
            if (!args.IsNewDocument && Source is { Scheme: "http" or "https" } next)
                Inspector?.NotifyExtensionNavigation(next);
            Inspector?.UpdateLiteAvailability();
            if (!args.IsNewDocument) return;
            InspectorDocument++;
            if (CanInspect) Inspector?.ResetDocument();
            else ReleaseWebInspector();
        };
        core.DOMContentLoaded += (_, _) =>
        {
            if (Inspector is not { } inspector) return;
            inspector.Recorder.DocumentReady();
            _ = inspector.RefreshElements();
        };
        core.NavigationCompleted += (_, _) => Inspector?.PerformanceLoaded();
        core.ProcessFailed += (_, args) =>
        {
            if (args.ProcessFailedKind is CoreWebView2ProcessFailedKind.RenderProcessExited or CoreWebView2ProcessFailedKind.BrowserProcessExited)
            {
                InspectorDocument++;
                ReleaseWebInspector();
            }
        };
    }

    internal async Task<int?> InspectorNodeAt(int x, int y)
    {
        if (!CanUseInspector || Core is not { } core) return null;
        try
        {
            var node = await InspectorProtocol.Call(core, "DOM.getNodeForLocation", new { x, y });
            return node.TryGetProperty("backendNodeId", out var id) ? id.GetInt32() : null;
        }
        catch (Exception error) when (InspectorProtocol.Unavailable(error)) { return null; }
    }
}

internal static class InspectorProtocol
{
    internal static async Task<JsonElement> Call(CoreWebView2 core, string method, object? arguments = null)
    {
        using var result = JsonDocument.Parse(await core.CallDevToolsProtocolMethodAsync(method,
            arguments is null ? "{}" : JsonSerializer.Serialize(arguments)));
        return result.RootElement.Clone();
    }

    internal static bool Unavailable(Exception error) =>
        error is InvalidOperationException or ArgumentException or COMException or JsonException or NotImplementedException or KeyNotFoundException;
}

internal sealed record InspectorNode(int BackendId, int ChildCount, string Title, IReadOnlyList<InspectorNode> Children,
    bool UnknownRole = false)
{
    internal bool IsElement => Title.StartsWith('<') && !Title.StartsWith("<!", StringComparison.Ordinal);

    internal static InspectorNode Read(JsonElement node, bool showUserAgentShadow)
    {
        var title = node.GetProperty("nodeName").GetString() ?? "";
        var value = node.GetProperty("nodeValue").GetString() ?? "";
        var unknownRole = false;
        if (node.TryGetProperty("shadowRootType", out var shadow)) title = $"#shadow-root ({shadow.GetString()})";
        var nodeType = node.GetProperty("nodeType").GetInt32();
        if (nodeType == 1)
        {
            var attributes = node.TryGetProperty("attributes", out var pairs) ? pairs : default;
            var parts = new List<string>();
            if (attributes.ValueKind == JsonValueKind.Array)
                for (var index = 0; index + 1 < attributes.GetArrayLength(); index += 2)
                {
                    var name = attributes[index].GetString();
                    var attribute = attributes[index + 1].GetString() ?? "";
                    if (name == "role") unknownRole = DeveloperStyle.UnknownRole(attribute);
                    if (index < 8) parts.Add($" {name}=\"{Short(attribute)}\"");
                }
            title = "<" + title.ToLowerInvariant() + string.Concat(parts) + ">";
        }
        else if (nodeType == 10) title = $"<!DOCTYPE {title}>";
        else if (value.Length != 0) title += " " + Short(value.Trim());
        var children = new List<InspectorNode>();
        // A depth-limited host must still expand to show its light DOM children.
        if (node.TryGetProperty("shadowRoots", out var roots) &&
            (node.TryGetProperty("children", out _) || !node.TryGetProperty("childNodeCount", out var length) || length.GetInt32() == 0))
            foreach (var root in roots.EnumerateArray())
            {
                var type = root.GetProperty("shadowRootType").GetString();
                if (type == "open" || showUserAgentShadow && type == "user-agent")
                    children.Add(Read(root, showUserAgentShadow));
            }
        if (node.TryGetProperty("children", out var descendants))
            children.AddRange(descendants.EnumerateArray().Take(250).Select(child => Read(child, showUserAgentShadow)));
        return new(node.GetProperty("backendNodeId").GetInt32(),
            node.TryGetProperty("childNodeCount", out var count) ? count.GetInt32() : children.Count,
            title, children, unknownRole);
    }

    private static string Short(string value) => value.Length > 90 ? value[..90] + "…" : value;
}

internal sealed partial class InspectorView
{
    private readonly Dictionary<string, string> workerStarts = [];
    private CoreWebView2? inspectedCore;
    private readonly List<(CoreWebView2DevToolsProtocolEventReceiver Receiver,
        EventHandler<CoreWebView2DevToolsProtocolEventReceivedEventArgs> Handler)> subscriptions = [];
    private bool dead;
    private bool wantsPicker;
    private bool overlayPicking;
    private Task? pickerOperation;
    private int elementsRevision;
    private int revealRevision;
    private int detailsRevision;
    private TreeViewItem? revealed;
    internal bool PickingElement => overlayPicking;

    internal void StartProtocol(CoreWebView2 core)
    {
        inspectedCore = core;
        ObserveDiagnostics(core);
        Subscribe("Target.attachedToTarget", message =>
        {
            // Use this view's existing auto-attach notifications. Browser-wide
            // enumeration would disclose unrelated tabs and profiles.
            var target = message.GetProperty("targetInfo");
            if (target.GetProperty("type").GetString() != "worker" ||
                target.GetProperty("targetId").GetString() is not { } id) return;
            if (workerStarts.Count >= 100) workerStarts.Remove(workerStarts.Keys.First());
            var url = target.GetProperty("url").GetString() ?? "";
            workerStarts[id] = url.Length > 4096 ? url[..4096] : url;
        });
        Subscribe("Runtime.consoleAPICalled", message =>
        {
            var type = message.GetProperty("type").GetString();
            if (type == "clear") { messages.Clear(); return; }
            var args = message.GetProperty("args");
            var arguments = args.EnumerateArray().Select(DeveloperConsoleObjects.Describe);
            AddMessage($"[{type}] {string.Join(" ", arguments)}", stamp: ConsoleTimestamp(message),
                repeatScope: ConsoleRepeatScope(type, message, args));
        });
        Subscribe("Runtime.exceptionThrown", message =>
            AddMessage("Error: " + DeveloperConsoleObjects.ExceptionText(message.GetProperty("exceptionDetails"))));
        Subscribe("Log.entryAdded", ReadBrowserLog);
        foreach (var name in DeveloperNetworkLog.Events)
            Subscribe(name, message =>
            {
                ReadConsoleRequest(name, message);
                performanceCapture?.OnNetworkEvent(name, message);
                if (!recordNetwork || !networkLog.Apply(name, message)) return;
                RefreshNetworkSoon();
                if (name == "Network.loadingFinished" && extensionSession is { Listening: true } session &&
                    message.GetProperty("requestId").GetString() is { } id && networkLog.Finished(id) is { } row)
                    session.RequestFinished(row);
            });
        Subscribe("Page.domContentEventFired", message =>
        {
            if (!recordNetwork) return;
            domMark = message.GetProperty("timestamp").GetDouble();
            RefreshNetworkSoon();
        });
        Subscribe("Page.loadEventFired", message =>
        {
            if (!recordNetwork) return;
            loadMark = message.GetProperty("timestamp").GetDouble();
            RefreshNetworkSoon();
        });
        Subscribe("Page.frameDetached", _ => RefreshNetworkFrames());
        Subscribe("Page.frameNavigated", message =>
        {
            RefreshNetworkFrames();
            if (!recordNetwork) return;
            if (!message.TryGetProperty("frame", out var frame) || frame.TryGetProperty("parentId", out _) ||
                !frame.TryGetProperty("loaderId", out var id) || id.GetString() is not { Length: > 0 } loader) return;
            // The new document request can arrive before this commit event.
            if (!preserveNetwork) networkLog.KeepDocument(loader);
            ResetNetworkRange();
            RenderNetwork();
        });
        Subscribe("Overlay.inspectNodeRequested", message =>
        {
            if (!wantsPicker || !Target.CanUseInspector ||
                !message.TryGetProperty("backendNodeId", out var node)) return;
            CancelPick();
            _ = Reveal(node.GetInt32());
        });
        Subscribe("Overlay.inspectModeCanceled", _ => CancelPick());
        StartSources();
        _ = EnableConsole();
        _ = EnableBrowserLog(core);
        _ = EnableNetwork(core);
        _ = EnableNavigationEvents(core);
        _ = RefreshElements();
    }

    private void Subscribe(string name, Action<JsonElement> receive)
    {
        if (inspectedCore is not { } core) return;
        try
        {
            var receiver = core.GetDevToolsProtocolEventReceiver(name);
            void Handler(object? sender, CoreWebView2DevToolsProtocolEventReceivedEventArgs args)
            {
                if (dead) return;
                try
                {
                    using var message = JsonDocument.Parse(args.ParameterObjectAsJson);
                    receive(message.RootElement);
                }
                catch (Exception error) when (InspectorProtocol.Unavailable(error)) { }
            }
            receiver.DevToolsProtocolEventReceived += Handler;
            subscriptions.Add((receiver, Handler));
        }
        catch (Exception error) when (InspectorProtocol.Unavailable(error)) { }
    }

    private async Task EnableConsole()
    {
        if (inspectedCore is not { } core) return;
        try
        {
            await InspectorProtocol.Call(core, "Runtime.enable");
            if (inspectorOwner.Prefs.InspectorCustomFormatters)
                await ChangeCustomFormatters(true, remember: false);
        }
        catch (Exception error) when (InspectorProtocol.Unavailable(error))
        {
            if (!dead) AddMessage("Console messages are unavailable for this page.");
        }
    }

    private async Task EnableNetwork(CoreWebView2 core, bool closing = false)
    {
        // GetContentAsync needs WebView2 to retain the response until its
        // stream is available. Match the two pending script slots in Sources.
        // On close restore the page's metadata-only HTTPS fallback observer.
        object options = closing ? new { maxPostDataSize = 0, maxTotalBufferSize = 0, maxResourceBufferSize = 0 }
            : sourceResponseCore != null ? new
            {
                maxPostDataSize = 0,
                maxTotalBufferSize = 2 * DeveloperSourcesGrouping.MapByteLimit,
                maxResourceBufferSize = DeveloperSourcesGrouping.MapByteLimit
            }
            : new { maxPostDataSize = 0 };
        if (!await Target.ApplyInspectorProtocolSetting(this, core, "Network.enable", options, closing) && !dead)
        {
            networkUnavailable = true;
            ShowNetworkDetails();
        }
    }

    private static async Task EnableNavigationEvents(CoreWebView2 core)
    {
        try { await InspectorProtocol.Call(core, "Page.enable"); }
        catch (Exception error) when (InspectorProtocol.Unavailable(error)) { }
    }

    internal void CloseProtocol()
    {
        ClearDOMHover();
        CancelConsolePreview();
        StopOverrides();
        CloseDiagnostics();
        ClosePerformance();
        CloseRendering();
        CloseConditions();
        CloseExtensionTools();
        CloseBlocking();
        CancelPick();
        CloseDebugger();
        ReleaseNetworkCache();
        dead = true;
        CloseSourceResponses();
        areaCapture?.Cancel();
        screenshotStop.Cancel();
        ClearCSSOverview();
        sourceRefresh.Stop();
        Recorder.Close();
        foreach (var (receiver, handler) in subscriptions)
        {
            try { receiver.DevToolsProtocolEventReceived -= handler; }
            catch (Exception error) when (InspectorProtocol.Unavailable(error)) { }
        }
        subscriptions.Clear();
        if (inspectedCore is { } core) _ = EnableNetwork(core, closing: true);
        inspectedCore = null;
    }

    private bool CurrentDocument(long document) => !dead && Target.InspectorDocument == document;

    internal void ResetDocument()
    {
        ResetDOMBreakpoints();
        ResetScriptCoverage();
        ClearDOMHover();
        CancelPick();
        ClearIssues();
        workerStarts.Clear();
        ResetSources();
        ClearCSSOverview();
        elements.Items.Clear();
        revealed = null;
        detailsRevision++;
        ResetElementDetails();
        if (!preserveConsole) messages.Clear();
        consoleRequests.Clear();
        CancelConsolePreview();
        prompt.Clear();
        historyCursor.Reset();
    }

    internal async Task RefreshElements()
    {
        if (dead || inspectedCore is not { } core) return;
        var document = Target.InspectorDocument;
        var revision = ++elementsRevision;
        try
        {
            // Show head and body immediately, keeping the page contents lazy.
            var result = await InspectorProtocol.Call(core, "DOM.getDocument", new { depth = 2, pierce = showUserAgentShadow });
            if (!CurrentDocument(document) || revision != elementsRevision) return;
            var root = InspectorNode.Read(result.GetProperty("root"), showUserAgentShadow);
            ClearDOMHover();
            if (revealed is not null) elements.Items.Remove(revealed);
            var selected = revealed;
            detailsRevision++;
            ResetElementDetails();
            elements.Items.Clear();
            var item = ElementItem(root, document);
            elements.Items.Add(item);
            item.IsExpanded = true;
            foreach (var child in item.Items.OfType<DOMTreeItem>())
                if (child.Tag is InspectorNode { Title: var title } &&
                    (title == "<html>" || title.StartsWith("<html ", StringComparison.Ordinal))) child.IsExpanded = true;
            if (selected is not null)
            {
                elements.Items.Insert(0, selected);
                selected.IsSelected = true;
                if (selected.Tag is InspectorNode picked) ShowDetails(picked);
            }
        }
        catch (Exception error) when (InspectorProtocol.Unavailable(error))
        {
            if (CurrentDocument(document) && revision == elementsRevision)
                details.Text = "Elements are unavailable for this page.";
        }
    }

    private DOMTreeItem ElementItem(InspectorNode node, long document, int depth = 0)
    {
        var item = new DOMTreeItem(depth) { Header = node.Title, Tag = node };
        item.HeaderTemplate = wrapDOMLines ? wrappedDOMLine : singleDOMLine;
        if (node.UnknownRole)
        {
            item.Header = node.Title + "  ⚠ role";
            item.ToolTip = "The role attribute names no recognized ARIA role.";
        }
        Design.Use(item, Control.ForegroundProperty, "Ink");
        foreach (var child in node.Children) item.Items.Add(ElementItem(child, document, depth + 1));
        if (node.Children.Count <= 0 && node.ChildCount > 0)
        {
            item.Items.Add(new TreeViewItem { IsEnabled = false, Header = "Loading…" });
            item.Expanded += (_, args) =>
            {
                if (args.OriginalSource == item) _ = LoadChildren(item, node, document);
            };
        }
        else _ = AddAdoptedSheets(item, node, document);
        return item;
    }

    private async Task LoadChildren(DOMTreeItem item, InspectorNode node, long document)
    {
        if (!CurrentDocument(document) || inspectedCore is not { } core ||
            item.Items.Count != 1 || item.Items[0] is not TreeViewItem { IsEnabled: false } placeholder) return;
        item.Items.Clear();
        try
        {
            var result = await InspectorProtocol.Call(core, "DOM.describeNode", new { backendNodeId = node.BackendId, depth = 1, pierce = true });
            if (!CurrentDocument(document)) return;
            var inspected = InspectorNode.Read(result.GetProperty("node"), showUserAgentShadow);
            foreach (var child in inspected.Children) item.Items.Add(ElementItem(child, document, item.Depth + 1));
            _ = AddAdoptedSheets(item, inspected, document);
        }
        catch (Exception error) when (InspectorProtocol.Unavailable(error))
        {
            if (!CurrentDocument(document)) return;
            placeholder.Header = "Refresh elements to see changes";
            item.Items.Add(placeholder);
        }
    }

    private async void ShowDetails(InspectorNode node)
    {
        if (dead || inspectedCore is not { } core) return;
        ResetElementDetails(node.Title);
        var document = Target.InspectorDocument;
        var revision = ++detailsRevision;
        if (node.IsElement)
        {
            pendingStyles = node;
            RequestElementStyles();
        }
        try
        {
            var response = await InspectorProtocol.Call(core, "DOM.getOuterHTML", new { backendNodeId = node.BackendId });
            if (!CurrentDocument(document) || revision != detailsRevision) return;
            var html = response.GetProperty("outerHTML").GetString() ?? "";
            elementMarkup = html.Length > 16000 ? html[..16000] + "…" : html;
            if (elementMode.SelectedIndex == 0) RenderElementDetails();
        }
        catch (Exception error) when (InspectorProtocol.Unavailable(error)) { }
    }

    internal async Task Reveal(int backendNodeId)
    {
        if (dead || !Target.CanUseInspector || inspectedCore is not { } core) return;
        var document = Target.InspectorDocument;
        var revision = ++revealRevision;
        try
        {
            var response = await InspectorProtocol.Call(core, "DOM.describeNode", new { backendNodeId, depth = 2, pierce = true });
            if (!CurrentDocument(document) || !Target.CanUseInspector || revision != revealRevision) return;
            if (revealed is not null) elements.Items.Remove(revealed);
            revealed = ElementItem(InspectorNode.Read(response.GetProperty("node"), showUserAgentShadow), document);
            elements.Items.Insert(0, revealed);
            revealed.IsSelected = true;
            revealed.BringIntoView();
        }
        catch (Exception error) when (InspectorProtocol.Unavailable(error))
        {
            if (CurrentDocument(document) && Target.CanUseInspector && revision == revealRevision)
                details.Text = "The selected element is unavailable.";
        }
    }

    internal Task TogglePick()
    {
        if (wantsPicker)
        {
            CancelPick();
            return pickerOperation ?? Task.CompletedTask;
        }
        if (dead || !Target.CanUseInspector || inspectedCore is not { } core) return Task.CompletedTask;
        Target.FocusPage();
        ClearDOMHover();
        SetPicker(true);
        return pickerOperation ??= SyncPicker(core);
    }

    internal bool CancelPick()
    {
        if (!wantsPicker) return false;
        SetPicker(false);
        if (inspectedCore is { } core) pickerOperation ??= SyncPicker(core);
        return true;
    }

    private void SetPicker(bool active)
    {
        wantsPicker = active;
        if (active) Design.Use(pick, Control.BackgroundProperty, "Wash");
        else pick.Background = Brushes.Transparent;
        pick.ToolTip = active ? "Stop picking elements" : "Pick an element from the page";
        System.Windows.Automation.AutomationProperties.SetName(pick, (string)pick.ToolTip);
    }

    private async Task SyncPicker(CoreWebView2 core)
    {
        await System.Windows.Threading.Dispatcher.Yield();
        try
        {
            while (wantsPicker != overlayPicking)
            {
                var enable = wantsPicker;
                if (enable)
                {
                    await InspectorProtocol.Call(core, "DOM.enable");
                    await InspectorProtocol.Call(core, "Overlay.enable");
                    hoverOverlayEnabledCore = core;
                    if (!wantsPicker || !Target.CanUseInspector)
                    {
                        SetPicker(false);
                        continue;
                    }
                    await InspectorProtocol.Call(core, "Overlay.setInspectMode", new
                    {
                        mode = "searchForNode",
                        highlightConfig = new
                        {
                            showInfo = detailedInspectTooltip,
                            showRulers = showRulersOnHover,
                            contentColor = new { r = 66, g = 133, b = 244, a = .28 },
                            paddingColor = new { r = 52, g = 168, b = 83, a = .24 },
                            borderColor = new { r = 251, g = 188, b = 5, a = .52 }
                        }
                    });
                }
                else
                {
                    // The rendering drawer and element hover share the same domain.
                    await InspectorProtocol.Call(core, "Overlay.setInspectMode", new { mode = "none" });
                    await InspectorProtocol.Call(core, "Overlay.hideHighlight");
                }
                overlayPicking = enable;
            }
        }
        catch (Exception error) when (InspectorProtocol.Unavailable(error))
        {
            var starting = wantsPicker;
            SetPicker(false);
            overlayPicking = false;
            hoverOverlayEnabledCore = null;
            if (starting && !dead && Target.CanUseInspector) details.Text = "Element picking is unavailable for this page.";
        }
        finally { pickerOperation = null; }
    }

    private async Task Evaluate(string expression)
    {
        if (dead || !Target.CanUseInspector || inspectedCore is not { } core) return;
        var document = Target.InspectorDocument;
        var objectGroup = "search-inspector-" + Guid.NewGuid().ToString("N");
        AddMessage("> " + expression);
        try
        {
            // Ask V8 whether this is an object expression without running it. A block
            // submitted at the prompt still runs as written if it cannot be wrapped.
            if (DeveloperConsoleObjects.ObjectExpression(expression) is { } wrapped)
            {
                var compiled = await InspectorProtocol.Call(core, "Runtime.compileScript",
                    new { expression = wrapped, sourceURL = "", persistScript = false });
                if (!CurrentDocument(document) || !Target.CanUseInspector) return;
                if (!compiled.TryGetProperty("exceptionDetails", out _)) expression = wrapped;
            }
            var result = await InspectorProtocol.Call(core, "Runtime.evaluate", new
            {
                expression, objectGroup, awaitPromise = true, userGesture = consoleUserActivation, returnByValue = false,
                generatePreview = true, replMode = true
            });
            if (!CurrentDocument(document)) return;
            AddMessage(result.TryGetProperty("exceptionDetails", out var exception)
                ? "Error: " + DeveloperConsoleObjects.ExceptionText(exception)
                : DeveloperConsoleObjects.Describe(result.GetProperty("result")));
        }
        catch (Exception error) when (InspectorProtocol.Unavailable(error))
        {
            if (CurrentDocument(document)) AddMessage("The expression could not be evaluated.");
        }
        finally
        {
            try { await InspectorProtocol.Call(core, "Runtime.releaseObjectGroup", new { objectGroup }); }
            catch (Exception error) when (InspectorProtocol.Unavailable(error)) { }
        }
    }
}
