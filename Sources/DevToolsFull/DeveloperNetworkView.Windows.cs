using System.ComponentModel;
using System.Windows.Automation;
using System.Windows.Controls.Primitives;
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
    private readonly ListBox networkSuggestions = new() { Visibility = Visibility.Collapsed, MaxHeight = 108, Focusable = false };
    private readonly ListView networkList = new();
    private readonly DeveloperNetworkOverview networkOverview = new();
    private readonly HashSet<string> expandedFrames = [];
    private IReadOnlyList<NetworkFrame> networkFrames = [];
    private int networkFrameRevision;
    private bool groupByFrame;
    private bool bigNetworkRows;
    private double? domMark, loadMark;
    private DeveloperNetworkRequest? highlightedRequest;
    private readonly TextBox networkDetails = new()
    {
        IsReadOnly = true, IsUndoEnabled = false, IsInactiveSelectionHighlightEnabled = true,
        TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto
    };
    private DeveloperNetworkFilter networkFilter = new("");
    private DeveloperNetworkColumn networkSort = DeveloperNetworkColumn.Number;
    private readonly List<DeveloperNetworkColumn> networkFields = [];
    private readonly List<DeveloperNetworkHeaderColumn> networkHeaderColumns = [];
    private DeveloperNetworkHeaderColumn? networkHeaderSort;
    private bool networkAscending = true;
    private bool networkRefreshPending;
    private bool networkUnavailable;
    private Action<DeveloperNetworkLayout?>? applyNetworkLayout;

    private void ApplyNetworkPreferences(Preferences prefs)
    {
        applyNetworkLayout?.Invoke(prefs.InspectorNetworkColumns);
        ApplyNetworkProfiles(prefs.InspectorThrottleProfiles);
    }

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
        PaintNetworkRecording();
    }

    private void PaintNetworkRecording()
    {
        var indicator = (System.Windows.Shapes.Ellipse)networkRecord.Content;
        Design.Use(indicator, System.Windows.Shapes.Shape.StrokeProperty, recordNetwork ? "InspectorRecording" : "Ink");
        if (recordNetwork) Design.Use(indicator, System.Windows.Shapes.Shape.FillProperty, "InspectorRecording");
        else indicator.Fill = Brushes.Transparent;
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
        if (conditionsCache != null) conditionsCache.IsChecked = networkCacheDisabled;
    }

    private void ReleaseNetworkCache()
    {
        if (networkCacheTouched && inspectedCore is { } core)
            _ = Target.ApplyInspectorProtocolSetting(this, core, "Network.setCacheDisabled",
                new { cacheDisabled = false }, closing: true);
    }

    private void UpdateNetworkSuggestions()
    {
        var choices = networkQuery.IsKeyboardFocused ? DeveloperNetworkFilter.Suggestions(networkQuery.Text, NetworkRequests, 12) : [];
        networkSuggestions.ItemsSource = choices;
        networkSuggestions.Visibility = choices.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (choices.Length != 0) networkSuggestions.SelectedIndex = 0;
    }

    private void CompleteNetworkFilter(string choice)
    {
        networkQuery.Text = DeveloperNetworkFilter.Complete(networkQuery.Text, choice);
        networkQuery.CaretIndex = networkQuery.Text.Length;
    }

    private bool NetworkSuggestionKey(Key key, ModifierKeys modifiers)
    {
        if (modifiers != ModifierKeys.None || !networkQuery.IsKeyboardFocused || !networkSuggestions.IsVisible ||
            networkSuggestions.SelectedItem is not string choice) return false;
        if (key == Key.Escape) networkSuggestions.Visibility = Visibility.Collapsed;
        else if (key == Key.Tab || key == Key.Enter || key == Key.Right && networkQuery.CaretIndex == networkQuery.Text.Length)
            CompleteNetworkFilter(choice);
        else if (key is Key.Up or Key.Down)
        {
            var count = networkSuggestions.Items.Count;
            networkSuggestions.SelectedIndex = (networkSuggestions.SelectedIndex + (key == Key.Up ? -1 : 1) + count) % count;
            networkSuggestions.ScrollIntoView(networkSuggestions.SelectedItem);
        }
        else return false;
        return true;
    }

    private void BuildNetworkPane()
    {
        SetEntry(networkQuery, "WebInspectorNetworkFilter", "Filter network requests");
        networkQuery.ToolTip = "Filter by URL, /regex/, method:GET, status-code:200, has-overrides:yes or has-response-header:content-type";
        var toolbar = new DockPanel { Margin = new Thickness(5, 3, 5, 3) };
        var actions = new WrapPanel();
        toolbar.Children.Add(actions);
        toolbar.SizeChanged += (_, e) => DockPanel.SetDock(actions, e.NewSize.Width < 430 ? Dock.Top : Dock.Left);
        var clearRequests = Design.Button("Clear", "Clear network requests", ClearNetwork);
        networkRecord = Design.Button(new System.Windows.Shapes.Ellipse { Width = 10, Height = 10, StrokeThickness = 1.5 },
            "Stop recording network log", ToggleNetworkRecording);
        PaintNetworkRecording();
        AutomationProperties.SetAutomationId(networkRecord, "WebInspectorNetworkRecord");
        actions.Children.Add(networkRecord);
        var invert = Design.Tick("Invert", false);
        invert.Margin = new Thickness(5, 0, 0, 0);
        DockPanel.SetDock(invert, Dock.Right);
        actions.Children.Add(clearRequests);
        actions.Children.Add(harButton = Design.Button("HAR", "Import or export network recording", OpenHarMenu));
        toolbar.Children.Add(invert);
        networkQuery.TextChanged += (_, _) => { Filter(); UpdateNetworkSuggestions(); };
        networkQuery.GotKeyboardFocus += (_, _) => UpdateNetworkSuggestions();
        networkQuery.LostKeyboardFocus += (_, _) => UpdateNetworkSuggestions();
        networkQuery.PreviewKeyDown += (_, e) => { if (NetworkSuggestionKey(e.Key, Keyboard.Modifiers)) e.Handled = true; };
        invert.Checked += (_, _) => Filter();
        invert.Unchecked += (_, _) => Filter();
        DockPanel.SetDock(toolbar, Dock.Top);
        networkPane.Children.Add(toolbar);
        StyleList(networkSuggestions, "NetworkFilterSuggestions", "Network filter suggestions");
        networkSuggestions.PreviewMouseLeftButtonDown += (_, e) =>
        {
            if (e.OriginalSource is DependencyObject hit &&
                ItemsControl.ContainerFromElement(networkSuggestions, hit) is ListBoxItem { Content: string choice })
            {
                e.Handled = true;
                CompleteNetworkFilter(choice);
            }
        };
        DockPanel.SetDock(networkSuggestions, Dock.Top);
        networkPane.Children.Add(networkSuggestions);
        var editor = new Border { Visibility = Visibility.Collapsed, Margin = new Thickness(6) };
        DockPanel.SetDock(editor, Dock.Top);
        networkPane.Children.Add(editor);
        BuildNetworkScreenshots(actions);
        toolbar.Children.Add(networkQuery);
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
        waterfallHeader.Tag = DeveloperNetworkColumn.StartTime;
        var waterfallSort = DeveloperNetworkColumn.StartTime;
        waterfallHeader.Click += (_, _) => SortBy(waterfallSort);
        var cell = new FrameworkElementFactory(typeof(NetworkWaterfall));
        cell.SetBinding(NetworkWaterfall.DataProperty, new Binding(nameof(NetworkRow.Bar)));
        gridView.Columns.Add(new GridViewColumn
        {
            Header = waterfallHeader, Width = 180, CellTemplate = new DataTemplate { VisualTree = cell }
        });
        var defaults = gridView.Columns.Select(column => (Column: column, Width: column.Width)).ToArray();
        var hidden = new HashSet<GridViewColumn>();
        var customHeaders = new List<string>();
        var widths = new Dictionary<string, double>();
        DeveloperNetworkLayout? savedLayout = null;
        (DeveloperNetworkColumn Key, string Title, int Width)[] fields =
        [
            (DeveloperNetworkColumn.Path, "Path", 160), (DeveloperNetworkColumn.Url, "URL", 230),
            (DeveloperNetworkColumn.Protocol, "Protocol", 80), (DeveloperNetworkColumn.Scheme, "Scheme", 72),
            (DeveloperNetworkColumn.Domain, "Domain", 120), (DeveloperNetworkColumn.RemoteAddress, "Remote address", 132),
            (DeveloperNetworkColumn.MimeType, "MIME type", 142), (DeveloperNetworkColumn.Initiator, "Initiator", 160),
            (DeveloperNetworkColumn.Cookies, "Cookies", 74), (DeveloperNetworkColumn.SetCookies, "Set cookies", 90),
            (DeveloperNetworkColumn.Priority, "Priority", 84), (DeveloperNetworkColumn.ConnectionId, "Connection ID", 110),
            (DeveloperNetworkColumn.HasOverrides, "Has overrides", 126),
            (DeveloperNetworkColumn.RenderBlocking, "Render blocking", 152)
        ];
        var columnMenu = new ContextMenu();
        columnMenu.Opened += (_, _) =>
        {
            PopulateColumns(columnMenu);
            columnMenu.Items.Add(new Separator());
            AddToggle("Color-code resource types", networkOverview.ColorByType, ChangeNetworkTypeColors);
            AddToggle("Big request rows", bigNetworkRows, value =>
            {
                bigNetworkRows = value;
                SaveLayout();
            });
            AddToggle("Group by frame", groupByFrame, value =>
            {
                groupByFrame = value;
                SaveLayout();
                RefreshNetworkFrames();
            });
            MenuAction(columnMenu, "Show whole recording", () => { networkOverview.Reset(); RenderNetwork(); });
        };
        void PopulateColumns(ItemsControl target)
        {
            target.Items.Clear();
            AddHeaderMenu(target, "Request headers", isRequest: true);
            AddHeaderMenu(target, "Response headers", isRequest: false);
            var columns = new MenuItem { Header = "Columns" };
            foreach (var (column, _) in defaults)
            {
                var header = (GridViewColumnHeader)column.Header;
                if (header.Tag is DeveloperNetworkColumn.Name) continue;
                var toggle = new MenuItem { Header = header.Content, IsCheckable = true, IsChecked = !hidden.Contains(column) };
                toggle.Click += (_, _) =>
                {
                    if (toggle.IsChecked) hidden.Remove(column);
                    else
                    {
                        hidden.Add(column);
                        ResetSort(header == waterfallHeader ? waterfallSort : (DeveloperNetworkColumn)header.Tag);
                    }
                    RebuildColumns();
                };
                columns.Items.Add(toggle);
            }
            columns.Items.Add(new Separator());
            foreach (var (key, title, _) in fields)
            {
                var toggle = new MenuItem { Header = title, IsCheckable = true, IsChecked = networkFields.Contains(key) };
                toggle.Click += (_, _) =>
                {
                    if (toggle.IsChecked) networkFields.Add(key);
                    else { networkFields.Remove(key); ResetSort(key); }
                    RebuildColumns();
                };
                columns.Items.Add(toggle);
            }
            target.Items.Add(columns);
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
                    if (hidden.Remove(defaults[^1].Column)) RebuildColumns();
                    SortBy(sort, reset: true);
                };
                waterfall.Items.Add(option);
            }
            target.Items.Add(waterfall);
            MenuAction(target, "Reset columns", () =>
            {
                hidden.Clear();
                networkFields.Clear();
                networkHeaderColumns.Clear();
                widths.Clear();
                foreach (var (column, width) in defaults) column.Width = width;
                waterfallSort = DeveloperNetworkColumn.StartTime;
                waterfallHeader.ToolTip = null;
                networkHeaderSort = null;
                networkSort = DeveloperNetworkColumn.Number;
                networkAscending = true;
                RebuildColumns();
            });
        }
        gridView.ColumnHeaderContextMenu = columnMenu;
        networkList.View = gridView;
        networkList.SelectionChanged += NetworkSelectionChanged;
        networkList.SelectionMode = SelectionMode.Single;
        networkList.PreviewKeyDown += MoveNetworkSelection;
        var rowStyle = new Style(typeof(ListViewItem), TryFindResource(typeof(ListViewItem)) as Style);
        var headerOptions = new MenuItem { Header = "Header Options" };
        var rowMenu = new ContextMenu { Items = { headerOptions } };
        rowMenu.Opened += (_, _) => PopulateColumns(headerOptions);
        rowStyle.Setters.Add(new Setter(ContextMenuProperty, rowMenu));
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
        networkList.AddHandler(Thumb.DragCompletedEvent, new DragCompletedEventHandler((_, args) =>
        {
            if (args.OriginalSource is not Thumb { TemplatedParent: GridViewColumnHeader } || args.Canceled) return;
            foreach (var column in gridView.Columns)
            {
                if (double.IsFinite(column.Width)) widths[WidthKey(column)] = column.Width;
                else widths.Remove(WidthKey(column));
            }
            SaveLayout();
        }), handledEventsToo: true);
        applyNetworkLayout = layout =>
        {
            if (ReferenceEquals(savedLayout, layout)) return;
            savedLayout = layout;
            hidden.Clear();
            widths.Clear();
            foreach (var (column, width) in defaults)
            {
                var key = (DeveloperNetworkColumn)((GridViewColumnHeader)column.Header).Tag;
                if (key != DeveloperNetworkColumn.Name && layout?.Hidden?.Contains(key) == true) hidden.Add(column);
                column.Width = width;
            }
            networkFields.Clear();
            networkFields.AddRange(fields.Select(field => field.Key).Where(key => layout?.Fields?.Contains(key) == true));
            networkHeaderColumns.Clear();
            customHeaders.Clear();
            if (layout != null) customHeaders.AddRange(layout.CustomHeaderNames());
            if (layout != null) networkHeaderColumns.AddRange(layout.HeaderColumns());
            if (layout?.Widths != null)
                foreach (var (key, width) in layout.Widths)
                    if (double.IsFinite(width)) widths[key] = Math.Clamp(width, 16, 4096);
            if (networkHeaderSort != null && !networkHeaderColumns.Contains(networkHeaderSort)) networkHeaderSort = null;
            if (networkSort >= DeveloperNetworkColumn.Path && !networkFields.Contains(networkSort)) ResetSort(networkSort);
            foreach (var column in hidden)
                ResetSort(column.Header == waterfallHeader ? waterfallSort : (DeveloperNetworkColumn)((GridViewColumnHeader)column.Header).Tag);
            groupByFrame = layout?.GroupByFrame == true;
            bigNetworkRows = layout?.BigRows == true;
            RebuildColumns(remember: false);
        };
        applyNetworkLayout(inspectorOwner.Prefs.InspectorNetworkColumns);

        static string WidthKey(GridViewColumn column) => ((GridViewColumnHeader)column.Header).Tag switch
        {
            DeveloperNetworkHeaderColumn header => (header.IsRequest ? "request:" : "response:") + header.Name,
            DeveloperNetworkColumn key => key.ToString(),
            _ => throw new InvalidOperationException()
        };

        void SaveLayout()
        {
            Target.RememberInspectorPresentation(prefs =>
            {
                savedLayout = prefs.InspectorNetworkColumns = new(
                    hidden.Select(column => (DeveloperNetworkColumn)((GridViewColumnHeader)column.Header).Tag).ToArray(),
                    [.. networkFields], [.. networkHeaderColumns], new(widths), groupByFrame, [.. customHeaders], bigNetworkRows);
            });
        }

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
            header.Tag = sort;
            if (sort == DeveloperNetworkColumn.RenderBlocking)
                header.ToolTip = "Estimate based on the request type and whether the HTML parser initiated it.";
            header.Click += (_, _) => SortBy(sort);
            gridView.Columns.Add(new GridViewColumn
            {
                Header = header, Width = width, DisplayMemberBinding = new Binding(binding)
            });
        }

        void ToggleHeader(DeveloperNetworkHeaderColumn column, bool visible)
        {
            if (visible && !networkHeaderColumns.Contains(column)) networkHeaderColumns.Add(column);
            if (!visible)
            {
                networkHeaderColumns.Remove(column);
                if (networkHeaderSort == column) networkHeaderSort = null;
            }
            RebuildColumns();
        }

        IEnumerable<DeveloperNetworkHeaderColumn> HeaderChoices(bool isRequest)
        {
            var common = isRequest ? DeveloperNetworkHeaderColumn.RequestHeaders :
                DeveloperNetworkHeaderColumn.ResponseHeaders.Concat(customHeaders);
            return common.Select(name => new DeveloperNetworkHeaderColumn(name, isRequest))
                .Concat(networkHeaderColumns.Where(column => column.IsRequest == isRequest))
                .Concat(DeveloperNetworkHeaderColumn.Choices(NetworkRequests, isRequest)).Distinct();
        }

        void AddHeaderMenu(ItemsControl target, string title, bool isRequest)
        {
            var item = new MenuItem { Header = title };
            foreach (var column in HeaderChoices(isRequest))
            {
                var choice = new MenuItem { Header = column.Name, IsCheckable = true, IsChecked = networkHeaderColumns.Contains(column) };
                choice.Click += (_, _) => ToggleHeader(column, choice.IsChecked);
                item.Items.Add(choice);
            }
            if (!isRequest)
            {
                item.Items.Add(new Separator());
                MenuAction(item, "Manage Header Columns…", ManageHeaders);
            }
            target.Items.Add(item);
        }

        void ManageHeaders()
        {
            var draft = new TextBox { MinWidth = 128, MaxLength = 256, Margin = new Thickness(0, 0, 4, 0) };
            SetEntry(draft, "NetworkHeaderName", "Custom header name");
            var options = new WrapPanel();
            void ShowChoices()
            {
                options.Children.Clear();
                foreach (var column in HeaderChoices(false))
                {
                    var check = Design.Tick(column.Name, networkHeaderColumns.Contains(column));
                    check.Click += (_, _) => ToggleHeader(column, check.IsChecked == true);
                    var pair = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(4, 2, 8, 2) };
                    pair.Children.Add(check);
                    if (customHeaders.Contains(column.Name))
                    {
                        var remove = Design.Button("×", "Remove " + column.Name, () =>
                        {
                            customHeaders.Remove(column.Name);
                            widths.Remove("response:" + column.Name);
                            ToggleHeader(column, false);
                            ShowChoices();
                        });
                        pair.Children.Add(remove);
                    }
                    options.Children.Add(pair);
                }
            }
            void Add()
            {
                if (DeveloperNetworkHeaderColumn.HeaderName(draft.Text) is not { } name) return;
                if (!DeveloperNetworkHeaderColumn.ResponseHeaders.Contains(name) && !customHeaders.Contains(name))
                    customHeaders.Add(name);
                ToggleHeader(new(name, false), true);
                ShowChoices();
                draft.Clear();
                draft.Focus();
            }
            var add = Design.Button("Add custom header", "Add custom header", Add);
            add.IsEnabled = false;
            draft.TextChanged += (_, _) => add.IsEnabled = DeveloperNetworkHeaderColumn.HeaderName(draft.Text) != null;
            draft.PreviewKeyDown += (_, e) => { if (e.Key == Key.Enter) { e.Handled = true; Add(); } };
            var done = Design.Button("Done", "Close header columns", () =>
            {
                editor.Visibility = Visibility.Collapsed;
                editor.Child = null;
                networkList.Focus();
            });
            ShowChoices();
            editor.Child = new StackPanel
            {
                Children =
                {
                    Design.Text("Manage Header Columns", "Ink"),
                    new ScrollViewer { MaxHeight = 120, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = options },
                    new WrapPanel { Children = { draft, add, done } }
                }
            };
            editor.Visibility = Visibility.Visible;
            draft.Focus();
        }

        void ResetSort(DeveloperNetworkColumn key)
        {
            if (networkHeaderSort != null || networkSort != key) return;
            networkSort = DeveloperNetworkColumn.Number;
            networkAscending = true;
        }

        void RebuildColumns(bool remember = true)
        {
            gridView.Columns.Clear();
            foreach (var (column, _) in defaults)
                if (!hidden.Contains(column)) gridView.Columns.Add(column);
            foreach (var (key, title, width) in fields)
            {
                var index = networkFields.IndexOf(key);
                if (index >= 0) AddColumn(title, key, $"{nameof(NetworkRow.Fields)}[{index}]", width);
            }
            foreach (var (column, index) in networkHeaderColumns.Select((column, index) => (column, index)))
            {
                var header = MakeColumnHeader(column.Name);
                header.Tag = column;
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
            foreach (var column in gridView.Columns)
                if (widths.TryGetValue(WidthKey(column), out var width)) column.Width = width;
            if (remember) SaveLayout();
            RenderNetwork();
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

    // The Copy all actions use the same order and filters as the list,
    // including the requests within collapsed frame groups.
    private IEnumerable<DeveloperNetworkRequest> ListedRequests(IEnumerable<DeveloperNetworkRequest> all)
    {
        var filtered = networkFilter.Apply(all);
        if (networkOverview.Selection is { } range) filtered = filtered.Where(range.Overlaps);
        return networkHeaderSort?.Sort(filtered, networkAscending) ??
            DeveloperNetworkColumns.Sort(filtered, networkSort, networkAscending);
    }

    private void RenderNetwork()
    {
        if (groupByFrame && networkFrameRevision == 0 && inspectedCore != null) RefreshNetworkFrames();
        ScheduleNetworkFrames();
        var selected = networkList.SelectedItem as NetworkRow;
        var all = NetworkRequests.ToArray();
        networkOverview.Update(all, [domMark ?? double.NaN, loadMark ?? double.NaN]);
        var scale = networkOverview.Selection ?? networkOverview.Scale;
        var sorted = ListedRequests(all);
        var entries = groupByFrame ? DeveloperNetworkFrameGroups.Entries(sorted.ToArray(), networkFrames,
            DeveloperNetworkFrameGroups.Main(networkFrames, all), expandedFrames) : sorted.Select(r => new NetworkEntry(r));
        var rows = entries.Select(entry => new NetworkRow(entry, bigNetworkRows)
        {
            Fields = networkFields.Select(key => entry.Group == null ? DeveloperNetworkColumns.Value(entry.Request, key) : "").ToArray(),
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
        if (!groupByFrame || inspectedCore is not { } core) return;
        var revision = ++networkFrameRevision;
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

    private sealed class NetworkRow(NetworkEntry entry, bool big) : INotifyPropertyChanged
    {
        public DeveloperNetworkRequest Request => entry.Request;
        public NetworkGroup? Group => entry.Group;
        public string Status { get; } = entry.Group == null ? DeveloperNetworkColumns.Status(entry.Request) +
            (big ? "\n" + (entry.Request.Failure ?? entry.Request.StatusText) : "") : "";
        public string Size { get; } = entry.Group == null && entry.Request.Bytes is { } bytes ?
            (bytes < 1000 ? $"{bytes:0} B" : $"{bytes / 1000:0.##} kB") : "";
        private static string Duration(double? ms) => ms == null ? "" : ms < 1000 ? $"{ms:0.##} ms" : $"{ms / 1000:0.##} s";
        public string Time { get; } = entry.Group == null ? Duration(entry.Request.Duration) +
            (big ? "\n" + Duration(DeveloperNetworkColumns.Latency(entry.Request)) : "") : "";
        public long? Number => Group == null ? Request.Number : null;
        public string Name => Group == null ? Request.Name + (big ? "\n" + DeveloperNetworkColumns.Folder(Request) : "")
            : $"{(Group.Expanded ? "▼" : "▶")} ({Group.Count}) {Group.Title}";
        public string Method => Group == null ? Request.Method : "";
        public string Type { get; } = entry.Group == null ? entry.Request.Type.ToLowerInvariant() : "";
        public string[] Headers { get; init; } = [];
        public string[] Fields { get; init; } = [];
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
            Group == other.Group && Bar == other.Bar && Size == other.Size && Time == other.Time && big == other.Big &&
            Type == other.Type && Headers.SequenceEqual(other.Headers) && Fields.SequenceEqual(other.Fields);
        private bool Big => big;
    }
}
