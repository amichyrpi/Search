using System.Windows.Data;
using System.Windows.Threading;

namespace Search.Windows;

internal sealed partial class InspectorView
{
    private readonly DeveloperNetworkLog networkLog = new();
    private readonly DockPanel networkPane = new();
    private readonly TextBox networkQuery = new();
    private readonly ListView networkList = new();
    private readonly TextBox networkDetails = new()
    {
        IsReadOnly = true, TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto
    };
    private DeveloperNetworkFilter networkFilter = new("");
    private DeveloperNetworkColumn networkSort = DeveloperNetworkColumn.Number;
    private readonly List<DeveloperNetworkHeaderColumn> networkHeaderColumns = [];
    private DeveloperNetworkHeaderColumn? networkHeaderSort;
    private bool networkAscending = true;
    private bool networkRefreshPending;
    private bool networkUnavailable;

    private void BuildNetworkPane()
    {
        SetEntry(networkQuery, "WebInspectorNetworkFilter", "Filter network requests");
        networkQuery.ToolTip = "Filter by URL, /regex/, method:GET, status-code:200, or has-response-header:content-type";
        var actions = new DockPanel { Margin = new Thickness(5, 3, 5, 3) };
        var clearRequests = Design.Button("Clear", "Clear network requests", () =>
        {
            networkLog.Clear();
            RenderNetwork();
        });
        var invert = new CheckBox { Content = "Invert", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(5, 0, 0, 0) };
        Design.Use(invert, Control.ForegroundProperty, "Ink");
        DockPanel.SetDock(invert, Dock.Right);
        actions.Children.Add(clearRequests);
        actions.Children.Add(invert);
        actions.Children.Add(networkQuery);
        networkQuery.TextChanged += (_, _) => Filter();
        invert.Checked += (_, _) => Filter();
        invert.Unchecked += (_, _) => Filter();
        DockPanel.SetDock(actions, Dock.Top);
        networkPane.Children.Add(actions);

        StyleList(networkList, "WebInspectorNetworkRequests", "Network requests");
        var gridView = new GridView { AllowsColumnReorder = false };
        AddColumn("#", DeveloperNetworkColumn.Number, nameof(NetworkRow.Number), 42);
        AddColumn("Name", DeveloperNetworkColumn.Name, nameof(NetworkRow.Name), 132);
        AddColumn("Status", DeveloperNetworkColumn.Status, nameof(NetworkRow.Status), 70);
        AddColumn("Method", DeveloperNetworkColumn.Method, nameof(NetworkRow.Method), 68);
        AddColumn("Type", DeveloperNetworkColumn.Type, nameof(NetworkRow.Type), 70);
        AddColumn("Size", DeveloperNetworkColumn.Size, nameof(NetworkRow.Size), 80);
        AddColumn("Time", DeveloperNetworkColumn.Time, nameof(NetworkRow.Time), 80);
        var standardColumnCount = gridView.Columns.Count;
        var columnMenu = new ContextMenu();
        columnMenu.Opened += (_, _) =>
        {
            columnMenu.Items.Clear();
            AddHeaderMenu("Request headers", isRequest: true);
            AddHeaderMenu("Response headers", isRequest: false);
        };
        gridView.ColumnHeaderContextMenu = columnMenu;
        networkList.View = gridView;
        networkList.SelectionChanged += NetworkSelectionChanged;
        SetEntry(networkDetails, "WebInspectorNetworkDetails", "Network request details");
        networkDetails.FontFamily = ChromeFonts.Mono;

        var sections = new Grid();
        sections.RowDefinitions.Add(new RowDefinition { Height = new GridLength(3, GridUnitType.Star) });
        sections.RowDefinitions.Add(new RowDefinition { Height = new GridLength(2, GridUnitType.Star) });
        Grid.SetRow(networkDetails, 1);
        sections.Children.Add(networkList);
        sections.Children.Add(networkDetails);
        networkPane.Children.Add(sections);
        ShowNetworkDetails();

        void Filter()
        {
            networkFilter = new DeveloperNetworkFilter(networkQuery.Text, invert.IsChecked == true);
            RenderNetwork();
        }

        void AddColumn(string label, DeveloperNetworkColumn sort, string binding, double width)
        {
            var header = MakeColumnHeader(label);
            header.Click += (_, _) =>
            {
                networkAscending = networkHeaderSort is not null || networkSort != sort || !networkAscending;
                networkHeaderSort = null;
                networkSort = sort;
                RenderNetwork();
            };
            gridView.Columns.Add(new GridViewColumn
            {
                Header = header, Width = width, DisplayMemberBinding = new Binding(binding)
            });
        }

        void AddHeaderMenu(string title, bool isRequest)
        {
            var item = new MenuItem { Header = title };
            var choices = DeveloperNetworkHeaderColumn.Choices(networkLog.Requests, isRequest)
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
        var selected = (networkList.SelectedItem as NetworkRow)?.Request;
        var filtered = networkFilter.Apply(networkLog.Requests);
        var sorted = networkHeaderSort?.Sort(filtered, networkAscending) ??
            DeveloperNetworkColumns.Sort(filtered, networkSort, networkAscending);
        var rows = sorted.Select(request => new NetworkRow(request)
        {
            Headers = networkHeaderColumns.Select(column => column.Value(request)).ToArray()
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
            networkList.ItemsSource = rows;
            networkList.SelectedItem = selected is null ? null : rows.FirstOrDefault(row => row.Request == selected);
        }
        finally { networkList.SelectionChanged += NetworkSelectionChanged; }
        ShowNetworkDetails();
    }

    private void NetworkSelectionChanged(object sender, SelectionChangedEventArgs args) => ShowNetworkDetails();

    private void ShowNetworkDetails()
    {
        var text = networkList.SelectedItem is NetworkRow row ? DeveloperNetworkDetails.Describe(row.Request)
            : networkUnavailable ? "Network requests are unavailable for this page." : "";
        if (networkDetails.Text != text) networkDetails.Text = text;
    }

    private sealed record NetworkRow(DeveloperNetworkRequest Request, string Status, string Size, string Time)
    {
        internal NetworkRow(DeveloperNetworkRequest request) : this(request, DeveloperNetworkColumns.Status(request),
            request.Bytes is { } bytes ? (bytes < 1000 ? $"{bytes:0} B" : $"{bytes / 1000:0.##} kB") : "",
            request.Duration is { } ms ? (ms < 1000 ? $"{ms:0.##} ms" : $"{ms / 1000:0.##} s") : "") { }

        public long Number => Request.Number;
        public string Name => Request.Name;
        public string Method => Request.Method;
        public string Type { get; } = Request.Type.ToLowerInvariant();
        public string[] Headers { get; init; } = [];

        internal bool SameDisplay(NetworkRow other) => Request == other.Request && Status == other.Status &&
            Size == other.Size && Time == other.Time && Type == other.Type && Headers.SequenceEqual(other.Headers);
    }
}
