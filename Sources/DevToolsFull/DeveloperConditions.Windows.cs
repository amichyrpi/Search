using System.Windows.Automation;
using Microsoft.Web.WebView2.Core;

namespace Search.Windows;

internal sealed record InspectorNetworkPreset(string Id, string Label, double Latency, int DownKbps, int UpKbps)
{
    internal static readonly InspectorNetworkPreset Unrestricted = new("unrestricted", "No throttling", 0, 0, 0);
    internal static readonly InspectorNetworkPreset[] All =
    [
        Unrestricted,
        new("fast4G", "Fast 4G", 165, 8100, 1350),
        new("slow4G", "Slow 4G", 562.5, 1440, 675),
        new("threeG", "3G", 2000, 400, 400),
        new("offline", "Offline", 0, 0, 0)
    ];

    internal string Detail => Id switch
    {
        "unrestricted" => "This tab uses the current connection.",
        "offline" => "This tab is offline. Cached responses may still load.",
        _ => $"{Latency:0.#} ms latency · {DownKbps:N0} kbps down · {UpKbps:N0} kbps up"
    };

    // CDP specifies bytes per second and uses -1 to remove a throughput cap.
    private bool Offline => Id == "offline";
    private int Download => DownKbps == 0 ? -1 : DownKbps * 125;
    private int Upload => UpKbps == 0 ? -1 : UpKbps * 125;
    internal object State => new
    {
        offline = Offline, latency = Latency, downloadThroughput = Download, uploadThroughput = Upload
    };
    internal object Rules => new
    {
        offline = Offline,
        matchedNetworkConditions = this == Unrestricted ? [] : new[]
        {
            new { urlPattern = "", offline = Offline, latency = Latency, downloadThroughput = Download, uploadThroughput = Upload }
        }
    };
}

internal sealed partial class TabPage
{
    // Keep the request rules and navigator state together in the same queue
    // as teardown. A reopened inspector cannot inherit an in-flight override.
    internal async Task<bool> ApplyNetworkPreset(InspectorView inspector, CoreWebView2 core,
        InspectorNetworkPreset preset, bool closing = false)
    {
        await inspectorSettingsGate.WaitAsync();
        try
        {
            if (Core != core || !closing && Inspector != inspector) return false;
            var rulesApplied = false;
            try
            {
                await InspectorProtocol.Call(core, "Network.emulateNetworkConditionsByRule", preset.Rules);
                rulesApplied = true;
                await InspectorProtocol.Call(core, "Network.overrideNetworkState", preset.State);
            }
            catch (Exception error) when (InspectorProtocol.Unavailable(error))
            {
                // Don't leave a new offline rule behind if only the first
                // command succeeded. Older runtimes use the combined API.
                if (rulesApplied && preset != InspectorNetworkPreset.Unrestricted)
                    await InspectorProtocol.Call(core, "Network.emulateNetworkConditionsByRule",
                        InspectorNetworkPreset.Unrestricted.Rules);
                await InspectorProtocol.Call(core, "Network.emulateNetworkConditions", preset.State);
            }
            return true;
        }
        catch (Exception error) when (InspectorProtocol.Unavailable(error)) { return false; }
        finally { inspectorSettingsGate.Release(); }
    }
}

internal sealed partial class InspectorView
{
    private InspectorNetworkPreset networkPreset = InspectorNetworkPreset.Unrestricted;
    private ComboBox? conditionPicker;
    private TextBlock? conditionStatus;
    private int conditionRevision;

    private FrameworkElement BuildConditionsDrawer()
    {
        var group = new StackPanel { Margin = new Thickness(12, 6, 12, 8) };
        var picker = conditionPicker = new ComboBox
        {
            ItemsSource = InspectorNetworkPreset.All, DisplayMemberPath = nameof(InspectorNetworkPreset.Label),
            SelectedValuePath = nameof(InspectorNetworkPreset.Id), SelectedItem = networkPreset, MinWidth = 136
        };
        AutomationProperties.SetAutomationId(picker, "WebInspectorNetworkPreset");
        AutomationProperties.SetName(picker, "Network throttling");
        picker.SelectionChanged += (_, _) =>
        {
            if (picker.IsEnabled && picker.SelectedItem is InspectorNetworkPreset choice)
                _ = SetNetworkPreset(choice.Id);
        };
        group.Children.Add(PreferenceRow("Network throttling", picker));
        conditionStatus = Design.Text(networkPreset.Detail, "Muted");
        conditionStatus.Margin = new Thickness(0, 5, 0, 0);
        conditionStatus.TextWrapping = TextWrapping.Wrap;
        group.Children.Add(conditionStatus);
        return group;
    }

    private async Task SetNetworkPreset(string id)
    {
        if (dead || !FullToolsEnabled || !Target.CanUseInspector || inspectedCore is not { } core ||
            InspectorNetworkPreset.All.FirstOrDefault(item => item.Id == id) is not { } choice) return;
        var revision = ++conditionRevision;
        if (conditionPicker != null) conditionPicker.IsEnabled = false;
        var applied = await Target.ApplyNetworkPreset(this, core, choice);
        if (dead) return;
        if (applied) networkPreset = choice;
        if (revision != conditionRevision) return;
        if (conditionPicker != null)
        {
            conditionPicker.IsEnabled = false;
            conditionPicker.SelectedItem = networkPreset;
            conditionPicker.IsEnabled = true;
        }
        const string failure = "WebView2 could not apply the network conditions.";
        if (conditionStatus != null) conditionStatus.Text = applied ? networkPreset.Detail : failure;
        if (!applied) AddMessage(failure);
    }

    private void CloseConditions()
    {
        if (conditionRevision != 0 && inspectedCore is { } core)
            _ = Target.ApplyNetworkPreset(this, core, InspectorNetworkPreset.Unrestricted, closing: true);
    }
}
