using System.Globalization;
using System.Text.Json;
using System.Windows.Automation;
using Microsoft.Web.WebView2.Core;

namespace Search.Windows;

internal sealed partial class BrowserWindow
{
    private DeveloperLiteSession? dockedDeveloperLite;
    private LiteDeviceBar? dockedDeviceToolbar;

    private TabPage? DeveloperLiteTarget => !PrivateWindow && Active?.Private == false &&
        WebInspectorTarget is { SupportsDeveloperLite: true } target ? target : null;

    internal bool CanUseDeveloperLite => DeveloperLiteTarget is not null;
    internal bool DeveloperLiteTargets(TabPage target) => DeveloperLiteTarget == target;

    internal void ToggleDeviceToolbar()
    {
        if (DeveloperLiteTarget is not { } target || OpenWebInspector(target) is null ||
            target.OpenDeveloperLite() is not { } session) return;
        session.ToggleDevice();
        ArrangeDeveloperLite();
    }

    internal void ShowLighthouse()
    {
        if (DeveloperLiteTarget is { } target)
            OpenWebInspector(target, InspectorTool.Lighthouse)?.FocusTool();
    }

    internal void ArrangeDeveloperLite()
    {
        var next = DeveloperLiteTarget?.DeveloperLite;
        if (dockedDeveloperLite != next)
        {
            dockedDeveloperLite?.Attach(false);
            dockedDeveloperLite = next;
            next?.Attach(true);
        }
        var toolbar = next?.Toolbar;
        if (dockedDeviceToolbar is { } previous && previous != toolbar) cardBody.Children.Remove(previous);
        dockedDeviceToolbar = toolbar;
        if (toolbar is not null && !cardBody.Children.Contains(toolbar))
        {
            DockPanel.SetDock(toolbar, Dock.Top);
            cardBody.Children.Insert(cardBody.Children.Count - 1, toolbar);
        }
    }

    internal void RefreshDeveloperLite()
    {
        if (Prefs.EnableDeveloperTools && Prefs.DeveloperToolsLite) return;
        foreach (var target in web.Values.Concat(peekStacks.Values.SelectMany(stack => stack)))
        {
            target.ReleaseDeveloperLite();
            target.Inspector?.UpdateLiteAvailability();
        }
    }

    internal void ForgetDeveloperLite(DeveloperLiteSession session)
    {
        if (dockedDeveloperLite == session) ArrangeDeveloperLite();
    }
}

internal sealed partial class TabPage
{
    private Task developerLiteReset = Task.CompletedTask;
    internal DeveloperLiteSession? DeveloperLite { get; private set; }
    internal bool SupportsDeveloperLite => app.Prefs.EnableDeveloperTools && app.Prefs.DeveloperToolsLite &&
        !disposed && !Tab.Private &&
        Core is { IsSuspended: false, Profile.IsInPrivateModeEnabled: false } &&
        Source is { Scheme: "http" or "https" };

    internal bool IsDeveloperLiteTarget => owner.DeveloperLiteTargets(this);
    internal FrameworkElement DeveloperLiteSurface => container;
    internal DeveloperLiteSession? OpenDeveloperLite()
    {
        if (Inspector is null || !IsDeveloperLiteTarget || Core is not { } core) return null;
        if (DeveloperLite is null)
        {
            DeveloperLite = new(this, core, developerLiteReset, owner.ToggleDeviceToolbar);
            owner.ArrangeDeveloperLite();
        }
        return DeveloperLite;
    }

    internal void ReleaseDeveloperLite()
    {
        if (DeveloperLite is not { } session) return;
        DeveloperLite = null;
        owner.ForgetDeveloperLite(session);
        session.Dispose();
        developerLiteReset = session.PreviewIdle;
    }

    internal void SizeDeveloperLiteViewport(LiteEmulation? device, double scale)
    {
        if (device is null)
        {
            control.ClearValue(FrameworkElement.WidthProperty);
            control.ClearValue(FrameworkElement.HeightProperty);
            control.ClearValue(FrameworkElement.HorizontalAlignmentProperty);
            control.ClearValue(FrameworkElement.VerticalAlignmentProperty);
            return;
        }
        var (width, height) = device.Viewport;
        control.Width = Math.Max(1, width * scale);
        control.Height = Math.Max(1, height * scale);
        control.HorizontalAlignment = HorizontalAlignment.Center;
        control.VerticalAlignment = VerticalAlignment.Center;
    }
}

