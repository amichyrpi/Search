using System.Globalization;
using System.Text.RegularExpressions;

namespace Search.Windows;

// Keep fractional channels until the final CSS string, including when several
// translucent backgrounds contribute to the surface underneath the text.
internal readonly record struct DeveloperCssColor(double Red, double Green, double Blue, double Alpha = 1)
{
    private static readonly DeveloperCssColor White = new(255, 255, 255);
    internal static DeveloperCssColor From(Color c) => new(c.R, c.G, c.B, c.A / 255d);
    internal static DeveloperCssColor? Parse(string? css)
    {
        if (css == null || css.Length > 100) return null;
        var rgb = Regex.Match(css, @"^rgba?\((\d+),\s*(\d+),\s*(\d+)(?:,\s*(\d*\.?\d+))?\)$");
        var alpha = 1d;
        return rgb.Success && byte.TryParse(rgb.Groups[1].Value, out var r) &&
            byte.TryParse(rgb.Groups[2].Value, out var g) && byte.TryParse(rgb.Groups[3].Value, out var b) &&
            (!rgb.Groups[4].Success || double.TryParse(rgb.Groups[4].Value, NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture, out alpha) && alpha is >= 0 and <= 1)
            ? new(r, g, b, alpha) : null;
    }

    internal static DeveloperCssColor? Background(IEnumerable<string?> layers)
    {
        var stack = new Stack<DeveloperCssColor>();
        foreach (var layer in layers)
        {
            if (Parse(layer) is not { } color) return null;
            if (color.Alpha > 0) stack.Push(color);
            if (color.Alpha == 1) break;
        }
        return stack.Aggregate(White, (ground, color) => color.Over(ground));
    }

    private DeveloperCssColor Over(DeveloperCssColor ground) => new(
        Alpha * Red + (1 - Alpha) * ground.Red,
        Alpha * Green + (1 - Alpha) * ground.Green,
        Alpha * Blue + (1 - Alpha) * ground.Blue);

    private static int Channel(double value) => (int)Math.Clamp(Math.Round(value, MidpointRounding.AwayFromZero), 0, 255);
    internal string Hex => $"#{Channel(Red):x2}{Channel(Green):x2}{Channel(Blue):x2}" +
        (Alpha < 1 ? Channel(Alpha * 255).ToString("x2") : "");

    private double Luminance()
    {
        static double Linear(double value) => value <= .03928 ? value / 12.92 : Math.Pow((value + .055) / 1.055, 2.4);
        return .2126 * Linear(Red / 255) + .7152 * Linear(Green / 255) + .0722 * Linear(Blue / 255);
    }

    internal double Ratio(DeveloperCssColor background)
    {
        var back = background.Over(White);
        var a = Over(back).Luminance();
        var b = back.Luminance();
        return (Math.Max(a, b) + .05) / (Math.Min(a, b) + .05);
    }

    // Same coefficients as DeveloperColorContrast.swift, adapted from Chromium
    // DevTools ColorUtils.ts. See Resources/LICENSE-Chromium-DevTools.txt.
    internal double Apca(DeveloperCssColor background)
    {
        static double Brightness(DeveloperCssColor c)
        {
            var value = .2126729 * Math.Pow(c.Red / 255, 2.4) + .7151522 * Math.Pow(c.Green / 255, 2.4) +
                .072175 * Math.Pow(c.Blue / 255, 2.4);
            return value > .022 ? value : value + Math.Pow(.022 - value, 1.414);
        }
        var back = background.Over(White);
        var text = Brightness(Over(back));
        var ground = Brightness(back);
        if (Math.Abs(text - ground) < .0005) return 0;
        if (ground > text)
        {
            var score = (Math.Pow(ground, .56) - Math.Pow(text, .57)) * 1.14;
            return score < .1 ? 0 : (score - .027) * 100;
        }
        var reverse = (Math.Pow(ground, .65) - Math.Pow(text, .62)) * 1.14;
        return reverse > -.1 ? 0 : (reverse + .027) * 100;
    }

    // Vary HSL lightness on either side while keeping hue and saturation.
    // Recheck the rounded, CSS-serializable color before suggesting it.
    internal DeveloperCssColor? Suggestion(DeveloperCssColor background, double threshold, bool apca)
    {
        var min = Math.Min(Red, Math.Min(Green, Blue)) / 255;
        var max = Math.Max(Red, Math.Max(Green, Blue)) / 255;
        var lightness = (min + max) / 2;
        var chroma = max - min;
        var saturation = chroma == 0 ? 0 : chroma / (1 - Math.Abs(2 * lightness - 1));
        var original = this;
        DeveloperCssColor At(double light, bool rounded)
        {
            var range = (1 - Math.Abs(2 * light - 1)) * saturation;
            double Adjust(double channel)
            {
                var fraction = chroma == 0 ? .5 : (channel / 255 - min) / chroma;
                var result = 255 * (light + (fraction - .5) * range);
                return rounded ? Channel(result) : result;
            }
            return new(Adjust(original.Red), Adjust(original.Green), Adjust(original.Blue),
                rounded ? Channel(original.Alpha * 255) / 255d : original.Alpha);
        }
        bool Passes(DeveloperCssColor color) => (apca ? Math.Abs(color.Apca(background)) : color.Ratio(background)) >= threshold;
        if (Passes(this)) return this;
        DeveloperCssColor? nearest = null;
        var distance = double.MaxValue;
        foreach (var end in new[] { 0d, 1d })
        {
            if (!Passes(At(end, false))) continue;
            var near = lightness;
            var far = end;
            for (var n = 0; n < 40; n++)
            {
                var middle = (near + far) / 2;
                if (Passes(At(middle, false))) far = middle;
                else near = middle;
            }
            for (var n = 0; n < 64; n++)
            {
                var color = At(far, true);
                if (Passes(color))
                {
                    if (Math.Abs(far - lightness) < distance)
                    {
                        nearest = color;
                        distance = Math.Abs(far - lightness);
                    }
                    break;
                }
                far = Math.Clamp(far + (end == 0 ? -1 : 1) / 512d, 0, 1);
            }
        }
        return nearest;
    }
}
