using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows.Automation;
using System.Windows.Media.Imaging;
using Microsoft.Web.WebView2.Core;

namespace Search.Windows;

internal sealed partial class App
{
    internal ExtensionCatalog ExtensionLibrary(string profile, string store) => Library(profile).ExtensionsFor(profile, store);

    internal async Task SetExtensionEnabled(ExtensionCatalog library, CoreWebView2BrowserExtension extension,
        ExtensionEntry? entry, bool enabled)
    {
        var id = extension.Id;
        if (!ReferenceEquals(library.ExtensionPages.GetValueOrDefault(id), entry)) return;
        // A switch in another window may be stale. Apply the user's explicit
        // choice and never invert the runtime state or change a replacement.
        await extension.EnableAsync(enabled);
        if (!ReferenceEquals(library.ExtensionPages.GetValueOrDefault(id), entry)) return;
        if (entry != null) entry.Enabled = enabled;
        ExtensionsChanged(library);
    }

    internal void ExtensionsChanged(ExtensionCatalog library)
    {
        SyncExtensionCopies(library);
        foreach (var entry in library.ExtensionPages.Values)
            if (!entry.Enabled) BrowserWindow.ClearExtensionActions(entry);
        foreach (var window in windows.Where(window => !window.IsClosed && window.CurrentExtensions == library).ToArray())
            window.RefreshExtensionViews();
        Dirty();
    }

    internal void RefreshExtensionBadge(ExtensionCatalog library, string id, ExtensionEntry entry)
    {
        foreach (var window in windows.ToArray()) window.RefreshExtensionBadge(library, id, entry);
    }

    internal void RegisterExtension(ExtensionCatalog library, CoreWebView2BrowserExtension extension, string folder,
        string? unpackedSource = null)
    {
        var path = Path.Combine(folder, "manifest.json");
        var entry = new ExtensionEntry(Address.Clean(extension.Name), null, null, null);
        try
        {
            if (new FileInfo(path) is { Length: > 0 and <= 1048576 } file &&
                !file.Attributes.HasFlag(FileAttributes.ReparsePoint))
                entry = ExtensionEntry.Read(extension.Name, File.ReadAllText(path));
        }
        catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException) { }
        var previous = library.ExtensionPages.GetValueOrDefault(extension.Id);
        entry.Pinned = previous?.Pinned ?? false;
        entry.Size = previous?.Size;
        entry.UnpackedSource = unpackedSource ?? (library.ExtensionFolders.GetValueOrDefault(extension.Id) == folder
            ? previous?.UnpackedSource : null);
        entry.Enabled = extension.IsEnabled;
        library.ExtensionFolders[extension.Id] = folder;
        library.ExtensionPages[extension.Id] = entry;
        ExtensionsChanged(library);
    }
}

internal sealed partial class BrowserWindow
{
    private static readonly ConditionalWeakTable<ExtensionEntry, Dictionary<(bool Action, int Pixels), BitmapSource?>> extensionArtwork = new();
    private static readonly ConditionalWeakTable<ExtensionEntry, LiveArtwork> liveArtwork = new();
    private static readonly ConditionalWeakTable<CoreWebView2, TabActions> tabActions = new();
    private static readonly ConditionalWeakTable<ExtensionEntry, ExtensionWorkerRestarts> workerRestarts = new();
    private sealed class LiveArtwork
    {
        internal BitmapSource? Icon;
    }

    // Keep overrides with the regular controller. Chromium drops tab action
    // overrides on a new document and a sleeping tab may lose its controller.
    private sealed class TabActions
    {
        internal int? WindowId;
        internal ConditionalWeakTable<ExtensionEntry, TabAction> Entries = new();
    }

    private sealed class TabAction
    {
        internal ExtensionAction? State;
        internal BitmapSource? Icon;
        internal LiveArtwork? Generation;
    }

    internal static void ClearExtensionActions(ExtensionEntry entry)
    {
        entry.LiveAction = null;
        workerRestarts.Remove(entry);
        liveArtwork.Remove(entry);
    }