internal sealed class DeveloperLiteSession : IDisposable
{
    private sealed record Preview(LiteEmulation Device, double Scale, bool Resize = true);

    private readonly CoreWebView2 core;
    private readonly Task previousReset;
    private readonly Action toggleDevice;
    private readonly HashSet<string> unavailableOptions = new(StringComparer.Ordinal);
    private LiteEmulation device = new();
    private LiteEmulation? desktopRendering;
    internal LiteEmulation RenderingState => Toolbar != null ? device : desktopRendering ?? new(MobileTouch: false);
    private Preview? requested, applied;
    internal string? PreviewUserAgent => requested?.Device.Device?.UserAgent;
    private bool attached, applying, disposed;
    private long auditVersion;
    private const string AuditReady = "Run local checks on the current document.";

    internal TabPage Target { get; }
    internal Task PreviewIdle { get; private set; }
    internal LiteDeviceBar? Toolbar { get; private set; }
    private LiteAuditPanel? audit;

    internal DeveloperLiteSession(TabPage target, CoreWebView2 core, Task previousReset, Action toggleDevice)
    {
        Target = target;
        this.core = core;
        this.previousReset = previousReset;
        PreviewIdle = previousReset;
        this.toggleDevice = toggleDevice;
        target.DeveloperLiteSurface.SizeChanged += Resize;
        core.NavigationStarting += NavigationStarting;
        core.SourceChanged += SourceChanged;
    }

    internal void ToggleDevice()
    {
        desktopRendering = null;
        Toolbar = Toolbar is null ? new LiteDeviceBar(device, ChangeDevice, toggleDevice) : null;
        UpdatePreview();
        Target.Inspector?.RefreshRenderingChoices();
    }

    // The command menu can emulate media features on a normal desktop page.
    // Share the toolbar's protocol queue without changing viewport or touch input.
    internal void RenderAs(Func<LiteEmulation, LiteEmulation> change)
    {
        if (disposed || !Target.IsDeveloperLiteTarget) return;
        if (Toolbar == null)
            desktopRendering = change(desktopRendering ?? new LiteEmulation(MobileTouch: false));
        ChangeDevice(change(device));
    }

    internal LiteAuditPanel OpenAudit() => audit ??= new LiteAuditPanel(RunAudit);

    internal void Attach(bool value)
    {
        if (attached != value && !value) CancelRunningAudit();
        attached = value;
        UpdatePreview();
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        Target.DeveloperLiteSurface.SizeChanged -= Resize;
        core.NavigationStarting -= NavigationStarting;
        core.SourceChanged -= SourceChanged;
        Attach(false);
        Toolbar = null;
        audit = null;
    }

    private void Resize(object sender, SizeChangedEventArgs args) => UpdatePreview();

    internal Task SetRecorderViewport(int width, int height)
    {
        if (Toolbar is not null && attached && !disposed)
            ChangeDevice(device with { Device = null, Width = width, Height = height, Landscape = false });
        return PreviewIdle;
    }

    private void ChangeDevice(LiteEmulation value)
    {
        device = value;
        Toolbar?.Present(value);
        UpdatePreview();
        Target.Inspector?.RefreshRenderingChoices();
    }

