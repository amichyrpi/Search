using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows.Automation;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;

namespace Search.Windows;

internal sealed partial class App
{
    internal Action<Uri>? OpenAppForTest { get; set; }
}

internal sealed partial class TabPage
{
    private sealed record AppHandler(string? Id, string Name)
    {
        internal static AppHandler? Find(string scheme)
        {
            var name = DefaultBrowser.Handler(scheme, DefaultBrowser.AssociationString.FriendlyAppName);
            var exe = DefaultBrowser.Handler(scheme, DefaultBrowser.AssociationString.Executable);
            var program = DefaultBrowser.Handler(scheme, DefaultBrowser.AssociationString.ProgId);
            if (string.IsNullOrWhiteSpace(name) && string.IsNullOrWhiteSpace(exe)) return null;
            // Neither the protocol nor its display name identifies an app.
            // A replacement executable under the same ProgID must ask again.
            var id = !string.IsNullOrWhiteSpace(program) && Path.IsPathFullyQualified(exe ?? "")
                ? program + "\n" + exe : null;
            return new(id, string.IsNullOrWhiteSpace(name) ? Path.GetFileNameWithoutExtension(exe!) : name);
        }
    }

    private void LaunchingApp(object? sender, CoreWebView2LaunchingExternalUriSchemeEventArgs args)
    {
        args.Cancel = true;
        if (AppSites.Target(args.Uri) is not { } target ||
            !Uri.TryCreate(args.InitiatingOrigin, UriKind.Absolute, out var frame)) return;
        RequestApp(target, frame, args.IsUserInitiated, allowGrant: true);
    }

    // WebView2 can report the precursor of an opaque frame as the initiator.
    // Without a frame ID, only use grants when every live origin is explicit.
    private static async Task<bool> KnownAppOrigin(CoreWebView2 core, Uri frame)
    {
        try
        {
            using var tree = JsonDocument.Parse(await core.CallDevToolsProtocolMethodAsync("Page.getFrameTree", "{}"));
            var found = false;
            bool Known(JsonElement node)
            {
                if (!node.GetProperty("frame").TryGetProperty("securityOrigin", out var value) ||
                    !Uri.TryCreate(value.GetString(), UriKind.Absolute, out var origin) ||
                    BlockedPopups.Openable(origin) == null) return false;
                found |= FormRelay.SameOrigin(origin, frame);
                return !node.TryGetProperty("childFrames", out var children) || children.EnumerateArray().All(Known);
            }
            return Known(tree.RootElement.GetProperty("frameTree")) && found;
        }
        catch (Exception error) when (error is JsonException or KeyNotFoundException or COMException or InvalidOperationException)
        { return false; }
    }

