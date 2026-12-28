using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows.Automation;
using Microsoft.Web.WebView2.Core;

namespace Search.Windows;

internal static class DeveloperStyle
{
    // WAI-ARIA, DPub and Graphics concrete roles from DeveloperIssuesIsolation.swift.
    private static readonly HashSet<string> Roles = new(StringComparer.OrdinalIgnoreCase)
    {
        "alert", "alertdialog", "application", "article", "banner", "blockquote", "button", "caption", "cell",
        "checkbox", "code", "columnheader", "combobox", "comment", "complementary", "contentinfo", "definition",
        "deletion", "dialog", "directory", "document", "emphasis", "feed", "figure", "form", "generic", "grid",
        "gridcell", "group", "heading", "img", "image", "insertion", "link", "list", "listbox", "listitem", "log", "main",
        "mark", "marquee", "math", "menu", "menubar", "menuitem", "menuitemcheckbox", "menuitemradio", "meter",
        "navigation", "none", "note", "option", "paragraph", "presentation", "progressbar", "radio", "radiogroup",
        "region", "row", "rowgroup", "rowheader", "scrollbar", "search", "searchbox", "separator", "slider",
        "spinbutton", "status", "strong", "subscript", "suggestion", "superscript", "switch", "tab", "table",
        "tablist", "tabpanel", "term", "textbox", "time", "timer", "toolbar", "tooltip", "tree", "treegrid", "treeitem",
        "doc-abstract", "doc-acknowledgments", "doc-afterword", "doc-appendix", "doc-backlink", "doc-biblioentry",
        "doc-bibliography", "doc-biblioref", "doc-chapter", "doc-colophon", "doc-conclusion", "doc-cover",
        "doc-credit", "doc-credits", "doc-dedication", "doc-endnote", "doc-endnotes", "doc-epigraph", "doc-epilogue",
        "doc-errata", "doc-example", "doc-footnote", "doc-foreword", "doc-glossary", "doc-glossref", "doc-index",
        "doc-introduction", "doc-noteref", "doc-notice", "doc-pagebreak", "doc-pagefooter", "doc-pageheader",
        "doc-pagelist", "doc-part", "doc-preface", "doc-prologue", "doc-pullquote", "doc-qna", "doc-subtitle",
        "doc-tip", "doc-toc", "graphics-document", "graphics-object", "graphics-symbol",
    };

    internal static bool UnknownRole(string value)
    {
        var tokens = value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return tokens.Length > 0 && !tokens.Any(Roles.Contains);
    }

    // Same coefficients as DeveloperColorContrast.swift, adapted from Chromium
    // DevTools ColorUtils.ts. See Resources/LICENSE-Chromium-DevTools.txt.
    internal static double Apca(Color foreground, Color background)
    {
        static double Luminance(Color color)
        {
            double Channel(byte component) => Math.Pow(component / 255d, 2.4);
            var value = .2126729 * Channel(color.R) + .7151522 * Channel(color.G) + .072175 * Channel(color.B);
            return value > .022 ? value : value + Math.Pow(.022 - value, 1.414);
        }
        var text = Luminance(foreground);
        var ground = Luminance(background);
        if (Math.Abs(text - ground) < .0005) return 0;
        if (ground > text)
        {
            var score = (Math.Pow(ground, .56) - Math.Pow(text, .57)) * 1.14;
            return score < .1 ? 0 : (score - .027) * 100;
        }
        var reverse = (Math.Pow(ground, .65) - Math.Pow(text, .62)) * 1.14;
        return reverse > -.1 ? 0 : (reverse + .027) * 100;
    }

    internal static (string? Direction, bool Dense) AutoFlow(string value)
    {
        var words = value.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return (words.FirstOrDefault(word => word != "dense"), words.Contains("dense"));
    }

