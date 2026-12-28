using System.Text.Json;
using System.Windows.Automation;
using Microsoft.Web.WebView2.Core;

namespace Search.Windows;

internal sealed partial class InspectorView
{
    private readonly Border coveragePane = new();
    private readonly Dictionary<string, string> sheetUrls = [];
    private readonly List<CoverageEntry> coverageResults = [];
    private readonly ListBox coverageTable = new();
    private readonly TextBox coverageFilter = new();
    private readonly TextBlock coverageStatus = Design.Text("Reload to start collecting coverage.", "Muted", 12);
    private readonly ComboBox coverageType = new() { ItemsSource = new[] { "All", "JavaScript", "CSS" }, SelectedIndex = 0 };
    private readonly ComboBox coverageMode = new() { ItemsSource = new[] { "Per function", "Per block" }, SelectedIndex = 0 };
    private Button? coverageRecord;
    private bool coverageActive, coverageBusy;

    private sealed record CoverageEntry(string Url, string Kind, int Total, int Used, int First)
    {
        public override string ToString() => $"{Kind}    {Total - Used:N0} / {Total:N0} unused  ({(Total - Used) * 100d / Total:0.0}%)    {Url}";
    }

    private void BuildCoveragePane()
    {
        var panel = new DockPanel();
        var bar = new WrapPanel { Margin = new Thickness(5) };
        coverageRecord = Design.Button("Reload", "Reload and start coverage", () => _ = ToggleCoverage());
        bar.Children.Add(coverageRecord);
        bar.Children.Add(Design.Button("Clear", "Clear coverage", () =>
        {
            if (coverageActive) return;
            coverageResults.Clear();
            RenderCoverage();
        }));
        bar.Children.Add(coverageMode);
        bar.Children.Add(coverageType);
        SetEntry(coverageFilter, "CoverageFilter", "Filter by URL");
        coverageFilter.Width = 150;
        coverageFilter.TextChanged += (_, _) => RenderCoverage();
        coverageType.SelectionChanged += (_, _) => RenderCoverage();
        bar.Children.Add(coverageFilter);
        DockPanel.SetDock(bar, Dock.Top);
        panel.Children.Add(bar);
        AutomationProperties.SetAutomationId(coverageStatus, "CoverageStatus");
        coverageStatus.Margin = new Thickness(8, 3, 8, 5);
        coverageStatus.TextWrapping = TextWrapping.Wrap;
        DockPanel.SetDock(coverageStatus, Dock.Bottom);
        panel.Children.Add(coverageStatus);
        StyleList(coverageTable, "CoverageResults", "Unused code by URL");
        coverageTable.MouseDoubleClick += (_, _) => OpenCoverageEntry();
        coverageTable.KeyDown += (_, e) => { if (e.Key == Key.Enter) { e.Handled = true; OpenCoverageEntry(); } };
        panel.Children.Add(coverageTable);
        coveragePane.Child = panel;
    }

    private void OpenCoverageEntry()
    {
        if (coverageTable.SelectedItem is not CoverageEntry entry) return;
        if (sourceFiles.FirstOrDefault(source => source.Url == entry.Url) is { } file)
        {
            ShowTool(InspectorTool.Sources);
            _ = OpenSource(file, entry.First, 1);
        }
        else coverageStatus.Text = "Source unavailable for this resource.";
    }

    private void RenderCoverage()
    {
        var rows = coverageResults.Where(x => (coverageType.SelectedIndex == 0 || x.Kind == coverageType.SelectedItem as string) &&
            x.Url.Contains(coverageFilter.Text.Trim(), StringComparison.OrdinalIgnoreCase)).OrderByDescending(x => x.Total - x.Used).ToArray();
        coverageTable.ItemsSource = rows;
        if (!coverageActive) coverageStatus.Text = $"{rows.Length} resources    {rows.Sum(x => (long)x.Total - x.Used):N0} of {rows.Sum(x => (long)x.Total):N0} characters unused";
    }

