using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows.Automation;
using System.Windows.Controls.Primitives;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace Search.Windows;

internal sealed partial class BrowserWindow
{
    private ExtensionView? extensionPopup;
    internal ExtensionView? ExtensionWindow { get; private set; }
    private bool openingExtensionWindow;
    private ExtensionView? extensionPanel;
    private double? extensionPanelDragWidth;
    internal ExtensionView? OpenExtensionPopup => extensionPopup;
    internal ExtensionView? OpenExtensionPanel => extensionPanel;

    // Sample already-running MV3 workers on demand. A persistent debugger
    // would prevent normal worker eviction. Never start a worker for a badge.
    private Task readingWorkerActions = Task.CompletedTask;
    private long nextWorkerHover;

    private void RefreshHoveredWorker(string id)
    {
        var now = Environment.TickCount64;
        if (!readingWorkerActions.IsCompleted || now < nextWorkerHover) return;
        nextWorkerHover = now + 1500;
        _ = RefreshWorkerActions([id]);
    }

    private Task RefreshWorkerActions(string[]? ids = null, Func<bool>? pressed = null)
    {
        if (!readingWorkerActions.IsCompleted) return readingWorkerActions;
        return readingWorkerActions = ReadWorkerActions(ids, pressed);
    }

    private async Task ReadWorkerActions(string[]? ids, Func<bool>? pressed)
    {
        if (!ExtensionButtonsVisible || app.IsExiting) return;
        var catalog = CurrentExtensions;
        var store = CurrentSignInStore;
        var tab = Active;
        var target = ActionTarget;
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        bool Current() => !lifetime.IsCancellationRequested && ExtensionButtonsVisible && !app.IsExiting && CurrentSignInStore == store &&
            CurrentExtensions == catalog && Active == tab && ActionTarget == target && pressed?.Invoke() != false;
        bool Closed(string id) => extensionPopup?.Id != id && extensionPanel?.Id != id && ExtensionWindow?.Id != id;
        var candidates = catalog.ExtensionPages.Where(pair => (ids == null || ids.Contains(pair.Key)) && Closed(pair.Key) &&
            pair.Value.Enabled && pair.Value.BackgroundWorker != null && (pair.Value.HasAction || pair.Value.Panel != null))
            .ToDictionary(pair => pair.Key, pair => pair.Value);
        if (candidates.Count == 0) return;
        try
        {
            var timeout = TimeSpan.FromSeconds(2);
            var core = target ?? await StoreCoreAsync(store).WaitAsync(timeout);
            if (!Current() || core.Profile.IsInPrivateModeEnabled ||
                !core.Profile.ProfileName.Equals(store, StringComparison.OrdinalIgnoreCase)) return;
            // Only a deliberate press may wake a dormant worker. It may
            // register a popup or side panel absent from its manifest.
            if (pressed != null && ids is [var only] && candidates.TryGetValue(only, out var selected))
            {
                var installed = await core.Profile.GetBrowserExtensionsAsync().WaitAsync(timeout);
                if (!Current() || !installed.Any(item => item.Id == only && item.IsEnabled)) return;
                if (ExtensionEntry.Page(only, selected.BackgroundWorker) != null &&
                    workerRestarts.GetOrCreateValue(selected).CanWake)
                    await StartExtensionWorker(core, only, Current, timeout, lifetime.Token);
                if (!Current()) return;
            }
            using var page = JsonDocument.Parse(await core.CallDevToolsProtocolMethodAsync("Target.getTargetInfo", "{}").WaitAsync(timeout));
            var browser = page.RootElement.GetProperty("targetInfo").GetProperty("browserContextId").GetString();
            if (string.IsNullOrEmpty(browser)) return;
            // A just-installed worker can appear in getTargets before it has a
            // renderer or chrome.action bindings. Re-discover that target only
            // for a pending first press. Never wake it twice or keep it attached.
            var fresh = pressed != null && ids is [var first] && candidates.TryGetValue(first, out var itemToRead)
                && itemToRead.LiveAction == null ? itemToRead : null;
            for (var attempt = 0; Current(); attempt++)
            {
                using var targets = JsonDocument.Parse(await core.CallDevToolsProtocolMethodAsync("Target.getTargets",
                    """{"filter":[{"type":"service_worker"}]}""").WaitAsync(timeout, lifetime.Token));
                var pending = new List<Task>();
                var seen = new HashSet<string>();
                foreach (var item in targets.RootElement.GetProperty("targetInfos").EnumerateArray())
                {
                    if (item.GetProperty("type").GetString() != "service_worker" ||
                        !item.TryGetProperty("browserContextId", out var scope) || scope.GetString() != browser ||
                        !Uri.TryCreate(item.GetProperty("url").GetString(), UriKind.Absolute, out var script) ||
                        script.Scheme != "chrome-extension" || !candidates.TryGetValue(script.Host, out var entry) ||
                        ExtensionEntry.Page(script.Host, entry.BackgroundWorker)?.AbsoluteUri != script.AbsoluteUri ||
                        item.GetProperty("targetId").GetString() is not { Length: > 0 } targetId || !seen.Add(script.Host)) continue;
                    var id = script.Host;
                    bool Eligible() => Current() && Closed(id) && entry.Enabled &&
                        ReferenceEquals(catalog.ExtensionPages.GetValueOrDefault(id), entry);
                    if (Eligible()) pending.Add(ReadWorker(targetId, id, entry, Eligible));
                    if (pending.Count == 8) break;
                }
                await Task.WhenAll(pending).WaitAsync(lifetime.Token);
                if (fresh == null || fresh.LiveAction != null || attempt >= 3 || !Current()) break;
                await Task.Delay(35 << attempt, lifetime.Token);
            }

            async Task ReadWorker(string targetId, string id, ExtensionEntry entry, Func<bool> eligible)
            {
                string? session = null;
                try
                {
                    // Await attachment itself so a late session is always released.
                    using var reply = JsonDocument.Parse(await core.CallDevToolsProtocolMethodAsync("Target.attachToTarget",
                        JsonSerializer.Serialize(new { targetId, flatten = true })));
                    session = reply.RootElement.GetProperty("sessionId").GetString();
                    if (session != null && eligible())
                        await ExtensionView.ReadAction(this, store, id, entry, core, target, eligible, session);
                }
                finally
                {
                    if (session != null) await core.CallDevToolsProtocolMethodAsync("Target.detachFromTarget",
                        JsonSerializer.Serialize(new { sessionId = session })).WaitAsync(timeout);
                }
            }
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or COMException or TimeoutException or
            NotImplementedException or ArgumentException or KeyNotFoundException or NotSupportedException or OperationCanceledException) { }
    }

