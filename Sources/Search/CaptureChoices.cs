using System.Runtime.InteropServices;
using System.Windows.Automation;
using Kind = Microsoft.Web.WebView2.Core.CoreWebView2PermissionKind;
using State = Microsoft.Web.WebView2.Core.CoreWebView2PermissionState;
using Microsoft.Web.WebView2.Core;

namespace Search.Windows;

internal sealed partial class WpfSettings
{
    internal static string? PermissionName(CoreWebView2PermissionKind kind) => kind switch
    {
        CoreWebView2PermissionKind.Camera => "Camera",
        CoreWebView2PermissionKind.Microphone => "Microphone",
        CoreWebView2PermissionKind.Geolocation => "Location",
        CoreWebView2PermissionKind.Notifications => "Notifications",
        _ => null
    };

    private async Task ShowPermissions(StackPanel host)
    {
        try
        {
            if (await browser.BrowserProfile() is not { } profile || !host.IsDescendantOf(contentRows) || browser.IsClosed)
                return;
            var saved = await profile.GetNonDefaultPermissionSettingsAsync();
            if (!host.IsDescendantOf(contentRows) || browser.IsClosed) return;
            host.Children.Clear();
            foreach (var record in saved.OrderBy(item => item.PermissionOrigin, StringComparer.OrdinalIgnoreCase)
                .ThenBy(item => item.PermissionKind))
            {
                if (PermissionName(record.PermissionKind) is not { } name ||
                    record.PermissionState == CoreWebView2PermissionState.Default) continue;
                var origin = record.PermissionOrigin;
                var state = record.PermissionState == CoreWebView2PermissionState.Allow ? "Allowed" : "Denied";
                var line = new DockPanel { Margin = new Thickness(7, 4, 7, 4) };
                var reset = Design.ActionPill("Reset", $"Reset {name} for {origin}", async () =>
                {
                    if (!host.IsDescendantOf(contentRows)) return;
                    try
                    {
                        await profile.SetPermissionStateAsync(record.PermissionKind, origin, CoreWebView2PermissionState.Default);
                        await ShowPermissions(host);
                    }
                    catch (Exception error) when (error is COMException or InvalidOperationException or ArgumentException)
                    {
                        message.Text = error.Message;
                    }
                });
                reset.VerticalAlignment = VerticalAlignment.Center;
                DockPanel.SetDock(reset, Dock.Right);
                line.Children.Add(reset);
                var info = new StackPanel();
                var address = Design.Text(origin);
                address.ToolTip = origin;
                info.Children.Add(address);
                info.Children.Add(Design.Text($"{name} · {state}", "Muted", 12));
                line.Children.Add(info);
                host.Children.Add(line);
            }
            if (host.Children.Count == 0)
                host.Children.Add(Design.Text("No saved permissions in this profile", "Muted", 12));
            var location = Design.Button("Windows location settings…", "Open Windows location settings", () =>
            {
                try { App.OpenSystem("ms-settings:privacy-location"); }
                catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    message.Text = "Open Location under Privacy in Windows Settings.";
                }
            });
            location.HorizontalAlignment = HorizontalAlignment.Left;
            location.Margin = new Thickness(0, 7, 0, 0);
            host.Children.Add(location);
        }
        catch (Exception error) when (error is COMException or InvalidOperationException or NotImplementedException)
        {
            message.Text = error.Message;
        }
    }
}

internal sealed partial class BrowserWindow
{
    private async void ShowSitePermissions(TabPage target, Uri uri, FrameworkElement? anchor, bool trailing)
    {
        if (target.Core is not { } core) return;
        var origin = new Uri(Address.WithoutCredentials(uri).GetLeftPart(UriPartial.Authority));
        var panel = new StackPanel { Margin = new Thickness(0, 5, 0, 5) };
        var title = SiteCardMenu.Row(origin.GetLeftPart(UriPartial.Authority));
        title.ToolTip = origin.GetLeftPart(UriPartial.Authority);
        panel.Children.Add(title);
        var choices = new StackPanel();
        panel.Children.Add(choices);
        panel.Children.Add(SiteCardMenu.Separator());
        panel.Children.Add(SiteCardMenu.Command("Back", () => ShowSiteCard(anchor, trailing)));
        var viewport = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        ChromeScrollbars.Use(viewport);
        DismissOverlay();
        ShowCard(viewport, anchor, 320, trailing: trailing, padding: 0);

        bool Current() => panel.IsVisible && target == (peek ?? ActivePage) && target.Core == core &&
            target.Source == uri && !target.Tab.Private;

        void Note(string text)
        {
            var note = Design.Text(text, "Muted", 11.5);
            note.TextWrapping = TextWrapping.Wrap;
            note.Margin = new Thickness(SiteCardMenu.TextInset, 7, SiteCardMenu.TextInset, 6);
            choices.Children.Add(note);
        }
        void Failed()
        {
            choices.Children.Clear();
            Note("Search couldn't update permissions. Open Site Permissions to try again.");
        }

        if (target.Tab.Private)
        {
            Note("Permissions aren't saved in a private tab.");
            return;
        }

        try
        {
            // Use this document's store, which can differ from the space's
            // default profile for a shared sign-in or a preview.
            var profile = core.Profile;
            var saved = await profile.GetNonDefaultPermissionSettingsAsync();
            if (!Current()) return;
            foreach (var kind in new[] { Kind.Camera, Kind.Microphone, Kind.Geolocation, Kind.Notifications })
            {
                var name = WpfSettings.PermissionName(kind)!;
                var state = saved.FirstOrDefault(entry => entry.PermissionKind == kind &&
                    Uri.TryCreate(entry.PermissionOrigin, UriKind.Absolute, out var site) && site == origin)?.PermissionState ?? State.Default;
                var picker = new ComboBox { Width = 96 };
                SearchPicker.Apply(picker);
                AutomationProperties.SetName(picker, name);
                foreach (var (value, label) in new[] { (State.Default, "Ask"), (State.Allow, "Allow"), (State.Deny, "Refuse") })
                {
                    var item = new ComboBoxItem { Content = label, Tag = value,
                        IsEnabled = kind != Kind.Notifications || value != State.Allow || Prefs.SiteNotifications };
                    picker.Items.Add(item);
                    if (state == value) picker.SelectedItem = item;
                }
                var row = SiteCardMenu.Row(name, trailing: picker);
                row.Margin = new Thickness(SiteCardMenu.TextInset, 3, SiteCardMenu.TextInset, 3);
                choices.Children.Add(row);
                picker.SelectionChanged += async (_, _) =>
                {
                    if (!Current() || !choices.IsEnabled ||
                        picker.SelectedItem is not ComboBoxItem { IsEnabled: true, Tag: State next } || next == state) return;
                    if (kind == Kind.Notifications && next == State.Allow && !Prefs.SiteNotifications) { Failed(); return; }
                    choices.IsEnabled = false;
                    try
                    {
                        target.CancelPermission();
                        await profile.SetPermissionStateAsync(kind, origin.AbsoluteUri, next);
                        state = next;
                    }
                    catch (Exception error) when (error is COMException or InvalidOperationException or ArgumentException or NotImplementedException)
                    {
                        Failed();
                    }
                    finally { choices.IsEnabled = true; }
                };
            }
            if (!Prefs.SiteNotifications) Note("Notifications are off in Settings › Privacy.");
        }
        catch (Exception error) when (error is COMException or InvalidOperationException or NotImplementedException)
        {
            Failed();
        }
    }
}
