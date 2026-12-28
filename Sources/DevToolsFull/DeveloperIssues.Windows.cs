using System.Text.Json;
using Microsoft.Web.WebView2.Core;

namespace Search.Windows;

internal sealed partial class InspectorView
{
    private readonly Border issuesPane = new();
    private readonly Dictionary<string, List<string>> issueGroups = [];
    private readonly ListBox issueList = new();
    private readonly TextBox issueDetails = new() { IsReadOnly = true, TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    private readonly TextBox issueFilter = new();
    private int issueBytes;

    private static async Task DiagnosticCall(CoreWebView2 core, string method)
    {
        try { await InspectorProtocol.Call(core, method); }
        catch (Exception error) when (InspectorProtocol.Unavailable(error)) { }
    }

    private void ObserveDiagnostics(CoreWebView2 core)
    {
        Subscribe("CSS.styleSheetAdded", e =>
        {
            var h = e.GetProperty("header");
            if (h.GetProperty("styleSheetId").GetString() is { } id && sheetUrls.Count < 4096)
                sheetUrls[id] = h.GetProperty("sourceURL").GetString() is { Length: > 0 } url ? url : "Inline style";
        });
        Subscribe("CSS.styleSheetRemoved", e =>
        {
            if (e.GetProperty("styleSheetId").GetString() is { } id) sheetUrls.Remove(id);
        });
        if (!FullToolsEnabled) return;
        Subscribe("Audits.issueAdded", e =>
        {
            var issue = e.GetProperty("issue");
            if (issue.GetProperty("code").GetString() is not { } code || issueBytes >= 1024 * 1024) return;
            var details = JsonSerializer.Serialize(issue.GetProperty("details"), new JsonSerializerOptions { WriteIndented = true });
            if (details.Length > 32768) details = details[..32768] + "…";
            if (!issueGroups.TryGetValue(code, out var rows)) issueGroups[code] = rows = [];
            if (rows.Count >= 100 || rows.Contains(details)) return;
            issueBytes += details.Length * 2;
            rows.Add(details);
            if (tool == InspectorTool.Issues) RenderIssues();
        });
        _ = DiagnosticCall(core, "Audits.enable");
    }

    private void CloseDiagnostics()
    {
        if (inspectedCore is not { } core) return;
        EndCoverage(core);
        if (FullToolsEnabled) _ = DiagnosticCall(core, "Audits.disable");
        sheetUrls.Clear();
        ClearIssues();
    }

    private void ClearIssues()
    {
        issueGroups.Clear();
        issueBytes = 0;
        issueList.ItemsSource = null;
        issueDetails.Clear();
    }

    private sealed record IssueRow(string Code, int Count)
    {
        public override string ToString() => $"{Code}   ({Count})";
    }

    private void BuildIssuesPane()
    {
        var panel = new DockPanel();
        var bar = new DockPanel { Margin = new Thickness(5) };
        bar.Children.Add(Design.Button("Clear", "Clear issues", ClearIssues));
        SetEntry(issueFilter, "IssuesFilter", "Filter issues");
        issueFilter.TextChanged += (_, _) => RenderIssues();
        bar.Children.Add(issueFilter);
        DockPanel.SetDock(bar, Dock.Top);
        panel.Children.Add(bar);
        StyleList(issueList, "IssuesList", "Page issues");
        issueList.MaxHeight = 165;
        DockPanel.SetDock(issueList, Dock.Top);
        issueList.SelectionChanged += (_, _) =>
        {
            issueDetails.Text = issueList.SelectedItem is IssueRow row && issueGroups.TryGetValue(row.Code, out var rows)
                ? string.Join("\n\n", rows) : "";
        };
        panel.Children.Add(issueList);
        SetEntry(issueDetails, "IssueDetails", "Affected resources");
        panel.Children.Add(issueDetails);
        issuesPane.Child = panel;
    }

    private void RenderIssues()
    {
        var previous = (issueList.SelectedItem as IssueRow)?.Code;
        var rows = issueGroups.Where(x => x.Key.Contains(issueFilter.Text, StringComparison.OrdinalIgnoreCase))
            .OrderBy(x => x.Key).Select(x => new IssueRow(x.Key, x.Value.Count)).ToArray();
        issueList.ItemsSource = rows;
        if (rows.Length == 0) issueDetails.Text = issueGroups.Count == 0 ? "No issues detected yet." : "No matching issues.";
        else issueList.SelectedItem = rows.FirstOrDefault(x => x.Code == previous) ?? rows[0];
    }
}
