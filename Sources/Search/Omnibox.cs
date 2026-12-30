using System.Net.Http;
using System.Runtime.InteropServices;
using System.Windows.Automation;
using System.Windows.Documents;
using System.Windows.Media.Effects;
using System.Windows.Threading;

namespace Search.Windows;

internal sealed partial class BrowserWindow
{
    internal Func<IDataObject?> AddressClipboard { get; set; } = Clipboard.GetDataObject;

    private CancellationTokenSource? addressLookup;
    private ListBox? addressOffers;
    private bool switchMode;
    private bool cyclingRecent;
    private bool launching;
    private string launchDraft = "";
    private History.Ending? completion;
    private SearchSite? siteOffer, siteChip;
    private (string Profile, SearchEngine Engine, string? Site)? suggestionSource;
    private IReadOnlyList<string> engineWords = [];
    private Button? siteButton, siteBadge;
    private TextBlock? addressPrompt, switcherNote;
    private Border? addressSurface;
    private StackPanel? addressStack;
    private string addressDraft = "";
    private bool previewingOffer;
    private bool deletingAddress;
    private CompletionText? hint;

    // Keep the suggested suffix outside TextBox.Text so selecting and copying never include it.
    private sealed class CompletionText(TextBox field) : Adorner(field)
    {
        internal string Suffix { get; set; } = "";

        protected override void OnRender(DrawingContext drawing)
        {
            if (Suffix.Length == 0 || !field.IsKeyboardFocused || field.SelectionLength != 0 ||
                field.CaretIndex != field.Text.Length) return;
            var caret = field.GetRectFromCharacterIndex(field.CaretIndex);
            if (caret.IsEmpty || caret.X >= field.ActualWidth) return;
            var text = new FormattedText(Suffix, System.Globalization.CultureInfo.CurrentUICulture,
                FlowDirection.LeftToRight, new Typeface(field.FontFamily, field.FontStyle, field.FontWeight, field.FontStretch),
                field.FontSize, field.Foreground, null, TextOptions.GetTextFormattingMode(field), VisualTreeHelper.GetDpi(field).PixelsPerDip);
            drawing.PushClip(new RectangleGeometry(new Rect(0, 0, field.ActualWidth, field.ActualHeight)));
            drawing.PushOpacity(.48);
            drawing.DrawText(text, new Point(caret.X, caret.Y + (caret.Height - text.Height) / 2));
            drawing.Pop();
            drawing.Pop();
        }
    }

    private void SetCompletion(History.Ending? value)
    {
        completion = value;
        if (hint == null)
        {
            if (address is { IsLoaded: true } field) AttachCompletion(field);
            return;
        }
        hint.Suffix = value?.Suffix ?? "";
        hint.InvalidateVisual();
    }

    // Most visits to Home never display a suffix. Only attach an adorner
    // when there is text to draw, including offers ready before Loaded.
    private void AttachCompletion(TextBox field)
    {
        if (hint != null || address != field || completion is not { Suffix.Length: > 0 } ending ||
            AdornerLayer.GetAdornerLayer(field) is not { } layer) return;
        var suffix = new CompletionText(field) { IsHitTestVisible = false, Suffix = ending.Suffix };
        hint = suffix;
        layer.Add(suffix);
        field.SelectionChanged += (_, _) => suffix.InvalidateVisual();
        field.IsKeyboardFocusedChanged += (_, _) => suffix.InvalidateVisual();
    }

    internal bool FloatingAddressVisible => address != null && addressFloating;
    internal bool AddressEditorOpen => address != null;
    internal bool Launching => launching;
    internal enum OfferKind { Place, Bookmark, Open, Pin, Search, Searched, Suggested, Command, Blank, Extension }
    private record Offer(string Label, string Detail, Action Choose, OfferKind Kind = OfferKind.Place,
        string? Url = null, string? Preview = null);

    private string? WordsToCarry() => address != null && !string.IsNullOrWhiteSpace(addressDraft) &&
        (switchMode || launching || addressDraft != FieldAddress()) ? addressDraft : null;

    private string FieldAddress()
    {
        if (peek == null && Active?.Url == Address.Blank) return Active.Draft;
        return RestAddress(peek?.Tab ?? Active) is { } link ? Address.Displayed(link) : "";
    }

    internal void LaunchNewTab() => LaunchNewTab(allowFloating: true);

    private void LaunchNewTab(bool allowFloating)
    {
        if (launching) { DismissOverlay(); return; }
        var privateLaunch = Prefs.NewTabsPrivate && Active?.Private != true;
        if (!allowFloating || !Prefs.FloatingNewTab || privateLaunch || Active is not { Url: not Address.Blank } || peek != null)
        {
            var home = Prefs.HomePage.Length == 0 ? Address.Blank : Address.Resolve(Prefs.HomePage, Prefs.Engine).AbsoluteUri;
            var fromDraft = privateLaunch && WordsToCarry() == null ? launchDraft : "";
            var opened = OpenTab(home, Active?.Private == true, focus: true);
            if (fromDraft.Length > 0 && opened.Url == Address.Blank)
            {
                opened.Draft = fromDraft;
                launchDraft = "";
            }
            return;
        }
        var words = WordsToCarry() ?? launchDraft;
        launchDraft = "";
        switchMode = false;
        addressFloating = true;
        OpenAddressBox("Search or enter an address", words, newTab: true);
    }

    internal void FocusAddress(bool floating)
    {
        var carry = WordsToCarry();
        switchMode = false;
        addressFloating = floating || !Prefs.AlwaysShowAddress || !Prefs.AddressAbovePage && (barHidden || icons) ||
            (PaneAddressAnchor ?? addressAnchor) is null;
        OpenAddressBox("Search or enter an address", carry ?? FieldAddress(), editingPeek: carry == null ? peek : null);
    }

    private void OpenSwitcher()
    {
        if (switchMode && address != null) { DismissOverlay(); (peek ?? ActivePage)?.FocusPage(); return; }
        var carry = WordsToCarry();
        addressFloating = true;
        OpenAddressBox("Switch tab", carry ?? "", switching: true);
    }

