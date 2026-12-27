using System.Windows.Automation;
using System.Windows.Controls.Primitives;

namespace Search.Windows;

internal sealed partial class BrowserWindow
{
    private void AttachColumnMenu(FrameworkElement region, bool strip)
    {
        // A placeholder lets WPF raise ContextMenuOpening on otherwise empty areas.
        region.ContextMenu = new ContextMenu();
        AutomationProperties.SetAutomationId(region.ContextMenu, strip ? "EmptyStripMenu" : "EmptySidebarMenu");
        region.ContextMenuOpening += (_, args) =>
        {
            if (args.Handled) return;
            var interactive = false;
            // The title can report a Run, which belongs to the text content
            // tree. Follow it back to the label before walking up to the tab.
            for (var hit = args.OriginalSource as DependencyObject; hit != null && hit != region; hit = MenuParent(hit))
            {
                if (ContextMenuService.GetContextMenu(hit) != null) return;
                interactive |= hit is ButtonBase or TextBoxBase or ScrollBar;
            }
            args.Handled = true;
            if (!interactive)
                Design.ShowMenu(region, MakeColumnMenu(strip,
                    () => AddressFieldMenu.Read(Clipboard.GetDataObject, preferLink: true)), PlacementMode.MousePoint);
        };
    }

    private static DependencyObject? MenuParent(DependencyObject hit) => hit switch
    {
        ContentElement content => ContentOperations.GetParent(content) ?? (content as FrameworkContentElement)?.Parent,
        Visual visual => VisualTreeHelper.GetParent(visual),
        _ => null
    };

    internal static Uri? ColumnPasteTarget(string? text)
    {
        text = text?.Trim();
        if (text is not { Length: > 0 and < 4096 }) return null;
        var target = Address.Pasted(text);
        if (target == null || text.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
            text.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) return target;
        return target.IdnHost.Contains('.') && !text.StartsWith('.') && !text.EndsWith('.') ? target : null;
    }

    internal ContextMenu MakeColumnMenu(bool strip, Func<string?> readClipboard)
    {
        var reopen = Shortcuts.First(key => key.Id == "reopen");
        var commands = new List<(string, Action?)>
        {
            ("New Tab", LaunchNewTab),
            (AddressReopenTitle("Reopen Closed Tab") ?? "Reopen Closed Tab", () => ReopenPages())
        };
        if (!strip && !PrivateWindow && !Transient && Prefs.PinFolders && !browser.HidesPins)
        {
            commands.Add(("New Folder", () => CreatePinFolder()));
            commands.Add(("New Live Folder…", () => AskForFeed()));
        }
        if (ColumnPasteTarget(readClipboard()) != null)
        {
            commands.Add(("", null));
            commands.Add(("Paste and Go", () =>
            {
                if (!closed && ColumnPasteTarget(readClipboard()) is { } address)
                    OpenTab(Address.ForCopy(address));
            }));
        }
        commands.Add(("", null));
        if (!strip)
            commands.Add((FoldCommands.foldTitle(!top, RestingFolded,
                (Prefs.FoldToIcons || Prefs.NarrowStrip) && !Prefs.HideSidebarUntilHover, icons), Fold));
        if (OffersPinless) commands.Add((browser.PinlessTitle, TogglePinless));
        if (OffersSpaceFolder)
            commands.Add(($"Convert “{browser.Space.Name}” to Folder…", AskFolderFromSpace));
        commands.Add((strip ? "Tab Settings…" : "Sidebar Settings…", () => ShowSettingsCategory("Tabs")));
        var menu = Design.Menu(commands);
        ((MenuItem)menu.Items[1]).InputGestureText = Prefs.Shortcuts.GetValueOrDefault(reopen.Id, reopen.Default);
        return menu;
    }
}
