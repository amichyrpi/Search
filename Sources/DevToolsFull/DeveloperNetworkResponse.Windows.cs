using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows.Automation;
using Microsoft.Win32;

namespace Search.Windows;

internal sealed partial class InspectorView
{
    private readonly ComboBox responseSelector = new() { MinWidth = 100, Margin = new Thickness(3, 0, 3, 0) };
    private readonly TextBox responseSearch = new() { Width = 104 };
    private readonly TextBlock responseStatus = new() { Margin = new Thickness(5, 0, 5, 0), VerticalAlignment = VerticalAlignment.Center };
    private readonly TreeView responseTree = new() { Visibility = Visibility.Collapsed };
    private readonly Button responseMore = new();
    private Button responsePretty = null!;
    private DeveloperSourcesFormatting? formattedResponse;
    private DeveloperNetworkRequest? responseRequest;
    private DeveloperNetworkBody? responseBody;
    private int responseLimit = DeveloperNetworkBody.RenderLimit;
    private int responseRevision;
    private int networkCopyRevision;
    private bool responsePending;
    private Button harButton = null!;
    private IReadOnlyList<DeveloperNetworkRequest>? importedRequests;
    private IEnumerable<DeveloperNetworkRequest> NetworkRequests => importedRequests ?? networkLog.Requests;

