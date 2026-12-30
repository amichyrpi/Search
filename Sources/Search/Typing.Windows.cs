using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows.Data;
using System.Windows.Input;
using Microsoft.Web.WebView2.Core;

namespace Search.Windows;

internal sealed partial class App
{
    private readonly List<WeakReference<WebTyping>> webTyping = [];
    private Typing? typing;
    internal Typing TypingControls => typing ??= new(this);

    internal async Task AttachWebTyping(CoreWebView2 core, TabPage? page = null)
    {
        await AttachSubstitutions(core);
        if (page != null && !core.Profile.IsInPrivateModeEnabled)
        {
            writingPages.RemoveAll(item => !item.TryGetTarget(out _));
            writingPages.Add(new(page));
            await page.ApplyWriting(core);
        }
        var correction = new WebTyping(core, () => Prefs.Autocorrect, predictions: false);
        var suggestions = new WebTyping(core, () => Prefs.InlinePredictions != false, predictions: true);
        webTyping.RemoveAll(reference => !reference.TryGetTarget(out _));
        webTyping.Add(new(correction));
        webTyping.Add(new(suggestions));
        // Keep the IME guard alive across preference changes, including in child frames.
        try
        {
            await core.CallDevToolsProtocolMethodAsync("Page.addScriptToEvaluateOnNewDocument",
                System.Text.Json.JsonSerializer.Serialize(new { worldName = "Search.Input", source = CompositionReturn.Script }));
        }
        catch (Exception error) when (error is COMException or InvalidOperationException or ArgumentException) { }
        await Task.WhenAll(correction.ApplyPreference(), suggestions.ApplyPreference());
    }

    private readonly List<WeakReference<TabPage>> writingPages = [];

    internal Task ApplyWebTypingPreference()
    {
        typing?.Refresh();
        var updates = new List<Task>();
        writingPages.RemoveAll(reference =>
        {
            if (!reference.TryGetTarget(out var page) || page.Core is not { } core) return true;
            updates.Add(page.ApplyWriting(core));
            return false;
        });
        webTyping.RemoveAll(reference =>
        {
            if (!reference.TryGetTarget(out var target)) return true;
            updates.Add(target.ApplyPreference());
            return false;
        });
        return Task.WhenAll(updates);
    }
}

internal sealed class Typing(App app) : INotifyPropertyChanged
{
    internal const string WindowsSettingsUri = "ms-settings:typing";
    public event PropertyChangedEventHandler? PropertyChanged;

    public bool Autocorrect
    {
        get => app.Prefs.Autocorrect;
        set { app.Prefs.Autocorrect = app.Prefs.UseWindowsCorrections = value; Apply(); }
    }

    public bool InlinePredictions
    {
        get => app.Prefs.InlinePredictions != false;
        set { app.Prefs.InlinePredictions = value; Apply(); }
    }

    // Win32 IS_SEARCH_INCREMENTAL has the standard touch keyboard layout
    // without word predictions. WPF doesn't name this newer input scope.
    private const InputScopeNameValue SearchIncremental = (InputScopeNameValue)52;
    private readonly InputScope noSuggestions = new() { Names = { new InputScopeName(SearchIncremental) } };
    public InputScope? FieldScope => InlinePredictions ? null : noSuggestions;

    internal Binding Bind(string property) => new(property)
    {
        Source = this,
        Mode = property == nameof(FieldScope) ? BindingMode.OneWay : BindingMode.TwoWay
    };

    internal void Refresh() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));

    private void Apply()
    {
        app.Dirty();
        _ = app.ApplyWebTypingPreference();
    }
}

internal sealed partial class BrowserWindow
{
    private MenuItem SpellingMenu()
    {
        var menu = new MenuItem { Header = "Spelling and Grammar" };
        var correction = Add("Correct Spelling Automatically", nameof(Typing.Autocorrect));
        correction.Click += (_, _) => Status(correction.IsChecked ? "Autocorrect on" : "Autocorrect off");
        Add("Show Inline Predictions", nameof(Typing.InlinePredictions));
        return menu;

        MenuItem Add(string title, string property)
        {
            var item = new MenuItem { Header = title, IsCheckable = true };
            item.SetBinding(MenuItem.IsCheckedProperty, app.TypingControls.Bind(property));
            menu.Items.Add(item);
            return item;
        }
    }
}