    private void NavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs args) => ResetReport();

    private void SourceChanged(object? sender, CoreWebView2SourceChangedEventArgs args)
    {
        if (disposed) return;
        ResetReport();
        UpdatePreview();
    }

    private void ResetReport()
    {
        auditVersion++;
        audit?.ResetReport();
    }

    private void CancelRunningAudit()
    {
        auditVersion++;
        if (audit?.Running == true) audit.End(AuditReady);
    }

    private void UpdatePreview()
    {
        Preview? next = null;
        if (attached && !disposed && Toolbar is not null && Target.IsDeveloperLiteTarget)
        {
            var surface = Target.DeveloperLiteSurface;
            var scale = device.Fit(Math.Max(1, surface.ActualWidth - 16), Math.Max(1, surface.ActualHeight - 16));
            next = new(device, scale);
        }
        else if (attached && !disposed && desktopRendering != null && Target.IsDeveloperLiteTarget)
            next = new(desktopRendering, 1, Resize: false);
        if (next == requested) return;
        requested = next;
        Target.SizeDeveloperLiteViewport(next is { Resize: true } ? next.Device : null, next?.Scale ?? 1);
        if (!applying) PreviewIdle = ApplyPreview();
    }

    private async Task ApplyPreview()
    {
        applying = true;
        try
        {
            await previousReset;
            while (requested != applied)
            {
                var previous = applied;
                var next = requested;
                applied = next;
                var before = previous?.Device;
                var after = next?.Device;
                async Task Command(string name, object? arguments = null)
                {
                    if (next is not null && disposed) return;
                    try
                    {
                        await Call(name, arguments);
                        unavailableOptions.Remove(name);
                    }
                    catch (Exception error) when (InspectorProtocol.Unavailable(error) || error is OperationCanceledException)
                    {
                        unavailableOptions.Add(name);
                    }
                }

                if (next is { Resize: true, Device: var current } && (previous?.Resize != true || previous.Scale != next.Scale ||
                    before?.Viewport != current.Viewport || before?.EffectivePixelRatio != current.EffectivePixelRatio ||
                    before?.MobileTouch != current.MobileTouch || before?.Landscape != current.Landscape))
                {
                    var (width, height) = current.Viewport;
                    await Command("Emulation.setDeviceMetricsOverride", new
                    {
                        width, height, deviceScaleFactor = current.EffectivePixelRatio, mobile = current.MobileTouch,
                        scale = next.Scale, screenWidth = width, screenHeight = height,
                        screenOrientation = new { type = current.Landscape ? "landscapePrimary" : "portraitPrimary", angle = current.Landscape ? 90 : 0 }
                    });
                }
                else if (previous?.Resize == true && next?.Resize != true) await Command("Emulation.clearDeviceMetricsOverride");

                if ((before?.MobileTouch == true) != (after?.MobileTouch == true))
                {
                    var enabled = after?.MobileTouch == true;
                    await Command("Emulation.setTouchEmulationEnabled", new { enabled, maxTouchPoints = enabled ? 5 : 1 });
                    await Command("Emulation.setEmitTouchEventsForMouse", new { enabled, configuration = "mobile" });
                }
                if (before?.Device?.UserAgent != after?.Device?.UserAgent)
                {
                    const string method = "Emulation.setUserAgentOverride";
                    if (await Target.ApplyNetworkUserAgent(core)) unavailableOptions.Remove(method);
                    else unavailableOptions.Add(method);
                }

                if (before?.ColorScheme != after?.ColorScheme || before?.ReducedMotion != after?.ReducedMotion)
                {
                    var features = new List<object>();
                    if (after?.ColorScheme is LiteColorScheme.Light or LiteColorScheme.Dark)
                        features.Add(new { name = "prefers-color-scheme", value = after.ColorScheme == LiteColorScheme.Dark ? "dark" : "light" });
                    if (after?.ReducedMotion == true) features.Add(new { name = "prefers-reduced-motion", value = "reduce" });
                    await Command("Emulation.setEmulatedMedia", new { features });
                }
                if ((before?.AutoDark == true) != (after?.AutoDark == true))
                    await Command("Emulation.setAutoDarkModeOverride", after?.AutoDark == true ? new { enabled = true } : null);
                if ((before?.NoLocalFonts == true) != (after?.NoLocalFonts == true))
                    await Command("CSS.setLocalFontsEnabled", new { enabled = after?.NoLocalFonts != true });
                if ((before?.Vision ?? LiteVision.Default) != (after?.Vision ?? LiteVision.Default))
                    await Command("Emulation.setEmulatedVisionDeficiency", new
                    {
                        type = after?.Vision switch
                        {
                            LiteVision.Blurred => "blurredVision",
                            LiteVision.Protanopia => "protanopia",
                            LiteVision.Deuteranopia => "deuteranopia",
                            LiteVision.Tritanopia => "tritanopia",
                            LiteVision.Achromatopsia => "achromatopsia",
                            _ => "none"
                        }
                    });
                if (before?.Location != after?.Location)
                {
                    if (after?.Location is not { } location) await Command("Emulation.clearGeolocationOverride");
                    else await Command("Emulation.setGeolocationOverride", location.Latitude is { } latitude &&
                        location.Longitude is { } longitude ? new { latitude, longitude, accuracy = 150 } : null);
                }
                if (before?.Orientation != after?.Orientation)
                {
                    if (after?.Orientation is not { } orientation) await Command("DeviceOrientation.clearDeviceOrientationOverride");
                    else await Command("DeviceOrientation.setDeviceOrientationOverride",
                        new { alpha = orientation.Alpha, beta = orientation.Beta, gamma = orientation.Gamma });
                }
                if (next is null) unavailableOptions.Clear();
                if (requested == next) Toolbar?.PreviewStatus(next?.Scale ?? 1, unavailableOptions.Count > 0);
            }
        }
        finally { applying = false; }
    }

    private async Task RunAudit(IReadOnlySet<LiteAuditCategory> categories)
    {
        if (audit is not { } panel || !Target.IsDeveloperLiteTarget || categories.Count == 0) return;
        if (Target.Loading) { panel.End("Wait for the page to finish loading."); return; }
        var version = ++auditVersion;
        panel.Begin();
        bool Current() => version == auditVersion && audit == panel && Target.IsDeveloperLiteTarget;
        try
        {
            await PreviewIdle.WaitAsync(TimeSpan.FromSeconds(4));
            if (!Current()) return;
            var mobile = applied?.Device.MobileTouch == true;
            var tree = await Call("Page.getFrameTree").WaitAsync(TimeSpan.FromSeconds(4));
            if (!Current()) return;
            var frame = tree.GetProperty("frameTree").GetProperty("frame").GetProperty("id").GetString();
            var world = await Call("Page.createIsolatedWorld", new { frameId = frame, worldName = "Search Developer Lite" })
                .WaitAsync(TimeSpan.FromSeconds(4));
            if (!Current()) return;
            var value = await Call("Runtime.evaluate", new
            {
                expression = LiteLighthouseScript.Collect,
                contextId = world.GetProperty("executionContextId").GetInt32(),
                awaitPromise = true, returnByValue = true, silent = true
            }).WaitAsync(TimeSpan.FromSeconds(4));
            if (!Current()) return;
            var result = !value.TryGetProperty("exceptionDetails", out _) &&
                value.GetProperty("result").TryGetProperty("value", out var data)
                ? LiteLighthouse.Read(data, categories, mobile) : null;
            if (result is null) panel.End("Local checks could not read this document.");
            else panel.ShowReport(result);
        }
        catch (Exception error) when (InspectorProtocol.Unavailable(error) || error is TimeoutException or OperationCanceledException)
        {
            if (Current()) panel.End("Local checks could not read this document.");
        }
    }

    private Task<JsonElement> Call(string method, object? arguments = null) => InspectorProtocol.Call(core, method, arguments);
}

