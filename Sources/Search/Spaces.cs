using System.Windows.Automation;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace Search.Windows;

internal sealed partial class App
{
    internal void SetSpacesEnabled(bool enabled)
    {
        var wasEnabled = Prefs.UsesSpaces;
        Prefs.UsesSpaces = enabled;
        ApplySpacesAvailability(wasEnabled);
    }

    internal void ApplySpacesAvailability(bool wasEnabled)
    {
        if (!wasEnabled || Prefs.UsesSpaces) return;
        foreach (var window in windows.Where(window => !window.IsClosed && !window.PrivateWindow && !window.Transient).ToArray())
            window.ReturnToHomeSpace();
    }

    private void SelectHomeWhenSpacesAreOff(WindowSession session)
    {
        if (Prefs.UsesSpaces || session.PrivateWindow || session.Spaces.Count == 0) return;
        var selected = session.Spaces.Find(space => space.Id == session.SpaceId) ?? session.Spaces[0];
        session.SpaceId = session.HomeSpace(selected.Profile).Id;
    }
}

internal sealed partial class BrowserWindow
{
    private sealed class SpaceCreation(Workspace source, bool separateProfile, Workspace draft)
    {
        internal Workspace Source { get; } = source;
        internal bool SeparateProfile { get; } = separateProfile;
        internal Workspace Draft { get; } = draft;
    }

    private SpaceCreation? spaceCreation;
    private FrameworkElement? spaceCreationCard;
    private ScrollViewer? spaceCreationScroller;
    private bool ShowsInlineSpaceCreation => spaceCreation?.Source == browser.Space && !little && !WebsitePopup;

    internal IReadOnlyList<Workspace> SpaceRows => browser.Session.Spaces;

    internal Workspace? ProfileDestination(string profile)
    {
        var local = CurrentProfile == profile ? browser.Space :
            SpaceRows.FirstOrDefault(space => App.ProfileName(space.Profile) == profile);
        return local is null || Prefs.UsesSpaces ? local : browser.Session.HomeSpace(local.Profile);
    }

    internal void ReturnToHomeSpace()
    {
        var home = browser.Session.HomeSpace(browser.Space.Profile);
        if (home != browser.Space) ChangeSpace(home);
    }
    internal void RefreshSpaceChrome()
    {
        if (RefreshSharedPins()) return;
        foreach (var id in browser.Space.Panes) web.GetValueOrDefault(id)?.UpdatePinMode();
        DrawChrome();
    }

    internal bool RefreshSharedPins(Guid? localSpace = null, IReadOnlySet<Guid>? returning = null)
    {
        if (!browser.ReconcileSharedPins(localSpace, returning)) return false;
        if (Active == null) browser.Open();
        Draw();
        return true;
    }

    private static readonly (string Symbol, string Name, string Glyph)[] SpaceIcons =
    [
        ("briefcase", "Work", "\uE821"), ("building.2", "Office", "\uEC06"), ("desktopcomputer", "Desktop", "\uE7F4"),
        ("laptopcomputer", "Laptop", "\uE770"), ("chevron.left.forwardslash.chevron.right", "Code", "\uE943"),
        ("terminal", "Terminal", "\uE756"), ("sparkles", "AI", "\uE734"), ("brain.head.profile", "Thinking", "\uE77B"),
        ("lightbulb", "Ideas", "\uEA80"), ("gamecontroller", "Games", "\uE7FC"), ("beach.umbrella", "Leisure", "\uE706"),
        ("cup.and.saucer", "Café", "\uE7AB"), ("music.note", "Music", "\uE8D6"), ("film", "Film", "\uE8B2"),
        ("paintpalette", "Art", "\uE790"), ("camera", "Photos", "\uE722"), ("house", "Home", "\uE80F"),
        ("book", "Reading", "\uE82D"), ("graduationcap", "Studies", "\uE7BE"), ("cart", "Shopping", "\uE7BF"),
        ("airplane", "Travel", "\uE709"), ("dumbbell", "Sport", "\uEADA"), ("leaf", "Nature", "\uE945"),
        ("heart", "Personal", "\uEB51")
    ];

    private static ContextMenu SpaceIconMenu(Workspace space, Action<string> select)
    {
        IEnumerable<(string, Action?)> Choices()
        {
            foreach (var choice in SpaceIcons) yield return (choice.Name, () => select(choice.Symbol));
        }
        var menu = Design.Menu(Choices());
        for (var index = 0; index < SpaceIcons.Length; index++)
        {
            var choice = SpaceIcons[index];
            var item = (MenuItem)menu.Items[index];
            item.Icon = Symbols.Draw(choice.Glyph, "Ink", 14);
            item.IsChecked = space.Icon == choice.Symbol;
        }
        return menu;
    }

    private static Color Rgb(OKLab lab)
    {
        var (r, g, b) = lab.Srgb();
        return Color.FromRgb(r, g, b);
    }

    private static Color? SpaceTint(Workspace space) =>
        space.Gradient?.Drawn is { Length: >= 2 } stops ? Rgb(stops[0]) : ParseColor(space.Color);

    private FrameworkElement SpaceSymbol(Workspace space, bool dot, int size = 14, bool tinted = true, string ink = "Muted")
    {
        var glyph = SpaceIcons.FirstOrDefault(icon => icon.Symbol == space.Icon).Glyph ??
            (space.IsProfileHome ? "\uE80F" : "\uE821");
        if (dot)
        {
            var mark = new Ellipse { Width = 4, Height = 4 };
            PaintSymbol(mark, Shape.FillProperty);
            return mark;
        }
        if (glyph == "\uE80F" && (!tinted || SpaceTint(space) == null || SystemParameters.HighContrast))
            return Symbols.Draw("house", ink, size);
        var icon = Symbols.Draw(glyph, size: size);
        PaintSymbol(icon, System.Windows.Documents.TextElement.ForegroundProperty);
        return icon;

        void PaintSymbol(FrameworkElement element, DependencyProperty property)
        {
            if (tinted && !SystemParameters.HighContrast && SpaceTint(space) is { } color)
                element.SetValue(property, new SolidColorBrush(color));
            else Design.Use(element, property, ink);
        }
    }

