using System.Text.Json;
using System.Windows.Automation;
using Microsoft.Web.WebView2.Core;

namespace Search.Windows;

internal sealed partial class InspectorView
{
    private static readonly string[] CSSSections =
        ["Overview summary", "Colors", "Font info", "Unused declarations", "Media queries", "Contrast issues"];
    private static readonly Lazy<string> CSSCollector = new(() =>
    {
        using var resource = typeof(InspectorView).Assembly.GetManifestResourceStream("Search.Windows.Assets.DeveloperCSSOverview.js")!;
        using var reader = new System.IO.StreamReader(resource);
        return reader.ReadToEnd();
    });
    private sealed record CSSRow(string Title, int[] Nodes, int? Count, string? Swatch)
    {
        public int Total => Count ?? Nodes.Length;
        public SolidColorBrush? Ink
        {
            get
            {
                if (Swatch is not { Length: 7 or 9 } || Swatch[0] != '#' ||
                    !uint.TryParse(Swatch.AsSpan(1), System.Globalization.NumberStyles.HexNumber, null, out var value)) return null;
                if (Swatch.Length == 7) value = value << 8 | 255;
                return new SolidColorBrush(Color.FromArgb((byte)value, (byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8)));
            }
        }
        public Visibility ChipVisibility => Swatch == null ? Visibility.Collapsed : Visibility.Visible;
        public override string ToString() => $"{Title}    {Total}";
    }
    private sealed record CSSReport(string[] Labels, CSSRow[][] Groups);
    private sealed record CSSElement(int Index, string Label)
    {
        public override string ToString() => Label;
    }

    private readonly Border cssPane = new();
    private Button? cssCapture;
    private ListBox? cssGroups, cssRows, cssNodes;
    private TextBlock? cssStatus;
    private readonly TextBox cssProblem = new()
    {
        IsReadOnly = true, IsUndoEnabled = false, TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed
    };
    private CSSReport? cssReport;
    private string? cssHolder, cssGroup;
    private CSSElement? hoveredCSSNode;

