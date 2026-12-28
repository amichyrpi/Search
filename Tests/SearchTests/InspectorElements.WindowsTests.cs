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
    }
}
