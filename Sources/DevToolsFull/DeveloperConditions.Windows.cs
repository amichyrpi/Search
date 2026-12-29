using System.Collections.ObjectModel;
using System.Globalization;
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
        _ => $"{Latency:0.#} ms latency · {RateLabel(DownKbps)} down · {RateLabel(UpKbps)} up"
    };

    private static string RateLabel(int kbps) => kbps == 0 ? "Unlimited" : $"{kbps:N0} kbps";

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
    // Both Conditions and the device toolbar write the same CDP setting.
    // Resolve the current owner after the previous write has completed so an
    // old preview or a closing inspector cannot clear a newer override.
    internal async Task<bool> ApplyNetworkUserAgent(CoreWebView2 core)
    {
        await inspectorSettingsGate.WaitAsync();
        try
        {
            if (Core != core) return false;
            var userAgent = Inspector?.NetworkUserAgentOverride ?? DeveloperLite?.PreviewUserAgent ?? "";
            await InspectorProtocol.Call(core, "Emulation.setUserAgentOverride", new { userAgent });
            return true;
        }
        catch (Exception error) when (InspectorProtocol.Unavailable(error) || error is OperationCanceledException) { return false; }
        finally { inspectorSettingsGate.Release(); }
    }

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
    private readonly ObservableCollection<InspectorNetworkPreset> networkPresets = new(InspectorNetworkPreset.All);
    private DeveloperNetworkProfile[]? savedProfiles;
    private ComboBox? conditionPicker;
    private TextBlock? conditionStatus;
    private Button? removeNetworkPreset;
    private CheckBox? conditionsCache;
    private int conditionRevision;

    private void ApplyNetworkProfiles(DeveloperNetworkProfile[]? profiles)
    {
        if (ReferenceEquals(savedProfiles, profiles)) return;
        savedProfiles = profiles;
        var choices = DeveloperNetworkProfile.Valid(profiles, InspectorNetworkPreset.All.Select(item => item.Label))
            .Select(profile => new InspectorNetworkPreset(profile.Id, profile.Label, profile.Latency,
                profile.DownKbps, profile.UpKbps)).ToArray();
        foreach (var existing in networkPresets.Skip(InspectorNetworkPreset.All.Length).Except(choices).ToArray())
            networkPresets.Remove(existing);
        foreach (var choice in choices.Except(networkPresets).ToArray()) networkPresets.Add(choice);
        // A regular inspector on another tab may have removed the active profile.
        if (!networkPresets.Contains(networkPreset)) _ = SetNetworkPreset("unrestricted");
    }

    private void SaveNetworkProfiles()
    {
        Target.RememberInspectorPresentation(prefs =>
        {
            savedProfiles = prefs.InspectorThrottleProfiles = networkPresets.Skip(InspectorNetworkPreset.All.Length)
                .Select(item => new DeveloperNetworkProfile(item.Id, item.Label, (int)item.Latency,
                    item.DownKbps, item.UpKbps)).ToArray();
        });
    }

    private FrameworkElement BuildConditionsDrawer()
    {
        var group = new StackPanel { Margin = new Thickness(12, 6, 12, 8) };
        var cache = conditionsCache = Design.Tick("Disable cache while DevTools is open", networkCacheDisabled);
        AutomationProperties.SetAutomationId(cache, "WebInspectorConditionsDisableCache");
        cache.Margin = new Thickness(0, 0, 0, 8);
        cache.Click += async (_, _) =>
        {
            cache.IsEnabled = false;
            await ChangeNetworkCache(cache.IsChecked == true);
            cache.IsChecked = networkCacheDisabled;
            cache.IsEnabled = true;
        };
        group.Children.Add(cache);
        var picker = conditionPicker = new ComboBox
        {
            ItemsSource = networkPresets, DisplayMemberPath = nameof(InspectorNetworkPreset.Label),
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
        BuildCustomProfiles(group, picker);
        BuildConditionAgent(group);
        BuildConditionFormats(group);
        return group;
    }

    private void BuildCustomProfiles(StackPanel group, ComboBox picker)
    {
        var form = new StackPanel();
        var editor = new Expander { Header = "Custom throttling profiles", Content = form, Margin = new Thickness(0, 6, 0, 6) };
        AutomationProperties.SetAutomationId(editor, "WebInspectorCustomProfiles");
        group.Children.Add(editor);
        TextBox Entry(string key, string title, int maximum)
        {
            var input = new TextBox { MinWidth = 136, MaxWidth = 220, MaxLength = maximum };
            SetEntry(input, "WebInspectorProfile" + key, title);
            form.Children.Add(PreferenceRow(title, input));
            return input;
        }
        var name = Entry("Name", "Profile name", 64);
        var down = Entry("Download", "Download (kbps)", 8);
        var up = Entry("Upload", "Upload (kbps)", 8);
        var latency = Entry("Latency", "Latency (ms)", 4);
        latency.Text = "0";
        var hint = Target.Tab.Private
            ? "Leave rates blank for no limit. Changes last until you close this private inspector."
            : "Leave rates blank for no limit. Custom profiles are saved for future sessions.";
        var feedback = Design.Text(hint, "Muted", 11.5);
        feedback.TextWrapping = TextWrapping.Wrap;
        var add = Design.Button("Add and apply", "Add throttling profile", () => { });
        var remove = removeNetworkPreset = Design.Button("Remove selected", "Remove throttling profile", () => { });
        AutomationProperties.SetAutomationId(add, "WebInspectorProfileAdd");
        AutomationProperties.SetAutomationId(remove, "WebInspectorProfileRemove");
        remove.IsEnabled = false;
        form.Children.Add(new WrapPanel { Children = { add, remove } });
        form.Children.Add(feedback);
        add.Click += async (_, _) =>
        {
            if (!picker.IsEnabled) return;
            var title = name.Text.Trim();
            if (title.Length == 0 || title.Any(char.IsControl) ||
                networkPresets.Any(item => item.Label.Equals(title, StringComparison.OrdinalIgnoreCase)))
            {
                feedback.Text = "Enter a unique profile name.";
                return;
            }
            static bool Rate(string input, out int value) =>
                int.TryParse(input.Trim().Length == 0 ? "0" : input.Trim(), NumberStyles.None,
                    CultureInfo.InvariantCulture, out value) && value <= 10_000_000;
            if (!Rate(down.Text, out var download) || !Rate(up.Text, out var upload) ||
                !int.TryParse(latency.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var ms) || ms > 5000)
            {
                feedback.Text = "Use whole numbers up to 10,000,000 kbps and 5,000 ms.";
                return;
            }
            var profile = new InspectorNetworkPreset(Guid.NewGuid().ToString("N"), title, ms, download, upload);
            networkPresets.Add(profile);
            SaveNetworkProfiles();
            name.Clear();
            down.Clear();
            up.Clear();
            latency.Text = "0";
            feedback.Text = hint;
            await SetNetworkPreset(profile.Id);
        };
        remove.Click += async (_, _) =>
        {
            if (!picker.IsEnabled || picker.SelectedItem is not InspectorNetworkPreset current ||
                InspectorNetworkPreset.All.Contains(current)) return;
            await SetNetworkPreset("unrestricted");
            if (!dead && networkPreset == InspectorNetworkPreset.Unrestricted && networkPresets.Remove(current))
                SaveNetworkProfiles();
        };
    }

    private async Task SetNetworkPreset(string id)
    {
        if (dead || !FullToolsEnabled || !Target.CanUseInspector || inspectedCore is not { } core ||
            networkPresets.FirstOrDefault(item => item.Id == id) is not { } choice) return;
        var revision = ++conditionRevision;
        if (conditionPicker != null) conditionPicker.IsEnabled = false;
        var applied = await Target.ApplyNetworkPreset(this, core, choice);
        if (dead) return;
        if (applied) networkPreset = choice;
        if (revision != conditionRevision) return;
        // A second inspector can delete this profile while CDP is applying it.
        if (applied && !networkPresets.Contains(choice))
        {
            await SetNetworkPreset("unrestricted");
            return;
        }
        if (conditionPicker != null)
        {
            conditionPicker.IsEnabled = false;
            conditionPicker.SelectedItem = networkPreset;
            conditionPicker.IsEnabled = true;
        }
        const string failure = "WebView2 could not apply the network conditions.";
        if (removeNetworkPreset != null) removeNetworkPreset.IsEnabled = !InspectorNetworkPreset.All.Contains(networkPreset);
        if (conditionStatus != null) conditionStatus.Text = applied ? networkPreset.Detail : failure;
        if (!applied) AddMessage(failure);
    }

    internal string? NetworkUserAgentOverride { get; private set; }
    private bool agentTouched;
    private bool imageTypesTouched;
    private string? requestedEncoding;

    private void BuildConditionAgent(StackPanel group)
    {
        (string Label, string Agent)[] presets =
        [
            ("Chrome — Mac", "Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36"),
            ("Chrome — Windows", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36"),
            ("Chrome — Android Mobile", "Mozilla/5.0 (Linux; Android 10; K) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Mobile Safari/537.36"),
            ("Safari — iPhone", "Mozilla/5.0 (iPhone; CPU iPhone OS 18_0 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/18.0 Mobile/15E148 Safari/604.1"),
            ("Safari — iPad", "Mozilla/5.0 (iPad; CPU OS 18_0 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/18.0 Mobile/15E148 Safari/604.1"),
            ("Firefox — Mac", "Mozilla/5.0 (Macintosh; Intel Mac OS X 14.7; rv:132.0) Gecko/20100101 Firefox/132.0"),
            ("Firefox — Windows", "Mozilla/5.0 (Windows NT 10.0; Win64; x64; rv:132.0) Gecko/20100101 Firefox/132.0"),
            ("Googlebot", "Mozilla/5.0 (compatible; Googlebot/2.1; +http://www.google.com/bot.html)")
        ];
        var picker = new ComboBox
        {
            ItemsSource = presets.Select(pair => pair.Label).Prepend("Browser default").Append("Custom…").ToArray(),
            SelectedIndex = 0, MinWidth = 136
        };
        AutomationProperties.SetAutomationId(picker, "WebInspectorUserAgent");
        AutomationProperties.SetName(picker, "User agent");
        group.Children.Add(PreferenceRow("User agent", picker));
        var draft = new TextBox { MaxLength = 1024, IsUndoEnabled = false };
        SetEntry(draft, "WebInspectorUserAgentText", "Custom user agent");
        var apply = Design.Button("Apply", "Apply custom user agent", () => { });
        AutomationProperties.SetAutomationId(apply, "WebInspectorUserAgentApply");
        DockPanel.SetDock(apply, Dock.Right);
        var edit = new DockPanel { Children = { apply, draft }, Visibility = Visibility.Collapsed };
        group.Children.Add(edit);
        var feedback = Design.Text("", "Muted", 11.5);
        feedback.TextWrapping = TextWrapping.Wrap;
        group.Children.Add(feedback);
        var activeIndex = 0;
        picker.SelectionChanged += async (_, _) =>
        {
            if (!picker.IsEnabled) return;
            var index = picker.SelectedIndex;
            edit.Visibility = index > presets.Length ? Visibility.Visible : Visibility.Collapsed;
            if (index > presets.Length)
            {
                draft.Text = NetworkUserAgentOverride ?? "";
                feedback.Text = "Enter a user agent and choose Apply.";
                draft.Focus();
                return;
            }
            if (index >= 0) await Update(index, index == 0 ? null : presets[index - 1].Agent);
        };
        apply.Click += async (_, _) => await Update(presets.Length + 1, draft.Text);
        draft.PreviewKeyDown += async (_, args) =>
        {
            if (args.Key != Key.Enter) return;
            args.Handled = true;
            await Update(presets.Length + 1, draft.Text);
        };

        async Task Update(int index, string? value)
        {
            if (dead || !picker.IsEnabled || !Target.CanUseInspector || inspectedCore is not { } core) return;
            if (value != null && (string.IsNullOrWhiteSpace(value) || value.Length > 1024 ||
                value.Any(c => c is < ' ' or > '~')))
            {
                feedback.Text = "Use 1–1,024 printable ASCII characters on one line.";
                return;
            }
            picker.IsEnabled = edit.IsEnabled = false;
            var previous = NetworkUserAgentOverride;
            NetworkUserAgentOverride = value?.Trim();
            agentTouched = true;
            var applied = await Target.ApplyNetworkUserAgent(core);
            if (dead) return;
            if (applied) activeIndex = index;
            else
            {
                NetworkUserAgentOverride = previous;
                picker.SelectedIndex = activeIndex;
                edit.Visibility = activeIndex > presets.Length ? Visibility.Visible : Visibility.Collapsed;
            }
            feedback.Text = applied ? "Reload to use this user agent for the whole page." : "User agent override unavailable.";
            picker.IsEnabled = edit.IsEnabled = true;
        }
    }

    private void BuildConditionFormats(StackPanel group)
    {
        var defaults = Design.Tick("Use browser default encodings", true);
        defaults.Margin = new Thickness(0, 8, 0, 2);
        AutomationProperties.SetAutomationId(defaults, "WebInspectorDefaultEncodings");
        group.Children.Add(defaults);
        var encodings = new WrapPanel { Visibility = Visibility.Collapsed };
        group.Children.Add(encodings);
        var feedback = Design.Text("", "Muted", 11.5);
        feedback.TextWrapping = TextWrapping.Wrap;
        group.Children.Add(feedback);
        foreach (var name in new[] { "deflate", "gzip", "br", "zstd" })
        {
            var option = Design.Tick(name, true);
            option.Margin = new Thickness(0, 2, 12, 2);
            option.Tag = name;
            AutomationProperties.SetAutomationId(option, "WebInspectorEncoding" + name);
            option.Click += (_, _) => UpdateEncoding();
            encodings.Children.Add(option);
        }
        defaults.Click += (_, _) => UpdateEncoding();
        void UpdateEncoding()
        {
            if (dead || inspectedCore is not { } core) return;
            var custom = defaults.IsChecked != true;
            encodings.Visibility = custom ? Visibility.Visible : Visibility.Collapsed;
            var names = encodings.Children.OfType<CheckBox>().Where(box => box.IsChecked == true).Select(box => (string)box.Tag);
            var header = string.Join(", ", names);
            try
            {
                if (custom && requestedEncoding == null) core.WebResourceRequested += ApplyRequestedEncoding;
                if (!custom && requestedEncoding != null) core.WebResourceRequested -= ApplyRequestedEncoding;
                requestedEncoding = custom ? header.Length == 0 ? "identity" : header : null;
                feedback.Text = custom ? "Clear all encodings to request uncompressed content." : "";
            }
            catch (Exception error) when (InspectorProtocol.Unavailable(error))
            {
                defaults.IsChecked = requestedEncoding == null;
                feedback.Text = "Content encoding overrides are unavailable.";
            }
        }

        var images = new WrapPanel();
        group.Children.Add(images);
        foreach (var (name, type) in new[] { ("AVIF", "avif"), ("JPEG XL", "jxl"), ("WebP", "webp") })
        {
            var option = Design.Tick("Disable " + name, false);
            option.Margin = new Thickness(0, 4, 12, 0);
            option.Tag = type;
            AutomationProperties.SetAutomationId(option, "WebInspectorDisableImage" + type);
            images.Children.Add(option);
            option.Click += async (_, _) =>
            {
                if (dead || inspectedCore is not { } core) return;
                images.IsEnabled = false;
                imageTypesTouched = true;
                var imageTypes = images.Children.OfType<CheckBox>().Where(box => box.IsChecked == true)
                    .Select(box => (string)box.Tag).ToArray();
                if (!await Target.ApplyInspectorProtocolSetting(this, core, "Emulation.setDisabledImageTypes", new { imageTypes }))
                {
                    option.IsChecked = option.IsChecked != true;
                    feedback.Text = "This image format override is unavailable.";
                }
                images.IsEnabled = true;
            };
        }
    }

    private void ApplyRequestedEncoding(object? sender, CoreWebView2WebResourceRequestedEventArgs args)
    {
        // Tracking already registers HTTP(S) filters. Avoid affecting shared
        // workers and non-web requests belonging to the same controller.
        if (dead || requestedEncoding == null) return;
        try
        {
            if (args.RequestedSourceKind != CoreWebView2WebResourceRequestSourceKinds.Document) return;
            var request = args.Request;
            if (Uri.TryCreate(request.Uri, UriKind.Absolute, out var address) && address.Scheme is "http" or "https")
                request.Headers.SetHeader("Accept-Encoding", requestedEncoding);
        }
        catch (Exception error) when (InspectorProtocol.Unavailable(error)) { }
    }

    private void CloseConditions()
    {
        if (inspectedCore is not { } core) return;
        if (requestedEncoding != null)
        {
            requestedEncoding = null;
            try { core.WebResourceRequested -= ApplyRequestedEncoding; }
            catch (Exception error) when (InspectorProtocol.Unavailable(error)) { }
        }
        if (imageTypesTouched)
            _ = Target.ApplyInspectorProtocolSetting(this, core, "Emulation.setDisabledImageTypes",
                new { imageTypes = Array.Empty<string>() }, closing: true);
        if (agentTouched)
        {
            NetworkUserAgentOverride = null;
            _ = Target.ApplyNetworkUserAgent(core);
        }
        if (conditionRevision != 0)
            _ = Target.ApplyNetworkPreset(this, core, InspectorNetworkPreset.Unrestricted, closing: true);
    }
}
