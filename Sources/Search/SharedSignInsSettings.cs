using System.Windows.Automation;
using System.Windows.Automation.Peers;

namespace Search.Windows;

internal sealed record SignInChange(bool Share, string? KeepStore = null);

internal sealed partial class WpfSettings
{
    private void SharedSignInsRow()
    {
        if (browser.PrivateWindow || browser.Transient) return;
        var manage = Design.Button(Design.Text("Manage sites…"), "Manage shared sign-ins", Open);
        AutomationProperties.SetAutomationId(manage, "signins.manage");
        manage.IsEnabled = Prefs.UsesSpaces;
        Row("Shared sign-ins", manage, subrow: Prefs.UsesSpaces
            ? "Choose which sites share their sign-ins across spaces in this profile."
            : "Turn on Spaces to manage shared sign-ins.");

        void Open()
        {
            if (!Prefs.UsesSpaces || browser.IsClosed) return;
            var profile = browser.CurrentProfile;
            var store = browser.CurrentSignInStore;
            bool CurrentScope() => !browser.IsClosed && Prefs.UsesSpaces && browser.Active?.Private != true &&
                browser.CurrentProfile == profile && browser.CurrentSignInStore == store;

            var dialog = new Window
            {
                Owner = browser, Title = "Shared sign-ins", Width = Math.Min(590, SystemParameters.WorkArea.Width),
                Height = Math.Min(620, SystemParameters.WorkArea.Height), MinWidth = 390, MinHeight = 430,
                WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false,
                FontFamily = Design.SmallText
            };
            Design.Apply(dialog, Prefs.Look);
            Design.Use(dialog, Window.BackgroundProperty, "Ground");
            var content = new SharedSignInsSettings(
                () => CurrentScope() ? browser.SignInSitesAsync() : throw new InvalidOperationException(),
                ConfirmSite,
                (site, change) => CurrentScope() ? browser.SetSharedSignInAsync(site, change.Share, change.KeepStore) : Task.FromResult(false),
                () => dialog.DialogResult = false);
            dialog.Content = content;
            dialog.Loaded += async (_, _) => await content.RefreshAsync();
            dialog.ShowDialog();

            async Task<SignInChange?> ConfirmSite(string site, bool share)
            {
                if (!CurrentScope()) return null;
                SignInKeeper? keeper = null;
                if (!share)
                {
                    try { keeper = await browser.SignInKeeperAsync(site); }
                    catch (Exception error) when (BrowserWindow.SignInFailure(error))
                    {
                        // Stopping replication does not require opening the stores.
                    }
                }
                if (!CurrentScope() || !dialog.IsVisible) return null;
                if (keeper != null) return ChooseHowToStop(dialog, site, keeper);

                var action = share ? "Share this sign-in?" : "Stop sharing this sign-in?";
                var detail = share
                    ? "Search uses this space's cookies first, then the profile store, then the first space with cookies. Cookie changes, including signing out, can affect every space in this profile."
                    : "Existing cookies stay in each space. Future cookie changes stay in each store.";
                return MessageBox.Show(dialog, $"{site}\n\n{detail}", action,
                    MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel) == MessageBoxResult.OK
                    ? new(share) : null;
            }
        }
    }

    private SignInChange? ChooseHowToStop(Window owner, string site, SignInKeeper keeper)
    {
        var prompt = new Window
        {
            Owner = owner, Title = $"Stop sharing {site}?", Width = 480, SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            FontFamily = Design.SmallText
        };
        Design.Apply(prompt, Prefs.Look);
        Design.Use(prompt, Window.BackgroundProperty, "Ground");
        var content = new StackPanel { Margin = new Thickness(18) };
        var detail = Design.Text("Stop Sharing keeps the existing copies of this session. Signing out may still end that session everywhere. " +
            $"Separate Spaces keeps the cookies in {keeper.Place} and clears this site's cookies from the other stores in this profile.",
            "Ink", 13);
        detail.TextWrapping = TextWrapping.Wrap;
        content.Children.Add(detail);
        var buttons = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
        SignInChange? answer = null;
        var cancel = Design.Button("Cancel", "Cancel", () => prompt.DialogResult = false, "Wash");
        cancel.IsCancel = cancel.IsDefault = true;
        buttons.Children.Add(cancel);
        AddChoice("Stop Sharing", new(false));
        AddChoice("Separate Spaces", new(false, keeper.Store));
        content.Children.Add(buttons);
        prompt.Content = content;
        prompt.ShowDialog();
        return answer;

        void AddChoice(string title, SignInChange choice)
        {
            var button = Design.Button(title, title, () => { answer = choice; prompt.DialogResult = true; }, "Wash");
            button.Margin = new Thickness(8, 0, 0, 0);
            buttons.Children.Add(button);
        }
    }
}

