using System.Windows.Automation;

namespace Search.Windows;

internal sealed partial class InspectorView
{
    private sealed record Insight(string Id, string Title, string Summary, string Explanation, bool? Passed,
        int[] Rows, HashSet<int> Events);

    private readonly StackPanel performanceCards = new();
    private DockPanel performanceSidebar = null!;
    private ColumnDefinition performanceSidebarColumn = null!;
    private Button insightsTab = null!, annotationsTab = null!, sidebarButton = null!;
    private ScrollViewer performanceCardsScroll = null!;
    private bool performanceAnnotationsShown;
    private Insight? openPerformanceInsight, hoveredPerformanceInsight;

    private UIElement BuildPerformanceSidebar(Grid layout, Preferences prefs)
    {
        performanceSidebar = new DockPanel { Margin = new Thickness(0, 0, 6, 0) };
        AutomationProperties.SetAutomationId(performanceSidebar, "WebInspectorPerformanceSidebar");
        AutomationProperties.SetName(performanceSidebar, "Performance sidebar");
        var tabs = new WrapPanel();
        insightsTab = Design.Button("Insights", "Insights", () => ShowPerformanceCards(annotations: false));
        annotationsTab = Design.Button("Annotations", "Annotations", () => ShowPerformanceCards(annotations: true));
        AutomationProperties.SetAutomationId(insightsTab, "WebInspectorPerformanceInsightsTab");
        AutomationProperties.SetAutomationId(annotationsTab, "WebInspectorPerformanceAnnotationsTab");
        tabs.Children.Add(insightsTab);
        tabs.Children.Add(annotationsTab);
        DockPanel.SetDock(tabs, Dock.Top);
        performanceSidebar.Children.Add(tabs);
        performanceCardsScroll = new ScrollViewer
        {
            Content = performanceCards, VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };
        performanceSidebar.Children.Add(performanceCardsScroll);
        layout.SizeChanged += (_, e) => SizePerformanceSidebar(e.NewSize.Width);
        SetPerformanceSidebar(prefs.InspectorPerformanceSidebar, layout.ActualWidth);
        ShowPerformanceCards(annotations: false);
        return performanceSidebar;
    }

    private void SetPerformanceSidebar(bool shown, double availableWidth)
    {
        performanceSidebar.Visibility = shown ? Visibility.Visible : Visibility.Collapsed;
        SizePerformanceSidebar(availableWidth);
        var title = shown ? "Hide performance sidebar" : "Show performance sidebar";
        sidebarButton.ToolTip = title;
        AutomationProperties.SetName(sidebarButton, title);
        RefreshPerformanceCards();
        RedrawPerformance();
    }

    private void SizePerformanceSidebar(double width)
    {
        // Leave the chart enough room when Performance is docked on the side.
        var side = performanceSidebar.Visibility == Visibility.Visible ? Math.Min(248, width * .38) : 0;
        performanceSidebarColumn.Width = new GridLength(side);
    }

    private void ShowPerformanceCards(bool annotations)
    {
        performanceAnnotationsShown = annotations;
        hoveredPerformanceInsight = null;
        RefreshPerformanceCards();
        performanceCardsScroll.ScrollToTop();
        RedrawPerformance();
    }

    private void RefreshPerformanceCards()
    {
        if (performanceSidebar == null) return;
        hoveredPerformanceInsight = null;
        performanceCards.Children.Clear();
        var profile = performanceProfile;
        var count = profile?.Annotations.Count ?? 0;
        annotationsTab.Content = Design.Text(count == 0 ? "Annotations" : $"Annotations ({count})", "Ink", 11.5);
        AutomationProperties.SetItemStatus(annotationsTab, performanceAnnotationsShown ? "Selected" : "");
        AutomationProperties.SetItemStatus(insightsTab, performanceAnnotationsShown ? "" : "Selected");
        Design.Use(insightsTab, Control.BackgroundProperty, performanceAnnotationsShown ? "Ground" : "Wash");
        Design.Use(annotationsTab, Control.BackgroundProperty, performanceAnnotationsShown ? "Wash" : "Ground");
        if (performanceSidebar.Visibility != Visibility.Visible) return;
        if (profile == null) Empty("Record or load a trace to see its insights and annotations.");
        else if (performanceAnnotationsShown)
        {
            if (count == 0) Empty("Add a note to a selected event or time range, or link two events.");
            foreach (var note in profile.Annotations.OrderBy(note => note.Range.Start))
                performanceCards.Children.Add(PerformanceNoteCard(note));
        }
        else
        {
            var cards = AnalyzePerformance(profile).OrderBy(card => card.Passed switch { false => 0, null => 1, _ => 2 }).ToArray();
            if (cards.Length == 0) Empty("No insights available for this recording.");
            foreach (var card in cards.Where(card => card.Passed != true)) performanceCards.Children.Add(PerformanceInsightCard(profile, card));
            if (cards.Any(card => card.Passed == true)) Empty("Passed insights");
            foreach (var card in cards.Where(card => card.Passed == true)) performanceCards.Children.Add(PerformanceInsightCard(profile, card));
        }

        void Empty(string text)
        {
            var label = Design.Text(text, "Muted", 11.5);
            label.Margin = new Thickness(6);
            label.TextWrapping = TextWrapping.Wrap;
            performanceCards.Children.Add(label);
        }
    }