    private CoreWebView2? ActionTarget => ExtensionButtonsVisible &&
        (peek ?? ActivePage) is { IsDisposed: false, Tab.Private: false } page ? page.Core : null;

    private TabAction? OverrideFor(ExtensionEntry entry)
    {
        if (ActionTarget is { } target && tabActions.TryGetValue(target, out var actions) &&
            actions.Entries.TryGetValue(entry, out var item) &&
            liveArtwork.TryGetValue(entry, out var live) && item.Generation == live) return item;
        return null;
    }

    private ExtensionAction ActionFor(ExtensionEntry entry) => OverrideFor(entry)?.State ?? entry.DefaultAction;

    internal ExtensionCatalog CurrentExtensions => app.ExtensionLibrary(CurrentProfile, CurrentSignInStore);
    private bool RegularExtensionHost => !closed && !PrivateWindow && !Transient && !ProxyWindows.Active;
    internal bool ExtensionsAvailable => RegularExtensionHost && Active?.Private != true;
    private bool ExtensionButtonsVisible => ExtensionsAvailable && peek?.Tab.Private != true;
    private bool AddressInColumn => ExtensionsAtAddress.Offered(Prefs, icons || OpeningIcons);
    private bool PinnedAtAddress => ExtensionsAtAddress.Shown(Prefs, icons || OpeningIcons) && ExtensionButtonsVisible;
    // A fresh profile still needs the Add extension entry point.
    private bool ShowExtensionDoor => ExtensionButtonsVisible && !Prefs.HideExtensionsButton;
    private bool buttonsUp;
    private bool puzzleAtTop;
    private Button? extensionDoor;
    private readonly Dictionary<string, Button> extensionPinAnchors = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (Button Action, Button Panel)> extensionMenuButtons = new(StringComparer.Ordinal);
    private FrameworkElement? extensionMenu;
    private int extensionRequest;

    private void PlaceToolbarButtons(double available, double standalonePuzzleWidth)
    {
        var puzzle = ShowExtensionDoor;
        // Reserve the download button so a new transfer cannot push the controls off the edge.
        buttonsUp = !icons && Prefs.ButtonsAtTop &&
            available >= 35 + (Prefs.HideBookmarksButton ? 0 : 28) + (puzzle ? 28 : 0);
        puzzleAtTop = buttonsUp && puzzle || standalonePuzzleWidth > 0 && available >= standalonePuzzleWidth;
    }

    private Button ExtensionButton()
    {
        var door = ToolButton("puzzlepiece.extension", "Extensions (Ctrl+Alt+E)", ShowExtensions);
        door.PreviewMouseRightButtonUp += (_, args) =>
        {
            args.Handled = true;
            ManageExtensions();
        };
        door.PreviewMouseDoubleClick += (_, args) =>
        {
            if (args.ChangedButton != MouseButton.Left) return;
            args.Handled = true;
            ManageExtensions();
        };
        extensionDoor = door;
        return door;
    }

    private FrameworkElement? LiveExtensionDoor => extensionDoor is { IsVisible: true } door && door.IsDescendantOf(root) ? door : null;

    internal FrameworkElement? ExtensionAnchor(string id)
    {
        if (!ExtensionButtonsVisible) return null;
        if (extensionPinAnchors.TryGetValue(id, out var button) && button.IsVisible && button.IsDescendantOf(root))
            return button;
        return LiveExtensionDoor;
    }

    private void ManageExtensions()
    {
        // A second click can arrive while the first is still enumerating extensions.
        extensionRequest++;
        DismissOverlay();
        ShowSettingsCategory("Extensions");
    }

    private FrameworkElement ExtensionMark(ExtensionCatalog library, string id, ExtensionEntry entry)
    {
        FrameworkElement mark = ExtensionImage(library, id, entry, 15, actionArtwork: true) is { } icon ? icon :
            Design.Text(entry.Name.Length == 0 ? "+" : System.Globalization.StringInfo.GetNextTextElement(entry.Name), "Ink", 13);
        if (ActionFor(entry).Badge is not { Length: > 0 } text) return mark;
        var cell = new Grid { Width = 22, Height = 22 };
        cell.Children.Add(mark);
        var label = Design.Text(text, "Ground", 8);
        label.FontWeight = FontWeights.SemiBold;
        label.TextTrimming = TextTrimming.CharacterEllipsis;
        var badge = new Border
        {
            Child = label, MaxWidth = 22, HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom, Padding = new Thickness(2, 0, 2, 0), CornerRadius = new CornerRadius(3)
        };
        AutomationProperties.SetAutomationId(badge, "ExtensionBadge-" + id);
        Design.Use(badge, Border.BackgroundProperty, "Ink");
        cell.Children.Add(badge);
        return cell;
    }

