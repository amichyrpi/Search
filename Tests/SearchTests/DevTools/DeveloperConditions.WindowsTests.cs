using System.Windows.Automation;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseNetworkConditions(InspectorView dock, TabPage page, CancellationToken token)
    {
        var picker = VisualChildren(dock).OfType<ComboBox>().Single(box =>
            AutomationProperties.GetAutomationId(box) == "WebInspectorNetworkPreset");
        Check(picker.IsVisible && picker.SelectedValue as string == "unrestricted",
            "Network conditions open without overriding the inspected tab.");

        async Task Select(string id, string? command = null)
        {
            if (command == null) picker.SelectedValue = id;
            else
            {
                Check(dock.TryInspectorKey(Key.P, ModifierKeys.Control | ModifierKeys.Shift),
                    "Open the network command menu.");
                VisualChildren(dock).OfType<TextBox>().Single(box =>
                    AutomationProperties.GetAutomationId(box) == "WebInspectorQuickInput").Text = ">" + command;
                Check(dock.TryInspectorKey(Key.Enter, ModifierKeys.None), $"Run {command}.");
            }
            for (var n = 0; n < 200 && !picker.IsEnabled; n++) await Task.Delay(25, token);
            Check(picker.IsEnabled && picker.SelectedValue as string == id,
                $"WebView2 did not apply the {id} network preset.");
        }

        async Task<(bool Online, bool ReachedServer, double Milliseconds)> Probe()
        {
            var result = await InspectorProtocol.Call(page.Core!, "Runtime.evaluate", new
            {
                expression = """
                    (async () => {
                      const started = performance.now();
                      let received = false;
                      try {
                        const response = await fetch(location.href, {cache:'no-store'});
                        await response.arrayBuffer();
                        received = true;
                      } catch {}
                      return [navigator.onLine, received, performance.now() - started];
                    })()
                    """,
                awaitPromise = true, returnByValue = true
            }).WaitAsync(TimeSpan.FromSeconds(10), token);
            var values = result.GetProperty("result").GetProperty("value");
            return (values[0].GetBoolean(), values[1].GetBoolean(), values[2].GetDouble());
        }

        try
        {
            Check(await Probe() is (true, true, _), "The loopback page must be reachable before emulation.");
            await Select("offline", "Go offline");
            Check(await Probe() is (false, false, _), "Offline must reject fetch and update navigator.onLine.");
            await Select("unrestricted", "Go online");
            Check(await Probe() is (true, true, _), "Go online must restore network access and navigator.onLine.");
            await Select("fast4G");
            Check(await Probe() is (true, true, >= 130), "Fast 4G must restore connectivity with request latency.");
            await Select("slow4G", "Enable slow 4G throttling");
            Check(await Probe() is (true, true, >= 480), "Slow 4G must delay the loopback response.");
            await Select("threeG");
            Check(await Probe() is (true, true, >= 1800), "3G must delay the loopback response by about two seconds.");
        }
        finally { await Select("unrestricted"); }
        Check(await Probe() is (true, true, < 1800), "No throttling must remove the 3G delay.");

        T Field<T>(string key) where T : FrameworkElement => VisualChildren(dock).OfType<T>().Single(box =>
            AutomationProperties.GetAutomationId(box) == "WebInspectorProfile" + key);
        var profiles = VisualChildren(dock).OfType<Expander>().Single(box =>
            AutomationProperties.GetAutomationId(box) == "WebInspectorCustomProfiles");
        profiles.IsExpanded = true;
        profiles.UpdateLayout();
        var count = picker.Items.Count;
        Field<TextBox>("Name").Text = "Loopback test";
        Field<TextBox>("Latency").Text = "5001";
        Field<Button>("Add").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(picker.Items.Count == count, "Reject custom latency above the allowed range.");
        Field<TextBox>("Download").Text = "400";
        Field<TextBox>("Upload").Text = "800";
        Field<TextBox>("Latency").Text = "350";
        Field<Button>("Add").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        for (var n = 0; n < 200 && !picker.IsEnabled; n++) await Task.Delay(25, token);
        Check(picker.SelectedItem is InspectorNetworkPreset { Label: "Loopback test", DownKbps: 400, UpKbps: 800 } &&
            await Probe() is (true, true, >= 300), "A custom profile applies real network latency.");
        Field<Button>("Remove").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        for (var n = 0; n < 200 && !picker.IsEnabled; n++) await Task.Delay(25, token);
        Check(picker.Items.Count == count && picker.SelectedValue as string == "unrestricted",
            "Removing an active profile restores the unthrottled connection.");
        profiles.IsExpanded = false;
    }
}