    // V8 emits nested block offsets in UTF-16. At any offset the narrowest active range wins.
    internal static (int Total, int Used, int First) CountBlocks(List<(int Start, int End, bool Used)> blocks)
    {
        blocks.Sort((a, b) => a.Start != b.Start ? a.Start.CompareTo(b.Start) : b.End.CompareTo(a.End));
        var active = new Stack<(int End, bool Used)>();
        int used = 0, cursor = 0, first = -1;
        void CoverTo(int end)
        {
            if (end <= cursor) return;
            if (active.TryPeek(out var span) && span.Used) used += end - cursor;
            else if (first < 0) first = cursor;
            cursor = end;
        }
        foreach (var b in blocks)
        {
            if (b.Start < 0 || b.End <= b.Start) continue;
            while (active.TryPeek(out var top) && top.End <= b.Start) { CoverTo(top.End); active.Pop(); }
            CoverTo(b.Start);
            active.Push((b.End, b.Used));
        }
        while (active.Count > 0) { CoverTo(active.Peek().End); active.Pop(); }
        return (cursor, used, Math.Max(0, first));
    }

    private async Task ToggleCoverage()
    {
        if (dead || coverageBusy || inspectedCore is not { } core || coverageRecord == null) return;
        if (RecordingPerformance || performanceBusy) { coverageStatus.Text = "Stop the Performance recording first."; return; }
        coverageBusy = true;
        coverageRecord.IsEnabled = false;
        try
        {
            if (!coverageActive)
            {
                if (!Target.CanUseInspector) return;
                coverageResults.Clear();
                coverageTable.ItemsSource = null;
                coverageActive = true;
                coverageMode.IsEnabled = false;
                coverageStatus.Text = "Recording coverage…";
                await InspectorProtocol.Call(core, "Profiler.enable");
                if (dead) return;
                await InspectorProtocol.Call(core, "Profiler.startPreciseCoverage", new { callCount = true, detailed = coverageMode.SelectedIndex == 1 });
                if (dead) return;
                await InspectorProtocol.Call(core, "DOM.enable");
                if (dead) return;
                await InspectorProtocol.Call(core, "CSS.enable");
                if (dead) return;
                await InspectorProtocol.Call(core, "CSS.startRuleUsageTracking");
                if (dead) return;
                core.Reload();
            }
            else
            {
                var scripts = await InspectorProtocol.Call(core, "Profiler.takePreciseCoverage");
                if (dead) return;
                var sheets = await InspectorProtocol.Call(core, "CSS.stopRuleUsageTracking");
                if (dead) return;
                await InspectorProtocol.Call(core, "Profiler.stopPreciseCoverage");
                if (dead) return;
                coverageActive = false;
                foreach (var script in scripts.GetProperty("result").EnumerateArray())
                {
                    if (script.GetProperty("url").GetString() is not { Length: > 0 } url) continue;
                    var ranges = script.GetProperty("functions").EnumerateArray().SelectMany(f => f.GetProperty("ranges").EnumerateArray())
                        .Select(r => (r.GetProperty("startOffset").GetInt32(), r.GetProperty("endOffset").GetInt32(), r.GetProperty("count").GetDouble() > 0)).ToList();
                    var (total, used, first) = CountBlocks(ranges);
                    if (total > 0) coverageResults.Add(new(url, "JavaScript", total, used, first));
                }
                foreach (var group in sheets.GetProperty("ruleUsage").EnumerateArray().GroupBy(r => r.GetProperty("styleSheetId").GetString()))
                {
                    if (group.Key == null || !sheetUrls.TryGetValue(group.Key, out var url)) continue;
                    var (total, used, first) = CountBlocks(group.Select(r => (r.GetProperty("startOffset").GetInt32(),
                        r.GetProperty("endOffset").GetInt32(), r.GetProperty("used").GetBoolean())).ToList());
                    if (total > 0) coverageResults.Add(new(url, "CSS", total, used, first));
                }
                RenderCoverage();
            }
        }
        catch (Exception error) when (InspectorProtocol.Unavailable(error) || error is FormatException)
        {
            EndCoverage(core);
            coverageStatus.Text = "Coverage is unavailable for this page. " + error.Message;
        }
        finally
        {
            coverageRecord.Content = coverageActive ? "Stop" : "Reload";
            AutomationProperties.SetName(coverageRecord, coverageActive ? "Stop coverage" : "Reload and start coverage");
            coverageRecord.IsEnabled = true;
            coverageMode.IsEnabled = !coverageActive;
            coverageBusy = false;
        }
    }

    private void EndCoverage(CoreWebView2 core)
    {
        if (!coverageActive) return;
        coverageActive = false;
        _ = DiagnosticCall(core, "Profiler.stopPreciseCoverage");
        _ = DiagnosticCall(core, "CSS.stopRuleUsageTracking");
    }
}