    private void ExtensionTip(Button button, ExtensionEntry entry)
    {
        var state = ActionFor(entry);
        button.IsEnabled = state.Enabled;
        ContextMenuService.SetShowOnDisabled(button, true);
        var label = string.IsNullOrWhiteSpace(state.Title) ? entry.Name : state.Title;
        var text = state.Badge is { Length: > 0 } badge ? $"{label} ({badge})" : label;
        button.ToolTip = text;
        AutomationProperties.SetHelpText(button, text);
    }

    internal void RefreshExtensionBadge(ExtensionCatalog library, string id, ExtensionEntry entry)
    {
        if (!ExtensionButtonsVisible || CurrentExtensions != library) return;
        if (extensionPinAnchors.TryGetValue(id, out var pin))
        {
            pin.Content = ExtensionMark(library, id, entry);
            ExtensionTip(pin, entry);
        }
        if (extensionMenu?.IsDescendantOf(overlay) == true && extensionMenuButtons.TryGetValue(id, out var row))
            UpdateExtensionRow(library, id, entry, row.Action, row.Panel);
    }

    private void UpdateExtensionRow(ExtensionCatalog library, string id, ExtensionEntry entry, Button action, Button panel)
    {
        var state = ActionFor(entry);
        panel.Visibility = ExtensionEntry.Page(id, state.Panel) != null ? Visibility.Visible : Visibility.Collapsed;
        var name = new StackPanel { Orientation = Orientation.Horizontal };
        var mark = ExtensionMark(library, id, entry);
        mark.Margin = new Thickness(0, 0, 8, 0);
        name.Children.Add(mark);
        var labels = new StackPanel { MaxWidth = 162 };
        labels.Children.Add(Design.Text(entry.Name));
        if (!string.IsNullOrWhiteSpace(state.Title) && state.Title != entry.Name)
        {
            var title = Design.Text(state.Title, "Muted", 11);
            title.TextTrimming = TextTrimming.CharacterEllipsis;
            labels.Children.Add(title);
        }
        name.Children.Add(labels);
        action.Content = name;
        ExtensionTip(action, entry);
    }

    internal Image? ExtensionImage(ExtensionCatalog library, string id, ExtensionEntry entry, double size, bool actionArtwork)
    {
        var artwork = extensionArtwork.GetOrCreateValue(entry);
        BitmapSource? AtScale(DpiScale dpi)
        {
            if (actionArtwork && liveArtwork.TryGetValue(entry, out var live) &&
                (OverrideFor(entry)?.Icon ?? live.Icon) is { } current) return current;
            var pixels = Math.Clamp((int)Math.Ceiling(size * dpi.DpiScaleX), 1, 128);
            var key = (actionArtwork, pixels);
            if (!artwork.TryGetValue(key, out var icon))
                artwork[key] = icon = ReadIcon(library.ExtensionFolders.GetValueOrDefault(id), pixels, actionArtwork);
            return icon;
        }

        if (AtScale(VisualTreeHelper.GetDpi(this)) is not { } source) return null;
        var image = new Image { Source = source, Width = size, Height = size, Stretch = Stretch.Uniform };
        image.DpiChanged += (_, args) => image.Source = AtScale(args.NewDpi) ?? image.Source;
        return image;
    }

