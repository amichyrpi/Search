using System.ComponentModel;
using System.Windows.Automation;
using System.Windows.Data;
using System.Windows.Threading;

namespace Search.Windows;

internal sealed partial class InspectorView
{
    private readonly DeveloperNetworkLog networkLog = new();
    private bool recordNetwork = true;
    private bool preserveNetwork;
    private bool networkCacheDisabled;
    private bool networkCacheTouched;
    private Button networkRecord = null!;
    private readonly DockPanel networkPane = new();
    private readonly TextBox networkQuery = new();
    private readonly ListView networkList = new();
    private readonly DeveloperNetworkOverview networkOverview = new();
    private readonly HashSet<string> expandedFrames = [];
    private IReadOnlyList<NetworkFrame> networkFrames = [];
    private int networkFrameRevision;
    private bool groupByFrame;
    private double? domMark, loadMark;
    private DeveloperNetworkRequest? highlightedRequest;
    private readonly TextBox networkDetails = new()
    {
        IsReadOnly = true, IsUndoEnabled = false, IsInactiveSelectionHighlightEnabled = true,
        TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto
    };
    private DeveloperNetworkFilter networkFilter = new("");
    private DeveloperNetworkColumn networkSort = DeveloperNetworkColumn.Number;
    private readonly List<DeveloperNetworkHeaderColumn> networkHeaderColumns = [];
    private DeveloperNetworkHeaderColumn? networkHeaderSort;
    private bool networkAscending = true;
    private bool networkRefreshPending;
    private bool networkUnavailable;

    private void ClearNetwork()
    {
        if (importedRequests != null) { ShowRecording(null); return; }
        networkLog.Clear();
        ResetNetworkRange();
        RenderNetwork();
    }

    private void ToggleNetworkRecording() => SetNetworkRecording(!recordNetwork);

    private void SetNetworkRecording(bool enabled)
    {
        if (recordNetwork == enabled) return;
        recordNetwork = enabled;
        ScheduleNetworkFrames();
        networkRecord.Content = recordNetwork ? "●" : "○";
        var title = recordNetwork ? "Stop recording network log" : "Record network log";
        networkRecord.ToolTip = title;
        AutomationProperties.SetName(networkRecord, title);
    }

    private void ChangeNetworkTypeColors(bool value)
    {
        ApplyNetworkTypeColors(value);
        Target.RememberInspectorPresentation(prefs => prefs.InspectorNetworkTypeColors = value);
    }

    private void ApplyNetworkTypeColors(bool value)
    {
        if (networkOverview.ColorByType == value) return;
        networkOverview.ColorByType = value;
        RenderNetwork();
    }

    private async Task ChangeNetworkCache(bool disable)
    {
        if (dead || inspectedCore is not { } core || networkCacheDisabled == disable) return;
        networkCacheTouched = true;
        var applied = await Target.ApplyInspectorProtocolSetting(this, core, "Network.setCacheDisabled",
            new { cacheDisabled = disable });
        if (dead) return;
        if (applied) networkCacheDisabled = disable;
        else AddMessage("The cache setting is unavailable.");
    }

    private void ReleaseNetworkCache()
    {
        if (networkCacheTouched && inspectedCore is { } core)
            _ = Target.ApplyInspectorProtocolSetting(this, core, "Network.setCacheDisabled",
                new { cacheDisabled = false }, closing: true);
    }

