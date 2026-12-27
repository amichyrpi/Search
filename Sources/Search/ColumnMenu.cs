using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Automation;
using System.Windows.Controls.Primitives;

namespace Search.Windows;

internal sealed partial class BrowserWindow
{
    private bool OffersSpaceFolder => Prefs.UsesSpaces && !PrivateWindow && !Transient && !little;

    private void AttachColumnMenu(FrameworkElement region, bool strip)
    {
        // A placeholder lets WPF raise ContextMenuOpening on otherwise empty areas.
        region.ContextMenu = new ContextMenu();
        AutomationProperties.SetAutomationId(region.ContextMenu, strip ? "EmptyStripMenu" : "EmptySidebarMenu");
        region.ContextMenuOpening += (_, args) =>
        {
            if (args.Handled) return;
            var interactive = false;
            for (var hit = args.OriginalSource as DependencyObject; hit is Visual && hit != region;
                 hit = VisualTreeHelper.GetParent(hit))
            {
                if (hit is FrameworkElement { ContextMenu: not null }) return;
                interactive |= hit is ButtonBase or TextBoxBase or ScrollBar;
            }
            args.Handled = true;
            if (!interactive)
                Design.ShowMenu(region, MakeColumnMenu(strip, ReadColumnClipboard()), PlacementMode.MousePoint);
        };
    }

    private static string? ReadColumnClipboard()
    {
        try
        {
            if (Clipboard.GetText() is { Length: > 0 } text) return text;
            return Clipboard.GetData("UniformResourceLocatorW") switch
            {
                string address => address.TrimEnd('\0'),
                MemoryStream bytes when bytes.Length <= 8192 => Encoding.Unicode.GetString(bytes.ToArray()).TrimEnd('\0'),
                _ => null
            };
        }
        catch (ExternalException) { return null; }
    }

    internal static Uri? ColumnPasteTarget(string? text)
    {
        text = text?.Trim();
        if (string.IsNullOrEmpty(text) || text.Length >= 4096 ||
            text.Any(char.IsWhiteSpace) || text.Any(char.IsControl)) return null;
        if (Uri.TryCreate(text, UriKind.Absolute, out var exact) && exact.Scheme is "http" or "https" &&
            exact.Host.Length > 0 && exact.UserInfo.Length == 0) return exact;
        if (!text.Contains('.') || text.StartsWith('.') || text.EndsWith('.')) return null;
        if (!Address.TryNavigate(text, out var address) ||
            address.Scheme is not ("http" or "https") || !address.Host.Contains('.')) return null;
        return address;
    }

    internal ContextMenu MakeColumnMenu(bool strip, string? copied)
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
        if (ColumnPasteTarget(copied) is { } address)
        {
            commands.Add(("", null));
            commands.Add(("Paste and Go", () => OpenTab(address.AbsoluteUri)));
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

    private async void AskFolderFromSpace()
    {
        if (!OffersSpaceFolder) return;
        var space = browser.Space;
        var next = AnotherSpaceInProfile(space);
        var detail = next is null ? "This space stays open because it is the last one in its profile." :
            "Search will save the folder and then close and remove this space." + SeparateStoreNotice(space);
        if (MessageBox.Show(this, $"Save the pinned and open pages in “{space.Name}” to a bookmarks folder?\n\n{detail}",
                "Convert space to folder", MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel) !=
            MessageBoxResult.OK || closed || browser.Space != space || !OffersSpaceFolder) return;
        await ConvertActiveSpaceToFolder();
    }

    internal async Task<bool> ConvertActiveSpaceToFolder()
    {
        if (closed || !OffersSpaceFolder) return false;
        var space = browser.Space;
        var next = AnotherSpaceInProfile(space);
        if (next != null && !space.Tabs.ToArray().All(CanCloseDocument)) return false;
        if (closed || browser.Space != space || Library.AddSpaceBookmarkFolder(space) == null) return false;
        var storeRemoved = next == null || !browser.Session.Spaces.Contains(next) || await RemoveSpaceFromWindow(space, next);
        if (!closed)
        {
            BookmarksChanged();
            Status(storeRemoved ? $"“{space.Name}” is in your bookmarks." :
                $"“{space.Name}” is in your bookmarks. Its separate sign-in store could not be removed.");
        }
        return true;
    }

    private Workspace? AnotherSpaceInProfile(Workspace space) =>
        browser.Session.Spaces.FirstOrDefault(row => row != space && row.Profile == space.Profile);
}