internal sealed class SharedSignInsSettings : Grid
{
    private readonly TextBox search = Design.Entry("Find a site");
    private readonly StackPanel list = new();
    private readonly TextBlock status = Message("");
    private readonly Button refresh;
    private readonly Func<Task<IReadOnlyList<SignInSite>>> read;
    private readonly Func<string, bool, Task<SignInChange?>> confirm;
    private readonly Func<string, SignInChange, Task<bool>> save;
    private IReadOnlyList<SignInSite> sites = [];
    private string? notice;
    private bool busy;

    internal SharedSignInsSettings(Func<Task<IReadOnlyList<SignInSite>>> read, Func<string, bool, Task<SignInChange?>> confirm,
        Func<string, SignInChange, Task<bool>> save, Action close)
    {
        this.read = read;
        this.confirm = confirm;
        this.save = save;
        Margin = new Thickness(18);
        KeyboardNavigation.SetTabNavigation(this, KeyboardNavigationMode.Cycle);
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        RowDefinitions.Add(new RowDefinition());
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var header = new StackPanel();
        var scope = Message("Sharing is off by default. Search shares only cookies for the chosen site across spaces in this profile. " +
            "Cookie changes, including sign-out, can affect those spaces. Private browsing is excluded.");
        scope.Margin = new Thickness(0, 0, 0, 8);
        header.Children.Add(scope);
        var stopping = Message("Stopping sharing keeps existing sign-ins and new cookie changes stay in each store. " +
            "Spaces that use the same store still share all sign-ins.");
        stopping.Margin = new Thickness(0, 0, 0, 12);
        header.Children.Add(stopping);

        var field = new Grid();
        var hint = Design.Text("Find a site", "Muted", 13);
        hint.IsHitTestVisible = false;
        hint.Margin = new Thickness(8, 0, 0, 0);
        field.Children.Add(search);
        field.Children.Add(hint);
        search.TextChanged += (_, _) =>
        {
            hint.Visibility = search.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            RenderSites();
        };
        search.PreviewKeyDown += (_, args) =>
        {
            if (args.Key != Key.Escape || search.Text.Length == 0) return;
            search.Clear();
            args.Handled = true;
        };
        search.Loaded += (_, _) => search.Focus();
        refresh = Design.Button("Refresh", "Refresh sites", async () => await RefreshAsync(), "Wash");
        refresh.Margin = new Thickness(8, 0, 0, 0);
        Grid.SetColumn(refresh, 1);
        var searchRow = new Grid { Margin = new Thickness(0, 0, 0, 8) };
        searchRow.ColumnDefinitions.Add(new ColumnDefinition());
        searchRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        searchRow.Children.Add(field);
        searchRow.Children.Add(refresh);
        header.Children.Add(searchRow);

        status.Margin = new Thickness(0, 0, 0, 8);
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        header.Children.Add(status);
        Children.Add(header);

        var scroll = new ScrollViewer
        {
            Content = list, Focusable = false, VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };
        AutomationProperties.SetName(scroll, "Sites in this profile");
        SetRow(scroll, 1);
        Children.Add(scroll);

        var footer = new StackPanel { Margin = new Thickness(0, 12, 0, 0) };
        var separate = Message("For separate sign-ins, open the spaces menu and create a space with separate sign-ins in this profile.");
        separate.Margin = new Thickness(0, 0, 0, 8);
        footer.Children.Add(separate);
        var done = Design.Button("Done", "Close shared sign-ins", close, "Wash");
        done.IsCancel = true;
        done.HorizontalAlignment = HorizontalAlignment.Right;
        footer.Children.Add(done);
        SetRow(footer, 2);
        Children.Add(footer);
        SetStatus("Reading sites…");
    }

    internal Task RefreshAsync() => ReadSitesAsync(refresh);