    private static BitmapSource? ReadIcon(string? folder, int pixels, bool actionArtwork)
    {
        const int limit = 1024 * 1024;
        if (folder == null || !Path.IsPathFullyQualified(folder)) return null;
        try
        {
            using var manifest = new StreamReader(new MemoryStream(ImportFile.Read(Path.Combine(folder, "manifest.json"), limit)), Encoding.UTF8);
            foreach (var icon in ExtensionEntry.IconPaths(manifest.ReadToEnd(), pixels, actionArtwork))
                if (ReadExtensionArtwork(folder, icon, pixels) is { } image) return image;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or
            ArgumentException or NotSupportedException) { }
        return null;
    }

    internal static BitmapSource? ReadExtensionArtwork(string folder, string icon, int pixels)
    {
        if (!Path.IsPathFullyQualified(folder) || ExtensionEntry.IconParts(icon) is not { } parts ||
            Path.GetExtension(parts[^1]).ToLowerInvariant() is not (".png" or ".ico" or ".jpg" or ".jpeg" or ".gif" or ".bmp" or ".webp")) return null;
        try
        {
            using var stream = new MemoryStream(ImportFile.Read(Path.Combine(folder, Path.Combine(parts)), 1024 * 1024), writable: false);
            var image = new BitmapImage();
            image.BeginInit();
            image.StreamSource = stream;
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.DecodePixelWidth = pixels;
            image.DecodePixelHeight = pixels;
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or
            ArgumentException or NotSupportedException or COMException or InvalidOperationException or FormatException) { return null; }
    }

    private Button[] PinnedExtensions(int limit = int.MaxValue)
    {
        if (!ExtensionButtonsVisible) return [];
        var library = CurrentExtensions;
        var ids = library.PinnedExtensionIds().Where(id => library.ExtensionPages[id].Enabled).Take(limit).ToArray();
        var buttons = new Button[ids.Length];
        for (var index = 0; index < ids.Length; index++)
        {
            var fromIndex = index;
            var id = ids[index];
            var entry = library.ExtensionPages[id];
            Button? anchor = null;
            var button = buttons[index] = anchor = Design.Button(ExtensionMark(library, id, entry), "Open " + entry.Name,
                () => OpenExtension(id, entry, anchor));
            AutomationProperties.SetAutomationId(button, "ExtensionPin:" + id);
            ExtensionTip(button, entry);
            if (entry.BackgroundWorker != null)
                button.MouseEnter += (_, _) => RefreshHoveredWorker(id);
            button.Loaded += (_, _) => extensionPinAnchors[id] = button;
            button.Unloaded += (_, _) =>
            {
                if (extensionPinAnchors.GetValueOrDefault(id) == button) extensionPinAnchors.Remove(id);
            };
            button.MinHeight = 0;
            button.Padding = new Thickness(0);
            button.ContextMenu = ExtensionActions(library, id, entry, button);
            var drag = new ExtensionPinDrag();
            var start = new Point();
            button.PreviewMouseLeftButtonDown += (_, args) =>
            {
                start = args.GetPosition(this);
                drag.Begin(start.X, start.Y);
            };
            button.PreviewMouseMove += (_, args) =>
            {
                if (!button.IsMouseCaptured || args.LeftButton != MouseButtonState.Pressed) return;
                var at = args.GetPosition(this);
                if (!drag.Travel(at.X, at.Y)) return;
                button.Cursor = Cursors.SizeAll;
                args.Handled = true;
            };
            button.PreviewMouseLeftButtonUp += (_, args) =>
            {
                if (!drag.End()) return;
                args.Handled = true;
                button.ReleaseMouseCapture();
                if (!ExtensionButtonsVisible || library != CurrentExtensions) return;
                var cells = buttons.Select(item =>
                {
                    var origin = item.TranslatePoint(new Point(), this);
                    return new ExtensionCell(origin.X, origin.Y, item.ActualWidth, item.ActualHeight);
                }).ToArray();
                var from = cells[fromIndex];
                var travel = args.GetPosition(this) - start;
                var target = ExtensionPins.Target(from.X + from.Width / 2 + travel.X, from.Y + from.Height / 2 + travel.Y, cells);
                var order = library.PinnedExtensionIds();
                var moved = ExtensionPins.Moving(id, target, ids, order);
                if (ReferenceEquals(moved, order)) return;
                library.ExtensionPinOrder = moved;
                app.ExtensionsChanged(library);
            };
            button.LostMouseCapture += (_, _) => { drag.End(); button.ClearValue(CursorProperty); };
        }
        return buttons;
    }

