using System.Globalization;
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

    internal static double Apca(Color foreground, Color background) =>
        DeveloperCssColor.From(foreground).Apca(DeveloperCssColor.From(background));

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

    internal sealed record MathStep(string Property, string Expression);
    internal sealed record Snapshot(List<string> Rules, string[] Computed, List<MathStep> Steps,
        Dictionary<string, string> Values);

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

    internal static Snapshot Describe(JsonElement cascade, JsonElement values)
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
                else if (!inherited && value.Length <= 4096 && hints.Count < 40 &&
                    Regex.IsMatch(value, @"\b(var|calc|min|max|clamp)\(", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                    hints.TryAdd(name, value);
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
        var steps = new List<MathStep>();
        foreach (var (name, value) in hints)
        {
            if (!computed.TryGetValue(name, out var used)) continue;
            summary.Add($"{name}: {value} = {used}");
            summary.AddRange(DeveloperStyleChains.VariableLines(value, variables, computed).Select(line => "  " + line));
            foreach (var step in DeveloperStyleChains.MathSteps(value).Take(40 - steps.Count))
                steps.Add(new(name, step));
        }
        if (computed.GetValueOrDefault("display") is "grid" or "inline-grid" &&
            computed.TryGetValue("grid-auto-flow", out var flow))
        {
            var (direction, dense) = AutoFlow(flow);
            summary.Add($"Grid flow: {direction ?? "row"}{(dense ? " · dense" : "")}");
        }
        return new([.. summary, .. rules], computed.OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => $"{pair.Key}: {pair.Value}").ToArray(), steps, computed);
    }

    internal static (string[] Lines, Dictionary<string, string> Suggestions) Contrast(
        Dictionary<string, string> values, DeveloperCssColor ground)
    {
        var suggestions = new Dictionary<string, string>();
        if (DeveloperCssColor.Parse(values.GetValueOrDefault("color")) is not { } text) return ([], suggestions);
        double.TryParse(values.GetValueOrDefault("font-size")?.Replace("px", ""), NumberStyles.Float,
            CultureInfo.InvariantCulture, out var size);
        var weight = values.GetValueOrDefault("font-weight");
        var bold = weight is "bold" or "bolder" || int.TryParse(weight, out var w) && w >= 700;
        var large = size >= 24 || size >= 18.66 && bold;
        var ratio = text.Ratio(ground);
        var lc = text.Apca(ground);
        var lines = new List<string>
        {
            $"Text {text.Hex} on {ground.Hex}" + (large ? " · large text" : ""),
            FormattableString.Invariant($"Contrast ratio: {Math.Floor(ratio * 100) / 100:0.00}")
        };
        void Check(string level, double threshold, bool apca)
        {
            var passed = (apca ? Math.Abs(lc) : ratio) >= threshold;
            var label = FormattableString.Invariant($"{level} {threshold}: ") + (passed ? "Pass" : "Fail");
            if (!passed && text.Suggestion(ground, threshold, apca) is { } fix)
            {
                suggestions.Add(level, fix.Hex);
                label += $" · try {fix.Hex}";
            }
            lines.Add(label);
        }
        Check("AA", large ? 3 : 4.5, false);
        Check("AAA", large ? 4.5 : 7, false);
        lines.Add(FormattableString.Invariant($"APCA contrast: Lc {lc:0.0}"));
        Check("APCA", large ? 60 : 75, true);
        return (lines.ToArray(), suggestions);
    }
}