internal sealed class LiteDeviceBar : Border
{
    private readonly TextBox width = Dimension("Viewport width", "DeviceWidth");
    private readonly TextBox height = Dimension("Viewport height", "DeviceHeight");
    private readonly TextBox ratio = Dimension("Device pixel ratio", "DevicePixelRatio");
    private readonly ComboBox presets = new() { MinWidth = 120, MaxWidth = 170 };
    private readonly CheckBox touch = Design.Tick("Mobile touch", false);
    private readonly TextBlock preview = Design.Text("");
    private readonly Action<LiteEmulation> change;
    private LiteEmulation state;
    private bool presenting;

    internal LiteDeviceBar(LiteEmulation initial, Action<LiteEmulation> apply, Action close)
    {
        state = initial;
        change = apply;
        AutomationProperties.SetAutomationId(this, "DeviceToolbar");
        AutomationProperties.SetName(this, "Device Toolbar");
        Padding = new Thickness(8, 4, 8, 4);
        BorderThickness = new Thickness(0, 0, 0, 1);
        Design.Use(this, BackgroundProperty, "Ground");
        Design.Use(this, BorderBrushProperty, "Hairline");

        var bar = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };
        Child = bar;
        presets.ItemsSource = new[] { "Responsive" }.Concat(LiteDevice.Presets.Select(device => device.Name));
        SearchPicker.Apply(presets);
        AutomationProperties.SetName(presets, "Device preset");
        AutomationProperties.SetAutomationId(presets, "DevicePreset");
        presets.SelectionChanged += (_, _) =>
        {
            if (presenting || presets.SelectedIndex < 0) return;
            var device = presets.SelectedIndex == 0 ? null : LiteDevice.Presets[presets.SelectedIndex - 1];
            change(state with { Device = device, MobileTouch = device is not null || state.MobileTouch });
        };
        Add(presets);
        CommitOnEdit(width);
        CommitOnEdit(height);
        CommitOnEdit(ratio);
        Add(width);
        Add(Design.Text("×"));
        Add(height);
        Add(Design.Text("DPR"));
        Add(ratio);

