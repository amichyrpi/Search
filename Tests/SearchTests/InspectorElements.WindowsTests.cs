using System.Windows.Automation;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseInspectorElements(InspectorView inspector, TabPage page, CancellationToken token)
    {
        var core = page.Core!;
        T Field<T>(string id) where T : FrameworkElement => VisualChildren(inspector).OfType<T>()
            .Single(item => AutomationProperties.GetAutomationId(item) == id);
        var tree = Field<TreeView>("WebInspectorElements");
        var details = Field<TextBox>("WebInspectorNode");
        var mode = Field<ComboBox>("WebInspectorElementMode");
        var filter = Field<TextBox>("WebInspectorStyleFilter");
        var apply = Field<Button>("WebInspectorApplySheet");

        async Task Until(Func<bool> done, string reason)
        {
            for (var n = 0; n < 180; n++)
            {
                if (done()) return;
                await Task.Delay(20, token);
            }
            throw new InvalidOperationException(reason + " Details: " + details.Text[..Math.Min(details.Text.Length, 800)]);
        }

        async Task<TreeViewItem> Select(string selector)
        {
            var root = await InspectorProtocol.Call(core, "DOM.getDocument", new { depth = 1 });
            var query = await InspectorProtocol.Call(core, "DOM.querySelector",
                new { nodeId = root.GetProperty("root").GetProperty("nodeId").GetInt32(), selector });
            var node = await InspectorProtocol.Call(core, "DOM.describeNode",
                new { nodeId = query.GetProperty("nodeId").GetInt32() });
            await inspector.Reveal(node.GetProperty("node").GetProperty("backendNodeId").GetInt32());
            return (TreeViewItem)tree.SelectedItem;
        }

        async Task OpenSheet(TreeViewItem root)
        {
            root.IsExpanded = true;
            TreeViewItem? Group() => root.Items.OfType<TreeViewItem>().FirstOrDefault(
                item => Equals(item.Header, "#adopted-style-sheets"));
            await Until(() => Group() != null, $"No adopted sheets under {root.Header}.");
            var sheet = Group()!.Items.OfType<TreeViewItem>().Single();
            sheet.IsSelected = true;
            await Until(() => !details.IsReadOnly && apply.IsVisible, "The adopted style sheet did not open for editing.");
        }

        await page.Execute("""
            (() => {
                document.body.innerHTML = '<h1 id="title">Test heading</h1><div style="width: 400px">' +
                    '<div id="parity-box" role="buton" style="width: calc(50% - var(--gap) * 2); color:black; background-color:white; display:grid; grid-auto-flow:column dense"></div></div>' +
                    '<div id="parity-parent" style="width:400px;background:black">' +
                    '<div id="parity-alpha" style="color:rgba(0,0,0,.5); background:rgba(255,255,255,.5); font-size:20px; font-weight:700;' +
                    '--loop:var(--other); --other:var(--loop); width:clamp(20px, calc(50% - var(--loop, var(--missing, 1em))), 70%)">Alpha</div></div>' +
                    '<div id="parity-image" style="background-image:linear-gradient(black,white)">Image</div>' +
                    '<div id="parity-fix" style="color:#999;background:white;font-size:16px">Low contrast</div>' +
                    '<div id="parity-shadow"></div>';
                const sheet = new CSSStyleSheet();
                sheet.replaceSync(":root { --base: 12px; --gap: var(--base); }");
                document.adoptedStyleSheets = [sheet];
                const shadow = document.querySelector("#parity-shadow").attachShadow({mode:"open"});
                const adopted = new CSSStyleSheet();
                adopted.replaceSync("span { color: teal; }");
                shadow.adoptedStyleSheets = [adopted];
                shadow.append(document.createElement("span"));
            })();
            """);
        await inspector.RefreshElements();
        await OpenSheet(tree.Items.OfType<TreeViewItem>().Single(node => Equals(node.Header, "#document")));
        Check(details.Text.Contains("--gap: var(--base)"), "The document sheet displays its authored CSS.");

        await Select("#title");
        mode.SelectedItem = "Styles";
        await Until(() => details.Text.Contains("h1") && details.Text.Contains("user agent") &&
            details.Text.Contains("font-size:"), "The heading did not show its user-agent rules.");
        filter.Text = @"/^\s*FONT-SIZE:/";
        Check(details.Text.Contains("font-size:") && !details.Text.Contains("user agent"),
            "The case-insensitive regular expression filters rule declarations.");
        filter.Clear();
        var box = await Select("#parity-box");
        Check(box.Header.ToString()!.Contains("⚠ role") && !DeveloperStyle.UnknownRole("custom button"),
            "The tree marks a role only when no recognized alternative is present.");
        await Until(() => details.Text.Contains("--gap: var(--base)") && details.Text.Contains("Value: 12px") &&
            details.Text.Contains("calc(50% - var(--gap) * 2) = 176px"), "The CSS variable chain or used width was missing.");
        Check(details.Text.Contains("50% = 200px") && details.Text.Contains("var(--gap) * 2 = 24px") &&
            details.Text.Contains("Used value: 176px"), "The dock measures intermediate percentages and inherited variable terms.");
        Check(details.Text.Contains("Grid flow: column · dense") && details.Text.Contains("APCA contrast: Lc") &&
            DeveloperStyle.Apca(Colors.Black, Colors.White) > 100 && DeveloperStyle.Apca(Colors.White, Colors.Black) < -100 &&
            DeveloperStyle.AutoFlow("column dense") == ("column", true), "Grid flow and APCA use the selected element's styles.");
        var order = DeveloperStyle.Ordered([("display", "grid"), ("color", "blue"), ("gap", "4px"), ("color", "red")]);
        Check(order.Keys.SequenceEqual(["display", "color", "gap"]) && order["color"] == "red",
            "The final declaration wins without reordering properties.");
        mode.SelectedItem = "Computed";
        Check(details.Text.Contains("width: 176px"), "The computed view reports the final layout width.");
        mode.SelectedItem = "Styles";
        await Select("#parity-alpha");
        await Until(() => details.Text.Contains("Used value: 180px") && details.Text.Contains("--loop is in a cycle") &&
            details.Text.Contains("--missing is not defined") && details.Text.Contains("Fallback: 1em") &&
            details.Text.Contains("70% = 280px"), "The nested clamp, cyclic reference and fallback were not resolved.");
        Check(details.Text.Contains("Text #00000080 on #808080 · large text") &&
            details.Text.Contains("Contrast ratio: 2.61") && details.Text.Contains("AA 3: Fail") &&
            details.Text.Contains("AAA 4.5: Fail") && details.Text.Contains("APCA 60: Fail"),
            "The dock composites translucent text and background over a black ancestor and uses large-text thresholds.");
        Check(await page.Execute("document.querySelector('#parity-parent').children.length === 1 && " +
            "getComputedStyle(document.querySelector('#parity-alpha')).width === '180px'") == "true",
            "The temporary style probe leaves the selected element and its containing block unchanged.");
        await Select("#parity-image");
        await Until(() => details.Text.Contains("linear-gradient"), "The element's background image rule was missing.");
        Check(!details.Text.Contains("Contrast ratio:") && !details.Text.Contains("APCA contrast:"),
            "An image behind the text prevents an unsupported contrast score.");
        await Select("#parity-fix");
        await Until(() => details.Text.Contains("AA 4.5: Fail · try #767676"),
            "The nearest passing foreground was not suggested.");
        var stale = Field<Button>("WebInspectorContrastAA");
        await page.Execute("document.querySelector('#parity-fix').style.color = '#aaa'");
        stale.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Until(() => details.Text.Contains("Text #aaaaaa on #ffffff"), "A stale contrast suggestion changed the page.");
        Field<Button>("WebInspectorContrastAA").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Until(() => details.Text.Contains("AA 4.5: Pass") && details.Text.Contains("Contrast ratio: 4.54"),
            "The applied suggestion did not pass AA on reinspection.");
        Check(await page.Execute("getComputedStyle(document.querySelector('#parity-fix')).color") == "\"rgb(118, 118, 118)\"",
            "The chosen contrast correction updates the live text color.");
        Check(DeveloperStyleChains.MathSteps("max(8px, min(30%, 2em))")
            .SequenceEqual(["30%", "2em", "min(30%, 2em)", "max(8px, min(30%, 2em))"]) &&
            DeveloperStyleChains.MathSteps("url('calc(1em + 2px)')").Length == 0 &&
            DeveloperStyleChains.MathSteps("calc(" + new string('1', 4096) + ")").Length == 0,
            "Math previews are bounded, innermost first, and ignore strings and URLs.");
        mode.SelectedItem = "Markup";
        var host = await Select("#parity-shadow");
        host.IsExpanded = true;
        var root = host.Items.OfType<TreeViewItem>().Single(item => Equals(item.Header, "#shadow-root (open)"));
        await OpenSheet(root);
        Check(details.Text.Contains("teal"), "The open shadow root owns a separate sheet.");
        details.Text = "span { color: rebeccapurple; }";
        apply.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Until(() => apply.IsEnabled, "The shadow sheet update did not finish.");
        const string color = "getComputedStyle(document.querySelector('#parity-shadow').shadowRoot.firstChild).color";
        Check(await page.Execute(color) == "\"rgb(102, 51, 153)\"", "Applying a shadow style changes the live computed color.");
        await page.Execute("document.querySelector('#parity-shadow').shadowRoot.adoptedStyleSheets[0].replaceSync('span { color: green }')");
        details.Text = "span { color: red; }";
        apply.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Until(() => apply.IsEnabled, "The stale sheet check did not finish.");
        Check(await page.Execute(color) == "\"rgb(0, 128, 0)\"", "A stale editor cannot overwrite the page's newer sheet.");
        await Select("#title");
        Check(details.IsReadOnly && !apply.IsVisible, "Selecting a DOM node exits the CSS editor.");

        await page.Execute("""
            (() => {
                document.body.insertAdjacentHTML("beforeend",
                    '<style>#inspect-button:where(button), .inspect-other { letter-spacing: 1px; }</style>' +
                    '<button id="inspect-button" style="font-weight:400 !important;flex-grow:2;transform:rotate(.25turn)">' +
                    'Inspect button<!--inspect comment--></button><img id="inspect-img" alt="" width="2" height="2" ' +
                    'src="data:image/gif;base64,R0lGODlhAQABAIAAAAAAAP///ywAAAAAAQABAAACAUwAOw==">');
                document.querySelector("#inspect-button").addEventListener("inspect-local", function localHandler() {},
                    {capture: true, once: true});
                window.addEventListener("inspect-global", function globalHandler() {}, {passive: true, once: true});
            })()
            """);
        var target = await Select("#inspect-button");
        var comment = target.Items.OfType<TreeViewItem>().Single(row => row.Header?.ToString()?.Contains("inspect comment") == true);
        var comments = Field<CheckBox>("WebInspectorShowComments");
        comments.IsChecked = false;
        comments.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
        Check(comment.Visibility == Visibility.Collapsed && comment.Header == null, "Hidden comments are excluded from Find.");
        comments.IsChecked = true;
        comments.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
        Check(comment.Visibility == Visibility.Visible && comment.Header != null, "The comment label is restored.");
        Check(inspector.TryInspectorKey(Key.F1, ModifierKeys.None), "F1 opens DevTools settings from Elements.");
        await ShowInspectorPreferences(inspector, (BrowserWindow)Window.GetWindow(inspector), token);
        SetInspectorPreference(inspector, "ShowComments", false);
        Check(comments.IsChecked == false && comment.Visibility == Visibility.Collapsed,
            "The shared preference hides comments and updates the Elements control.");
        SetInspectorPreference(inspector, "ShowComments", true);
        Check(comments.IsChecked == true && comment.Visibility == Visibility.Visible,
            "The shared preference restores comments.");
        var window = (BrowserWindow)Window.GetWindow(inspector);
        await ShowInspectorPreferences(inspector, window, token);
        var rulers = SetInspectorPreference(inspector, "ShowRulersOnHover", false);
        var tooltip = SetInspectorPreference(inspector, "DetailedInspectTooltip", false);
        Check(rulers.IsChecked == false && tooltip.IsChecked == false &&
            !window.Prefs.InspectorShowRulersOnHover && !window.Prefs.InspectorDetailedInspectTooltip,
            "The two Elements preferences save their off values with the other inspector preferences.");
        Check(inspector.TryInspectorKey(Key.Escape, ModifierKeys.None), "Closing Preferences returns to Elements.");
        var nodeId = ((InspectorNode)target.Tag).BackendId;
        MoveOverTarget();
        await Until(() => inspector.DOMHighlight == (nodeId, false, false),
            "The DOM row routes the saved tooltip and ruler settings through the native hover highlight.");
        LeaveTree();
        Check(inspector.DOMHighlight is null, "Leaving the DOM tree clears the active highlight.");
        await ShowInspectorPreferences(inspector, window, token);
        SetInspectorPreference(inspector, "ShowRulersOnHover", true);
        SetInspectorPreference(inspector, "DetailedInspectTooltip", true);
        Check(inspector.TryInspectorKey(Key.Escape, ModifierKeys.None), "Return to Elements after restoring hover preferences.");
        MoveOverTarget();
        await Until(() => inspector.DOMHighlight == (nodeId, true, true),
            "Restoring the preferences did not send the detailed tooltip and rulers on hover.");
        LeaveTree();

        void MoveOverTarget() => target.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, Environment.TickCount)
            { RoutedEvent = UIElement.MouseMoveEvent });
        void LeaveTree() => tree.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, Environment.TickCount)
            { RoutedEvent = UIElement.MouseLeaveEvent });
        mode.SelectedItem = "Event listeners";
        await Until(() => details.Text.Contains("inspect-local [capture, once]") && details.Text.Contains("localHandler") &&
            !details.Text.Contains("inspect-global"),
            "The selected element's listener and flags were missing.");
        mode.SelectedItem = "Window listeners";
        await Until(() => details.Text.Contains("inspect-global [passive, once]") && !details.Text.Contains("inspect-local"),
            "The global listener was not isolated from node listeners.");
        mode.SelectedItem = "Accessibility tree";
        var ax = Field<TreeView>("WebInspectorAccessibilityTree");
        static IEnumerable<TreeViewItem> Rows(ItemsControl parent)
        {
            foreach (var row in parent.Items.OfType<TreeViewItem>())
            {
                yield return row;
                foreach (var child in Rows(row)) yield return child;
            }
        }
        await Until(() => Rows(ax).Any(row => row.Tag is int && row.Header?.ToString() == "button \"Inspect button\""),
            "The accessibility tree did not expose the named button.");
        mode.SelectedItem = "Inline CSS";
        var property = Field<ComboBox>("WebInspectorInlineName");
        var value = Field<TextBox>("WebInspectorInlineValue");
        var write = Field<Button>("WebInspectorApplyInline");
        property.SelectedItem = "font-weight";
        await Until(() => write.IsEnabled && value.Text == "400" && details.Text.Contains("Inactive flex-grow: 2"),
            "Inline values and inactive declarations did not load.");
        Check(details.Text.Contains("#inspect-button:where(button) — Specificity: (1,0,0)") &&
            details.Text.Contains(".inspect-other — Specificity: (0,1,0)"),
            "The live rule preserves separate selector scores including zero-specificity :where().");
        value.Text = "700";
        write.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Until(() => write.IsEnabled && details.Text.Contains("font-weight: 700"), "Font weight did not update.");
        Check(await page.Execute("document.querySelector('#inspect-button').style.getPropertyPriority('font-weight')") == "\"important\"",
            "An inline edit preserves priority.");
        await page.Execute("document.querySelector('#inspect-button').style.fontWeight='300'");
        value.Text = "500";
        write.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Until(() => write.IsEnabled, "The stale inline edit did not finish.");
        Check(await page.Execute("document.querySelector('#inspect-button').style.fontWeight") == "\"300\"",
            "A stale editor cannot replace a more recent page edit.");
        Check(DeveloperStyleChains.StepAngle("rotate(.25turn)", 9, true, true)?.Text == "rotate(0.2778turn)" &&
            DeveloperStyleChains.StepAngle("100GRAD", 2, false, false)?.Text == "98.89grad" &&
            DeveloperStyleChains.StepAngle("var(--x90deg)", 9, true, false) == null,
            "Keyboard steps preserve angle units and leave identifiers alone.");
        mode.SelectedItem = "Image size";
        await Select("#inspect-img");
        await Until(() => details.Text.Contains("Natural size: 1 × 1 px") && details.Text.Contains("Rendered size: 2 × 2"),
            "The image's intrinsic size was conflated with its CSS dimensions.");
        mode.SelectedItem = "Markup";
        await page.Execute("""
            document.body.insertAdjacentHTML("beforeend",
                '<input type="range" id="parity-range" aria-label="A long author attribute used to confirm word wrap in the Elements tree">' +
                '<div id="author-shadow"></div>');
            document.querySelector("#author-shadow").attachShadow({mode:"open"}).innerHTML = "<span>Author shadow</span>";
            """);
        var range = await Select("#parity-range");
        Check(!Rows(range).Any(row => Equals(row.Header, "#shadow-root (user-agent)")),
            "Browser shadow roots are hidden by default.");
        await ShowInspectorPreferences(inspector, window, token);
        SetInspectorPreference(inspector, "ShowUserAgentShadow", true);
        SetInspectorPreference(inspector, "WrapDOMLines", true);
        Check(inspector.TryInspectorKey(Key.Escape, ModifierKeys.None), "Return to the Elements tree.");
        range = await Select("#parity-range");
        Check(Rows(range).Any(row => Equals(row.Header, "#shadow-root (user-agent)")),
            "The range input exposes the real browser shadow tree when requested.");
        TextBlock RangeLabel()
        {
            inspector.UpdateLayout();
            var labels = VisualChildren(range).OfType<TextBlock>().ToArray();
            var label = labels.SingleOrDefault(item => Equals(item.DataContext, range.Header));
            Check(label is not null && Equals(new System.Windows.Documents.TextRange(label.ContentStart, label.ContentEnd).Text, range.Header),
                $"The visible runs must reproduce {range.Header}. Rendered labels: {string.Join(" | ", labels.Select(x => x.Text))}.");
            return label!;
        }
        tree.MaxWidth = 180;
        try
        {
            var label = RangeLabel();
            Check(label.TextWrapping == TextWrapping.Wrap && label.ActualHeight > label.FontSize * 2 &&
                ScrollViewer.GetHorizontalScrollBarVisibility(tree) == ScrollBarVisibility.Disabled,
                $"The visible markup label spans multiple lines within the narrow Elements viewport. " +
                $"Tree {tree.ActualWidth}, label {label.ActualWidth} x {label.ActualHeight}, font {label.FontSize}.");
        }
        finally { tree.ClearValue(FrameworkElement.MaxWidthProperty); }
        var wrap = Field<CheckBox>("WebInspectorWrapDOMLines");
        Check(wrap.IsChecked == true, "The Elements toolbar shares the word wrap preference.");
        wrap.IsChecked = false;
        wrap.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
        Check(RangeLabel().TextWrapping == TextWrapping.NoWrap &&
            ScrollViewer.GetHorizontalScrollBarVisibility(tree) == ScrollBarVisibility.Auto,
            "The toolbar restores single-line markup and horizontal scrolling.");
        await ShowInspectorPreferences(inspector, window, token);
        SetInspectorPreference(inspector, "ShowUserAgentShadow", false);
        Check(inspector.TryInspectorKey(Key.Escape, ModifierKeys.None), "Return to Elements after hiding browser roots.");
        range = await Select("#parity-range");
        Check(!Rows(range).Any(row => Equals(row.Header, "#shadow-root (user-agent)")),
            "Turning the preference off removes browser shadow nodes.");
        Check(Rows(await Select("#author-shadow")).Any(row => Equals(row.Header, "#shadow-root (open)")),
            "Author shadow roots remain inspectable.");
        await Select("#title");
    }
}