    private static async Task<bool> StartExtensionWorker(CoreWebView2 core, string id, Func<bool> current,
        TimeSpan timeout, CancellationToken token)
    {
        if (!current()) return false;
        try
        {
            await core.CallDevToolsProtocolMethodAsync("ServiceWorker.enable", "{}").WaitAsync(timeout, token);
            if (!current()) return false;
            var args = JsonSerializer.Serialize(new { scopeURL = "chrome-extension://" + id + "/" });
            await core.CallDevToolsProtocolMethodAsync("ServiceWorker.startWorker", args).WaitAsync(timeout, token);
            return current();
        }
        catch (Exception error) when (error is COMException or InvalidOperationException or ArgumentException or TimeoutException)
        { return false; }
        finally
        {
            try { await core.CallDevToolsProtocolMethodAsync("ServiceWorker.disable", "{}").WaitAsync(timeout); }
            catch (Exception error) when (error is COMException or InvalidOperationException or ArgumentException or TimeoutException) { }
        }
    }

    private async Task RefreshAfterExtensionClose(string id, ExtensionEntry entry)
    {
        if (entry.BackgroundWorker == null) return;
        await Task.Delay(750);
        if (ExtensionButtonsVisible && ReferenceEquals(CurrentExtensions.ExtensionPages.GetValueOrDefault(id), entry))
            await RefreshWorkerActions([id]);
    }

    private void CloseExtensionPopup()
    {
        var current = extensionPopup;
        extensionPopup = null;
        current?.Dispose();
    }

    private void CloseExtensionPanel()
    {
        if (extensionPanel == null) return;
        var current = extensionPanel;
        extensionPanel = null;
        extensionPanelDragWidth = null;
        current.Dispose();
        accessory.Children.Clear();
        accessory.Visibility = Visibility.Visible;
        accessory.Width = 0;
    }

    private bool ExtensionPanelVisible => extensionPanel is { AppliesHere: true } && ExtensionButtonsVisible;

    private void UpdateExtensionPanel()
    {
        if (ExtensionWindow is { StillEnabled: false } window) window.Host?.Close();
        if (extensionPanel == null) return;
        if (!extensionPanel.StillEnabled) { CloseExtensionPanel(); return; }
        // A private tab has no access to the regular profile's extension UI.
        // Leave the regular controller in its own store until the user returns.
        accessory.Visibility = ExtensionPanelVisible ? Visibility.Visible : Visibility.Collapsed;
        SizeExtensionPanel();
    }

    private void SizeExtensionPanel()
    {
        if (extensionPanel != null)
            accessory.Width = ExtensionPanelVisible
                ? WebPanelSites.VisibleWidth(extensionPanelDragWidth ?? Prefs.SidePanelWidth, page.ActualWidth) : 0;
    }

