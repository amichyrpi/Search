using System.Windows.Automation;
using System.Windows.Media.Imaging;

namespace Search.Windows;

internal sealed partial class App
{
    internal WindowsUpdater? SwapTestUpdater(WindowsUpdater? replacement)
    {
        if (!IsTest) throw new InvalidOperationException();
        var previous = updates;
        updates = replacement;
        return previous;
    }
}

internal static partial class SmokeTest
{
    private static async Task ExerciseUpdateNotice(App app, CancellationToken token)
    {
        var p = app.Prefs;
        var saved = (p.Layout, p.Sidebar, p.Narrowed, p.NarrowsToIcons, p.HideSidebarUntilHover, p.Look,
            p.ShowsUpdateReady, p.HiddenUpdateVersion, p.InstallsUpdates, p.SidebarWidth, p.InstantMotion);
        var previous = app.SwapTestUpdater(null);
        try
        {
            foreach (var look in new[] { Look.Dark, Look.Light })
            {
                p.Look = look;
                p.Layout = TabLayout.Sidebar;
                p.Sidebar = SidebarState.Full;
                p.HideSidebarUntilHover = p.Narrowed = p.InstallsUpdates = false;
                p.NarrowsToIcons = p.ShowsUpdateReady = p.InstantMotion = true;
                p.SidebarWidth = 240;
                p.HiddenUpdateVersion = null;
                var version = "1.0.31";
                var installs = new List<bool>();
                var completion = new TaskCompletionSource<WindowsUpdateInstall>(TaskCreationOptions.RunContinuationsAsynchronously);
                var updater = new WindowsUpdater(() => p, new WindowsUpdateProvider("Test Store", true,
                    _ => Task.FromResult(new WindowsUpdateCheck(UpdateStage.Available, "Test update", version,
                        (silent, _, _) => { installs.Add(silent); return completion.Task; }))));
                app.SwapTestUpdater(updater);
                var window = app.OpenWindow(new WindowSession { Width = 1100, Height = 670 }, show: false);
                window.ShowActivated = window.ShowInTaskbar = false;
                window.WindowStartupLocation = WindowStartupLocation.Manual;
                window.Left = window.Top = -30000;
                window.Show();
                try
                {
                    p.ShowsUpdateReady = false;
                    window.ShowSettingsCategory("About");
                    await Idle(window, token);
                    Border? Notice() => VisualChildren(window).OfType<Border>().SingleOrDefault(item =>
                        AutomationProperties.GetAutomationId(item) is "UpdateCard" or "UpdateTile" or "UpdatePill");
                    T Named<T>(string name) where T : FrameworkElement => VisualChildren(window).OfType<T>()
                        .Single(item => AutomationProperties.GetName(item) == name);
                    void Press(string title) => Named<Button>(title).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    async Task Toggle(string title)
                    {
                        var toggle = Named<CheckBox>(title);
                        toggle.IsChecked = !toggle.IsChecked;
                        toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        await Idle(window, token);
                    }
                    async Task<Border> Expect(string id, string name)
                    {
                        await Idle(window, token);
                        var b = Notice();
                        Check(b != null && AutomationProperties.GetAutomationId(b) == id &&
                            AutomationProperties.GetName(b) == name && b.ActualHeight > 15 && b.ActualWidth > 15,
                            $"Expected {id} for {name} in {look}.");
                        var point = b!.TranslatePoint(new Point(), window);
                        Check(id == "UpdatePill" ? point.Y < 60 && point.X > window.ActualWidth / 2 :
                            point.Y > window.ActualHeight / 2 && b.ActualWidth <= p.ColumnWidth, "Update notice location.");
                        var bitmap = new RenderTargetBitmap((int)b.ActualWidth, (int)b.ActualHeight, 96, 96, PixelFormats.Pbgra32);
                        bitmap.Render(b);
                        var pixels = new int[bitmap.PixelWidth * bitmap.PixelHeight];
                        bitmap.CopyPixels(pixels, bitmap.PixelWidth * 4, 0);
                        Check(pixels.Count(pixel => pixel != 0) > 40, "Update notice draws a visible control.");
                        return b;
                    }
                    async Task ChangeNotice()
                    {
                        var view = VisualChildren(window).OfType<WpfSettings>().Single();
                        var find = Named<TextBox>("Find a setting");
                        find.Text = "updates.notice";
                        await WaitForSettingsSearch(window, view, find.Text, token);
                        await Toggle("Show when an update is ready");
                        view.SwitchTo("About");
                        await Idle(window, token);
                    }
                    await ChangeNotice();
                    Check(p.ShowsUpdateReady && Notice() == null, "An earlier opt-out can be restored before the check.");
                    Press("Check for updates");
                    var first = await Expect("UpdateCard", "Update available");
                    Check(updater.State.LastChecked != null && installs.Count == 0, "Manual updates wait for Install.");
                    var stale = first.ContextMenu!.Items.OfType<MenuItem>().First();
                    Press("Hide update");
                    Check(p.HiddenUpdateVersion == version && Notice() == null, "Hide remembers this version.");
                    await updater.CheckAsync();
                    Check(Notice() == null, "An hourly check does not bring back a dismissed build.");
                    version = "1.0.32";
                    await updater.CheckAsync();
                    stale.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                    Check(installs.Count == 0, "An old menu cannot install a different build.");
                    await Expect("UpdateCard", "Update available");
                    await ChangeNotice();
                    Check(!p.ShowsUpdateReady && Notice() == null, "Update notice switch hides the card.");
                    await ChangeNotice();
                    p.Sidebar = SidebarState.Icons;
                    window.RefreshPreferences();
                    await Expect("UpdateTile", "Update available");
                    p.Sidebar = SidebarState.Full;
                    p.Narrowed = true;
                    window.RefreshPreferences();
                    await Expect("UpdateTile", "Update available");
                    p.Layout = TabLayout.AcrossTop;
                    p.Narrowed = false;
                    window.RefreshPreferences();
                    await Expect("UpdatePill", "Update available");
                    if (look == Look.Dark) Press("Update available — Install");
                    else
                    {
                        await Toggle("Install updates on its own");
                        Check(p.InstallsUpdates, "Automatic installation enabled from Settings.");
                        _ = updater.CheckAsync(manual: false);
                    }
                    Check(installs.SequenceEqual([look == Look.Light]) && Notice() == null,
                        "The notice disappears while the selected installation runs.");
                    completion.SetResult(WindowsUpdateInstall.Completed);
                    await Expect("UpdatePill", "Update ready");
                    p.Layout = TabLayout.Sidebar;
                    window.RefreshPreferences();
                    var ready = await Expect("UpdateCard", "Update ready");
                    ready.ContextMenu!.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "Hide"))
                        .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                    Check(Notice() == null && p.HiddenUpdateVersion == version, "Right-click Hide dismisses the ready build.");
                }
                finally { window.CloseRequested(); updater.Stop(); }
            }
        }
        finally
        {
            app.SwapTestUpdater(previous);
            (p.Layout, p.Sidebar, p.Narrowed, p.NarrowsToIcons, p.HideSidebarUntilHover, p.Look,
                p.ShowsUpdateReady, p.HiddenUpdateVersion, p.InstallsUpdates, p.SidebarWidth, p.InstantMotion) = saved;
            app.PreferencesChanged();
        }
    }
}