internal sealed partial class InspectorView
{
    private sealed record AdoptedSheet(int BackendId, int Index, string Text, long Document);
    private readonly ComboBox elementMode = new() { MinWidth = 100, VerticalContentAlignment = VerticalAlignment.Center };
    private readonly TextBox styleQuery = new() { Margin = new Thickness(4, 0, 0, 0) };
    private readonly TextBlock sheetStatus = Design.Text("", "Muted", 11);
    private readonly WrapPanel contrastFixes = new();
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
        DockPanel.SetDock(contrastFixes, Dock.Bottom);
        editor.Children.Add(contrastFixes);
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
        contrastFixes.Children.Clear();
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
        contrastFixes.Visibility = !editing && elementMode.SelectedIndex == 1 && styleQuery.Text.Length == 0 &&
            contrastFixes.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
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
            var snapshot = DeveloperStyle.Describe(rules, values);
            try
            {
                var context = await StyleContext(core, node.BackendId, revision, document, snapshot.Steps);
                if (!Current()) return;
                if (context is { } data) AddStyleHints(snapshot, data, core, node, revision, document);
            }
            catch (Exception error) when (InspectorProtocol.Unavailable(error)) { }
            if (!Current()) return;
            matchedStyles = snapshot.Rules.ToArray();
            computedStyles = snapshot.Computed;
        }
        catch (Exception error) when (InspectorProtocol.Unavailable(error))
        {
            if (!Current()) return;
            matchedStyles = computedStyles = ["Styles are unavailable for this element."];
        }
        if (elementMode.SelectedIndex != 0) RenderElementDetails();
    }

    // Measure against the real containing block and inherited units. Like the
    // release, use a temporary inert div, never a clone of the inspected node.
    private const string StyleContextFunction = """
        function(steps, edit) {
            if (this.nodeType !== 1 || !this.isConnected) return null;
            const doc = this.ownerDocument, view = doc.defaultView;
            const computed = view.getComputedStyle(this), backgrounds = [];
            let current = this;
            while (current && backgrounds.length < 128) {
                const style = view.getComputedStyle(current);
                if (style.backgroundImage !== "none") { backgrounds.push(null); break; }
                backgrounds.push(style.backgroundColor);
                if (style.backgroundColor.startsWith("rgb(")) break;
                current = current.assignedSlot || current.parentElement || current.getRootNode().host;
            }
            if (current && backgrounds.length === 128) backgrounds.push(null);
            const before = JSON.stringify([computed.color, computed.fontWeight, computed.fontSize,
                this.style.color, this.style.getPropertyPriority("color"), backgrounds]);
            if (edit) {
                if (before !== edit.before) return null;
                this.style.setProperty("color", edit.color, this.style.getPropertyPriority("color"));
                return {applied: true};
            }
            const results = [];
            if (steps.length && this.parentElement && this.namespaceURI === "http://www.w3.org/1999/xhtml") {
                const probe = doc.createElement("div");
                const set = (key, value) => probe.style.setProperty(key, value, "important");
                set("all", "initial");
                set("display", "block");
                set("visibility", "hidden");
                set("pointer-events", "none");
                for (const key of ["font", "font-size", "line-height", "writing-mode", "direction", "box-sizing"])
                    set(key, computed.getPropertyValue(key));
                for (const key of Array.from(computed).filter(k => k.startsWith("--")).slice(0, 64))
                    probe.style.setProperty(key, computed.getPropertyValue(key));
                const allowed = /^(?:(?:min-|max-)?(?:width|height|inline-size|block-size)|(?:margin|padding)-(?:top|right|bottom|left)|row-gap|column-gap|font-size|line-height|letter-spacing|word-spacing|opacity)$/;
                try {
                    this.after(probe);
                    for (const {Property: key, Expression: step} of steps) {
                        const value = "calc(" + step + ")";
                        if (!allowed.test(key) || value.length > 4096 || !view.CSS.supports(key, value)) {
                            results.push(null);
                            continue;
                        }
                        const old = probe.style.getPropertyValue(key);
                        set(key, value);
                        results.push(view.getComputedStyle(probe).getPropertyValue(key).trim() || null);
                        set(key, old);
                    }
                } finally { probe.remove(); }
            }
            return {backgrounds, results, before};
        }
        """;

    private async Task<JsonElement?> StyleContext(CoreWebView2 core, int backendNodeId, int revision, long document,
        List<DeveloperStyle.MathStep> steps, object? edit = null)
    {
        var target = await InspectorProtocol.Call(core, "DOM.resolveNode", new { backendNodeId });
        var objectId = target.GetProperty("object").GetProperty("objectId").GetString();
        try
        {
            if (!CurrentDocument(document) || revision != detailsRevision || !Target.CanUseInspector) return null;
            var result = await InspectorProtocol.Call(core, "Runtime.callFunctionOn", new
            {
                objectId, functionDeclaration = StyleContextFunction, returnByValue = true, silent = true,
                arguments = new object[] { new { value = steps }, new { value = edit } }
            });
            return result.GetProperty("result").TryGetProperty("value", out var value) &&
                value.ValueKind == JsonValueKind.Object ? value : null;
        }
        finally
        {
            try { await InspectorProtocol.Call(core, "Runtime.releaseObject", new { objectId }); }
            catch (Exception error) when (InspectorProtocol.Unavailable(error)) { }
        }
    }

    private void AddStyleHints(DeveloperStyle.Snapshot snapshot, JsonElement data, CoreWebView2 core, InspectorNode node,
        int revision, long document)
    {
        var lines = new List<string>();
        var results = data.GetProperty("results").EnumerateArray();
        foreach (var group in snapshot.Steps.Zip(results).Where(pair => pair.Second.ValueKind == JsonValueKind.String)
            .GroupBy(pair => pair.First.Property))
        {
            lines.Add(group.Key + " calculations");
            foreach (var (step, result) in group) lines.Add($"  {step.Expression} = {result.GetString()}");
            lines.Add("  Used value: " + snapshot.Values[group.Key]);
        }
        var layers = data.GetProperty("backgrounds").EnumerateArray().Select(layer => layer.GetString());
        if (DeveloperCssColor.Background(layers) is { } ground)
        {
            var (contrast, suggestions) = DeveloperStyle.Contrast(snapshot.Values, ground);
            lines.AddRange(contrast);
            var before = data.GetProperty("before").GetString()!;
            foreach (var (level, color) in suggestions)
            {
                var label = $"Apply {level} text color {color}";
                var button = Design.Button($"{level} {color}", label, () => _ = ApplyContrast(color));
                button.ToolTip = label + " to this element's inline style";
                AutomationProperties.SetAutomationId(button, "WebInspectorContrast" + level);
                contrastFixes.Children.Add(button);
            }
            async Task ApplyContrast(string color)
            {
                if (revision != detailsRevision || !CurrentDocument(document) || !Target.CanUseInspector) return;
                try
                {
                    await StyleContext(core, node.BackendId, revision, document, [], new { color, before });
                    if (revision == detailsRevision && CurrentDocument(document)) await Reveal(node.BackendId);
                }
                catch (Exception error) when (InspectorProtocol.Unavailable(error)) { }
            }
        }
        snapshot.Rules.InsertRange(0, lines);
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