        var rotate = Design.Button("Rotate", "Rotate viewport", () => change(state with { Landscape = !state.Landscape }));
        AutomationProperties.SetAutomationId(rotate, "DeviceRotate");
        Add(rotate);
        touch.Checked += (_, _) => { if (!presenting) change(state with { MobileTouch = true }); };
        touch.Unchecked += (_, _) => { if (!presenting) change(state with { MobileTouch = false }); };
        Add(touch);
        Add(Menu("Rendering", Rendering));
        Add(Menu("Sensors", Sensors));
        Add(preview);
        Add(Design.Button("Close", "Close Device Toolbar", close));
        Present(initial);

        void Add(FrameworkElement element)
        {
            element.Margin = new Thickness(2, 1, 2, 1);
            element.VerticalAlignment = VerticalAlignment.Center;
            bar.Children.Add(element);
        }
    }

    internal void Present(LiteEmulation value)
    {
        presenting = true;
        state = value;
        presets.SelectedItem = value.Device?.Name ?? "Responsive";
        var (w, h) = value.Viewport;
        width.Text = w.ToString(CultureInfo.CurrentCulture);
        height.Text = h.ToString(CultureInfo.CurrentCulture);
        ratio.Text = value.EffectivePixelRatio.ToString("0.###", CultureInfo.CurrentCulture);
        width.IsReadOnly = height.IsReadOnly = ratio.IsReadOnly = value.Device is not null;
        touch.IsChecked = value.MobileTouch;
        presenting = false;
    }

    internal void PreviewStatus(double scale, bool failed) =>
        preview.Text = failed ? "Some overrides are unavailable" : $"Preview {scale:P0}";

    private static TextBox Dimension(string name, string id)
    {
        var field = Design.Entry(name);
        field.Width = 58;
        field.MaxLength = 6;
        AutomationProperties.SetAutomationId(field, id);
        return field;
    }

    private void CommitOnEdit(TextBox field)
    {
        field.LostKeyboardFocus += (_, _) => Commit();
        field.KeyDown += (_, args) =>
        {
            if (args.Key != Key.Enter) return;
            Commit();
            args.Handled = true;
        };
    }

    private void Commit()
    {
        if (presenting || state.Device is not null) return;
        var (oldWidth, oldHeight) = state.Viewport;
        var w = int.TryParse(width.Text, out var parsedWidth) ? LiteEmulation.ClampSize(parsedWidth) : oldWidth;
        var h = int.TryParse(height.Text, out var parsedHeight) ? LiteEmulation.ClampSize(parsedHeight) : oldHeight;
        var dpr = double.TryParse(ratio.Text, NumberStyles.Float, CultureInfo.CurrentCulture, out var parsedRatio) &&
            double.IsFinite(parsedRatio) ? Math.Clamp(parsedRatio, 1, 4) : state.EffectivePixelRatio;
        change(state with { Width = state.Landscape ? h : w, Height = state.Landscape ? w : h, PixelRatio = dpr });
    }

    private static Button Menu(string title, Func<ContextMenu> build)
    {
        Button? button = null;
        button = Design.Button(title, title, () =>
        {
            if (button is null) return;
            var menu = build();
            button.ContextMenu = menu;
            Design.ShowMenu(button, menu);
        });
        return button;
    }

    private ContextMenu Rendering()
    {
        var menu = new ContextMenu();
        foreach (var scheme in Enum.GetValues<LiteColorScheme>())
            Item(menu, scheme == LiteColorScheme.Default ? "Default color scheme" : $"Prefer {scheme.ToString().ToLowerInvariant()} colors",
                state.ColorScheme == scheme, () => change(state with { ColorScheme = scheme }));
        menu.Items.Add(new Separator());
        Item(menu, "Prefer reduced motion", state.ReducedMotion, () => change(state with { ReducedMotion = !state.ReducedMotion }));
        Item(menu, "Auto dark mode", state.AutoDark, () => change(state with { AutoDark = !state.AutoDark }));
        Item(menu, "Disable local fonts", state.NoLocalFonts, () => change(state with { NoLocalFonts = !state.NoLocalFonts }));
        menu.Items.Add(new Separator());
        foreach (var vision in Enum.GetValues<LiteVision>())
            Item(menu, vision switch { LiteVision.Default => "Default vision", LiteVision.Blurred => "Blurred vision", _ => vision.ToString() },
                state.Vision == vision, () => change(state with { Vision = vision }));
        return menu;
    }

    private ContextMenu Sensors()
    {
        var menu = new ContextMenu();
        var location = new MenuItem { Header = "Location" };
        menu.Items.Add(location);
        Item(location, "Default location", state.Location is null, () => change(state with { Location = null }));
        foreach (var preset in LiteLocation.Presets)
            Item(location, preset.Name, state.Location == preset, () => change(state with { Location = preset }));

        var orientation = new MenuItem { Header = "Orientation" };
        menu.Items.Add(orientation);
        Item(orientation, "Default orientation", state.Orientation is null, () => change(state with { Orientation = null }));
        foreach (var preset in LiteOrientation.Presets)
            Item(orientation, preset.Name, state.Orientation == preset, () => change(state with { Orientation = preset }));
        return menu;
    }

    private static void Item(ItemsControl parent, string title, bool selected, Action action)
    {
        var item = new MenuItem { Header = title, IsCheckable = true, IsChecked = selected };
        item.Click += (_, _) => action();
        parent.Items.Add(item);
    }
}

