using System.Windows.Media.Animation;
using System.Windows.Threading;
using System.Windows.Automation;

namespace Search.Windows;

internal sealed partial class BrowserWindow
{
    internal PlayerStack Players { get; } = new();
    private StackPanel? playerRows;
    private bool playerUpdatePending;
    private readonly List<object> playerCards = [];

    private sealed record TabPlayerCard(BrowserWindow Owner, Tab Tab, TabPage Page, string Label,
        bool Paused, bool Previous, bool Next, ImageSource? Icon, SpotifyPlayerCard? Spotify);
    private sealed record SpotifyPlayerCard(SpotifyTrack Track, bool Paused, bool Art, bool ShowsLabels, ImageSource? Cover);

    private void AddPlayerRows()
    {
        playerRows = null;
        playerCards.Clear();
        if (icons || top || !Prefs.ShowsPlayer || Transient) return;
        var rows = new StackPanel();
        playerRows = rows;
        var scroller = new ScrollViewer
        {
            Content = rows, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, MaxHeight = Math.Max(58, ActualHeight * .35)
        };
        DockPanel.SetDock(scroller, Dock.Bottom);
        sidebar.Children.Add(scroller);
        if (SpotifyPlayer.HasRoom(Prefs) && !PrivateWindow && Active?.Private != true && !app.IsTest)
        {
            IDisposable? subscription = null;
            rows.Loaded += (_, _) =>
            {
                if (rows == playerRows)
                    subscription ??= app.Spotify.Watch(RefreshPlayers, Prefs.SpotifyRowStyle == SpotifyRowStyle.AlbumArt);
            };
            rows.Unloaded += (_, _) => { subscription?.Dispose(); subscription = null; };
        }
        DrawPlayers();
    }

