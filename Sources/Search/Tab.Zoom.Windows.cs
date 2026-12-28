using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows.Automation;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;

namespace Search.Windows;

internal sealed partial class TabPage
{
    private bool zoomApplied;
    private string? appliedHost;
    private double appliedDefault;
    private bool appliedPdf;
    private WeakReference<ZoomControls>? zoomControls;

    internal double PageScale => control.ZoomFactor;

    private void ObserveZoom(CoreWebView2 core)
    {
        container.ClipToBounds = true;
        control.SizeChanged += (_, _) => ClearSmartZoom();
        control.IsVisibleChanged += (_, _) => ClearSmartZoom();
        control.PreviewMouseDown += (_, args) =>
        {
            if (!SmartClick(args.ChangedButton, args.ClickCount, Keyboard.Modifiers)) return;
            args.Handled = true;
            _ = SmartZoom(args.GetPosition(control));
        };
        core.SourceChanged += (_, args) =>
        {
            if (disposed || !args.IsNewDocument) return;
            // Host-applied WebView2 zoom carries over to the next navigation.
            // Replace it as soon as the new document commits, including redirects.
            ClearSmartZoom();
            zoomApplied = false;
            Tab.Zoom = null;
            SetZoom();
        };
        control.ZoomFactorChanged += (_, _) =>
        {
            if (disposed || Core == null) return;
            ClearSmartZoom();
            if (Tab.Zoom != null) Tab.Zoom = control.ZoomFactor;
            if (zoomControls?.TryGetTarget(out var controls) == true) controls.Refresh();
        };
    }

    internal static bool SmartClick(MouseButton button, int clicks, ModifierKeys modifiers) =>
        button == MouseButton.Left && clicks == 2 && modifiers == (ModifierKeys.Control | ModifierKeys.Alt);

    private bool smartZooming;
    private ScaleTransform? smartTransform;

    private void ClearSmartZoom()
    {
        if (smartTransform == null) return;
        smartTransform.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        smartTransform.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        control.ClearValue(UIElement.RenderTransformProperty);
        smartTransform = null;
    }

    internal static DoubleAnimationUsingKeyFrames? SmartAnimation(double from, double to,
        bool instant, bool clientAnimations, bool light)
    {
        if (instant || !clientAnimations || from == to) return null;
        var duration = TimeSpan.FromMilliseconds(light ? 160 : 240);
        var animation = new DoubleAnimationUsingKeyFrames { Duration = duration, FillBehavior = FillBehavior.Stop };
        animation.KeyFrames.Add(new DiscreteDoubleKeyFrame(from, KeyTime.FromTimeSpan(TimeSpan.Zero)));
        animation.KeyFrames.Add(new SplineDoubleKeyFrame(to, KeyTime.FromTimeSpan(duration),
            new KeySpline(.42, 0, .58, 1)));
        return animation;
    }

    private void MoveSmartZoom(double scale, double centerX, double centerY)
    {
        // Reverse from the displayed scale even when another tap arrives mid-transition.
        var from = smartTransform?.ScaleX ?? 1;
        ClearSmartZoom();
        var animation = SmartAnimation(from, scale, app.Prefs.InstantMotion,
            SystemParameters.ClientAreaAnimation, app.Prefs.SavePower && SleepResources.Saving);
        if (animation == null && scale == 1) return;
        var transform = new ScaleTransform(scale, scale, centerX, centerY);
        control.RenderTransform = smartTransform = transform;
        if (animation == null) return;
        var clock = animation.CreateClock();
        clock.Completed += (_, _) =>
        {
            if (smartTransform != transform) return;
            if (scale == 1) ClearSmartZoom();
            else
            {
                transform.BeginAnimation(ScaleTransform.ScaleXProperty, null);
                transform.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            }
        };
        transform.ApplyAnimationClock(ScaleTransform.ScaleXProperty, clock);
        transform.ApplyAnimationClock(ScaleTransform.ScaleYProperty, clock);
    }

