using System.Globalization;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows.Automation;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;

namespace Search.Windows;

internal sealed partial class InspectorView
{
    private const int SourceTextLimit = 512 * 1024;
    private const int SourceMatchLimit = 500;
    private readonly DockPanel sourcesPane = new() { Margin = new Thickness(5, 3, 5, 3) };
    private readonly TreeView sourceTree = new();
    private readonly ListBox sourceResults = new() { Visibility = Visibility.Collapsed };
    private IReadOnlyList<SourceMatch> sourceMatches = [];
    private readonly HashSet<SourceFile> collapsedMatches = [];
    private readonly TextBox sourceQuery = new();
    private readonly DockPanel sourceSearchBar = new();
    private readonly Grid sourceNavigator = new();
    private GridLength? navigatorWidth;

    private void ToggleSourceNavigator()
    {
        var split = (Grid)sourceNavigator.Parent;
        var column = split.ColumnDefinitions[0];
        var hide = navigatorWidth == null;
        var next = navigatorWidth ?? new GridLength(0);
        navigatorWidth = hide ? column.Width : null;
        column.MinWidth = hide ? 0 : 72;
        column.Width = next;
        split.ColumnDefinitions[1].Width = new GridLength(hide ? 0 : 4);
        sourceNavigator.Visibility = hide ? Visibility.Collapsed : Visibility.Visible;
        if (hide) sourceText.Focus();
    }
    private readonly CheckBox sourceSearchAll = Design.Tick("All files", false);
    private readonly CheckBox sourceMatchCase = Design.Tick("Aa", false);
    private readonly CheckBox sourceRegex = Design.Tick(".*", false);
    private readonly SourceCodeTextBox sourceText = new()
    {
        IsReadOnly = true, IsUndoEnabled = false, IsInactiveSelectionHighlightEnabled = true,
        TextWrapping = TextWrapping.NoWrap, AcceptsReturn = true,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Auto
    };
    private readonly Dictionary<SourceFile, (SourceFile Parent, string? Text)> authored = [];
    private readonly HashSet<SourceFile> scannedScripts = [];
    private DeveloperSourcesGrouping.ScriptReads scriptReads = new();
    private readonly Dictionary<SourceFile, DeveloperSourceLinks> sourceLinks = [];
    private CancellationTokenSource? sourceMapScan;
    private readonly Dictionary<string, Task<Memory<byte>>> largeScripts = new(StringComparer.Ordinal);
    private CancellationTokenSource? largeScriptBuffers;
    private CoreWebView2? sourceResponseCore;
    private const int AuthoredPage = 200;
    private int authoredShown = AuthoredPage;
    private int authoredCharacters;
    internal int AuthoredSourceCount => authored.Count;
    internal string? SourceMapTransport { get; private set; }
    private const int SearchScriptLimit = 300;
    private bool searchContentScripts;
    private readonly Dictionary<string, SourceFile> inspectedScripts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SourceFile> pendingSearchScripts = new(StringComparer.Ordinal);
    private IEnumerable<SourceFile> AllSources => sourceFiles.Concat(authored.Keys)
        .Concat(searchContentScripts ? inspectedScripts.Values : []);
    private bool groupSources;
    private bool autoRevealSources = true;
    private readonly TextBlock sourceStatus = new() { Text = "Select a file to view its source." };
    private readonly TextBlock sourceSearchStatus = new();
    private readonly DispatcherTimer sourceRefresh = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(250) };
    private readonly Dictionary<SourceFile, TreeViewItem> sourceItems = [];
    private SourceFrame[] sourceFrames = [];
    private SourceFile[] sourceFiles = [];
    private SourceFile? selectedSource;
    private string originalSourceText = "";
    private readonly List<int> originalNewlines = [];
    private DeveloperSourcesFoldProjection sourceProjection = DeveloperSourcesFoldProjection.Create("", "", new HashSet<int>());
    private readonly HashSet<int> foldedSourceLines = [];
    private (string DocumentUrl, string FrameId, string Url)? sourceToRestore;
    private int sourceTreeRevision;
    private int sourceTextRevision;
    private int sourceSearchRevision;
    private bool? javaScriptSourceMaps;
    private bool? cssSourceMaps;

    private void RecordSearchScript(JsonElement message)
    {
        if (!message.TryGetProperty("scriptId", out var idValue) ||
            idValue.GetString() is not { Length: > 0 } scriptId ||
            !message.TryGetProperty("executionContextAuxData", out var context) ||
            !context.TryGetProperty("frameId", out var frameValue) || frameValue.GetString() is not { } frameId ||
            !message.TryGetProperty("executionContextId", out var contextId) || !contextId.TryGetInt32(out var id)) return;
        var url = message.TryGetProperty("url", out var urlValue) ? urlValue.GetString() ?? "" : "";
        var contentScript = message.TryGetProperty("isContentScript", out var contentValue) && contentValue.ValueKind == JsonValueKind.True ||
            url.StartsWith("chrome-extension://", StringComparison.OrdinalIgnoreCase);
        if (url.Length != 0 && !contentScript) return;
        var sourceUrl = url.Length == 0 ? $"(anonymous script {scriptId})" : url;
        if (pendingSearchScripts.Count >= SearchScriptLimit) return;
        pendingSearchScripts.TryAdd(scriptId, new SourceFile(frameId, "", sourceUrl, "js", scriptId, id));
        if (searchContentScripts) ScheduleSourceRefresh();
    }

    private void ApplySearchContentScripts(bool value)
    {
        if (searchContentScripts == value) return;
        searchContentScripts = value;
        if (value)
        {
            _ = EnableScriptSearch();
            ScheduleSourceRefresh();
        }
        else
        {
            inspectedScripts.Clear();
            RenderSourceTree();
            ResetSourceSearch();
        }
    }

    private bool MaterializeSearchScripts()
    {
        if (!searchContentScripts) return false;
        var added = false;
        foreach (var pair in pendingSearchScripts)
            if (sourceFrames.Any(frame => frame.Id == pair.Value.FrameId))
                added |= inspectedScripts.TryAdd(pair.Key, pair.Value);
        return added;
    }

    private void ForgetSearchScripts(int? contextId)
    {
        var removed = false;
        foreach (var key in pendingSearchScripts.Where(pair => contextId is null || pair.Value.ContextId == contextId)
                     .Select(pair => pair.Key).ToArray())
        {
            pendingSearchScripts.Remove(key);
            removed |= inspectedScripts.Remove(key);
        }
        if (!removed) return;
        ResetSourceSearch();
        RenderSourceTree();
    }

    private void BuildSourcesPane()
    {
        sourcesPane.SetValue(TextElement.FontFamilyProperty, ChromeFonts.Text);
        SetEntry(sourceQuery, "WebInspectorSourcesSearch", "Find in source");
        sourceQuery.TextChanged += (_, _) => ResetSourceSearch();
        sourceQuery.PreviewKeyDown += (_, args) =>
        {
            if (args.Key != Key.Enter) return;
            args.Handled = true;
            FindSource(Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? InspectorFind.Previous : InspectorFind.Next);
        };
        AutomationProperties.SetAutomationId(sourceSearchStatus, "WebInspectorSourcesSearchStatus");
        var actions = sourceSearchBar;
        var refreshFiles = Design.Button(Design.Icon("\uE72C"), "Refresh page resources", () => _ = RefreshSources());
        var previous = Design.Button(Design.Icon("\uE70E"), "Previous match", () => FindSource(InspectorFind.Previous));
        var next = Design.Button(Design.Icon("\uE70D"), "Next match", () => FindSource(InspectorFind.Next));
        foreach (var button in new[] { refreshFiles, previous, next })
        {
            button.Padding = new Thickness(4, 2, 4, 2);
            actions.Children.Add(button);
        }
        void Option(CheckBox option, string id, string title)
        {
            option.Margin = new Thickness(5, 0, 0, 0);
            option.ToolTip = title;
            option.Checked += (_, _) => ResetSourceSearch();
            option.Unchecked += (_, _) => ResetSourceSearch();
            AutomationProperties.SetAutomationId(option, "WebInspectorSources" + id);
            AutomationProperties.SetName(option, title);
            DockPanel.SetDock(option, Dock.Right);
            actions.Children.Add(option);
        }
        Option(sourceSearchAll, "SearchAll", "All files");
        Option(sourceRegex, "Regex", "Use regular expression");
        Option(sourceMatchCase, "MatchCase", "Match case");
        actions.Children.Add(sourceQuery);
        DockPanel.SetDock(actions, Dock.Top);
        sourcesPane.Children.Add(actions);
        DockPanel.SetDock(sourceSearchStatus, Dock.Top);
        sourcesPane.Children.Add(sourceSearchStatus);

        StyleList(sourceTree, "WebInspectorSourcesTree", "Page resources");
        VirtualizingPanel.SetIsVirtualizing(sourceTree, true);
        VirtualizingPanel.SetScrollUnit(sourceTree, ScrollUnit.Pixel);
        ScrollViewer.SetCanContentScroll(sourceTree, true);
        groupSources = Target.GroupSourcesByAuthored;
        var group = new MenuItem { Header = "Group by Authored/Deployed", IsCheckable = true, IsChecked = groupSources };
        group.Click += (_, _) =>
        {
            Target.GroupSourcesByAuthored = groupSources = group.IsChecked;
            RenderSourceTree();
        };
        sourceTree.ContextMenu = new ContextMenu { Items = { group } };
        sourceTree.SelectedItemChanged += (_, args) =>
        {
            if (args.NewValue is TreeViewItem { Tag: SourceFile file } && file != selectedSource)
            {
                sourceToRestore = null;
                _ = OpenSource(file);
            }
        };
        StyleList(sourceResults, "WebInspectorSourcesResults", "Source search results");
        var collapse = new MenuItem { Header = "Collapse all search results" };
        var expand = new MenuItem { Header = "Expand all search results" };
        collapse.Click += (_, _) => SetSourceResultsExpanded(false);
        expand.Click += (_, _) => SetSourceResultsExpanded(true);
        sourceResults.ContextMenu = new ContextMenu { Items = { collapse, expand } };
        var preview = new FrameworkElementFactory(typeof(ContentPresenter));
        preview.SetBinding(ContentPresenter.ContentProperty, new System.Windows.Data.Binding(nameof(SourceMatch.Preview)));
        sourceResults.ItemTemplate = new DataTemplate { VisualTree = preview };
        sourceResults.SelectionChanged += (_, _) =>
        {
            if (sourceResults.SelectedItem is SourceMatch match)
            {
                if (match.Count > 0)
                {
                    collapsedMatches.Remove(match.File);
                    RenderSourceMatches();
                    sourceResults.SelectedItem = sourceMatches.First(item => item.File == match.File);
                    return;
                }
                if (SearchingDrawer) ShowTool(InspectorTool.Sources);
                HideCopies();
                if (editingSnippet != null) CloseSnippet();
                _ = OpenSource(match.File, match.Line.First.Offset, match.Line.First.Length);
            }
        };
        var navigator = sourceNavigator;
        navigator.Children.Add(sourceTree);
        navigator.Children.Add(sourceResults);

        SetEntry(sourceText, "WebInspectorSourceText", "Read-only source");
        sourceText.FontFamily = ChromeFonts.Text;
        sourceText.FontSize = 12;
        lineNumbers = new SourceLineNumbers(sourceText, ToggleSourceBreakpoint, EditSourceBreakpoint, ToggleSourceFold, SourceLineForDisplayLine);
        BuildDebugger(navigator);
        BuildConsoleMenu();
        AutomationProperties.SetAutomationId(lineNumbers, "WebInspectorSourceLineNumbers");
        Design.Use(lineNumbers, TextElement.ForegroundProperty, "Ink");
        var code = new DockPanel();
        DockPanel.SetDock(lineNumbers, Dock.Left);
        code.Children.Add(lineNumbers);
        code.Children.Add(WithSourceValues());

        var viewer = new DockPanel { Margin = new Thickness(4, 0, 0, 0) };
        BuildSourceTabs(viewer);
        DockPanel.SetDock(sourceStatus, Dock.Bottom);
        viewer.Children.Add(sourceStatus);
        viewer.Children.Add(code);
        foreach (var label in new[] { sourceStatus, sourceSearchStatus })
        {
            label.Margin = new Thickness(4, 2, 4, 2);
            Design.Use(label, TextBlock.ForegroundProperty, "Ink");
        }
        sourceSearchStatus.Visibility = Visibility.Collapsed;
        sourceStatus.TextWrapping = TextWrapping.Wrap;

        var split = new Grid();
        split.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 72 });
        split.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(4) });
        split.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2, GridUnitType.Star), MinWidth = 105 });
        var splitter = new GridSplitter { HorizontalAlignment = HorizontalAlignment.Stretch, ResizeDirection = GridResizeDirection.Columns };
        Design.Use(splitter, Control.BackgroundProperty, "Hairline");
        Grid.SetColumn(splitter, 1);
        Grid.SetColumn(viewer, 2);
        split.Children.Add(navigator);
        split.Children.Add(splitter);
        split.Children.Add(viewer);
        BuildWatchPane(split);
        sourcesPane.Children.Add(WithSnippets(split));
        sourcesPane.IsVisibleChanged += (_, _) => ScheduleSourceRefresh();
        sourceRefresh.Tick += (_, _) =>
        {
            sourceRefresh.Stop();
            if (sourcesPane.IsVisible || SearchingDrawer) _ = RefreshSources();
        };
    }

    private void StartSources()
    {
        StartDebugger();
        if (searchContentScripts) _ = EnableScriptSearch();
        Subscribe("Runtime.executionContextDestroyed", message =>
        {
            if (message.TryGetProperty("executionContextId", out var context) && context.TryGetInt32(out var id))
                ForgetSearchScripts(id);
        });
        Subscribe("Runtime.executionContextsCleared", _ => ForgetSearchScripts(null));
        MonitorSourceResponses();
        foreach (var name in new[] { "Page.frameNavigated", "Page.frameDetached", "Page.loadEventFired", "Network.loadingFinished" })
            Subscribe(name, _ => ScheduleSourceRefresh());
    }

    private void MonitorSourceResponses()
    {
        // The dock can be detached and reattached during navigation. Tying
        // response lifetime to WPF visibility drops in-flight script bodies.
        var next = !dead && (tool == InspectorTool.Sources || SearchingDrawer) ? inspectedCore : null;
        if (sourceResponseCore == next) return;
        try
        {
            if (sourceResponseCore != null) sourceResponseCore.WebResourceResponseReceived -= OnSourceResponse;
            sourceResponseCore = next;
            if (next != null) next.WebResourceResponseReceived += OnSourceResponse;
            if (next == null) sourceMapScan?.Cancel();
            // Apply the Network buffer limits after the response listener
            // changes, before navigation starts delivering new resources.
            if (!dead && inspectedCore is { } core) _ = EnableNetwork(core);
        }
        catch (Exception error) when (InspectorProtocol.Unavailable(error)) { }
    }

    private void CloseSourceResponses()
    {
        sourceMapScan?.Cancel();
        ClearLargeScripts();
        MonitorSourceResponses();
    }

    private void OnSourceResponse(object? sender, CoreWebView2WebResourceResponseReceivedEventArgs args)
    {
        if (dead || !Target.CanUseInspector) return;
        try
        {
            var response = args.Response;
            if (response.StatusCode != 200) return;
            var headers = response.Headers;
            if (!headers.Contains("Content-Length") || !long.TryParse(headers.GetHeader("Content-Length"), out var length) ||
                length is <= SourceTextLimit or > DeveloperSourcesGrouping.MapByteLimit || !headers.Contains("Content-Type")) return;
            var type = headers.GetHeader("Content-Type");
            if (!(type.Contains("javascript", StringComparison.OrdinalIgnoreCase) && SourceMapsEnabled("js")) &&
                !(type.StartsWith("text/css", StringComparison.OrdinalIgnoreCase) && SourceMapsEnabled("css"))) return;
            var address = args.Request.Uri;
            if (address.Length > 8192) return;
            if (largeScripts.ContainsKey(address)) return;
            if (largeScripts.Count >= 2)
            {
                var ready = largeScripts.FirstOrDefault(script => script.Value.IsCompleted);
                if (ready.Key is null) return;
                largeScripts.Remove(ready.Key);
            }
            // Start reading while WebView still owns the response stream.
            largeScriptBuffers ??= new();
            largeScripts.Add(address, BufferScript(response, largeScriptBuffers.Token));
        }
        catch (Exception error) when (InspectorProtocol.Unavailable(error)) { }
    }

    private void ClearLargeScripts()
    {
        largeScriptBuffers?.Cancel();
        largeScriptBuffers?.Dispose();
        largeScriptBuffers = null;
        largeScripts.Clear();
    }

    private static async Task<Memory<byte>> BufferScript(CoreWebView2WebResourceResponseView response, CancellationToken token)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            Stream? stream;
            try { stream = await response.GetContentAsync(); }
            catch (System.Runtime.InteropServices.COMException error) when (error.HResult == unchecked((int)0xFFFF8300))
            {
                // A body can still be arriving when WebView2 reports the
                // headers. Retry this same response once, never the request.
                await Task.Delay(150, token);
                stream = await response.GetContentAsync();
            }
            if (stream == null) return default;
            return await Task.Run(() =>
            {
                using (stream)
                using (var buffer = new MemoryStream())
                {
                    var block = new byte[65536];
                    int count;
                    while (!token.IsCancellationRequested && (count = stream.Read(block)) > 0)
                    {
                        if (buffer.Length + count > DeveloperSourcesGrouping.MapByteLimit) return default(Memory<byte>);
                        buffer.Write(block, 0, count);
                    }
                    return token.IsCancellationRequested ? default : buffer.GetBuffer().AsMemory(0, (int)buffer.Length);
                }
            });
        }
        catch (Exception error) when (InspectorProtocol.Unavailable(error) ||
            error is IOException or NotSupportedException or OperationCanceledException) { return default; }
    }

    private void ScheduleSourceRefresh()
    {
        if ((sourcesPane.IsVisible || SearchingDrawer) && !sourceRefresh.IsEnabled) sourceRefresh.Start();
    }

    private void FocusSources()
    {
        if (EditingCopy) { copyEditor.Focus(); return; }
        if (sourceTree.IsVisible) sourceTree.Focus();
        else sourceQuery.Focus();
    }

    private void ResetSources()
    {
        sourceMapScan?.Cancel();
        requestedMap = null;
        SourceMapTransport = null;
        ClearLargeScripts();
        scannedScripts.Clear();
        scriptReads = new();
        sourceLinks.Clear();
        authoredShown = AuthoredPage;
        authoredCharacters = 0;
        CloseConditionEditor();
        ResetSourceTabs();
        functionScripts.Clear();
        loggedFunctions.Clear();
        debugger.ResetDocument();
        ShowDebuggerState();
        if (selectedSource is { } file && sourceFrames.FirstOrDefault() is { } root)
            sourceToRestore = (root.Url, file.FrameId, file.Url);
        sourceTreeRevision++;
        sourceTextRevision++;
        selectedSource = null;
        sourceTree.Items.Clear();
        sourceItems.Clear();
        sourceFrames = [];
        sourceFiles = [];
        coverageSourceFiles.Clear();
        inspectedScripts.Clear();
        pendingSearchScripts.Clear();
        authored.Clear();
        sourceText.Clear();
        sourceStatus.Text = "Loading page resources…";
        ResetSourceSearch();
        ScheduleSourceRefresh();
    }

    private bool SourceMapsEnabled(string language) => language == "js"
        ? Target.JavaScriptSourceMaps
        : language == "css" && Target.CSSSourceMaps;

    private void ApplySourceMapSettings(Preferences prefs)
    {
        var javascriptChanged = javaScriptSourceMaps is { } oldJavaScript && oldJavaScript != prefs.DeveloperJavaScriptSourceMaps;
        var cssChanged = cssSourceMaps is { } oldCss && oldCss != prefs.DeveloperCSSSourceMaps;
        javaScriptSourceMaps = prefs.DeveloperJavaScriptSourceMaps;
        cssSourceMaps = prefs.DeveloperCSSSourceMaps;
        if (!javascriptChanged && !cssChanged) return;

        sourceMapScan?.Cancel();
        requestedMap = null;
        var selectedWasRemoved = false;
        foreach (var script in sourceFiles.Where(file =>
                     javascriptChanged && file.Language == "js" || cssChanged && file.Language == "css"))
        {
            if (SourceMapsEnabled(script.Language)) continue;
            scannedScripts.Remove(script);
            sourceLinks.Remove(script);
            foreach (var original in authored.Where(pair => pair.Value.Parent == script).ToArray())
            {
                selectedWasRemoved |= selectedSource == original.Key;
                authoredCharacters -= original.Value.Text?.Length ?? 0;
                authored.Remove(original.Key);
            }
        }
        if (selectedWasRemoved)
        {
            selectedSource = null;
            currentFile = null;
            formattedSource = null;
            sourceTextRevision++;
            sourceText.Clear();
            sourceStatus.Text = "Select a file to view its source.";
        }
        RenderSourceTree();
        UpdatePerformanceSourceLink();
        ScheduleSourceRefresh();
    }

    private async Task RefreshSources()
    {
        if (dead || inspectedCore is not { } core) return;
        var document = Target.InspectorDocument;
        var revision = ++sourceTreeRevision;
        try
        {
            var result = await InspectorProtocol.Call(core, "Page.getResourceTree");
            if (!CurrentDocument(document) || revision != sourceTreeRevision) return;
            var frames = new List<SourceFrame>();
            var files = new List<SourceFile>();
            ReadSourceFrame(result.GetProperty("frameTree"), null, frames, files);
            files.AddRange(coverageSourceFiles.Values);
            if (sourceFrames.SequenceEqual(frames) && sourceFiles.SequenceEqual(files))
            {
                if (MaterializeSearchScripts())
                {
                    RenderSourceTree();
                    if (sourceSearchAll.IsChecked == true) ResetSourceSearch();
                }
                ScanSourceMaps();
                return;
            }
            sourceFrames = frames.ToArray();
            sourceFiles = files.ToArray();
            var liveFrames = sourceFrames.Select(frame => frame.Id).ToHashSet(StringComparer.Ordinal);
            foreach (var scriptId in pendingSearchScripts.Where(pair => !liveFrames.Contains(pair.Value.FrameId))
                         .Select(pair => pair.Key).ToArray()) pendingSearchScripts.Remove(scriptId);
            foreach (var scriptId in inspectedScripts.Where(pair => !liveFrames.Contains(pair.Value.FrameId))
                         .Select(pair => pair.Key).ToArray()) inspectedScripts.Remove(scriptId);
            MaterializeSearchScripts();
            var deployed = sourceFiles.ToHashSet();
            foreach (var file in sourceLinks.Keys.Where(file => !deployed.Contains(file)).ToArray()) sourceLinks.Remove(file);
            foreach (var pair in authored.ToArray())
                if (!deployed.Contains(pair.Value.Parent)) authored.Remove(pair.Key);
            RenderSourceTree();
            ScanSourceMaps();
            if (debugger.PauseReason is not null && selectedSource is null) RevealDebuggerFrame();
            if (sourceToRestore is { } restore)
            {
                if (sourceFrames[0].Url != restore.DocumentUrl) sourceToRestore = null;
                else if (sourceFiles.FirstOrDefault(file => file.FrameId == restore.FrameId && file.Url == restore.Url) is { } match)
                    SelectSourceItem(match);
            }
            if (selectedSource is null)
                sourceStatus.Text = sourceFiles.Length == 0 ? "No source files on this page." : "Select a file to view its source.";
            if (sourceSearchAll.IsChecked == true) ResetSourceSearch();
        }
        catch (Exception error) when (InspectorProtocol.Unavailable(error))
        {
            if (CurrentDocument(document) && revision == sourceTreeRevision && sourceItems.Count == 0)
                sourceStatus.Text = "Page resources are unavailable.";
        }
    }

    private static void ReadSourceFrame(JsonElement tree, string? parent, List<SourceFrame> frames, List<SourceFile> files,
        bool includeChildren = true)
    {
        var frame = tree.GetProperty("frame");
        var id = frame.GetProperty("id").GetString()!;
        var loader = frame.GetProperty("loaderId").GetString()!;
        var url = frame.GetProperty("url").GetString()!;
        var name = frame.TryGetProperty("name", out var value) ? value.GetString() : null;
        frames.Add(new SourceFrame(id, parent, url, parent is null ? "top" : string.IsNullOrEmpty(name) ? SourceName(url) : name));
        var assets = new Dictionary<string, SourceFile>(StringComparer.Ordinal);
        if (url.Length != 0 && url != "about:blank")
            assets.Add(url, new SourceFile(id, loader, url));
        if (tree.TryGetProperty("resources", out var resources))
            foreach (var resource in resources.EnumerateArray())
            {
                var type = resource.GetProperty("type").GetString();
                if (type is not ("Document" or "Stylesheet" or "StyleSheet" or "Script" or "XHR" or "Fetch")) continue;
                var address = resource.GetProperty("url").GetString()!;
                assets.TryAdd(address, new SourceFile(id, loader, address, type switch
                {
                    "Script" => "js", "Stylesheet" or "StyleSheet" => "css", "Document" => "html", _ => "json"
                }));
            }
        files.AddRange(assets.Values.OrderBy(file => file.Url, StringComparer.Ordinal));
        if (includeChildren && tree.TryGetProperty("childFrames", out var children))
            foreach (var child in children.EnumerateArray()) ReadSourceFrame(child, id, frames, files);
    }

    private void RenderSourceTree()
    {
        var expansion = LoadedNodes(sourceTree).Where(item => item.Tag is SourceBranch)
            .ToDictionary(item => (SourceBranch)item.Tag, item => item.IsExpanded);
        var byParent = sourceFrames.ToLookup(frame => frame.Parent);
        var byFrame = sourceFiles.Concat(searchContentScripts ? inspectedScripts.Values : [])
            .ToLookup(file => file.FrameId);
        // The entire map is searchable. Instantiate only one page of WPF
        // tree controls at a time, keeping an open original selectable.
        var visibleOriginals = authored.Keys.Take(authoredShown).Concat(openFiles.Select(tab => tab.File)
            .Where(authored.ContainsKey)).Distinct().ToArray();
        sourceTree.Items.Clear();
        sourceItems.Clear();
        ItemsControl deployed = sourceTree;
        if (groupSources && authored.Count > 0)
        {
            var originals = Branch("Authored", new SourceBranch("authored", "", ""), true);
            AddOrigins(originals, visibleOriginals, "authored");
            MoreOriginals(originals);
            sourceTree.Items.Add(originals);
        }
        if (groupSources && byParent[null].Any())
        {
            deployed = Branch("Deployed", new SourceBranch("deployed", "", ""), true);
            sourceTree.Items.Add(deployed);
        }
        foreach (var root in byParent[null]) deployed.Items.Add(FrameItem(root));
        SyncSourceTabs();
        if (selectedSource is not { } selected) return;
        if (sourceItems.TryGetValue(selected, out var item))
        {
            if (autoRevealSources) item.IsSelected = true;
        }
        else
        {
            selectedSource = null;
            currentFile = null;
            formattedSource = null;
            prettyButton.IsEnabled = false;
            sourceTextRevision++;
            sourceText.Clear();
            var replacement = selected.ScriptId is null
                ? sourceFiles.FirstOrDefault(file => file.FrameId == selected.FrameId && file.Url == selected.Url) : null;
            if (replacement is not null) SelectSourceItem(replacement);
        }

        TreeViewItem FrameItem(SourceFrame frame)
        {
            var item = Branch(frame.Name, new SourceBranch(frame.Id, "", ""), expanded: true);
            var files = byFrame[frame.Id];
            if (!groupSources && frame.Parent == null) files = files.Concat(visibleOriginals);
            AddOrigins(item, files, frame.Id);
            if (!groupSources && frame.Parent == null) MoreOriginals(item);
            foreach (var child in byParent[frame.Id]) item.Items.Add(FrameItem(child));
            return item;
        }

        void MoreOriginals(TreeViewItem parent)
        {
            if (visibleOriginals.Length >= authored.Count) return;
            var caption = $"Show more authored files ({authored.Count - visibleOriginals.Length:N0} remaining)";
            parent.Items.Add(new TreeViewItem { Header = Design.Button(caption, caption, () =>
            {
                authoredShown += AuthoredPage;
                RenderSourceTree();
            }) });
        }

        void AddOrigins(TreeViewItem item, IEnumerable<SourceFile> files, string frameId)
        {
            foreach (var group in files.GroupBy(file => SourceOrigin(file.Url)).OrderBy(group => group.Key, StringComparer.Ordinal))
            {
                var origin = Branch(group.Key, new SourceBranch(frameId, group.Key, ""), expanded: true);
                item.Items.Add(origin);
                var folders = new Dictionary<string, TreeViewItem>(StringComparer.Ordinal) { [""] = origin };
                foreach (var file in group)
                {
                    var folder = origin;
                    var path = "";
                    foreach (var segment in SourceFolders(file.Url))
                    {
                        path += "/" + segment;
                        if (!folders.TryGetValue(path, out var child))
                        {
                            child = Branch(Uri.UnescapeDataString(segment), new SourceBranch(frameId, group.Key, path), expanded: false);
                            folder.Items.Add(child);
                            folders.Add(path, child);
                        }
                        folder = child;
                    }
                    var resource = SourceTreeItem(SourceName(file.Url), file);
                    resource.ToolTip = file.Url;
                    foreach (var workspace in workspaces)
                    {
                        if (WorkspaceMatch(file, workspace) is not { } relative) continue;
                        resource.FontWeight = FontWeights.Bold;
                        resource.ToolTip = file.Url + "\nWorkspace · " + relative;
                        var edit = new MenuItem { Header = "Edit workspace file" };
                        edit.Click += (_, _) => _ = OpenWorkspace(workspace, relative);
                        resource.ContextMenu = new ContextMenu { Items = { edit } };
                        break;
                    }
                    sourceItems.Add(file, resource);
                    folder.Items.Add(resource);
                }
                foreach (var folder in folders.Values.Reverse())
                {
                    if (folder != origin && folder.Items.Count == 1 && folder.Items[0] is TreeViewItem { Tag: SourceBranch } only)
                    {
                        folder.Header = $"{folder.Header}/{only.Header}";
                        folder.Items.Clear();
                        var children = only.Items.Cast<TreeViewItem>().ToArray();
                        only.Items.Clear();
                        foreach (var child in children) folder.Items.Add(child);
                    }
                    var sorted = folder.Items.Cast<TreeViewItem>().OrderBy(child => child.Tag is SourceFile)
                        .ThenBy(child => child.Header.ToString(), StringComparer.OrdinalIgnoreCase).ToArray();
                    folder.Items.Clear();
                    foreach (var child in sorted) folder.Items.Add(child);
                }
            }
        }

        TreeViewItem Branch(string name, SourceBranch key, bool expanded)
        {
            var item = SourceTreeItem(name, key);
            item.IsExpanded = expansion.GetValueOrDefault(key, expanded);
            return item;
        }
    }

    private static TreeViewItem SourceTreeItem(string name, object tag)
    {
        var item = new TreeViewItem { Header = name, Tag = tag };
        Design.Use(item, Control.ForegroundProperty, "Ink");
        return item;
    }

    private void ChangeSourceAutoReveal(bool enabled)
    {
        ApplySourceAutoReveal(enabled);
        Target.RememberInspectorPresentation(prefs => prefs.InspectorAutoRevealSources = enabled);
    }

    private void ApplySourceAutoReveal(bool enabled)
    {
        if (autoRevealSources == enabled) return;
        autoRevealSources = enabled;
        if (enabled && selectedSource is { } file) RevealSourceItem(file);
    }

    private void SelectSourceItem(SourceFile file)
    {
        if (selectedSource != file) _ = OpenSource(file);
        else if (autoRevealSources) RevealSourceItem(file);
    }

    private void RevealSourceItem(SourceFile file)
    {
        if (!sourceItems.ContainsKey(file) && authored.ContainsKey(file)) RenderSourceTree();
        if (!sourceItems.TryGetValue(file, out var item)) return;
        // Off-screen rows have a logical parent but may have no visual
        // container yet. Expand first, then realize just the requested path.
        for (var parent = item.Parent; parent is TreeViewItem ancestor; parent = ancestor.Parent)
            ancestor.IsExpanded = true;
        item.IsSelected = true;
        if (!sourceTree.IsVisible) return;
        if (item.IsVisible) item.BringIntoView();
        else Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (dead || !autoRevealSources || selectedSource != file || !sourceTree.IsVisible ||
                sourceItems.GetValueOrDefault(file) != item) return;
            Realize(item);
            item.BringIntoView();
        });

        static void Realize(TreeViewItem row)
        {
            if (row.IsVisible || row.Parent is not ItemsControl owner) return;
            if (owner is TreeViewItem branch) Realize(branch);
            owner.UpdateLayout();
            if (row.IsVisible) return;
            var index = owner.Items.IndexOf(row);
            if (index >= 0) ItemsHost(owner)?.BringIndexIntoViewPublic(index);
        }

        static VirtualizingPanel? ItemsHost(DependencyObject node)
        {
            if (node is VirtualizingPanel { IsItemsHost: true } host) return host;
            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
            {
                var child = VisualTreeHelper.GetChild(node, i);
                if (child is not TreeViewItem && ItemsHost(child) is { } panel) return panel;
            }
            return null;
        }
    }

    private async Task OpenSource(SourceFile file, int offset = -1, int length = 0, string? coverageSheetId = null)
    {
        if (dead || inspectedCore is not { } core) return;
        CloseConditionEditor();
        var revision = ++sourceTextRevision;
        var search = sourceSearchRevision;
        var document = Target.InspectorDocument;
        ActivateSourceTab(file);
        var tab = currentFile!;
        selectedSource = file;
        extensionSession?.SelectionChanged("sources");
        if (autoRevealSources) RevealSourceItem(file);
        UpdateSourceMarkers();
        sourceText.Clear();
        sourceStatus.Text = "Loading source…";
        var content = await ReadSource(core, file, coverageSheetId);
        if (!CurrentDocument(document) || revision != sourceTextRevision) return;
        if (content is not { } loaded)
        {
            sourceStatus.Text = authored.ContainsKey(file) ? "This source map does not include the original text." :
                "Source text is unavailable.";
            return;
        }
        if (file.SheetId == null && file.Language is "js" or "css" && SourceMapsEnabled(file.Language) && !authored.ContainsKey(file))
            ScanSourceMaps(file);
        if (tab.Pretty)
        {
            try
            {
                var formatted = await Task.Run(() => new DeveloperSourcesFormatting(loaded.Text, file.Language));
                if (!CurrentDocument(document) || revision != sourceTextRevision) return;
                formattedSource = formatted;
            }
            catch (InvalidOperationException)
            {
                if (!CurrentDocument(document) || revision != sourceTextRevision) return;
                tab.Pretty = false;
            }
        }
        originalSourceText = loaded.Text;
        // Paint and fold lookups run once per visible line. Index the source
        // once instead of copying and rescanning a prefix for every lookup.
        originalNewlines.Clear();
        for (var pos = originalSourceText.IndexOf('\n'); pos >= 0; pos = originalSourceText.IndexOf('\n', pos + 1))
            originalNewlines.Add(pos);
        UpdateCoverageMarks(file);
        foldedSourceLines.Clear();
        var editorText = formattedSource?.Text ?? loaded.Text;
        sourceProjection = DeveloperSourcesFoldProjection.Create(editorText, file.Language, foldedSourceLines);
        sourceText.Text = sourceProjection.Text;
        lineNumbers.SetFoldLines(inspectorOwner.Prefs.InspectorFoldQuickSource
            ? sourceProjection.Folds.Select(item => SourceLineForFormattedOffset(item.Start)) : []);
        tab.Truncated = loaded.Truncated;
        UpdateFormatButton();
        UpdateSourceMarkers();
        RefreshQuickOpen();
        sourceText.ScrollToHome();
        sourceStatus.Text = loaded.Truncated ? "Preview truncated." : "";
        if (debuggerFrames.SelectedItem is DeveloperDebugger.Frame frame && frame.Location.Url == file.Url)
        {
            RevealSourceLine(frame.Location.Line, frame.Column);
            return;
        }
        if (search == sourceSearchRevision && offset >= 0 && offset + length <= loaded.Text.Length)
        {
            RevealSourceMatch(offset, length);
        }
        else if (sourceSearchAll.IsChecked != true && sourceQuery.Text.Length != 0)
            FindInOpenSource(previous: false, fromStart: true);
        else
        {
            var start = DisplayOffset(Math.Min(tab.Start, originalSourceText.Length));
            var end = DisplayOffset(Math.Min(tab.Start + tab.Length, originalSourceText.Length));
            sourceText.Select(start, Math.Max(0, Math.Min(end, sourceText.Text.Length) - start));
            sourceText.ScrollToHorizontalOffset(tab.X);
            sourceText.ScrollToVerticalOffset(tab.Y);
        }
    }

    private static readonly HttpClient SourceMaps = new(new HttpClientHandler
    {
        AllowAutoRedirect = false, UseCookies = false, UseDefaultCredentials = false,
        AutomaticDecompression = System.Net.DecompressionMethods.All
    }) { Timeout = TimeSpan.FromSeconds(30) };

    private static async Task<byte[]> FetchSourceMap(Uri address, CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(30));
        using var response = await SourceMaps.GetAsync(address, HttpCompletionOption.ResponseHeadersRead, limit.Token)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength > DeveloperSourcesGrouping.MapByteLimit)
            throw new InvalidDataException("Source map too large.");
        await using var stream = await response.Content.ReadAsStreamAsync(limit.Token).ConfigureAwait(false);
        using var data = new MemoryStream();
        var buffer = new byte[65536];
        int read;
        while ((read = await stream.ReadAsync(buffer, limit.Token).ConfigureAwait(false)) > 0)
        {
            if (data.Length + read > DeveloperSourcesGrouping.MapByteLimit) throw new InvalidDataException("Source map too large.");
            data.Write(buffer, 0, read);
        }
        return data.ToArray();
    }

    private static async Task<string?> ResourceText(CoreWebView2 core, SourceFile file, CancellationToken token)
    {
        // Only the protocol call needs the WebView dispatcher. Decode and
        // normalize large protocol replies on a worker, before truncating
        // anything for the editor.
        var raw = await core.CallDevToolsProtocolMethodAsync("Page.getResourceContent",
            JsonSerializer.Serialize(new { frameId = file.FrameId, url = file.Url }));
        if (raw.Length > DeveloperSourcesGrouping.MapByteLimit * 2) return null;
        return await Task.Run(() =>
        {
            using var data = JsonDocument.Parse(raw);
            var result = data.RootElement;
            var text = result.GetProperty("content").GetString()!;
            if (result.GetProperty("base64Encoded").GetBoolean())
            {
                using var buffer = new MemoryStream(Convert.FromBase64String(text));
                using var reader = new StreamReader(buffer, new UTF8Encoding(false, true));
                text = reader.ReadToEnd();
                if (text.Contains('\0')) return null;
            }
            return text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        }, token);
    }

    private SourceFile? requestedMap;

    // CDP is the fallback for scripts loaded before the dock opened. Keep
    // the protocol's single COM string off the UI thread after delivery.
    // Extract the content as UTF-8 rather than cloning a large JSON document
    // and materializing the script and its data URL as additional strings.
    private static async Task<Memory<byte>?> ScriptBytes(CoreWebView2 core, SourceFile file, CancellationToken token)
    {
        string raw;
        try
        {
            raw = await core.CallDevToolsProtocolMethodAsync("Page.getResourceContent",
                JsonSerializer.Serialize(new { frameId = file.FrameId, url = file.Url }));
        }
        catch (Exception error) when (error is System.Runtime.InteropServices.COMException or InvalidOperationException)
        { return null; }
        if (raw.Length > DeveloperSourcesGrouping.MapByteLimit * 2) return Memory<byte>.Empty;
        return await Task.Run(() => Unpack(raw), token);

        static Memory<byte>? Unpack(string json)
        {
            var data = Encoding.UTF8.GetBytes(json);
            var reader = new Utf8JsonReader(data);
            Memory<byte> content = default;
            var received = false;
            var encoded = false;
            while (reader.Read())
            {
                if (reader.TokenType != JsonTokenType.PropertyName) continue;
                if (reader.ValueTextEquals("base64Encoded"u8) && reader.Read()) encoded = reader.GetBoolean();
                else if (reader.ValueTextEquals("content"u8) && reader.Read() && reader.TokenType == JsonTokenType.String)
                {
                    received = true;
                    if (reader.ValueIsEscaped)
                    {
                        var decoded = new byte[reader.ValueSpan.Length];
                        content = decoded.AsMemory(0, reader.CopyString(decoded));
                    }
                    else content = data.AsMemory((int)reader.TokenStartIndex + 1, reader.ValueSpan.Length);
                }
            }
            if (!received) return null;
            if (!encoded) return content;
            return System.Buffers.Text.Base64.DecodeFromUtf8InPlace(content.Span, out var size) == System.Buffers.OperationStatus.Done
                ? content[..size] : Memory<byte>.Empty;
        }
    }

    private async void ScanSourceMaps(SourceFile? requested = null)
    {
        if (requested != null && !scannedScripts.Contains(requested)) requestedMap = requested;
        if (dead || sourceMapScan != null || inspectedCore is not { } core ||
            !(sourcesPane.IsVisible || SearchingDrawer) || sourceFrames.FirstOrDefault() is not { } root) return;
        var document = Target.InspectorDocument;
        using var scan = new CancellationTokenSource();
        sourceMapScan = scan;
        var token = scan.Token;
        try
        {
            while (CurrentDocument(document) && !token.IsCancellationRequested && Target.CanUseInspector &&
                authored.Count < DeveloperSourcesGrouping.OriginalLimit && scannedScripts.Count < 300)
            {
                var file = requestedMap ?? sourceFiles.FirstOrDefault(item =>
                    item.Language is "js" or "css" && SourceMapsEnabled(item.Language) && !scannedScripts.Contains(item) &&
                    (item.Url.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                        item.Url.StartsWith("http://", StringComparison.OrdinalIgnoreCase)));
                requestedMap = null;
                if (file == null) break;
                if (!SourceMapsEnabled(file.Language)) continue;
                if (!sourceFiles.Contains(file) || !scannedScripts.Add(file)) continue;
                try
                {
                    var transport = "CDP bytes";
                    var script = await scriptReads.Read(async () =>
                    {
                        if (!CurrentDocument(document) || !sourceFiles.Contains(file) || !Target.CanUseInspector)
                            return Memory<byte>.Empty;
                        if (largeScripts.Remove(file.Url, out var pending))
                        {
                            var buffered = await pending;
                            if (!buffered.IsEmpty) { transport = "WebView response"; return buffered; }
                        }
                        token.ThrowIfCancellationRequested();
                        return await ScriptBytes(core, file, token);
                    }, token);
                    if (token.IsCancellationRequested || script.IsEmpty) continue;
                    var links = new DeveloperSourceLinks(Math.Min(100_000, 200_000 - sourceLinks.Values.Sum(map => map.Count)));
                    var originals = await Task.Run(async () =>
                    {
                        if (!script.IsEmpty && DeveloperSourcesGrouping.InlineMapBytes(script) is { IsEmpty: false } decoded)
                            return DeveloperSourcesGrouping.ReadMap(decoded, file.Url, token: token, links: links);
                        if (script.Span.IndexOf("sourceMappingURL="u8) < 0) return null;
                        var source = Encoding.UTF8.GetString(script.Span);
                        if (DeveloperSourcesGrouping.Reference(source) is not { } reference) return null;
                        if (reference.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                            return DeveloperSourcesGrouping.ReadMap(DeveloperSourcesGrouping.Decode(reference), file.Url, token: token, links: links);
                        if (DeveloperSourcesGrouping.ExternalMap(root.Url, file.Url, reference) is not { } address) return null;
                        var bytes = await FetchSourceMap(address, token);
                        return DeveloperSourcesGrouping.ReadMap(bytes, address.AbsoluteUri, token: token, links: links);
                    }, token);
                    if (originals is not { Count: > 0 } || !CurrentDocument(document) || token.IsCancellationRequested ||
                        !SourceMapsEnabled(file.Language) ||
                        !sourceFiles.Contains(file)) continue;
                    SourceMapTransport = transport;
                    if (links.Count > 0) sourceLinks[file] = links;
                    var urls = AllSources.Select(source => source.Url).ToHashSet(StringComparer.Ordinal);
                    var previous = authored.Count;
                    foreach (var original in originals)
                    {
                        if (authored.Count >= DeveloperSourcesGrouping.OriginalLimit) break;
                        if (!urls.Add(original.Url)) continue;
                        var language = original.Url.EndsWith(".css", StringComparison.OrdinalIgnoreCase) ? "css" : "authored";
                        var content = original.Content;
                        if (content != null && content.Length > 16 * 1024 * 1024 - authoredCharacters) content = null;
                        authoredCharacters += content?.Length ?? 0;
                        authored.Add(new SourceFile(file.FrameId, file.Loader, original.Url, language), (file, content));
                    }
                    if (authored.Count != previous) RenderSourceTree();
                    UpdatePerformanceSourceLink();
                }
                catch (Exception error) when (InspectorProtocol.Unavailable(error) ||
                    error is HttpRequestException or IOException or FormatException or InvalidDataException or OperationCanceledException)
                {
                    if (CurrentDocument(document) && !token.IsCancellationRequested && selectedSource == file)
                        sourceStatus.Text = "Source map unavailable or invalid.";
                }
                finally
                {
                    if (token.IsCancellationRequested && CurrentDocument(document)) scannedScripts.Remove(file);
                }
            }
        }
        finally
        {
            sourceMapScan = null;
            if (token.IsCancellationRequested && !dead && sourcesPane.IsVisible) ScheduleSourceRefresh();
        }
    }

    private async Task<(string Text, bool Truncated)?> ReadSource(CoreWebView2 core, SourceFile file,
        string? coverageSheetId = null)
    {
        try
        {
            var text = (coverageSheetId ?? file.SheetId) is { } styleSheetId
                ? (await InspectorProtocol.Call(core, "CSS.getStyleSheetText", new { styleSheetId })).GetProperty("text").GetString()
                : authored.TryGetValue(file, out var original) ? original.Text : file.ScriptId is { } scriptId
                ? (await InspectorProtocol.Call(core, "Debugger.getScriptSource", new { scriptId }))
                    .GetProperty("scriptSource").GetString()
                : await ResourceText(core, file, CancellationToken.None);
            if (text == null) return null;
            if (text.Length <= SourceTextLimit) return (text, false);
            var length = char.IsHighSurrogate(text[SourceTextLimit - 1]) ? SourceTextLimit - 1 : SourceTextLimit;
            return (text[..length], true);
        }
        catch (Exception error) when (InspectorProtocol.Unavailable(error) || error is FormatException)
        {
            return null;
        }
    }

    private void ResetSourceSearch()
    {
        sourceSearchRevision++;
        sourceMatches = [];
        collapsedMatches.Clear();
        sourceResults.ItemsSource = null;
        var all = sourceSearchAll.IsChecked == true;
        var showResults = all && sourceQuery.Text.Length > 0;
        sourceTree.Visibility = showResults && !SearchingDrawer ? Visibility.Collapsed : Visibility.Visible;
        sourceResults.Visibility = showResults ? Visibility.Visible : Visibility.Collapsed;
        if (all) SetSourceSearchStatus(showResults ? "Press Enter to search loaded files." : "");
        else FindInOpenSource(previous: false, fromStart: true);
    }

    private void FindSource(InspectorFind find)
    {
        if (find == InspectorFind.Field)
        {
            quickBox.Visibility = Visibility.Collapsed;
            sourceQuery.Focus();
            sourceQuery.SelectAll();
            return;
        }
        var previous = find == InspectorFind.Previous;
        if (sourceSearchAll.IsChecked != true)
        {
            FindInOpenSource(previous, fromStart: false);
            return;
        }
        if (collapsedMatches.Count > 0) SetSourceResultsExpanded(true);
        if (sourceResults.ItemsSource is null) _ = SearchLoadedSources(previous);
        else if (sourceResults.Items.Count > 0)
        {
            var count = sourceResults.Items.Count;
            var index = sourceResults.SelectedIndex;
            sourceResults.SelectedIndex = index < 0 ? (previous ? count - 1 : 0) :
                (index + (previous ? count - 1 : 1)) % count;
            sourceResults.ScrollIntoView(sourceResults.SelectedItem);
        }
    }

    private DeveloperSourcesSearch? SourceSearchExpression()
    {
        try { return new DeveloperSourcesSearch(sourceQuery.Text, sourceMatchCase.IsChecked == true, sourceRegex.IsChecked == true); }
        catch (ArgumentException)
        {
            SetSourceSearchStatus("Invalid regular expression.");
            return null;
        }
    }

    private void FindInOpenSource(bool previous, bool fromStart)
    {
        var query = sourceQuery.Text;
        var text = originalSourceText;
        if (query.Length == 0)
        {
            SetSourceSearchStatus("");
            return;
        }
        if (SourceSearchExpression() is not { } expression) return;
        List<DeveloperSourcesSearch.Hit> matches;
        try { matches = expression.Matches(text); }
        catch (RegexMatchTimeoutException)
        {
            SetSourceSearchStatus("Regular expression timed out.");
            return;
        }
        if (matches.Count == 0)
        {
            sourceText.Select(sourceText.SelectionStart, 0);
            SetSourceSearchStatus("No matches.");
            return;
        }
        var index = fromStart ? 0 : previous
            ? matches.FindLastIndex(hit => hit.Offset < CurrentSourceOffset())
            : matches.FindIndex(hit => hit.Offset > CurrentSourceOffset());
        if (index < 0) index = previous ? matches.Count - 1 : 0;
        RevealSourceMatch(matches[index].Offset, matches[index].Length);
        SetSourceSearchStatus($"{index + 1} of {matches.Count} matches");
    }

    private async Task SearchLoadedSources(bool previous)
    {
        if (sourceQuery.Text.Length == 0 || dead || inspectedCore is not { } core || SourceSearchExpression() is not { } expression) return;
        var document = Target.InspectorDocument;
        var revision = ++sourceSearchRevision;
        var results = new List<SourceMatch>();
        SetSourceSearchStatus("Searching…");
        foreach (var file in AllSources.ToArray())
        {
            var content = await ReadSource(core, file);
            if (!CurrentDocument(document) || revision != sourceSearchRevision) return;
            if (content is not { } loaded) continue;
            try
            {
                var remaining = SourceMatchLimit - results.Count;
                var lines = await Task.Run(() => expression.MatchingLines(loaded.Text, remaining));
                if (!CurrentDocument(document) || revision != sourceSearchRevision) return;
                results.AddRange(lines.Select(line => new SourceMatch(file, line)));
            }
            catch (RegexMatchTimeoutException)
            {
                if (CurrentDocument(document) && revision == sourceSearchRevision)
                    SetSourceSearchStatus("Regular expression timed out.");
                return;
            }
            if (results.Count == SourceMatchLimit) break;
        }
        sourceMatches = results;
        collapsedMatches.Clear();
        RenderSourceMatches();
        SetSourceSearchStatus(results.Count switch
        {
            0 => "No matches.",
            SourceMatchLimit => $"Showing the first {SourceMatchLimit} matching lines.",
            _ => $"{results.Count} matching {(results.Count == 1 ? "line" : "lines")}"
        });
        if (results.Count > 0) sourceResults.SelectedIndex = previous ? results.Count - 1 : 0;
    }

    private void SetSourceResultsExpanded(bool expanded)
    {
        if (sourceMatches.Count == 0) return;
        collapsedMatches.Clear();
        if (!expanded) collapsedMatches.UnionWith(sourceMatches.Select(item => item.File));
        RenderSourceMatches();
    }

    private void RenderSourceMatches()
    {
        if (collapsedMatches.Count == 0)
        {
            sourceResults.ItemsSource = sourceMatches;
            return;
        }
        var rows = new List<SourceMatch>();
        foreach (var group in sourceMatches.GroupBy(item => item.File))
            if (collapsedMatches.Contains(group.Key)) rows.Add(group.First() with { Count = group.Count() });
            else rows.AddRange(group);
        sourceResults.ItemsSource = rows;
    }

    private void RevealSourceMatch(int offset, int length)
    {
        var formattedOffset = formattedSource?.ToFormatted(offset) ?? offset;
        var opening = sourceProjection.Folds.Where(fold => foldedSourceLines.Contains(fold.StartLine) &&
            fold.Start < formattedOffset && formattedOffset < fold.LineEnd).Select(fold => fold.StartLine).ToArray();
        if (opening.Length != 0 && selectedSource is { } file)
        {
            foldedSourceLines.ExceptWith(opening);
            sourceProjection = DeveloperSourcesFoldProjection.Create(formattedSource?.Text ?? originalSourceText,
                file.Language, foldedSourceLines);
            sourceText.Text = sourceProjection.Text;
            lineNumbers.SetFoldLines(inspectorOwner.Prefs.InspectorFoldQuickSource
                ? sourceProjection.Folds.Select(item => SourceLineForFormattedOffset(item.Start)) : []);
        }
        var displayStart = DisplayOffset(offset);
        var displayEnd = DisplayOffset(Math.Min(originalSourceText.Length, offset + length));
        sourceText.Select(displayStart, Math.Max(0, displayEnd - displayStart));
        var line = sourceText.GetLineIndexFromCharacterIndex(displayStart);
        if (line >= 0) sourceText.ScrollToLine(line);
        var caret = sourceText.GetRectFromCharacterIndex(displayStart);
        if (caret.IsEmpty || sourceText.ViewportWidth <= 0) return;
        if (caret.X < 0) sourceText.ScrollToHorizontalOffset(Math.Max(0, sourceText.HorizontalOffset + caret.X - 12));
        else if (caret.X > sourceText.ViewportWidth)
            sourceText.ScrollToHorizontalOffset(sourceText.HorizontalOffset + caret.X - sourceText.ViewportWidth + 24);
    }

    private int CurrentSourceOffset() => OriginalOffset(sourceText.SelectionStart);
    private int SourceLineForFormattedOffset(int offset)
    {
        var original = formattedSource?.ToOriginal(offset) ?? offset;
        var index = originalNewlines.BinarySearch(original);
        return 1 + (index < 0 ? ~index : index);
    }
    private int SourceLineForDisplayLine(int line)
    {
        var index = TrySourceLineIndex(sourceText, line - 1);
        return SourceLineForFormattedOffset(sourceProjection.ToSource(Math.Max(0, index)));
    }

    internal static int TrySourceLineIndex(TextBox editor, int line)
    {
        if (line < 0 || line >= editor.LineCount) return -1;
        // The text view can be remeasured while reporting the first line.
        try { return editor.GetCharacterIndexFromLineIndex(line); }
        catch (ArgumentOutOfRangeException) { return -1; }
    }
    private int DisplayOffset(int sourceOffset)
    {
        var formatted = formattedSource?.ToFormatted(sourceOffset) ?? sourceOffset;
        return sourceProjection.ToDisplay(formatted);
    }
    private int OriginalOffset(int displayOffset)
    {
        var formatted = sourceProjection.ToSource(displayOffset);
        return formattedSource?.ToOriginal(formatted) ?? formatted;
    }

    private void ToggleSourceFold(int line)
    {
        if (!inspectorOwner.Prefs.InspectorFoldQuickSource || selectedSource is not { } file) return;
        var projectionText = formattedSource?.Text ?? originalSourceText;
        var fold = sourceProjection.Folds.FirstOrDefault(item => SourceLineForFormattedOffset(item.Start) == line);
        if (fold is null) return;
        if (!foldedSourceLines.Add(fold.StartLine)) foldedSourceLines.Remove(fold.StartLine);
        var offset = CurrentSourceOffset();
        sourceProjection = DeveloperSourcesFoldProjection.Create(projectionText, file.Language, foldedSourceLines);
        sourceText.Text = sourceProjection.Text;
        lineNumbers.SetFoldLines(inspectorOwner.Prefs.InspectorFoldQuickSource
            ? sourceProjection.Folds.Select(item => SourceLineForFormattedOffset(item.Start)) : []);
        RevealSourceMatch(offset, 0);
        lineNumbers.InvalidateVisual();
    }

    private void RefreshSourceFoldingPreference()
    {
        if (selectedSource is not { } file || originalSourceText.Length == 0) return;
        var offset = CurrentSourceOffset();
        if (!inspectorOwner.Prefs.InspectorFoldQuickSource) foldedSourceLines.Clear();
        sourceProjection = DeveloperSourcesFoldProjection.Create(formattedSource?.Text ?? originalSourceText,
            file.Language, foldedSourceLines);
        sourceText.Text = sourceProjection.Text;
        lineNumbers.SetFoldLines(inspectorOwner.Prefs.InspectorFoldQuickSource
            ? sourceProjection.Folds.Select(item => SourceLineForFormattedOffset(item.Start)) : []);
        RevealSourceMatch(offset, 0);
    }

    private void SetSourceSearchStatus(string text)
    {
        sourceSearchStatus.Text = text;
        sourceSearchStatus.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private static string SourceOrigin(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var address)) return "(no domain)";
        if (address.Scheme is not ("file" or "http" or "https") && url.Contains("://", StringComparison.Ordinal))
            return address.Scheme + "://" + address.Authority;
        return address.Host.Length != 0 ? address.Authority : "(no domain)";
    }

    private static IEnumerable<string> SourceFolders(string url) => Uri.TryCreate(url, UriKind.Absolute, out var address) &&
        url.Contains("://", StringComparison.Ordinal)
        ? address.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries).SkipLast(address.AbsolutePath.EndsWith('/') ? 0 : 1)
        : [];

    private static string SourceName(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var address) || !url.Contains("://", StringComparison.Ordinal))
            return url.Length > 60 ? url[..60] + "…" : url;
        var path = address.AbsolutePath;
        var name = path.EndsWith('/') ? "(index)" : Uri.UnescapeDataString(path[(path.LastIndexOf('/') + 1)..]);
        return name + address.Query;
    }

    private sealed record SourceFrame(string Id, string? Parent, string Url, string Name);
    private sealed record SourceFile(string FrameId, string Loader, string Url, string Language = "html",
        string? ScriptId = null, int? ContextId = null, string? SheetId = null)
    {
        internal bool Script => Language == "js";
    }
    private sealed record SourceBranch(string FrameId, string Origin, string Path);
    private sealed record SourceMatch(SourceFile File, DeveloperSourcesSearch.Line Line, int Count = 0)
    {
        public TextBlock Preview
        {
            get
            {
                var preview = new TextBlock { ToolTip = File.Url };
                if (Count > 0)
                {
                    preview.Text = ToString();
                    preview.FontWeight = FontWeights.SemiBold;
                    return preview;
                }
                preview.Inlines.Add($"{SourceName(File.Url)}:{Line.Number}:{Line.Column}  ");
                var start = 0;
                foreach (var range in Line.Highlights)
                {
                    if (range.Offset > start) preview.Inlines.Add(Line.Preview[start..range.Offset]);
                    preview.Inlines.Add(new Run(Line.Preview.Substring(range.Offset, range.Length))
                    {
                        Background = SystemColors.HighlightBrush,
                        Foreground = SystemColors.HighlightTextBrush,
                        FontWeight = FontWeights.Bold
                    });
                    start = range.Offset + range.Length;
                }
                if (start < Line.Preview.Length) preview.Inlines.Add(Line.Preview[start..]);
                return preview;
            }
        }
        public override string ToString() => Count > 0 ? $"▶ {SourceName(File.Url)} ({Count})" :
            $"{SourceName(File.Url)}:{Line.Number}:{Line.Column}  {Line.Preview}";
    }
}