    private Thumb ExtensionPanelGrip(ExtensionView view)
    {
        var grip = new Thumb
        {
            Width = 5, Margin = new Thickness(0, 7, 0, 7), HorizontalAlignment = HorizontalAlignment.Left,
            Cursor = Cursors.SizeWE, ToolTip = "Drag to resize. Double-click to reset."
        };
        AutomationProperties.SetName(grip, "Resize extension side panel");
        var surface = new FrameworkElementFactory(typeof(Border));
        surface.SetValue(Border.BackgroundProperty, Brushes.Transparent);
        grip.Template = new ControlTemplate(typeof(Thumb)) { VisualTree = surface };

        (double Width, double X)? start = null;
        double GripX() => grip.TranslatePoint(new Point(), page).X;
        grip.DragStarted += (_, _) =>
        {
            if (extensionPanel == view) start = (accessory.Width, GripX());
        };
        grip.DragDelta += (_, args) =>
        {
            if (extensionPanel != view || start is not { } from) return;
            // Thumb reports movement from the grab point in its own moving coordinate space.
            extensionPanelDragWidth = WebPanelSites.KeptWidth(from.Width - (GripX() + args.HorizontalChange - from.X));
            SizeExtensionPanel();
        };
        grip.DragCompleted += (_, args) =>
        {
            if (extensionPanel != view || start is not { } from) return;
            if (!args.Canceled && extensionPanelDragWidth is { } width && Math.Abs(accessory.Width - from.Width) >= 1)
                KeepWidth(width);
            start = null;
            extensionPanelDragWidth = null;
            SizeExtensionPanel();
        };
        grip.PreviewMouseDoubleClick += (_, args) =>
        {
            if (args.ChangedButton != MouseButton.Left || extensionPanel != view) return;
            args.Handled = true;
            start = null;
            extensionPanelDragWidth = null;
            KeepWidth(WebPanelSites.DefaultWidth);
            SizeExtensionPanel();
        };
        return grip;

        void KeepWidth(double width)
        {
            if (Prefs.SidePanelWidth == width) return;
            Prefs.SidePanelWidth = width;
            app.Dirty();
        }
    }

    // A native extension window is owned by this browser, never registered
    // as a browser window or added to the tab, pin, or restoration models.
    internal async Task ShowExtensionWindow(string id, ExtensionEntry entry, Uri address, ExtensionView? opener = null,
        CoreWebView2NewWindowRequestedEventArgs? request = null)
    {
        if (openingExtensionWindow || !ExtensionButtonsVisible || !ExtensionEntry.Owns(id, address) ||
            !ExtensionEntry.IsPageAddress(address) || !entry.Enabled ||
            !ReferenceEquals(CurrentExtensions.ExtensionPages.GetValueOrDefault(id), entry)) return;
        if (ExtensionWindow is { Host: { } existing } active)
        {
            if (request != null) return;
            if (active.StillEnabled && active.Address == address) { if (!app.IsTest) existing.Activate(); return; }
            existing.Close();
        }
        var tab = Active;
        var store = CurrentSignInStore;
        var target = ActionTarget;
        var library = CurrentExtensions;
        var origin = opener?.Control.CoreWebView2?.Source;
        bool Current() => ExtensionButtonsVisible && Active == tab && ActionTarget == target && CurrentSignInStore == store &&
            CurrentExtensions == library && entry.Enabled && ReferenceEquals(library.ExtensionPages.GetValueOrDefault(id), entry) &&
            (opener == null ? ActionFor(entry).Enabled && ExtensionEntry.Page(id, ActionFor(entry).Popup) == address :
                opener.StillEnabled && opener.AppliesHere && opener.Control.CoreWebView2?.Source == origin);
        CoreWebView2Deferral? hold = null;
        Window? host = null;
        openingExtensionWindow = true;
        try
        {
            hold = request?.GetDeferral();
            if (await BrowserProfile() is not { IsInPrivateModeEnabled: false } runtime || !Current() ||
                !(await runtime.GetBrowserExtensionsAsync()).Any(item => item.Id == id && item.IsEnabled) || !Current()) return;

            var screen = System.Windows.Forms.Screen.FromHandle(new System.Windows.Interop.WindowInteropHelper(this).Handle);
            var pixels = screen.WorkingArea;
            var scale = VisualTreeHelper.GetDpi(this);
            var area = new Rect(pixels.Left / scale.DpiScaleX, pixels.Top / scale.DpiScaleY,
                pixels.Width / scale.DpiScaleX, pixels.Height / scale.DpiScaleY);
            var desired = request?.WindowFeatures is { HasSize: true } features
                ? PopupSize.WindowSize(features.Width, features.Height, area.Width, area.Height) : null;
            var size = desired ?? PopupSize.WindowSize(entry.Size?.Width ?? 0, entry.Size?.Height ?? 0, area.Width, area.Height)
                ?? PopupSize.WindowSize(480, 600, area.Width, area.Height)!;
            var view = new ExtensionView(this, store, id, entry, address, false, tab, false);
            host = new Window
            {
                Owner = this, ShowInTaskbar = false, ShowActivated = false,
                Title = entry.Name + " · Extension", Content = view.Control,
                WindowStartupLocation = WindowStartupLocation.Manual,
                Width = size.Width, Height = size.Height,
                Left = area.Left + (area.Width - size.Width) / 2, Top = area.Top + (area.Height - size.Height) / 2
            };
            view.Host = host;
            ExtensionWindow = view;
            host.Closed += (_, _) =>
            {
                if (ExtensionWindow == view) ExtensionWindow = null;
                view.Host = null;
                view.Dispose();
            };
            host.Show();
            await view.Start(app.Runtime, navigate: request == null);
            if (ExtensionWindow != view) return;
            if (!Current() || !view.StillEnabled || view.Control.CoreWebView2 is not { } core) { host.Close(); return; }
            if (request != null) request.NewWindow = core;
            if (!app.IsTest) host.Activate();
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException or COMException or NotImplementedException)
        {
            if (host?.IsVisible == true) host.Close();
            if (!closed) Status("Could not open this extension window.");
        }
        finally
        {
            openingExtensionWindow = false;
            try { hold?.Complete(); }
            catch (Exception error) when (error is InvalidOperationException or COMException) { }
        }
    }

