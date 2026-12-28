using System.Text.Json;
using System.Windows.Automation;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseGlassSettings(App app, CancellationToken token)
    {
        const string glass = "window.glass";
        const string pages = "window.glass.pages";
        const string style = "window.glass.style";
        const string dark = "window.glass.dark";
        const string clear = "window.glass.clear";
        const string grain = "window.glass.grain";
        Check(JsonSerializer.Deserialize<Preferences>("{}") is
            { LiquidTabs: false, LiquidPins: true, Glass: false, GlassPages: false, GlassStyle: GlassStyle.Frosted, GlassDark: 0, GlassClear: .5, GlassGrain: .2 },
            "Existing preferences open with Glass off and the release defaults.");
        Check(JsonSerializer.Deserialize<Preferences>("""
            { "window.glass.dark": 1.1, "window.glass.clear": 2, "window.glass.grain": -1, "window.glass.style": "future" }
            """) is { GlassStyle: GlassStyle.Frosted, GlassDark: 1, GlassClear: 1, GlassGrain: 0 },
            "Stored amounts stay in range and unfamiliar styles fall back to Frosted.");

        var prefs = app.Prefs;
        var saved = (prefs.Glass, prefs.GlassPages, prefs.GlassStyle, prefs.GlassDark, prefs.GlassClear, prefs.GlassGrain, prefs.UsesSpaces, prefs.LiquidTabs, prefs.LiquidPins, prefs.Layout, prefs.Sidebar);
        prefs.Glass = prefs.GlassPages = prefs.UsesSpaces = false;
        prefs.Layout = TabLayout.Sidebar;
        prefs.Sidebar = SidebarState.Full;
        prefs.LiquidTabs = false;
        prefs.LiquidPins = true;
        prefs.GlassStyle = GlassStyle.Frosted;
        prefs.GlassDark = 0;
        prefs.GlassClear = .5;
        prefs.GlassGrain = .2;
        var window = app.OpenWindow(new WindowSession { Width = 1280, Height = 680 }, show: false);
        window.ShowActivated = window.ShowInTaskbar = false;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = window.Top = -30000;
        window.Show();
        try
        {
            window.ShowSettingsCategory("Appearance");
            await Idle(window, token);
            var view = VisualChildren(window).OfType<WpfSettings>().Single();
            var search = VisualChildren(view).OfType<TextBox>().Single(box => AutomationProperties.GetName(box) == "Find a setting");
            T? Find<T>(string id, DependencyObject? root = null) where T : FrameworkElement =>
                VisualChildren(root ?? view).OfType<T>().SingleOrDefault(item => AutomationProperties.GetAutomationId(item) == id);
            async Task SearchFor(string query)
            {
                search.Text = query;
                if (query.Length != 0) await WaitForSettingsSearch(window, view, query, token);
                else await Poll(() => Find<CheckBox>(glass), token, "Settings did not return to Appearance.");
                await Idle(window, token);
            }
            static void Switch(CheckBox box, bool on)
            {
                box.IsChecked = on;
                box.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }
            void ShowAdvanced() => VisualChildren(view).OfType<Button>().Single(button =>
                AutomationProperties.GetName(button) == "Advanced Appearance settings").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

            Check(Find<CheckBox>(glass) is { IsChecked: false } && Find<Border>(style) == null &&
                Find<CheckBox>(pages) == null && Find<Slider>(dark) == null && Find<Slider>(clear) == null, "Dependent options are hidden with Glass off.");
            const string lens = "tabs.liquid", pins = "tabs.liquid.pins";
            Check(Find<CheckBox>(lens) is { IsEnabled: true, IsChecked: false } && Find<CheckBox>(pins) == null,
                "The tab lens is independent of window glass.");
            await SearchFor(pins);
            Check(Find<CheckBox>(pins) is { IsEnabled: false }, "Search explains the pinned lens dependency.");
            await SearchFor("");
            Switch(Find<CheckBox>(lens)!, true);
            await Idle(window, token);
            Check(Find<CheckBox>(pins) is { IsEnabled: true, IsChecked: true }, "Pinned squares follow the tab lens by default.");
            Switch(Find<CheckBox>(pins)!, false);
            await Idle(window, token);
            var transferred = new Preferences();
            SettingsTransfer.Read(SettingsTransfer.Capture(prefs).Encode()).Apply(transferred);
            Check(!prefs.Glass && transferred is { LiquidTabs: true, LiquidPins: false } &&
                JsonSerializer.Deserialize<Preferences>(JsonSerializer.Serialize(prefs)) is { LiquidTabs: true, LiquidPins: false },
                "Both tab switches survive preferences and settings transfer independently of Glass.");
            prefs.Sidebar = SidebarState.Icons;
            app.PreferencesChanged();
            await Idle(window, token);
            Check(prefs.IconColumn && Find<CheckBox>(lens) is { IsChecked: true, IsEnabled: true } &&
                Find<CheckBox>(pins) is { IsChecked: false, IsEnabled: true },
                "The lens and its pinned option stay editable when only icons are shown.");
            Switch(Find<CheckBox>(pins)!, true);
            Switch(Find<CheckBox>(lens)!, false);
            await Idle(window, token);
            Check(!prefs.LiquidTabs && prefs.LiquidPins && Find<CheckBox>(pins) == null,
                "Switching off the icon lens hides but preserves the pin preference.");
            Switch(Find<CheckBox>(lens)!, true);
            await Idle(window, token);
            Check(Find<CheckBox>(pins) is { IsChecked: true, IsEnabled: true },
                "Switching the icon lens back on restores pinned glass.");
            prefs.Sidebar = SidebarState.Full;
            app.PreferencesChanged();
            await Idle(window, token);
            await SearchFor(dark);
            Check(Find<Slider>(dark) is { IsEnabled: false }, "Dark layer search explains the Glass dependency.");
            await SearchFor(style);
            Check(Find<Border>(style) is { IsEnabled: false }, "Search explains that Glass style needs Glass on.");
            await SearchFor("");
            Switch(Find<CheckBox>(glass)!, true);
            await Idle(window, token);
            var glassRow = VisualChildren(view).OfType<Grid>().Single(row => AutomationProperties.GetName(row) == "Glass");
            var styleOptions = VisualChildren(Find<Border>(style)!).OfType<RadioButton>().ToArray();
            Check(prefs.Glass && Find<CheckBox>(pages, glassRow) is { IsEnabled: true, IsChecked: false } &&
                styleOptions.Length == 2 && styleOptions.All(option => option.IsEnabled) &&
                AutomationProperties.GetName(styleOptions.Single(option => option.IsChecked == true)) == "Frosted",
                "Glass updates live, shows Pages beneath the switch and offers both Windows styles.");
            Switch(Find<CheckBox>(pages)!, true);
            var liquid = VisualChildren(Find<Border>(style)!).OfType<RadioButton>()
                .Single(option => AutomationProperties.GetName(option) == "Liquid");
            liquid.IsChecked = true;
            var transparency = Find<Slider>(clear)!;
            Check(prefs.GlassPages && prefs.GlassStyle == GlassStyle.Liquid && transparency.Value == .5 &&
                Find<Slider>(grain) == null, "Transparency is available while Grain starts under Advanced.");
            var shade = Find<Slider>(dark)!;
            shade.Value = .4;
            Check(prefs.GlassDark == .4 && shade == Find<Slider>(dark), "Darkening the glass preserves the active slider.");
            transparency.Value = .65;
            await Idle(window, token);
            ShowAdvanced();
            await Idle(window, token);
            Find<Slider>(grain)!.Value = .45;

            prefs.UsesSpaces = true;
            app.PreferencesChanged();
            await Idle(window, token);
            Check(Find<Slider>(clear) == null && Find<Slider>(grain) == null && Find<Slider>(dark) is { IsEnabled: true, Value: .4 },
                "With Spaces on, both sliders leave Appearance.");
            await SearchFor(clear);
            Check(Find<Slider>(clear) is { IsEnabled: false } result &&
                AutomationProperties.GetHelpText(result).Contains("the space's menu", StringComparison.Ordinal),
                "Searching for the relocated slider directs the user to the space's menu.");
            await SearchFor("");
            window.ColorSpace();
            await Idle(window, token);
            var pickerClear = Find<Slider>(clear, window)!;
            var pickerGrain = Find<Slider>(grain, window)!;
            Check(pickerClear.Value == .65 && pickerGrain.Value == .45, "The color picker uses the same window-wide preferences.");
            pickerClear.Value = .7;
            pickerGrain.Value = .35;
            Check(prefs.GlassClear == .7 && prefs.GlassGrain == .35 &&
                ReferenceEquals(pickerClear, Find<Slider>(clear, window)), "Both color sliders update live without replacing the controls.");
            VisualChildren(window).OfType<Button>().Single(button => AutomationProperties.GetName(button) == "Done")
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

            var json = JsonSerializer.SerializeToElement(prefs);
            Check(json.GetProperty(glass).GetBoolean() && json.GetProperty(pages).GetBoolean() &&
                json.GetProperty(style).GetString() == "liquid" && json.GetProperty(clear).GetDouble() == .7 &&
                json.GetProperty(dark).GetDouble() == .4 && json.GetProperty(grain).GetDouble() == .35 && json.Deserialize<Preferences>() is
                    { Glass: true, GlassPages: true, GlassStyle: GlassStyle.Liquid, GlassDark: .4, GlassClear: .7, GlassGrain: .35 },
                "Glass settings round-trip using Search preference keys and style names.");

            Switch(Find<CheckBox>(glass)!, false);
            window.ColorSpace();
            await Idle(window, token);
            Check(Find<Slider>(clear, window) == null && Find<Slider>(grain, window) == null && prefs.GlassPages &&
                prefs.GlassStyle == GlassStyle.Liquid, "Turning off Glass hides its options and keeps the selected values.");
        }
        finally
        {
            window.CloseRequested();
            (prefs.Glass, prefs.GlassPages, prefs.GlassStyle, prefs.GlassDark, prefs.GlassClear, prefs.GlassGrain, prefs.UsesSpaces, prefs.LiquidTabs, prefs.LiquidPins, prefs.Layout, prefs.Sidebar) = saved;
            app.PreferencesChanged();
        }
        await ExerciseSpaceLookPreview(app, token);
    }
}