internal sealed class LiteAuditPanel : Border
{
    private readonly Dictionary<LiteAuditCategory, CheckBox> categories = new();
    private readonly StackPanel checks = new();
    private readonly TextBlock status = Design.Text("Run local checks on the current document.");
    private readonly Button run;
    internal bool Running { get; private set; }
    internal LiteAuditReport? Report { get; private set; }

    internal LiteAuditPanel(Func<IReadOnlySet<LiteAuditCategory>, Task> start)
    {
        AutomationProperties.SetAutomationId(this, "LighthousePanel");
        AutomationProperties.SetName(this, "Lighthouse");
        Design.Use(this, BackgroundProperty, "Ground");
        var content = new DockPanel { Margin = new Thickness(10, 5, 10, 6) };
        Child = content;

        var actions = new WrapPanel();
        DockPanel.SetDock(actions, Dock.Top);
        content.Children.Add(actions);
        run = Design.Button("Run checks", "Run local Lighthouse checks", () => _ = start(
            categories.Where(item => item.Value.IsChecked == true).Select(item => item.Key).ToHashSet()));
        AutomationProperties.SetAutomationId(run, "LighthouseRun");
        actions.Children.Add(run);

        foreach (var category in Enum.GetValues<LiteAuditCategory>())
        {
            var choice = Design.Tick(new LiteAuditSection(category, null, []).Title, true);
            choice.Margin = new Thickness(4, 3, 5, 3);
            choice.Checked += (_, _) => UpdateRunButton();
            choice.Unchecked += (_, _) => UpdateRunButton();
            categories.Add(category, choice);
            actions.Children.Add(choice);
        }

        status.Margin = new Thickness(0, 5, 0, 4);
        status.TextWrapping = TextWrapping.Wrap;
        DockPanel.SetDock(status, Dock.Top);
        content.Children.Add(status);
        content.Children.Add(new ScrollViewer { Content = checks, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
    }

    internal void FocusRun() => run.Focus();

    internal void Begin()
    {
        Running = true;
        UpdateRunButton();
        Report = null;
        checks.Children.Clear();
        status.Text = "Checking the current document…";
    }

    internal void End(string message)
    {
        Running = false;
        UpdateRunButton();
        status.Text = message;
    }

    internal void ResetReport()
    {
        Report = null;
        checks.Children.Clear();
        End("Run local checks on the current document.");
    }

    internal void ShowReport(LiteAuditReport report)
    {
        Report = report;
        End(report.ElementLimitReached
            ? "Local snapshot of the first 12,000 elements and available load timings."
            : "Local snapshot with available load timings.");
        checks.Children.Clear();
        foreach (var section in report.Sections)
        {
            var score = section.Score is { } value ? $"{value * 100:F0}/100" : "Unavailable";
            var group = new Expander
            {
                Header = $"{section.Title} · {score}", IsExpanded = true,
                Content = new StackPanel { Margin = new Thickness(18, 2, 0, 7) }
            };
            Design.Use(group, Control.ForegroundProperty, "Ink");
            var rows = (StackPanel)group.Content;
            foreach (var check in section.Checks)
            {
                var result = check.Display ?? (check.Score switch { 1 => "Pass", 0 => "Fail", _ => "Unavailable" });
                var line = Design.Text($"{check.Title} · {result}");
                line.TextWrapping = TextWrapping.Wrap;
                rows.Children.Add(line);
                if (check.Score is < .9)
                {
                    var guidance = Design.Text(check.Guidance);
                    guidance.TextWrapping = TextWrapping.Wrap;
                    rows.Children.Add(guidance);
                }
            }
            checks.Children.Add(group);
        }
    }

    private void UpdateRunButton() => run.IsEnabled = !Running && categories.Values.Any(choice => choice.IsChecked == true);
}