internal sealed class SourceOverlay : FrameworkElement
{
    private readonly Action<DrawingContext> render;

    internal SourceOverlay(Action<DrawingContext> render)
    {
        this.render = render;
        IsHitTestVisible = false;
        ClipToBounds = true;
    }

    protected override void OnRender(DrawingContext drawing) => render(drawing);
}

internal sealed class SourceCodeTextBox : TextBox
{
    private ScrollViewer? scroll;
    private FrameworkElement? textView;
    private Thickness originalMargin;
    private bool originalContentScroll;
    private bool scrollPastEnd;

    internal bool ScrollPastEnd
    {
        get => scrollPastEnd;
        set
        {
            if (scrollPastEnd == value) return;
            scrollPastEnd = value;
            UpdateEndSpacing();
        }
    }

    public override void OnApplyTemplate()
    {
        if (scroll is not null) scroll.ScrollChanged -= ViewportChanged;
        base.OnApplyTemplate();
        scroll = GetTemplateChild("PART_ContentHost") as ScrollViewer;
        textView = scroll?.Content as FrameworkElement;
        if (scroll is null || textView is null) return;
        originalMargin = textView.Margin;
        originalContentScroll = scroll.CanContentScroll;
        scroll.ScrollChanged += ViewportChanged;
        UpdateEndSpacing();
    }

