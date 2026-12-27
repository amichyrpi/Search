using System.Windows.Automation;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;

namespace Search.Windows;

internal sealed partial class BrowserWindow
{
    private bool OffersSpaceFolder => CanConvertSpaceToFolder(browser.Space);

    private bool CanConvertSpaceToFolder(Workspace space) =>
        !closed && Prefs.UsesSpaces && !PrivateWindow && !Transient && !little && browser.Session.Spaces.Contains(space);

    private static string SpaceToFolderTitle(Workspace space) => $"Convert “{space.Name}” to Folder…";

    private void AddSpaceConversionMenu(Button button, Workspace space)
    {
        if (CanConvertSpaceToFolder(space))
            button.ContextMenu = Design.Menu([(SpaceToFolderTitle(space), () => AskFolderFromSpace(space))]);
    }

    private void AskFolderFromSpace() => AskFolderFromSpace(browser.Space);

    private async void AskFolderFromSpace(Workspace space)
    {
        if (!CanConvertSpaceToFolder(space)) return;
        var pages = SpaceFolders.Pages(space).Count;
        var what = pages switch
        {
            0 => "Save an empty bookmarks folder.",
            1 => "Save this space's pinned and open page to a bookmarks folder.",
            _ => $"Save this space's {pages:N0} pinned and open pages to a bookmarks folder."
        };
        var detail = AnotherSpaceInProfile(space) is null ? "This space stays open because it is the last one in its profile." :
            "Search will save the folder and then close and remove this space." + SeparateStoreNotice(space);
        if (MessageBox.Show(this, $"{what}\n\n{detail}", SpaceToFolderTitle(space),
                MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel) != MessageBoxResult.OK)
            return;
        await ConvertSpaceToFolder(space);
    }

    internal async Task<bool> ConvertSpaceToFolder(Workspace space)
    {
        if (!CanConvertSpaceToFolder(space)) return false;
        if (AnotherSpaceInProfile(space) != null && !space.Tabs.ToArray().All(CanCloseDocument)) return false;
        if (!CanConvertSpaceToFolder(space) || app.Library(space.Profile).AddSpaceBookmarkFolder(space) == null) return false;
        var next = AnotherSpaceInProfile(space);
        var storeRemoved = next == null || await RemoveSpaceFromWindow(space, next);
        if (!closed)
        {
            if (CurrentProfile == App.ProfileName(space.Profile)) BookmarksChanged();
            else app.Dirty();
            Status(storeRemoved ? $"“{space.Name}” is in your bookmarks." :
                $"“{space.Name}” is in your bookmarks. Its separate sign-in store could not be removed.");
        }
        return true;
    }

    private Workspace? AnotherSpaceInProfile(Workspace space) =>
        browser.Session.Spaces.FirstOrDefault(row => row != space && row.Profile == space.Profile);

    internal void ShowBookmarkSpaceCard(Library library, BookmarkNode folder)
    {
        if (!CanConvertBookmarkFolder || !folder.IsFolder || !BookmarkIsCurrent(library, folder)) return;
        DismissOverlay();
        var iconsInUse = SpaceRows.Select(space => space.Icon).ToHashSet(StringComparer.Ordinal);
        var draft = new Workspace { Icon = SpaceIcons.FirstOrDefault(icon => !iconsInUse.Contains(icon.Symbol)).Symbol ?? "briefcase" };
        var card = new StackPanel();
        AutomationProperties.SetAutomationId(card, "BookmarkSpaceCard");
        var icon = Design.Button(SpaceSymbol(draft, false, 20, false, "Ink"), "Choose space icon", () => { });
        icon.Margin = new Thickness(0, 0, 0, 10);
        icon.Width = 44;
        icon.Height = 40;
        icon.HorizontalAlignment = HorizontalAlignment.Center;
        icon.Click += (_, _) => Design.ShowMenu(icon, Design.Menu(SpaceIcons.Select<(string Symbol, string Name, string Glyph), (string, Action?)>(choice =>
            (choice.Name, () =>
            {
                draft.Icon = choice.Symbol;
                icon.Content = SpaceSymbol(draft, false, 20, false, "Ink");
            }))));
        card.Children.Add(icon);
        var headline = Design.Text("New space", "Ink", 13);
        headline.FontWeight = FontWeights.SemiBold;
        headline.HorizontalAlignment = HorizontalAlignment.Center;
        card.Children.Add(headline);
        AddCaption("Its own tabs.");

        var name = Design.Entry("New space name", folder.Label);
        name.Margin = new Thickness(0, 11, 0, 11);
        card.Children.Add(name);
        TextBlock? detail = null;
        var choices = Design.Segmented("Sign-ins for the new space", "Signed in", "Signed out", false, separate =>
        {
            draft.SeparateSignIns = separate;
            if (detail != null) detail.Text = separate ? "Its own cookies and sign-ins, starting from none." :
                "Signed in wherever your other spaces are.";
        });
        choices.HorizontalAlignment = HorizontalAlignment.Center;
        card.Children.Add(choices);
        detail = AddCaption("Signed in wherever your other spaces are.");

        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 12, 0, 12) };
        var cancel = Design.ActionPill("Cancel", "Cancel new space", DismissOverlay);
        cancel.Margin = new Thickness(0, 0, 6, 0);
        actions.Children.Add(cancel);
        var create = Design.ActionPill("Create", "Create space from folder", Create, filled: true);
        actions.Children.Add(create);
        card.Children.Add(actions);
        name.TextChanged += (_, _) => create.IsEnabled = !string.IsNullOrWhiteSpace(name.Text);
        name.PreviewKeyDown += (_, args) =>
        {
            if (args.Key != Key.Enter || Keyboard.Modifiers != ModifierKeys.None) return;
            args.Handled = true;
            Create();
        };
        var source = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
        var folderIcon = Symbols.Draw("folder", "Muted", 22);
        folderIcon.HorizontalAlignment = HorizontalAlignment.Center;
        source.Children.Add(folderIcon);
        var folderLabel = Design.Text(folder.Label, "Muted", 11);
        folderLabel.TextAlignment = TextAlignment.Center;
        folderLabel.TextTrimming = TextTrimming.CharacterEllipsis;
        source.Children.Add(folderLabel);
        card.Children.Add(source);
        ShowCard(card, width: 290, dim: true, padding: 16);
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            if (!name.IsVisible) return;
            name.Focus();
            name.SelectAll();
        });

        TextBlock AddCaption(string value)
        {
            var label = Design.Text(value, "Muted", 11);
            label.TextAlignment = TextAlignment.Center;
            label.TextWrapping = TextWrapping.Wrap;
            label.Margin = new Thickness(0, 4, 0, 0);
            card.Children.Add(label);
            return label;
        }

        void Create()
        {
            if (string.IsNullOrWhiteSpace(name.Text)) return;
            if (!BookmarkIsCurrent(library, folder) || !CanConvertBookmarkFolder)
            {
                DismissOverlay();
                return;
            }
            if (ConvertBookmarkFolderToSpace(library, folder, name.Text, draft.Icon, draft.SeparateSignIns))
                DismissOverlay();
        }
    }
}