    private void BuildNetworkPane()
    {
        SetEntry(networkQuery, "WebInspectorNetworkFilter", "Filter network requests");
        networkQuery.ToolTip = "Filter by URL, /regex/, method:GET, status-code:200, or has-response-header:content-type";
        var actions = new DockPanel { Margin = new Thickness(5, 3, 5, 3) };
        var clearRequests = Design.Button("Clear", "Clear network requests", ClearNetwork);
        networkRecord = Design.Button("●", "Stop recording network log", ToggleNetworkRecording);
        AutomationProperties.SetAutomationId(networkRecord, "WebInspectorNetworkRecord");
        actions.Children.Add(networkRecord);
        var invert = Design.Tick("Invert", false);
        invert.Margin = new Thickness(5, 0, 0, 0);
        DockPanel.SetDock(invert, Dock.Right);
        actions.Children.Add(clearRequests);
        actions.Children.Add(harButton = Design.Button("HAR", "Import or export network recording", OpenHarMenu));
        actions.Children.Add(invert);
        networkQuery.TextChanged += (_, _) => Filter();
        invert.Checked += (_, _) => Filter();
        invert.Unchecked += (_, _) => Filter();
        DockPanel.SetDock(actions, Dock.Top);
        networkPane.Children.Add(actions);
        BuildNetworkScreenshots(actions);
        actions.Children.Add(networkQuery);
        DockPanel.SetDock(networkOverview, Dock.Top);
        networkPane.Children.Add(networkOverview);
        networkOverview.Changed += RenderNetwork;

        StyleList(networkList, "WebInspectorNetworkRequests", "Network requests");
        var gridView = new GridView { AllowsColumnReorder = false };
        AddColumn("#", DeveloperNetworkColumn.Number, nameof(NetworkRow.Number), 42);
        AddColumn("Name", DeveloperNetworkColumn.Name, nameof(NetworkRow.Name), 132);
        AddColumn("Status", DeveloperNetworkColumn.Status, nameof(NetworkRow.Status), 70);
        AddColumn("Method", DeveloperNetworkColumn.Method, nameof(NetworkRow.Method), 68);
        AddColumn("Type", DeveloperNetworkColumn.Type, nameof(NetworkRow.Type), 70);
        AddColumn("Size", DeveloperNetworkColumn.Size, nameof(NetworkRow.Size), 80);
        AddColumn("Time", DeveloperNetworkColumn.Time, nameof(NetworkRow.Time), 80);
        var waterfallHeader = MakeColumnHeader("Waterfall");
        var waterfallSort = DeveloperNetworkColumn.StartTime;
        waterfallHeader.Click += (_, _) => SortBy(waterfallSort);
        var cell = new FrameworkElementFactory(typeof(NetworkWaterfall));
        cell.SetBinding(NetworkWaterfall.DataProperty, new Binding(nameof(NetworkRow.Bar)));
        gridView.Columns.Add(new GridViewColumn
        {
            Header = waterfallHeader, Width = 180, CellTemplate = new DataTemplate { VisualTree = cell }
        });
        var standardColumnCount = gridView.Columns.Count;
        var columnMenu = new ContextMenu();
        columnMenu.Opened += (_, _) =>
        {
            columnMenu.Items.Clear();
            AddHeaderMenu("Request headers", isRequest: true);
            AddHeaderMenu("Response headers", isRequest: false);
            var waterfall = new MenuItem { Header = "Waterfall" };
            foreach (var (title, sort) in new[]
            {
                ("Start Time", DeveloperNetworkColumn.StartTime), ("Response Time", DeveloperNetworkColumn.ResponseTime),
                ("End Time", DeveloperNetworkColumn.EndTime), ("Total Duration", DeveloperNetworkColumn.TotalDuration),
                ("Latency", DeveloperNetworkColumn.Latency)
            })
            {
                var option = new MenuItem { Header = title, IsChecked = networkSort == sort && networkHeaderSort == null };
                option.Click += (_, _) =>
                {
                    waterfallSort = sort;
                    waterfallHeader.ToolTip = "Sort by " + title;
                    SortBy(sort, reset: true);
                };
                waterfall.Items.Add(option);
            }
            columnMenu.Items.Add(waterfall);
            columnMenu.Items.Add(new Separator());
            AddToggle("Color-code resource types", networkOverview.ColorByType, ChangeNetworkTypeColors);
            AddToggle("Group by frame", groupByFrame, value =>
            {
                groupByFrame = value;
                RefreshNetworkFrames();
            });
            var reset = new MenuItem { Header = "Show whole recording" };
            reset.Click += (_, _) => { networkOverview.Reset(); RenderNetwork(); };
            columnMenu.Items.Add(reset);
        };
        gridView.ColumnHeaderContextMenu = columnMenu;
        networkList.View = gridView;
        networkList.SelectionChanged += NetworkSelectionChanged;
        networkList.SelectionMode = SelectionMode.Single;
        networkList.PreviewKeyDown += MoveNetworkSelection;
        var rowStyle = new Style(typeof(ListViewItem));
        rowStyle.Setters.Add(new Setter(Control.HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch));
        rowStyle.Setters.Add(new Setter(Control.BackgroundProperty, new Binding(nameof(NetworkRow.Tint))));
        networkList.ItemContainerStyle = rowStyle;
        networkList.PreviewMouseLeftButtonDown += (_, e) =>
        {
            if (NetworkRowAt(e) is not { Group: { } group }) return;
            ToggleFrame(group);
            e.Handled = true;
        };
        networkList.MouseMove += (_, e) => HighlightNetwork(Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)
            ? (NetworkRowAt(e) is { Group: null } hover ? hover.Request : null) : null);
        networkList.MouseLeave += (_, _) => HighlightNetwork(null);
        networkList.PreviewKeyUp += (_, e) =>
        {
            if (e.Key is Key.LeftShift or Key.RightShift) HighlightNetwork(null);
        };
        SetEntry(networkDetails, "WebInspectorNetworkDetails", "Network request details");
        networkDetails.FontFamily = ChromeFonts.Mono;

