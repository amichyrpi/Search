using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows.Automation;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace Search.Windows;

internal sealed partial class BrowserWindow
{
    private ExtensionView? extensionPopup;
    private ExtensionView? extensionPanel;
    private double? extensionPanelDragWidth;
    internal ExtensionView? OpenExtensionPopup => extensionPopup;
    internal ExtensionView? OpenExtensionPanel => extensionPanel;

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

    private bool ExtensionPanelVisible => extensionPanel != null && ExtensionButtonsVisible;

    private void UpdateExtensionPanel()
    {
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

    internal void RefreshExtensionViews()
    {
        UpdateExtensionPanel();
        if (extensionPopup is { } card && !card.StillEnabled) DismissOverlay();
        DrawChrome();
    }

    internal async Task ShowExtension(string id, bool side, FrameworkElement? anchor = null, bool options = false,
        Func<bool>? stillHere = null)
    {
        if (!ExtensionButtonsVisible ||
            !CurrentExtensions.ExtensionPages.TryGetValue(id, out var entry) || !entry.Enabled) return;
        var path = options ? entry.Options : side ? entry.Panel : entry.ActionPopup;
        if (ExtensionEntry.Page(id, path) is not { } address) return;
        var request = ++extensionRequest;
        var tab = Active;
        var profile = CurrentSignInStore;
        var before = overlay.Children.Cast<UIElement>().FirstOrDefault();
        ExtensionView? opening = null;
        bool StillHere() => request == extensionRequest && ExtensionButtonsVisible && CurrentSignInStore == profile && Active == tab &&
            overlay.Children.Cast<UIElement>().FirstOrDefault() == before && entry.Enabled &&
            ReferenceEquals(CurrentExtensions.ExtensionPages.GetValueOrDefault(id), entry) &&
            (side || entry.LiveAction?.Enabled != false && ExtensionEntry.Page(id, entry.ActionPopup) == address) &&
            stillHere?.Invoke() != false;
        try
        {
            if (await BrowserProfile() is not { IsInPrivateModeEnabled: false } runtime || !StillHere() ||
                !(await runtime.GetBrowserExtensionsAsync()).Any(item => item.Id == id && item.IsEnabled) ||
                !StillHere()) return;
            var wasOpen = extensionPopup?.Id == id && extensionPopup.Address == address;
            DismissOverlay();
            if (!side && wasOpen) return;
            if (side && extensionPanel?.Id == id && extensionPanel.Address == address)
            {
                CloseExtensionPanel();
                return;
            }
            var view = opening = new ExtensionView(this, profile, id, entry, address, side, tab);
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
        Uri address, bool side, Tab? tab) : IDisposable
    {
        private readonly DispatcherTimer measure = new(DispatcherPriority.Loaded) { Interval = TimeSpan.FromMilliseconds(250) };
        private readonly DispatcherTimer action = new(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
        private bool disposed;
        private bool measuring;
        internal string Id => id;
        internal Uri Address => address;
        internal WebView2CompositionControl Control { get; } = new() { AllowExternalDrop = false };
        internal Action<PopupSize>? OnSize { get; set; }
        internal bool StillEnabled => !disposed && owner.RegularExtensionHost && owner.CurrentSignInStore == profile &&
            (side || owner.ExtensionButtonsVisible && owner.Active == tab) && entry.Enabled && ReferenceEquals(owner.CurrentExtensions.ExtensionPages.GetValueOrDefault(id), entry);

        internal async Task Start(CoreWebView2Environment environment)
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
            core.NavigationStarting += (_, args) =>
            {
                if (Uri.TryCreate(args.Uri, UriKind.Absolute, out var url) && ExtensionEntry.Owns(id, url)) return;
                args.Cancel = true;
                if (args.IsUserInitiated) Follow(url);
            };
            core.NewWindowRequested += (_, args) =>
            {
                args.Handled = true;
                if (args.IsUserInitiated && Uri.TryCreate(args.Uri, UriKind.Absolute, out var url)) Follow(url);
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
                await RefreshAction();
            };
            core.Navigate(address.AbsoluteUri);
        }

        private bool readingAction;

        // Read the default action from an already open extension-owned page.
        // No page bridge, user gesture, activeTab grant or synthetic click.
        private async Task RefreshAction()
        {
            if (readingAction || !StillEnabled || !owner.ExtensionButtonsVisible || !Control.IsVisible ||
                Control.CoreWebView2 is not { } core || !Uri.TryCreate(core.Source, UriKind.Absolute, out var source) ||
                !ExtensionEntry.Owns(id, source)) return;
            readingAction = true;
            try
            {
                const string expression = """
                    (async () => {
                      const action = globalThis.chrome?.action;
                      if (typeof action?.getTitle !== 'function' || typeof action.getPopup !== 'function' ||
                          typeof action.getBadgeText !== 'function') return null;
                      const [title, badge, popup, enabled] = await Promise.all([
                        action.getTitle({}), action.getBadgeText({}), action.getPopup({}),
                        typeof action.isEnabled === 'function' ? action.isEnabled() : true
                      ]);
                      return [chrome.runtime.id, title, badge, popup, enabled ? 'enabled' : 'disabled'];
                    })()
                    """;
                var result = await core.CallDevToolsProtocolMethodAsync("Runtime.evaluate", JsonSerializer.Serialize(new
                {
                    expression, returnByValue = true, awaitPromise = true, silent = true
                })).WaitAsync(TimeSpan.FromSeconds(2));
                if (!StillEnabled || !owner.ExtensionButtonsVisible || !Control.IsVisible ||
                    core.Source != source.AbsoluteUri || result.Length > 12000) return;
                using var json = JsonDocument.Parse(result);
                if (!json.RootElement.TryGetProperty("result", out var reply) || !reply.TryGetProperty("value", out var value) ||
                    value.ValueKind != JsonValueKind.Array || value.Deserialize<string[]>() is not
                        [string sender, string label, string badge, string popup, string enabled] || sender != id ||
                    ExtensionAction.Read(id, label, badge, popup, enabled == "enabled") is not { } state)
                {
                    action.Stop();
                    return;
                }
                action.Start();
                if (state == entry.LiveAction) return;
                entry.LiveAction = state;
                owner.app.RefreshExtensionBadge(owner.CurrentExtensions, id, entry);
            }
            catch (Exception error) when (error is JsonException or InvalidOperationException or COMException or TimeoutException)
            { action.Stop(); }
            finally { readingAction = false; }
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
                if (!StillEnabled || !owner.ExtensionButtonsVisible) return;
                if (!side) Close();
                owner.OpenTab(link.AbsoluteUri);
            });
        }

        private void Close()
        {
            if (owner.extensionPanel == this) owner.CloseExtensionPanel();
            if (owner.extensionPopup == this) owner.DismissOverlay();
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            measure.Stop();
            action.Stop();
            OnSize = null;
            Control.Dispose();
        }
    }
}
