using System.Windows.Automation;
using System.Windows.Documents;
using System.Windows.Shapes;
using ShapePath = System.Windows.Shapes.Path;

namespace Search.Windows;

// Failures belong to the pane that navigated. Build the artwork and actions
// only after a failure, and release them at the next navigation.
internal sealed class Trouble : Border
{
    internal string Text { get; private set; } = "";

    internal Trouble()
    {
        Visibility = Visibility.Collapsed;
        Design.Use(this, BackgroundProperty, "Ground");
        AutomationProperties.SetAutomationId(this, "PageTrouble");
    }

    internal void Clear()
    {
        if (Child == null) return;
        Visibility = Visibility.Collapsed;
        Child = null;
        Text = "";
    }

    internal void Show(string message, Uri? address, Action retry, Action? back)
    {
        Text = message;
        var (lead, tail, detail) = Wording(message, address);
        var page = new Grid { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
        page.ColumnDefinitions.Add(new ColumnDefinition());
        page.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var words = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        page.Children.Add(words);
        var brand = new StackPanel { Orientation = Orientation.Horizontal };
        var mark = new ShapePath { Data = Mark.Value, Stretch = Stretch.Uniform };
        Design.Use(mark, Shape.FillProperty, "Ink");
        brand.Children.Add(mark);
        var title = Design.Text("Search", "Ink", 12.5);
        title.Margin = new Thickness(7, 0, 0, 0);
        title.FontWeight = FontWeights.Medium;
        brand.Children.Add(title);
        words.Children.Add(brand);
        var headline = Design.Text("", "Ink", 34);
        headline.FontWeight = FontWeights.Medium;
        if (lead.Length > 0)
        {
            var first = new Run(lead);
            first.SetResourceReference(TextElement.ForegroundProperty, "Muted");
            headline.Inlines.Add(first);
            headline.Inlines.Add(new LineBreak());
        }
        headline.Inlines.Add(new Run(tail));
        AutomationProperties.SetName(headline, message.Split('\n')[0]);
        words.Children.Add(headline);
        var body = Design.Text("", "Muted", 14.5);
        var parts = detail.Split('\u001f');
        for (var index = 0; index < parts.Length; index++)
        {
            var run = new Run(parts[index]);
            if (index == 1)
            {
                run.SetResourceReference(TextElement.ForegroundProperty, "Ink");
                run.FontFamily = new FontFamily("Consolas");
                run.FontWeight = FontWeights.Medium;
            }
            body.Inlines.Add(run);
        }
        foreach (var line in new[] { headline, body })
        {
            line.TextWrapping = TextWrapping.Wrap;
            line.TextTrimming = TextTrimming.None;
        }
        words.Children.Add(body);
        var actions = new WrapPanel();
        actions.Children.Add(Command("Try again", "\uE72C", retry, true));
        if (back != null) actions.Children.Add(Command("Go back", "\uE76B", back, false));
        words.Children.Add(actions);
        var art = Artwork();
        Grid.SetColumn(art, 1);
        page.Children.Add(art);
        var viewport = new ScrollViewer
        {
            Content = page, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Focusable = false
        };
        viewport.SizeChanged += (_, _) => Place();
        Child = viewport;
        Visibility = Visibility.Visible;
        Place();

        void Place()
        {
            var wide = viewport.ActualWidth >= 740 && viewport.ActualHeight >= 420;
            var compact = viewport.ActualHeight < 360;
            var x = wide ? 40 : compact ? 26 : 36;
            var y = compact ? 22 : 36;
            art.Visibility = wide ? Visibility.Visible : Visibility.Collapsed;
            art.Width = Math.Clamp(viewport.ActualWidth * .27, 210, 310);
            art.Height = art.Width * 248 / 320;
            page.Margin = new Thickness(x, y, x, y);
            page.Width = Math.Max(0, Math.Min(viewport.ActualWidth - 2 * x - 8, wide ? 484 + art.Width : 460));
            mark.Height = compact ? 12 : 15;
            title.FontSize = compact ? 12 : 12.5;
            headline.FontSize = compact ? 21 : wide ? 34 : 28;
            headline.LineHeight = headline.FontSize * 1.24 + (compact ? 1 : 3);
            body.FontSize = compact ? 12.5 : 14.5;
            body.LineHeight = body.FontSize * 1.25 + (compact ? 2 : 4);
            headline.Margin = new Thickness(0, compact ? 14 : 28, 0, 0);
            body.Margin = new Thickness(0, compact ? 8 : 16, 0, 0);
            actions.Margin = new Thickness(0, compact ? 16 : 28, 0, 0);
        }
    }

    private static Button Command(string name, string glyph, Action run, bool primary)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        var ink = primary ? "Ground" : "Ink";
        row.Children.Add(Design.Icon(glyph, ink, 10.5));
        var title = Design.Text(name, ink, 13);
        title.FontWeight = FontWeights.Medium;
        title.Margin = new Thickness(7, 0, 0, 0);
        row.Children.Add(title);
        var button = Design.Button(row, name, run, primary ? "Ink" : "Wash");
        button.Tag = new CornerRadius(19);
        button.Padding = new Thickness(16, 9.5, 16, 9.5);
        button.Margin = new Thickness(0, 0, 10, 4);
        return button;
    }