        var sections = new Grid();
        sections.RowDefinitions.Add(new RowDefinition { Height = new GridLength(3, GridUnitType.Star) });
        sections.RowDefinitions.Add(new RowDefinition { Height = new GridLength(2, GridUnitType.Star) });
        var responsePane = BuildResponse();
        Grid.SetRow(responsePane, 1);
        sections.Children.Add(networkList);
        sections.Children.Add(responsePane);
        networkPane.Children.Add(sections);
        ShowNetworkDetails();

        NetworkRow? NetworkRowAt(MouseEventArgs e) => e.OriginalSource is DependencyObject source &&
            ItemsControl.ContainerFromElement(networkList, source) is ListViewItem { Content: NetworkRow row } ? row : null;

        void AddToggle(string title, bool enabled, Action<bool> update)
        {
            var toggle = new MenuItem { Header = title, IsCheckable = true, IsChecked = enabled };
            toggle.Click += (_, _) => { update(toggle.IsChecked); RenderNetwork(); };
            columnMenu.Items.Add(toggle);
        }

        void Filter()
        {
            networkFilter = new DeveloperNetworkFilter(networkQuery.Text, invert.IsChecked == true);
            RenderNetwork();
        }

        void SortBy(DeveloperNetworkColumn sort, bool reset = false)
        {
            networkAscending = reset || networkHeaderSort is not null || networkSort != sort || !networkAscending;
            networkHeaderSort = null;
            networkSort = sort;
            RenderNetwork();
        }

        void AddColumn(string label, DeveloperNetworkColumn sort, string binding, double width)
        {
            var header = MakeColumnHeader(label);
            header.Click += (_, _) => SortBy(sort);
            gridView.Columns.Add(new GridViewColumn
            {
                Header = header, Width = width, DisplayMemberBinding = new Binding(binding)
            });
        }

        void AddHeaderMenu(string title, bool isRequest)
        {
            var item = new MenuItem { Header = title };
            string[] common = isRequest
                ? ["accept", "accept-encoding", "accept-language", "cache-control", "content-type", "origin", "referer", "user-agent"]
                : ["cache-control", "connection", "content-encoding", "content-length", "etag", "keep-alive", "last-modified", "server", "vary"];
            var choices = DeveloperNetworkHeaderColumn.Choices(NetworkRequests, isRequest)
                .Concat(common.Select(name => new DeveloperNetworkHeaderColumn(name, isRequest)))
                .Concat(networkHeaderColumns.Where(column => column.IsRequest == isRequest))
                .Distinct().OrderBy(column => column.Name, StringComparer.Ordinal);
            foreach (var column in choices)
            {
                var choice = new MenuItem { Header = column.Name, IsCheckable = true, IsChecked = networkHeaderColumns.Contains(column) };
                choice.Click += (_, _) =>
                {
                    if (choice.IsChecked) networkHeaderColumns.Add(column);
                    else
                    {
                        networkHeaderColumns.Remove(column);
                        if (networkHeaderSort == column) networkHeaderSort = null;
                    }
                    RebuildHeaderColumns();
                    RenderNetwork();
                };
                item.Items.Add(choice);
            }
            item.IsEnabled = item.HasItems;
            columnMenu.Items.Add(item);
        }