    private FrameworkElement WithExtensionPins(Button field)
    {
        if (!PinnedAtAddress) return field;
        var pins = PinnedExtensions();
        return pins.Length == 0 ? field : new ExtensionPinPanel(pins, address: field);
    }

    private sealed class ExtensionPinPanel : Panel
    {
        private readonly Button[] pins;
        private readonly Button? address;
        private readonly ExtensionCell[] slots;
        private bool plated;

        internal ExtensionPinPanel(Button[] pins, int perRow = int.MaxValue, Button? address = null)
        {
            this.pins = pins;
            this.address = address;
            slots = ExtensionSlot.Cells(pins.Length, perRow);
            if (address != null) Children.Add(address);
            foreach (var pin in pins) Children.Add(pin);
            VerticalAlignment = VerticalAlignment.Center;
        }

        protected override Size MeasureOverride(Size availableSize)
        {
            var width = double.IsFinite(availableSize.Width) ? availableSize.Width : slots.Max(cell => cell.Right);
            return Place(width, measure: true);
        }

        protected override Size ArrangeOverride(Size finalSize)
        {
            Place(finalSize.Width, measure: false);
            return finalSize;
        }

        private Size Place(double width, bool measure)
        {
            var beside = address != null && pins.Length <= ExtensionsAtAddress.Beside(width);
            var below = address != null && !beside;
            var cells = below ? ExtensionsAtAddress.Cells(pins.Length, width) : slots;
            if (measure && below != plated)
            {
                plated = below;
                foreach (var pin in pins)
                    if (plated) Design.Use(pin, Control.BackgroundProperty, "Tile");
                    else pin.Background = Brushes.Transparent;
            }
            var runWidth = cells.Max(cell => cell.Right);
            var fieldWidth = beside ? width - runWidth - 2 : width;
            if (measure) address?.Measure(new Size(fieldWidth, double.PositiveInfinity));
            var fieldHeight = address?.DesiredSize.Height ?? 0;
            if (!measure) address?.Arrange(new Rect(0, 0, fieldWidth, fieldHeight));
            var offsetX = beside ? width - runWidth : 0;
            var offsetY = below ? fieldHeight + ExtensionsAtAddress.Gap : Math.Max(0, (fieldHeight - ExtensionSlot.Size) / 2);
            for (var index = 0; index < pins.Length; index++)
            {
                var cell = cells[index];
                if (measure) pins[index].Measure(new Size(cell.Width, cell.Height));
                else pins[index].Arrange(new Rect(cell.X + offsetX, cell.Y + offsetY, cell.Width, cell.Height));
            }
            return new Size(address == null ? runWidth : width, Math.Max(fieldHeight, offsetY + cells[^1].Bottom));
        }
    }

    internal void PinExtension(string id, ExtensionEntry entry, bool pin)
    {
        var library = CurrentExtensions;
        if (!ExtensionButtonsVisible || !entry.Enabled || !ReferenceEquals(library.ExtensionPages.GetValueOrDefault(id), entry)) return;
        library.PinExtension(id, pin);
        DismissOverlay();
        app.ExtensionsChanged(library);
    }

    internal Tab? OpenExtensionOptions(ExtensionCatalog library, string id, ExtensionEntry entry, bool foreground = true)
    {
        if (!ExtensionButtonsVisible || CurrentExtensions != library || !entry.Enabled ||
            !ReferenceEquals(library.ExtensionPages.GetValueOrDefault(id), entry) ||
            ExtensionEntry.Page(id, entry.Options) is not { } address) return null;
        if (foreground) DismissOverlay();
        var tab = browser.Open(address.AbsoluteUri, select: foreground);
        tab.OpenedExtensionOptions = address;
        Draw();
        app.Dirty();
        return tab;
    }

