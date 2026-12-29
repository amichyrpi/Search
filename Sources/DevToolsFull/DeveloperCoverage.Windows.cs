using System.Text.Json;
using System.Windows.Automation;
using System.Windows.Data;
using Microsoft.Web.WebView2.Core;
using Microsoft.Win32;

namespace Search.Windows;

internal sealed partial class InspectorView
{
    private readonly Border coveragePane = new();
    private sealed record CoverageSheet(string Id, string FrameId, string Url, int Length, bool Inline);
    private readonly Dictionary<string, CoverageSheet> coverageSheets = [];
    private readonly Dictionary<string, HashSet<(int Start, int End)>> cssUsage = [];
    private readonly Dictionary<string, SourceFile> coverageSourceFiles = [];
    private readonly List<CoverageEntry> coverageResults = [];
    internal readonly record struct UsedRange(int Start, int End);
    private sealed record CoveredScript(string Id, string Url, int Length, List<UsedRange> Ranges);
    private readonly List<CoveredScript> coveredScripts = [];
    private long coverageDocument;
    private Button? coverageExport;
    private readonly ListView coverageTable = new();
    private readonly TextBox coverageFilter = new();
    private const string CoverageInstructions = "Reload to start collecting coverage. Blue marks executed code and red marks unused code here and in Sources.";
    private readonly TextBlock coverageStatus = Design.Text(CoverageInstructions, "Muted", 12);
    private readonly ComboBox coverageType = new() { ItemsSource = new[] { "All", "JavaScript", "CSS" }, SelectedIndex = 0 };
    private readonly ComboBox coverageMode = new() { ItemsSource = new[] { "Per function", "Per block" }, SelectedIndex = 0 };
    private Button? coverageRecord, coverageUpdate, coverageRestart, coverageClear;
    private bool coverageActive, coverageBusy;

    internal sealed record CoverageEntry(string Url, string Kind, int Total, int Used, int First, string? SheetId = null,
        string? ScriptId = null)
    {
        public string TotalLabel => Total.ToString("N0");
        public string UnusedLabel => $"{Total - Used:N0}  ({CoveragePercent(Total - Used, Total)})";
        public override string ToString() => $"{Kind}    {Used:N0} / {Total:N0} used    {UnusedLabel} unused    {Url}";
    }

    private static string CoveragePercent(long count, long total) =>
        total == 0 || count == 0 ? "0%" : count == total ? "100%" : $"{100d * count / total:F1}%";

    private void ObserveCoverageSheets()
    {
        Subscribe("CSS.styleSheetAdded", e =>
        {
            var header = e.GetProperty("header");
            if (header.GetProperty("styleSheetId").GetString() is not { } id || coverageSheets.Count >= 4096 ||
                header.GetProperty("origin").GetString() == "user-agent") return;
            var url = header.GetProperty("sourceURL").GetString();
            var inline = header.GetProperty("isInline").GetBoolean() || string.IsNullOrEmpty(url) ||
                header.TryGetProperty("isConstructed", out var constructed) && constructed.GetBoolean();
            if (string.IsNullOrEmpty(url)) url = inspectedCore?.Source ?? "";
            coverageSheets[id] = new(id, header.GetProperty("frameId").GetString()!, url,
                header.GetProperty("length").GetInt32(), inline);
        });
        Subscribe("CSS.styleSheetRemoved", e =>
        {
            if (e.GetProperty("styleSheetId").GetString() is not { } id) return;
            coverageSheets.Remove(id);
            cssUsage.Remove(id);
            if (coverageSourceFiles.Remove(id)) ScheduleSourceRefresh();
        });
    }