    protected override void OnTextChanged(TextChangedEventArgs args)
    {
        base.OnTextChanged(args);
        UpdateEndSpacing();
    }

    private void ViewportChanged(object sender, ScrollChangedEventArgs args)
    {
        if (args.ViewportHeightChange != 0) UpdateEndSpacing();
    }

    private void UpdateEndSpacing()
    {
        if (scroll is null || textView is null) return;
        var extra = ScrollPastEnd && Text.Length != 0
            ? Math.Max(0, scroll.ViewportHeight - FontSize * FontFamily.LineSpacing - Padding.Top - Padding.Bottom)
            : 0;
        // Physical scrolling includes the margin below the text view in its extent.
        // Leave the document and its text offsets untouched.
        var contentScroll = extra == 0 && originalContentScroll;
        if (scroll.CanContentScroll != contentScroll)
            scroll.SetCurrentValue(ScrollViewer.CanContentScrollProperty, contentScroll);
        var margin = originalMargin;
        margin.Bottom += extra;
        if (textView.Margin != margin) textView.SetCurrentValue(MarginProperty, margin);
    }
}

internal sealed class SourceLineNumbers : FrameworkElement
{
    private readonly TextBox editor;
    private readonly Action<int> toggle;
    private readonly Action<int> edit;
    private readonly Action<int> fold;
    private readonly Func<int, int> sourceLine;
    private HashSet<int> foldLines = [];
    private Dictionary<int, string> breakpoints = [];
    private byte[] usage = [];
    private int? executionLine;
    private int lineCount;