    private ContextMenu ExtensionActions(ExtensionCatalog library, string id, ExtensionEntry entry, FrameworkElement anchor)
    {
        var actions = new List<(string, Action?)>
        {
            ((entry.Pinned ? "Unpin " : "Pin ") + entry.Name, () => PinExtension(id, entry, !entry.Pinned))
        };
        if (ActionFor(entry) is { Enabled: true } action && ExtensionEntry.Page(id, action.Popup) is { } address)
            actions.Add(("Open popup in window", () =>
            {
                if (!ExtensionButtonsVisible || CurrentExtensions != library ||
                    !ReferenceEquals(library.ExtensionPages.GetValueOrDefault(id), entry) ||
                    ActionFor(entry) != action) return;
                DismissOverlay();
                _ = ShowExtensionWindow(id, entry, address);
            }));
        if (ExtensionEntry.Page(id, entry.Options) != null)
        {
            actions.Add(("Options", () =>
            {
                if (CurrentExtensions == library && ReferenceEquals(library.ExtensionPages.GetValueOrDefault(id), entry))
                    _ = ShowExtension(id, true, options: true);
            }));
            actions.Add(("Open options in a new tab", () => OpenExtensionOptions(library, id, entry)));
        }
        if (CanReloadExtension(library, id, entry)) actions.Add(("Reload", Reload));
        actions.Add((ExtensionSiteAccessView.Title, () => ShowExtensionSiteAccess(id, anchor)));
        actions.Add(("Manage extensions", ManageExtensions));
        return Design.Menu(actions);

        async void Reload()
        {
            if (!anchor.IsVisible || !CanReloadExtension(library, id, entry)) return;
            var tab = Active;
            DismissOverlay();
            var result = await ReloadExtension(library, id, entry, () => Active == tab);
            if (!closed && CurrentExtensions == library && Active == tab) Status(result);
        }
    }

    private async void OpenExtension(string id, ExtensionEntry entry, FrameworkElement? anchor, Func<bool>? stillHere = null)
    {
        if (!ExtensionButtonsVisible || !entry.Enabled || !ActionFor(entry).Enabled ||
            !ReferenceEquals(CurrentExtensions.ExtensionPages.GetValueOrDefault(id), entry) || stillHere?.Invoke() == false) return;
        var page = peek ?? ActivePage;
        var revision = page?.StoreLocationRevision;
        var target = ActionTarget;
        var library = CurrentExtensions;
        var tab = Active;
        bool SameDocument() => ExtensionButtonsVisible && Active == tab && (peek ?? ActivePage) == page &&
            page?.StoreLocationRevision == revision && ActionTarget == target && library == CurrentExtensions &&
            entry.Enabled && ReferenceEquals(library.ExtensionPages.GetValueOrDefault(id), entry) && stillHere?.Invoke() != false;

        if (entry.HasAction && entry.Popup == null && ExtensionEntry.Page(id, entry.BackgroundWorker) != null &&
            extensionPopup?.Id != id && extensionPanel?.Id != id)
        {
            var request = ++extensionRequest;
            var overlayBefore = overlay.Children.Cast<UIElement>().FirstOrDefault();
            bool Current() => SameDocument() && request == extensionRequest &&
                overlay.Children.Cast<UIElement>().FirstOrDefault() == overlayBefore;
            // A hover or menu refresh may still be reading a different action.
            await readingWorkerActions;
            if (!Current()) return;
            await RefreshWorkerActions([id], Current);
            if (!Current()) return;
        }
        var state = ActionFor(entry);
        if (!state.Enabled) return;
        var popup = ExtensionEntry.Page(id, state.Popup);
        var panel = ExtensionEntry.Page(id, state.Panel);
        var panelOpen = extensionPanel is { AppliesHere: true } view && view.Id == id && view.Address == panel;
        if (panel != null && state.OpenPanelOnClick == true && !(panelOpen && popup != null))
            _ = ShowExtension(id, true, stillHere: SameDocument);
        else if (popup != null) _ = ShowExtension(id, false, anchor, stillHere: SameDocument);
        else if (panel != null && (!entry.HasAction || state.OpenPanelOnClick != false))
            _ = ShowExtension(id, true, stillHere: SameDocument);
        else if (entry.HasAction)
        {
            DismissOverlay();
            // WebView2 has no native equivalent of performAction. Do not
            // manufacture a click event or pass a tab to the service worker.
            const string reason = "WebView2 cannot run this extension’s click-only action.";
            var message = Design.Text(reason, "Muted", 12);
            message.TextWrapping = TextWrapping.Wrap;
            message.Margin = new Thickness(0, 5, 0, 8);
            var card = new StackPanel();
            card.Children.Add(Design.Text(entry.Name, "Ink", 14));
            card.Children.Add(message);
            if (panel != null)
                card.Children.Add(Design.Button("Open side panel", "Open side panel for " + entry.Name,
                    () => _ = ShowExtension(id, true, stillHere: SameDocument)));
            if (ExtensionEntry.Page(id, entry.Options) != null)
                card.Children.Add(Design.Button("Options", "Options for " + entry.Name,
                    () => _ = ShowExtension(id, true, options: true, stillHere: SameDocument)));
            card.Children.Add(Design.Button("Manage extensions", "Manage extensions", ManageExtensions));
            ShowExtensionCard(card, anchor, 280, id: id);
            Status(reason);
        }
        else if (ExtensionEntry.Page(id, entry.Options) != null) _ = ShowExtension(id, true, options: true, stillHere: SameDocument);
        else ShowSettingsCategory("Extensions");
    }