    internal void RefreshPlayers()
    {
        app.RefreshTuckedPlayer(this);
        if (closed || playerUpdatePending || playerRows == null) return;
        playerUpdatePending = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            playerUpdatePending = false;
            if (!closed && playerRows?.IsLoaded == true) DrawPlayers();
        });
    }

    private void DrawPlayers()
    {
        if (playerRows == null) return;
        var index = 0;
        foreach (var (owner, tab, target) in ProfilePlayerRows())
        {
            var spotifyWeb = target.IsSpotifyWeb;
            if (spotifyWeb && !Prefs.ShowsSpotifyPlayer) continue;
            var paused = target.PausedForDisplay;
            var track = target.CurrentPlayerTrack;
            var label = track.Title.Length == 0 ? tab.Label :
                track.Artist.Length == 0 ? track.Title : $"{track.Title} · {track.Artist}";
            var art = Prefs.SpotifyRowStyle == SpotifyRowStyle.AlbumArt && LiveColumnWidth >= 192;
            var web = spotifyWeb ? new SpotifyPlayerCard(new SpotifyTrack(track.Title.Length == 0 ? tab.Label : track.Title,
                track.Artist), paused, art, LiveColumnWidth >= 165, art ? target.SpotifyWebCover() : null) : null;
            var card = new TabPlayerCard(owner, tab, target, label, paused, track.Previous, track.Next, target.Favicon, web);
            if (Changed(card)) playerRows.Children.Insert(index, TabPlayerRow(card));
            index++;
        }
        var spotify = app.Spotify.Player;
        if (!PrivateWindow && Active?.Private != true && SpotifyPlayer.HasRoom(Prefs) && spotify.ShowsRow)
        {
            var card = new SpotifyPlayerCard(spotify.Track!, spotify.PausedFromHere,
                Prefs.SpotifyRowStyle == SpotifyRowStyle.AlbumArt && LiveColumnWidth >= 192,
                LiveColumnWidth >= 165, app.Spotify.Cover);
            if (Changed(card)) playerRows.Children.Insert(index, SpotifyRow(card));
            index++;
        }
        if (index < playerCards.Count)
        {
            playerRows.Children.RemoveRange(index, playerCards.Count - index);
            playerCards.RemoveRange(index, playerCards.Count - index);
        }

        bool Changed(object state)
        {
            if (index == playerCards.Count)
            {
                playerCards.Add(state);
                return true;
            }
            if (state.Equals(playerCards[index])) return false;
            playerCards[index] = state;
            playerRows.Children.RemoveAt(index);
            return true;
        }
    }

    private FrameworkElement TabPlayerRow(TabPlayerCard state)
    {
        var (owner, tab, target, label, paused, previous, next, _, spotify) = state;
        var badge = owner.MakeTabBadge(tab);
        DockPanel contents;
        if (spotify != null) contents = SpotifyContent(spotify, badge);
        else
        {
            contents = new DockPanel();
            badge.Margin = new Thickness(0, 0, 8, 0);
            DockPanel.SetDock(badge, Dock.Left);
            contents.Children.Add(badge);
            contents.Children.Add(Design.Text(label, "Muted", Prefs.RoomyTabs ? 14 : 12.5));
        }
        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        Button? dismiss = null;
        if (paused)
        {
            dismiss = TransportButton("\uE711", "Put away " + label, target.PutAwayPlayer);
            buttons.Children.Add(dismiss);
        }
        if (previous)
            buttons.Children.Add(TransportButton("\uE892", "Previous track in " + label, () => _ = target.StepPlayer(false)));
        buttons.Children.Add(TransportButton(paused ? "\uE768" : "\uE769",
            (paused ? "Play " : "Pause ") + label, () => _ = target.TogglePlayer(resume: paused)));
        if (next)
            buttons.Children.Add(TransportButton("\uE893", "Next track in " + label, () => _ = target.StepPlayer(true)));
        var tall = spotify != null && Prefs.SpotifyRowStyle == SpotifyRowStyle.AlbumArt;
        var card = PlayerCard(contents, buttons, "Go to playing tab " + label, () => ShowProfilePlayer(owner, tab),
            PlayerHeight(tall), tall);
        if (dismiss != null)
        {
            dismiss.Opacity = 0;
            card.MouseEnter += (_, _) => dismiss.Opacity = 1;
            card.MouseLeave += (_, _) => dismiss.Opacity = dismiss.IsKeyboardFocused ? 1 : 0;
            dismiss.IsKeyboardFocusedChanged += (_, _) =>
                dismiss.Opacity = dismiss.IsKeyboardFocused || card.IsMouseOver ? 1 : 0;
        }
        return Prefs.ExpandPlayers ? ExpandPlayer(card, target.ReadPlaybackPosition,
            value => target.SetPlaybackPosition(value), value => target.SetPlaybackPosition(value, volume: true)) : card;
    }

    private void GoToPlayer(Tab tab)
    {
        var space = SpaceRows.FirstOrDefault(item => item.Tabs.Contains(tab));
        if (space == null || space.Profile != browser.Space.Profile || tab.Private != (PrivateWindow || Active?.Private == true)) return;
        if (space != browser.Space) ChangeSpace(space);
        Select(tab);
    }

    private static Button TransportButton(string glyph, string title, Action run)
    {
        var button = Design.Button(Design.Icon(glyph, "Muted", 9), title, run);
        button.Padding = new Thickness(0);
        button.MinHeight = button.Height = button.Width = 20;
        button.Tag = new CornerRadius(10);
        button.VerticalAlignment = VerticalAlignment.Center;
        return button;
    }

    private static Border PlayerCard(FrameworkElement content, FrameworkElement controls, string title,
        Action select, double height, bool artwork = false)
    {
        var row = new DockPanel { Margin = new Thickness(0, 0, artwork ? 4 : 6, 0) };
        DockPanel.SetDock(controls, Dock.Right);
        row.Children.Add(controls);
        var visit = Design.Button(content, title, select);
        visit.Padding = new Thickness(artwork ? 3 : 8, 0, 2, 0);
        visit.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        visit.MinHeight = 0;
        row.Children.Add(visit);
        var card = new Border
        {
            CornerRadius = new CornerRadius(9), BorderThickness = new Thickness(1),
            Height = height, Margin = new Thickness(2, 4, 3, 3), Child = row
        };
        Design.Use(card, Border.BorderBrushProperty, "Hairline");
        return card;
    }

    private double PlayerHeight(bool tall) => tall ? Prefs.RoomyTabs ? 50 : 44 : Prefs.RoomyTabs ? 36 : 30;

    private DockPanel SpotifyContent(SpotifyPlayerCard state, FrameworkElement fallback)
    {
        var (track, _, art, showsLabels, cover) = state;
        var side = art ? Prefs.RoomyTabs ? 42 : 36 : 15;
        var content = new DockPanel();
        var icon = new Border
        {
            Height = side, Width = side, CornerRadius = new CornerRadius(4),
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 7, 0),
            Child = art && cover != null
                ? new Image { Source = cover, Stretch = Stretch.UniformToFill,
                    Clip = new RectangleGeometry(new Rect(0, 0, side, side), 4, 4) }
                : fallback
        };
        DockPanel.SetDock(icon, Dock.Left);
        content.Children.Add(icon);
        var labels = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        if (showsLabels)
        {
            labels.Children.Add(Marquee(art ? track.Title : track.Label, Prefs.RoomyTabs ? 14 : 12.5));
            if (art) labels.Children.Add(Marquee(track.Artist, Prefs.RoomyTabs ? 12.5 : 11));
        }
        content.Children.Add(labels);
        return content;
    }

    private FrameworkElement SpotifyRow(SpotifyPlayerCard state)
    {
        var spotify = app.Spotify;
        var player = spotify.Player;
        var tall = Prefs.SpotifyRowStyle == SpotifyRowStyle.AlbumArt;
        var content = SpotifyContent(state, Design.Icon("\uE8D6", "Muted", 13));
        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        void Add(string glyph, string text, SpotifyCommand command) =>
            buttons.Children.Add(TransportButton(glyph, text + " in Spotify", () => _ = spotify.Send(command)));
        Add("\uE892", "Previous", SpotifyCommand.Previous);
        if (player.PausedFromHere) Add("\uE768", "Play", SpotifyCommand.Play);
        else Add("\uE769", "Pause", SpotifyCommand.Pause);
        Add("\uE893", "Next", SpotifyCommand.Next);
        var card = PlayerCard(content, buttons, "Go to Spotify", () =>
        {
            if (!spotify.Activate()) Status("Spotify is not available in a desktop window.");
        }, PlayerHeight(tall), tall);
        var container = new Grid();
        container.Children.Add(card);
        var dismiss = TransportButton("\uE711", "Put away Spotify", spotify.Hide);
        dismiss.HorizontalAlignment = HorizontalAlignment.Right;
        dismiss.VerticalAlignment = VerticalAlignment.Top;
        dismiss.MinHeight = dismiss.Height = dismiss.Width = 15;
        Design.Use(dismiss, Control.BackgroundProperty, "Tile");
        if (!player.PausedFromHere)
        {
            dismiss.Opacity = 0;
            container.MouseEnter += (_, _) => dismiss.Opacity = 1;
            container.MouseLeave += (_, _) => dismiss.Opacity = dismiss.IsKeyboardFocused ? 1 : 0;
            dismiss.IsKeyboardFocusedChanged += (_, _) =>
                dismiss.Opacity = dismiss.IsKeyboardFocused || container.IsMouseOver ? 1 : 0;
        }
        container.Children.Add(dismiss);
        return Prefs.ExpandPlayers ? ExpandPlayer(container, spotify.ReadPlaybackPosition, spotify.Seek) : container;
    }

    private static FrameworkElement ExpandPlayer(FrameworkElement compact, Func<Task<PlaybackPosition?>> read,
        Func<double, Task> seek, Func<double, Task>? volume = null)
    {
        var card = new StackPanel { ClipToBounds = true, Children = { compact } };
        AutomationProperties.SetAutomationId(card, "ExpandableSidebarPlayer");
        var detail = new Border
        {
            Height = 0, Visibility = Visibility.Collapsed, ClipToBounds = true,
            Margin = new Thickness(2, 0, 3, 0), Padding = new Thickness(7, 0, 7, 0),
            CornerRadius = new CornerRadius(8, 8, 0, 0)
        };
        Design.Use(detail, Border.BackgroundProperty, "Wash");
        card.Children.Insert(0, detail);

        var position = PlayerSlider("Playback position", seek);
        var level = volume == null ? null : PlayerSlider("Volume", volume);
        var playback = new DockPanel();
        if (volume != null)
        {
            AddJump(-10, "\uE892", "Back 10 seconds", Dock.Left);
            AddJump(10, "\uE893", "Forward 10 seconds", Dock.Right);
        }
        playback.Children.Add(position);
        var rows = new StackPanel { Children = { playback } };
        if (level != null) rows.Children.Add(level);
        detail.Child = rows;
        var dwell = new DispatcherTimer(DispatcherPriority.Background);
        var sample = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
        var open = false;
        var hovered = false;
        var reading = false;
        var revision = 0;
        void Check()
        {
            if (!card.IsLoaded) return;
            dwell.Stop();
            var inside = hovered || card.IsMouseCaptureWithin || detail.IsKeyboardFocusWithin;
            if (inside == open) return;
            dwell.Interval = TimeSpan.FromMilliseconds(inside ? 160 : 100);
            dwell.Start();
        }

        dwell.Tick += (_, _) =>
        {
            dwell.Stop();
            open = hovered || card.IsMouseCaptureWithin || detail.IsKeyboardFocusWithin;
            revision++;
            var from = detail.Height;
            var height = open ? level == null ? 23 : 46 : 0;
            detail.BeginAnimation(HeightProperty, null);
            detail.Height = height;
            detail.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
            if (open)
            {
                detail.BeginAnimation(HeightProperty, Design.Settle(from, height));
                sample.Start();
                _ = RefreshSample();
            }
            else sample.Stop();
        };
        sample.Tick += (_, _) => _ = RefreshSample();
        card.MouseEnter += (_, _) => { hovered = true; Check(); };
        card.MouseLeave += (_, _) => { hovered = false; Check(); };
        card.IsMouseCaptureWithinChanged += (_, _) => Check();
        detail.IsKeyboardFocusWithinChanged += (_, _) => Check();
        card.Unloaded += (_, _) =>
        {
            dwell.Stop();
            sample.Stop();
            revision++;
            open = hovered = false;
            detail.Visibility = Visibility.Collapsed;
        };
        card.Loaded += (_, _) => { hovered = card.IsMouseOver; Check(); };
        return card;

        void AddJump(double step, string glyph, string title, Dock side)
        {
            var button = TransportButton(glyph, title, () =>
            {
                if (!position.IsEnabled) return;
                position.Value = Math.Clamp(position.Value + step, 0, position.Maximum);
            });
            button.SetBinding(IsEnabledProperty, new System.Windows.Data.Binding(nameof(IsEnabled)) { Source = position });
            DockPanel.SetDock(button, side);
            playback.Children.Add(button);
        }

        async Task RefreshSample()
        {
            if (reading || !open) return;
            reading = true;
            var request = revision;
            try
            {
                var media = await read();
                if (!open || revision != request) return;
                Position(position, media?.Position ?? 0, media?.Duration ?? 0);
                if (level != null) Position(level, media?.Volume ?? 0, media?.Volume == null ? 0 : 1);
            }
            finally { reading = false; }
        }

        static void Position(Slider slider, double value, double maximum)
        {
            if (slider.IsMouseCaptureWithin) return;
            slider.Tag = true;
            slider.IsEnabled = maximum > 0;
            slider.Maximum = maximum;
            slider.Value = Math.Clamp(value, 0, maximum);
            slider.Tag = null;
        }
    }

    private static Slider PlayerSlider(string label, Func<double, Task> commit)
    {
        var slider = WpfSettings.MakeSlider(0, 1, label == "Volume" ? .05 : 5, label == "Volume" ? .1 : 15);
        slider.Height = 22;
        slider.IsEnabled = false;
        AutomationProperties.SetName(slider, label);
        slider.ToolTip = label;
        slider.ValueChanged += (_, _) =>
        {
            if (slider.Tag == null && !slider.IsMouseCaptureWithin && slider.IsEnabled) _ = commit(slider.Value);
        };
        slider.IsMouseCaptureWithinChanged += (_, _) =>
        {
            if (!slider.IsMouseCaptureWithin && slider.IsEnabled) _ = commit(slider.Value);
        };
        return slider;
    }

    private FrameworkElement Marquee(string text, double size)
    {
        var label = Design.Text(text, "Muted", size);
        label.TextTrimming = TextTrimming.None;
        var shift = new TranslateTransform();
        label.RenderTransform = shift;
        var slide = new StackPanel { Orientation = Orientation.Horizontal, ClipToBounds = true };
        slide.Children.Add(label);
        slide.MouseEnter += (_, _) =>
        {
            var distance = label.ActualWidth - slide.ActualWidth;
            if (distance <= 1 || Prefs.InstantMotion || !SystemParameters.ClientAreaAnimation) return;
            shift.BeginAnimation(TranslateTransform.XProperty,
                new DoubleAnimation(0, -distance, TimeSpan.FromSeconds(Math.Max(2, distance / 28)))
                {
                    BeginTime = TimeSpan.FromSeconds(.4), AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever
                });
        };
        slide.MouseLeave += (_, _) => shift.BeginAnimation(TranslateTransform.XProperty, null);
        return slide;
    }
}