    private void BuildCoveragePane()
    {
        var panel = new DockPanel();
        var bar = new WrapPanel { Margin = new Thickness(5) };
        coverageRecord = Design.Button("Reload", "Reload and start coverage", () => _ = ToggleCoverage());
        bar.Children.Add(coverageRecord);
        coverageRestart = Design.Button("Restart", "Restart coverage and reload", () => _ = ToggleCoverage(restart: true));
        coverageRestart.Visibility = Visibility.Collapsed;
        bar.Children.Add(coverageRestart);
        coverageUpdate = Design.Button("Update CSS", "Update CSS coverage", () => _ = ToggleCoverage(update: true));
        coverageUpdate.IsEnabled = false;
        bar.Children.Add(coverageUpdate);
        coverageExport = Design.Button("Export…", "Export JavaScript coverage with source text", () => _ = ExportCoverage());
        coverageExport.IsEnabled = false;
        bar.Children.Add(coverageExport);
        coverageClear = Design.Button("Clear", "Clear coverage", () =>
        {
            if (coverageActive || coverageBusy) return;
            ResetScriptCoverage();
            coverageResults.Clear();
            RenderCoverage();
        });
        coverageClear.IsEnabled = false;
        bar.Children.Add(coverageClear);
        AutomationProperties.SetAutomationId(coverageMode, "CoverageMode");
        bar.Children.Add(coverageMode);
        AutomationProperties.SetAutomationId(coverageType, "CoverageType");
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
        BuildCoverageColumns();
        coverageTable.MouseDoubleClick += (_, e) =>
        {
            if (e.OriginalSource is DependencyObject hit &&
                ItemsControl.ContainerFromElement(coverageTable, hit) is ListViewItem) _ = OpenCoverageEntry();
        };
        coverageTable.KeyDown += (_, e) => { if (e.Key == Key.Enter) { e.Handled = true; _ = OpenCoverageEntry(); } };
        panel.Children.Add(coverageTable);
        coveragePane.Child = panel;
    }

    private void BuildCoverageColumns()
    {
        coverageTable.SelectionMode = SelectionMode.Single;
        var columns = new GridView { AllowsColumnReorder = false };
        GridViewColumn Column(string label, string field, double width)
        {
            var column = new GridViewColumn { Header = MakeColumnHeader(label), Width = width,
                DisplayMemberBinding = new Binding(field) };
            columns.Columns.Add(column);
            return column;
        }
        var url = Column("URL", nameof(CoverageEntry.Url), 260);
        Column("Type", nameof(CoverageEntry.Kind), 86);
        Column("Total", nameof(CoverageEntry.TotalLabel), 85);
        Column("Unused", nameof(CoverageEntry.UnusedLabel), 144);
        columns.Columns.Add(new GridViewColumn { Header = MakeColumnHeader("Usage"), Width = 160,
            CellTemplate = new DataTemplate { VisualTree = new FrameworkElementFactory(typeof(CoverageBar)) } });
        coverageTable.View = columns;
        var rowStyle = new Style(typeof(ListViewItem), TryFindResource(typeof(ListViewItem)) as Style);
        rowStyle.Setters.Add(new Setter(Control.HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch));
        rowStyle.Setters.Add(new Setter(ToolTipProperty, new Binding(nameof(CoverageEntry.Url))));
        coverageTable.ItemContainerStyle = rowStyle;
        coverageTable.SizeChanged += (_, e) =>
        {
            if (e.WidthChanged) url.Width = Math.Max(150, e.NewSize.Width - 500);
        };
        var menu = new ContextMenu();
        var open = new MenuItem { Header = "Open in Sources panel" };
        var copy = new MenuItem { Header = "Copy URL" };
        open.Click += (_, _) => _ = OpenCoverageEntry();
        copy.Click += (_, _) =>
        {
            if (coverageTable.SelectedItem is CoverageEntry item) CopyNetwork(() => item.Url, coverageStatus);
        };
        menu.Items.Add(open);
        menu.Items.Add(copy);
        coverageTable.ContextMenu = menu;
        coverageTable.PreviewMouseRightButtonDown += (_, e) =>
        {
            if (e.OriginalSource is DependencyObject hit)
                coverageTable.SelectedItem = (ItemsControl.ContainerFromElement(coverageTable, hit) as ListViewItem)?.Content;
        };
        coverageTable.ContextMenuOpening += (_, e) => e.Handled = coverageTable.SelectedItem == null;
    }

