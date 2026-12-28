using System.Windows.Data;

namespace Search.Windows;

internal sealed partial class InspectorView
{
    private readonly StackPanel networkPayload = new();
    private readonly ScrollViewer payloadScroll = new() { Visibility = Visibility.Collapsed, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
    private readonly DataGrid networkCookies = new()
    {
        Visibility = Visibility.Collapsed, IsReadOnly = true, AutoGenerateColumns = false, CanUserAddRows = false,
        HeadersVisibility = DataGridHeadersVisibility.Column, SelectionMode = DataGridSelectionMode.Extended,
        SelectionUnit = DataGridSelectionUnit.FullRow, EnableRowVirtualization = true
    };
    private readonly StackPanel initiatorActions = new() { Orientation = Orientation.Horizontal, Visibility = Visibility.Collapsed };
    private readonly ComboBox initiatorFrames = new() { MaxWidth = 340 };
    private Button showIgnoredFrames = null!;
    private bool includeIgnoredFrames;
    private IReadOnlyList<DeveloperNetworkCookie>? cookieRows;

    private void BuildRequestPanels(StackPanel controls, Grid content)
    {
        payloadScroll.Content = networkPayload;
        content.Children.Add(payloadScroll);
        StyleList(networkCookies, "WebInspectorNetworkCookies", "Request and response cookies");
        content.Children.Add(networkCookies);
        Column("Direction", nameof(DeveloperNetworkCookie.Direction), 88);
        Column("Name", nameof(DeveloperNetworkCookie.Name), 120);
        Column("Value", nameof(DeveloperNetworkCookie.Value), 160);
        Column("Domain", nameof(DeveloperNetworkCookie.Domain), 110);
        Column("Path", nameof(DeveloperNetworkCookie.Path), 60);
        Column("Expires / Max-Age", nameof(DeveloperNetworkCookie.ExpiresText), 190);
        Column("Size", nameof(DeveloperNetworkCookie.Size), 54);
        Column("HttpOnly", nameof(DeveloperNetworkCookie.HttpOnly), 74, true);
        Column("Secure", nameof(DeveloperNetworkCookie.Secure), 62, true);
        Column("SameSite", nameof(DeveloperNetworkCookie.SameSite), 75);
        Column("Priority", nameof(DeveloperNetworkCookie.Priority), 65);
        Column("Partitioned", nameof(DeveloperNetworkCookie.Partitioned), 92, true);

        void Column(string title, string property, int width, bool check = false)
        {
            DataGridBoundColumn column = check ? new DataGridCheckBoxColumn() : new DataGridTextColumn();
            column.Header = title;
            column.Binding = new Binding(property) { Mode = BindingMode.OneWay };
            column.SortMemberPath = property;
            column.Width = width;
            networkCookies.Columns.Add(column);
        }

        var menu = new ContextMenu();
        menu.Opened += (_, _) =>
        {
            menu.Items.Clear();
            var chosen = networkCookies.SelectedItems.Cast<DeveloperNetworkCookie>().ToArray();
            if (chosen.Length == 0) return;
            MenuAction(menu, "Copy", () => CopyNetwork(() => string.Join("; ", chosen.Select(c => c.Name + "=" + c.Value))));
            if (chosen.Length == 1) MenuAction(menu, "Copy value", () => CopyNetwork(() => chosen[0].Value));
        };
        menu.Closed += (_, _) => menu.Items.Clear();
        networkCookies.ContextMenu = menu;
        StyleList(initiatorFrames, "WebInspectorNetworkStack", "Request call stack");
        initiatorActions.Children.Add(initiatorFrames);
        initiatorActions.Children.Add(Design.Button("Open source", "Open initiator in Sources", () => _ = RevealInitiator()));
        showIgnoredFrames = Design.Button("Show more", "Include ignored frames", () =>
        {
            if (responseRequest is not { } current || responseSelector.SelectedItem as string != "Initiator") return;
            includeIgnoredFrames = !includeIgnoredFrames;
            ShowRequestPanel(current);
        });
        initiatorActions.Children.Add(showIgnoredFrames);
        controls.Children.Add(initiatorActions);
    }

    private async Task RevealInitiator()
    {
        if (responseRequest is not { } request || initiatorFrames.SelectedItem is not DeveloperInitiatorFrame frame) return;
        if (!await OpenLinkedSource(new(frame.Url, frame.Line, frame.Column), InspectorTool.Network, request.FrameId)
            && !dead && responseRequest == request) responseStatus.Text = "Source unavailable.";
    }

    private void ResetRequestPanels()
    {
        payloadScroll.Visibility = networkCookies.Visibility = initiatorActions.Visibility = Visibility.Collapsed;
        networkPayload.Children.Clear();
        networkCookies.ItemsSource = null;
        cookieRows = null;
        initiatorFrames.ItemsSource = null;
    }

    private bool ShowRequestPanel(DeveloperNetworkRequest request)
    {
        string text;
        switch (responseSelector.SelectedItem)
        {
            case "Payload":
                if (responseRequest == request && (!responsePending || request.IsRunning)) return true;
                responseRequest = request;
                responsePending = request.HasPostData && request.IsRunning;
                networkDetails.Visibility = Visibility.Collapsed;
                payloadScroll.Visibility = Visibility.Visible;
                _ = LoadPayload(request);
                return true;
            case "Cookies":
                responseRequest = request;
                networkDetails.Visibility = Visibility.Collapsed;
                networkCookies.Visibility = Visibility.Visible;
                var cookies = DeveloperNetworkCookie.ForDisplay(request);
                if (cookieRows == null || !cookieRows.SequenceEqual(cookies))
                {
                    cookieRows = cookies;
                    networkCookies.ItemsSource = cookies;
                    responseStatus.Text = cookies.Count == 0 ? "No cookies" : $"{cookies.Count} cookies";
                }
                return true;
            case "Raw headers":
                text = DeveloperRequestCopy.Headers(request, false) + "\r\n" + DeveloperRequestCopy.Headers(request, true);
                break;
            case "Timing":
                text = DeveloperNetworkDetails.Timing(request, networkOverview.Scale.Origin);
                if (text.Length == 0) text = "Timing unavailable.";
                break;
            case "Initiator":
                IReadOnlyList<DeveloperInitiatorFrame> stack = request.CallStack;
                if (request.CallStack.Count != 0 && importedRequests == null)
                {
                    if (responseRequest != request) includeIgnoredFrames = false;
                    var filtered = DeveloperIgnoredFrames.Filter(stack, frame =>
                        LinkedSource(new(frame.Url, frame.Line, frame.Column), request.FrameId)?.Location.Ignored == true);
                    showIgnoredFrames.Visibility = filtered.Hidden > 0 ? Visibility.Visible : Visibility.Collapsed;
                    showIgnoredFrames.Content = DeveloperIgnoredFrames.ToggleTitle(filtered.Hidden, includeIgnoredFrames);
                    if (!includeIgnoredFrames) stack = filtered.Frames;
                    initiatorActions.Visibility = Visibility.Visible;
                    var selected = initiatorFrames.SelectedItem;
                    initiatorFrames.ItemsSource = stack;
                    if (selected != null && initiatorFrames.Items.Contains(selected)) initiatorFrames.SelectedItem = selected;
                    else initiatorFrames.SelectedIndex = 0;
                }
                text = DeveloperNetworkDetails.Initiator(request, NetworkRequests, stack);
                break;
            default:
                return false;
        }
        responseRequest = request;
        if (networkDetails.Text != text) networkDetails.Text = text;
        responseSearch.Visibility = Visibility.Visible;
        return true;
    }

    private async Task LoadPayload(DeveloperNetworkRequest request)
    {
        var revision = ++responseRevision;
        networkPayload.Children.Clear();
        payloadScroll.ScrollToHome();
        if (DeveloperNetworkPayload.Query(request.Url) is string query)
            AddPayloadSection("Query string parameters", "Query", query, parameters: true);
        if (responsePending) { responseStatus.Text = "Waiting for request…"; return; }
        if (request.ImportedPostData == null && !request.HasPostData && request.ImportedFields.Count == 0)
        {
            responseStatus.Text = networkPayload.Children.Count == 0 ? "No payload" : "";
            return;
        }
        responseStatus.Text = "Loading payload…";
        var body = request.ImportedPostData ?? await ReadNetworkPostData(request);
        if (dead || revision != responseRevision || responseRequest != request) return;
        var type = request.RequestContentType ?? "";
        var form = type.Split(';')[0].Trim().Equals("application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase);
        var multipart = request.Multipart;
        var fields = request.ImportedFields;
        if (body != null && multipart) fields = DeveloperNetworkPayload.Multipart(type, body) ?? fields;
        var json = body != null && !form && !multipart && body.Length <= DeveloperNetworkBody.RenderLimit
            ? await Task.Run(() => DeveloperJsonRow.Parse(body, "application/json")) : null;
        if (dead || revision != responseRevision || responseRequest != request) return;
        responseStatus.Text = multipart && request.ImportedPostData == null && request.HasPostData
            ? "WebView2 omits uploaded file contents." : "";
        if (body == null && fields.Count == 0)
        {
            responseStatus.Text = "Request body unavailable." + (multipart ? " WebView2 omits uploaded files." : "");
            return;
        }
        AddPayloadSection(form || multipart || fields.Count != 0 ? "Form data" : "Request payload",
            "Body", body, form && body != null, fields, json);
    }

    private void AddPayloadSection(string title, string id, string? source, bool parameters,
        IReadOnlyList<DeveloperFormField>? fields = null, DeveloperJsonRow? json = null)
    {
        var panel = new StackPanel();
        var section = new Expander { Header = title, IsExpanded = true, Content = panel, Margin = new Thickness(4) };
        Design.Use(section, Control.ForegroundProperty, "Ink");
        networkPayload.Children.Add(section);
        var text = new TextBox
        {
            FontFamily = ChromeFonts.Mono, IsReadOnly = true, IsUndoEnabled = false, TextWrapping = TextWrapping.Wrap,
            MaxHeight = 440, VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };
        SetEntry(text, "WebInspectorPayload" + id, title);
        var choices = parameters ? new[] { "Decoded", "URL-encoded", "Source" } :
            json != null ? ["JSON tree", "Source"] : fields?.Count > 0 && source != null ? ["Fields", "Source"] :
            fields?.Count > 0 ? ["Fields"] : ["Source"];
        var format = new ComboBox { ItemsSource = choices, HorizontalAlignment = HorizontalAlignment.Left, MinWidth = 115 };
        StyleList(format, "WebInspectorPayload" + id + "Format", title + " format");
        if (choices.Length > 1) panel.Children.Add(format);
        panel.Children.Add(text);
        TreeView? tree = null;
        format.SelectionChanged += (_, _) =>
        {
            var showTree = format.SelectedItem is "JSON tree";
            if (showTree && tree == null && json != null)
            {
                tree = new TreeView { FontFamily = ChromeFonts.Mono, MaxHeight = 440 };
                StyleList(tree, "WebInspectorPayloadJson", "JSON request payload");
                var root = JsonItem(json);
                tree.Items.Add(root);
                root.IsExpanded = true;
                panel.Children.Add(tree);
            }
            if (tree != null) tree.Visibility = showTree ? Visibility.Visible : Visibility.Collapsed;
            text.Visibility = showTree ? Visibility.Collapsed : Visibility.Visible;
            if (showTree) return;
            var pairs = format.SelectedItem switch
            {
                "Decoded" => DeveloperNetworkPayload.Parameters(source!, true),
                "URL-encoded" => DeveloperNetworkPayload.Parameters(source!, false),
                "Fields" => fields,
                _ => null
            };
            section.Header = pairs == null ? title : $"{title} ({pairs.Count})";
            text.Text = pairs == null ? source ?? "" : string.Join(Environment.NewLine, pairs.Select(pair => pair.Display));
        };
        format.SelectedIndex = 0;
    }
}