    private async Task ReadSitesAsync(FrameworkElement trigger, SignInSite? change = null)
    {
        if (busy) return;
        busy = true;
        var returnFocus = trigger.IsKeyboardFocused && search.Focus();
        refresh.IsEnabled = list.IsEnabled = false;
        var saving = false;
        try
        {
            if (change != null)
            {
                saving = true;
                if (await confirm(change.Site, !change.Shared) is not { } choice) return;
                SetStatus("Saving…");
                if (!await save(change.Site, choice))
                {
                    if (choice.KeepStore != null) await Read();
                    SetStatus("Couldn't change sharing. Refresh the list and try again.");
                    return;
                }
                sites = sites.Select(site => site.Site == change.Site ? site with { Shared = choice.Share } : site).ToArray();
                saving = false;
            }
            else SetStatus("Reading sites…");
            await Read();
            notice = null;
        }
        catch (Exception error) when (BrowserWindow.SignInFailure(error))
        {
            SetStatus(saving ? "Couldn't change sharing. Refresh the list and try again." : "Couldn't read sites. Select Refresh to try again.");
        }
        finally
        {
            busy = false;
            refresh.IsEnabled = list.IsEnabled = true;
            var restore = returnFocus && search.IsKeyboardFocused;
            var replacement = RenderSites(restore ? change?.Site : null);
            if (restore && change == null) refresh.Focus();
            else if (restore) replacement?.Focus();
        }

        async Task Read() => sites = (await read()).Where(site => site.Shared || site.CookieCount > 0)
            .OrderBy(site => site.Site, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private CheckBox? RenderSites(string? focusSite = null)
    {
        CheckBox? replacement = null;
        var words = search.Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var matches = sites.Where(site => words.All(word => site.Site.Contains(word, StringComparison.OrdinalIgnoreCase) ||
            site.Places.Any(place => place.Contains(word, StringComparison.CurrentCultureIgnoreCase)))).ToArray();
        list.Children.Clear();
        AddGroup("Shared with every space", matches.Where(site => site.Shared));
        AddGroup("Other sites", matches.Where(site => !site.Shared));
        UpdateStatus(notice ?? (sites.Count == 0 ? "No sites with cookies yet. Open a site, then select Refresh."
            : matches.Length == 0 ? "No sites match your search." : ""));
        return replacement;

        void AddGroup(string title, IEnumerable<SignInSite> group)
        {
            var card = new StackPanel();
            foreach (var site in group)
            {
                if (card.Children.Count != 0)
                {
                    var divider = Design.Line();
                    divider.Margin = new Thickness(12, 0, 12, 0);
                    card.Children.Add(divider);
                }
                var detail = site.CookieCount == 0 ? "No cookies yet"
                    : site.CookieCount == 1 ? "1 cookie" : $"{site.CookieCount} cookies";
                if (site.Places.Count != 0) detail += " · " + string.Join(", ", site.Places.OrderBy(place => place, StringComparer.CurrentCultureIgnoreCase));
                var toggle = Design.Toggle($"Share sign-in for {site.Site} across spaces", site.Shared);
                AutomationProperties.SetHelpText(toggle, detail);
                toggle.Checked += Changed;
                toggle.Unchecked += Changed;
                if (focusSite == site.Site) replacement = toggle;

                var focus = new Trigger { Property = IsKeyboardFocusWithinProperty, Value = true };
                focus.Setters.Add(new Setter(Border.BorderBrushProperty, new DynamicResourceExtension("Ink")));
                var focusStyle = new Style(typeof(Border));
                focusStyle.Triggers.Add(focus);
                var switchFrame = new Border
                {
                    Child = toggle, Style = focusStyle, Padding = new Thickness(3), Margin = new Thickness(10, 0, 0, 0),
                    BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10), VerticalAlignment = VerticalAlignment.Center
                };
                DockPanel.SetDock(switchFrame, Dock.Right);
                var labels = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
                var name = Design.Text(site.Site, "Ink", 13);
                name.TextWrapping = TextWrapping.Wrap;
                labels.Children.Add(name);
                labels.Children.Add(Message(detail));
                var row = new DockPanel { Margin = new Thickness(12, 8, 12, 8) };
                row.Children.Add(switchFrame);
                row.Children.Add(labels);
                card.Children.Add(row);

                async void Changed(object sender, RoutedEventArgs args)
                {
                    if (toggle.IsChecked == site.Shared) return;
                    toggle.IsChecked = site.Shared;
                    await ReadSitesAsync(toggle, site);
                }
            }
            if (card.Children.Count == 0) return;
            var heading = Design.Text(title, "Ink", 12.5);
            heading.FontWeight = FontWeights.SemiBold;
            heading.Margin = new Thickness(0, 3, 0, 6);
            list.Children.Add(heading);
            var border = new Border
            {
                Child = card, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8),
                Margin = new Thickness(0, 0, 0, 10)
            };
            Design.Use(border, Border.BorderBrushProperty, "Hairline");
            list.Children.Add(border);
        }
    }

    private void SetStatus(string text)
    {
        notice = text;
        UpdateStatus(text);
    }

    private void UpdateStatus(string text)
    {
        if (status.Text == text) return;
        status.Text = text;
        status.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        UIElementAutomationPeer.CreatePeerForElement(status)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    private static TextBlock Message(string text)
    {
        var label = Design.Text(text, "Ink", 12);
        label.TextWrapping = TextWrapping.Wrap;
        return label;
    }
}