    private async Task OpenCoverageEntry()
    {
        if (dead || !Target.CanUseInspector || coverageTable.SelectedItem is not CoverageEntry entry) return;
        var document = Target.InspectorDocument;
        bool Current() => CurrentDocument(document) && tool == InspectorTool.Coverage && ReferenceEquals(coverageTable.SelectedItem, entry);
        await RefreshSources();
        if (!Current()) return;
        SourceFile? file = null;
        if (entry.SheetId is { } id)
        {
            if (coverageSheets.TryGetValue(id, out var sheet))
            {
                if (!sheet.Inline)
                    file = sourceFiles.FirstOrDefault(source => source.FrameId == sheet.FrameId &&
                        source.Language == "css" && source.Url == sheet.Url);
                // Inline and constructed sheets have no independent page resource.
                // Keep their offsets relative to their own text, never the HTML.
                if (file == null && sourceFrames.Any(frame => frame.Id == sheet.FrameId))
                {
                    if (!coverageSourceFiles.TryGetValue(id, out file))
                    {
                        file = new SourceFile(sheet.FrameId, "", $"Stylesheet {id}.css", "css", SheetId: id);
                        coverageSourceFiles.Add(id, file);
                        await RefreshSources();
                        if (!Current() || !coverageSheets.ContainsKey(id)) return;
                    }
                }
            }
        }
        else if (entry.ScriptId is { } scriptId && coverageDocument == document &&
            coveredScripts.Any(script => script.Id == scriptId) && sourceFrames.Length != 0)
        {
            // A sourceURL may name an inline/evaluated script, and several V8
            // scripts may have the same URL. Open the recorded script by ID.
            await EnableScriptSearch();
            if (!Current()) return;
            file = sourceFiles.FirstOrDefault(source => source.ScriptId == scriptId);
            if (file == null)
            {
                file = new SourceFile(sourceFrames[0].Id, "", entry.Url, "js", scriptId);
                coverageSourceFiles["script:" + scriptId] = file;
                await RefreshSources();
                if (!Current()) return;
            }
        }
        else if (entry.ScriptId == null) file = sourceFiles.FirstOrDefault(source => source.Url == entry.Url);
        if (file != null)
        {
            ShowTool(InspectorTool.Sources);
            // Coverage offsets refer to the current stylesheet, which can differ
            // from the document cache after CSSOM edits or network eviction.
            await OpenSource(file, entry.First, 1, entry.SheetId);
        }
        else coverageStatus.Text = "Source unavailable for this resource.";
    }