    private async void ShowExtensions(FrameworkElement? anchor)
    {
        if (!ExtensionButtonsVisible) { ShowSettingsCategory("Extensions"); return; }
        var request = ++extensionRequest;
        if (extensionMenu?.IsDescendantOf(overlay) == true) { DismissOverlay(); return; }
        anchor ??= LiveExtensionDoor;
        var library = CurrentExtensions;
        var tab = Active;
        var before = overlay.Children.Cast<UIElement>().FirstOrDefault();
        bool StillHere() => request == extensionRequest && ExtensionButtonsVisible && library == CurrentExtensions && Active == tab &&
            overlay.Children.Cast<UIElement>().FirstOrDefault() == before;
        try
        {
            if (await BrowserProfile() is not { IsInPrivateModeEnabled: false } profile || !StillHere()) return;
            var installed = await profile.GetBrowserExtensionsAsync();
            if (!StillHere()) return;
            DismissOverlay();
            var list = new StackPanel();
            extensionMenuButtons.Clear();
            list.Children.Add(Design.Text("Extensions", "Ink", 15));
            foreach (var item in installed.Where(item => item.IsEnabled))
            {
                var id = item.Id;
                if (!library.ExtensionPages.TryGetValue(id, out var entry))
                {
                    if (library.ExtensionFolders.TryGetValue(id, out var folder))
                        app.RegisterExtension(library, item, folder);
                    if (!library.ExtensionPages.TryGetValue(id, out entry))
                        library.ExtensionPages[id] = entry = new ExtensionEntry(Address.Clean(item.Name), null, null, null);
                }
                var row = new DockPanel { Margin = new Thickness(0, 3, 0, 3) };
                row.ContextMenu = ExtensionActions(library, id, entry, row);
                var access = Design.Button(Design.Icon("\uE72E", "Muted", 12), "Site access for " + entry.Name,
                    () => ShowExtensionSiteAccess(id, anchor));
                AutomationProperties.SetAutomationId(access, "ExtensionAccess-" + id);
                DockPanel.SetDock(access, Dock.Right);
                row.Children.Add(access);
                var pin = Design.Button(Design.Icon(entry.Pinned ? "\uE77A" : "\uE718", "Muted", 12),
                    (entry.Pinned ? "Unpin " : "Pin ") + entry.Name, () => PinExtension(id, entry, !entry.Pinned));
                DockPanel.SetDock(pin, Dock.Right);
                row.Children.Add(pin);
                var side = Design.Button(Design.Icon("\uE8A0", "Muted", 12), "Side panel for " + entry.Name,
                    () => _ = ShowExtension(id, true));
                DockPanel.SetDock(side, Dock.Right);
                row.Children.Add(side);
                if (ExtensionEntry.Page(id, entry.Options) != null)
                {
                    var options = Design.Button(Design.Icon("\uE713", "Muted", 12), "Options for " + entry.Name,
                        () => _ = ShowExtension(id, true, options: true));
                    DockPanel.SetDock(options, Dock.Right);
                    row.Children.Add(options);
                }
                var action = Design.Button("", "Run " + entry.Name, () => OpenExtension(id, entry, anchor));
                extensionMenuButtons[id] = (action, side);
                UpdateExtensionRow(library, id, entry, action, side);
                action.HorizontalContentAlignment = HorizontalAlignment.Left;
                row.Children.Add(action);
                list.Children.Add(row);
            }
            if (list.Children.Count == 1) list.Children.Add(Design.Text("No enabled extensions in this profile.", "Muted"));
            list.Children.Add(Design.Button("Add extension…", "Add extension…", () =>
            {
                DismissOverlay();
                OpenExtensionStore();
            }));
            list.Children.Add(Design.Button("Manage extensions", "Manage extensions", ManageExtensions));
            extensionMenu = new ScrollViewer { Content = list, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, MaxHeight = 420 };
            ShowExtensionCard(extensionMenu, anchor, 350);
            _ = RefreshWorkerActions();
        }
        catch (Exception error) when (error is InvalidOperationException or COMException or NotImplementedException)
        {
            if (StillHere()) Status(error.Message);
        }
    }