    internal SourceLineNumbers(TextBox editor, Action<int> toggle, Action<int> edit, Action<int> fold, Func<int, int> sourceLine)
    {
        this.editor = editor;
        this.toggle = toggle;
        this.edit = edit;
        this.fold = fold;
        this.sourceLine = sourceLine;
        Cursor = Cursors.Hand;
        ToolTip = "Click to toggle a breakpoint. Right-click to edit its condition.";
        ClipToBounds = true;
        Width = 32;
        editor.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler((_, _) => InvalidateVisual()));
        editor.SizeChanged += (_, _) => InvalidateVisual();
        editor.TextChanged += (_, _) =>
        {
            lineCount = 1 + editor.Text.Count(character => character == '\n');
            Width = Math.Max(32, 18 + lineCount.ToString(CultureInfo.InvariantCulture).Length * 8);
            InvalidateVisual();
        };
    }

    internal void Mark(Dictionary<int, string> lines, int? current)
    {
        breakpoints = lines;
        executionLine = current;
        InvalidateVisual();
    }

    internal void SetUsage(byte[] marks)
    {
        usage = marks;
        InvalidateVisual();
    }

    internal byte UsageAt(int line) => line > 0 && line <= usage.Length ? usage[line - 1] : (byte)0;

    protected override HitTestResult HitTestCore(PointHitTestParameters hit) => new PointHitTestResult(this, hit.HitPoint);

    protected override void OnMouseDown(MouseButtonEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.ChangedButton is not (MouseButton.Left or MouseButton.Right)) return;
        var y = e.GetPosition(editor).Y;
        var index = editor.GetCharacterIndexFromPoint(new Point(0, y), snapToText: true);
        if (index < 0) return;
        var caret = editor.GetRectFromCharacterIndex(index);
        if (caret.IsEmpty || y < caret.Top || y > caret.Bottom) return;
        e.Handled = true;
        var line = editor.GetLineIndexFromCharacterIndex(index) + 1;
        var originalLine = sourceLine(line);
        if (e.ChangedButton == MouseButton.Left && e.GetPosition(this).X < 13 && foldLines.Contains(originalLine))
        {
            fold(originalLine);
            return;
        }
        if (e.ChangedButton == MouseButton.Right) edit(line);
        else toggle(line);
    }

    internal void SetFoldLines(IEnumerable<int> lines)
    {
        foldLines = lines.ToHashSet();
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext drawing)
    {
        base.OnRender(drawing);
        if (editor.Text.Length == 0) return;
        var first = editor.GetFirstVisibleLineIndex();
        if (first < 0) return;
        // After switching panels the viewport can still describe the
        // preceding document until WPF has laid out the new text.
        var last = Math.Min(Math.Min(lineCount, editor.LineCount) - 1, editor.GetLastVisibleLineIndex());
        var brush = (Brush)GetValue(TextElement.ForegroundProperty);
        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var typeface = new Typeface(editor.FontFamily, editor.FontStyle, editor.FontWeight, editor.FontStretch);
        for (var line = first; line <= last; line++)
        {
            var index = InspectorView.TrySourceLineIndex(editor, line);
            if (index < 0) break;
            var caret = editor.GetRectFromCharacterIndex(index);
            if (caret.IsEmpty) continue;
            var originalLine = sourceLine(line + 1);
            if (foldLines.Contains(originalLine))
            {
                var middle = caret.Y + caret.Height / 2;
                var marker = new StreamGeometry();
                using (var context = marker.Open())
                {
                    context.BeginFigure(new Point(3, middle - 4), true, true);
                    context.LineTo(new Point(9, middle), true, false);
                    context.LineTo(new Point(3, middle + 4), true, false);
                }
                marker.Freeze();
                drawing.DrawGeometry(brush, null, marker);
            }
            if (originalLine == executionLine)
                drawing.DrawRectangle(SystemColors.HighlightBrush, null, new Rect(11, caret.Y, Math.Max(0, ActualWidth - 11), caret.Height));
            var mark = UsageAt(originalLine);
            if (mark != 0)
                drawing.DrawRectangle(mark == 2 ? Brushes.DodgerBlue : Brushes.IndianRed, null,
                    new Rect(0, caret.Y, 2, caret.Height));
            if (breakpoints.TryGetValue(originalLine, out var condition))
            {
                var middle = caret.Y + caret.Height / 2;
                if (condition.Length > 0)
                    drawing.DrawRectangle(SystemParameters.HighContrast ? brush : Brushes.MediumPurple, null,
                        new Rect(2, middle - 4, 8, 8));
                else
                    drawing.DrawEllipse(SystemParameters.HighContrast ? brush : Brushes.IndianRed, null, new Point(6, middle), 4, 4);
            }
            var number = new FormattedText(originalLine.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight, typeface, editor.FontSize, originalLine == executionLine ? SystemColors.HighlightTextBrush : brush, dpi);
            drawing.DrawText(number, new Point(ActualWidth - number.Width - 5, caret.Y));
        }
    }
}