    internal void RefreshExtensionViews()
    {
        WebInspectorTarget?.Inspector?.RefreshExtensionPanels();
        UpdateExtensionPanel();
        if (extensionPopup is { } card && !card.StillEnabled) DismissOverlay();
        if (ActivePage is { } page) _ = page.RefreshStoreListing();
        DrawChrome();
    }

    internal async Task ShowExtension(string id, bool side, FrameworkElement? anchor = null, bool options = false,
        Func<bool>? stillHere = null)
    {
        if (!ExtensionButtonsVisible ||
            !CurrentExtensions.ExtensionPages.TryGetValue(id, out var entry) || !entry.Enabled) return;
        Uri? PageAddress()
        {
            var state = ActionFor(entry);
            return ExtensionEntry.Page(id, options ? entry.Options : side ? state.Panel : state.Enabled ? state.Popup : null);
        }
        if (PageAddress() is not { } address) return;
        var target = ActionTarget;
        var request = ++extensionRequest;
        var tab = Active;
        var profile = CurrentSignInStore;
        var before = overlay.Children.Cast<UIElement>().FirstOrDefault();
        ExtensionView? opening = null;
        bool StillHere() => request == extensionRequest && ExtensionButtonsVisible && CurrentSignInStore == profile && Active == tab &&
            overlay.Children.Cast<UIElement>().FirstOrDefault() == before && entry.Enabled &&
            ReferenceEquals(CurrentExtensions.ExtensionPages.GetValueOrDefault(id), entry) &&
            ActionTarget == target && PageAddress() == address &&
            stillHere?.Invoke() != false;
        try
        {
            if (await BrowserProfile() is not { IsInPrivateModeEnabled: false } runtime || !StillHere() ||
                !(await runtime.GetBrowserExtensionsAsync()).Any(item => item.Id == id && item.IsEnabled) ||
                !StillHere()) return;
            var wasOpen = extensionPopup?.Id == id && extensionPopup.Address == address;
            DismissOverlay();
            if (!side && wasOpen) return;
            if (side && extensionPanel?.Id == id && extensionPanel.Address == address && extensionPanel.AppliesHere)
            {
                CloseExtensionPanel();
                return;
            }
            var tabOnly = side && !options && ActionFor(entry).Panel != entry.DefaultAction.Panel;
            var view = opening = new ExtensionView(this, profile, id, entry, address, side, tab, tabOnly);
            if (side)
            {
                ClosePeek();
                CloseDownloadsPopup();
                CloseExtensionPanel();
                libraryPanel = null;
                var panel = SidePanel();
                var header = new DockPanel { Margin = new Thickness(9, 6, 8, 4) };
                var close = Design.Button("×", "Close extension panel", CloseExtensionPanel);
                DockPanel.SetDock(close, Dock.Right);
                header.Children.Add(close);
                if (ExtensionImage(CurrentExtensions, id, entry, 14, actionArtwork: false) is { } icon)
                {
                    icon.Margin = new Thickness(0, 0, 8, 0);
                    DockPanel.SetDock(icon, Dock.Left);
                    header.Children.Add(icon);
                }
                header.Children.Add(Design.Text(entry.Name, "Ink", 14));
                DockPanel.SetDock(header, Dock.Top);
                panel.Children.Add(header);
                panel.Children.Add(view.Control);
                ShowAccessory(panel);
                extensionPanel = view;
                accessory.Children.Add(ExtensionPanelGrip(view));
                SizeExtensionPanel();
            }
            else
            {
                var size = (entry.Size == null ? null : PopupSize.Bounded(entry.Size.Width, entry.Size.Height)) ?? new PopupSize(360, 240);
                var stub = new Border { Child = view.Control };
                var resize = ShowExtensionCard(stub, anchor ?? LiveExtensionDoor, size.Width + 16, size, id);
                extensionPopup = view;
                view.OnSize = measured =>
                {
                    if (extensionPopup != view) return;
                    resize(measured);
                    if (entry.Size != measured) { entry.Size = measured; app.Dirty(); }
                };
            }
            await view.Start(app.Runtime);
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException or COMException or NotImplementedException)
        {
            if (opening == null)
            {
                if (!StillHere()) return;
            }
            else if (extensionPanel == opening) CloseExtensionPanel();
            else if (extensionPopup == opening) DismissOverlay();
            else { opening.Dispose(); return; }
            if (!closed) Status("Could not open this extension. " + error.Message);
        }
    }

