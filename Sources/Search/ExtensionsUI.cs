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

    internal void ExtensionsChanged(ExtensionCatalog library)
    {
        foreach (var entry in library.ExtensionPages.Values)
            if (!entry.Enabled) entry.LiveAction = null;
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
        if (entry.LiveAction?.Badge is not { Length: > 0 } text) return mark;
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

    private static void ExtensionTip(Button button, ExtensionEntry entry)
    {
        button.IsEnabled = entry.LiveAction?.Enabled != false;
        ContextMenuService.SetShowOnDisabled(button, true);
        var label = string.IsNullOrWhiteSpace(entry.ActionLabel) ? entry.Name : entry.ActionLabel;
        var text = entry.LiveAction?.Badge is { Length: > 0 } badge ? $"{label} ({badge})" : label;
        button.ToolTip = text;
        AutomationProperties.SetHelpText(button, text);
    }

    internal void RefreshExtensionBadge(ExtensionCatalog library, string id, ExtensionEntry entry)
    {
        if (!ExtensionButtonsVisible || CurrentExtensions != library ||
            !extensionPinAnchors.TryGetValue(id, out var pin)) return;
        pin.Content = ExtensionMark(library, id, entry);
        ExtensionTip(pin, entry);
    }

    internal Image? ExtensionImage(ExtensionCatalog library, string id, ExtensionEntry entry, double size, bool actionArtwork)
    {
        var artwork = extensionArtwork.GetOrCreateValue(entry);
        BitmapSource? AtScale(DpiScale dpi)
        {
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
            {
                if (ExtensionEntry.IconParts(icon) is not { } parts ||
                    Path.GetExtension(parts[^1]).ToLowerInvariant() is not (".png" or ".ico" or ".jpg" or ".jpeg" or ".gif" or ".bmp" or ".webp")) continue;
                try
                {
                    using var stream = new MemoryStream(ImportFile.Read(Path.Combine(folder, Path.Combine(parts)), limit), writable: false);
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
                    ArgumentException or NotSupportedException or COMException or InvalidOperationException or FormatException) { }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or
            ArgumentException or NotSupportedException) { }
        return null;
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

    private ContextMenu ExtensionActions(ExtensionCatalog library, string id, ExtensionEntry entry, FrameworkElement anchor)
    {
        var actions = new List<(string, Action?)>
        {
            ((entry.Pinned ? "Unpin " : "Pin ") + entry.Name, () => PinExtension(id, entry, !entry.Pinned))
        };
        if (ExtensionEntry.Page(id, entry.Options) != null)
            actions.Add(("Options", () =>
            {
                if (CurrentExtensions == library && ReferenceEquals(library.ExtensionPages.GetValueOrDefault(id), entry))
                    _ = ShowExtension(id, true, options: true);
            }));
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

    private void OpenExtension(string id, ExtensionEntry entry, FrameworkElement? anchor, Func<bool>? stillHere = null)
    {
        if (!ExtensionButtonsVisible || !entry.Enabled || entry.LiveAction?.Enabled == false ||
            !ReferenceEquals(CurrentExtensions.ExtensionPages.GetValueOrDefault(id), entry)) return;
        if (ExtensionEntry.Page(id, entry.ActionPopup) != null) _ = ShowExtension(id, false, anchor, stillHere: stillHere);
        else if (ExtensionEntry.Page(id, entry.Panel) != null) _ = ShowExtension(id, true, stillHere: stillHere);
        else if (ExtensionEntry.Page(id, entry.Options) != null) _ = ShowExtension(id, true, options: true, stillHere: stillHere);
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
                var pin = Design.Button(Design.Icon(entry.Pinned ? "\uE77A" : "\uE718", "Muted", 12),
                    (entry.Pinned ? "Unpin " : "Pin ") + entry.Name, () => PinExtension(id, entry, !entry.Pinned));
                DockPanel.SetDock(pin, Dock.Right);
                row.Children.Add(pin);
                if (ExtensionEntry.Page(id, entry.Panel) != null)
                {
                    var side = Design.Button(Design.Icon("\uE8A0", "Muted", 12), "Side panel for " + entry.Name,
                        () => _ = ShowExtension(id, true));
                    DockPanel.SetDock(side, Dock.Right);
                    row.Children.Add(side);
                }
                if (ExtensionEntry.Page(id, entry.Options) != null)
                {
                    var options = Design.Button(Design.Icon("\uE713", "Muted", 12), "Options for " + entry.Name,
                        () => _ = ShowExtension(id, true, options: true));
                    DockPanel.SetDock(options, Dock.Right);
                    row.Children.Add(options);
                }
                var name = new StackPanel { Orientation = Orientation.Horizontal };
                var mark = ExtensionMark(library, id, entry);
                mark.Margin = new Thickness(0, 0, 8, 0);
                name.Children.Add(mark);
                name.Children.Add(Design.Text(entry.Name));
                var action = Design.Button(name, "Run " + entry.Name, () => OpenExtension(id, entry, anchor));
                ExtensionTip(action, entry);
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
            ShowExtensionCard(extensionMenu, anchor, 322);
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
        card.Unloaded += (_, _) => root.LayoutUpdated -= Place;
        root.LayoutUpdated += Place;
        Place(null, EventArgs.Empty);
        return measured =>
        {
            if (size == measured) return;
            size = measured;
            Place(null, EventArgs.Empty);
        };

        void Place(object? sender, EventArgs args)
        {
            if (card.Parent != overlay) { root.LayoutUpdated -= Place; return; }
            const double frame = 16;
            card.Width = Math.Min(size?.Width + frame ?? width, Math.Max(1, root.ActualWidth - 10));
            card.MaxHeight = Math.Max(1, root.ActualHeight - 10);
            if (size != null) content.Height = Math.Clamp(size.Height, 0, Math.Max(0, card.MaxHeight - frame));
            var height = size == null ? Math.Min(card.ActualHeight, card.MaxHeight) : content.Height + frame;
            ExtensionCell? cell = null;
            var edge = ExtensionCardEdge.Below;
            // Address commands have no clicked button. Resolve pins in this window
            // on each layout so reordering or unpinning also moves the open card.
            var live = id != null ? ExtensionAnchor(id) :
                anchor?.IsVisible == true && anchor.IsDescendantOf(root) ? anchor : LiveExtensionDoor;
            if (live?.IsDescendantOf(root) == true)
            {
                var at = live.TranslatePoint(new Point(), root);
                cell = new(at.X, at.Y, live.ActualWidth, live.ActualHeight);
                for (DependencyObject? parent = live; parent != root && parent != null; parent = VisualTreeHelper.GetParent(parent))
                    if (AutomationProperties.GetAutomationId(parent) == "SidebarFooter")
                    {
                        edge = Prefs.SidebarOnRight ? ExtensionCardEdge.Left : ExtensionCardEdge.Right;
                        break;
                    }
            }
            var (x, y) = ExtensionCardPlacement.At(root.ActualWidth, root.ActualHeight, card.Width, height, cell, edge);
            card.Margin = new Thickness(x, y, 0, 0);
        }
    }
}
