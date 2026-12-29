using System.Windows.Automation;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseRequestBlocking(InspectorView dock, TabPage page, CancellationToken token)
    {
        dock.UpdateLayout();
        var root = VisualChildren(dock).OfType<StackPanel>().Single(item =>
            AutomationProperties.GetAutomationId(item) == "WebInspectorBlockingControls");
        var draft = Find<TextBox>("Pattern");
        var master = Find<CheckBox>("Enabled");
        var status = Find<TextBlock>("Status");
        Check(root.IsVisible && master.IsChecked == true && Rules().Length == 0,
            "The request blocking drawer opens with an empty list.");
        const string first = "*searchBlockingProbe=first*";
        const string second = "*searchBlockingProbe=second*";
        Check(await BlockingFetch(page, "first", token), "The loopback resource loads before blocking.");
        await Add("  ");
        Check(Rules().Length == 0 && status.Text.Contains("Enter a URL"), "Blank patterns are rejected.");
        await Add("  " + first + "  ");
        Check(Rules().Length == 1 && draft.Text == "" && Rules()[0].IsChecked == true,
            "The pattern is trimmed and enabled after WebView2 accepts it. " + status.Text);
        Check(!await BlockingFetch(page, "first", token) && await BlockingFetch(page, "second", token),
            "Only the matching request is blocked by the inspector.");
        await Add(first);
        Check(Rules().Length == 1 && status.Text.Contains("already exists"), "The drawer rejects duplicate patterns.");
        await Add(second);
        await Toggle(Rules()[0], false);
        Check(await BlockingFetch(page, "first", token) && !await BlockingFetch(page, "second", token),
            "Disabling one pattern leaves another block in force.");
        await Toggle(master, false);
        Check(await BlockingFetch(page, "second", token) && Rules().Length == 2, "Pausing keeps the rule list.");
        await Toggle(master, true);
        Check(await BlockingFetch(page, "first", token) && !await BlockingFetch(page, "second", token),
            "Resuming honors the individual rule switches.");
        await Click(VisualChildren(root).OfType<Button>().Single(button =>
            AutomationProperties.GetName(button) == "Remove " + second));
        Check(Rules().Length == 1 && await BlockingFetch(page, "second", token), "Removing an active pattern lifts its block.");
        await Toggle(Rules()[0], true);
        Check(!await BlockingFetch(page, "first", token), "A rule can be re-enabled.");
        await Click(Find<Button>("Clear"));
        Check(Rules().Length == 0 && await BlockingFetch(page, "first", token), "Clear all removes the controller's blocks.");

        // The caller closes and immediately reopens DevTools on this same page.
        await Add(first);
        Check(!await BlockingFetch(page, "first", token), "A block is in force at inspector teardown.");

        T Find<T>(string suffix) where T : FrameworkElement => VisualChildren(root).OfType<T>().Single(item =>
            AutomationProperties.GetAutomationId(item) == "WebInspectorBlocking" + suffix);
        CheckBox[] Rules() => VisualChildren(root).OfType<CheckBox>().Where(item =>
            AutomationProperties.GetAutomationId(item) == "WebInspectorBlockingRule").ToArray();

        Task Add(string value)
        {
            draft.Text = value;
            return Click(Find<Button>("Add"));
        }

        Task Toggle(CheckBox item, bool value)
        {
            item.IsChecked = value;
            return Click(item);
        }

        async Task Click(Control item)
        {
            Check(item.IsEnabled, "The blocking control accepts input.");
            item.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            for (var attempt = 0; attempt < 200 && !root.IsEnabled; attempt++) await Task.Delay(20, token);
            Check(root.IsEnabled, "WebView2 did not finish updating the blocking patterns.");
            root.UpdateLayout();
        }
    }

    private static async Task AssertBlockingCleared(TabPage page, CancellationToken token)
    {
        // A dispatcher idle turn does not guarantee completion of the old
        // inspector's queued CDP resets. Wait behind them without changing state.
        Check(page.Inspector is { } reopened && await page.ApplyInspectorProtocolSetting(reopened, page.Core!,
            "Runtime.evaluate", new { expression = "void 0" }).WaitAsync(TimeSpan.FromSeconds(5), token),
            "The reopened inspector must own the same live target.");
        Check(await BlockingFetch(page, "first", token), "Reopening DevTools leaves the previous target free of URL blocks.");
    }

    private static async Task<bool> BlockingFetch(TabPage page, string probe, CancellationToken token)
    {
        Check(page.Source is { IsLoopback: true, Scheme: "http" }, "Request blocking requires a loopback fixture.");
        var reply = await InspectorProtocol.Call(page.Core!, "Runtime.evaluate", new
        {
            expression = $$"""
                (async () => {
                    const url = new URL(location.href);
                    url.searchParams.set('searchBlockingProbe', '{{probe}}');
                    try {
                        await fetch(url, {cache:'no-store', credentials:'omit', redirect:'error'});
                        return true;
                    } catch (error) {
                        if (error instanceof TypeError) return false;
                        throw error;
                    }
                })()
                """,
            awaitPromise = true, returnByValue = true
        }).WaitAsync(TimeSpan.FromSeconds(5), token);
        return reply.GetProperty("result").GetProperty("value").GetBoolean();
    }
}