internal sealed class WebTyping
{
    private readonly CoreWebView2 core;
    private readonly Func<bool> allowed;
    private readonly string suppress;
    private readonly string restore;
    private readonly SemaphoreSlim updates = new(1, 1);
    private readonly HashSet<CoreWebView2Frame> frames = [];
    private string? registration;
    private bool installed;
    private bool applied = true;

    internal WebTyping(CoreWebView2 core, Func<bool> allowed, bool predictions)
    {
        this.core = core;
        this.allowed = allowed;
        suppress = predictions ? SuppressPredictions : SuppressCorrection;
        restore = predictions ? "globalThis[Symbol.for('Search.pagePredictions')]?.()" :
            "globalThis[Symbol.for('Search.pageAutocorrect')]?.()";
        core.FrameCreated += FrameCreated;
        core.NavigationCompleted += (_, args) =>
        {
            if (installed && args.IsSuccess) _ = UpdateDocuments(allowed());
        };
    }

    internal async Task ApplyPreference()
    {
        await updates.WaitAsync();
        try
        {
            var allow = allowed();
            if (allow == applied) return;
            if (!allow && registration is null)
            {
                registration = await core.AddScriptToExecuteOnDocumentCreatedAsync(suppress);
                installed = true;
            }
            if (allow && registration is { } id)
            {
                core.RemoveScriptToExecuteOnDocumentCreated(id);
                registration = null;
            }
            await UpdateDocuments(allow);
            applied = allow;
        }
        catch (Exception error) when (Unavailable(error)) { } // The view closed or its renderer changed.
        finally { updates.Release(); }
    }

    private Task UpdateDocuments(bool allow) =>
        Task.WhenAll(frames.ToArray().Select(frame => Execute(frame.ExecuteScriptAsync, allow))
            .Append(PageScripts.EvaluatePassive(core, allow ? restore : suppress)));

    private void FrameCreated(object? sender, CoreWebView2FrameCreatedEventArgs args)
    {
        var frame = args.Frame;
        frames.Add(frame);
        frame.FrameCreated += FrameCreated;
        frame.Destroyed += (_, _) => frames.Remove(frame);
        frame.DOMContentLoaded += (_, _) =>
        {
            if (installed) _ = Execute(frame.ExecuteScriptAsync, allowed());
        };
    }

    private async Task Execute(Func<string, Task<string>> run, bool allow)
    {
        try { await run(allow ? restore : suppress); }
        catch (Exception error) when (Unavailable(error)) { } // The frame may have navigated or closed.
    }

    private static bool Unavailable(Exception error) =>
        error is COMException or InvalidOperationException or ArgumentException or TaskCanceledException;

    private static readonly string SuppressCorrection = Suppress(false);
    private static readonly string SuppressPredictions = Suppress(true);