    private Action<PopupSize> ShowExtensionCard(FrameworkElement content, FrameworkElement? anchor, double width,
        PopupSize? size = null, string? id = null)
    {
        ShowCard(content, width: width);
        var card = (Border)overlay.Children[0];
        card.HorizontalAlignment = HorizontalAlignment.Left;
        // Crossing a monitor boundary can change the usable area without
        // invalidating layout, particularly at the same DPI.
        void Detach(object? sender, EventArgs args)
        {
            root.LayoutUpdated -= Place;
            LocationChanged -= Place;
            card.Unloaded -= Detach;
        }
        card.Unloaded += Detach;
        root.LayoutUpdated += Place;
        LocationChanged += Place;
        Place(null, EventArgs.Empty);
        return measured =>
        {
            if (size == measured) return;
            size = measured;
            Place(null, EventArgs.Empty);
        };

        void Place(object? sender, EventArgs args)
        {
            if (card.Parent != overlay) { Detach(sender, args); return; }
            const double frame = 16;
            var room = new Rect(root.RenderSize);
            ExtensionCell? cell = null;
            var edge = ExtensionCardEdge.Below;
            // Address commands have no clicked button. Resolve pins in this window
            // on each layout so reordering or unpinning also moves the open card.
            var live = id != null ? ExtensionAnchor(id) :
                anchor?.IsVisible == true && anchor.IsDescendantOf(root) ? anchor : LiveExtensionDoor;
            if (live?.IsDescendantOf(root) == true)
            {
                var at = live.TranslatePoint(new Point(), root);
                if (live.IsVisible && PresentationSource.FromVisual(live) != null &&
                    SiteCardWorkArea(live) is { Width: > 10, Height: > 10 } visible) room = visible;
                cell = new(at.X - room.X, at.Y - room.Y, live.ActualWidth, live.ActualHeight);
                for (DependencyObject? parent = live; parent != root && parent != null; parent = VisualTreeHelper.GetParent(parent))
                    if (AutomationProperties.GetAutomationId(parent) == "SidebarFooter")
                    {
                        edge = Prefs.SidebarOnRight ? ExtensionCardEdge.Left : ExtensionCardEdge.Right;
                        break;
                    }
            }
            card.Width = Math.Min(size?.Width + frame ?? width, Math.Max(1, room.Width - 10));
            card.MaxHeight = Math.Max(1, room.Height - 10);
            if (size != null) content.Height = Math.Clamp(size.Height, 0, Math.Max(0, card.MaxHeight - frame));
            var height = size == null ? Math.Min(card.ActualHeight, card.MaxHeight) : content.Height + frame;
            var (x, y) = ExtensionCardPlacement.At(room.Width, room.Height, card.Width, height, cell, edge);
            card.Margin = new Thickness(room.X + x, room.Y + y, 0, 0);
        }
    }
}
