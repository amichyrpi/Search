using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;

namespace Search.Windows;

internal sealed partial class BrowserWindow
{
    internal bool AcceptsPageKeys(TabPage page) => !closed && IsActive && !WebsitePopup &&
        ActivePage == page && peek == null && !fullScreen && !switchMode && !cyclingRecent &&
        overlay.Visibility != Visibility.Visible && findTerm == null && address == null && nameEditor == null;
}

internal sealed partial class TabPage
{
    private readonly string inputChannel = Guid.NewGuid().ToString("N");
    private int inputRevision;
    private ulong? editingDocument;
    internal bool PageEditorFocused => visible && !disposed && editingDocument == currentNavigationId;

    // Keep the release's page-handler and focus checks. The revision and key set live inside
    // this closure, and the only page-to-host message is a key from the fixed binding table.
    internal static readonly string NavigationKeys = ModernKeys.Script
        .Replace("window.addEventListener(", "listen(", StringComparison.Ordinal)
        .Replace("globalThis.__searchModernKeys", "input", StringComparison.Ordinal)
        .Replace("window.webkit.messageHandlers.officeForms.postMessage", "postCommand", StringComparison.Ordinal);

    private string InputSettings(int revision)
    {
        var prefs = app.Prefs;
        var keys = ModernKeys.Bindings(prefs.SingleKeyNavigation && !IsPeek && !popup)
            .SelectMany(binding => binding.Keys).Select(key => key.ToLowerInvariant());
        return JsonSerializer.Serialize(new
        {
            type = "searchInputSettings", revision, keys, tabLinks = prefs.TabHighlightsLinks,
            autoScroll = prefs.AutoScroll, backspace = prefs.BackspaceGoesBack && !IsPeek && !popup,
            bounce = prefs.BouncePages && Design.MotionAllowed
        });
    }

    internal const string HistoryKeys = """
        listen('keydown', e => {
          if (!input.backspace || !e.isTrusted || e.defaultPrevented || e.isComposing || e.repeat ||
              e.key !== 'Backspace' || e.ctrlKey || e.altKey || e.metaKey || document.designMode === 'on' ||
              e.composedPath().some(el => el.isContentEditable ||
                /^(INPUT|TEXTAREA|SELECT)$/.test(el.tagName ?? '') || el.getAttribute?.('role') === 'textbox')) return;
          const revision = input.revision;
          setTimeout(() => {
            if (!e.defaultPrevented && input.revision === revision)
              postCommand({key:e.shiftKey ? 'forward' : 'back', revision});
          }, 0);
        }, false);
        """;

    private string InputDocumentStart() => "\n;" + $$"""
        (() => {
          if (window !== window.top || !/^(?:https?|file):$/.test(location.protocol)) return;
          const send = chrome.webview.postMessage.bind(chrome.webview);
          const listen = window.addEventListener.bind(window);
          let input, stopMiddle, editing = false;
          // Tell the host only whether an editor owns the caret. Never send
          // field contents, selection, names or URLs to shortcut handling.
          function reportEditor() {
            let el = document.activeElement;
            for (let depth = 0; depth < 32 && el?.shadowRoot?.activeElement; ++depth)
              el = el.shadowRoot.activeElement;
            const active = document.designMode === 'on' || !!el?.isContentEditable ||
              /^(INPUT|TEXTAREA|SELECT|IFRAME)$/.test(el?.tagName ?? '') || el?.getAttribute?.('role') === 'textbox';
            if (active === editing) return;
            editing = active;
            send('{{inputChannel}}:' + input.revision + (active ? ':editor' : ':page'));
          }
          function configure(settings) {
            input = {...settings, keys:new Set(settings.keys)};
            if (!input.autoScroll) stopMiddle?.();
            configureBounce(input.bounce);
            editing = editing ? undefined : false;
            reportEditor();
          }
          {{PageBounce}}
          configure({{InputSettings(0)}});
          listen('focusin', reportEditor, true);
          listen('focusout', () => queueMicrotask(reportEditor), true);
          chrome.webview.addEventListener('message', e => {
            if (e.data?.type === 'searchInputSettings' && Array.isArray(e.data.keys)) configure(e.data);
          });
          function postCommand({key, revision}) {
            if (document.fullscreenElement || document.pointerLockElement || document.hidden) return;
            send('{{inputChannel}}:' + revision + ':' + key);
          }
          {{MiddleButton}}

          // WebView2 includes links in the native Tab sequence. Exclude them for one default
          // Tab action, preserving the page's own ordering, controls, handlers and tabindex.
          addEventListener('keydown', e => {
            if (input.tabLinks || !e.isTrusted || e.key !== 'Tab' || e.defaultPrevented ||
                e.ctrlKey || e.altKey || e.metaKey || e.isComposing) return;
            const changed = [];
            for (const link of document.querySelectorAll('a[href],area[href]')) {
              if (link.tabIndex < 0 || link.isContentEditable) continue;
              changed.push([link, link.getAttribute('tabindex')]);
              link.tabIndex = -1;
            }
            if (changed.length) setTimeout(() => {
              for (const [link, old] of changed) {
                if (link.getAttribute('tabindex') !== '-1') continue;
                if (old === null) link.removeAttribute('tabindex');
                else link.setAttribute('tabindex', old);
              }
            }, 0);
          }, false);

          function install() {
            {{NavigationKeys}}
            {{HistoryKeys}}
          }
          document.addEventListener('DOMContentLoaded', install, {once:true});
        })();
        """;

    private void RefreshInputSettings()
    {
        if (!app.Prefs.WheelGlides || app.Prefs.InstantMotion) StopWheelGlide();
        if (Core is not { IsSuspended: false } core) return;
        try { core.PostWebMessageAsJson(InputSettings(++inputRevision)); }
        catch (Exception error) when (error is COMException or InvalidOperationException) { }
    }

    private void InputMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs args)
    {
        if (disposed) return;
        var raw = args.WebMessageAsJson;
        if (raw.Length is < 36 or > 96 || raw[0] != '"' || !raw.AsSpan(1).StartsWith(inputChannel, StringComparison.Ordinal) ||
            !Uri.TryCreate(args.Source, UriKind.Absolute, out var from) ||
            from != Source || from.Scheme is not ("http" or "https" or "file")) return;
        var fields = args.TryGetWebMessageAsString().Split(':', 3);
        if (fields.Length != 3 || fields[0] != inputChannel || !int.TryParse(fields[1], out var revision) ||
            revision != inputRevision) return;
        if (fields[2] is "editor" or "page")
        {
            editingDocument = fields[2] == "editor" ? currentNavigationId : null;
            return;
        }
        if (IsPeek || popup || !visible) return;

        _ = owner.Dispatcher.BeginInvoke(() =>
        {
            if (disposed || !visible || revision != inputRevision || Source != from || pointerLocked || picking ||
                !owner.AcceptsPageKeys(this)) return;
            var key = fields[2];
            if (key is "back" or "forward")
            {
                // The active WebView can receive a trusted key while its native controller owns focus.
                if (app.Prefs.BackspaceGoesBack) _ = owner.StepPage(key == "back", this);
                return;
            }
            if (control.IsKeyboardFocusWithin && ModernKeys.ForKey(key, app.Prefs.SingleKeyNavigation) is { } binding)
                owner.ExecuteCommand(binding.Command);
        });
    }
}