        void RebuildHeaderColumns()
        {
            while (gridView.Columns.Count > standardColumnCount) gridView.Columns.RemoveAt(gridView.Columns.Count - 1);
            foreach (var (column, index) in networkHeaderColumns.Select((column, index) => (column, index)))
            {
                var header = MakeColumnHeader(column.Name);
                header.ToolTip = column.IsRequest ? "Request header" : "Response header";
                header.Click += (_, _) =>
                {
                    networkAscending = networkHeaderSort != column || !networkAscending;
                    networkHeaderSort = column;
                    RenderNetwork();
                };
                gridView.Columns.Add(new GridViewColumn
                {
                    Header = header, Width = 120, DisplayMemberBinding = new Binding($"{nameof(NetworkRow.Headers)}[{index}]")
                });
            }
        }
    }

    private static GridViewColumnHeader MakeColumnHeader(string label)
    {
        var header = new GridViewColumnHeader { Content = label };
        Design.Use(header, Control.BackgroundProperty, "Frame");
        Design.Use(header, Control.ForegroundProperty, "Ink");
        return header;
    }

    private void RefreshNetworkSoon()
    {
        if (tool != InspectorTool.Network || networkRefreshPending) return;
        networkRefreshPending = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            networkRefreshPending = false;
            if (!dead && tool == InspectorTool.Network) RenderNetwork();
        });
    }

    private void RenderNetwork()
    {
        ScheduleNetworkFrames();
        var selected = networkList.SelectedItem as NetworkRow;
        var all = NetworkRequests.ToArray();
        networkOverview.Update(all, [domMark ?? double.NaN, loadMark ?? double.NaN]);
        var filtered = networkFilter.Apply(all);
        if (networkOverview.Selection is { } range) filtered = filtered.Where(range.Overlaps);
        var scale = networkOverview.Selection ?? networkOverview.Scale;
        var sorted = networkHeaderSort?.Sort(filtered, networkAscending) ??
            DeveloperNetworkColumns.Sort(filtered, networkSort, networkAscending);
        var entries = groupByFrame ? DeveloperNetworkFrameGroups.Entries(sorted.ToArray(), networkFrames,
            DeveloperNetworkFrameGroups.Main(networkFrames, all), expandedFrames) : sorted.Select(r => new NetworkEntry(r));
        var rows = entries.Select(entry => new NetworkRow(entry)
        {
            Headers = networkHeaderColumns.Select(column => entry.Group == null ? column.Value(entry.Request) : "").ToArray(),
            Bar = entry.Group == null ? new(entry.Request, scale, networkOverview.ColorByType, entry.Request.Received,
                entry.Request.Ended, DeveloperNetworkTiming.ResourceColor(entry.Request)) : null
        }).ToArray();
        if (networkList.ItemsSource is NetworkRow[] previous && previous.Length == rows.Length &&
            previous.Zip(rows).All(pair => pair.First.SameDisplay(pair.Second)))
        {
            ShowNetworkDetails();
            return;
        }
        networkList.SelectionChanged -= NetworkSelectionChanged;
        try
        {
            highlightedRequest = null;
            networkList.ItemsSource = rows;
            networkList.SelectedItem = selected is null ? null : rows.FirstOrDefault(row => selected.Group is { } group ?
                row.Group?.Id == group.Id : row.Group == null && row.Request == selected.Request);
        }
        finally { networkList.SelectionChanged += NetworkSelectionChanged; }
        ShowNetworkDetails();
    }

    private void NetworkSelectionChanged(object sender, SelectionChangedEventArgs args) => ShowNetworkDetails();

    private void ShowNetworkDetails()
    {
        var selected = networkList.SelectedItem as NetworkRow;
        if (ShowResponse(selected is { Group: null } ? selected.Request : null)) return;
        var text = selected is NetworkRow row ? row.Group?.Title ?? DeveloperNetworkDetails.Describe(row.Request, NetworkRequests)
            : networkUnavailable ? "Network requests are unavailable for this page." : "";
        if (networkDetails.Text != text) networkDetails.Text = text;
    }

    private void ResetNetworkRange()
    {
        ResetNetworkFrames();
        networkOverview.Reset();
        domMark = loadMark = null;
        expandedFrames.Clear();
    }

    private async void RefreshNetworkFrames()
    {
        var revision = ++networkFrameRevision;
        if (!groupByFrame || inspectedCore is not { } core) return;
        try
        {
            var tree = await InspectorProtocol.Call(core, "Page.getFrameTree");
            if (dead || revision != networkFrameRevision) return;
            networkFrames = DeveloperNetworkFrameGroups.Read(tree.GetProperty("frameTree"));
            RefreshNetworkSoon();
        }
        catch (Exception error) when (InspectorProtocol.Unavailable(error)) { }
    }

    private void ToggleFrame(NetworkGroup group)
    {
        if (!expandedFrames.Remove(group.Id)) expandedFrames.Add(group.Id);
        RenderNetwork();
    }

    private void MoveNetworkSelection(object sender, KeyEventArgs e)
    {
        if (networkList.SelectedItem is NetworkRow { Group: { } group } && e.Key is Key.Return or Key.Space)
        {
            ToggleFrame(group);
            e.Handled = true;
            return;
        }
        if (Keyboard.Modifiers != ModifierKeys.None) return;
        var move = e.Key switch
        {
            Key.Up => NetworkMove.Up, Key.Down => NetworkMove.Down, Key.PageUp => NetworkMove.PageUp,
            Key.PageDown => NetworkMove.PageDown, Key.Home => NetworkMove.Home, Key.End => NetworkMove.End,
            _ => (NetworkMove?)null
        };
        if (move == null) return;
        var height = (networkList.ItemContainerGenerator.ContainerFromIndex(Math.Max(0, networkList.SelectedIndex))
            as ListViewItem)?.ActualHeight ?? 22;
        var page = (int)((networkList.ActualHeight - 26) / Math.Max(1, height));
        var index = DeveloperNetworkKeyboard.Index(move.Value, networkList.SelectedIndex, networkList.Items.Count, page);
        if (index < 0) return;
        networkList.SelectedIndex = index;
        networkList.ScrollIntoView(networkList.SelectedItem);
        e.Handled = true;
    }

    private void HighlightNetwork(DeveloperNetworkRequest? request)
    {
        if (highlightedRequest == request || networkList.ItemsSource is not NetworkRow[] rows) return;
        highlightedRequest = request;
        if (request == null)
        {
            foreach (var row in rows) row.Highlight(null);
            return;
        }
        var graph = new DeveloperNetworkInitiators(NetworkRequests).Graph(request);
        foreach (var row in rows)
            row.Highlight(row.Group != null ? null :
                graph.Ancestors.Contains(row.Request) ? Brushes.SeaGreen :
                graph.Descendants.Contains(row.Request) ? Brushes.IndianRed : null);
    }

    private sealed class NetworkRow(NetworkEntry entry) : INotifyPropertyChanged
    {
        public DeveloperNetworkRequest Request => entry.Request;
        public NetworkGroup? Group => entry.Group;
        public string Status { get; } = entry.Group == null ? DeveloperNetworkColumns.Status(entry.Request) : "";
        public string Size { get; } = entry.Group == null && entry.Request.Bytes is { } bytes ?
            (bytes < 1000 ? $"{bytes:0} B" : $"{bytes / 1000:0.##} kB") : "";
        public string Time { get; } = entry.Group == null && entry.Request.Duration is { } ms ?
            (ms < 1000 ? $"{ms:0.##} ms" : $"{ms / 1000:0.##} s") : "";
        public long? Number => Group == null ? Request.Number : null;
        public string Name => Group == null ? Request.Name : $"{(Group.Expanded ? "▼" : "▶")} ({Group.Count}) {Group.Title}";
        public string Method => Group == null ? Request.Method : "";
        public string Type { get; } = entry.Group == null ? entry.Request.Type.ToLowerInvariant() : "";
        public string[] Headers { get; init; } = [];
        public NetworkWaterfall.Bar? Bar { get; init; }
        public Brush? Tint { get; private set; }
        public event PropertyChangedEventHandler? PropertyChanged;

        internal void Highlight(Brush? tint)
        {
            if (Tint == tint) return;
            Tint = tint;
            PropertyChanged?.Invoke(this, new(nameof(Tint)));
        }

        internal bool SameDisplay(NetworkRow other) => Request == other.Request && Status == other.Status &&
            Group == other.Group && Bar == other.Bar && Size == other.Size && Time == other.Time &&
            Type == other.Type && Headers.SequenceEqual(other.Headers);
    }
}