    internal static IEnumerable<string> Filter(IEnumerable<string> lines, string query)
    {
        if (query.Length >= 2 && query[0] == '/' && query[^1] == '/')
        {
            try
            {
                var match = new Regex(query[1..^1], RegexOptions.IgnoreCase | RegexOptions.CultureInvariant |
                    RegexOptions.NonBacktracking, TimeSpan.FromMilliseconds(50));
                return lines.Where(line => match.IsMatch(line)).ToArray();
            }
            catch (Exception e) when (e is ArgumentException or NotSupportedException or RegexMatchTimeoutException)
            {
                return ["Invalid or unsupported regular expression."];
            }
        }
        return lines.Where(line => line.Contains(query, StringComparison.OrdinalIgnoreCase));
    }

    // Keep a property's original position when a later declaration replaces it.
    internal static Dictionary<string, string> Ordered(IEnumerable<(string Name, string Value)> declarations)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, value) in declarations) result[name] = value;
        return result;
    }

    private static Color? OpaqueColor(string? css)
    {
        if (css == null) return null;
        var rgb = Regex.Match(css, @"^rgb\((\d+),\s*(\d+),\s*(\d+)\)$");
        return rgb.Success && byte.TryParse(rgb.Groups[1].Value, out var r) &&
            byte.TryParse(rgb.Groups[2].Value, out var g) && byte.TryParse(rgb.Groups[3].Value, out var b)
            ? Color.FromRgb(r, g, b) : null;
    }

    private static IEnumerable<(string, string)> Properties(JsonElement style, string key)
    {
        if (!style.TryGetProperty(key, out var properties)) yield break;
        foreach (var p in properties.EnumerateArray())
        {
            if (p.TryGetProperty("disabled", out var disabled) && disabled.GetBoolean() ||
                p.TryGetProperty("implicit", out var implicitValue) && implicitValue.GetBoolean()) continue;
            yield return (p.GetProperty("name").GetString()!, p.GetProperty("value").GetString()!);
        }
    }

    internal static (string[] Rules, string[] Computed) Describe(JsonElement cascade, JsonElement values)
    {
        var computed = Ordered(Properties(values, "computedStyle"));
        var rules = new List<string>();
        var variables = new Dictionary<string, string>(StringComparer.Ordinal);
        var hints = new Dictionary<string, string>(StringComparer.Ordinal);
        void Rule(string label, JsonElement style, bool inherited)
        {
            var declarations = Ordered(Properties(style, "cssProperties"));
            foreach (var (name, value) in declarations)
            {
                if (name.StartsWith("--", StringComparison.Ordinal)) variables.TryAdd(name, value);
                else if (!inherited && (value.Contains("var(") || value.Contains("calc("))) hints.TryAdd(name, value);
            }
            if (inherited || declarations.Count == 0) return;
            rules.Add(label + " {");
            foreach (var (name, value) in declarations) rules.Add($"  {name}: {value};");
            rules.Add("}");
        }
        void Cascade(JsonElement source, bool inherited)
        {
            if (source.TryGetProperty("inlineStyle", out var inline)) Rule("element.style", inline, inherited);
            if (!source.TryGetProperty("matchedCSSRules", out var matches)) return;
            foreach (var match in matches.EnumerateArray().Reverse())
            {
                var rule = match.GetProperty("rule");
                var selector = rule.GetProperty("selectorList").GetProperty("text").GetString()!;
                if (rule.GetProperty("origin").GetString() == "user-agent") selector += "  /* user agent */";
                Rule(selector, rule.GetProperty("style"), inherited);
            }
        }
        Cascade(cascade, false);
        if (cascade.TryGetProperty("inherited", out var parents))
            foreach (var parent in parents.EnumerateArray()) Cascade(parent, true);

        var summary = new List<string>();
        foreach (var (name, value) in hints)
        {
            if (!computed.TryGetValue(name, out var used)) continue;
            summary.Add($"{name}: {value} = {used}");
            foreach (Match reference in Regex.Matches(value, @"var\(\s*(--[\w-]+)"))
            {
                var variable = reference.Groups[1].Value;
                var seen = new HashSet<string>();
                while (seen.Count < 20 && seen.Add(variable) && variables.TryGetValue(variable, out var expression))
                {
                    summary.Add($"  {variable}: {expression}");
                    var next = Regex.Match(expression, @"var\(\s*(--[\w-]+)");
                    if (!next.Success) break;
                    variable = next.Groups[1].Value;
                }
                if (computed.TryGetValue(reference.Groups[1].Value, out var resolved)) summary.Add("  Value: " + resolved.Trim());
            }
        }
        if (OpaqueColor(computed.GetValueOrDefault("color")) is { } foreground &&
            OpaqueColor(computed.GetValueOrDefault("background-color")) is { } background)
            summary.Add($"APCA contrast: Lc {Apca(foreground, background):0.0}");
        if (computed.GetValueOrDefault("display") is "grid" or "inline-grid" &&
            computed.TryGetValue("grid-auto-flow", out var flow))
        {
            var (direction, dense) = AutoFlow(flow);
            summary.Add($"Grid flow: {direction ?? "row"}{(dense ? " · dense" : "")}");
        }
        return ([.. summary, .. rules], computed.OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => $"{pair.Key}: {pair.Value}").ToArray());
    }
}

