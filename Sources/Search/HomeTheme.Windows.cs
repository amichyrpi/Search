using System.Windows.Media.Imaging;

namespace Search.Windows;

internal sealed partial class App
{
    // The wallpaper is an app preference. All windows can share one immutable
    // decode, including the thumbnail in Settings.
    private (string Path, DateTime Written, System.Drawing.Size Desktop, BitmapImage Image)? homePicture;

    internal void RememberWallpaperCopy(string source, string copy)
    {
        if (homePicture is { } cached && cached.Path == source)
            homePicture = (copy, File.GetLastWriteTimeUtc(copy), cached.Desktop, cached.Image);
    }

    internal BitmapImage? LoadHomePicture(string path)
    {
        if (string.IsNullOrEmpty(path))
        {
            homePicture = null;
            return null;
        }
        try
        {
            var desktop = System.Windows.Forms.SystemInformation.VirtualScreen.Size;
            var changed = File.GetLastWriteTimeUtc(path);
            if (homePicture is { } cached && cached.Path == path && cached.Written == changed &&
                cached.Desktop == desktop) return cached.Image;
            homePicture = null;
            if (Design.ImageFile(path, desktop) is not { } image) return null;
            homePicture = (path, changed, desktop, image);
            return image;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
            or FormatException or NotSupportedException) { return null; }
    }
}

internal sealed partial class BrowserWindow
{
    internal BitmapImage? HomePicture() => app.LoadHomePicture(Prefs.HomeImage);

    internal HomeTheme CurrentTheme => HomeBackground.Effective(Prefs,
        Prefs.HomeTheme is null or HomeTheme.Image && HomePicture() != null);

    internal static Color HomeColour(string hex, bool dark)
    {
        var channels = HomeBackground.Channels(hex, dark);
        return Color.FromRgb(channels.Red, channels.Green, channels.Blue);
    }

    internal Brush? HomeWall(Size size = default)
    {
        if (SystemParameters.HighContrast) return null;
        var theme = CurrentTheme;
        if (theme is HomeTheme.Off) return null;
        var t = Prefs.HomeTuning;
        if (Prefs.HomeTheme != null || theme == HomeTheme.Image)
        {
            if (size.Width <= 0 || size.Height <= 0) size = new Size(stage.ActualWidth, stage.ActualHeight);
            return HomeWall(theme, t, size);
        }
        return FinishWall(Paint(Prefs.HomeColor), t.Intensity);
    }

    internal Brush? HomeWall(HomeTheme theme, HomeTuning t, Size size = default, bool thumbnail = false)
    {
        if (SystemParameters.HighContrast) return null;
        var dark = Design.IsDark(Prefs.Look);
        var wall = theme switch
        {
            HomeTheme.Image when HomePicture() is { } image => (Brush)new ImageBrush(image) { Stretch = Stretch.UniformToFill },
            HomeTheme.Solid => new SolidColorBrush(HomeColour(t.Solid, dark)),
            HomeTheme.Gradient => HomeGradient(t, size, dark),
            _ => null
        };
        return FinishWall(wall, thumbnail ? 1 : t.Intensity);
    }

    private static LinearGradientBrush HomeGradient(HomeTuning t, Size size, bool dark)
    {
        var angle = t.Angle * Math.PI / 180;
        var x = Math.Max(1, size.Width) * Math.Cos(angle);
        var y = Math.Max(1, size.Height) * Math.Sin(angle);
        // WPF interpolates in relative coordinates. Project the box onto
        // the actual angle so the two extreme corners reach the two colours.
        var half = (Math.Abs(x) + Math.Abs(y)) / (2 * (x * x + y * y));
        return new LinearGradientBrush(HomeColour(t.GradientA, dark), HomeColour(t.GradientB, dark),
            new Point(.5 - x * half, .5 - y * half), new Point(.5 + x * half, .5 + y * half));
    }

    private static Brush? FinishWall(Brush? wall, double intensity)
    {
        if (wall == null) return null;
        wall.Opacity = intensity;
        wall.Freeze();
        return wall;
    }

    private bool HomeCoversChrome(bool painted) => !GlassActive && HomeBackground.BehindChrome(Prefs, painted,
        Active == null || Active.Url == Address.Blank && !web.ContainsKey(Active.Id), browser.Space.Panes.Count > 1);

    private Brush HomeFieldBrush(double clarity)
    {
        var backing = ((Brush)FindResource("Ground")).Clone();
        backing.Opacity = 1 - .7 * clarity;
        return backing;
    }

    private Brush HomeSiteBrush(string resource, double opacity)
    {
        var brush = ((Brush)FindResource(resource)).CloneCurrentValue();
        brush.Opacity = opacity;
        brush.Freeze();
        return brush;
    }

    private Brush HomeSiteWarning() => SystemParameters.HighContrast ? SystemColors.WindowTextBrush :
        new SolidColorBrush(Design.IsDark(Prefs.Look) ? Color.FromRgb(250, 191, 36) : Color.FromRgb(181, 84, 10));