    private void RenderCoverage()
    {
        var type = coverageType.SelectedIndex == 0 ? null : coverageType.SelectedItem as string;
        var filter = coverageFilter.Text.Trim();
        var rows = coverageResults.Where(x => (type == null || x.Kind == type) &&
            x.Url.Contains(filter, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(x => x.Total - x.Used).ThenBy(x => x.Url, StringComparer.Ordinal).ToArray();
        coverageTable.SetValue(CoverageBar.MaximumProperty, rows.Length == 0 ? 1 : rows.Max(row => row.Total));
        coverageTable.ItemsSource = rows;
        if (coverageClear != null) coverageClear.IsEnabled = !coverageActive && coverageResults.Count != 0;
        var prefix = coverageActive ? "Recording. CSS snapshot only. " : "";
        var total = rows.Sum(x => (long)x.Total);
        var used = rows.Sum(x => (long)x.Used);
        coverageStatus.Text = coverageResults.Count == 0 ? (coverageActive ? "Recording coverage…" : CoverageInstructions)
            : rows.Length == 0 ? prefix + "No files match the filter."
            : $"{prefix}{rows.Length} resources    {used:N0} of {total:N0} characters used ({CoveragePercent(used, total)})    {total - used:N0} unused";
    }

    // V8 emits nested block offsets in UTF-16. At any offset the narrowest active range wins.
    internal static (int Total, int Used, int First) CountBlocks(List<(int Start, int End, bool Used)> blocks,
        List<UsedRange>? ranges = null)
    {
        blocks.Sort((a, b) => a.Start != b.Start ? a.Start.CompareTo(b.Start) : b.End.CompareTo(a.End));
        var active = new Stack<(int End, bool Used)>();
        int used = 0, cursor = 0, first = -1;
        void CoverTo(int end)
        {
            if (end <= cursor) return;
            if (active.TryPeek(out var span) && span.Used)
            {
                used += end - cursor;
                if (ranges != null)
                {
                    if (ranges.Count > 0 && ranges[^1].End == cursor)
                        ranges[^1] = ranges[^1] with { End = end };
                    else ranges.Add(new(cursor, end));
                }
            }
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

    private void ResetScriptCoverage()
    {
        coveredScripts.Clear();
        lineNumbers?.SetUsage([]);
        if (coverageExport != null) coverageExport.IsEnabled = false;
    }

    private void UpdateCoverageMarks(SourceFile file)
    {
        lineNumbers.SetUsage([]);
        if (!file.Script || !CurrentDocument(coverageDocument) || coveredScripts.Count == 0) return;
        var matches = coveredScripts.Where(s => file.ScriptId != null ? s.Id == file.ScriptId :
            s.Url == file.Url && s.Length == originalSourceText.Length).Take(2).ToArray();
        if (matches.Length != 1) return;
        var ranges = matches[0].Ranges;
        // 0 is blank, 1 unused, 2 executed. A mixed line counts as executed.
        var lines = new byte[originalNewlines.Count + 1];
        int line = 0, range = 0;
        for (var i = 0; i < originalSourceText.Length; i++)
        {
            var c = originalSourceText[i];
            if (c == '\n') { line++; continue; }
            if (lines[line] == 2 || char.IsWhiteSpace(c)) continue;
            while (range < ranges.Count && ranges[range].End <= i) range++;
            lines[line] = range < ranges.Count && ranges[range].Start <= i ? (byte)2 : (byte)1;
        }
        lineNumbers.SetUsage(lines);
    }

    // Match Search's JSON export. Source is read on demand and is never
    // retained in the coverage table or fetched again from a site's URL.
    internal async Task<bool> ExportCoverage(string? path = null)
    {
        var document = coverageDocument;
        if (coverageActive || coverageBusy || coveredScripts.Count == 0 || !CurrentDocument(document) ||
            !Target.CanUseInspector || inspectedCore is not { } core || coverageExport == null) return false;
        if (path == null)
        {
            var picker = new SaveFileDialog { Filter = "JavaScript coverage|*.json", DefaultExt = ".json",
                FileName = $"Coverage-{DateTime.Now:yyyyMMdd'T'HHmmss}.json" };
            if (picker.ShowDialog(Window.GetWindow(this)) != true || !CurrentDocument(document)) return false;
            path = picker.FileName;
        }
        coverageBusy = true;
        coverageExport.IsEnabled = false;
        string? temporary = null;
        try
        {
            var entries = coveredScripts.OrderBy(s => s.Url, StringComparer.Ordinal).ToArray();
            await EnableScriptSearch();
            if (!CurrentDocument(document) || !Target.CanUseInspector) return false;
            var staging = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, $".coverage-{Guid.NewGuid():N}.tmp");
            int written = 0;
            var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
            await using (var stream = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true))
            {
                temporary = staging;
                await stream.WriteAsync("["u8.ToArray());
                foreach (var script in entries)
                {
                    if (!CurrentDocument(document) || !Target.CanUseInspector) return false;
                    string? text;
                    try
                    {
                        var result = await InspectorProtocol.Call(core, "Debugger.getScriptSource", new { scriptId = script.Id });
                        text = result.GetProperty("scriptSource").GetString();
                    }
                    catch (Exception error) when (InspectorProtocol.Unavailable(error)) { continue; }
                    if (text == null || script.Ranges.Count > 0 && script.Ranges[^1].End > text.Length) continue;
                    if (written > 0) await stream.WriteAsync(","u8.ToArray());
                    await Task.Run(() => JsonSerializer.SerializeAsync(stream, new { script.Url, script.Ranges, text }, options));
                    written++;
                }
                await stream.WriteAsync("]"u8.ToArray());
            }
            if (!CurrentDocument(document) || !Target.CanUseInspector) return false;
            if (written == 0)
            {
                coverageStatus.Text = "No recorded script source is still available.";
                return false;
            }
            File.Move(temporary, path, overwrite: true);
            temporary = null;
            coverageStatus.Text = $"Exported {written} of {entries.Length} scripts to {Path.GetFileName(path)}.";
            return true;
        }
        catch (Exception error) when (InspectorProtocol.Unavailable(error) ||
            error is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            if (CurrentDocument(document)) coverageStatus.Text = "Could not export coverage.";
            return false;
        }
        finally
        {
            if (temporary != null)
                try { File.Delete(temporary); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            coverageBusy = false;
            coverageExport.IsEnabled = CurrentDocument(document) && coveredScripts.Count != 0;
        }
    }

    // Unlike V8's nested execution blocks, CSS deltas add used spans. Chromium
    // can omit every unused rule, including the entire tail of a stylesheet.
    internal static (int Used, int First) CountCSSUsage(int length, IEnumerable<(int Start, int End)> ranges)
    {
        int cursor = 0, used = 0, first = -1;
        foreach (var (start, end) in ranges.OrderBy(span => span.Start))
        {
            if (start < 0 || start >= length || end <= start || end <= cursor) continue;
            if (first < 0 && start > cursor) first = cursor;
            var limit = Math.Min(end, length);
            used += limit - Math.Max(start, cursor);
            cursor = limit;
        }
        return (used, first >= 0 ? first : cursor < length ? cursor : 0);
    }

    private void MergeCSSUsage(JsonElement usage)
    {
        foreach (var rule in usage.EnumerateArray())
        {
            if (!rule.GetProperty("used").GetBoolean() ||
                rule.GetProperty("styleSheetId").GetString() is not { } id || !coverageSheets.ContainsKey(id)) continue;
            if (!cssUsage.TryGetValue(id, out var ranges)) cssUsage[id] = ranges = [];
            ranges.Add((rule.GetProperty("startOffset").GetInt32(), rule.GetProperty("endOffset").GetInt32()));
        }
    }

    private void UpdateCSSResults()
    {
        coverageResults.RemoveAll(entry => entry.Kind == "CSS");
        foreach (var sheet in coverageSheets.Values)
        {
            if (sheet.Length <= 0) continue;
            var (used, first) = CountCSSUsage(sheet.Length, cssUsage.GetValueOrDefault(sheet.Id) ?? []);
            var title = sheet.Inline ? $"{sheet.Url} (inline {sheet.Id})" : sheet.Url;
            coverageResults.Add(new(title, "CSS", sheet.Length, used, first, sheet.Id));
        }
        RenderCoverage();
    }

    private async Task ToggleCoverage(bool update = false, bool restart = false)
    {
        if (dead || coverageBusy || inspectedCore is not { } core || coverageRecord == null || coverageUpdate == null ||
            coverageRestart == null || coverageClear == null || (update || restart) && !coverageActive) return;
        if (RecordingPerformance || performanceBusy) { coverageStatus.Text = "Stop the Performance recording first."; return; }
        coverageBusy = true;
        coverageRecord.IsEnabled = coverageUpdate.IsEnabled = coverageRestart.IsEnabled = coverageClear.IsEnabled = false;
        try
        {
            if (restart)
            {
                if (!Target.CanUseInspector) return;
                await InspectorProtocol.Call(core, "CSS.stopRuleUsageTracking");
                if (dead) return;
                await InspectorProtocol.Call(core, "Profiler.stopPreciseCoverage");
                if (dead) return;
                coverageActive = false;
            }
            if (!coverageActive)
            {
                if (!Target.CanUseInspector) return;
                ResetScriptCoverage();
                cssUsage.Clear();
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
                try
                {
                    var delta = await InspectorProtocol.Call(core, "CSS.takeCoverageDelta");
                    if (dead) return;
                    MergeCSSUsage(delta.GetProperty("coverage"));
                }
                catch (Exception error) when (InspectorProtocol.Unavailable(error))
                {
                    // Older runtimes can still return the usage at stop.
                    if (dead) return;
                    if (update)
                    {
                        coverageStatus.Text = "Live CSS updates are unavailable. Stop recording to see coverage.";
                        return;
                    }
                }
                if (update) { UpdateCSSResults(); return; }
                coverageDocument = Target.InspectorDocument;
                var scripts = await InspectorProtocol.Call(core, "Profiler.takePreciseCoverage");
                if (dead) return;
                var sheets = await InspectorProtocol.Call(core, "CSS.stopRuleUsageTracking");
                if (dead) return;
                await InspectorProtocol.Call(core, "Profiler.stopPreciseCoverage");
                if (dead) return;
                coverageActive = false;
                if (!CurrentDocument(coverageDocument))
                {
                    coverageStatus.Text = "The page changed while collecting coverage. Record it again.";
                    return;
                }
                MergeCSSUsage(sheets.GetProperty("ruleUsage"));
                foreach (var script in scripts.GetProperty("result").EnumerateArray())
                {
                    if (script.GetProperty("url").GetString() is not { Length: > 0 } url) continue;
                    var ranges = script.GetProperty("functions").EnumerateArray().SelectMany(f => f.GetProperty("ranges").EnumerateArray())
                        .Select(r => (r.GetProperty("startOffset").GetInt32(), r.GetProperty("endOffset").GetInt32(), r.GetProperty("count").GetDouble() > 0)).ToList();
                    var usedRanges = new List<UsedRange>();
                    var (total, used, first) = CountBlocks(ranges, usedRanges);
                    if (total <= 0) continue;
                    var scriptId = script.GetProperty("scriptId").GetString();
                    if (scriptId != null && Uri.TryCreate(url, UriKind.Absolute, out var address) && address.Scheme is "http" or "https")
                        coveredScripts.Add(new(scriptId, url, total, usedRanges));
                    coverageResults.Add(new(url, "JavaScript", total, used, first, ScriptId: scriptId));
                }
                if (selectedSource != null) UpdateCoverageMarks(selectedSource);
                UpdateCSSResults();
                if (coverageExport != null) coverageExport.IsEnabled = coveredScripts.Count != 0;
                cssUsage.Clear();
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
            coverageRestart.Visibility = coverageActive ? Visibility.Visible : Visibility.Collapsed;
            coverageRestart.IsEnabled = coverageActive;
            coverageClear.IsEnabled = !coverageActive && coverageResults.Count > 0;
            coverageUpdate.IsEnabled = coverageActive;
            coverageMode.IsEnabled = !coverageActive;
            coverageBusy = false;
        }
    }

    private void EndCoverage(CoreWebView2 core)
    {
        if (!coverageActive) return;
        coverageActive = false;
        cssUsage.Clear();
        _ = DiagnosticCall(core, "Profiler.stopPreciseCoverage");
        _ = DiagnosticCall(core, "CSS.stopRuleUsageTracking");
    }
}

// The longest visible file fills the column. Only realized rows draw bars.
internal sealed class CoverageBar : FrameworkElement
{
    internal static readonly DependencyProperty MaximumProperty = DependencyProperty.RegisterAttached("Maximum",
        typeof(int), typeof(CoverageBar), new FrameworkPropertyMetadata(1,
            FrameworkPropertyMetadataOptions.Inherits | FrameworkPropertyMetadataOptions.AffectsRender));

    public CoverageBar()
    {
        Height = 10;
        HorizontalAlignment = HorizontalAlignment.Stretch;
        DataContextChanged += (_, _) => InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (DataContext is not InspectorView.CoverageEntry row || ActualWidth <= 0) return;
        var scale = ActualWidth / Math.Max(1, (int)GetValue(MaximumProperty));
        dc.DrawRectangle(Brushes.DodgerBlue, null, new Rect(0, 0, row.Used * scale, ActualHeight));
        dc.DrawRectangle(Brushes.IndianRed, null, new Rect(row.Used * scale, 0, (row.Total - row.Used) * scale, ActualHeight));
    }
}