    internal async Task<bool> SmartZoom(Point point)
    {
        if (smartZooming || !control.IsVisible || Core is not { Settings.IsPinchZoomEnabled: true } core ||
            Loading || !new Rect(control.RenderSize).Contains(point)) return false;
        if (smartTransform is { } current &&
            (double)current.GetAnimationBaseValue(ScaleTransform.ScaleXProperty) > 1)
        {
            MoveSmartZoom(1, current.CenterX, current.CenterY);
            return true;
        }
        var navigation = currentNavigationId;
        var size = control.RenderSize;
        var zoom = PageScale;
        bool Current() => Core == core && navigation == currentNavigationId && control.IsVisible &&
            size == control.RenderSize && zoom == PageScale;
        smartZooming = true;
        try
        {
            var x = point.X / zoom;
            var y = point.Y / zoom;
            using var tree = await Call("Page.getFrameTree", new { });
            if (!Current()) return false;
            var frameId = tree.RootElement.GetProperty("frameTree").GetProperty("frame").GetProperty("id").GetString();
            using var world = await Call("Page.createIsolatedWorld", new { frameId, worldName = "Search.SmartZoom" });
            if (!Current()) return false;
            var executionContextId = world.RootElement.GetProperty("executionContextId").GetInt32();
            // Choose the innermost useful column in the renderer's isolated world.
            using var block = await Call("Runtime.callFunctionOn", new
            {
                executionContextId, returnByValue = true, arguments = new[] { new { value = x }, new { value = y } },
                functionDeclaration = """
                    function(x,y) {
                      const v = visualViewport, s = v.scale, width = v.width * s;
                      const el = document.elementFromPoint(x / s + v.offsetLeft, y / s + v.offsetTop);
                      if (!el || el.closest('a,button,input,textarea,select,[contenteditable=true]')) return null;
                      let best;
                      for (let e = el; e && e !== document.documentElement; e = e.parentElement) {
                        const r = e.getBoundingClientRect(), d = getComputedStyle(e).display;
                        if (r.width < 80 || r.height < 16 || d === 'inline' || d === 'contents') continue;
                        if (!best) best = r;
                        if (r.width >= Math.max(240, v.width * .2)) { best = r; break; }
                      }
                      const r = best || el.getBoundingClientRect();
                      return [s,width,r.left-v.offsetLeft,r.width,v.pageLeft,v.pageTop];
                    }
                    """
            });
            if (!Current() || !block.RootElement.GetProperty("result").TryGetProperty("value", out var box) ||
                box.ValueKind != JsonValueKind.Array || box.GetArrayLength() != 6) return false;
            var scale = box[0].GetDouble();
            var width = box[1].GetDouble();
            var startX = box[4].GetDouble();
            var startY = box[5].GetDouble();
            var target = PageZoom.SmartTarget(x, y, scale, width, box[2].GetDouble(), box[3].GetDouble(), startX, startY);
            if (scale > 1.05)
            {
                await ResetPinch(core);
                return Current();
            }
            // Magnify the composition surface without reflowing or saving a site zoom.
            var ratio = target.Scale;
            var dx = Math.Clamp((target.X - startX) * zoom * ratio, 0, size.Width * (ratio - 1));
            var dy = Math.Clamp((target.Y - startY) * zoom * ratio, 0, size.Height * (ratio - 1));
            MoveSmartZoom(ratio, dx / (ratio - 1), dy / (ratio - 1));
            return true;
        }
        catch (Exception error) when (error is COMException or InvalidOperationException or ArgumentException or
            TaskCanceledException or JsonException or KeyNotFoundException or TimeoutException) { return false; }
        finally { smartZooming = false; }

        async Task<JsonDocument> Call(string method, object args) => JsonDocument.Parse(
            await core.CallDevToolsProtocolMethodAsync(method, JsonSerializer.Serialize(args)).WaitAsync(TimeSpan.FromSeconds(2)));
    }

    internal void SetZoom(double? newValue = null) => ApplyZoom(newValue, reset: false);

