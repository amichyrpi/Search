using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows.Automation;
using System.Windows.Data;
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
        if (query.Length > 2 && query[0] == '/' && query[^1] == '/')
        {
            try
            {
                var match = new Regex(query[1..^1], RegexOptions.IgnoreCase | RegexOptions.CultureInvariant |
                    RegexOptions.NonBacktracking, TimeSpan.FromMilliseconds(50));
                return lines.Where(line => match.IsMatch(line)).ToArray();
            }
            catch (Exception e) when (e is ArgumentException or NotSupportedException or RegexMatchTimeoutException)
            {
                // As in Elements, fall back to a literal filter.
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
        Dictionary<string, string> Values, Dictionary<string, string> Authored);

    // Let Blink resolve selector lists, nesting, :is(), :where() and :nth-child(of ...).
    internal static IEnumerable<string> Specificities(JsonElement list)
    {
        if (!list.TryGetProperty("selectors", out var selectors)) yield break;
        foreach (var selector in selectors.EnumerateArray())
        {
            if (!selector.TryGetProperty("specificity", out var score)) continue;
            var a = score.GetProperty("a").GetInt32();
            var b = score.GetProperty("b").GetInt32();
            var c = score.GetProperty("c").GetInt32();
            yield return $"{selector.GetProperty("text").GetString()} — Specificity: ({a},{b},{c})";
        }
    }

    internal static string? InactiveReason(string name, string value, Dictionary<string, string> computed,
        string tag, bool svg, string parent)
    {
        var display = computed.GetValueOrDefault("display", "");
        var position = computed.GetValueOrDefault("position", "");
        var flex = display.Contains("flex");
        var grid = display.Contains("grid");
        var columns = computed.GetValueOrDefault("column-count", "auto") != "auto" ||
            computed.GetValueOrDefault("column-width", "auto") != "auto";
        if (display is not ("" or "contents"))
        {
            switch (name)
            {
                case "flex-direction" or "flex-flow" or "flex-wrap" when !flex:
                    return $"display: {display} is not a flex container";
                case "grid-template" or "grid-template-columns" or "grid-template-rows" or "grid-template-areas"
                    or "grid-auto-columns" or "grid-auto-rows" or "grid-auto-flow" when !grid:
                    return $"display: {display} is not a grid container";
                case "align-items" or "justify-content" when !flex && !grid:
                case "gap" or "column-gap" or "row-gap" or "grid-gap" or "grid-row-gap" or "grid-column-gap"
                    when !flex && !grid && !columns:
                    return $"display: {display} needs flex or grid layout here";
                case "width" or "height" when display == "inline" && !svg &&
                    tag is not ("img" or "input" or "video" or "canvas" or "iframe" or "embed" or "object" or
                        "select" or "textarea" or "button" or "svg" or "audio" or "meter" or "progress" or "picture" or "model"):
                    return "Inline element. Try inline-block";
                case "vertical-align" when !display.Contains("inline") && display is not ("table-cell" or "none"):
                case "margin" or "margin-left" or "margin-right" or "margin-top" or "margin-bottom" when display == "table-cell":
                case "padding" or "padding-left" or "padding-right" or "padding-top" or "padding-bottom"
                    when display is "table-row" or "table-row-group" or "table-header-group" or "table-footer-group"
                        or "table-column" or "table-column-group":
                    return $"Does not apply to display: {display}";
                case "text-overflow" when (computed.GetValueOrDefault("overflow-x") ?? computed.GetValueOrDefault("overflow")) == "visible":
                    return "Overflow is visible. Try overflow: hidden";
            }
        }
        if (!columns && computed.ContainsKey("column-count") &&
            name is "column-fill" or "column-rule" or "column-rule-color" or "column-rule-style" or "column-rule-width")
            return "Set column-count or column-width to enable columns";
        if (position == "static" && name is "top" or "right" or "bottom" or "left" or "inset" or "inset-block"
            or "inset-inline" or "inset-block-start" or "inset-block-end" or "inset-inline-start" or "inset-inline-end")
            return "Offsets need a position other than static";
        var absolute = position is "absolute" or "fixed";
        if (name == "float" && value != "none" && absolute) return $"position: {position} takes precedence";
        if (parent is "" or "contents") return null;
        var item = parent.Contains("flex") || parent.Contains("grid");
        return name switch
        {
            "z-index" when position == "static" && !item => "Static positioning outside a flex or grid container",
            "float" when value != "none" && item => $"Parent uses display: {parent}",
            "flex" or "flex-grow" or "flex-shrink" or "flex-basis" when !parent.Contains("flex") => "Parent needs flex layout",
            "grid-area" or "grid-row" or "grid-column" or "grid-row-start" or "grid-row-end" or "grid-column-start"
                or "grid-column-end" when !parent.Contains("grid") => "Parent needs grid layout",
            "order" or "align-self" when !item && (name != "align-self" || !absolute) => "Parent needs flex or grid layout",
            _ => null
        };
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

    internal static Snapshot Describe(JsonElement cascade, JsonElement values)
    {
        var computed = Ordered(Properties(values, "computedStyle"));
        var rules = new List<string>();
        var authored = new Dictionary<string, string>(StringComparer.Ordinal);
        var variables = new Dictionary<string, string>(StringComparer.Ordinal);
        var hints = new Dictionary<string, string>(StringComparer.Ordinal);
        void Rule(string label, JsonElement style, bool inherited, bool userAgent = false)
        {
            var declarations = Ordered(Properties(style, "cssProperties"));
            foreach (var (name, value) in declarations)
            {
                if (!inherited && !userAgent) authored.TryAdd(name, value);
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
                var list = rule.GetProperty("selectorList");
                var selector = list.GetProperty("text").GetString()!;
                var userAgent = rule.GetProperty("origin").GetString() == "user-agent";
                if (userAgent) selector += "  /* user agent */";
                else if (!inherited) rules.AddRange(Specificities(list));
                Rule(selector, rule.GetProperty("style"), inherited, userAgent);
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
            .Select(pair => $"{pair.Key}: {pair.Value}").ToArray(), steps, computed, authored);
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
    private readonly ComboBox elementMode = new() { VerticalContentAlignment = VerticalAlignment.Center };
    private readonly DockPanel elementModes = new() { LastChildFill = false };
    private readonly TextBlock elementHint = Design.Text("Select an element", "Muted", 12);
    private readonly TextBox styleQuery = new() { Margin = new Thickness(4, 0, 0, 0) };
    private readonly TextBlock sheetStatus = Design.Text("", "Muted", 11);
    private readonly WrapPanel contrastFixes = new();
    private readonly TreeView accessibilityTree = new();
    private readonly DockPanel inlineEditor = new();
    private readonly ComboBox inlineName = new() { MinWidth = 100, MaxWidth = 150 };
    private readonly TextBox inlineValue = new() { MaxLength = 4096 };
    private readonly TextBlock inlineStatus = Design.Text("", "Muted", 11);
    private Button applyInline = null!;
    private string? inlineBefore;
    private Dictionary<string, string> inlineStyles = new();
    private Dictionary<string, string> usedStyles = new();
    private string[] inspectionLines = [];
    private int inspectionRevision;
    private bool showUserAgentShadow;
    private bool wrapDOMLines;
    private bool showComments = true;
    private bool showRulersOnHover = true;
    private bool detailedInspectTooltip = true;
    private CancellationTokenSource? domHover;
    private int? hoveredDOMNode;
    private CoreWebView2? hoverOverlayEnabledCore;
    private bool domHighlightRequested;
    internal (int NodeId, bool Rulers, bool Tooltip)? DOMHighlight { get; private set; }
    private readonly CheckBox wrapDOMLinesButton = Design.Tick("Word wrap", false);

    private void ChangeUserAgentShadow(bool value)
    {
        ApplyUserAgentShadow(value);
        Target.RememberInspectorPresentation(prefs => prefs.InspectorShowUserAgentShadow = value);
    }

    private void ApplyUserAgentShadow(bool value)
    {
        if (showUserAgentShadow == value) return;
        showUserAgentShadow = value;
        // A selected node might belong to a browser shadow tree that is now hidden.
        if (revealed is not null) elements.Items.Remove(revealed);
        revealed = null;
        revealRevision++;
        _ = RefreshElements();
    }

    private void ChangeWrapDOMLines(bool value)
    {
        ApplyWrapDOMLines(value);
        Target.RememberInspectorPresentation(prefs => prefs.InspectorWrapDOMLines = value);
    }

    private void ApplyWrapDOMLines(bool value)
    {
        if (wrapDOMLines == value) return;
        wrapDOMLines = value;
        wrapDOMLinesButton.IsChecked = value;
        ScrollViewer.SetHorizontalScrollBarVisibility(elements,
            value ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto);
        foreach (var row in LoadedNodes(elements).OfType<DOMTreeItem>())
            row.HeaderTemplate = value ? wrappedDOMLine : singleDOMLine;
    }

    private static readonly DataTemplate singleDOMLine = DOMLineTemplate(false);
    private static readonly DataTemplate wrappedDOMLine = DOMLineTemplate(true);

    private static DataTemplate DOMLineTemplate(bool wrap)
    {
        var label = new FrameworkElementFactory(typeof(DOMLabel));
        if (!wrap) return new DataTemplate { VisualTree = label };
        label.SetValue(TextBlock.TextWrappingProperty, TextWrapping.Wrap);
        // The WPF tree's default header column measures its content unconstrained.
        var width = new MultiBinding { Converter = new DOMLineWidth() };
        width.Bindings.Add(new Binding(nameof(ActualWidth))
            { RelativeSource = new RelativeSource(RelativeSourceMode.FindAncestor, typeof(TreeView), 1) });
        width.Bindings.Add(new Binding(nameof(DOMTreeItem.Depth))
            { RelativeSource = new RelativeSource(RelativeSourceMode.FindAncestor, typeof(DOMTreeItem), 1) });
        label.SetBinding(FrameworkElement.MaxWidthProperty, width);
        return new DataTemplate { VisualTree = label };
    }

    // Keep string headers for search, automation and editing. Only materialize
    // coloured runs for rows that WPF actually displays.
    private sealed class DOMLabel : TextBlock
    {
        public DOMLabel()
        {
            FontFamily = ChromeFonts.Mono;
            DataContextChanged += (_, e) => Format(e.NewValue as string ?? "");
        }

        private void Format(string title)
        {
            Inlines.Clear();
            if (SystemParameters.HighContrast || !title.StartsWith('<'))
            {
                Text = title;
                Design.Use(this, ForegroundProperty, title.StartsWith('#') ? "AddressHint" : "Ink");
                return;
            }
            void Part(string text, string colour)
            {
                var span = new System.Windows.Documents.Run(text);
                span.SetResourceReference(ForegroundProperty, colour);
                Inlines.Add(span);
            }
            var position = title.IndexOf(' ');
            if (position < 0) position = title.Length;
            Part(title[..position], "InspectorTag");
            while (position < title.Length)
            {
                var start = title.IndexOf("=\"", position, StringComparison.Ordinal);
                if (start < 0) break;
                var end = title.IndexOf('"', start + 2);
                if (end < 0) break;
                Part(title[position..(start + 1)], "InspectorAttribute");
                Part(title[(start + 1)..(end + 1)], "InspectorValue");
                position = end + 1;
            }
            if (position < title.Length) Part(title[position..], "InspectorTag");
        }
    }

    private readonly CheckBox showCommentsButton = Design.Tick("Show HTML comments", true);

    private sealed class DOMTreeItem(int depth) : TreeViewItem
    {
        public int Depth { get; } = depth;
    }

    private sealed class DOMLineWidth : IMultiValueConverter
    {
        public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
        {
            if (values[0] is not double width || values[1] is not int depth) return DependencyProperty.UnsetValue;
            var inset = SystemParameters.VerticalScrollBarWidth + 32 + 16 * depth;
            return Math.Max(24, width - inset);
        }

        public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
            throw new NotSupportedException();
    }

    private void ChangeShowComments(bool value)
    {
        ApplyShowComments(value);
        Target.RememberInspectorPresentation(prefs => prefs.InspectorShowComments = value);
    }

    private void ApplyShowComments(bool value)
    {
        showCommentsButton.IsChecked = value;
        if (showComments == value) return;
        showComments = value;
        foreach (var row in LoadedNodes(elements))
            if (row.Tag is InspectorNode node) SetCommentVisibility(row, node);
    }
    private Button applySheet = null!;
    private AdoptedSheet? activeSheet;
    private string elementMarkup = "";
    private string[] matchedStyles = [];
    private string[] computedStyles = [];
    private InspectorNode? pendingStyles;
    private bool loadingStyles;
    private bool cssEnabled;

    private void BuildElementPane()
    {
        var editor = new DockPanel();
        var bar = new DockPanel { Margin = new Thickness(6, 3, 6, 3), MinHeight = 22 };
        editor.Children.Add(Toolbar(bar));
        elementMode.ItemsSource = new[] { "Markup", "Styles", "Computed", "Inline CSS", "Event listeners",
            "Window listeners", "Accessibility tree", "Image size", "DOM Breakpoints" };
        elementMode.SelectedIndex = 0;
        AutomationProperties.SetAutomationId(elementMode, "WebInspectorElementMode");
        AutomationProperties.SetName(elementMode, "Element details");
        var primary = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var name in elementMode.Items.Cast<string>().Take(3))
        {
            var tab = Design.Button(name, "Show " + name, () => elementMode.SelectedItem = name);
            CompactTab(tab);
            primary.Children.Add(tab);
        }
        void UpdateModes()
        {
            var compact = elementModes.ActualWidth < 250 || elementMode.SelectedIndex >= primary.Children.Count ||
                SystemParameters.HighContrast;
            primary.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
            foreach (Button tab in primary.Children) PaintTab(tab, Equals(tab.Content, elementMode.SelectedItem));
            elementMode.Width = compact ? Math.Min(Math.Max(0, elementModes.ActualWidth), 170) : 30;
            elementMode.ToolTip = compact ? "Element details" : "More element details";
        }
        elementModes.Children.Add(primary);
        elementModes.Children.Add(elementMode);
        elementModes.SizeChanged += (_, _) => UpdateModes();
        elementMode.SelectionChanged += (_, _) =>
        {
            UpdateModes();
            RequestElementStyles();
            RequestInspection();
            RenderElementDetails();
        };
        applySheet = Design.Button("Apply", "Apply adopted style sheet", () => _ = ApplyAdoptedSheet());
        AutomationProperties.SetAutomationId(applySheet, "WebInspectorApplySheet");
        DockPanel.SetDock(applySheet, Dock.Right);
        bar.Children.Add(applySheet);
        SetEntry(styleQuery, "WebInspectorStyleFilter", "Filter styles by text or /regular expression/");
        styleQuery.TextChanged += (_, _) => RenderElementDetails();
        sheetStatus.VerticalAlignment = VerticalAlignment.Center;
        sheetStatus.TextTrimming = TextTrimming.CharacterEllipsis;
        bar.Children.Add(sheetStatus);
        bar.Children.Add(elementModes);
        styleQuery.Margin = new Thickness(6, 4, 6, 4);
        AutomationProperties.SetHelpText(styleQuery, "Filter by text or /regular expression/");
        DockPanel.SetDock(styleQuery, Dock.Top);
        editor.Children.Add(styleQuery);
        DockPanel.SetDock(contrastFixes, Dock.Bottom);
        editor.Children.Add(contrastFixes);
        BuildInlineEditor();
        DockPanel.SetDock(inlineEditor, Dock.Top);
        editor.Children.Add(inlineEditor);
        SetEntry(details, "WebInspectorNode", "Selected element markup");
        details.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        details.AcceptsReturn = true;
        details.FontFamily = ChromeFonts.Mono;
        details.FontSize = 12;
        details.Padding = new Thickness(8, 6, 8, 6);
        details.BorderThickness = new Thickness(0);
        StyleList(accessibilityTree, "WebInspectorAccessibilityTree", "Accessibility tree. Press Enter to reveal a DOM node.");
        void RevealAccessibleNode()
        {
            if (accessibilityTree.SelectedItem is not TreeViewItem { Tag: int backendId }) return;
            elementMode.SelectedItem = "Markup";
            _ = Reveal(backendId);
        }
        accessibilityTree.MouseDoubleClick += (_, _) => RevealAccessibleNode();
        accessibilityTree.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) { e.Handled = true; RevealAccessibleNode(); }
        };
        var content = new Grid();
        content.Children.Add(details);
        elementHint.HorizontalAlignment = HorizontalAlignment.Center;
        elementHint.IsHitTestVisible = false;
        details.TextChanged += (_, _) =>
        {
            if (details.Text.Length > 0) elementHint.Visibility = Visibility.Collapsed;
        };
        content.Children.Add(elementHint);
        content.Children.Add(accessibilityTree);
        content.Children.Add(domBreakpointsView);
        editor.Children.Add(content);
        StyleList(elements, "WebInspectorElements", "Elements tree");
        elements.FontFamily = ChromeFonts.Mono;
        elements.FontSize = 12;
        elements.Padding = new Thickness(4);
        InstallDOMBreakMenu();
        elements.SelectedItemChanged += (_, e) =>
        {
            if (e.NewValue is not TreeViewItem selected) return;
            if (selected.Tag is InspectorNode node)
            {
                ShowDetails(node);
                extensionSession?.SelectionChanged("elements");
            }
            else if (selected.Tag is AdoptedSheet sheet)
            {
                detailsRevision++;
                pendingStyles = null;
                loadingStyles = false;
                activeSheet = sheet;
                inspectionRevision++;
                accessibilityTree.Items.Clear();
                sheetStatus.Text = $"Adopted style sheet {sheet.Index + 1}";
                RenderElementDetails();
            }
        };
        elements.MouseMove += (_, e) => HoverDOMRow(e.OriginalSource);
        elements.MouseLeave += (_, _) => ClearDOMHover();
        elements.Unloaded += (_, _) => ClearDOMHover();
        var treePane = new DockPanel();
        var treeTools = new DockPanel { Margin = new Thickness(6, 3, 6, 3) };
        var options = new WrapPanel();
        showCommentsButton.Margin = new Thickness(6, 0, 4, 0);
        showCommentsButton.MinHeight = wrapDOMLinesButton.MinHeight = 22;
        AutomationProperties.SetAutomationId(showCommentsButton, "WebInspectorShowComments");
        showCommentsButton.Click += (_, _) => ChangeShowComments(showCommentsButton.IsChecked == true);
        var scroll = ToolIcon("M1,6 V2 H5 M11,2 H15 V6 M1,10 V14 H5 M11,14 H15 V10 M10.5,8 A2.5,2.5 0 1 1 5.5,8 A2.5,2.5 0 1 1 10.5,8",
            "Scroll selected node into view", () => _ = ScrollSelectedNode());
        AutomationProperties.SetAutomationId(scroll, "WebInspectorScrollToNode");
        options.Children.Add(showCommentsButton);
        wrapDOMLinesButton.Margin = showCommentsButton.Margin;
        AutomationProperties.SetAutomationId(wrapDOMLinesButton, "WebInspectorWrapDOMLines");
        wrapDOMLinesButton.Click += (_, _) => ChangeWrapDOMLines(wrapDOMLinesButton.IsChecked == true);
        options.Children.Add(wrapDOMLinesButton);
        treeTools.Children.Add(options);
        treeTools.SizeChanged += (_, e) => DockPanel.SetDock(options, e.NewSize.Width < 420 ? Dock.Bottom : Dock.Right);
        var refresh = ToolIcon("M13.5,6 A5.8,5.8 0 1 0 13.5,10 M13.5,2 V6 H9.5",
            "Refresh elements", () => _ = RefreshElements());
        treeTools.Children.Add(refresh);
        treeTools.Children.Add(scroll);
        SetEntry(domQuery, "WebInspectorDOMFilter", "Find in Elements");
        domQuery.TextChanged += (_, _) =>
        {
            if (domQuery.Text.Length != 0) Find(InspectorFind.Next, fromStart: true);
        };
        domQuery.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter || domQuery.Text.Length == 0) return;
            Find(Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? InspectorFind.Previous : InspectorFind.Next);
            e.Handled = true;
        };
        treeTools.Children.Add(domQuery);
        treePane.Children.Add(Toolbar(treeTools));
        treePane.Children.Add(elements);
        elementPane.Children.Add(InspectorSplit(InspectorTool.Elements, treePane, editor));
        ResetElementDetails();
    }

    private void ChangeRulersOnHover(bool value)
    {
        showRulersOnHover = value;
        Target.RememberInspectorPresentation(prefs => prefs.InspectorShowRulersOnHover = value);
        if (hoveredDOMNode is { } backendId) ScheduleDOMHover(backendId);
    }

    private void ChangeDetailedInspectTooltip(bool value)
    {
        detailedInspectTooltip = value;
        Target.RememberInspectorPresentation(prefs => prefs.InspectorDetailedInspectTooltip = value);
        if (hoveredDOMNode is { } backendId) ScheduleDOMHover(backendId);
    }

    private TreeViewItem? DOMRowAt(object source)
    {
        // A hit on a syntax-coloured Run starts in the content tree.
        var hit = source as DependencyObject;
        while (hit is FrameworkContentElement content) hit = content.Parent;
        for (; hit is Visual && hit != elements; hit = VisualTreeHelper.GetParent(hit))
            if (hit is TreeViewItem row) return row;
        return null;
    }

    private void HoverDOMRow(object source)
    {
        if (wantsPicker || overlayPicking || tool != InspectorTool.Elements || dead || !Target.CanUseInspector) return;
        var node = DOMRowAt(source)?.Tag as InspectorNode;
        var backendId = node is { IsElement: true } ? node.BackendId : (int?)null;
        if (hoveredDOMNode == backendId) return;
        if (backendId is not { } target) { ClearDOMHover(); return; }
        hoveredDOMNode = target;
        ScheduleDOMHover(target);
    }

    private void ScheduleDOMHover(int backendId) => ScheduleDOMHover(() => Task.FromResult<int?>(backendId));

    private void ScheduleDOMHover(Func<Task<int?>> resolve)
    {
        domHover?.Cancel();
        domHover?.Dispose();
        var cancellation = domHover = new CancellationTokenSource();
        var core = inspectedCore;
        var document = Target.InspectorDocument;
        _ = DispatchDOMHover(resolve, cancellation.Token, core, document, tool);
    }

    private async Task DispatchDOMHover(Func<Task<int?>> resolve, CancellationToken cancellation, CoreWebView2? core,
        long document, InspectorTool panel)
    {
        try { await Task.Delay(55, cancellation); }
        catch (OperationCanceledException) { return; }
        bool Current() => !cancellation.IsCancellationRequested && !dead && !wantsPicker && !overlayPicking &&
            tool == panel && Target.CanUseInspector && core != null &&
            core == inspectedCore && CurrentDocument(document);
        if (core == null || !Current()) return;
        var config = new
        {
            showInfo = detailedInspectTooltip,
            showRulers = showRulersOnHover,
            contentColor = new { r = 111, g = 168, b = 220, a = .66 },
            paddingColor = new { r = 147, g = 196, b = 125, a = .55 },
            borderColor = new { r = 255, g = 229, b = 153, a = .66 },
            marginColor = new { r = 246, g = 178, b = 107, a = .66 }
        };
        try
        {
            // CSS overview resolves a remote element only after the pointer settles.
            if (await resolve() is not { } backendId || !Current()) return;
            hoveredDOMNode = backendId;
            // These domains stay enabled across hovers. The picker may
            // disable Overlay when it ends, in which case enable it once on
            // the next settled hover.
            if (hoverOverlayEnabledCore != core)
            {
                await InspectorProtocol.Call(core, "DOM.enable");
                if (!Current()) return;
                await InspectorProtocol.Call(core, "Overlay.enable");
                hoverOverlayEnabledCore = core;
            }
            if (!Current()) return;
            domHighlightRequested = true;
            await InspectorProtocol.Call(core, "Overlay.highlightNode", new { backendNodeId = backendId, highlightConfig = config });
            if (Current()) DOMHighlight = (backendId, config.showRulers, config.showInfo);
        }
        catch (Exception error) when (InspectorProtocol.Unavailable(error)) { }
    }

    private void ClearDOMHover()
    {
        domHover?.Cancel();
        domHover?.Dispose();
        domHover = null;
        hoveredDOMNode = null;
        hoveredCSSNode = null;
        DOMHighlight = null;
        if (!domHighlightRequested) return;
        domHighlightRequested = false;
        if (inspectedCore is { } core) _ = HideDOMHighlight(core);
    }

    private static async Task HideDOMHighlight(CoreWebView2 core)
    {
        try { await InspectorProtocol.Call(core, "Overlay.hideHighlight"); }
        catch (Exception error) when (InspectorProtocol.Unavailable(error)) { }
    }

    private void ResetElementDetails(string markup = "")
    {
        activeSheet = null;
        contrastFixes.Children.Clear();
        inlineBefore = null;
        inlineStyles.Clear();
        usedStyles.Clear();
        inlineEditor.IsEnabled = false;
        inlineStatus.Text = "";
        inlineValue.Clear();
        RequestInspection();
        pendingStyles = null;
        loadingStyles = false;
        elementMarkup = markup;
        matchedStyles = computedStyles = [];
        RenderElementDetails();
    }

    private void RenderElementDetails()
    {
        var editing = activeSheet != null;
        var mode = elementMode.SelectedItem as string;
        var listeners = mode is "Event listeners" or "Window listeners";
        var tree = !editing && mode == "Accessibility tree" && accessibilityTree.Items.Count != 0;
        accessibilityTree.Visibility = tree ? Visibility.Visible : Visibility.Collapsed;
        var showingBreakpoints = !editing && mode == "DOM Breakpoints";
        details.Visibility = tree || showingBreakpoints ? Visibility.Collapsed : Visibility.Visible;
        domBreakpointsView.Visibility = showingBreakpoints ? Visibility.Visible : Visibility.Collapsed;
        if (showingBreakpoints) PaintDOMBreakpoints();
        inlineEditor.Visibility = !editing && mode == "Inline CSS" ? Visibility.Visible : Visibility.Collapsed;
        applySheet.Visibility = sheetStatus.Visibility = editing ? Visibility.Visible : Visibility.Collapsed;
        elementModes.Visibility = editing ? Visibility.Collapsed : Visibility.Visible;
        styleQuery.Visibility = !editing && (listeners || mode is "Styles" or "Computed") ? Visibility.Visible : Visibility.Collapsed;
        contrastFixes.Visibility = !editing && elementMode.SelectedIndex == 1 && styleQuery.Text.Length == 0 &&
            contrastFixes.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        details.IsReadOnly = !editing;
        details.IsUndoEnabled = false;
        details.Text = activeSheet?.Text ?? (mode switch
        {
            "Markup" => elementMarkup,
            "Inline CSS" => string.Join(Environment.NewLine, matchedStyles),
            "Styles" or "Computed" => string.Join(Environment.NewLine,
                DeveloperStyle.Filter(mode == "Styles" ? matchedStyles : computedStyles, styleQuery.Text)),
            _ => string.Join(Environment.NewLine, DeveloperStyle.Filter(inspectionLines, listeners ? styleQuery.Text : ""))
        });
        details.IsUndoEnabled = editing;
        elementHint.Visibility = !editing && details.Visibility == Visibility.Visible && details.Text.Length == 0
            ? Visibility.Visible : Visibility.Collapsed;
        elementHint.Text = loadingStyles && mode is ("Styles" or "Computed" or "Inline CSS") ? "Loading styles…" :
            styleQuery.Visibility == Visibility.Visible && styleQuery.Text.Length > 0 ? "No matches" :
            elements.SelectedItem == null ? "Select an element" : "No details for this node";
        details.ScrollToHome();
        details.ToolTip = editing ? "Edit the adopted style sheet and choose Apply." : elementMode.SelectedItem;
        AutomationProperties.SetName(details, editing ? "Adopted style sheet CSS" : $"Selected element {elementMode.SelectedItem}");
    }

    private void SetCommentVisibility(TreeViewItem row, InspectorNode node)
    {
        if (!node.Title.StartsWith("#comment", StringComparison.Ordinal)) return;
        // Find searches string headers, including children of collapsed rows.
        row.Header = showComments ? node.Title : null;
        row.Visibility = showComments ? Visibility.Visible : Visibility.Collapsed;
    }

    private async Task ScrollSelectedNode()
    {
        if (dead || !Target.CanUseInspector || inspectedCore is not { } core ||
            elements.SelectedItem is not TreeViewItem { Tag: InspectorNode node }) return;
        var revision = detailsRevision;
        try
        {
            await InspectorProtocol.Call(core, "DOM.scrollIntoViewIfNeeded", new { backendNodeId = node.BackendId });
        }
        catch (Exception error) when (InspectorProtocol.Unavailable(error))
        {
            if (!dead && revision == detailsRevision) details.Text = "Cannot scroll to this node. Refresh Elements.";
        }
    }

    private void RequestInspection()
    {
        var revision = ++inspectionRevision;
        accessibilityTree.Items.Clear();
        inspectionLines = [];
        if (activeSheet != null || elementMode.SelectedItem is not string mode ||
            mode is not ("Event listeners" or "Window listeners" or "Accessibility tree" or "Image size")) return;
        inspectionLines = ["Loading…"];
        _ = LoadInspection(mode, revision);
    }

    private async Task LoadInspection(string mode, int revision)
    {
        // A tree refresh resets the previous details before inserting the new root.
        await Task.Yield();
        if (revision != inspectionRevision || dead || !Target.CanUseInspector ||
            inspectedCore is not { } core || elements.Items.Count == 0) return;
        var document = Target.InspectorDocument;
        bool Current() => revision == inspectionRevision && CurrentDocument(document) && Target.CanUseInspector;
        var node = (elements.SelectedItem as TreeViewItem)?.Tag as InspectorNode;
        try
        {
            if (mode == "Accessibility tree")
            {
                var tree = await InspectorProtocol.Call(core, "Accessibility.getFullAXTree", new { depth = 12 });
                if (!Current()) return;
                BuildAccessibilityTree(tree.GetProperty("nodes"));
                inspectionLines = ["No accessibility tree."];
            }
            else if (node == null && mode != "Window listeners")
                inspectionLines = ["Select a node in Elements."];
            else
            {
                var objectGroup = "search-elements-" + Guid.NewGuid().ToString("N");
                try
                {
                    var window = mode == "Window listeners";
                    var target = window
                        ? await InspectorProtocol.Call(core, "Runtime.evaluate", new { expression = "window", objectGroup, silent = true })
                        : await InspectorProtocol.Call(core, "DOM.resolveNode", new { backendNodeId = node!.BackendId, objectGroup });
                    if (!Current()) return;
                    var objectId = target.GetProperty(window ? "result" : "object").GetProperty("objectId").GetString();
                    if (mode == "Image size")
                    {
                        var result = await InspectorProtocol.Call(core, "Runtime.callFunctionOn", new
                        {
                            objectId, functionDeclaration = ImageSizeFunction, awaitPromise = true, returnByValue = true, silent = true
                        });
                        if (!Current()) return;
                        inspectionLines = [result.GetProperty("result").GetProperty("value").GetString() ?? "Select a loaded image."];
                    }
                    else
                    {
                        var events = await InspectorProtocol.Call(core, "DOMDebugger.getEventListeners",
                            new { objectId, depth = 1, pierce = false });
                        if (!Current()) return;
                        inspectionLines = ListenerDescriptions(events.GetProperty("listeners"));
                    }
                }
                finally
                {
                    try { await InspectorProtocol.Call(core, "Runtime.releaseObjectGroup", new { objectGroup }); }
                    catch (Exception error) when (InspectorProtocol.Unavailable(error)) { }
                }
            }
        }
        catch (Exception error) when (InspectorProtocol.Unavailable(error))
        {
            if (!Current()) return;
            inspectionLines = [$"{mode} unavailable. Refresh Elements to retry."];
        }
        if (Current()) RenderElementDetails();
    }

    internal static string[] ListenerDescriptions(JsonElement listeners)
    {
        var lines = new List<string>();
        foreach (var item in listeners.EnumerateArray().Take(1000).OrderBy(l => l.GetProperty("type").GetString(), StringComparer.Ordinal))
        {
            var flags = new List<string>();
            foreach (var flag in new[] { "useCapture", "passive", "once" })
                if (item.TryGetProperty(flag, out var enabled) && enabled.GetBoolean())
                    flags.Add(flag == "useCapture" ? "capture" : flag);
            var handler = item.TryGetProperty("originalHandler", out var original) ? original :
                item.TryGetProperty("handler", out var function) ? function : default;
            var source = handler.ValueKind == JsonValueKind.Object && handler.TryGetProperty("description", out var desc)
                ? desc.GetString()?.Trim() ?? "" : "";
            var end = source.IndexOfAny(['\r', '\n']);
            if (end >= 0) source = source[..end];
            if (source.Length > 120) source = source[..120] + "…";
            if (source.Length == 0) source = "(anonymous)";
            var line = item.GetProperty("lineNumber").GetInt32() + 1;
            var column = item.GetProperty("columnNumber").GetInt32() + 1;
            var options = flags.Count == 0 ? "" : $" [{string.Join(", ", flags)}]";
            lines.Add($"{item.GetProperty("type").GetString()}{options}  {source}  · script {item.GetProperty("scriptId").GetString()}:{line}:{column}");
        }
        if (listeners.GetArrayLength() > lines.Count) lines.Add("Showing the first 1,000 listeners.");
        return lines.Count == 0 ? ["No event listeners."] : lines.ToArray();
    }

    private void BuildAccessibilityTree(JsonElement nodes)
    {
        var byId = new Dictionary<string, JsonElement>();
        foreach (var node in nodes.EnumerateArray().Take(5000))
            byId.TryAdd(node.GetProperty("nodeId").GetString()!, node);
        if (byId.Count == 0) return;
        static string Read(JsonElement node, string key) =>
            node.TryGetProperty(key, out var part) && part.TryGetProperty("value", out var value) ? value.ToString() : "";
        void Add(string id, ItemsControl parent, int depth)
        {
            if (depth > 32 || !byId.Remove(id, out var node)) return;
            if (!node.GetProperty("ignored").GetBoolean())
            {
                var role = Read(node, "role");
                var name = Read(node, "name");
                if (name.Length > 240) name = name[..240] + "…";
                var row = new TreeViewItem
                {
                    Header = (role.Length == 0 ? "generic" : role) + (name.Length == 0 ? "" : $" \"{name}\""),
                    IsExpanded = parent == accessibilityTree
                };
                Design.Use(row, Control.ForegroundProperty, "Ink");
                if (node.TryGetProperty("backendDOMNodeId", out var backend))
                {
                    row.Tag = backend.GetInt32();
                    row.ToolTip = "Double-click or press Enter to reveal in Elements";
                }
                parent.Items.Add(row);
                parent = row;
            }
            if (node.TryGetProperty("childIds", out var children))
                foreach (var child in children.EnumerateArray()) Add(child.GetString()!, parent, depth + 1);
        }
        Add(nodes[0].GetProperty("nodeId").GetString()!, accessibilityTree, 0);
    }

    // A standalone image removes srcset density correction. Only recheck the selected
    // same-origin candidate on demand, without appending a query or changing the page.
    internal const string ImageSizeFunction = """
        async function() {
            if (!this.isConnected || this.localName !== "img" || !this.naturalWidth || !this.naturalHeight) return null;
            const view = this.ownerDocument.defaultView, src = this.currentSrc;
            const {width, height} = this.getBoundingClientRect(), ratio = view.devicePixelRatio || 1;
            let w = this.naturalWidth, h = this.naturalHeight;
            if (src && width > 0 && height > 0 && w <= Math.ceil(width * ratio) + 1 && h <= Math.ceil(height * ratio) + 1) {
                const url = new view.URL(src);
                if (/^https?:$/.test(url.protocol) && url.origin === view.location.origin) {
                    const probe = new view.Image();
                    probe.referrerPolicy = this.referrerPolicy;
                    if (this.crossOrigin != null) probe.crossOrigin = this.crossOrigin;
                    const loaded = await new Promise(resolve => {
                        const timer = view.setTimeout(() => resolve(false), 1500);
                        probe.onload = () => { view.clearTimeout(timer); resolve(true); };
                        probe.onerror = () => { view.clearTimeout(timer); resolve(false); };
                        probe.src = src;
                    });
                    if (!this.isConnected || src !== this.currentSrc) return null;
                    if (loaded && probe.naturalWidth * probe.naturalHeight > w * h) {
                        w = probe.naturalWidth; h = probe.naturalHeight;
                    }
                }
            }
            return "Natural size: " + w + " × " + h + " px\nRendered size: " + width + " × " + height +
                " CSS px\nDevice pixel ratio: " + ratio;
        }
        """;

    private void BuildInlineEditor()
    {
        inlineName.ItemsSource = new[] { "font-family", "font-size", "line-height", "font-weight", "letter-spacing",
            "color", "background-color", "display", "grid-auto-flow", "gap", "justify-content", "align-items",
            "width", "height", "rotate", "transform", "transition-timing-function", "box-shadow" };
        AutomationProperties.SetAutomationId(inlineName, "WebInspectorInlineName");
        AutomationProperties.SetName(inlineName, "Inline CSS property");
        inlineName.SelectedIndex = 0;
        inlineName.SelectionChanged += (_, _) => ReadInlineValue();
        SetEntry(inlineValue, "WebInspectorInlineValue", "CSS value. Clear to remove. Up or Down steps angles by 1°, Shift by 10°.");
        inlineValue.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) { e.Handled = true; _ = ApplyInlineValue(); }
            if (e.Key is not (Key.Up or Key.Down) ||
                DeveloperStyleChains.StepAngle(inlineValue.Text, inlineValue.CaretIndex, e.Key == Key.Up,
                    Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) is not { } step) return;
            e.Handled = true;
            inlineValue.Text = step.Text;
            inlineValue.Select(step.Start, step.Length);
        };
        applyInline = Design.Button("Apply", "Apply inline declaration", () => _ = ApplyInlineValue());
        AutomationProperties.SetAutomationId(applyInline, "WebInspectorApplyInline");
        inlineStatus.TextWrapping = TextWrapping.Wrap;
        DockPanel.SetDock(inlineStatus, Dock.Bottom);
        DockPanel.SetDock(applyInline, Dock.Right);
        inlineEditor.Children.Add(inlineStatus);
        inlineEditor.Children.Add(inlineName);
        inlineEditor.Children.Add(applyInline);
        inlineEditor.Children.Add(inlineValue);
    }

    private void ReadInlineValue()
    {
        if (inlineName.SelectedItem is not string property) return;
        inlineValue.Text = inlineStyles.GetValueOrDefault(property, "");
        inlineStatus.Text = $"Computed {property}: {usedStyles.GetValueOrDefault(property, "—")}. Clear to remove the inline value.";
    }

    private async Task ApplyInlineValue()
    {
        if (!inlineEditor.IsEnabled || inlineBefore is not { } before || inlineName.SelectedItem is not string property ||
            elements.SelectedItem is not TreeViewItem { Tag: InspectorNode node } || !Target.CanUseInspector ||
            inspectedCore is not { } core || dead) return;
        var revision = detailsRevision;
        var document = Target.InspectorDocument;
        inlineEditor.IsEnabled = false;
        try
        {
            var result = await StyleContext(core, node.BackendId, revision, document, [],
                new { property, before, value = inlineValue.Text.Trim() });
            if (revision != detailsRevision || !CurrentDocument(document)) return;
            if (result is { } data && data.TryGetProperty("applied", out var applied) && applied.GetBoolean())
                await Reveal(node.BackendId);
            else inlineStatus.Text = result == null ? "Style changed. Refresh Elements before applying." : "Invalid CSS value.";
        }
        catch (Exception error) when (InspectorProtocol.Unavailable(error))
        {
            if (revision == detailsRevision && CurrentDocument(document)) inlineStatus.Text = "Cannot edit this element.";
        }
        finally
        {
            if (revision == detailsRevision && CurrentDocument(document)) inlineEditor.IsEnabled = true;
        }
    }

    // Markup and tree navigation do not need a CSS snapshot for every selection.
    private void RequestElementStyles()
    {
        if (elementMode.SelectedItem is not ("Styles" or "Computed" or "Inline CSS") ||
            pendingStyles == null || dead || inspectedCore is not { } core) return;
        var node = pendingStyles;
        pendingStyles = null;
        loadingStyles = true;
        elementHint.Text = "Loading styles…";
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
        loadingStyles = false;
        if (elementMode.SelectedIndex != 0) RenderElementDetails();
    }

    // Measure against the real containing block and inherited units. Like the
    // release, use a temporary inert div, never a clone of the inspected node.
    private const string StyleContextFunction = """
        function(steps, edit) {
            if (this.nodeType !== 1 || !this.isConnected) return null;
            const doc = this.ownerDocument, view = doc.defaultView;
            const inline = this.style;
            if (edit?.property) {
                if (inline.cssText !== edit.before) return null;
                const {property, value} = edit;
                if (!value) inline.removeProperty(property);
                else {
                    if (!view.CSS.supports(property, value)) return {applied: false};
                    inline.setProperty(property, value, inline.getPropertyPriority(property));
                }
                return {applied: true};
            }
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
            const parent = this.assignedSlot || this.parentElement || this.getRootNode().host;
            const css = inline.cssText;
            return {backgrounds, results, before, tag: this.localName, svg: this instanceof view.SVGElement,
                parentDisplay: parent ? view.getComputedStyle(parent).display : "",
                css: css.length <= 64000 ? css : null,
                declarations: css.length <= 64000 ? Array.from(inline, name => [name, inline.getPropertyValue(name)]) : []};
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
        inlineBefore = data.GetProperty("css").GetString();
        inlineStyles = data.GetProperty("declarations").EnumerateArray().ToDictionary(
            pair => pair[0].GetString()!, pair => pair[1].GetString()!, StringComparer.Ordinal);
        usedStyles = snapshot.Values;
        inlineEditor.IsEnabled = inlineBefore != null;
        ReadInlineValue();
        if (inlineBefore == null) inlineStatus.Text = "Inline style too large to edit.";
        var tag = data.GetProperty("tag").GetString()!;
        var svg = data.GetProperty("svg").GetBoolean();
        var parent = data.GetProperty("parentDisplay").GetString()!;
        foreach (var (name, value) in snapshot.Authored)
            if (DeveloperStyle.InactiveReason(name, value, snapshot.Values, tag, svg, parent) is { } reason)
                lines.Add($"Inactive {name}: {value} — {reason}");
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
        SetCommentVisibility(item, root);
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