    internal sealed class ExtensionView(BrowserWindow owner, string profile, string id, ExtensionEntry entry,
        Uri address, bool side, Tab? tab, bool tabOnly) : IDisposable
    {
        private readonly DispatcherTimer measure = new(DispatcherPriority.Loaded) { Interval = TimeSpan.FromMilliseconds(250) };
        private readonly DispatcherTimer action = new(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
        private bool disposed;
        private bool measuring;
        private bool choosingDownload;
        internal string Id => id;
        internal Window? Host { get; set; }
        internal Uri Address => address;
        internal bool AppliesHere => !tabOnly || owner.Active == tab;
        internal WebView2CompositionControl Control { get; } = new() { AllowExternalDrop = false };
        internal Action<PopupSize>? OnSize { get; set; }
        internal bool StillEnabled => !disposed && owner.RegularExtensionHost && owner.CurrentSignInStore == profile &&
            (!tabOnly || tab != null && owner.HasLivePage(tab)) &&
            (side || owner.ExtensionButtonsVisible && owner.Active == tab) && entry.Enabled && ReferenceEquals(owner.CurrentExtensions.ExtensionPages.GetValueOrDefault(id), entry);

        internal async Task Start(CoreWebView2Environment environment, bool navigate = true)
        {
            var options = environment.CreateCoreWebView2ControllerOptions();
            options.ProfileName = profile;
            await Control.EnsureCoreWebView2Async(environment, options);
            if (!StillEnabled || Control.CoreWebView2 is not { } core) { Close(); return; }
            core.Settings.AreHostObjectsAllowed = false;
            core.Settings.IsWebMessageEnabled = false;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.AreBrowserAcceleratorKeysEnabled = false;
            await WebMIDIWindows.HideNative(core);
            if (!StillEnabled) { Close(); return; }
            await core.AddScriptToExecuteOnDocumentCreatedAsync(ObserveIcons(id));
            if (!StillEnabled) { Close(); return; }
            core.ScreenCaptureStarting += (_, args) =>
            {
                args.Handled = true;
                args.Cancel = true;
                var foreground = !owner.app.IsTest && StillEnabled && AppliesHere && Control.IsVisible &&
                    (Host ?? owner).IsActive && owner.ExtensionButtonsVisible;
                if (entry.SiteAccess?.MayOpenCapturePicker(id, core.Source,
                    args.OriginalSourceFrameInfo?.Source, foreground) == true) args.Cancel = false;
            };
            if (side)
            {
                // Offer guidance in browser chrome on a failed panel load. The
                // remote frame gets no script, messages or extra permissions.
                var panelLoads = new HashSet<ulong>();
                core.FrameNavigationStarting += (_, args) =>
                {
                    if (ExtensionSiteAccess.IsClaudePanelFrame(args.Uri)) panelLoads.Add(args.NavigationId);
                    else panelLoads.Remove(args.NavigationId);
                };
                core.FrameNavigationCompleted += (_, args) =>
                {
                    if (!panelLoads.Remove(args.NavigationId) || args.IsSuccess ||
                        args.WebErrorStatus == CoreWebView2WebErrorStatus.OperationCanceled ||
                        !StillEnabled || !AppliesHere || !Control.IsVisible) return;
                    owner.Status("The Claude panel could not load. Try reopening the panel or using Claude in a regular tab.");
                };
            }
            core.NavigationStarting += (_, args) =>
            {
                if (Uri.TryCreate(args.Uri, UriKind.Absolute, out var url) && ExtensionEntry.Owns(id, url)) return;
                args.Cancel = true;
                if (args.IsUserInitiated) Follow(url);
            };
            core.DownloadStarting += (_, args) =>
            {
                args.Handled = true;
                args.Cancel = true;
                bool Eligible() => StillEnabled && AppliesHere && Control.IsVisible &&
                    (owner.app.IsTest || (Host ?? owner).IsActive) && !core.Profile.IsInPrivateModeEnabled &&
                    entry.SiteAccess?.RequiredApis.Contains("downloads") == true &&
                    Uri.TryCreate(core.Source, UriKind.Absolute, out var current) && ExtensionEntry.Owns(id, current);
                if (choosingDownload) return;
                // WebView2 also raises this event for ordinary links in a popup.
                // Require a separate choice for each file, even with saveAs:false.
                CoreWebView2Deferral deferral;
                Uri? from;
                try
                {
                    if (!Eligible() || !Uri.TryCreate(args.DownloadOperation.Uri, UriKind.Absolute, out from) ||
                        !(from.Scheme == "https" || from.Scheme == "http" && from.IsLoopback)) return;
                    deferral = args.GetDeferral();
                }
                catch (Exception error) when (error is COMException or InvalidOperationException) { return; }
                choosingDownload = true;
                _ = owner.Dispatcher.BeginInvoke(() =>
                {
                    try
                    {
                        if (!Eligible()) return;
                        var path = owner.app.Fetches.PickExtensionFile(owner, entry.Name, from, args.ResultFilePath,
                            core.Profile.DefaultDownloadFolderPath);
                        if (path == null || !Eligible()) return;
                        args.ResultFilePath = path;
                        args.Cancel = false;
                    }
                    catch (Exception error) when (error is COMException or InvalidOperationException or
                        ArgumentException or IOException or UnauthorizedAccessException) { }
                    finally
                    {
                        choosingDownload = false;
                        try { deferral.Complete(); }
                        catch (Exception error) when (error is COMException or InvalidOperationException) { }
                    }
                });
            };
            core.NewWindowRequested += (_, args) =>
            {
                args.Handled = true;
                if (!args.IsUserInitiated || !Uri.TryCreate(args.Uri, UriKind.Absolute, out var url)) return;
                if (!ExtensionEntry.Owns(id, url)) { Follow(url); return; }
                if (Host != null || !StillEnabled || !AppliesHere || !ExtensionEntry.IsPageAddress(url)) return;
                try
                {
                    if (!Uri.TryCreate(core.Source, UriKind.Absolute, out var current) || !ExtensionEntry.Owns(id, current) ||
                        !Uri.TryCreate(args.OriginalSourceFrameInfo?.Source, UriKind.Absolute, out var sender) ||
                        !ExtensionEntry.Owns(id, sender)) return;
                    _ = owner.ShowExtensionWindow(id, entry, url, this, args);
                }
                catch (Exception error) when (error is InvalidOperationException or COMException or NotImplementedException) { }
            };
            core.WindowCloseRequested += (_, _) => owner.Dispatcher.BeginInvoke(Close);
            core.NavigationCompleted += (_, args) =>
            {
                if (disposed) return;
                if (!args.IsSuccess && args.WebErrorStatus != CoreWebView2WebErrorStatus.OperationCanceled)
                {
                    owner.Status("The extension page could not load. " + args.WebErrorStatus);
                    owner.Dispatcher.BeginInvoke(Close);
                }
            };
            if (!side)
            {
                measure.Tick += async (_, _) => await Measure();
                core.DOMContentLoaded += async (_, _) =>
                {
                    if (disposed) return;
                    measure.Start();
                    await Measure();
                };
            }
            action.Tick += async (_, _) => await RefreshAction();
            core.DOMContentLoaded += async (_, _) =>
            {
                if (!StillEnabled) return;
                _ = WakeWorker(core);
                await RefreshAction();
            };
            if (navigate) core.Navigate(address.AbsoluteUri);
        }

        // Chromium owns worker shutdown and normal idle eviction. A user
        // opening an extension surface can wake its declared worker. Never
        // toggle the profile registration, reinstall, or read other workers.
        private readonly CancellationTokenSource workerLifetime = new();
        private bool startingWorker;
        internal bool WorkerReady { get; private set; }

        private async Task WakeWorker(CoreWebView2 core)
        {
            if (startingWorker || ExtensionEntry.Page(id, entry.BackgroundWorker) == null ||
                !StillEnabled || !AppliesHere || !owner.ExtensionButtonsVisible || core.Source != Address.AbsoluteUri) return;
            startingWorker = true;
            var token = workerLifetime.Token;
            var state = workerRestarts.GetOrCreateValue(entry);
            bool Current() => !token.IsCancellationRequested && StillEnabled && AppliesHere && owner.ExtensionButtonsVisible &&
                core.Source == Address.AbsoluteUri && ExtensionEntry.Owns(id, Address);
            var timeout = TimeSpan.FromSeconds(4);
            async Task<bool> Start()
            {
                if (!await StartExtensionWorker(core, id, Current, timeout, token) || !Current()) return false;
                state.Started(DateTimeOffset.UtcNow);
                WorkerReady = true;
                return true;
            }

            try
            {
                // A normal successful wake consumes no recovery attempts.
                if (state.CanWake && await Start()) return;
                while (Current())
                {
                    var now = DateTimeOffset.UtcNow;
                    switch (state.Ask(now))
                    {
                        case ExtensionWorkerRestarts.Decision.Now:
                            if (await Start()) return;
                            break;
                        case ExtensionWorkerRestarts.Decision.Later:
                            var due = state.Pending!.Value;
                            try
                            {
                                await Task.Delay(due - now, token);
                                if (state.Pending != due) return;
                            }
                            finally { state.CancelPending(due); }
                            break;
                        case ExtensionWorkerRestarts.Decision.GiveUp:
                            owner.Status("Could not start the background worker for " + entry.Name + ". Reload the extension to try again.");
                            return;
                        default: return;
                    }
                }
            }
            catch (Exception error) when (error is OperationCanceledException or NotImplementedException or
                InvalidOperationException or COMException) { }
        }

        private bool readingAction;

        // Chromium has no action icon getter. Observe successful calls in this
        // extension's own top-level view and transfer only small RGBA samples.
        // Resource resolution and decoding stay inside the extension sandbox.
        private static string ObserveIcons(string id) => $$"""
            (() => {
              if ((typeof window !== 'undefined' && window !== top) || location.origin !== 'chrome-extension://{{id}}' ||
                  globalThis.chrome?.runtime?.id !== '{{id}}' || globalThis.__searchActionIcons) return;
              const action = chrome.action;
              if (typeof action?.setIcon !== 'function') return;
              const original = action.setIcon, pending = new Map();
              async function sample(details) {
                let source = details.imageData ?? details.path;
                if (source && typeof source === 'object' && !(source instanceof ImageData)) {
                  const sizes = Object.keys(source).map(Number).filter(n => n > 0).sort((a,b) => a-b);
                  source = source[sizes.find(n => n >= 32) ?? sizes.at(-1)];
                }
                if (typeof source === 'string') {
                  if (source.length > 4096 || source.startsWith('//') || /[:\\]/.test(source) ||
                      source.split('/').includes('..')) return;
                  const url = new URL(chrome.runtime.getURL(source));
                  if (url.origin !== location.origin) return;
                  const response = await fetch(url, {mode:'same-origin', redirect:'error', credentials:'omit'});
                  if (!response.ok || Number(response.headers.get('content-length')) > 1048576) return;
                  source = await response.blob();
                  if (source.size > 1048576) return;
                } else if (!(source instanceof ImageData)) return;
                const image = await createImageBitmap(source, {resizeWidth:32, resizeHeight:32});
                try {
                  const context = new OffscreenCanvas(32,32).getContext('2d');
                  context.drawImage(image,0,0);
                  return btoa(String.fromCharCode(...context.getImageData(0,0,32,32).data));
                } finally { image.close(); }
              }
              function accepted(details) {
                const key = details.tabId ?? null, update = {};
                pending.set(key, update);
                if (pending.size > 16) pending.delete(pending.keys().next().value);
                sample(details).then(bytes => update.bytes = bytes, () => {});
              }
              function take(key) {
                const bytes = pending.get(key)?.bytes;
                if (bytes) pending.delete(key);
                return bytes;
              }
              globalThis.__searchActionIcons = tabId => [take(null), tabId == null ? null : take(tabId)];
              action.setIcon = function(...args) {
                const [details, callback] = args;
                if (typeof callback === 'function') {
                  args[1] = function(...values) {
                    if (!chrome.runtime.lastError) accepted(details);
                    return Reflect.apply(callback, this, values);
                  };
                }
                const result = Reflect.apply(original, this, args);
                if (typeof callback !== 'function') result?.then(() => accepted(details), () => {});
                return result;
              };
            })()
            """;

        private sealed record ActionReply(string Sender, string[] Global, string[]? Scoped, byte[]? DefaultIcon, byte[]? TabIcon);

        // A WebView2 controller has its own Chromium window. Match the regular
        // controller by ID only. No URLs, page script, host messages or grants.
        private async Task RefreshAction()
        {
            if (readingAction || !StillEnabled || !owner.ExtensionButtonsVisible || !Control.IsVisible ||
                Control.CoreWebView2 is not { } core || !Uri.TryCreate(core.Source, UriKind.Absolute, out var source) ||
                !ExtensionEntry.Owns(id, source)) return;
            var target = owner.ActionTarget;
            bool Current() => StillEnabled && owner.ExtensionButtonsVisible && Control.IsVisible &&
                target == owner.ActionTarget && core.Source == source.AbsoluteUri;
            readingAction = true;
            try
            {
                action.Start();
                await ReadAction(owner, profile, id, entry, core, target, Current);
            }
            finally { readingAction = false; }
        }

        internal static async Task ReadAction(BrowserWindow owner, string profile, string id, ExtensionEntry entry,
            CoreWebView2 core, CoreWebView2? target, Func<bool> Current, string? session = null)
        {
            try
            {
                int? windowId = null;
                TabActions? actions = null;
                if (target != null)
                {
                    if (target.Profile.IsInPrivateModeEnabled ||
                        !target.Profile.ProfileName.Equals(profile, StringComparison.OrdinalIgnoreCase)) return;
                    actions = tabActions.GetValue(target, controller =>
                    {
                        var state = new TabActions();
                        controller.NavigationStarting += (_, _) => state.Entries = new();
                        return state;
                    });
                    windowId = actions.WindowId ??= await WindowId(target);
                    if (!Current()) return;
                }
                var entries = actions?.Entries;
                var expression = $$"""
                    (async () => {
                      if (globalThis.chrome?.runtime?.id !== '{{id}}') return null;
                      {{(session == null ? "" : "try { " + ObserveIcons(id) + "; } catch {}")}}
                      const action = globalThis.chrome?.action;
                      if (typeof action?.getTitle !== 'function' || typeof action.getPopup !== 'function' ||
                          typeof action.getBadgeText !== 'function') return null;
                      const windowId = {{JsonSerializer.Serialize(windowId)}};
                      const panel = chrome.sidePanel;
                      const behavior = await panel?.getPanelBehavior?.().catch(() => null);
                      const read = async (tabId) => {
                        const options = tabId == null ? {} : {tabId};
                        const [title, badge, popup, enabled, side] = await Promise.all([
                          action.getTitle(options), action.getBadgeText(options), action.getPopup(options),
                          typeof action.isEnabled !== 'function' ? true :
                            tabId == null ? action.isEnabled() : action.isEnabled(tabId),
                          panel?.getOptions?.(options).catch(() => null)
                        ]);
                        return [title, badge, popup, enabled ? 'enabled' : 'disabled',
                          side == null ? 'manifest' : side.enabled === false ? '' : side.path || '',
                          behavior == null ? '' : behavior.openPanelOnActionClick ? 'open' : 'off'];
                      };
                      const Global = await read();
                      let Scoped = null, tabId = null;
                      if (windowId != null) {
                        try {
                          const tabs = await chrome.tabs.query({windowId, active:true});
                          if (tabs.length === 1 && tabs[0].windowId === windowId && !tabs[0].incognito &&
                              Number.isInteger(tabs[0].id) && tabs[0].id >= 0) {
                            tabId = tabs[0].id;
                            Scoped = await read(tabId);
                          }
                        } catch {}
                      }
                      const icons = globalThis.__searchActionIcons?.(tabId);
                      return {Sender:chrome.runtime.id, Global, Scoped, DefaultIcon:icons?.[0], TabIcon:icons?.[1]};
                    })()
                    """;
                var request = JsonSerializer.Serialize(new
                {
                    expression, returnByValue = true, awaitPromise = true, silent = true
                });
                var result = await (session == null ? core.CallDevToolsProtocolMethodAsync("Runtime.evaluate", request) :
                    core.CallDevToolsProtocolMethodForSessionAsync(session, "Runtime.evaluate", request)).WaitAsync(TimeSpan.FromSeconds(2));
                if (!Current() || actions?.Entries != entries || result.Length > 48000) return;
                using var json = JsonDocument.Parse(result);
                if (!json.RootElement.TryGetProperty("result", out var reply) || !reply.TryGetProperty("value", out var value) ||
                    value.ValueKind != JsonValueKind.Object || value.Deserialize<ActionReply>() is not { } data ||
                    data.Sender != id || Read(data.Global) is not { } state) return;
                var previous = owner.ActionFor(entry);
                var changed = entry.LiveAction != state;
                entry.LiveAction = state;
                var live = liveArtwork.GetOrCreateValue(entry);
                if (Icon(data.DefaultIcon) is { } icon) { live.Icon = icon; changed = true; }
                if (entries != null)
                {
                    var item = entries.GetOrCreateValue(entry);
                    if (item.Generation != live) { item.Generation = live; item.Icon = null; }
                    var scoped = Read(data.Scoped);
                    item.State = scoped == state ? null : scoped;
                    if (scoped != null && Icon(data.TabIcon) is { } tabIcon) { item.Icon = tabIcon; changed = true; }
                }
                if (changed || previous != owner.ActionFor(entry))
                    owner.app.RefreshExtensionBadge(owner.CurrentExtensions, id, entry);
            }
            catch (Exception error) when (error is JsonException or InvalidOperationException or COMException or TimeoutException) { }

            ExtensionAction? Read(string[]? values) =>
                values is [string label, string badge, string popup, string enabled, string panel, string behavior] ?
                    ExtensionAction.Read(id, label, badge, popup, enabled == "enabled",
                        panel switch { "manifest" => entry.Panel, "" => null, _ => panel },
                        behavior switch { "open" => true, "off" => false, _ => null }) : null;
        }

        private static async Task<int?> WindowId(CoreWebView2 target)
        {
            try
            {
                var response = await target.CallDevToolsProtocolMethodAsync("Browser.getWindowForTarget", "{}")
                    .WaitAsync(TimeSpan.FromSeconds(1));
                using var json = JsonDocument.Parse(response);
                if (json.RootElement.TryGetProperty("windowId", out var window) &&
                    window.TryGetInt32(out var id) && id > 0) return id;
            }
            catch (Exception error) when (error is JsonException or InvalidOperationException or COMException or TimeoutException) { }
            return null;
        }

        private static BitmapSource? Icon(byte[]? pixels)
        {
            if (pixels is not { Length: 32 * 32 * 4 }) return null;
            for (var i = 0; i < pixels.Length; i += 4) (pixels[i], pixels[i + 2]) = (pixels[i + 2], pixels[i]);
            var image = BitmapSource.Create(32, 32, 96, 96, PixelFormats.Bgra32, null, pixels, 32 * 4);
            image.Freeze();
            return image;
        }

        private async Task Measure()
        {
            if (measuring || !StillEnabled || Control.CoreWebView2 is not { } core) return;
            measuring = true;
            try
            {
                var answer = await core.ExecuteScriptAsync("(" + ExtensionPopup.Script + ")()");
                if (disposed || answer is not { Length: > 0 and < 128 }) return;
                if (JsonSerializer.Deserialize<double[]>(answer) is [var width, var height] &&
                    PopupSize.Bounded(width, height) is { } bounded) OnSize?.Invoke(bounded);
            }
            catch (Exception error) when (error is InvalidOperationException or COMException or JsonException) { }
            finally { measuring = false; }
        }

        private void Follow(Uri? link)
        {
            if (link is not { Scheme: "http" or "https", UserInfo.Length: 0 }) return;
            _ = owner.Dispatcher.BeginInvoke(() =>
            {
                if (!StillEnabled || !AppliesHere || !owner.ExtensionButtonsVisible) return;
                if (!side) Close();
                owner.OpenTab(link.AbsoluteUri);
            });
        }

        private void Close()
        {
            if (Host is { } host) { host.Close(); return; }
            if (owner.extensionPanel == this) owner.CloseExtensionPanel();
            if (owner.extensionPopup == this) owner.DismissOverlay();
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            workerLifetime.Cancel();
            workerLifetime.Dispose();
            measure.Stop();
            action.Stop();
            OnSize = null;
            Control.Dispose();
            _ = owner.RefreshAfterExtensionClose(id, entry);
        }
    }
}