    private void ApplyZoom(double? newValue, bool reset)
    {
        if (Core == null || Source is not { } address) return;
        var prefs = app.Prefs;
        var host = PageZoom.Host(address);
        var pdf = PageZoom.IsPdf(address, RemoteMarkdown.ContentType(this, address));
        var home = PageZoom.Default(prefs);
        var manual = reset || newValue.HasValue;
        // Don't undo a private tab's temporary scale on unrelated preference
        // changes, or a PDF's scale on changes to the site default.
        if (!manual && zoomApplied && host == appliedHost && pdf == appliedPdf && (pdf || appliedDefault == home)) return;

        var legacy = owner.Site(this, address);
        var desired = reset ? (pdf ? 1 : home) : newValue is { } value ? PageZoom.Limit(value, pdf) :
            PageZoom.ForPage(prefs, address, legacy, pdf);
        zoomApplied = true;
        appliedHost = host;
        appliedDefault = home;
        appliedPdf = pdf;
        var changed = Math.Abs(control.ZoomFactor - desired) > PageZoom.Epsilon;
        if (changed) control.ZoomFactor = desired;
        if (manual || changed || desired != 1 || Tab.Zoom != null) Tab.Zoom = desired;
        if (zoomControls?.TryGetTarget(out var controls) == true) controls.Refresh();
        if (!manual) return;
        if (PageZoom.Remember(prefs, address, desired, Tab.Private || owner.PrivateWindow, pdf, legacy)) app.Dirty();
        if (changed) owner.Status("Zoom " + PageZoom.Percent(desired));
    }

    internal void ZoomBy(double factor)
    {
        if (Core != null) SetZoom(control.ZoomFactor * factor);
    }

    internal void ResetZoom()
    {
        ClearSmartZoom();
        ApplyZoom(null, reset: true);
        if (Core is { } core) _ = ResetPinch(core);
    }

    private static async Task ResetPinch(CoreWebView2 core)
    {
        // WebView2's pinch is a separate visual viewport scale.
        try { await core.CallDevToolsProtocolMethodAsync("Emulation.resetPageScaleFactor", "{}"); }
        catch (Exception error) when (error is COMException or InvalidOperationException or ArgumentException or TaskCanceledException) { }
    }

    internal void AttachZoomControls(ZoomControls controls) => zoomControls = new(controls);
}