internal sealed partial class InspectorView
{
    private sealed record AdoptedSheet(int BackendId, int Index, string Text, long Document);
    private readonly ComboBox elementMode = new() { MinWidth = 100, VerticalContentAlignment = VerticalAlignment.Center };
    private readonly TextBox styleQuery = new() { Margin = new Thickness(4, 0, 0, 0) };
    private readonly TextBlock sheetStatus = Design.Text("", "Muted", 11);
    private Button applySheet = null!;
    private AdoptedSheet? activeSheet;
    private string elementMarkup = "";
    private string[] matchedStyles = [];
    private string[] computedStyles = [];
    private InspectorNode? pendingStyles;
    private bool cssEnabled;

    private void BuildElementPane()
    {
        var editor = new DockPanel { Margin = new Thickness(3) };
        var bar = new DockPanel { Margin = new Thickness(0, 0, 0, 3) };
        DockPanel.SetDock(bar, Dock.Top);
        editor.Children.Add(bar);
        elementMode.ItemsSource = new[] { "Markup", "Styles", "Computed" };
        elementMode.SelectedIndex = 0;
        AutomationProperties.SetAutomationId(elementMode, "WebInspectorElementMode");
        AutomationProperties.SetName(elementMode, "Element details");
        elementMode.SelectionChanged += (_, _) =>
        {
            RequestElementStyles();
            RenderElementDetails();
        };
        bar.Children.Add(elementMode);
        applySheet = Design.Button("Apply", "Apply adopted style sheet", () => _ = ApplyAdoptedSheet());
        AutomationProperties.SetAutomationId(applySheet, "WebInspectorApplySheet");
        DockPanel.SetDock(applySheet, Dock.Right);
        bar.Children.Add(applySheet);
        SetEntry(styleQuery, "WebInspectorStyleFilter", "Filter styles by text or /regular expression/");
        styleQuery.TextChanged += (_, _) => RenderElementDetails();
        sheetStatus.VerticalAlignment = VerticalAlignment.Center;
        sheetStatus.TextTrimming = TextTrimming.CharacterEllipsis;
        bar.Children.Add(sheetStatus);
        bar.Children.Add(styleQuery);
        SetEntry(details, "WebInspectorNode", "Selected element markup");
        details.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        details.AcceptsReturn = true;
        details.FontFamily = ChromeFonts.Mono;
        editor.Children.Add(details);
        StyleList(elements, "WebInspectorElements", "Elements tree");
        elements.SelectedItemChanged += (_, e) =>
        {
            if (e.NewValue is not TreeViewItem selected) return;
            if (selected.Tag is InspectorNode node) ShowDetails(node);
            else if (selected.Tag is AdoptedSheet sheet)
            {
                detailsRevision++;
                pendingStyles = null;
                activeSheet = sheet;
                sheetStatus.Text = $"Adopted style sheet {sheet.Index + 1}";
                RenderElementDetails();
            }
        };
        var split = new Grid();
        split.ColumnDefinitions.Add(new ColumnDefinition());
        split.ColumnDefinitions.Add(new ColumnDefinition());
        split.RowDefinitions.Add(new RowDefinition());
        split.RowDefinitions.Add(new RowDefinition());
        split.Children.Add(elements);
        split.Children.Add(editor);
        split.SizeChanged += (_, _) =>
        {
            var wide = split.ActualWidth >= 630;
            split.ColumnDefinitions[1].Width = wide ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
            split.RowDefinitions[1].Height = wide ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
            Grid.SetColumn(editor, wide ? 1 : 0);
            Grid.SetRow(editor, wide ? 0 : 1);
        };
        elementPane.Children.Add(split);
        ResetElementDetails();
    }