    private FrameworkElement SpaceHeading()
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(SpaceSymbol(browser.Space, false));
        var arc = ArcColumn;
        var name = Design.Text(browser.Space.Name, arc ? "Ink" : "Muted",
            arc ? (Prefs.RoomyTabs ? 14.5 : 13) : 12);
        if (arc && !SystemParameters.HighContrast) name.Opacity = .86;
        name.Margin = new Thickness(arc ? 10 : 7, 0, 0, 0);
        name.FontWeight = FontWeights.SemiBold;
        row.Children.Add(name);
        var space = browser.Space;
        var button = ToolButton("", space.Name, ShowSpaces);
        AddSpaceConversionMenu(button, space);
        button.Content = row;
        button.HorizontalContentAlignment = HorizontalAlignment.Left;
        return button;
    }

    // SpaceButtonPressStyle in Spaces.swift scales the label without moving
    // adjacent controls. Animate the template surface to keep the hit area fixed.
    private static readonly Lazy<ControlTemplate> SpacePress = new(() =>
    {
        var template = Design.ButtonTemplate(false);
        template.VisualTree.SetValue(RenderTransformOriginProperty, new Point(.5, .5));
        template.VisualTree.SetValue(RenderTransformProperty, new ScaleTransform());
        var press = new Trigger { Property = ButtonBase.IsPressedProperty, Value = true };
        press.EnterActions.Add(SpringTo(.88));
        press.ExitActions.Add(SpringTo(1));
        template.Triggers.Add(press);
        return template;

        static BeginStoryboard SpringTo(double target)
        {
            var board = new Storyboard();
            foreach (var axis in new[] { ScaleTransform.ScaleXProperty, ScaleTransform.ScaleYProperty })
            {
                var scale = new DoubleAnimation { To = target, Duration = TimeSpan.FromSeconds(.35), EasingFunction = new SpaceSpringEase(.22, .72, .35) };
                Storyboard.SetTargetName(scale, "Surface");
                Storyboard.SetTargetProperty(scale, new PropertyPath("(0).(1)", RenderTransformProperty, axis));
                board.Children.Add(scale);
            }
            return new BeginStoryboard { Storyboard = board };
        }
    });

    private sealed class SpaceSpringEase(double response, double damping, double duration) : IEasingFunction
    {
        public double Ease(double normalizedTime)
        {
            if (normalizedTime >= 1) return 1;
            var phase = normalizedTime * duration * Math.Tau / response;
            var frequency = Math.Sqrt(1 - damping * damping);
            return 1 - Math.Exp(-damping * phase) *
                (Math.Cos(frequency * phase) + damping / frequency * Math.Sin(frequency * phase));
        }
    }

    private void ApplySpacePress(Button button)
    {
        if (Prefs.SnappySpaces && AddressMotion.Animates(Prefs)) button.Template = SpacePress.Value;
    }

    private Button NewSpaceButton(double width = 26)
    {
        var plus = Design.Button(Symbols.Draw("plus", size: 12), "New space", () => CreateSpace(false));
        AutomationProperties.SetAutomationId(plus, "NewSpaceButton");
        ApplySpacePress(plus);
        SizeSpaceButton(plus, width, 26);
        return plus;
    }

    internal void CreateSpace(bool separateProfile, bool separateSignIns = false)
    {
        if (PrivateWindow) { app.RegularWindow(CurrentProfile).CreateSpace(separateProfile, separateSignIns); return; }
        if (spreadSurface != null) ReleaseSpacesSpread();
        DismissOverlay(restorePageFocus: false);
        HideHoverCards();
        var usedIcons = SpaceRows.Select(space => space.Icon).ToHashSet(StringComparer.Ordinal);
        var draft = new Workspace
        {
            Name = "", SeparateSignIns = separateSignIns,
            Icon = SpaceIcons.FirstOrDefault(icon => !usedIcons.Contains(icon.Symbol)).Symbol ?? "briefcase"
        };
        var creation = new SpaceCreation(browser.Space, separateProfile, draft);
        spaceCreation = creation;
        if (ShowsInlineSpaceCreation) DrawChrome();
        else
        {
            var card = BuildSpaceCreationCard(creation, horizontal: false);
            card.Unloaded += (_, _) => { if (spaceCreation == creation) ClearSpaceCreation(); };
            ShowCard(card, width: 252, padding: 16);
        }
    }

    private FrameworkElement? MakeInlineSpaceCard(bool horizontal) => ShowsInlineSpaceCreation && spaceCreation is { } creation
        ? BuildSpaceCreationCard(creation, horizontal) : null;

    private FrameworkElement BuildSpaceCreationCard(SpaceCreation creation, bool horizontal)
    {
        var draft = creation.Draft;
        var card = new StackPanel
        {
            Orientation = horizontal ? Orientation.Horizontal : Orientation.Vertical,
            HorizontalAlignment = horizontal ? HorizontalAlignment.Left : HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = horizontal ? new Thickness(4, 0, 0, 0) : new Thickness(8, 12, 8, 12)
        };
        if (!horizontal) card.MaxWidth = 176;
        AutomationProperties.SetAutomationId(card, "NewSpaceCard");
        spaceCreationCard = card;

        var title = creation.SeparateProfile ? "New profile space" : "New space";
        var size = horizontal ? 14 : 22;
        var icon = Design.Button(SpaceSymbol(draft, false, size, false, "Ink"), "Choose space icon", () => { });
        SizeSpaceButton(icon, horizontal ? 28 : 44, horizontal ? 28 : 40);
        icon.HorizontalAlignment = HorizontalAlignment.Center;
        icon.Margin = horizontal ? new Thickness(0, 0, 6, 0) : new Thickness(0, 0, 0, 10);
        icon.Click += (_, _) => Design.ShowMenu(icon, SpaceIconMenu(draft, symbol =>
        {
            draft.Icon = symbol;
            icon.Content = SpaceSymbol(draft, false, size, false, "Ink");
        }));
        card.Children.Add(icon);

        if (!horizontal)
        {
            var headline = Design.Text(title, "Ink", 14);
            headline.FontWeight = FontWeights.SemiBold;
            headline.HorizontalAlignment = HorizontalAlignment.Center;
            card.Children.Add(headline);
            card.Children.Add(Caption(creation.SeparateProfile ? "Its own tabs and profile." : "Its own tabs."));
        }

        var name = Design.Entry(title + " name", draft.Name);
        AutomationProperties.SetAutomationId(name, "NewSpaceName");
        name.Margin = horizontal ? new Thickness(0, 0, 6, 0) : new Thickness(0, 12, 0, 12);
        name.MinHeight = horizontal ? 26 : 30;
        name.Padding = new Thickness(9, 0, 9, 0);
        Design.Use(name, Control.BackgroundProperty, "Wash");
        var nameSurface = new Grid();
        if (horizontal) nameSurface.Width = 144;
        nameSurface.Children.Add(name);
        nameSurface.Children.Add(Design.Placeholder(name, horizontal ? title : "Name", trailing: horizontal ? 6 : 0));
        card.Children.Add(nameSurface);

        if (!creation.SeparateProfile)
        {
            var detail = horizontal ? null : Caption(SignInDetail());
            Border? choices = null;
            choices = Design.Segmented("Sign-ins for the new space", "Signed in", "Signed out", draft.SeparateSignIns, separate =>
            {
                draft.SeparateSignIns = separate;
                if (detail != null) detail.Text = SignInDetail();
                else if (choices != null) choices.ToolTip = SignInDetail();
            });
            choices.HorizontalAlignment = HorizontalAlignment.Center;
            choices.Margin = horizontal ? new Thickness(0, 0, 6, 0) : new Thickness(0);
            if (horizontal) choices.ToolTip = SignInDetail();
            card.Children.Add(choices);
            if (detail != null) card.Children.Add(detail);
        }

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center, Margin = horizontal ? new Thickness(0) : new Thickness(0, 12, 0, 0)
        };
        var cancel = Design.ActionPill("Cancel", "Cancel new space", CancelSpaceCreation);
        cancel.Margin = new Thickness(0, 0, 6, 0);
        actions.Children.Add(cancel);
        var create = Design.ActionPill("Create", "Create space", () => FinishSpaceCreation(creation), filled: true);
        actions.Children.Add(create);
        card.Children.Add(actions);
        UpdateName();
        name.TextChanged += (_, _) => UpdateName();
        name.PreviewKeyDown += (_, args) =>
        {
            if (args.Key != Key.Enter || Keyboard.Modifiers != ModifierKeys.None) return;
            args.Handled = true;
            FinishSpaceCreation(creation);
        };
        card.Loaded += (_, _) => Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            if (spaceCreationCard != card || !name.IsVisible) return;
            name.Focus();
            name.CaretIndex = name.Text.Length;
        });

        var viewport = new ScrollViewer
        {
            Content = card, VerticalAlignment = VerticalAlignment.Center, Focusable = false,
            VerticalScrollBarVisibility = horizontal ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = horizontal ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled,
            PanningMode = horizontal ? PanningMode.HorizontalOnly : PanningMode.VerticalOnly
        };
        ChromeScrollbars.Use(viewport);
        if (ShowsInlineSpaceCreation)
        {
            // The card replaces the tab list. Keep the return gesture on
            // this viewport without losing the list's saved scroll offset.
            spaceCreationScroller = viewport;
            AutomationProperties.SetAutomationId(viewport, "NewSpaceScroller");
            AttachTabGestures(viewport, horizontal);
        }
        return viewport;

        string SignInDetail() => draft.SeparateSignIns ? "Its own cookies and sign-ins, starting from none." :
            "Signed in wherever your other spaces are.";

        static TextBlock Caption(string value)
        {
            var text = Design.Text(value, "Muted", 11.5);
            text.TextAlignment = TextAlignment.Center;
            text.TextWrapping = TextWrapping.Wrap;
            text.Margin = new Thickness(0, 4, 0, 0);
            return text;
        }

        void UpdateName()
        {
            draft.Name = name.Text;
            create.IsEnabled = !string.IsNullOrWhiteSpace(draft.Name);
        }
    }

    private void ClearSpaceCreation()
    {
        spaceCreation = null;
        spaceCreationCard = null;
        spaceCreationScroller = null;
    }

    private void CancelSpaceCreation()
    {
        if (spaceCreation == null) return;
        var inline = ShowsInlineSpaceCreation;
        ClearSpaceCreation();
        if (inline) DrawChrome();
        else DismissOverlay(restorePageFocus: false);
        if (IsActive) FocusSelectedContent();
    }

    private void FinishSpaceCreation(SpaceCreation creation)
    {
        var name = creation.Draft.Name.Trim();
        if (spaceCreation != creation || browser.Space != creation.Source || name.Length == 0) return;
        var inline = ShowsInlineSpaceCreation;
        ClearSpaceCreation();
        if (!inline) DismissOverlay(restorePageFocus: false);
        Prefs.UsesSpaces = true;
        if (creation.SeparateProfile)
        {
            DrawChrome();
            app.OpenProfileSpace(this, name, creation.Draft.Icon);
            return;
        }
        browser.NewSpace(name, separateProfile: false, separateSignIns: creation.Draft.SeparateSignIns).Icon = creation.Draft.Icon;
        CloseAllPeeks();
        Draw();
        app.Dirty();
    }

    private Workspace[] SpacesForButtons() => Prefs.SpaceButtonsEveryProfile
        ? app.OneWindowSpaces(this).ToArray()
        : SpaceRows.Where(item => item.Profile == browser.Space.Profile).ToArray();

    private bool ShowsSpaceSwitcher => Prefs.UsesSpaces && !PrivateWindow && !browser.HidesPins;

    private Button SpaceMenuButton()
    {
        var space = browser.Space;
        var button = ToolButton("", space.Name, ShowSpaces);
        if (!Prefs.SpaceButtons)
        {
            spaceNameAnchor = new(button);
            spaceAnnouncement?.InvalidateArrange();
        }
        button.Content = SpaceSymbol(space, false, tinted: !space.IsProfileHome && space.Icon != "house");
        AutomationProperties.SetAutomationId(button, "SpaceMenuButton");
        AutomationProperties.SetHelpText(button, "Open the Spaces menu");
        SizeSpaceButton(button, 26, 26);
        button.PreviewKeyDown += (_, args) =>
        {
            if (args.Key != Key.Down || Keyboard.Modifiers != ModifierKeys.None) return;
            ShowSpaces(button);
            args.Handled = true;
        };
        return button;
    }

    private WeakReference<Button>? spaceNameAnchor;
    private SpaceAnnouncement? spaceAnnouncement;
    private Guid? drawnSpace;
    private (Guid Id, long At) quietArrival;

    internal void QuietSpaceArrival(Workspace space)
    {
        quietArrival = (space.Id, Environment.TickCount64);
        spaceAnnouncement?.Remove();
    }

    // Observe the row actually presented, including keyboard, search and move-to-space
    // changes. Restoring a window or redrawing the same row stays silent.
    private void RefreshSpaceAnnouncement()
    {
        var space = browser.Space;
        var previous = drawnSpace;
        drawnSpace = space.Id;
        if (!ShowsSpaceSwitcher || little || WebsitePopup || !IsVisible ||
            quietArrival.Id == space.Id && Environment.TickCount64 - quietArrival.At < 1000)
        {
            spaceAnnouncement?.Remove();
            return;
        }

        var bottom = Prefs.SpaceButtons || barHidden && !OverPage || !top && buttonsUp;
        if (spaceAnnouncement != null && spaceAnnouncement.Bottom != bottom) spaceAnnouncement.Remove();
        if (previous == null || previous == space.Id) return;
        if (spaceAnnouncement == null)
        {
            spaceAnnouncement = new SpaceAnnouncement(this, bottom);
            root.Children.Insert(root.Children.IndexOf(overlay), spaceAnnouncement);
        }
        spaceAnnouncement.Announce(space);
    }

    // App.announcement and SpaceDot in Swift share a capsule, but only the
    // small name by the menu gives each space in a quick run a quarter second.
    private sealed class SpaceAnnouncement : Decorator
    {
        private readonly BrowserWindow owner;
        private readonly TextBlock label;
        private readonly Border surface;
        private readonly DispatcherTimer timer = new();
        private readonly List<Workspace> pending = [];
        private Guid? showing;
        private long shownAt;
        internal bool Bottom { get; }

        internal SpaceAnnouncement(BrowserWindow owner, bool bottom)
        {
            this.owner = owner;
            Bottom = bottom;
            IsHitTestVisible = false;
            label = Design.Text("", size: bottom ? 12 : 11.5);
            if (!bottom) label.FontWeight = FontWeights.Medium;
            var capsule = new CapsuleBorder
            {
                Child = label, BorderThickness = new Thickness(1),
                Padding = bottom ? new Thickness(14, 8, 14, 8) : new Thickness(8, 4, 8, 4),
                Effect = SystemParameters.HighContrast ? null : new DropShadowEffect
                {
                    Direction = 270, BlurRadius = bottom ? 18 : 10, ShadowDepth = bottom ? 6 : 3, Opacity = .10
                }
            };
            Design.Use(capsule, Border.BackgroundProperty, "Ground");
            Design.Use(capsule, Border.BorderBrushProperty, "Hairline");
            surface = new Border { Child = capsule };
            AutomationProperties.SetAutomationId(surface, "SpaceAnnouncement");
            Child = surface;
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                if (pending.Count > 0) ShowNext();
                else
                {
                    showing = null;
                    Transition(false);
                }
            };
            Unloaded += (_, _) => timer.Stop();
        }

        protected override Size ArrangeOverride(Size size)
        {
            var badge = surface.DesiredSize;
            var x = (size.Width - badge.Width) / 2;
            var y = size.Height - badge.Height - 30;
            if (!Bottom && owner.spaceNameAnchor is { } anchor && anchor.TryGetTarget(out var button) &&
                button.IsVisible && owner.root.IsAncestorOf(button))
            {
                var at = button.TranslatePoint(new Point(), owner.root);
                x = at.X + (owner.top ? button.ActualWidth + 4 : 0);
                y = at.Y + (owner.top ? (button.ActualHeight - badge.Height) / 2 : button.ActualHeight - badge.Height - 30);
            }
            surface.Arrange(new Rect(Math.Clamp(x, 0, Math.Max(0, size.Width - badge.Width)), Math.Max(0, y), badge.Width, badge.Height));
            return size;
        }

        internal void Announce(Workspace space)
        {
            if (!Bottom && showing == space.Id)
            {
                pending.Clear();
                shownAt = Environment.TickCount64;
                Schedule(1400);
                return;
            }
            var index = pending.IndexOf(space);
            if (index >= 0) pending.RemoveRange(index + 1, pending.Count - index - 1);
            else pending.Add(space);
            var wait = 250 - (Environment.TickCount64 - shownAt);
            if (!Bottom && showing != null && wait > 0) Schedule(wait);
            else ShowNext();
        }

        private void ShowNext()
        {
            var space = pending[0];
            pending.RemoveAt(0);
            label.Text = space.Name;
            if (showing == null) Transition(true);
            showing = space.Id;
            shownAt = Environment.TickCount64;
            Schedule(Bottom ? 1700 : pending.Count > 0 ? 250 : 1400);
        }

        private void Schedule(long milliseconds)
        {
            timer.Stop();
            timer.Interval = TimeSpan.FromMilliseconds(milliseconds);
            timer.Start();
        }

        private void Transition(bool enter)
        {
            var animate = AddressMotion.Animates(owner.Prefs);
            var from = enter ? 0d : 1d;
            var to = 1 - from;
            surface.Opacity = to;
            if (!Bottom && !animate)
            {
                if (!enter) Remove();
                return;
            }

            DoubleAnimationBase Tween(double start, double end)
            {
                if (Bottom && animate && Design.Settle(start, end) is { } spring)
                {
                    // A spring can overshoot. Opacity and blur must stay in range.
                    if (spring is DoubleAnimationUsingKeyFrames frames)
                        foreach (DoubleKeyFrame frame in frames.KeyFrames)
                            frame.Value = Math.Clamp(frame.Value, Math.Min(start, end), Math.Max(start, end));
                    return spring;
                }
                return new DoubleAnimation(start, end, TimeSpan.FromSeconds(Bottom ? .2 : .14))
                {
                    FillBehavior = FillBehavior.Stop, EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
                };
            }
            if (animate)
            {
                var scale = new ScaleTransform();
                surface.RenderTransform = scale;
                surface.RenderTransformOrigin = Bottom ? new Point(.5, .5) : new Point(0, owner.top ? .5 : 1);
                var small = Bottom ? .9 : .94;
                var zoom = Tween(enter ? small : 1, enter ? 1 : small);
                scale.BeginAnimation(ScaleTransform.ScaleXProperty, zoom);
                scale.BeginAnimation(ScaleTransform.ScaleYProperty, zoom);
                if (Bottom)
                {
                    var blur = new BlurEffect { Radius = 0 };
                    surface.Effect = blur;
                    blur.BeginAnimation(BlurEffect.RadiusProperty, Tween(8 * to, 8 * from));
                }
            }
            var fade = Tween(from, to);
            if (!enter) fade.Completed += (_, _) => { if (showing == null) Remove(); };
            surface.BeginAnimation(OpacityProperty, fade);
        }

        internal void Remove()
        {
            timer.Stop();
            if (owner.spaceAnnouncement != this) return;
            owner.root.Children.Remove(this);
            owner.spaceAnnouncement = null;
        }
    }

    private static void SizeSpaceButton(Button button, double width, double height)
    {
        button.MinHeight = 0;
        button.Width = width;
        button.Height = height;
        button.Padding = new Thickness(0);
    }

    private FrameworkElement MakeAdaptiveSpaceButtons(bool vertical = false)
    {
        var row = MakeSpaceButtons(SpacesForButtons(), vertical: vertical);
        var menu = SpaceMenuButton();
        if (vertical) menu.Margin = new Thickness(0, 2, 0, 0);
        // Keep the new-tab door, a tab and a drag area in the top strip. The
        // icon column likewise keeps room for at least one of its tab tiles.
        return new AdaptiveSpaceButtons(row, menu, vertical,
            vertical ? 40 : Metrics.tabRowHold + Metrics.tabMinWidth + StripPinWidth + Metrics.tabGap);
    }

    private sealed class AdaptiveSpaceButtons : Grid
    {
        private readonly Panel row;
        private readonly Button menu;
        private readonly bool vertical;
        private readonly double needed;

        internal AdaptiveSpaceButtons(Panel row, Button menu, bool vertical, double reserve)
        {
            this.row = row;
            this.menu = menu;
            this.vertical = vertical;
            needed = reserve + row.Children.OfType<Button>().Sum(button => vertical
                ? button.Height + button.Margin.Top + button.Margin.Bottom
                : button.Width + button.Margin.Left + button.Margin.Right);
            Children.Add(row);
            Children.Add(menu);
            menu.Visibility = Visibility.Collapsed;
        }

        protected override Size MeasureOverride(Size constraint)
        {
            var fits = needed <= (vertical ? constraint.Height : constraint.Width);
            var moveFocus = fits ? menu.IsKeyboardFocusWithin : row.IsKeyboardFocusWithin;
            row.Visibility = fits ? Visibility.Visible : Visibility.Collapsed;
            menu.Visibility = fits ? Visibility.Collapsed : Visibility.Visible;
            if (moveFocus)
            {
                var target = fits ? row.Children.OfType<Button>().First(button => AutomationProperties.GetItemStatus(button) != "") : menu;
                _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, () => { if (target.IsVisible) target.Focus(); });
            }
            return base.MeasureOverride(constraint);
        }
    }

    private Panel MakeSpaceButtons(Workspace[] shown, bool vertical = false, bool separatePlus = false, double room = double.PositiveInfinity)
    {
        var row = new StackPanel { Orientation = vertical ? Orientation.Vertical : Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetAutomationId(row, "SpaceButtons");
        var addPlus = Prefs.SpacePlus && !separatePlus;
        var dots = Prefs.SpaceDots;
        var arc = ArcColumn && !SystemParameters.HighContrast;
        var dotCount = dots ? shown.Length - 1 : 0;
        var slots = shown.Length + (addPlus ? 1 : 0) - dotCount;
        var size = Math.Clamp((room + (separatePlus ? 2 : 0) - 16 * dotCount) / slots - 2, 20, 26);
        var faces = new List<Action<bool>>(shown.Length);
        foreach (var space in shown)
        {
            var current = space == browser.Space;
            var dot = !current && dots;
            var bold = current && BoldWash;
            var button = ToolButton("", space.Name, anchor =>
            {
                if (current) ShowSpaces(anchor);
                else ActivateSpace(space, anchor);
            });
            ApplySpacePress(button);
            AddSpaceConversionMenu(button, space);
            shortcutSpaces[space.Id] = button;
            int? shortcut = null;
            button.Margin = vertical ? new Thickness(0, 2, 0, 0) : new Thickness(1, 0, 1, 0);
            SizeSpaceButton(button, vertical ? 26 : dot ? 14 : size, vertical && dot ? 14 : 26);
            if (current)
            {
                AutomationProperties.SetItemStatus(button, "Current space");
                AutomationProperties.SetHelpText(button, "Open the Spaces menu");
                if (!dots)
                {
                    if (!SystemParameters.HighContrast && !bold && SpaceTint(space) is { } tint)
                        button.Background = new SolidColorBrush(Color.FromArgb(46, tint.R, tint.G, tint.B));
                    else Design.Use(button, Control.BackgroundProperty, "Wash");
                }
            }
            else AutomationProperties.SetHelpText(button, "Switch to this space");
            if (dots) button.Resources["Hover"] = Brushes.Transparent;
            bool hovering = false, carried = false;
            button.MouseEnter += (_, _) => { hovering = true; Face(); };
            button.MouseLeave += (_, _) => { hovering = false; Face(); };
            button.IsKeyboardFocusedChanged += (_, _) => Face();
            spaceFaces[space.Id] = number => { shortcut = number; Face(); };
            Face();
            faces.Add(holding =>
            {
                carried = holding;
                ToolTipService.SetIsEnabled(button, !holding);
                if (!current)
                {
                    if (holding) Design.Use(button, Control.BackgroundProperty, "Wash");
                    else button.Background = Brushes.Transparent;
                }
                button.Effect = holding && !SystemParameters.HighContrast
                    ? new DropShadowEffect { BlurRadius = 8, ShadowDepth = 2, Direction = 270, Opacity = .16 }
                    : null;
                Face();
            });
            row.Children.Add(button);

            void Face()
            {
                if (shortcut is int number)
                {
                    var digit = Design.Text(number.ToString(), "Ink", 11);
                    digit.FontWeight = FontWeights.Medium;
                    Typography.SetNumeralAlignment(digit, FontNumeralAlignment.Tabular);
                    button.Content = digit;
                    return;
                }
                var highlighted = hovering || button.IsKeyboardFocused || carried;
                var ink = current ? "Ink" : arc ? highlighted ? "SpaceHoverText" : "SpaceRestText" : highlighted ? "Ink" : "Muted";
                if (dot) ink = highlighted ? "Ink" : "Muted";
                var home = !dot && (space.Icon == "house" || space.IsProfileHome && string.IsNullOrEmpty(space.Icon));
                var icon = SpaceSymbol(space, dot && !highlighted, size: 11, tinted: !home && !bold && (current || dot),
                    ink: home && !highlighted ? "Muted" : ink);
                if (!current && !dot) icon.Opacity = arc ? highlighted ? 1 : .85 : highlighted ? .85 : .75;
                button.Content = icon;
            }
        }
        if (addPlus)
        {
            var plus = NewSpaceButton();
            plus.Margin = vertical ? new Thickness(0, 2, 0, 0) : new Thickness(1, 0, 1, 0);
            row.Children.Add(plus);
        }
        if (separatePlus)
        {
            var first = (Button)row.Children[0];
            var last = (Button)row.Children[^1];
            first.Margin = new Thickness(0, 0, first.Margin.Right, 0);
            last.Margin = new Thickness(last.Margin.Left, 0, 0, 0);
        }
        row.PreviewKeyDown += (_, args) =>
        {
            if (Keyboard.Modifiers != ModifierKeys.None || args.OriginalSource is not Button button) return;
            var index = row.Children.IndexOf(button);
            var last = row.Children.Count - 1;
            var next = args.Key switch
            {
                Key.Home => 0, Key.End => last,
                Key.Left when !vertical => index - 1, Key.Right when !vertical => index + 1,
                Key.Up when vertical => index - 1, Key.Down when vertical => index + 1,
                _ => -1
            };
            if (next < 0 || next > last) return;
            ((Button)row.Children[next]).Focus();
            args.Handled = true;
        };
        if (shown.All(SpaceRows.Contains)) AllowSpaceDrag(row, shown, faces);
        return row;
    }

    private void AllowSpaceDrag(StackPanel row, Workspace[] shown, List<Action<bool>> faces)
    {
        var vertical = row.Orientation == Orientation.Vertical;
        var axis = vertical ? TranslateTransform.YProperty : TranslateTransform.XProperty;
        var buttons = row.Children.OfType<Button>().Take(shown.Length).ToArray();
        var offsets = new TranslateTransform[buttons.Length];
        var from = -1;
        var target = -1;
        var origin = new Point();
        double[]? sizes = null;
        var cancelled = false;
        AdornerLayer? layer = null;
        SpaceDragName? label = null;

        for (var index = 0; index < buttons.Length; index++)
        {
            var slot = index;
            buttons[index].RenderTransform = offsets[index] = new TranslateTransform();
            buttons[index].PreviewMouseLeftButtonDown += (_, args) =>
            {
                from = slot;
                origin = args.GetPosition(row);
            };
        }

        row.PreviewMouseMove += (_, args) =>
        {
            if (from < 0) return;
            var delta = args.GetPosition(row) - origin;
            if (sizes is null && !cancelled && delta.LengthSquared < 16) return;
            args.Handled = true;
            if (cancelled) return;
            if (sizes is null)
            {
                var button = buttons[from];
                // Take over the button's capture so releasing a drag cannot count as a click.
                if (button.IsMouseCaptured && !row.CaptureMouse()) { End(animate: false); return; }
                sizes = buttons.Select(item => vertical ? item.ActualHeight : item.ActualWidth).ToArray();
                target = from;
                faces[from](true);
                Panel.SetZIndex(button, 1);
                RemoveLabel();
                if (AdornerLayer.GetAdornerLayer(row) is { } adornerLayer)
                {
                    layer = adornerLayer;
                    label = new SpaceDragName(row, button, shown[from].Name, offsets[from], Prefs.SidebarOnRight);
                    layer.Add(label);
                    if (AddressMotion.Animates(Prefs)) label.BeginAnimation(OpacityProperty, AddressMotion.Tween(0, 1));
                }
                InputManager.Current.PreProcessInput += WatchEscape;
                Deactivated += WindowDeactivated;
            }
            var travel = vertical ? delta.Y : delta.X;
            Shift(from, travel, animate: false);
            var next = SpaceButtons.Target(from, travel, sizes);
            if (next == target) return;
            target = next;
            var step = sizes[from] + 2;
            for (var index = 0; index < buttons.Length; index++)
            {
                if (index == from) continue;
                Shift(index, from < index && index <= target ? -step : target <= index && index < from ? step : 0, animate: true);
            }
        };

        row.PreviewMouseLeftButtonUp += (_, args) =>
        {
            if (from < 0) return;
            args.Handled = cancelled || sizes is not null;
            var spaces = browser.Session.Spaces;
            var delta = args.GetPosition(row) - origin;
            var destination = sizes is null ? from : SpaceButtons.Target(from, vertical ? delta.Y : delta.X, sizes);
            var at = spaces.IndexOf(shown[destination]);
            var moved = shown[from];
            var reorder = sizes is not null && destination != from && Math.Abs(vertical ? delta.X : delta.Y) < 40 &&
                at >= 0 && spaces.Contains(moved);
            End(animate: !reorder);
            if (!reorder) return;
            browser.Session.EnsureProfileHomes();
            spaces.Remove(moved);
            spaces.Insert(at, moved);
            app.SpacesChanged();
        };

        row.AddHandler(Mouse.LostMouseCaptureEvent, new MouseEventHandler((_, _) =>
        {
            if (from >= 0 && !row.IsMouseCaptured) End(animate: row.IsVisible);
        }), handledEventsToo: true);
        row.IsVisibleChanged += (_, _) => { if (!row.IsVisible) End(animate: false); };
        row.Unloaded += (_, _) => End(animate: false);

        void WatchEscape(object sender, PreProcessInputEventArgs args)
        {
            if (args.StagingItem.Input is not KeyEventArgs { Key: Key.Escape } key ||
                key.RoutedEvent != Keyboard.PreviewKeyDownEvent || key.InputSource != PresentationSource.FromVisual(this)) return;
            key.Handled = true;
            if (cancelled) return;
            cancelled = true;
            PutBack(animate: true);
        }

        void WindowDeactivated(object? sender, EventArgs args) => End(animate: true);

        void End(bool animate)
        {
            PutBack(animate);
            from = -1;
            cancelled = false;
            InputManager.Current.PreProcessInput -= WatchEscape;
            Deactivated -= WindowDeactivated;
            if (row.IsMouseCaptured) row.ReleaseMouseCapture();
        }

        void PutBack(bool animate)
        {
            if (sizes is null)
            {
                if (!animate) RemoveLabel();
                return;
            }
            faces[from](false);
            Panel.SetZIndex(buttons[from], 0);
            sizes = null;
            for (var index = 0; index < offsets.Length; index++) Shift(index, 0, animate);
            if (!animate || !AddressMotion.Animates(Prefs)) RemoveLabel();
            else if (label is { } fading)
            {
                var fade = AddressMotion.Tween(fading.Opacity, 0);
                fade.Completed += (_, _) => { if (label == fading) RemoveLabel(); };
                fading.BeginAnimation(OpacityProperty, fade);
            }
        }

        void RemoveLabel()
        {
            if (label is not null) layer!.Remove(label);
            label = null;
            layer = null;
        }

        void Shift(int index, double shift, bool animate)
        {
            var offset = offsets[index];
            if (animate && Equals(offset.GetAnimationBaseValue(axis), shift)) return;
            var previous = (double)offset.GetValue(axis);
            offset.SetValue(axis, shift);
            if (animate && AddressMotion.Animates(Prefs) && previous != shift)
                offset.BeginAnimation(axis, new DoubleAnimation(previous, shift, TimeSpan.FromSeconds(.40))
                {
                    EasingFunction = new SpaceSpringEase(.30, .86, .40), FillBehavior = FillBehavior.Stop
                });
            else offset.BeginAnimation(axis, null);
        }
    }

    // The adorner lets the name cross the edge of the icon strip and stay over the page.
    private sealed class SpaceDragName : Adorner
    {
        private readonly StackPanel row;
        private readonly Button button;
        private readonly Border badge;

        internal SpaceDragName(StackPanel row, Button button, string name, TranslateTransform offset, bool right) : base(row)
        {
            this.row = row;
            this.button = button;
            onRight = right;
            IsHitTestVisible = false;
            var text = Design.Text(name, "Ground", 11);
            text.FontWeight = FontWeights.SemiBold;
            badge = new CapsuleBorder { Child = text, Padding = new Thickness(7, 3, 7, 3), RenderTransform = offset };
            Design.Use(badge, Border.BackgroundProperty, "Ink");
            AddVisualChild(badge);
        }

        private readonly bool onRight;

        protected override int VisualChildrenCount => 1;
        protected override Visual GetVisualChild(int index) => index == 0 ? badge : throw new ArgumentOutOfRangeException(nameof(index));

        protected override Size MeasureOverride(Size constraint)
        {
            badge.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            return AdornedElement.RenderSize;
        }

        protected override Size ArrangeOverride(Size size)
        {
            var badgeSize = badge.DesiredSize;
            var at = VisualTreeHelper.GetOffset(button);
            if (row.Orientation == Orientation.Vertical)
            {
                var edge = (Design.IconColumn - button.ActualWidth) / 2 + 4;
                at.X += onRight ? -edge - badgeSize.Width : button.ActualWidth + edge;
                at.Y += (button.ActualHeight - badgeSize.Height) / 2;
            }
            else
            {
                at.X += (button.ActualWidth - badgeSize.Width) / 2;
                at.Y -= 26;
            }
            badge.Arrange(new Rect((Point)at, badgeSize));
            return size;
        }
    }

    private void ActivateSpace(Workspace space, FrameworkElement anchor)
    {
        var keyboard = anchor.IsKeyboardFocused && InputManager.Current.MostRecentInputDevice is KeyboardDevice;
        if (keyboard) ChangeSpace(space);
        else GoToSpace(space);
        if (!keyboard || browser.Space != space) return;
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            if (IsActive && browser.Space == space && shortcutSpaces.GetValueOrDefault(space.Id) is { IsVisible: true } button)
                button.Focus();
        });
    }

    internal void PickSpaceIcon()
    {
        DismissOverlay();
        var grid = new UniformGrid { Columns = 6, Margin = new Thickness(4) };
        foreach (var (symbol, name, glyph) in SpaceIcons)
        {
            var button = Design.Button(Design.Icon(glyph, size: 16), name, () =>
            {
                browser.Space.Icon = symbol;
                DismissOverlay();
                app.SpacesChanged();
            }, browser.Space.Icon == symbol ? "Wash" : null);
            button.Height = 38;
            grid.Children.Add(button);
        }
        ShowCard(grid, width: 285);
    }

    private static readonly Lazy<BitmapSource> Grain = new(() =>
    {
        const int side = 128;
        var pixels = new byte[side * side * 4];
        uint seed = 0x9E3779B9;
        for (var index = 0; index < pixels.Length; index += 4)
        {
            seed ^= seed << 13;
            seed ^= seed >> 17;
            seed ^= seed << 5;
            var value = 2.0 * seed / uint.MaxValue - 1;
            var alpha = (byte)(Math.Abs(value) * 255);
            pixels[index] = pixels[index + 1] = pixels[index + 2] = value > 0 ? alpha : (byte)0;
            pixels[index + 3] = alpha;
        }
        var bitmap = BitmapSource.Create(side, side, 192, 192, PixelFormats.Pbgra32, null, pixels, side * 4);
        bitmap.Freeze();
        return bitmap;
    });

    private static LinearGradientBrush GradientBrush(SpaceGradient gradient, SpaceStrength strength, bool dark)
    {
        var brush = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 1) };
        foreach (var (offset, colour) in gradient.Stops(strength, dark))
            brush.GradientStops.Add(new GradientStop(Rgb(colour), offset));
        return brush;
    }

    private Workspace? CurrentWash => browser.WashSpace(spaceCreation != null);
    private bool BoldWash => CurrentWash is { Strength: SpaceStrength.Bold } space &&
        (space.Gradient is { Drawn.Length: >= 2 } || Paint(space.Color) != null);

    // Keep the picker and the window on the same colour, gradient geometry,
    // grain, and strength, including older imported Windows theme colours.
    private Grid? MakeSpaceWash(Workspace? space, bool dark)
    {
        if (SystemParameters.HighContrast) return null;
        var strength = space?.Strength ?? SpaceStrength.Subtle;
        var surface = new Grid { IsHitTestVisible = false };
        if (space?.Gradient is { Drawn.Length: >= 2 } gradient)
        {
            var brush = GradientBrush(gradient, strength, dark);
            brush.MappingMode = BrushMappingMode.Absolute;
            var room = new WindowRoom();
            surface.SizeChanged += (_, e) =>
            {
                if (!room.Update(e.NewSize.Width, e.NewSize.Height)) return;
                var (x1, y1, x2, y2) = gradient.Points(room.Size.Width, room.Size.Height);
                brush.StartPoint = new Point(x1, y1);
                brush.EndPoint = new Point(x2, y2);
            };
            surface.Background = brush;
            if (gradient.Grain && !GlassActive)
                surface.Children.Add(new Border
                {
                    Background = new ImageBrush(Grain.Value)
                    {
                        TileMode = TileMode.Tile, ViewportUnits = BrushMappingMode.Absolute,
                        Viewport = new Rect(0, 0, 64, 64), Opacity = strength.GrainOpacity(dark)
                    }
                });
        }
        else if (OKLab.Parse(space?.Color) is { } colour)
            surface.Background = new SolidColorBrush(Rgb(strength.Tone(colour, dark)));
        else if (space?.Color is { } color && Paint(color) is { } existing) surface.Background = existing;
        else if (GlassActive) surface.Background = ((Brush)FindResource("Frame")).Clone();
        else return null;
        surface.Background.Opacity = GlassActive ? (1 - Prefs.GlassClear) * .31 : strength.Opacity(dark);
        return surface;
    }

    private void AddSpaceWash()
    {
        if (MakeSpaceWash(CurrentWash, Design.IsDark(Prefs.Look)) is not { } surface) return;
        spacePaint = surface;
        AutomationProperties.SetAutomationId(surface, "WindowSpaceWash");
        if (GlassActive)
        {
            // Darken the desktop underneath the space colour, never the tabs or page.
            glassShade = new Border { Background = Brushes.Black, IsHitTestVisible = false };
            Grid.SetRowSpan(glassShade, 2);
            chrome.Children.Insert(0, glassShade);
            glassSurface = surface;
            RefreshGlassAppearance();
        }
        Grid.SetRowSpan(surface, 2);
        chrome.Children.Insert(GlassActive ? 1 : 0, surface);
    }

    private Action? cancelSpaceLook;

    internal void ColorSpace()
    {
        DismissOverlay();
        var space = browser.Space;
        var saved = (space.Color, space.Gradient, space.Strength);
        var custom = space.Gradient?.Name == "Custom gradient";
        var well = 0;
        var panel = new StackPanel { Margin = new Thickness(9) };
        var scroll = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        cancelSpaceLook = () =>
        {
            (space.Color, space.Gradient, space.Strength) = saved;
            app.SpacesChanged();
        };
        Render();
        ShowCard(scroll, width: 300);

        void Apply()
        {
            app.SpacesChanged();
            Render();
        }

        void Render()
        {
            panel.Children.Clear();
            var index = SpacePalette.Index(space.Color);
            var active = space.Gradient;
            var gradient = active ?? SpaceGradient.Starting(index);
            var dark = Design.IsDark(Prefs.Look);
            var name = active?.Name ?? SpacePalette.Names[index];
            var preview = new Grid { Height = 76 };
            AutomationProperties.SetAutomationId(preview, "SpaceLookPreview");
            Design.Use(preview, Panel.BackgroundProperty, PageIsCard ? "Frame" : "Ground");
            var wash = MakeSpaceWash(space, dark);
            if (wash != null) preview.Children.Add(wash);
            preview.Children.Add(SpaceSymbol(space, false, 21));
            var label = Design.Text(name, "Ink", 11);
            label.VerticalAlignment = VerticalAlignment.Bottom;
            label.Margin = new Thickness(9, 0, 0, 6);
            preview.Children.Add(label);
            panel.Children.Add(preview);
            var solids = Section("Color", 6);
            for (var i = 0; i < SpacePalette.Names.Length; i++)
            {
                var pick = i;
                Swatch(solids, SpacePalette.Names[i], Paint(SpacePalette.Colour(i)), active is null && i == index, () =>
                {
                    space.Color = SpacePalette.Colour(pick);
                    space.Gradient = null;
                    well = 0;
                    Apply();
                });
            }
            var presets = Section("Gradient", 6);
            foreach (var (title, preset) in SpaceGradient.Presets)
                Swatch(presets, title, GradientBrush(preset, SpaceStrength.Subtle, dark), title == name, () =>
                {
                    space.Gradient = preset with { Angle = gradient.Angle, Grain = gradient.Grain };
                    well = 0;
                    Apply();
                });
            var strengths = Section("Strength", 4);
            strengths.IsEnabled = active is not null || space.Color.Length != 0;
            foreach (var strength in Enum.GetValues<SpaceStrength>())
            {
                var button = Design.Button(Design.Text(strength.ToString(), "Ink", 11), strength.ToString(),
                    () => { space.Strength = strength; Apply(); }, strength == space.Strength ? "Wash" : null);
                button.Padding = new Thickness(2);
                strengths.Children.Add(button);
            }
            if (Prefs.Glass)
            {
                AddHeading("Glass");
                AddGlassSlider("Transparency", "window.glass.clear", Prefs.GlassClear, value =>
                {
                    Prefs.GlassClear = value;
                    if (GlassActive && wash != null) wash.Background.Opacity = (1 - value) * .31;
                });
                AddGlassSlider("Grain", "window.glass.grain", Prefs.GlassGrain, value => Prefs.GlassGrain = value);
            }
            panel.Children.Add(Design.Button((custom ? "▾  " : "▸  ") + "Custom gradient", "Custom gradient",
                () => { custom = !custom; Render(); }));
            if (custom)
            {
                var wells = Section("", 6);
                foreach (var (hex, at) in gradient.Colours.Select((value, i) => (value, i)))
                    Swatch(wells, $"Color {at + 1}", Paint(hex), well == at, () => { well = at; Render(); });
                var add = gradient.Colours.Count == 2;
                wells.Children.Add(Design.Button(add ? "+" : "−", add ? "Add a color" : "Remove the last color", () =>
                {
                    var colours = gradient.Colours.ToList();
                    if (add) colours.Add(colours[^1]); else colours.RemoveAt(2);
                    well = add ? 2 : Math.Min(well, 1);
                    space.Gradient = gradient with { Colours = colours };
                    Apply();
                }));
                var swatches = Section("", 7);
                foreach (var (title, hex) in SpaceGradient.Swatches)
                    Swatch(swatches, title, Paint(hex), gradient.Colours[well] == hex, () =>
                    {
                        var colours = gradient.Colours.ToArray();
                        colours[well] = hex;
                        space.Gradient = gradient with { Colours = colours };
                        Apply();
                    });
                var arrows = Section("", 8);
                foreach (var (arrow, at) in "↑↗→↘↓↙←↖".Select((value, i) => (value, i)))
                {
                    var angle = at * 45;
                    var directionButton = Design.Button(arrow.ToString(), $"Direction {angle} degrees",
                        () => { space.Gradient = gradient with { Angle = angle }; Apply(); },
                        gradient.Angle == angle ? "Wash" : null);
                    directionButton.Padding = new Thickness(2);
                    arrows.Children.Add(directionButton);
                }
                var grain = Design.Toggle("Grain", gradient.Grain);
                grain.Click += (_, _) => { space.Gradient = gradient with { Grain = grain.IsChecked == true }; Apply(); };
                var line = new DockPanel { Margin = new Thickness(2, 8, 2, 4) };
                DockPanel.SetDock(grain, Dock.Right);
                line.Children.Add(grain);
                line.Children.Add(Design.Text("Grain"));
                panel.Children.Add(line);
            }
            panel.Children.Add(Design.Button("Done", "Done", DismissOverlay, "Tile"));
        }

        void AddGlassSlider(string title, string key, double value, Action<double> set)
        {
            var line = new StackPanel { Margin = new Thickness(2, 0, 2, 7) };
            var label = Design.Text(title, "Ink", 12);
            label.Margin = new Thickness(0, 0, 0, 4);
            line.Children.Add(label);
            line.Children.Add(WpfSettings.GlassSlider(title, key, value, amount =>
            {
                set(amount);
                WpfSettings.UpdateGlassAmounts(app);
            }));
            panel.Children.Add(line);
        }

        void AddHeading(string title)
        {
            var text = Design.Text(title, "Muted", 11);
            text.Margin = new Thickness(2, 10, 0, 4);
            panel.Children.Add(text);
        }

        UniformGrid Section(string title, int columns)
        {
            if (title.Length != 0) AddHeading(title);
            var grid = new UniformGrid { Columns = columns, Margin = new Thickness(0, 2, 0, 2) };
            panel.Children.Add(grid);
            return grid;
        }

        static void Swatch(Panel row, string label, Brush? fill, bool selected, Action choose)
        {
            var dot = new Ellipse { Width = 21, Height = 21, Fill = fill, StrokeThickness = selected ? 2 : 1 };
            Design.Use(dot, Shape.StrokeProperty, selected ? "Ink" : "Hairline");
            var button = Design.Button(dot, label, choose);
            button.Padding = new Thickness(2);
            row.Children.Add(button);
        }
    }
}