internal sealed partial class BrowserWindow
{
    private bool RunZoomVariant(Key key, ModifierKeys mods)
    {
        if (address?.IsKeyboardFocusWithin == true) return false;
        var id = (key, mods) switch
        {
            (Key.OemPlus, Ctrl | Shift) or (Key.Add, Ctrl) => "zoomIn",
            (Key.Subtract, Ctrl) => "zoomOut",
            (Key.NumPad0, Ctrl) => "zoomReset",
            _ => null
        };
        if (id == null || Prefs.Shortcuts.ContainsKey(id)) return false;
        // A user binding to the same physical key takes precedence.
        if (Prefs.Shortcuts.Values.Any(value => value.Length > 0 && ParseShortcut(value, out var custom, out var held)
            && key == custom && mods == held)) return false;
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, () => ExecuteCommand(id));
        return true;
    }

    private void ZoomCommand(string id)
    {
        var reset = id == "zoomReset";
        var factor = id == "zoomIn" ? WheelZoom.Step : 1 / WheelZoom.Step;
        if (ZoomSpacesSpread(reset ? null : factor)) return;
        if (peek == null)
        {
            if (CurrentMarkdown is { } document)
            {
                if (reset) document.ResetZoom();
                else document.ZoomBy(factor);
                return;
            }
            if (Active is { } tab && Address.IsInternal(tab.Url))
            {
                ZoomOwnPage(tab, reset ? null : factor);
                return;
            }
        }
        var target = peek ?? ActivePage;
        if (reset) target?.ResetZoom();
        else target?.ZoomBy(factor);
    }

    private void InstallOwnPageZoom(Tab tab, Border pane)
    {
        if (!Address.IsInternal(tab.Url)) return;
        var scale = tab.Zoom ?? 1;
        pane.LayoutTransform = new ScaleTransform(scale, scale);
        pane.PreviewMouseWheel += (_, args) =>
        {
            if (WheelFactor(args.Delta, Keyboard.Modifiers, args.StylusDevice != null, Prefs.WheelZoom) is not { } factor) return;
            ZoomOwnPage(tab, factor);
            args.Handled = true;
        };
    }

    private void ZoomOwnPage(Tab tab, double? factor)
    {
        if (paneBorders.FirstOrDefault(pane => Equals(pane.Tag, tab.Id)) is not { } pane) return;
        var scale = tab.Zoom ?? 1;
        var wanted = factor == null ? 1 : PageZoom.Limit(scale * factor.Value);
        if (Math.Abs(wanted - scale) <= PageZoom.Epsilon) return;
        tab.Zoom = wanted;
        pane.LayoutTransform = new ScaleTransform(wanted, wanted);
        Status("Zoom " + PageZoom.Percent(wanted));
    }

    private void AddZoomControls(Panel panel, TabPage target, Uri uri)
    {
        var controls = new ZoomControls("Zoom out", PageZoom.ActualSizeTitle(Prefs), "Zoom in",
            () => target.PageScale, direction =>
            {
                if (target.IsDisposed || target.Source != uri) return;
                if (direction == 0) target.ResetZoom();
                else target.ZoomBy(direction > 0 ? WheelZoom.Step : 1 / WheelZoom.Step);
            }, siteCard: true, shortcut: SiteCardShortcutHelp);
        controls.VerticalAlignment = VerticalAlignment.Center;
        var row = SiteCardMenu.Row("Zoom", trailing: controls);
        row.Margin = new Thickness(SiteCardMenu.TextInset, 0, 8, 0);
        panel.Children.Add(row);
        target.AttachZoomControls(controls);
    }
}

internal sealed partial class WpfSettings
{
    private void PageZoomSetting()
    {
        var controls = new ZoomControls("Decrease default page zoom", "Reset default page zoom", "Increase default page zoom",
            () => PageZoom.Default(Prefs), direction =>
            {
                var wanted = PageZoom.StepDefault(Prefs.DefaultZoom, direction);
                if (wanted == Prefs.DefaultZoom) return;
                Prefs.DefaultZoom = wanted;
                Changed();
            });
        controls.ToolTip = "Where every site starts. Ctrl++ and Ctrl+− are kept for each site. Ctrl+Alt+double-click a column to zoom in or back out.";
        Row("Page zoom", controls);
    }
}

internal sealed class ZoomControls : StackPanel
{
    private readonly Button reset;
    private readonly Func<double> current;

    internal ZoomControls(string smaller, string home, string larger, Func<double> current, Action<int> change,
        bool siteCard = false, Func<string, string, string>? shortcut = null)
    {
        this.current = current;
        Orientation = Orientation.Horizontal;
        Children.Add(Step("−", smaller, -1));
        reset = Step("", home, 0);
        if (!siteCard) reset.MinWidth = 56;
        Children.Add(reset);
        Children.Add(Step("+", larger, 1));
        Refresh();

        Button Step(string label, string help, int direction)
        {
            void Run()
            {
                change(direction);
                Refresh();
            }

            if (!siteCard) return Design.Button(label, help, Run);
            var button = SiteCardMenu.ZoomStep(label, help, Run, reset: direction == 0);
            if (shortcut != null)
                button.ToolTip = shortcut(help, direction switch { -1 => "zoomOut", 0 => "zoomReset", _ => "zoomIn" });
            return button;
        }
    }

    internal void Refresh()
    {
        var percent = PageZoom.Percent(current());
        if (reset.Content is TextBlock label) label.Text = percent;
        else reset.Content = percent;
        AutomationProperties.SetHelpText(reset, percent);
    }
}