    private static IEnumerable<Insight> AnalyzePerformance(DeveloperPerformanceProfile profile)
    {
        var entries = profile.Events;
        var viewport = Array.FindIndex(entries, item => item.Type == "PageInfo" && item.Title == "Viewport");
        if (viewport >= 0)
        {
            var detail = entries[viewport].Detail;
            yield return new("Viewport", "Mobile viewport", detail, "A device-width viewport lets the page fit narrow displays.",
                detail == "Device width", [viewport], [viewport]);
        }

        var timing = Indices(item => item.Type == "PageTiming" || item is { Type: "Paint", Title: "first-contentful-paint" });
        if (timing.Length > 0)
            yield return new("Timings", "Page milestones", $"{timing.Length:N0} recorded",
                "Select a milestone to see when it happened.", null, timing.Take(12).ToArray(), timing.ToHashSet());

        var requests = Indices(item => item.Type is "NetworkRequest" or "Resource");
        if (requests.Length > 0)
            yield return new("Requests", "Slowest requests", $"{requests.Length:N0} recorded",
                "The longest requests in this recording.", null, Longest(requests), requests.ToHashSet());

        var longTasks = Indices(item => item.Type == "LongTask");
        if (longTasks.Length > 0 || profile.Metrics.ContainsKey("SearchLongTaskTiming"))
        {
            var blocked = longTasks.Sum(i => Math.Max(0, entries[i].Duration - 50));
            var summary = longTasks.Length == 0 ? "No long tasks observed" :
                $"{longTasks.Length:N0} observed · {DeveloperPerformanceRuler.Label(blocked)} blocking";
            yield return new("LongTasks", "Long main-thread tasks", summary,
                "Main-thread tasks of 50 ms or more can delay input and rendering.", longTasks.Length == 0, Longest(longTasks), longTasks.ToHashSet());
        }

        int[] Indices(Func<DeveloperPerformanceEvent, bool> match) =>
            Enumerable.Range(0, entries.Length).Where(i => match(entries[i])).ToArray();
        int[] Longest(IEnumerable<int> indices) => indices.OrderByDescending(i => entries[i].Duration).Take(5).ToArray();
    }