    private void ResetElementDetails(string markup = "")
    {
        activeSheet = null;
        pendingStyles = null;
        elementMarkup = markup;
        matchedStyles = computedStyles = [];
        RenderElementDetails();
    }

    private void RenderElementDetails()
    {
        var editing = activeSheet != null;
        applySheet.Visibility = sheetStatus.Visibility = editing ? Visibility.Visible : Visibility.Collapsed;
        elementMode.Visibility = editing ? Visibility.Collapsed : Visibility.Visible;
        styleQuery.Visibility = !editing && elementMode.SelectedIndex > 0 ? Visibility.Visible : Visibility.Collapsed;
        details.IsReadOnly = !editing;
        details.IsUndoEnabled = false;
        details.Text = activeSheet?.Text ?? (elementMode.SelectedIndex == 0 ? elementMarkup :
            string.Join(Environment.NewLine, DeveloperStyle.Filter(
                elementMode.SelectedIndex == 1 ? matchedStyles : computedStyles, styleQuery.Text)));
        details.IsUndoEnabled = editing;
        details.ScrollToHome();
        details.ToolTip = editing ? "Edit the adopted style sheet and choose Apply." : elementMode.SelectedItem;
        AutomationProperties.SetName(details, editing ? "Adopted style sheet CSS" : $"Selected element {elementMode.SelectedItem}");
    }

    // Markup and tree navigation do not need a CSS snapshot for every selection.
    private void RequestElementStyles()
    {
        if (elementMode.SelectedIndex <= 0 || pendingStyles == null || dead || inspectedCore is not { } core) return;
        var node = pendingStyles;
        pendingStyles = null;
        _ = LoadElementStyles(core, node, Target.InspectorDocument, detailsRevision);
    }

    private async Task LoadElementStyles(CoreWebView2 core, InspectorNode node, long document, int revision)
    {
        bool Current() => CurrentDocument(document) && revision == detailsRevision;
        try
        {
            if (!cssEnabled)
            {
                await InspectorProtocol.Call(core, "DOM.enable");
                if (!Current()) return;
                await InspectorProtocol.Call(core, "CSS.enable");
                cssEnabled = true;
            }
            if (!Current()) return;
            var ids = await InspectorProtocol.Call(core, "DOM.pushNodesByBackendIdsToFrontend",
                new { backendNodeIds = new[] { node.BackendId } });
            if (!Current()) return;
            var nodeId = ids.GetProperty("nodeIds")[0].GetInt32();
            var rules = await InspectorProtocol.Call(core, "CSS.getMatchedStylesForNode", new { nodeId });
            if (!Current()) return;
            var values = await InspectorProtocol.Call(core, "CSS.getComputedStyleForNode", new { nodeId });
            if (!Current()) return;
            (matchedStyles, computedStyles) = DeveloperStyle.Describe(rules, values);
        }
        catch (Exception error) when (InspectorProtocol.Unavailable(error))
        {
            if (!Current()) return;
            matchedStyles = computedStyles = ["Styles are unavailable for this element."];
        }
        if (elementMode.SelectedIndex != 0) RenderElementDetails();
    }

