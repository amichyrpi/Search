namespace Search.Windows;

internal static partial class SmokeTest
{
    internal static void CheckTypography()
    {
        var label = Design.Text("Search", size: 12.5);
        var field = Design.Entry("Address");
        var pill = Design.ActionPill("Select", "Select", () => { });
        var heading = Design.Text("Welcome to Search", size: 24);
        Check(label.FontFamily == Design.SmallText && field.FontFamily == label.FontFamily &&
            pill.FontFamily == label.FontFamily && ((TextBlock)pill.Content).FontFamily == label.FontFamily &&
            heading.FontFamily == Design.DisplayText && Design.Icon("\uE700").FontFamily == Design.Symbols,
            "The field, button, small label and heading use the same UI family and leave symbols alone.");
        var normal = Face(label.FontFamily, FontWeights.Regular);
        var title = Face(heading.FontFamily, FontWeights.Bold);
        Check(normal.Weight == FontWeights.Regular && label.FontFamily == heading.FontFamily &&
            normal.FamilyNames.Values.Contains("Segoe UI") && title.FamilyNames.Values.Contains("Segoe UI"),
            "Chrome fonts resolve to installed faces without packaged font resources.");

        static GlyphTypeface Face(FontFamily family, FontWeight weight)
        {
            var face = new Typeface(family, FontStyles.Normal, weight, FontStretches.Normal);
            return face.TryGetGlyphTypeface(out var glyph) ? glyph :
                throw new InvalidOperationException($"Could not resolve {family.Source} {weight} in the app.");
        }
    }
}