    private FrameworkElement PerformanceInsightCard(DeveloperPerformanceProfile profile, Insight insight)
    {
        var body = new StackPanel();
        var details = new StackPanel { Margin = new Thickness(5, 0, 5, 5) };
        var verdict = insight.Passed switch { true => "Passed", false => "Review", _ => "Information" };
        var caption = new StackPanel();
        var title = Design.Text(insight.Title, "Ink", 12);
        title.FontWeight = FontWeights.SemiBold;
        title.TextWrapping = TextWrapping.Wrap;
        caption.Children.Add(title);
        var summary = Design.Text($"{verdict} · {insight.Summary}", "Muted", 11);
        summary.TextWrapping = TextWrapping.Wrap;
        caption.Children.Add(summary);
        var heading = Design.Button(caption, insight.Title, () =>
        {
            openPerformanceInsight = openPerformanceInsight?.Id == insight.Id ? null : insight;
            // Keep the button mounted and focused while details are shown.
            foreach (var frame in performanceCards.Children.OfType<Border>())
                if (frame.Child is StackPanel stack && stack.Children[0] is Button button &&
                    stack.Children[1] is StackPanel detailPanel)
                {
                    var expanded = Equals(frame.Tag, openPerformanceInsight?.Id);
                    detailPanel.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
                    AutomationProperties.SetItemStatus(button, expanded ? "Expanded" : "Collapsed");
                }
            PaintInsightCards();
            if (openPerformanceInsight != null && insight.Events.Count > 0)
                RevealPerformanceRange(new(insight.Events.Min(i => profile.Events[i].Start),
                    insight.Events.Max(i => profile.Events[i].End)));
            RedrawPerformance();
        });
        heading.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        AutomationProperties.SetAutomationId(heading, "WebInspectorPerformanceInsight" + insight.Id);
        AutomationProperties.SetHelpText(heading, $"{verdict}. {insight.Summary}");
        var opened = openPerformanceInsight?.Id == insight.Id;
        details.Visibility = opened ? Visibility.Visible : Visibility.Collapsed;
        AutomationProperties.SetItemStatus(heading, opened ? "Expanded" : "Collapsed");
        body.Children.Add(heading);
        var explanation = Design.Text(insight.Explanation, "Muted", 11);
        explanation.TextWrapping = TextWrapping.Wrap;
        details.Children.Add(explanation);
        foreach (var index in insight.Rows)
        {
            var item = profile.Events[index];
            var value = DeveloperPerformanceRuler.Label(item.Duration > 0 ? item.Duration : item.Start);
            var row = PerformanceCardButton(item.Title, item.Type == "PageInfo" ? item.Detail : value, () =>
            {
                RevealPerformanceRange(new(item.Start, item.End));
                SelectPerformanceEvent(index);
            });
            AutomationProperties.SetAutomationId(row, "WebInspectorPerformanceInsightEvent");
            row.ToolTip = item.Activity;
            details.Children.Add(row);
        }
        body.Children.Add(details);
        var card = new Border
        {
            Child = body, Tag = insight.Id, CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(1),
            Margin = new Thickness(4, 3, 4, 3)
        };
        PaintInsightCard(card);
        card.MouseEnter += (_, _) =>
        {
            hoveredPerformanceInsight = insight;
            PaintInsightCards();
            RedrawPerformance();
        };
        card.MouseLeave += (_, _) =>
        {
            if (hoveredPerformanceInsight != insight) return;
            hoveredPerformanceInsight = null;
            PaintInsightCards();
            RedrawPerformance();
        };
        return card;
    }

    private void PaintInsightCards()
    {
        foreach (var card in performanceCards.Children.OfType<Border>()) PaintInsightCard(card);
    }

    private void PaintInsightCard(Border card)
    {
        var active = Equals(card.Tag, openPerformanceInsight?.Id) || Equals(card.Tag, hoveredPerformanceInsight?.Id);
        Design.Use(card, Border.BorderBrushProperty, active ? "InspectorAccent" : "Hairline");
        Design.Use(card, Border.BackgroundProperty, active ? "Wash" : "Tile");
    }

    private Button PerformanceNoteCard(DeveloperPerformanceAnnotation note)
    {
        var prefix = note.From != null && note.To != null ? "↗ " : "";
        var time = $"{DeveloperPerformanceRuler.Label(note.Range.Start)} – {DeveloperPerformanceRuler.Label(note.Range.End)}";
        var row = PerformanceCardButton(prefix + note.Label, time, () =>
        {
            RevealPerformanceRange(note.Range);
            performanceMode.SelectedIndex = 3;
            performanceList.SelectedItem = note;
            performanceList.ScrollIntoView(note);
        });
        AutomationProperties.SetAutomationId(row, "WebInspectorPerformanceSidebarNote");
        row.ContextMenu = Design.Menu([("Delete annotation", () => RemovePerformanceAnnotation(note))]);
        row.PreviewKeyDown += (_, args) =>
        {
            if (args.Key != Key.Delete) return;
            RemovePerformanceAnnotation(note);
            annotationsTab.Focus();
            args.Handled = true;
        };
        return row;
    }

    private static Button PerformanceCardButton(string title, string detail, Action action)
    {
        var content = new StackPanel();
        var label = Design.Text(title, "Ink", 11.5);
        label.TextTrimming = TextTrimming.CharacterEllipsis;
        content.Children.Add(label);
        content.Children.Add(Design.Text(detail, "Muted", 11));
        var button = Design.Button(content, title, action, "Tile");
        button.Margin = new Thickness(3);
        button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        AutomationProperties.SetHelpText(button, detail);
        return button;
    }

    private void RevealPerformanceRange(PerformanceRange range)
    {
        if (performanceProfile is not { } profile) return;
        var padding = Math.Max(12, range.Span * .08);
        performanceWindow.Push(new(Math.Max(0, range.Start - padding), Math.Min(profile.Duration, range.End + padding)));
        ShowPerformanceWindow();
    }
}