    private FrameworkElement BuildResponse()
    {
        var pane = new DockPanel();
        var controls = new StackPanel { Orientation = Orientation.Horizontal };
        responseSelector.ItemsSource = new[] { "Details", "Response", "JSON tree", "Pretty JSON", "Base64", "Hex viewer", "UTF-8",
            "Messages", "Payload", "Raw headers", "Initiator", "Timing", "Cookies", "Media preview" };
        responseSelector.SelectedIndex = 0;
        StyleList(responseSelector, "WebInspectorResponseMode", "Request details or response format");
        SetEntry(responseSearch, "WebInspectorResponseFind", "Find in response");
        responseSearch.Visibility = Visibility.Collapsed;
        responseSearch.PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            e.Handled = true;
            FindResponse(Keyboard.Modifiers.HasFlag(ModifierKeys.Shift));
        };
        responseSelector.SelectionChanged += (_, _) =>
        {
            var body = responseBody;
            ResetResponse();
            if (responseSelector.SelectedIndex is >= 1 and <= 6 || responseSelector.SelectedItem is "Media preview") responseBody = body;
            ShowNetworkDetails();
        };
        responseMore.Content = "Show more";
        responseMore.Visibility = Visibility.Collapsed;
        responseMore.Click += (_, _) =>
        {
            responseLimit += DeveloperNetworkBody.RenderLimit;
            _ = RenderResponse();
        };
        controls.Children.Add(responseSelector);
        controls.Children.Add(Design.Button("Copy", "Copy network data", OpenCopyMenu));
        responsePretty = Design.Button("{ }", "Pretty-print response", () => _ = ToggleResponseFormatting());
        AutomationProperties.SetAutomationId(responsePretty, "WebInspectorResponsePretty");
        responsePretty.Visibility = Visibility.Collapsed;
        controls.Children.Add(responsePretty);
        controls.Children.Add(responseMore);
        controls.Children.Add(responseSearch);
        var scroll = new ScrollViewer
        {
            Content = controls, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        DockPanel.SetDock(scroll, Dock.Top);
        pane.Children.Add(scroll);
        var content = new Grid();
        StyleList(responseTree, "WebInspectorResponseJson", "JSON response");
        responseTree.FontFamily = ChromeFonts.Mono;
        content.Children.Add(networkDetails);
        content.Children.Add(responseTree);
        content.Children.Add(networkPreview);
        BuildMessages(controls, content);
        BuildRequestPanels(controls, content);
        controls.Children.Add(responseStatus);
        pane.Children.Add(content);
        networkDetails.SelectionChanged += (_, _) =>
        {
            if (responseBody == null || !networkDetails.IsVisible || networkDetails.LineCount < 1) return;
            var line = networkDetails.GetLineIndexFromCharacterIndex(networkDetails.CaretIndex);
            if (line < 0) return;
            responseStatus.Text = $"Ln {line + 1}, Col {networkDetails.CaretIndex - networkDetails.GetCharacterIndexFromLineIndex(line) + 1}";
        };
        networkDetails.PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.F || Keyboard.Modifiers != ModifierKeys.Control || !responseSearch.IsVisible) return;
            e.Handled = true;
            responseSearch.Focus();
            responseSearch.SelectAll();
        };
        return pane;
    }

    private bool FindInNetworkResponse(InspectorFind find)
    {
        if (!responseSearch.IsVisible || !networkDetails.IsKeyboardFocusWithin && !responseSearch.IsKeyboardFocusWithin)
            return false;
        if (find == InspectorFind.Field)
        {
            responseSearch.Focus();
            responseSearch.SelectAll();
        }
        else FindResponse(find == InspectorFind.Previous);
        return true;
    }

    private void FindResponse(bool previous)
    {
        var text = networkDetails.Text;
        var query = responseSearch.Text;
        if (query.Length == 0 || text.Length == 0) return;
        var start = networkDetails.SelectionStart;
        var index = previous ? start == 0 ? -1 : text.LastIndexOf(query, start - 1, StringComparison.OrdinalIgnoreCase)
            : text.IndexOf(query, start + networkDetails.SelectionLength, StringComparison.OrdinalIgnoreCase);
        if (index < 0) index = previous ? text.LastIndexOf(query, StringComparison.OrdinalIgnoreCase)
            : text.IndexOf(query, StringComparison.OrdinalIgnoreCase);
        if (index < 0) { responseStatus.Text = "No matches"; return; }
        networkDetails.Select(index, query.Length);
        var line = networkDetails.GetLineIndexFromCharacterIndex(index);
        if (line >= 0) networkDetails.ScrollToLine(line);
    }

    private void ResetResponse()
    {
        responseRevision++;
        responseBody = null;
        formattedResponse = null;
        responsePretty.Visibility = Visibility.Collapsed;
        responseRequest = null;
        ResetMessages();
        ResetRequestPanels();
        responsePending = false;
        responseLimit = DeveloperNetworkBody.RenderLimit;
        responseTree.Items.Clear();
        networkPreview.Source = null;
        networkPreview.Visibility = Visibility.Collapsed;
        responseTree.Visibility = responseMore.Visibility = responseSearch.Visibility = Visibility.Collapsed;
        networkDetails.Visibility = Visibility.Visible;
        networkDetails.TextWrapping = TextWrapping.Wrap;
        networkDetails.HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
        responseStatus.Text = "";
        responseSearch.Clear();
    }

    private bool ShowResponse(DeveloperNetworkRequest? request)
    {
        if (responseRequest != request && responseRequest != null) ResetResponse();
        if (request == null || responseSelector.SelectedIndex <= 0) return false;
        if (ShowRequestPanel(request)) return true;
        if (responseSelector.SelectedItem is "Messages")
        {
            responseRequest = request;
            RenderMessages();
            return true;
        }
        if (responseRequest == request && (!responsePending || request.IsRunning)) return true;
        responseRequest = request;
        responsePending = request.IsRunning;
        networkDetails.TextWrapping = TextWrapping.NoWrap;
        networkDetails.HorizontalScrollBarVisibility = ScrollBarVisibility.Auto;
        networkDetails.Text = responsePending ? "Waiting for response…" : "Loading response…";
        if (!responsePending) _ = RenderResponse();
        return true;
    }

    private DeveloperBinaryMode BinaryMode => responseSelector.SelectedIndex switch
    {
        4 => DeveloperBinaryMode.Base64,
        5 => DeveloperBinaryMode.Hex,
        _ => DeveloperBinaryMode.Utf8
    };

    private static string? ResponseLanguage(DeveloperNetworkRequest request)
    {
        if (request.MimeType?.Contains("json", StringComparison.OrdinalIgnoreCase) == true) return "json";
        var type = DeveloperNetworkBody.ResourceType(request.MimeType);
        if (type == "Document") return "html";
        if (type == "Script") return "js";
        if (type == "Stylesheet") return "css";
        if (!Uri.TryCreate(request.Url, UriKind.Absolute, out var address)) return null;
        return Path.GetExtension(address.AbsolutePath).ToLowerInvariant() switch
        {
            ".js" or ".mjs" or ".cjs" => "js", ".css" => "css", ".json" => "json",
            ".html" or ".htm" or ".svg" or ".xml" => "html", _ => null
        };
    }

    private void UpdateResponseFormatButton()
    {
        var raw = formattedResponse == null;
        responsePretty.Content = raw ? "{ }" : "Raw";
        var label = raw ? "Pretty-print response" : "Show original response";
        responsePretty.ToolTip = label;
        AutomationProperties.SetName(responsePretty, label);
        responsePretty.IsEnabled = true;
        responsePretty.Visibility = Visibility.Visible;
    }

    private async Task ToggleResponseFormatting()
    {
        if (dead || !responsePretty.IsEnabled || responseSelector.SelectedItem is not "Response" ||
            responseRequest is not { } request || ResponseLanguage(request) is not { } language) return;
        var revision = ++responseRevision;
        var original = formattedResponse;
        var start = networkDetails.SelectionStart;
        var end = start + networkDetails.SelectionLength;
        responsePretty.IsEnabled = false;
        try
        {
            if (original == null)
            {
                var text = networkDetails.Text;
                var formatted = await Task.Run(() => new DeveloperSourcesFormatting(text, language));
                if (dead || revision != responseRevision) return;
                formattedResponse = formatted;
                networkDetails.Text = formatted.Text;
                // Map the last selected character, not the following space
                // that the formatter may have removed or inserted.
                end = end > start ? formatted.ToFormatted(end - 1) + 1 : formatted.ToFormatted(start);
                start = formatted.ToFormatted(start);
            }
            else
            {
                formattedResponse = null;
                networkDetails.Text = original.Original;
                end = end > start ? original.ToOriginal(end - 1) + 1 : original.ToOriginal(start);
                start = original.ToOriginal(start);
            }
            networkDetails.Select(start, Math.Max(0, end - start));
            var line = networkDetails.GetLineIndexFromCharacterIndex(start);
            if (line >= 0) networkDetails.ScrollToLine(line);
        }
        catch (InvalidOperationException)
        {
            if (!dead && revision == responseRevision) responseStatus.Text = "Response exceeds the formatting limit.";
        }
        finally
        {
            if (!dead && revision == responseRevision) UpdateResponseFormatButton();
        }
    }

    private async Task RenderResponse()
    {
        if (responseRequest is not { } request) return;
        var revision = ++responseRevision;
        var document = Target.InspectorDocument;
        bool Current() => !dead && revision == responseRevision && responseRequest == request &&
            (request.ImportedBody != null || CurrentDocument(document));
        try
        {
            var body = await ReadResponseBody(request);
            if (!Current()) return;
            if (body == null) { networkDetails.Text = "Response body unavailable for this request."; return; }
            if (responseSelector.SelectedItem is "Media preview")
            {
                var kind = NetworkMediaType(request.MimeType, request.Url);
                ImageSource? preview = null;
                if (kind is "Image" or "Audio" && body.Length <= 4 * 1024 * 1024)
                {
                    preview = await Task.Run<ImageSource?>(() =>
                    {
                        var bytes = Convert.FromBase64String(body.Format(DeveloperBinaryMode.Base64));
                        return kind == "Image" ? DeveloperPerformanceCapture.Preview(bytes) : WavePreview(bytes);
                    });
                    if (!Current()) return;
                }
                responseBody = body;
                responseStatus.Text = $"{kind} · {request.MimeType} · {body.Length:N0} bytes";
                if (preview == null)
                    networkDetails.Text = "Preview supports JPEG, PNG and 16-bit PCM waveforms up to 4 MiB.";
                else
                {
                    networkDetails.Visibility = Visibility.Collapsed;
                    networkPreview.Source = preview;
                    networkPreview.Visibility = Visibility.Visible;
                }
                return;
            }
            var format = responseSelector.SelectedIndex;
            var mode = BinaryMode;
            var limit = responseLimit;
            var display = await Task.Run(() =>
            {
                var text = body.Format(mode, limit);
                var json = format is 2 or 3 && body.Length <= limit ? DeveloperJsonRow.Parse(text, request.MimeType) : null;
                if (format == 3 && json != null) text = json.Pretty();
                return (text, json);
            });
            if (!Current()) return;
            responseBody = body;
            if (format == 2 && display.json != null)
            {
                networkDetails.Visibility = responseSearch.Visibility = Visibility.Collapsed;
                responseTree.Visibility = Visibility.Visible;
                var root = JsonItem(display.json);
                responseTree.Items.Add(root);
                root.IsExpanded = true;
            }
            else
            {
                networkDetails.Text = display.text;
                networkDetails.ScrollToHome();
                if (format == 1 && body.Length is > 0 and <= SourceTextLimit && ResponseLanguage(request) != null)
                    UpdateResponseFormatButton();
                responseSearch.Visibility = Visibility.Visible;
                responseStatus.Text = body.Length > limit ? $"{limit:N0} of {body.Length:N0} bytes" :
                    format is 2 or 3 && display.json == null ? "Showing original" : $"{body.Length:N0} bytes";
            }
            responseMore.Visibility = body.Length > limit ? Visibility.Visible : Visibility.Collapsed;
        }
        catch (Exception error) when (InspectorProtocol.Unavailable(error) || error is FormatException or InvalidDataException)
        {
            if (Current()) networkDetails.Text = "Response body unavailable for this request.";
        }
    }

    private async Task<DeveloperNetworkBody?> ReadResponseBody(DeveloperNetworkRequest request)
    {
        if (responseRequest == request && responseBody != null) return responseBody;
        if (request.ImportedBody != null) return request.ImportedBody;
        if (request.ResponseId is not string requestId || inspectedCore is not { } core) return null;
        var response = await InspectorProtocol.Call(core, "Network.getResponseBody", new { requestId });
        return new DeveloperNetworkBody(response.GetProperty("body").GetString()!, response.GetProperty("base64Encoded").GetBoolean());
    }

    private TreeViewItem JsonItem(DeveloperJsonRow row, TextBlock? copyStatus = null)
    {
        var item = new TreeViewItem { Header = row.Label, Tag = row };
        if (row.Expandable)
        {
            item.Items.Add("…");
            item.PreviewMouseLeftButtonDown += (_, e) =>
            {
                for (var hit = e.OriginalSource as Visual; hit != null; hit = VisualTreeHelper.GetParent(hit) as Visual)
                {
                    if (hit is System.Windows.Controls.Primitives.ButtonBase) return;
                    if (hit is not TreeViewItem target) continue;
                    if (target != item) return;
                    e.Handled = true;
                    item.IsSelected = true;
                    item.Focus();
                    if (Keyboard.Modifiers.HasFlag(ModifierKeys.Alt)) Expand(item, !item.IsExpanded, includeRoot: true);
                    else item.IsExpanded = !item.IsExpanded;
                    break;
                }
            };
            item.Expanded += (_, args) =>
            {
                if (args.OriginalSource != item || item.Items.Count != 1 || item.Items[0] is not string) return;
                item.Items.Clear();
                // Arrays have range nodes. A flat object may have tens of thousands of keys.
                var children = row.Children().GetEnumerator();
                if (children.MoveNext()) AppendPage();
                else children.Dispose();

                void AppendPage()
                {
                    for (var index = 0; index < 200; index++)
                    {
                        item.Items.Add(JsonItem(children.Current, copyStatus));
                        if (children.MoveNext()) continue;
                        children.Dispose();
                        return;
                    }
                    var more = new Button { Content = "Show more properties" };
                    more.Click += (_, e) =>
                    {
                        e.Handled = true;
                        if (!more.IsEnabled || item.Items[^1] != more) return;
                        more.IsEnabled = false;
                        item.Items.Remove(more);
                        AppendPage();
                    };
                    item.Items.Add(more);
                }
            };
        }
        var menu = new ContextMenu();
        if (!row.Range)
        {
            MenuAction(menu, "Copy value", () => CopyNetwork(row.CopyValue, copyStatus));
            if (row.Path.Length > 0) MenuAction(menu, "Copy property path", () => CopyNetwork(() => row.Path, copyStatus));
            if (row.Kind is JsonValueKind.Object or JsonValueKind.Array)
                MenuAction(menu, "Copy object", () => CopyNetwork(row.Pretty, copyStatus));
        }
        if (row.Expandable)
        {
            if (menu.Items.Count > 0) menu.Items.Add(new Separator());
            MenuAction(menu, "Expand recursively", () => Expand(item, true));
            MenuAction(menu, "Collapse children", () => Expand(item, false));
        }
        item.ContextMenu = menu;
        return item;

        static void Expand(TreeViewItem root, bool open, bool includeRoot = false)
        {
            var stack = new Stack<TreeViewItem>();
            stack.Push(root);
            var remaining = 10_000;
            while (remaining > 0 && stack.TryPop(out var current))
            {
                if (current != root || open || includeRoot) current.IsExpanded = open;
                remaining -= Math.Max(1, current.Items.Count);
                foreach (var child in current.Items.OfType<TreeViewItem>())
                    if (child.HasItems) stack.Push(child);
            }
        }
    }

    private static void MenuAction(ItemsControl menu, string title, Action run)
    {
        var entry = new MenuItem { Header = title };
        entry.Click += (_, _) => run();
        menu.Items.Add(entry);
    }