    private void OpenAddressBox(string title, string initial, bool newTab = false, bool switching = false,
        TabPage? editingPeek = null, Button? tabRow = null)
    {
        DismissOverlay();
        peekInField = editingPeek;
        launching = newTab;
        switchMode = switching;
        addressDraft = initial;
        var barAnchor = tabRow ?? PaneAddressAnchor ?? addressAnchor;
        var anchored = !addressFloating && barAnchor is { IsLoaded: true, IsVisible: true };
        addressFloating = !anchored;
        var box = Design.Entry(title, initial);
        box.BorderThickness = new Thickness(0);
        box.Background = Brushes.Transparent;
        box.MinHeight = 0;
        box.FontSize = anchored ? 12 : Omnibox.FieldFontSize;
        box.FontFamily = Design.SmallText;
        box.Padding = AddressTextPadding;
        box.FlowDirection = FlowDirection.LeftToRight;
        box.SelectionOpacity = SystemParameters.HighContrast ? 1 : .15;
        if (SystemParameters.HighContrast)
        {
            box.SelectionBrush = SystemColors.HighlightBrush;
            box.SelectionTextBrush = SystemColors.HighlightTextBrush;
        }
        else Design.Use(box, TextBox.SelectionBrushProperty, "Ink");
        AutomationProperties.SetAutomationId(box, "AddressEditor");
        address = box;
        AddHandler(Mouse.PreviewMouseDownEvent, new MouseButtonEventHandler(OutsideAddress), handledEventsToo: true);
        UpdateHomeField();
        box.Loaded += (_, _) => AttachCompletion(box);
        box.PreviewMouseWheel += (_, args) =>
        {
            if (!box.IsKeyboardFocused || box.ExtentWidth <= box.ViewportWidth) return;
            box.ScrollToHorizontalOffset(Math.Clamp(box.HorizontalOffset - args.Delta / 3d, 0, box.ExtentWidth - box.ViewportWidth));
            args.Handled = true;
        };
        DataObject.AddCopyingHandler(box, (_, args) =>
        {
            if (switchMode || launching || args.IsDragDrop || RestAddress(peekInField?.Tab ?? Active) is not { } link) return;
            if (Address.Copied(box.Text, box.SelectionStart, box.SelectionLength, link, fullField: true) is { } original)
            {
                args.DataObject.SetData(DataFormats.UnicodeText, original);
                args.DataObject.SetData(DataFormats.Text, original);
            }
        });
        AddressFieldMenu.Attach(box, () => address == box && IsActive, target =>
        {
            if (switchMode && Active?.Url != Address.Blank) launching = true;
            CommitAddress(Address.ForCopy(target), typed: true);
        }, () => AddressClipboard());
        var stack = new StackPanel();
        addressStack = stack;
        var editor = new DockPanel { LastChildFill = true };
        siteBadge = Design.Button("", "Stop searching this site", ClearSiteSearch, "Wash");
        siteBadge.MinHeight = siteBadge.Height = 22;
        siteBadge.Padding = new Thickness(8, 0, 8, 0);
        siteBadge.Margin = new Thickness(0, 0, 6, 0);
        siteBadge.Tag = new CornerRadius(7);
        siteBadge.MaxWidth = 160;
        siteBadge.Focusable = false;
        siteBadge.Visibility = Visibility.Collapsed;
        AutomationProperties.SetAutomationId(siteBadge, "AddressSiteChip");
        DockPanel.SetDock(siteBadge, Dock.Left);
        editor.Children.Add(siteBadge);
        var entry = new Grid { ClipToBounds = true };
        editor.Children.Add(entry);
        entry.Children.Add(box);
        addressPrompt = Design.Placeholder(box, "", "AddressHint");
        entry.Children.Add(addressPrompt);

        var suggestions = new StackPanel();
        siteButton = Design.Button(Design.Text(""), "Search a site", () =>
            TakeSiteOffer());
        siteButton.Padding = new Thickness(12, 9, 12, 9);
        siteButton.Tag = new CornerRadius(9);
        siteButton.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        siteButton.Focusable = false;
        siteButton.Visibility = Visibility.Collapsed;
        AutomationProperties.SetAutomationId(siteButton, "AddressSiteOffer");
        suggestions.Children.Add(siteButton);
        var offers = new ListBox
        {
            BorderThickness = new Thickness(0), Background = Brushes.Transparent, MaxHeight = 330,
            Focusable = false, IsTabStop = false, Padding = new Thickness(0), Visibility = Visibility.Collapsed
        };
        ScrollViewer.SetHorizontalScrollBarVisibility(offers, ScrollBarVisibility.Disabled);
        ScrollViewer.SetVerticalScrollBarVisibility(offers, ScrollBarVisibility.Auto);
        AutomationProperties.SetName(offers, switchMode ? "Open tabs" : "Address suggestions");
        addressOffers = offers;
        suggestions.Children.Add(offers);
        if (switching)
        {
            switcherNote = Design.Text("", "Muted", 13);
            switcherNote.Margin = new Thickness(12, 9, 12, 9);
            switcherNote.Visibility = Visibility.Collapsed;
            suggestions.Children.Add(switcherNote);
        }
        if (anchored)
            ShowInlineAddress(barAnchor!, box, editor, MakeAddressSuggestions(suggestions, inline: true), tabRow != null);
        else
            ShowFloatingAddress(stack, box, editor, suggestions);
        var editing = !switchMode && !newTab && Active?.Url == Address.Blank ? Active : null;
        box.TextChanged += (_, _) =>
        {
            UpdateAddressPrompt();
            if (previewingOffer || address != box) return;
            addressDraft = box.Text;
            if (tabRow != null && (string.IsNullOrWhiteSpace(addressDraft) || addressDraft == initial))
            {
                addressLookup?.Cancel();
                SetCompletion(null);
                siteOffer = null;
                PaintAddressSite();
                SetOffers([]);
                return;
            }
            if (editing != null && editing == Active && editing.Url == Address.Blank) editing.Draft = box.Text;
            _ = LoadOffers(box.Text, !deletingAddress);
        };
        if (!anchored) InstallHomeSites(stack, box);
        if (!anchored && editing != null && editingPeek == null)
            box.LostKeyboardFocus += RecoverHomeKeys;
        box.PreviewKeyDown += (_, args) =>
        {
            deletingAddress = args.Key is Key.Back or Key.Delete;
            var key = args.Key == Key.System ? args.SystemKey : args.Key;
            args.Handled = AddressKey(key, Keyboard.Modifiers);
            if (deletingAddress)
                _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, () => deletingAddress = false);
        };
        offers.PreviewMouseLeftButtonDown += (_, args) =>
        {
            if (ItemsControl.ContainerFromElement(offers, args.OriginalSource as DependencyObject) is ListBoxItem)
                args.Handled = true;
        };
        offers.PreviewMouseLeftButtonUp += (_, args) =>
        {
            if (ItemsControl.ContainerFromElement(offers, args.OriginalSource as DependencyObject) is ListBoxItem { Tag: Offer item })
            {
                item.Choose();
                args.Handled = true;
            }
        };
        UpdateAddressPrompt();
        // A restored draft was assigned before TextChanged was attached.
        if (switchMode || newTab || initial.Length != 0 && (editing != null || initial != FieldAddress()))
            _ = LoadOffers(initial);
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            if (address != box || closed || editing != null && editing != Active) return;
            box.Focus();
            if (box.Text != initial) return;
            if (editing != null && initial == editing.Draft && initial.Length > 0) box.CaretIndex = box.Text.Length;
            else box.SelectAll();
        });
    }

    private void TakeSiteOffer()
    {
        if (!Prefs.SearchesSites || siteOffer == null || address == null) return;
        siteChip = siteOffer;
        if (address.Text.Length == 0) _ = LoadOffers("");
        else address.Clear();
        address.Focus();
    }

    private void ClearSiteSearch()
    {
        siteChip = null;
        if (address == null) return;
        ShowOfferPreview(null);
        _ = LoadOffers(addressDraft);
        address.Focus();
    }

    private void UpdateAddressPrompt()
    {
        if (addressPrompt == null || address == null) return;
        addressPrompt.Text = siteChip is { } site ? "Search " + site.Name :
            switchMode ? "Switch to an open tab" : !addressFloating || Active?.Url == Address.Blank ? "Enter a web address" :
            launching ? "New tab: enter a web address" : "This tab: enter a web address";
        AutomationProperties.SetItemStatus(address, addressPrompt.Text);
    }

    internal bool AddressKey(Key key, ModifierKeys modifiers = ModifierKeys.None)
    {
        if (address is not { } box || addressOffers is not { } offers) return false;
        if (FocusHomeSite(key, modifiers)) return true;
        if (key == Key.Tab && modifiers == ModifierKeys.None && Prefs.SearchesSites && siteOffer != null) { TakeSiteOffer(); return true; }
        if (key == Key.Back && box.Text.Length == 0 && siteChip != null)
        {
            ClearSiteSearch();
            return true;
        }
        if (box.Text != addressDraft && box.SelectionLength > 0 &&
            box.SelectionStart + box.SelectionLength == box.Text.Length)
        {
            if (key is Key.Back or Key.Delete)
            {
                offers.SelectedIndex = -1;
                ShowOfferPreview(null);
                if (modifiers == ModifierKeys.None) return true;
            }
            if (key == Key.Right && modifiers == ModifierKeys.None)
            {
                addressDraft = box.Text;
                box.CaretIndex = box.Text.Length;
                _ = LoadOffers(addressDraft);
                return true;
            }
        }
        // Preserve Windows Ctrl+Backspace for a word. The shifted gesture
        // removes the prefix, including any preview that we just rolled back.
        if (key == Key.Back && modifiers == (ModifierKeys.Control | ModifierKeys.Shift))
        {
            SetCompletion(null);
            AddressFieldMenu.DeleteToStart(box);
            return true;
        }
        if (completion is { } ending && box.SelectionLength == 0 && box.CaretIndex == box.Text.Length)
        {
            if (key is Key.Tab or Key.Right && modifiers == ModifierKeys.None)
            {
                box.Text += ending.Suffix;
                box.CaretIndex = box.Text.Length;
                return true;
            }
            if (key == Key.Delete && modifiers == ModifierKeys.None) { SetCompletion(null); return true; }
        }
        if (key is Key.Down or Key.Up && modifiers == ModifierKeys.None ||
            key == Key.Tab && modifiers is ModifierKeys.None or ModifierKeys.Shift && (switchMode || offers.Items.Count > 0))
        {
            MoveOffer(key == Key.Up || key == Key.Tab && modifiers.HasFlag(ModifierKeys.Shift) ? -1 : 1);
            return true;
        }
        if (key != Key.Enter) return false;
        if (!switchMode && modifiers.HasFlag(ModifierKeys.Control))
            SubmitAddress(addressDraft, forceSearch: false, aside: true, front: modifiers.HasFlag(ModifierKeys.Shift));
        else if (!switchMode && modifiers.HasFlag(ModifierKeys.Shift) && SubmitAlternateSearch(addressDraft))
            return true;
        else if (offers.SelectedItem is ListBoxItem { Tag: Offer item }) item.Choose();
        else if (completion != null && box.SelectionLength == 0 && box.CaretIndex == box.Text.Length)
            CommitAddress(completion.Url, typed: true);
        else if (!switchMode) SubmitAddress(addressDraft, forceSearch: false);
        else if (string.IsNullOrWhiteSpace(addressDraft)) { DismissOverlay(); (peek ?? ActivePage)?.FocusPage(); }
        else SubmitSwitcherFallback(addressDraft);
        return true;
    }

    private void SubmitSwitcherFallback(string words)
    {
        if (Active?.Url != Address.Blank) launching = true;
        SubmitAddress(words, forceSearch: false);
    }

    internal void SubmitAddress(string value, bool forceSearch, bool aside = false, bool front = false)
    {
        if (address != null && string.IsNullOrWhiteSpace(value))
        {
            RefuseAddress("Enter a web address or search first.");
            return;
        }
        if (siteChip != null)
        {
            if (siteChip.Url(value) is { } site) CommitAddress(site.AbsoluteUri, aside, front: front);
            return;
        }
        if (!aside && !switchMode && !forceSearch && Prefs.AddressBarCommands &&
            AddressCommands.Exact(value, Prefs.UsesSpaces) is { } command)
        {
            RunAddressAlias(command);
            return;
        }
        if (!forceSearch && Address.OtherApp(value, _ => true) is { } protocol)
        {
            _ = HandOffTyped(protocol, value, aside, front);
            return;
        }
        var destination = forceSearch ? Address.Resolve(value, Prefs.Engine, true) :
            Address.Destination(value, Prefs.Engine, Library.SiteSearches);
        CommitAddress(Address.ForCopy(destination), aside,
            !forceSearch && HTTPSGuess.WasGuessed(value, destination) ? destination : null, front,
            typed: !forceSearch && Address.TryNavigate(value.Trim(), out _));
        (peek ?? ActivePage)?.FocusPage();
    }

    private async Task HandOffTyped(Uri protocol, string value, bool aside, bool front)
    {
        var editor = address;
        var page = Active;
        var opened = await App.OpenTypedProtocol(protocol);
        if (closed || page != Active || address != editor || editor != null && addressDraft != value) return;
        if (!opened) { SubmitAddress(value, forceSearch: true, aside, front); return; }
        launching = false;
        DismissOverlay();
    }

    private void CommitAddress(string url, bool aside = false, Uri? guess = null, bool front = false, bool typed = false)
    {
        if (Address.IsInternal(url))
        {
            launching = false;
            launchDraft = "";
            DismissOverlay();
            Navigate(url);
            return;
        }
        if (!launching && !aside && peekInField != null && peekInField == peek &&
            Uri.TryCreate(url, UriKind.Absolute, out var link) && link.Scheme is "http" or "https")
        {
            DismissOverlay();
            if (guess != null) MarkHTTPSGuess(peek.Tab, guess);
            peek.Navigate(Address.WithoutCredentials(link));
            peek.FocusPage();
            return;
        }
        if (!launching && !aside) { Navigate(url, guess, typed); return; }
        var newTab = launching;
        launching = false;
        launchDraft = "";
        var isPrivate = Active?.Private == true;
        DismissOverlay();
        if (aside && !newTab)
        {
            OpenTab(url, isPrivate, foreground: front, guess: guess, typed: typed);
            return;
        }
        var tab = browser.LaunchTab(url, isPrivate);
        if (guess != null) MarkHTTPSGuess(tab, guess);
        SetTypedAddress(tab, url, typed);
        tab.Title = MarkdownFileName(url);
        Draw();
        app.Dirty();
    }

    internal bool SubmitAlternateSearch(string input)
    {
        if (Prefs.AlternateSearchEngine is not { } alternate) return false;
        if (string.IsNullOrWhiteSpace(input) || SearchEngine.Expand(alternate.Template, input.Trim()) is not { } destination)
        {
            RefuseAddress("This search engine could not open the search.");
            return true;
        }
        CommitAddress(destination.AbsoluteUri);
        (peek ?? ActivePage)?.FocusPage();
        return true;
    }

    private async Task LoadOffers(string text, bool complete = true)
    {
        SetCompletion(null);
        if (address != null) AutomationProperties.SetHelpText(address, "");
        if (addressSurface != null)
            Design.Use(addressSurface, Border.BorderBrushProperty, addressFloating ? "FieldEdge" : "Hover");
        addressLookup?.Cancel();
        var cancellation = new CancellationTokenSource();
        addressLookup = cancellation;
        var token = cancellation.Token;
        try
        {
            var visits = AddressIsPrivate ? null : VisitLibrary;
            siteOffer = !Prefs.SearchesSites || switchMode || siteChip != null ? null : SiteSearch.Match(text, Library.SiteSearches,
                visits?.History, visits != null ? Library.LearnedSearches : null);
            var question = switchMode || siteChip == null && Prefs.AddressBarCommands && text.TrimStart().StartsWith('>') ? null :
                EngineSuggest.Question(text, Prefs, AddressIsPrivate, Library.SiteSearches, siteChip, app.IsTest);
            if (question == null) ClearEngineWords();
            PaintAddressSite();
            if (siteChip is { } chip)
            {
                var offers = new List<Offer>();
                if (chip.Url(text) is { } query)
                    offers.Add(new Offer(text.Trim(), "", () => CommitAddress(query.AbsoluteUri), OfferKind.Search, query.AbsoluteUri));
                if (visits != null)
                    foreach (var past in visits.PastSearches(chip).Where(word =>
                        word.StartsWith(text.Trim(), StringComparison.OrdinalIgnoreCase) &&
                        !word.Equals(text.Trim(), StringComparison.OrdinalIgnoreCase)).Take(text.Trim().Length == 0 ? 5 : 3))
                        if (chip.Url(past) is { } url)
                            offers.Add(new Offer(past, "", () => CommitAddress(url.AbsoluteUri), OfferKind.Searched, url.AbsoluteUri));
                SetOffers(offers);
                if (question != null) await SuggestWords(offers, text, question, token);
                return;
            }
            if (!switchMode && Prefs.AddressBarCommands && text.TrimStart().StartsWith('>'))
            {
                var query = text.TrimStart()[1..].Trim();
                var terms = Fuzzy.Words(query);
                var commands = AddressMenuEntries().Concat(AddressSettingsEntries()).Select(command => (Command: command,
                        Rank: AddressCommands.MenuRank(terms, command.Title, command.Id, command.Keywords)))
                    .Where(item => item.Rank >= 0).OrderByDescending(item => item.Rank)
                    .Select(item => AddressCommandOffer(item.Command));
                var offers = commands.Take(12).ToList();
                SetOffers(offers, selectFirst: true);
                await AddExtensionAddressOffers(offers, query, token, 12 - offers.Count, selectFirst: offers.Count == 0);
                return;
            }
            if (switchMode)
            {
                var words = text.Trim();
                IEnumerable<Workspace> switchSpaces = Prefs.UsesSpaces ? browser.Session.Spaces : [browser.Space];
                var tabs = switchSpaces.SelectMany(space => space.Tabs.Select(tab => (Space: space, Tab: tab)))
                    .Where(entry => entry.Tab != Active && entry.Tab.Url != Address.Blank &&
                        !browser.Hides(entry.Tab) && entry.Tab.Private == (Active?.Private == true) &&
                        MatchesSwitcher(entry.Tab, words))
                    .OrderByDescending(entry => entry.Tab.LastUsed)
                    .Take(words.Length == 0 ? 6 : 3)
                    .Select(entry => new Offer(entry.Tab.Label, Address.Pretty(entry.Tab.Url), () =>
                    {
                        DismissOverlay();
                        if (!Prefs.UsesSpaces && entry.Space != browser.Space) return;
                        browser.SwitchSpace(entry.Space);
                        var tab = entry.Tab.SharedPinKey is { } key
                            ? entry.Space.Tabs.FirstOrDefault(tab => tab.SharedPinKey == key) : entry.Tab;
                        if (tab == null) return;
                        TakeLiveTwin(tab);
                        browser.Select(tab);
                        Draw();
                        ActivePage?.FocusPage();
                        app.Dirty();
                    }, entry.Tab.IsPin ? OfferKind.Pin : OfferKind.Open, entry.Tab.Url)).ToList();
                if (words.Length != 0 && MakeSwitcherFallback(words) is { } fallback) tabs.Add(fallback);
                if (switcherNote != null)
                {
                    switcherNote.Text = words.Length == 0 ? "No other tabs open" : "No open tab matches";
                    switcherNote.Visibility = tabs.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
                }
                SetOffers(tabs, selectFirst: true);
                return;
            }

            if (string.IsNullOrWhiteSpace(text))
            {
                var start = new List<Offer>();
                if (launching)
                {
                    start.Add(new Offer("Open blank tab", "", () => RunAddressCommand("blankTab"), OfferKind.Blank));
                    if (Prefs.RecentInNewTab && visits != null)
                    {
                        foreach (var visit in History.Recent(visits.History, browser.Space.Tabs, isPrivate: false))
                            start.Add(Place(visit.Title, visit.Url));
                    }
                }
                SetOffers(start, selectFirst: launching);
                return;
            }

            var matches = new List<Offer>();
            var candidates = new List<(string Url, bool Bookmark)>();
            var exact = Prefs.AddressBarCommands ? AddressCommands.Exact(text, Prefs.UsesSpaces) : null;
            var shown = new HashSet<string>(StringComparer.Ordinal);
            if (launching && Prefs.FindOpenTabsOnLaunch)
            {
                foreach (var tab in History.TabOffers(text, browser.DrawnTabs, Active))
                {
                    shown.Add(History.Identity(tab.Url));
                    var pretty = tab.PrettyAddress;
                    if (complete && matches.Count == 0 && exact == null && text.Length < pretty.Length &&
                        pretty.StartsWith(text, StringComparison.OrdinalIgnoreCase))
                        SetCompletion(new(pretty[text.Length..], tab.Url));
                    matches.Add(new Offer(tab.Label, pretty, () =>
                    {
                        if (!browser.Space.Tabs.Contains(tab)) return;
                        launching = false;
                        launchDraft = "";
                        Select(tab);
                    }, tab.IsPin ? OfferKind.Pin : OfferKind.Open, tab.Url));
                }
            }
            var hasTab = matches.Count > 0;
            var searches = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (visits != null)
                foreach (var place in History.Places(Library, text, Prefs.BookmarksAfterHistory, visits))
                {
                    var key = History.Identity(place.Url);
                    if (shown.Add(key))
                    {
                        var bookmark = Library.Bookmarks.Any(item => item.Url == place.Url);
                        if (!bookmark && PriorSearch(place.Url) is { } past)
                        {
                            if (past.Template == Prefs.Engine.Template && past.Words.Equals(text.Trim(), StringComparison.OrdinalIgnoreCase) ||
                                !searches.Add(past.Template + " " + past.Words)) continue;
                            matches.Add(new Offer(past.Words, past.Name, () => CommitAddress(place.Url), OfferKind.Searched, place.Url));
                            continue;
                        }
                        candidates.Add((place.Url, bookmark || text.Length == 1 &&
                            !visits.History.Exists(visit => visit.Key == key)));
                        matches.Add(Place(place.Label, place.Url, bookmark));
                    }
                }
            if (complete && !hasTab && exact == null) SetCompletion(History.Completion(text, candidates));
            var isAddress = Address.TryNavigate(text.Trim(), out _);
            var pick = hasTab || Prefs.ReturnTakesTop && matches.Count > 0 && !isAddress && completion == null;
            if (!isAddress)
                AddSearchOffers(matches, text);
            if (Prefs.AddressBarCommands && (matches.Count != 0 || exact != null))
                AddCommandOffers(matches, text, exact);
            // In a blank pane typing replaces the six recent buttons with matching
            // open tabs, including older ones. Taking a row moves the live page.
            if (!launching && peek == null && Active is { Url: Address.Blank } blank && browser.Space.Panes.Count > 1)
            {
                var open = SplitCandidates(blank, text.Trim()).Select(tab =>
                    new Offer(tab.Label, tab.PrettyAddress, () =>
                    {
                        if (Active == blank) BringIntoSplit(blank, tab);
                    }, OfferKind.Open, tab.Url)).ToArray();
                if (open.Length > 0)
                {
                    matches.RemoveAll(item => open.Any(row => row.Url == item.Url));
                    matches.InsertRange(0, open);
                    pick = Prefs.ReturnTakesTop && !isAddress && completion == null;
                }
            }
            SetOffers(matches, selectFirst: exact == null && pick);
            if (matches.Count != 0)
                await AddExtensionAddressOffers(matches, text, token);
            if (token.IsCancellationRequested) return;
            if (exact == null && question != null) await SuggestWords(matches, text, question, token);
            else ClearEngineWords();
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException or IOException) { }
        finally
        {
            if (addressLookup == cancellation) addressLookup = null;
            cancellation.Dispose();
        }
    }

    private static bool MatchesSwitcher(Tab tab, string words) =>
        words.Length == 0 || tab.Label.Contains(words, StringComparison.OrdinalIgnoreCase) ||
        (string.IsNullOrEmpty(tab.Name) && tab.Title?.Contains(words, StringComparison.OrdinalIgnoreCase) == true) ||
        tab.PrettyAddress.Contains(words, StringComparison.OrdinalIgnoreCase);

    private Offer? MakeSwitcherFallback(string words)
    {
        var isAddress = Address.TryNavigate(words, out var link);
        var target = isAddress ? link : Keyword.Match(words, Library.SiteSearches) is { } keyword
            ? SearchEngine.Expand(keyword.Template, keyword.Words) : SearchEngine.Expand(Prefs.Engine.Template, words);
        if (target == null) return null;
        var where = Active?.Url == Address.Blank ? "this tab" : "a new tab";
        return new Offer(Address.Clean(words), (isAddress ? "Open in " : "Search in ") + where, () => SubmitSwitcherFallback(words),
            isAddress ? OfferKind.Place : OfferKind.Search, target.AbsoluteUri);
    }

    private async Task SuggestWords(List<Offer> matches, string text, Uri target, CancellationToken token)
    {
        if (addressOffers is not { } list) return;
        var source = Source();
        if (suggestionSource != source) ClearEngineWords();
        suggestionSource = source;
        var words = text.Trim();
        Add(EngineSuggest.Continuing(engineWords, words));

        var phrases = await EngineSuggest.Ask(target, words, SearchRequests(source.Profile, IsCurrent), token, app.IsTest);
        if (phrases == null || !IsCurrent() || list.SelectedIndex >= matches.Count) return;
        engineWords = phrases;
        while (list.Items.Count > matches.Count) list.Items.RemoveAt(list.Items.Count - 1);
        Add(phrases);

        (string Profile, SearchEngine Engine, string? Site) Source()
        {
            var page = launching ? null : peekInField ?? ActivePage;
            return (page?.RuntimeProfile ?? CurrentSignInStore, Prefs.Engine, siteChip?.Template);
        }
        bool IsCurrent() => !token.IsCancellationRequested && addressOffers == list && addressDraft == text &&
            !switchMode && Source() == source &&
            EngineSuggest.Question(text, Prefs, AddressIsPrivate, Library.SiteSearches, siteChip, app.IsTest) == target;

        void Add(IEnumerable<string> phrases)
        {
            var shown = matches.Select(match => match.Label).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var phrase in phrases.Where(shown.Add))
            {
                var targetUrl = siteChip is { } chip ? chip.Url(phrase) : SearchEngine.Expand(source.Engine.Template, phrase);
                if (targetUrl != null)
                    list.Items.Add(MakeOfferRow(new Offer(Address.Clean(phrase), "",
                        () => CommitAddress(targetUrl.AbsoluteUri), OfferKind.Suggested, targetUrl.AbsoluteUri)));
            }
            list.Visibility = list.Items.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        }
    }

    private void ClearEngineWords()
    {
        suggestionSource = null;
        engineWords = [];
    }

    private bool AddressIsPrivate => PrivateWindow || Active?.Private == true || peekInField?.Tab.Private == true;

    private Offer Place(string title, string url, bool bookmarked = false)
    {
        var (lead, detail) = Omnibox.PlaceWords(title, Address.Pretty(url));
        var preview = Uri.TryCreate(url, UriKind.Absolute, out var address) ? Address.Editable(address) : url;
        return new Offer(lead, detail, () => CommitAddress(url), bookmarked ? OfferKind.Bookmark : OfferKind.Place, url, preview);
    }

    private void AddSearchOffers(List<Offer> matches, string text)
    {
        var words = Address.Clean(text);
        if (Keyword.Match(text.Trim(), Library.SiteSearches) is { } keyword &&
            SearchEngine.Expand(keyword.Template, keyword.Words) is { } destination)
        {
            var prefix = text.TrimStart().Split((char[]?)null, 2)[0] + " ";
            var name = prefix.TrimEnd();
            var site = SiteSearch.Shortcuts(Library.SiteSearches).FirstOrDefault(candidate =>
                candidate.Aliases.Contains(name, StringComparer.OrdinalIgnoreCase)) ??
                new SearchSite(name, SiteSearch.BareHost(keyword.Template) ?? name, keyword.Template);
            matches.Add(new Offer(words, site.Name, () => CommitAddress(destination.AbsoluteUri), OfferKind.Search, destination.AbsoluteUri));
            if (AddressIsPrivate) return;
            foreach (var past in VisitLibrary.PastSearches(site).Where(word =>
                word.StartsWith(keyword.Words, StringComparison.OrdinalIgnoreCase) &&
                !word.Equals(keyword.Words, StringComparison.OrdinalIgnoreCase)).Take(3))
                if (site.Url(past) is { } found)
                    matches.Add(new Offer(prefix + past, "", () => CommitAddress(found.AbsoluteUri), OfferKind.Searched, found.AbsoluteUri));
            return;
        }
        matches.Add(new Offer(words, Prefs.Engine.Name, () => SubmitAddress(text, false), OfferKind.Search,
            SearchEngine.Expand(Prefs.Engine.Template, text.Trim())?.AbsoluteUri));
    }

    private (string Words, string Name, string Template)? PriorSearch(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var link)) return null;
        if (SiteSearch.Words(link, Prefs.Engine.Template) is { } query) return (query, Prefs.Engine.Name, Prefs.Engine.Template);
        foreach (var site in SiteSearch.Shortcuts(Library.SiteSearches).Concat(SiteSearch.BuiltIn).Concat(Library.LearnedSearches))
            if (SiteSearch.Words(link, site.Template) is { } words) return (words, site.Name, site.Template);
        return null;
    }

    private void AddCommandOffers(List<Offer> items, string text, AddressCommands.Alias? exact)
    {
        var known = exact ?? AddressCommands.Near(text, Prefs.UsesSpaces);
        if (known is not null)
        {
            var hint = Shortcuts.FirstOrDefault(shortcut => shortcut.Id == known.Id)?.Default ?? "";
            var offer = new Offer(known.Title, Prefs.Shortcuts.GetValueOrDefault(known.Id, hint), () => RunAddressAlias(known),
                OfferKind.Command);
            if (exact is not null) items.Insert(0, offer); else items.Add(offer);
        }
        var commands = AddressMenuEntries().Where(command => !AddressCommands.RepresentsAlias(command.Id, known?.Id));
        items.AddRange(AddressCommands.Listed(text, commands.Concat(AddressSettingsEntries()), item => item.Title, item => item.Id,
            keywords: item => item.Keywords).Select(AddressCommandOffer));
    }

    private IEnumerable<AddressMenuEntry> AddressSettingsEntries() =>
        WpfSettings.PageNames.Select(page => new AddressMenuEntry("", page + " Settings", () => ShowSettingsCategory(page)));

    private bool CanOfferAddressExtensions => !closed && Prefs.AddressBarCommands && !ProxyWindows.Active &&
        ExtensionButtonsVisible && peek?.Tab.Private != true;

    private async Task AddExtensionAddressOffers(List<Offer> offers, string text, CancellationToken token,
        int room = 3, bool selectFirst = false)
    {
        if (room == 0 || !CanOfferAddressExtensions || addressOffers is not { } list) return;
        var library = CurrentExtensions;
        var tab = Active;
        var page = peek ?? ActivePage;
        var source = page?.Source;
        var revision = page?.StoreLocationRevision;
        var draft = addressDraft;
        bool InContext() => CanOfferAddressExtensions && CurrentExtensions == library && Active == tab &&
            (peek ?? ActivePage) == page && page?.Source == source && page?.StoreLocationRevision == revision;
        bool InField() => !token.IsCancellationRequested && addressOffers == list && addressDraft == draft && InContext();
        try
        {
            // Only explicit palette searches inspect already running workers.
            // Never send the query to an extension or wake one while typing.
            if (draft.TrimStart().StartsWith('>') && InField())
            {
                var ids = AddressCommands.WorkerCandidates(text, library.ExtensionPages).ToArray();
                if (ids.Length > 0)
                {
                    await Task.Delay(120, token);
                    await readingWorkerActions.WaitAsync(token);
                    if (!InField()) return;
                    await RefreshWorkerActions(ids).WaitAsync(token);
                    if (!InField()) return;
                }
            }
            var matches = AddressCommands.Extensions(text, library.ExtensionPages, int.MaxValue, includeDisabled: true,
                actionFor: ActionFor).ToArray();
            if (matches.Length == 0) return;
            if (await BrowserProfile() is not { IsInPrivateModeEnabled: false } profile || !InField()) return;
            var installed = await profile.GetBrowserExtensionsAsync();
            if (!InField()) return;
            var enabled = installed.ToDictionary(extension => extension.Id, extension => extension.IsEnabled);
            var remaining = Math.Min(3, room);
            foreach (var (id, entry) in matches)
            {
                bool SameEntry() => ReferenceEquals(entry, library.ExtensionPages.GetValueOrDefault(id));
                if (!SameEntry() || !enabled.TryGetValue(id, out var running)) continue;
                entry.Enabled = running;
                if (!running) continue;
                var offer = new Offer("Open " + entry.Name, "", () =>
                {
                    if (!InField() || !SameEntry() || !entry.Enabled) return;
                    RunAddressCommand(() => OpenExtension(id, entry, null,
                        () => InContext() && address == null && SameEntry()));
                }, OfferKind.Extension);
                offers.Add(offer);
                list.Items.Add(MakeOfferRow(offer));
                if (--remaining == 0) break;
            }
            if (list.Items.Count == 0) return;
            list.Visibility = Visibility.Visible;
            if (selectFirst) list.SelectedIndex = 0;
        }
        catch (Exception error) when (error is InvalidOperationException or COMException or NotImplementedException or OperationCanceledException) { }
    }

    private Offer AddressCommandOffer(AddressMenuEntry command) => new(command.Title, command.Shortcut, () =>
    {
        if (!Prefs.AddressBarCommands) return;
        var current = command.Id.Length == 0 ? command : AddressMenuEntries().FirstOrDefault(entry =>
            entry.Id == command.Id && entry.Title == command.Title);
        if (current != null) RunAddressCommand(current.Run);
    }, OfferKind.Command);

    private void RunAddressCommand(string id) => RunAddressCommand(() => ExecuteCommand(id));

    private void RunAddressAlias(AddressCommands.Alias alias) => RunAddressCommand(() => ExecuteAddressAlias(alias));

    internal void ExecuteAddressAlias(AddressCommands.Alias alias)
    {
        if (closed || !Prefs.AddressBarCommands || alias.Id == "newSpace" && !Prefs.UsesSpaces) return;
        if (alias.Id == "newTab") LaunchNewTab(allowFloating: false);
        else ExecuteCommand(alias.Id);
    }

    private void RunAddressCommand(Action action)
    {
        launching = false;
        DismissOverlay();
        action();
    }

    private void SetOffers(IEnumerable<Offer> items, bool selectFirst = false)
    {
        if (addressOffers is not { } list) return;
        list.Items.Clear();
        foreach (var item in items) list.Items.Add(MakeOfferRow(item));
        list.Visibility = list.Items.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (list.Items.Count == 0) return;
        if (selectFirst) list.SelectedIndex = 0;
        list.ScrollIntoView(list.Items[0]);
    }

    private void MoveOffer(int direction)
    {
        if (addressOffers is not { } list || list.Items.Count == 0)
            return;
        SetCompletion(null);
        var current = list.SelectedIndex < 0 && direction < 0 ? list.Items.Count : list.SelectedIndex;
        var next = current + direction;
        list.SelectedIndex = cyclingRecent ? (next + list.Items.Count) % list.Items.Count :
            next < 0 || next >= list.Items.Count ? -1 : next;
        ShowOfferPreview((list.SelectedItem as ListBoxItem)?.Tag as Offer);
        if (list.SelectedItem != null) list.ScrollIntoView(list.SelectedItem);
    }

    private void ShowOfferPreview(Offer? offer)
    {
        if (address is not { } field) return;
        var text = offer?.Preview ?? offer?.Label ?? addressDraft;
        if (field.Text == text) return;
        previewingOffer = true;
        try
        {
            field.SetCurrentValue(TextBox.TextProperty, text);
            var start = text.StartsWith(addressDraft, StringComparison.OrdinalIgnoreCase) ? addressDraft.Length :
                offer == null ? text.Length : 0;
            field.Select(start, text.Length - start);
            field.ScrollToHorizontalOffset(0);
        }
        finally { previewingOffer = false; }
    }

    private void ShowCard(FrameworkElement content, FrameworkElement? anchor = null, double width = 400, bool dim = false,
        bool? trailing = null, double padding = 7)
    {
        bookmarkRead?.Cancel();
        bookmarkRead = null;
        CloseExtensionPopup();
        overlay.Children.Clear();
        overlay.Visibility = Visibility.Visible;
        overlay.Background = dim && Active?.Url != Address.Blank
            ? new SolidColorBrush(Color.FromArgb(29, 0, 0, 0)) : Brushes.Transparent;
        overlay.MouseDown -= OutsideCard;
        overlay.MouseDown += OutsideCard;
        var card = new Border
        {
            CornerRadius = new CornerRadius(11), BorderThickness = new Thickness(1), Padding = new Thickness(padding),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top,
            Width = Math.Min(width, Math.Max(240, ActualWidth - 30)), MaxHeight = Math.Max(180, ActualHeight - 35),
            Margin = new Thickness(0, dim ? Math.Min(ActualHeight * .20, 130) : 33, 0, 0), Child = content,
            Effect = new DropShadowEffect { BlurRadius = 21, ShadowDepth = 5, Opacity = .17 }
        };
        Design.Use(card, Border.BackgroundProperty, "Ground");
        Design.Use(card, Border.BorderBrushProperty, "Hairline");
        if (trailing is { } alignAtEnd && anchor?.IsLoaded == true && anchor.IsDescendantOf(root))
        {
            AutomationProperties.SetAutomationId(card, "SiteCard");
            // Keep the text out of the shadow bitmap, including at fractional DPI.
            card.Effect = null;
            card.HorizontalAlignment = HorizontalAlignment.Left;
            overlay.Children.Add(AddressMotion.WithShadow(card, 21, .17, 5));
            FollowSiteCard(card, anchor, width, alignAtEnd);
            return;
        }
        if (trailing != null) AutomationProperties.SetAutomationId(card, "SiteCard");
        overlay.Children.Add(card);
        if (anchor?.IsLoaded == true && anchor.IsDescendantOf(root))
        {
            var origin = anchor.TranslatePoint(new Point(0, anchor.ActualHeight + 3), root);
            card.HorizontalAlignment = HorizontalAlignment.Left;
            card.Margin = new Thickness(Math.Clamp(origin.X, 5, Math.Max(5, ActualWidth - card.Width - 8)),
                Math.Clamp(origin.Y, 5, Math.Max(5, ActualHeight - 185)), 0, 0);
        }
    }

    private void OutsideCard(object sender, MouseButtonEventArgs args)
    {
        if (args.OriginalSource == overlay) { DismissOverlay(); (peek ?? ActivePage)?.FocusPage(); }
    }

    private void OutsideAddress(object sender, MouseButtonEventArgs args)
    {
        if (address is not { } box || box.ContextMenu?.IsOpen == true || args.OriginalSource is not Visual source ||
            source == overlay || overlay.IsAncestorOf(source)) return;
        DismissOverlay(restorePageFocus: false);
    }

    private void DismissOverlay() => DismissOverlay(restorePageFocus: true);

    private void DismissOverlay(bool restorePageFocus)
    {
        pendingSiteInformation = null;
        RemoveHomeFade();
        var returnKeys = restorePageFocus && address?.IsKeyboardFocusWithin == true;
        if (address != null) RemoveHandler(Mouse.PreviewMouseDownEvent, new MouseButtonEventHandler(OutsideAddress));
        DismissInlineAddress();
        EndSwitcher();
        peekInField = null;
        bookmarkRead?.Cancel();
        bookmarkRead = null;
        CloseExtensionPopup();
        if (launching) launchDraft = addressDraft;
        launching = false;
        switchMode = false;
        cancelSpaceLook = null;
        addressLookup?.Cancel();
        ClearEngineWords();
        cyclingRecent = false;
        if (address != null && hint != null) AdornerLayer.GetAdornerLayer(address)?.Remove(hint);
        hint = null;
        siteChip = siteOffer = null;
        siteButton = siteBadge = null;
        addressPrompt = switcherNote = null;
        addressSurface = null;
        addressStack = null;
        addressDraft = "";
        deletingAddress = false;
        completion = null;
        if (address != null)
        {
            address = null;
            UpdateHomeField();
        }
        addressOffers = null;
        if (overlay.Visibility != Visibility.Collapsed) overlay.Visibility = Visibility.Collapsed;
        if (overlay.Children.Count != 0) overlay.Children.Clear();
        // A tab switch can finish before this callback runs. The new
        // destination already gets its own focus request from Select.
        if (returnKeys && (peek ?? ActivePage) is { } page)
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
            {
                if (!closed && IsActive && address == null && overlay.Visibility == Visibility.Collapsed &&
                    (peek ?? ActivePage) == page && Keyboard.FocusedElement is null or Window or FrameworkElement { IsLoaded: false })
                    page.FocusPage();
            });
    }

    private void UpdateHomeField()
    {
        if (Active is not { Url: Address.Blank } tab ||
            paneBorders.FirstOrDefault(pane => Equals(pane.Tag, tab.Id))?.Child is not Grid
                { Tag: Button { Content: TextBlock label } resting }) return;
        resting.Visibility = FloatingAddressVisible ? Visibility.Hidden : Visibility.Visible;
        SetHomeLabel(label, tab.Draft);
        ShowRestingSites(tab, !FloatingAddressVisible);
    }

    internal string? AskText(string title, string initial, bool multiline = false)
    {
        var dialog = new Window
        {
            Owner = this, Title = title, Width = multiline ? 540 : 390, SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false
        };
        Design.Apply(dialog, Prefs.Look);
        Design.Use(dialog, BackgroundProperty, "Ground");
        var form = new StackPanel { Margin = new Thickness(15) };
        var input = Design.Entry(title, initial);
        if (multiline)
        {
            input.MinHeight = 165;
            input.MaxHeight = 380;
            input.AcceptsReturn = true;
            input.TextWrapping = TextWrapping.Wrap;
            input.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            input.VerticalContentAlignment = VerticalAlignment.Top;
        }
        form.Children.Add(input);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 9, 0, 0) };
        var cancel = Design.Button("Cancel", "Cancel", () => dialog.DialogResult = false);
        cancel.IsCancel = true;
        var save = Design.Button("Save", "Save", () => dialog.DialogResult = true, "Wash");
        save.IsDefault = true;
        buttons.Children.Add(cancel);
        buttons.Children.Add(save);
        form.Children.Add(buttons);
        dialog.Content = form;
        dialog.Loaded += (_, _) => { input.Focus(); input.SelectAll(); };
        return dialog.ShowDialog() == true ? input.Text.Trim() : null;
    }
}