    // Only the host and nonstandard port appear in the error. Never echo
    // credentials, query strings, a remote response or the document title.
    internal static (string Lead, string Tail, string Detail) Wording(string message, Uri? address)
    {
        var host = address is { IsAbsoluteUri: true, Scheme: "https" or "http" } ? address.IdnHost : "";
        var label = host.Contains(':') ? "[" + host.Trim('[', ']') + "]" : host;
        if (host.Length > 0 && !address!.IsDefaultPort) label += ":" + address.Port;
        string Site(string before, string after, string other) => host.Length == 0 ? other : before + "\u001f" + label + "\u001f" + after;
        var lines = message.Split('\n', 2);
        return message switch
        {
            "The site refused the connection." => ("The site refused", "the connection.",
                host.Length > 0 && (address!.IsLoopback || DevMode.IsLocal(host))
                    ? Site("Nothing answered at ", ". If it's your own server, make sure it's running, then try again.", "")
                    : Site("The server at ", " refused the connection. It may be down or not accepting requests right now.",
                        "The server refused the connection. It may be down or not accepting requests right now.")),
            "No connection." => ("No", "connection.", "Your PC isn't connected to the internet. Check your Wi-Fi or network connection, then try again."),
            "The site took too long to answer." => ("The site took", "too long to answer.",
                Site("The site at ", " didn't answer in time. It may be busy or temporarily unreachable.", "The site didn't answer in time. It may be busy or temporarily unreachable.")),
            DNSRetry.Trying or DNSRetry.GaveUp => ("Couldn't find", "this site.",
                Site("Search couldn't find a site at ", ". ", "Search couldn't find this site. ") +
                (message == DNSRetry.Trying ? "It's trying again on its own, and this page will load as soon as the site answers." :
                    "Check the address for typos, or make sure you're connected to the internet.")),
            "This page kept crashing." or "This page keeps stopping. Reload it to try again." or
                "The browser keeps stopping. Reload this page to try again." => ("This page kept", "crashing.",
                    "The page stopped more than once while loading. Try again. If it keeps happening, the site may be having trouble."),
            "This page kept running out of memory." => ("This page kept", "running out of memory.", "Closing a few other tabs may help. Then try again."),
            "This Wi-Fi needs you to sign in first." => ("This Wi-Fi needs you", "to sign in first.", "Join this Wi-Fi network's sign-in page to get online, then try loading the page again."),
            "Opening the document was cancelled." => ("Opening the document", "was cancelled.", "The document closed before it finished opening. Try opening it again."),
            TabPage.InterruptedNotice => ("The connection", "was lost.", "Reload this page to try again."),
            "The page didn't load." => ("The page didn't", "load.",
                Site("Search couldn't connect to ", ". Try again, or check the address.",
                    "Something went wrong while loading this page. Try again, or check the address.")),
            _ => ("", lines[0], lines.Length > 1 ? lines[1] : "Something went wrong while loading this page. Try again, or check the address.")
        };
    }

    private static readonly Lazy<Geometry> Mark = new(() =>
    {
        var path = Geometry.Parse("F0 " + WelcomePanel.Logo);
        path.Freeze();
        return path;
    });

    private static Viewbox Artwork()
    {
        var canvas = new Canvas { Width = 320, Height = 248 };
        var mark = Mark.Value.Clone();
        mark.Transform = new MatrixTransform(200 / mark.Bounds.Width, 0, 0, 90.8 / mark.Bounds.Height, 60, 78.6);
        var hatch = new StreamGeometry();
        using (var ctx = hatch.Open())
        {
            for (double x = -55; x < 272; x += 8.5)
            {
                ctx.BeginFigure(new Point(x, 181.4), false, false);
                ctx.LineTo(new Point(x + 114.8, 66.6), true, false);
            }
        }
        Draw(hatch, .20, 1).Clip = mark;
        Draw(mark, .33, 1.25);
        var arc = Draw(Orbit.Value, .22, 2);
        arc.StrokeDashArray = new DoubleCollection { 2, 5 };
        arc.StrokeDashCap = PenLineCap.Round;
        return new Viewbox { Child = canvas, Margin = new Thickness(44, 0, 0, 0), IsHitTestVisible = false };

        ShapePath Draw(Geometry geometry, double opacity, double width)
        {
            var path = new ShapePath { Data = geometry, StrokeThickness = width, Opacity = opacity, StrokeLineJoin = PenLineJoin.Round };
            Design.Use(path, Shape.StrokeProperty, "Ink");
            canvas.Children.Add(path);
            return path;
        }
    }

    // Walk the reference squircle by distance, keeping both arcs 140 units long.
    private static readonly Lazy<StreamGeometry> Orbit = new(() =>
    {
        static double Axis(double x) => 116 * Math.CopySign(Math.Pow(Math.Abs(x), .4), x);
        var points = new Point[1025];
        var distances = new double[points.Length];
        for (int i = 0; i < points.Length; i++)
        {
            var angle = 2 * Math.PI * i / 1024;
            points[i] = new Point(160 + Axis(Math.Cos(angle)), 124 + Axis(Math.Sin(angle)));
            if (i > 0) distances[i] = distances[i - 1] + (points[i] - points[i - 1]).Length;
        }
        var arcs = new StreamGeometry();
        using (var ctx = arcs.Open())
        {
            int index = 1;
            foreach (var offset in new[] { .125, .625 })
            {
                for (int i = -70; i <= 70; i++)
                {
                    var distance = distances[^1] * offset + i;
                    while (distances[index] < distance) index++;
                    var t = (distance - distances[index - 1]) / (distances[index] - distances[index - 1]);
                    var point = points[index - 1] + (points[index] - points[index - 1]) * t;
                    if (i == -70) ctx.BeginFigure(point, false, false);
                    else ctx.LineTo(point, true, false);
                }
            }
        }
        arcs.Freeze();
        return arcs;
    });
}