    private async void RequestApp(Uri target, Uri? frame, bool clicked, bool allowGrant)
    {
        if (!CanAsk || PermissionPending || Core is not { } core || Source is not { } top || frame == null ||
            !AppSites.MayAsk(top, frame, clicked)) return;
        var revision = StoreLocationRevision;
        var source = Tab;
        var isPrivate = Tab.Private || core.Profile.IsInPrivateModeEnabled;
        bool Current() => CanAsk && !PermissionPending && Tab == source && Core == core &&
            StoreLocationRevision == revision && Source == top && (owner.IsActive || app.IsTest);
        if (!Current() || AppHandler.Find(target.Scheme) is not { } handler) return;
        var site = allowGrant && handler.Id != null && (!isPrivate || source.Private) ? AppSites.Site(top, frame) : null;
        if (site != null && !await KnownAppOrigin(core, frame)) site = null;
        if (!Current()) return;
        if (AppSites.Allowed(app.Prefs, source, site, handler.Id) ||
            target.Scheme == "tel" && clicked && Gesture.Link == target && Gesture.TakeHandOff(PopupGesture.Origin(frame), PopupGesture.Now))
            Deliver(true, false);
        else AskToOpenApp(frame, handler.Name, site == null ? null : AppSites.Offer(site, handler.Name, isPrivate), Deliver);

        async void Deliver(bool open, bool keep)
        {
            if (!open || !Current() || AppHandler.Find(target.Scheme) != handler) return;
            if (keep && site != null && handler.Id != null)
            {
                AppSites.Allow(app.Prefs, source, isPrivate, new(site, handler.Id, handler.Name));
                if (!isPrivate) app.Dirty();
            }
            if (app.IsTest)
            {
                if (app.OpenAppForTest is { } dispatch)
                {
                    dispatch(target);
                    await CloseLeftoverAppTab();
                }
                return;
            }
            try
            {
                if (await global::Windows.System.Launcher.LaunchUriAsync(target))
                    await CloseLeftoverAppTab();
                else if (Current())
                    owner.Status("No app opened this link.");
            }
            catch (Exception error) when (error is COMException or InvalidOperationException or UnauthorizedAccessException or
                ArgumentException or NotSupportedException or OperationCanceledException)
            {
                if (Current()) owner.Status("Windows couldn't open this link.");
            }
        }

        async Task CloseLeftoverAppTab()
        {
            bool Eligible() => app.Prefs.CloseTabAfterApp && !disposed && !owner.IsClosed && Tab == source && Core == core &&
                StoreLocationRevision == revision && !owner.LiftedSpace.HasValue && !Tab.IsPin && Tab.Draft.Length == 0 &&
                (IsPeek || Tab.OpenedFromAnotherApp || Tab.OpenedFrom.HasValue || Tab.LinkOpener.HasValue) &&
                target.Scheme is not ("mailto" or "tel" or "sms" or "facetime" or "facetime-audio");
            if (!Eligible() || await CheckSleep() is not { Typed: false, Busy: null } || !Eligible()) return;
            owner.PageAskedToClose(this);
        }
    }

    private void AskToOpenApp(Uri frame, string name, string? offer, Action<bool, bool> answer)
    {
        var panel = new StackPanel();
        var card = new Border
        {
            Child = panel, CornerRadius = new CornerRadius(10), Padding = new Thickness(15),
            BorderThickness = new Thickness(1), Margin = new Thickness(8),
            VerticalAlignment = VerticalAlignment.Top, HorizontalAlignment = HorizontalAlignment.Center, MaxWidth = 390
        };
        Design.Use(card, Border.BackgroundProperty, "Ground");
        Design.Use(card, Border.BorderBrushProperty, "Muted");
        var title = Design.Text($"Open “{name}”?", "Ink", 14);
        title.FontWeight = FontWeights.SemiBold;
        title.TextWrapping = TextWrapping.Wrap;
        panel.Children.Add(title);
        var message = Design.Text($"{frame.IdnHost} wants to open {name}.");
        message.TextWrapping = TextWrapping.Wrap;
        message.Margin = new Thickness(0, 5, 0, 10);
        panel.Children.Add(message);
        var remember = new CheckBox { IsChecked = false, Margin = new Thickness(0, 0, 0, 12) };
        if (offer != null)
        {
            var label = Design.Text(offer);
            label.TextWrapping = TextWrapping.Wrap;
            remember.Content = label;
            AutomationProperties.SetName(remember, offer);
            panel.Children.Add(remember);
        }
        var actions = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, IsEnabled = false };
        var delay = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        actions.Children.Add(Design.Button("Cancel", "Cancel opening app", () => Finish(false, false)));
        actions.Children.Add(Design.Button("Open", "Open app", () =>
            Finish(actions.IsEnabled, remember.IsChecked == true), "Tile"));
        panel.Children.Add(actions);
        delay.Tick += (_, _) => { delay.Stop(); actions.IsEnabled = true; };
        permissionAnswer = Finish;
        container.Children.Add(card);
        delay.Start();

        void Finish(bool open, bool keep)
        {
            if (permissionAnswer != Finish) return;
            permissionAnswer = null;
            delay.Stop();
            container.Children.Remove(card);
            answer(open, keep);
        }
    }
}