    // Independent registrations let one preference restore the page's original
    // hint without touching the other. The input service owns all predictions.
    // Only editing metadata is needed here, never text or keystrokes.
    private static string Suppress(bool predictions) => $$"""
        (() => {
            const predictions = {{(predictions ? "true" : "false")}};
            const key = Symbol.for(predictions ? 'Search.pagePredictions' : 'Search.pageAutocorrect');
            const property = predictions ? 'writingSuggestions' : 'autocorrect';
            if (globalThis[key] || document.contentType !== 'text/html' ||
                !(property in HTMLElement.prototype)) return;

            const attribute = property.toLowerCase();
            const off = predictions ? 'false' : 'off';
            const fields = 'input, textarea, [contenteditable]';
            const original = new Map();
            const watchedRoots = new WeakSet();

            function visit(node, handle) {
                function element(candidate) {
                    if (candidate.matches(fields)) handle(candidate);
                    if (candidate.shadowRoot) observe(candidate.shadowRoot);
                }
                if (node instanceof Element) element(node);
                if (node.firstElementChild) node.querySelectorAll('*').forEach(element);
            }

            function editable(field) {
                if (predictions) {
                    if (field.matches(':disabled, [readonly], [aria-readonly="true"], [aria-disabled="true"]') ||
                        field.closest('[autocomplete]:not([autocomplete="on" i]), [spellcheck="false" i]') ||
                        field.matches('[inputmode]:not([inputmode="text" i])')) return false;
                    const form = field.form || field.closest('form');
                    if (form && (form.autocomplete === 'off' ||
                        form.querySelector('input[type="password" i], [autocomplete~="current-password" i], [autocomplete~="new-password" i]')))
                        return false;
                }
                if (field instanceof HTMLInputElement)
                    return predictions ? field.type === 'text' : ['text', 'search', 'tel'].includes(field.type);
                return field instanceof HTMLTextAreaElement || field instanceof HTMLElement &&
                    ['', 'true', 'plaintext-only'].includes(field.getAttribute('contenteditable')?.toLowerCase());
            }

            function restore(field) {
                if (!original.has(field)) return;
                const hint = original.get(field);
                original.delete(field);
                if (field.getAttribute(attribute) !== off) return;
                if (hint === null) field.removeAttribute(attribute);
                else if (hint !== off) field.setAttribute(attribute, hint);
            }

            function suppress(field) {
                if (!field.isConnected || !editable(field)) {
                    restore(field);
                    return;
                }
                const hint = field.getAttribute(attribute);
                if (hint === off || predictions && field.writingSuggestions === 'false') return;
                original.set(field, hint);
                field.setAttribute(attribute, off);
            }

            function changed(records) {
                const affected = new Set();
                const roots = new Set();
                let removedElement = false;
                for (const change of records) {
                    if (change.type === 'attributes') {
                        const field = change.target;
                        // A write of the existing disabled value is the site's own
                        // choice and must survive restoration.
                        if (change.attributeName === attribute && change.oldValue === off &&
                            original.has(field) && field.getAttribute(attribute) === off)
                            original.set(field, off);
                        if (original.has(field) || field.matches(fields)) affected.add(field);
                        // Editing hints and disabled fieldsets can also change the
                        // eligibility of an editor without mutating that editor.
                        if (predictions && [attribute, 'spellcheck', 'disabled', 'autocomplete'].includes(change.attributeName))
                            field.querySelectorAll(fields).forEach(child => affected.add(child));
                        if (predictions && (change.attributeName === 'type' || change.attributeName === 'autocomplete')) {
                            const form = field.form || field.closest('form');
                            if (form) roots.add(form);
                        }
                    } else {
                        let elements = false;
                        for (const node of change.addedNodes) {
                            if (!(node instanceof Element)) continue;
                            elements = true;
                            roots.add(node);
                        }
                        for (const node of change.removedNodes) {
                            if (node instanceof Element) { removedElement = elements = true; break; }
                        }
                        if (elements && predictions && change.target instanceof Element) {
                            const form = change.target.form || change.target.closest('form');
                            if (form && !roots.has(form) &&
                                (Array.prototype.some.call(change.addedNodes, containsInput) ||
                                 Array.prototype.some.call(change.removedNodes, containsInput))) roots.add(form);
                        }
                    }
                }
                if (removedElement) {
                    for (const field of original.keys()) if (!field.isConnected) restore(field);
                }
                // A renderer often appends a container and then fills it in the
                // same task. Scan the finished subtree once, including shadow hosts.
                const collect = field => affected.add(field);
                for (const root of roots) {
                    if (root.isConnected && !roots.has(root.parentElement)) visit(root, collect);
                }
                for (const field of affected) suppress(field);
            }

            function containsInput(node) {
                return node instanceof Element && (node.matches('input') || node.querySelector('input'));
            }

            const observer = new MutationObserver(changed);
            function observe(root) {
                if (watchedRoots.has(root)) return;
                watchedRoots.add(root);
                observer.observe(root, {subtree: true, childList: true, attributeOldValue: true,
                    attributeFilter: predictions ?
                        [attribute, 'contenteditable', 'type', 'autocomplete', 'disabled', 'readonly', 'inputmode',
                         'aria-readonly', 'aria-disabled', 'spellcheck', 'form'] :
                        [attribute, 'contenteditable', 'type']});
                visit(root, suppress);
            }

            // A site can attach a shadow root to a host already in the document.
            function focused(event) {
                const root = event.composedPath()[0].getRootNode();
                if (root instanceof ShadowRoot) observe(root);
            }

            observe(document);
            document.addEventListener('focusin', focused, true);

            globalThis[key] = () => {
                changed(observer.takeRecords());
                observer.disconnect();
                document.removeEventListener('focusin', focused, true);
                for (const field of original.keys()) restore(field);
                delete globalThis[key];
            };
        })()
        """;
}
