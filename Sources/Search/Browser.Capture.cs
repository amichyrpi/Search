using System.Runtime.InteropServices;
using System.Windows.Automation;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Kind = Microsoft.Web.WebView2.Core.CoreWebView2PermissionKind;

namespace Search.Windows;

internal sealed partial class TabPage
{
    private Action<bool, bool>? permissionAnswer;
    private bool notificationPrompt;
    internal bool PermissionPending => permissionAnswer != null;

    internal bool CancelPermission()
    {
        if (permissionAnswer == null) return false;
        permissionAnswer(false, false);
        return true;
    }

    private bool CanAsk => visible && !disposed && !owner.IsClosed && owner.IsVisible && (IsPeek || owner.Active == Tab);

    private void PermissionRequested(object? sender, CoreWebView2PermissionRequestedEventArgs args)
    {
        if (WebMIDIWindows.DenyNative(args)) return;
        args.Handled = true;
        // Chromium enforces the loopback destination, CORS and preflights. Never
        // persist a runtime grant or extend it to LAN devices or another frame.
        if (args.PermissionKind == CoreWebView2PermissionKind.LoopbackNetwork)
        {
            args.SavesInProfile = false;
            args.State = !disposed && app.DeveloperMode.AllowsLoopback(Source, args.Uri, Tab.Private)
                ? CoreWebView2PermissionState.Allow : CoreWebView2PermissionState.Deny;
            return;
        }
        var kind = args.PermissionKind;
        if (!Uri.TryCreate(args.Uri, UriKind.Absolute, out var url) || app.IsTest && kind == Kind.Geolocation)
        {
            args.SavesInProfile = false;
            args.State = CoreWebView2PermissionState.Deny;
            return;
        }
        var deferral = args.GetDeferral();
        AskPermission(url, kind, (allow, keep) =>
        {
            try
            {
                args.SavesInProfile = keep;
                args.State = allow ? CoreWebView2PermissionState.Allow : CoreWebView2PermissionState.Deny;
            }
            catch (Exception error) when (error is InvalidOperationException or COMException) { }
            finally { deferral.Dispose(); }
        });
    }

    private void ScreenCaptureStarting(object? sender, CoreWebView2ScreenCaptureStartingEventArgs args)
    {
        // WebView2 owns the picker. Consent here only opens it and is never saved.
        args.Handled = true;
        args.Cancel = true;
        if (app.IsTest || !Uri.TryCreate(args.OriginalSourceFrameInfo?.Source, UriKind.Absolute, out var url)) return;
        var deferral = args.GetDeferral();
        AskPermission(url, null, (allow, _) =>
        {
            try { args.Cancel = !allow; }
            catch (Exception error) when (error is InvalidOperationException or COMException) { }
            finally { deferral.Dispose(); }
        });
    }

    // Screen capture has a separate event and no CoreWebView2PermissionKind.
    internal void AskPermission(Uri requester, Kind? kind, Action<bool, bool> answer)
    {
        var notification = kind == Kind.Notifications;
        var location = kind == Kind.Geolocation;
        var screen = kind == null;
        bool Eligible() => CanAsk && requester.IsAbsoluteUri && requester.Scheme is "http" or "https" &&
            requester.UserInfo.Length == 0 && requester.Host.Length > 0 &&
            (owner.FrontPeek is { } front ? front == this : !IsPeek) &&
            (!notification || app.Prefs.SiteNotifications && !Tab.Private) &&
            (!(notification || location) || FormRelay.SameOrigin(requester, Source));
        if (PermissionPending || !Eligible())
        {
            answer(false, false);
            return;
        }

        var panel = new StackPanel();
        var card = new Border
        {
            Child = panel, CornerRadius = new CornerRadius(18), Padding = new Thickness(15, 11, 15, 11),
            BorderThickness = new Thickness(1), Margin = new Thickness(8),
            VerticalAlignment = VerticalAlignment.Top, HorizontalAlignment = HorizontalAlignment.Center,
            MaxWidth = 390
        };
        Design.Use(card, Border.BackgroundProperty, "Ground");
        Design.Use(card, Border.BorderBrushProperty, "Hairline");
        var origin = new UriBuilder(requester) { Host = requester.IdnHost }.Uri.GetLeftPart(UriPartial.Authority);
        var reason = kind switch
        {
            null => "wants to share your screen",
            Kind.Geolocation => "wants to know your location",
            Kind.Notifications => "wants to send you notifications",
            Kind.Camera => "wants to use your camera",
            Kind.Microphone => "wants to use your microphone",
            Kind.ClipboardRead => "wants to read your clipboard",
            Kind.LocalFonts => "wants to list the fonts installed on your device",
            _ => "wants to use " + kind
        };
        var message = origin + " " + reason;
        AutomationProperties.SetName(card, message);
        AutomationProperties.SetAutomationId(card, "PagePermission");
        var title = Design.Text(message, "Ink", 13);
        title.FontWeight = FontWeights.SemiBold;
        title.TextWrapping = TextWrapping.Wrap;
        title.TextTrimming = TextTrimming.None;
        panel.Children.Add(title);
        if (screen || location)
        {
            var hint = Design.Text(screen
                ? "You choose what to share in the next window."
                : "Windows location settings also apply.", "Muted", 12);
            hint.TextWrapping = TextWrapping.Wrap;
            hint.Margin = new Thickness(0, 4, 0, 0);
            panel.Children.Add(hint);
        }
        var choices = new WrapPanel
        {
            HorizontalAlignment = HorizontalAlignment.Right, IsEnabled = false, Margin = new Thickness(0, 8, 0, 0)
        };
        var delay = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        void Button(string label, bool allow, bool keep)
        {
            var button = Design.ActionPill(label, label, () => Respond(allow, keep), filled: allow && (!keep || notification));
            button.Margin = new Thickness(2);
            choices.Children.Add(button);
        }
        Button("Don't allow", false, !screen);
        if (screen) Button("Choose what to share…", true, false);
        else if (notification) Button("Allow", true, true);
        else
        {
            Button("Allow once", true, false);
            if (!Tab.Private) Button("Always allow", true, true);
        }
        panel.Children.Add(choices);
        delay.Tick += (_, _) => { delay.Stop(); choices.IsEnabled = true; };
        notificationPrompt = notification;
        permissionAnswer = Finish;
        container.Children.Add(card);
        delay.Start();

        void Respond(bool allow, bool keep)
        {
            if (choices.IsEnabled && owner.IsActive) Finish(allow, keep);
        }

        void Finish(bool allow, bool keep)
        {
            if (permissionAnswer != Finish) return;
            permissionAnswer = null;
            notificationPrompt = false;
            delay.Stop();
            container.Children.Remove(card);
            var active = Eligible();
            answer(active && allow, active && keep && !Tab.Private);
        }
    }
}