    private void BuildCSSOverview()
    {
        var panel = new DockPanel();
        var bar = new DockPanel { Margin = new Thickness(6, 3, 6, 3) };
        cssCapture = Design.Button("Capture overview", "Capture overview", () => _ = CaptureCSSOverview());
        AutomationProperties.SetAutomationId(cssCapture, "OverviewCapture");
        bar.Children.Add(cssCapture);
        bar.Children.Add(Design.Button("Clear", "Clear CSS overview", ClearCSSOverview));
        cssStatus = Design.Text("Capture the page’s CSS to see colors, fonts and contrast issues.", "Muted", 12);
        cssStatus.VerticalAlignment = VerticalAlignment.Center;
        cssStatus.TextTrimming = TextTrimming.CharacterEllipsis;
        cssStatus.Margin = new Thickness(8, 0, 0, 0);
        bar.Children.Add(cssStatus);
        DockPanel.SetDock(bar, Dock.Top);
        panel.Children.Add(bar);
        SetEntry(cssProblem, "OverviewProblem", "CSS overview problem");
        Design.Use(cssProblem, Control.ForegroundProperty, "Muted");
        DockPanel.SetDock(cssProblem, Dock.Top);
        panel.Children.Add(cssProblem);
        var body = new Grid();
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        body.ColumnDefinitions.Add(new ColumnDefinition());
        body.RowDefinitions.Add(new RowDefinition());
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        cssGroups = new ListBox { ItemsSource = CSSSections, SelectedIndex = 0 };
        var row = new FrameworkElementFactory(typeof(StackPanel));
        row.SetValue(StackPanel.OrientationProperty, Orientation.Horizontal);
        var chip = new FrameworkElementFactory(typeof(Border));
        chip.SetValue(WidthProperty, 14d);
        chip.SetValue(HeightProperty, 14d);
        chip.SetValue(Border.CornerRadiusProperty, new CornerRadius(3));
        chip.SetValue(MarginProperty, new Thickness(0, 0, 6, 0));
        chip.SetBinding(BackgroundProperty, new System.Windows.Data.Binding(nameof(CSSRow.Ink)));
        chip.SetBinding(VisibilityProperty, new System.Windows.Data.Binding(nameof(CSSRow.ChipVisibility)));
        row.AppendChild(chip);
        var text = new FrameworkElementFactory(typeof(TextBlock));
        text.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding(nameof(CSSRow.Title)));
        row.AppendChild(text);
        var count = new FrameworkElementFactory(typeof(TextBlock));
        count.SetValue(MarginProperty, new Thickness(14, 0, 0, 0));
        count.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        count.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding(nameof(CSSRow.Total)));
        row.AppendChild(count);
        cssRows = new ListBox { ItemTemplate = new DataTemplate { VisualTree = row } };
        cssNodes = new ListBox { MaxHeight = 125, Visibility = Visibility.Collapsed };
        StyleList(cssGroups, "OverviewGroups", "CSS overview sections");
        StyleList(cssRows, "OverviewRows", "CSS overview results");
        StyleList(cssNodes, "OverviewNodes", "Hover to highlight an element or select to reveal it in Elements");
        cssGroups.SelectionChanged += (_, _) => RenderCSSSection();
        cssRows.SelectionChanged += (_, _) =>
        {
            ClearCSSHover();
            cssNodes.ItemsSource = cssRows.SelectedItem is CSSRow row && cssReport is { } report
                ? row.Nodes.Where(i => (uint)i < report.Labels.Length).Select(i => new CSSElement(i, report.Labels[i])).ToArray()
                : null;
            cssNodes.Visibility = cssNodes.Items.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        };
        cssNodes.MouseMove += (_, e) =>
        {
            if (dead || !Target.CanUseInspector || tool != InspectorTool.CSSOverview || wantsPicker || overlayPicking) return;
            var row = e.OriginalSource is DependencyObject hit ? ItemsControl.ContainerFromElement(cssNodes, hit) : null;
            var item = (row as ListBoxItem)?.Content as CSSElement;
            if (hoveredCSSNode == item) return;
            ClearCSSHover();
            if (item == null) return;
            hoveredCSSNode = item;
            ScheduleDOMHover(() => ResolveCSSNode(item.Index));
        };
        cssNodes.MouseLeave += (_, _) => ClearCSSHover();
        cssNodes.Unloaded += (_, _) => ClearCSSHover();
        cssNodes.IsVisibleChanged += (_, _) => { if (!cssNodes.IsVisible) ClearCSSHover(); };
        cssNodes.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler((_, e) =>
        {
            if (e.VerticalChange != 0) ClearCSSHover();
        }));
        cssNodes.SelectionChanged += (_, _) =>
        {
            if (cssNodes.SelectedItem is CSSElement item) _ = RevealCSSNode(item.Index);
        };
        Grid.SetColumn(cssRows, 1);
        Grid.SetRow(cssNodes, 1);
        Grid.SetColumnSpan(cssNodes, 2);
        body.Children.Add(cssGroups);
        body.Children.Add(cssRows);
        body.Children.Add(cssNodes);
        body.SizeChanged += (_, _) => cssGroups.MaxWidth = Math.Min(190, body.ActualWidth * .42);
        panel.Children.Add(body);
        cssPane.Child = panel;
    }

    private void RenderCSSSection()
    {
        if (cssRows == null) return;
        cssRows.ItemsSource = cssReport != null && cssGroups!.SelectedIndex >= 0
            ? cssReport.Groups[cssGroups.SelectedIndex] : null;
    }

    private void ClearCSSOverview()
    {
        ClearCSSHover();
        if (cssGroup is { } group && inspectedCore is { } core) _ = ReleaseCSSGroup(core, group);
        cssHolder = cssGroup = null;
        cssReport = null;
        cssProblem.Clear();
        cssProblem.Visibility = Visibility.Collapsed;
        if (cssCapture == null) return;
        cssCapture.IsEnabled = true;
        cssStatus!.Text = "Capture the page’s CSS to see colors, fonts and contrast issues.";
        RenderCSSSection();
    }

    private static async Task ReleaseCSSGroup(CoreWebView2 core, string objectGroup)
    {
        try { await InspectorProtocol.Call(core, "Runtime.releaseObjectGroup", new { objectGroup }); }
        catch (Exception error) when (InspectorProtocol.Unavailable(error)) { }
    }

    private async Task CaptureCSSOverview()
    {
        if (dead || !Target.CanUseInspector || inspectedCore is not { } core) return;
        ClearCSSOverview();
        var document = Target.InspectorDocument;
        var objectGroup = cssGroup = "search-css-" + Guid.NewGuid().ToString("N");
        cssCapture!.IsEnabled = false;
        cssStatus!.Text = "Capturing…";
        try
        {
            var capture = await InspectorProtocol.Call(core, "Runtime.evaluate", new
            {
                expression = CSSCollector.Value, objectGroup, silent = true, timeout = 5000
            });
            if (cssGroup != objectGroup || !CurrentDocument(document)) return;
            if (capture.TryGetProperty("exceptionDetails", out _)) throw new InvalidOperationException();
            var objectId = capture.GetProperty("result").GetProperty("objectId").GetString();
            var reply = await InspectorProtocol.Call(core, "Runtime.callFunctionOn", new
            {
                objectId, functionDeclaration = "function(){return this.data}", returnByValue = true, silent = true
            });
            if (cssGroup != objectGroup || !CurrentDocument(document)) return;
            var data = reply.GetProperty("result").GetProperty("value");
            var report = await Task.Run(() => data.Deserialize<CSSReport>(new JsonSerializerOptions(JsonSerializerDefaults.Web)));
            if (cssGroup != objectGroup || !CurrentDocument(document)) return;
            if (report?.Labels == null || report.Groups?.Length != CSSSections.Length ||
                report.Groups.Any(rows => rows == null || rows.Any(row => row?.Nodes == null)))
                throw new JsonException();
            cssHolder = objectId;
            cssReport = report;
            cssStatus.Text = $"{report.Labels.Length:N0} elements sampled";
            cssGroups!.SelectedIndex = 0;
            RenderCSSSection();
        }
        catch (Exception error) when (InspectorProtocol.Unavailable(error))
        {
            if (cssGroup != objectGroup || !CurrentDocument(document)) return;
            ClearCSSOverview();
            ShowCSSProblem("Couldn’t capture this page’s CSS. Try again after loading.");
        }
        finally
        {
            if (cssGroup == objectGroup) cssCapture.IsEnabled = true;
        }
    }

    private void ShowCSSProblem(string message)
    {
        cssProblem.Text = message;
        cssProblem.Visibility = Visibility.Visible;
    }

    private void ClearCSSHover()
    {
        if (hoveredCSSNode != null) ClearDOMHover();
    }

    private async Task<int?> ResolveCSSNode(int index)
    {
        if (dead || !Target.CanUseInspector || inspectedCore is not { } core ||
            cssHolder is not { } holder || cssGroup is not { } group) return null;
        var document = Target.InspectorDocument;
        var handle = await InspectorProtocol.Call(core, "Runtime.callFunctionOn", new
        {
            objectId = holder, objectGroup = group, silent = true, arguments = new[] { new { value = index } },
            functionDeclaration = "function(i){const el=this.elements[i];return el?.isConnected ? el : null}"
        });
        if (!handle.GetProperty("result").TryGetProperty("objectId", out var remote) || remote.GetString() is not { } objectId)
            return null;
        try
        {
            if (cssGroup != group || !CurrentDocument(document)) return null;
            var result = await InspectorProtocol.Call(core, "DOM.describeNode", new { objectId });
            return result.GetProperty("node").GetProperty("backendNodeId").GetInt32();
        }
        finally
        {
            // Repeated hovers should retain only the original capture.
            try { await InspectorProtocol.Call(core, "Runtime.releaseObject", new { objectId }); }
            catch (Exception error) when (InspectorProtocol.Unavailable(error)) { }
        }
    }

    private async Task RevealCSSNode(int index)
    {
        ClearCSSHover();
        var group = cssGroup;
        var document = Target.InspectorDocument;
        cssProblem.Visibility = Visibility.Collapsed;
        bool Current() => cssGroup == group && CurrentDocument(document) && tool == InspectorTool.CSSOverview &&
            cssNodes?.SelectedItem is CSSElement selected && selected.Index == index;
        try
        {
            var id = await ResolveCSSNode(index);
            if (!Current()) return;
            if (id is { } backendId)
            {
                ShowTool(InspectorTool.Elements);
                await Reveal(backendId);
                return;
            }
        }
        catch (Exception error) when (InspectorProtocol.Unavailable(error)) { }
        if (Current()) ShowCSSProblem("Element unavailable. Capture again to refresh.");
    }
}
