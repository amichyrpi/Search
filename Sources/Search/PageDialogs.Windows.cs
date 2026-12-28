using System.Runtime.InteropServices;
using System.Windows.Automation;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;

namespace Search.Windows;

internal sealed partial class TabPage
{
    // Attach the question to the actual WebView. A move between windows carries
    // the question with it, and the other half of a split stays interactive.
    private Border? pageDialog;
    private UIElement? dialogFocus;
    private Action<bool>? answerDialog;

    internal bool CancelPageDialog()
    {
        if (answerDialog == null) return false;
        answerDialog(false);
        return true;
    }

    private void UpdatePageDialog()
    {
        if (pageDialog != null) pageDialog.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
    }

    private bool FocusPageDialog()
    {
        if (pageDialog?.IsVisible != true) return false;
        if (!pageDialog.IsKeyboardFocusWithin) dialogFocus?.Focus();
        return true;
    }

    private void PageDialogOpening(object? sender, CoreWebView2ScriptDialogOpeningEventArgs args)
    {
        if (disposed || owner.IsClosed || pageDialog != null) return;
        var kind = args.Kind;
        var prompt = kind == CoreWebView2ScriptDialogKind.Prompt;
        var leaving = kind == CoreWebView2ScriptDialogKind.Beforeunload;
        var alert = kind == CoreWebView2ScriptDialogKind.Alert;
        if (!alert && !prompt && !leaving && kind != CoreWebView2ScriptDialogKind.Confirm) return;
        var printing = kind == CoreWebView2ScriptDialogKind.Confirm && args.Message == printQuestion;
        var finishPrint = printing ? BeginPagePrint() : null;
        if (printing && finishPrint == null) return;
        // Never derive the title from the message or the top-level page. The
        // frame asking can be a different origin, including a different port.
        var origin = Uri.TryCreate(args.Uri, UriKind.Absolute, out var url) &&
            url.Scheme is "http" or "https" ? url.GetComponents(UriComponents.SchemeAndServer, UriFormat.UriEscaped) : "This page says";
        var message = printing ? "Open the print dialog for this page?" :
            leaving ? "Leave this page? Changes you made may not be saved." : args.Message;
        var entry = prompt ? Design.Entry("Your answer", args.DefaultText ?? "") : null;
        var title = Design.Text(origin, "Ink", 13);
        title.FontWeight = FontWeights.SemiBold;
        title.TextTrimming = TextTrimming.CharacterEllipsis;
        title.ToolTip = origin;
        var words = Design.Text(message, "Ink", 13);
        words.TextWrapping = TextWrapping.Wrap;
        var content = new StackPanel();
        content.Children.Add(title);
        content.Children.Add(new ScrollViewer
        {
            Content = words, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, MaxHeight = 200,
            Margin = new Thickness(0, 10, 0, 0)
        });
        if (entry != null)
        {
            entry.Margin = new Thickness(0, 10, 0, 0);
            content.Children.Add(entry);
        }
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 12, 0, 0), IsEnabled = false, Opacity = .5
        };
        var shade = ((Brush)owner.FindResource("Ground")).Clone();
        shade.Opacity = .62;
        var card = new Border
        {
            Child = content, CornerRadius = new CornerRadius(14), BorderThickness = new Thickness(1),
            MaxWidth = 380, Margin = new Thickness(16, 56, 16, 16), Padding = new Thickness(18),
            VerticalAlignment = VerticalAlignment.Top,
            Effect = new DropShadowEffect { BlurRadius = 18, ShadowDepth = 6, Direction = 270, Opacity = .14 }
        };
        Design.Use(card, Border.BackgroundProperty, "Ground");
        Design.Use(card, Border.BorderBrushProperty, "Hairline");
        var overlay = new Border
        {
            Background = shade, Focusable = true,
            Child = new ScrollViewer
            {
                Content = card, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
            }
        };
        AutomationProperties.SetAutomationId(overlay, printing ? "PrintQuestion" : "PageDialog");
        AutomationProperties.SetName(overlay, origin + " asks");
        KeyboardNavigation.SetTabNavigation(overlay, KeyboardNavigationMode.Cycle);
        Panel.SetZIndex(overlay, 50);
        var delay = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        var deferral = args.GetDeferral();
        void Finish(bool ok)
        {
            if (pageDialog != overlay) return;
            delay.Stop();
            pageDialog = null;
            dialogFocus = null;
            answerDialog = null;
            var returnFocus = overlay.IsKeyboardFocusWithin;
            container.Children.Remove(overlay);
            try
            {
                if (finishPrint != null) ok = finishPrint(ok);
                if (ok && !alert && !disposed)
                {
                    if (entry != null) args.ResultText = entry.Text;
                    args.Accept();
                }
            }
            catch (Exception error) when (error is COMException or InvalidOperationException) { }
            finally
            {
                try { deferral.Complete(); }
                catch (Exception error) when (error is COMException or InvalidOperationException) { }
            }
            if (returnFocus && visible && !disposed) FocusPage();
        }
        pageDialog = overlay;
        answerDialog = Finish;
        try
        {
            void Choose(bool ok)
            {
                if (buttons.IsEnabled && overlay.IsVisible && visible) Finish(ok);
            }
            if (!alert)
            {
                var cancel = Design.ActionPill("Cancel", "Cancel", () => Choose(false));
                cancel.Margin = new Thickness(0, 0, 8, 0);
                buttons.Children.Add(cancel);
            }
            var label = printing ? "Print…" : leaving ? "Leave" : "OK";
            var accept = Design.ActionPill(label, label, () => Choose(true), filled: true);
            buttons.Children.Add(accept);
            content.Children.Add(buttons);
            dialogFocus = (UIElement?)entry ?? overlay;
            overlay.PreviewKeyDown += (_, e) =>
            {
                if (e.Key == Key.Escape) { Finish(false); e.Handled = true; }
                if (e.Key == Key.Enter && !e.IsRepeat && !leaving && e.OriginalSource is not Button)
                {
                    Choose(true);
                    e.Handled = true;
                }
            };
            delay.Tick += (_, _) =>
            {
                delay.Stop();
                buttons.IsEnabled = true;
                buttons.Opacity = 1;
            };
            overlay.IsVisibleChanged += (_, _) =>
            {
                if (pageDialog != overlay || !overlay.IsVisible) return;
                delay.Start();
                if (owner.IsActive && !owner.AddressEditorOpen && (IsPeek || owner.Active == Tab))
                {
                    if (entry == null) overlay.Focus();
                    else { entry.Focus(); entry.SelectAll(); }
                }
            };
            DismissLoginOffer();
            UpdatePageDialog();
            container.Children.Add(overlay);
        }
        catch
        {
            Finish(false);
            throw;
        }
    }
}