#if SEARCH_SMOKE_TESTS
    internal Action<string>? NetworkCopySink { get; set; }
#endif

    private void CopyNetwork(Func<string> format, TextBlock? copyStatus = null)
    {
        networkCopyRevision++;
        try
        {
            var text = format();
#if SEARCH_SMOKE_TESTS
            if (NetworkCopySink != null) { NetworkCopySink(text); return; }
#endif
            Clipboard.SetText(text);
        }
        catch (Exception error) when (error is COMException or InvalidDataException or ArgumentException)
        { (copyStatus ?? responseStatus).Text = "Could not copy."; }
    }

    internal async Task<DeveloperNetworkRequest?> SelectedRequestForCopy()
    {
        if (networkList.SelectedItem is not NetworkRow { Group: null } selected) return null;
        return await RequestForCopy(selected.Request);
    }

    private async Task<DeveloperNetworkRequest?> RequestForCopy(DeveloperNetworkRequest request, bool listed = false)
    {
        if (request.ImportedFields.Count > 0 && request.ImportedPostData == null) return null;
        if (!request.HasPostData || request.ImportedPostData != null) return request;
        // The protocol omits files from multipart uploads. Don't generate a
        // replay command with a partial upload or a different redirect's body.
        if (request.Multipart) return null;
        return await ReadNetworkPostData(request, listed) is string body ? request.ForCopy(body) : null;
    }

    private async Task<string?> ReadNetworkPostData(DeveloperNetworkRequest request, bool listed = false)
    {
        if (request.ResponseId is not string requestId || inspectedCore is not { } core) return null;
        var document = Target.InspectorDocument;
        try
        {
            var result = await InspectorProtocol.Call(core, "Network.getRequestPostData", new { requestId });
            return !dead && CurrentDocument(document) && request.ResponseId == requestId &&
                (listed || networkList.SelectedItem is NetworkRow row && row.Request == request) &&
                result.GetProperty("postData").GetString() is string body
                ? body : null;
        }
        catch (Exception error) when (InspectorProtocol.Unavailable(error)) { return null; }
    }

    private void OpenCopyMenu()
    {
        if (NetworkCopyMenu() is { } menu) menu.IsOpen = true;
    }

    internal ContextMenu? NetworkCopyMenu()
    {
        if (networkList.SelectedItem is not NetworkRow { Group: null } selected) return null;
        var request = selected.Request;
        var document = Target.InspectorDocument;
        var recording = importedRequests;
        var listed = ListedRequests(NetworkRequests).ToArray();
        bool Current() => !dead && recording == importedRequests && (recording != null || CurrentDocument(document)) &&
            networkList.SelectedItem is NetworkRow { Group: null } current && current.Request == request;
        var menu = new ContextMenu { PlacementTarget = responseSelector };
        void Add(string name, Func<string> value) => MenuAction(menu, name, () => { if (Current()) CopyNetwork(value); });
        Add("Copy URL", () => request.Url);
        Add("Copy request headers", () => DeveloperRequestCopy.Headers(request, false));
        Add("Copy response headers", () => DeveloperRequestCopy.Headers(request, true));
        if (request.ImportedBody != null || request.ResponseId != null)
            MenuAction(menu, "Copy response", async () =>
            {
                if (!Current()) return;
                var revision = ++networkCopyRevision;
                try
                {
                    var body = await ReadResponseBody(request);
                    if (body != null && Current() && revision == networkCopyRevision)
                    {
                        CopyNetwork(body.CopyResponse);
                        return;
                    }
                }
                catch (Exception error) when (InspectorProtocol.Unavailable(error) || error is FormatException) { }
                if (Current() && revision == networkCopyRevision) responseStatus.Text = "Response body unavailable.";
            });
        if (request.CallStack.Count != 0)
            Add("Copy stack trace", () => string.Join(Environment.NewLine, request.CallStack.Select(frame => frame.Text)));
        void Command(string name, Func<DeveloperNetworkRequest, string> format, string? separator = null) => MenuAction(menu, name, async () =>
        {
            if (!Current()) return;
            var revision = ++networkCopyRevision;
            var text = new StringBuilder();
            foreach (var row in separator == null ? new[] { request } : listed)
            {
                if (separator != null && row.Url.StartsWith("blob:", StringComparison.OrdinalIgnoreCase)) continue;
                var copy = await RequestForCopy(row, listed: separator != null);
                if (!Current() || revision != networkCopyRevision) return;
                if (copy == null) { responseStatus.Text = "Complete request body unavailable."; return; }
                if (text.Length != 0) text.Append(separator);
                text.Append(format(copy));
                if (text.Length > 16 * DeveloperNetworkBody.RenderLimit)
                {
                    responseStatus.Text = "Requests are too large to copy.";
                    return;
                }
            }
            if (text.Length > 0) CopyNetwork(text.ToString);
            else responseStatus.Text = "No requests can be copied.";
        });
        Command("Copy as cURL (bash)", DeveloperRequestCopy.Curl);
        Command("Copy as PowerShell", DeveloperRequestCopy.PowerShell);
        Command("Copy as fetch", row => DeveloperRequestCopy.Fetch(row));
        Command("Copy as fetch (Node.js)", row => DeveloperRequestCopy.Fetch(row, true));
        if (responseRequest == request && responseBody is { } body)
        {
            Add("Copy as Base64", () => body.Format(DeveloperBinaryMode.Base64));
            Add("Copy as Hex", () => body.Format(DeveloperBinaryMode.Hex));
            Add("Copy as UTF-8", () => body.Format(DeveloperBinaryMode.Utf8));
        }
        menu.Items.Add(new Separator());
        var prefix = !string.IsNullOrWhiteSpace(networkQuery.Text) || networkOverview.Selection != null
            ? "Copy all listed " : "Copy all ";
        Add(prefix + "URLs", () => string.Join("\n", listed.Select(row => row.Url)));
        Command(prefix + "as cURL (bash)", DeveloperRequestCopy.Curl, " ;\n");
        Command(prefix + "as PowerShell", DeveloperRequestCopy.PowerShell, ";\r\n");
        Command(prefix + "as fetch", row => DeveloperRequestCopy.Fetch(row), "\n");
        Command(prefix + "as fetch (Node.js)", row => DeveloperRequestCopy.Fetch(row, true), "\n");
        Add(prefix + "as HAR (sanitized)", () => Encoding.UTF8.GetString(DeveloperHar.Export(listed)));
        Add(prefix + "as HAR (with sensitive data)", () => Encoding.UTF8.GetString(DeveloperHar.Export(listed, sensitive: true)));
        return menu;
    }

    private void OpenHarMenu()
    {
        var menu = new ContextMenu { PlacementTarget = harButton };
        MenuAction(menu, "Import HAR…", () => _ = TransferHar(true));
        MenuAction(menu, "Export HAR (omit cookies, auth headers and bodies)…", () => _ = TransferHar(false));
        if (importedRequests != null)
            MenuAction(menu, "Return to live requests", () => ShowRecording(null));
        menu.IsOpen = true;
    }

    private void ShowRecording(IReadOnlyList<DeveloperNetworkRequest>? rows)
    {
        importedRequests = rows;
        harButton.Content = rows == null ? "HAR" : "Imported HAR";
        ResetNetworkRange();
        ResetResponse();
        networkQuery.Clear();
        RenderNetwork();
    }

    private async Task TransferHar(bool import)
    {
        const string filter = "HTTP Archive|*.har";
        FileDialog picker = import ? new OpenFileDialog { Filter = filter } :
            new SaveFileDialog { Filter = filter, DefaultExt = ".har", FileName = "Network.har" };
        if (picker.ShowDialog(Window.GetWindow(this)) != true || dead) return;
        try
        {
            if (import)
            {
                await using var file = File.OpenRead(picker.FileName);
                if (file.Length > 32 * 1024 * 1024) throw new InvalidDataException("HAR exceeds 32 MiB.");
                var bytes = new byte[file.Length];
                await file.ReadExactlyAsync(bytes);
                var rows = await Task.Run(() => DeveloperHar.Import(bytes));
                if (!dead) ShowRecording(rows);
            }
            else
            {
                var bytes = DeveloperHar.Export(NetworkRequests);
                await File.WriteAllBytesAsync(picker.FileName, bytes);
            }
        }
        catch (Exception error) when (error is IOException or InvalidDataException or JsonException or UnauthorizedAccessException
            or FormatException or InvalidOperationException or ArgumentException)
        {
            if (!dead) responseStatus.Text = import ? "Could not load HAR (32 MiB limit)." : "Could not save HAR.";
        }
    }
}