    private (Brush Backing, Brush Outline) HomeSiteBacking(bool floating)
    {
        if (SystemParameters.HighContrast)
            return (SystemColors.WindowBrush, SystemColors.WindowTextBrush);
        if (!floating && CurrentTheme == HomeTheme.Off) return (Brushes.Transparent, Brushes.Transparent);
        return (HomeSiteBrush("Ground", floating ? .92 : .82), (Brush)FindResource("Hairline"));
    }

    private void PaintHomeChrome(Brush wall, bool hasHeaderStrip)
    {
        Design.Use(chrome, Panel.BackgroundProperty, "Ground");
        var background = new Border { Background = wall, IsHitTestVisible = false };
        spacePaint = background;
        if (wall is LinearGradientBrush && Prefs.HomeTheme != null)
            background.SizeChanged += (_, e) => background.Background = HomeWall(e.NewSize);
        Grid.SetRowSpan(background, 2);
        Panel.SetZIndex(background, -10);
        chrome.Children.Insert(0, background);
        stageCard.Background = Brushes.Transparent;
        var tint = HomeSiteBrush("Ground", HomeBackground.ChromeTint);
        Border TintLayer()
        {
            var layer = new Border { Background = tint, IsHitTestVisible = false };
            System.Windows.Automation.AutomationProperties.SetAutomationId(layer, "HomeChromeTint");
            return layer;
        }
        if (stageCard.WallpaperPage)
        {
            // Keep the wallpaper continuous. Tint the frame up to the exact
            // page contour, including the gutters and the corner cutouts.
            var frame = TintLayer();
            Grid.SetRowSpan(frame, 2);
            Panel.SetZIndex(frame, -9);
            chrome.Children.Insert(1, frame);
            Rect previous = Rect.Empty;
            Geometry? contour = null;
            void UpdateFrame(object? sender, EventArgs e)
            {
                if (frame.Parent != chrome || cardBody.Clip is not { } edge) return;
                var origin = stageCard.TranslatePoint(new Point(), frame);
                var layout = new Rect(origin, frame.RenderSize);
                if (previous == layout && contour == edge) return;
                previous = layout;
                contour = edge;
                var hole = edge.Clone();
                hole.Transform = new TranslateTransform(origin.X, origin.Y);
                var mask = new GeometryGroup { FillRule = FillRule.EvenOdd };
                mask.Children.Add(new RectangleGeometry(new Rect(frame.RenderSize)));
                mask.Children.Add(hole);
                mask.Freeze();
                frame.Clip = mask;
            }
            frame.LayoutUpdated += UpdateFrame;
            frame.Unloaded += (_, _) => frame.LayoutUpdated -= UpdateFrame;
            // A toolbar inside the page sits in the cutout, outside the tint.
            foreach (var panel in cardBody.Children.OfType<Panel>().Where(panel => DockPanel.GetDock(panel) == Dock.Top))
                panel.Background = tint;
            return;
        }
        if (hasHeaderStrip) chrome.Children.Insert(1, TintLayer());
        if (sidebar.Parent == scene)
        {
            // The tab controls are inset. Tint the entire cell underneath them.
            var column = TintLayer();
            Grid.SetColumn(column, Grid.GetColumn(sidebar));
            Panel.SetZIndex(column, -1);
            scene.Children.Add(column);
        }
        foreach (var bar in cardBody.Children.OfType<Panel>().Concat(page.Children.OfType<Panel>()).Where(panel => DockPanel.GetDock(panel) == Dock.Top))
            bar.Background = tint;
    }

    // The resting field and the live address editor use the same pane-local
    // geometry, including the sidebar offset and the high field preference.
    private void TuneHomeCard(Border card, Border? shadow, double left, double right)
    {
        if (address == null || Active == null) return;
        if (Active.Url != Address.Blank ||
            paneBorders.FirstOrDefault(pane => Equals(pane.Tag, Active.Id))?.Child is not FrameworkElement pane ||
            !pane.IsLoaded) return;
        var high = Prefs.NewTabFieldHigh && browser.Space.Panes.Count == 1;
        var tuning = high || SystemParameters.HighContrast || CurrentTheme == HomeTheme.Off ? null : Prefs.HomeTuning;
        var field = HomeBackground.Field(pane.ActualWidth, pane.ActualHeight, tuning, high);
        var y = pane.TranslatePoint(new Point(), root).Y + field.Top;
        card.Width = field.Width;
        card.Margin = new Thickness(left, y, right, 0);
        card.MaxHeight = Math.Max(field.Height, ActualHeight - y - 10);
        card.CornerRadius = new CornerRadius(14 * field.Scale);
        address.FontSize = Omnibox.FieldFontSize * field.Scale;
        address.MinHeight = Math.Max(24, field.Height - 16);
        if (tuning != null)
        {
            card.Background = HomeFieldBrush(Prefs.HomeTuning.FieldClarity);
            if (shadow != null) shadow.Opacity = .06 * (1 - tuning.FieldClarity);
        }
    }
}