    // Both the replacement and the previous CSS are data arguments. Verify
    // the live sheet before replacing it so a stale editor cannot clobber it.
    private const string SheetFunction = """
        function(marker, edit) {
            const result = [];
            let remaining = 512000;
            const sheets = this.adoptedStyleSheets || [];
            const read = sheet => {
                if (sheet.cssRules.length > 5000) return null;
                let text = "";
                for (const rule of sheet.cssRules) {
                    if (text) text += "\n";
                    text += rule.cssText;
                    if (text.length > 256000) return null;
                }
                return text;
            };
            for (let index = 0; index < sheets.length && index < 128; index++) {
                const sheet = sheets[index];
                if (sheet.cssRules[0]?.selectorText === marker) continue;
                let text = read(sheet);
                if (text == null || text.length > remaining) continue;
                if (edit) {
                    if (index !== edit.index || text !== edit.before) continue;
                    const check = new CSSStyleSheet();
                    check.replaceSync(edit.after);
                    if (edit.after.trim() && !check.cssRules.length) return [];
                    text = read(check);
                    if (text == null) return [];
                    sheet.replaceSync(edit.after);
                    return [{ index, text }];
                }
                remaining -= text.length;
                result.push({ index, text });
            }
            return result;
        }
        """;

    private async Task<AdoptedSheet[]> AdoptedSheets(int backendNodeId, long document, object? edit = null)
    {
        if (!CurrentDocument(document) || inspectedCore is not { } core) return [];
        var target = await InspectorProtocol.Call(core, "DOM.resolveNode", new { backendNodeId });
        var objectId = target.GetProperty("object").GetProperty("objectId").GetString();
        try
        {
            if (!CurrentDocument(document) || edit != null && !Target.CanUseInspector) return [];
            var result = await InspectorProtocol.Call(core, "Runtime.callFunctionOn", new
            {
                objectId, functionDeclaration = SheetFunction, returnByValue = true,
                arguments = new object[] { new { value = PageScripts.BrowserSheetSelector }, new { value = edit } }
            });
            if (!CurrentDocument(document)) return [];
            return result.GetProperty("result").GetProperty("value").EnumerateArray().Select(sheet =>
                new AdoptedSheet(backendNodeId, sheet.GetProperty("index").GetInt32(),
                    sheet.GetProperty("text").GetString() ?? "", document)).ToArray();
        }
        finally
        {
            try { await InspectorProtocol.Call(core, "Runtime.releaseObject", new { objectId }); }
            catch (Exception error) when (InspectorProtocol.Unavailable(error)) { }
        }
    }

    private async Task AddAdoptedSheets(TreeViewItem item, InspectorNode root, long document)
    {
        if (root.Title is not ("#document" or "#shadow-root (open)")) return;
        try
        {
            var sheets = await AdoptedSheets(root.BackendId, document);
            if (!CurrentDocument(document) || sheets.Length == 0) return;
            var group = new TreeViewItem { Header = "#adopted-style-sheets", IsExpanded = true };
            Design.Use(group, Control.ForegroundProperty, "Muted");
            foreach (var sheet in sheets)
            {
                var row = new TreeViewItem { Header = $"Style sheet {sheet.Index + 1}", Tag = sheet };
                Design.Use(row, Control.ForegroundProperty, "Ink");
                group.Items.Add(row);
            }
            item.Items.Insert(0, group);
        }
        catch (Exception error) when (InspectorProtocol.Unavailable(error)) { }
    }

    private async Task ApplyAdoptedSheet()
    {
        if (activeSheet is not { } sheet || elements.SelectedItem is not TreeViewItem row ||
            !ReferenceEquals(row.Tag, sheet) || !Target.CanUseInspector) return;
        if (details.Text.Length > 256000) { sheetStatus.Text = "Sheet too large to apply."; return; }
        applySheet.IsEnabled = false;
        var revision = detailsRevision;
        try
        {
            var result = await AdoptedSheets(sheet.BackendId, sheet.Document,
                new { index = sheet.Index, before = sheet.Text, after = details.Text });
            if (revision != detailsRevision || !CurrentDocument(sheet.Document)) return;
            if (result.Length == 1)
            {
                row.Tag = activeSheet = result[0];
                sheetStatus.Text = "Applied";
            }
            else sheetStatus.Text = "Check CSS or refresh changed sheet.";
        }
        catch (Exception error) when (InspectorProtocol.Unavailable(error))
        {
            if (revision == detailsRevision) sheetStatus.Text = "Cannot update this sheet.";
        }
        finally { applySheet.IsEnabled = true; }
    }
}
