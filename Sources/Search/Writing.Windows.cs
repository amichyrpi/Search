using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Windows.Data.Text;

namespace Search.Windows;

internal sealed partial class TabPage
{
    private const string WritingWorld = "Search.Writing";
    private const string WritingBinding = "__searchWriting";
    private readonly SemaphoreSlim writingLock = new(1, 1);
    private string? writingScript;
    private bool writingAttached;
    private (bool Correct, bool Predict) writingPolicy;
    private TextBlock? completion;
    private int writingVersion;

    internal async Task ApplyWriting(CoreWebView2 core)
    {
        await writingLock.WaitAsync();
        try
        {
            var prefs = app.Prefs;
            var policy = (Correct: prefs.Autocorrect && prefs.UseWindowsCorrections,
                Predict: prefs.InlinePredictions == true);
            if (disposed || Tab.Private || writingPolicy == policy) return;
            HideCompletion();
            if (!writingAttached)
            {
                await EnableRuntimeEvents(core);
                await core.CallDevToolsProtocolMethodAsync("Runtime.addBinding",
                    JsonSerializer.Serialize(new { name = WritingBinding, executionContextName = WritingWorld }));
                core.GetDevToolsProtocolEventReceiver("Runtime.bindingCalled").DevToolsProtocolEventReceived += WritingRequest;
                core.NavigationStarting += (_, _) => HideCompletion();
                control.IsVisibleChanged += (_, _) => HideCompletion();
                control.SizeChanged += (_, _) => HideCompletion();
                writingAttached = true;
            }
            if (writingScript != null)
            {
                await core.CallDevToolsProtocolMethodAsync("Page.removeScriptToEvaluateOnNewDocument",
                    JsonSerializer.Serialize(new { identifier = writingScript }));
                writingScript = null;
            }
            var source = WritingEditor + "(" + JsonSerializer.Serialize(policy.Correct) + "," +
                JsonSerializer.Serialize(policy.Predict) + ")";
            using var reply = JsonDocument.Parse(await core.CallDevToolsProtocolMethodAsync(
                "Page.addScriptToEvaluateOnNewDocument",
                JsonSerializer.Serialize(new { source, worldName = WritingWorld, runImmediately = true })));
            writingScript = reply.RootElement.GetProperty("identifier").GetString();
            writingPolicy = policy;
        }
        catch (Exception error) when (WritingUnavailable(error)) { }
        finally { writingLock.Release(); }
    }

    private void HideCompletion()
    {
        writingVersion++;
        if (completion == null) return;
        container.Children.Remove(completion);
        completion = null;
    }

    private static bool WritingUnavailable(Exception error) => error is InvalidOperationException or
        COMException or ArgumentException or JsonException or KeyNotFoundException or NotSupportedException or
        OperationCanceledException or TimeoutException or FormatException or UnauthorizedAccessException;

    // Windows sees one word at a time in the active keyboard language. No text
    // history, profile storage, network lookup or page-visible message channel.
    private async void WritingRequest(object? sender, CoreWebView2DevToolsProtocolEventReceivedEventArgs args)
    {
        if (disposed || Tab.Private || Core is not { } core) return;
        try
        {
            using var call = JsonDocument.Parse(args.ParameterObjectAsJson);
            var data = call.RootElement;
            if (data.GetProperty("name").GetString() != WritingBinding) return;
            HideCompletion();
            if (!visible || !control.IsVisible || !owner.IsActive && !app.IsTest ||
                data.GetProperty("payload").GetString() is not { Length: > 0 and <= 512 } payload) return;
            using var request = JsonDocument.Parse(payload);
            var input = request.RootElement;
            var word = input.GetProperty("word").GetString();
            var correct = input.GetProperty("correct").GetBoolean();
            if (word is not { Length: >= 3 and <= 40 } || !word.All(char.IsLetter) ||
                !(correct ? writingPolicy.Correct : writingPolicy.Predict)) return;
            var version = writingVersion;
            var language = System.Windows.Input.InputLanguageManager.Current.CurrentInputLanguage;
            var declared = input.GetProperty("lang").GetString()?.Split('-')[0];
            if (!string.IsNullOrEmpty(declared) &&
                !string.Equals(language.TwoLetterISOLanguageName, declared, StringComparison.OrdinalIgnoreCase)) return;
            var result = await Task.Run(() => Candidate(language, word, correct)).WaitAsync(TimeSpan.FromSeconds(1));
            if (result == null || !Current()) return;

            var key = input.GetProperty("key").GetString();
            var expression = "globalThis.applyWriting?.(" + JsonSerializer.Serialize(key) + "," +
                JsonSerializer.Serialize(result) + ")";
            using var answer = JsonDocument.Parse(await core.CallDevToolsProtocolMethodAsync("Runtime.evaluate",
                JsonSerializer.Serialize(new { contextId = data.GetProperty("executionContextId").GetInt32(),
                    expression, returnByValue = true })));
            if (correct || !Current() || !answer.RootElement.GetProperty("result").TryGetProperty("value", out var box) ||
                box.ValueKind != JsonValueKind.Object) return;
            // Keep the suggestion out of the web page's DOM until accepted.
            var scale = control.ActualWidth / box.GetProperty("width").GetDouble();
            var x = box.GetProperty("x").GetDouble() * scale;
            var y = box.GetProperty("y").GetDouble() * scale;
            var size = box.GetProperty("size").GetDouble() * scale;
            var room = Math.Min(control.ActualWidth - x, box.GetProperty("room").GetDouble() * scale);
            if (!(size is >= 6 and <= 128 && room >= size && x >= 0 && y >= 0 && y + size <= control.ActualHeight)) return;
            var point = control.TranslatePoint(new Point(x, y), container);
            var hint = new TextBlock
            {
                Text = result, FontSize = size, Foreground = System.Windows.Media.Brushes.Gray,
                HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
                IsHitTestVisible = false
            };
            hint.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            if (hint.DesiredSize.Width > room || y + hint.DesiredSize.Height > control.ActualHeight) return;
            hint.Margin = new Thickness(point.X, point.Y, 0, 0);
            System.Windows.Automation.AutomationProperties.SetAutomationId(hint, "InlinePrediction");
            completion = hint;
            container.Children.Add(hint);
            // Only let Right accept a completion that actually fit in the editor.
            using var accepted = JsonDocument.Parse(await core.CallDevToolsProtocolMethodAsync("Runtime.evaluate",
                JsonSerializer.Serialize(new { contextId = data.GetProperty("executionContextId").GetInt32(),
                    expression = "globalThis.showWriting?.(" + JsonSerializer.Serialize(key) + "," +
                        JsonSerializer.Serialize(result) + ")", returnByValue = true })));
            if (completion == hint && (!Current() || !accepted.RootElement.GetProperty("result").TryGetProperty("value", out var confirmed) ||
                confirmed.ValueKind != JsonValueKind.True)) HideCompletion();

            bool Current() => !disposed && visible && Core == core && version == writingVersion &&
                (owner.IsActive || app.IsTest) && control.IsVisible;
        }
        catch (Exception error) when (WritingUnavailable(error)) { }
    }

    private static async Task<string?> Candidate(CultureInfo language, string word, bool correct)
    {
        var generator = new TextPredictionGenerator(language.Name);
        var candidates = await generator.GetCandidatesAsync(word, 8,
            correct ? TextPredictionOptions.Corrections : TextPredictionOptions.Predictions, Array.Empty<string>());
        if (!correct)
        {
            var match = candidates.FirstOrDefault(value => value.Length > word.Length && value.Length <= 48 &&
                value.All(char.IsLetter) && value.StartsWith(word, StringComparison.OrdinalIgnoreCase));
            return match?[word.Length..];
        }
        // Avoid changing valid words, proper names and ambiguous guesses.
        if (word.Length < 4 || !word.All(char.IsLower) || candidates.Contains(word, StringComparer.OrdinalIgnoreCase) ||
            candidates.FirstOrDefault() is not { } best || !best.All(char.IsLower)) return null;
        return MinorTypo(word, best) ? best : null;
    }

    private static bool MinorTypo(string typed, string replacement)
    {
        // Only correct a transposition or a doubled letter. A spelling
        // suggestion alone isn't enough evidence to replace a different word.
        var pos = 0;
        while (pos < typed.Length && pos < replacement.Length && typed[pos] == replacement[pos]) pos++;
        if (typed.Length == replacement.Length)
            return pos + 1 < typed.Length && typed[pos] == replacement[pos + 1] &&
                typed[pos + 1] == replacement[pos] && typed.AsSpan(pos + 2).SequenceEqual(replacement.AsSpan(pos + 2));
        if (typed.Length < replacement.Length) (typed, replacement) = (replacement, typed);
        return typed.Length == replacement.Length + 1 && pos > 0 && typed[pos] == typed[pos - 1] &&
            typed.AsSpan(pos + 1).SequenceEqual(replacement.AsSpan(pos));
    }

    private const string WritingEditor = """
        ((correct, predict) => {
          globalThis.stopWriting?.();
          if ((!correct && !predict) || !/^https?:$/.test(location.protocol) ||
              document.contentType !== 'text/html') return;
          const listeners = new AbortController();
          const send = globalThis.__searchWriting;
          let pending, timer, tail, editing;
          function cancel() {
            clearTimeout(timer);
            if (pending?.sent) send('');
            pending = tail = null;
          }
          function caret(field, correction) {
            if (!field?.isConnected || !field.matches(':focus') || !document.hasFocus() ||
                field.matches(':disabled,[readonly],[aria-disabled=true],[aria-readonly=true]') ||
                field.closest('code,pre,[autocomplete]:not([autocomplete=on i]),[spellcheck=false i],[inputmode]:not([inputmode=text i]),[role=combobox]') ||
                (field.form || field.closest('form'))?.querySelector(
                  'input[type=password i],[autocomplete~="current-password" i],[autocomplete~="new-password" i],' +
                  '[autocomplete*="cc-" i],[autocomplete~="one-time-code" i]') ||
                field.form?.autocomplete === 'off' || (correction ? !field.autocorrect : field.writingSuggestions !== 'true') ||
                getComputedStyle(field).webkitTextSecurity !== 'none') return;
            if (field instanceof HTMLTextAreaElement || field instanceof HTMLInputElement && field.type === 'text') {
              if (field.selectionStart !== field.selectionEnd || field.selectionEnd !== field.value.length) return;
              return { value:field.value, set:(i,j) => field.setSelectionRange(i,j) };
            }
            const sel = getSelection(), node = sel?.focusNode;
            if (!field.isContentEditable || !sel?.isCollapsed || node?.nodeType !== 3 ||
                !field.contains(node) || sel.focusOffset !== node.length || node.nextSibling) return;
            return { value:node.data, set:(i,j) => sel.setBaseAndExtent(node,i,node,j) };
          }
          function current() {
            if (!pending) return;
            const {field, correction, length, end} = pending;
            const state = caret(field, correction);
            if (state?.value.length === length && state.value.endsWith(end)) return state;
          }
          function typed(event) {
            if (editing) return;
            cancel();
            if (!event.isTrusted || event.isComposing || event.inputType !== 'insertText' ||
                event.data?.length !== 1) return;
            const correction = /^[\s.,!?;:]$/.test(event.data);
            if (correction ? !correct : !predict || self !== top) return;
            const field = event.composedPath()[0];
            const state = caret(field, correction);
            if (!state) return;
            const end = state.value.slice(-44);
            const match = end.match(/(?:^|\s)(\p{L}{3,40})([\s.,!?;:]?)$/u);
            if (!match || !!match[2] !== correction) return;
            const word = match[1], key = Array.from(crypto.getRandomValues(new Uint32Array(4))).join('.');
            pending = {key, field, correction, length:state.value.length, end, word};
            timer = setTimeout(() => {
              if (!current()) return;
              pending.sent = true;
              send(JSON.stringify({key, word, correct:correction,
                  lang:(field.closest('[lang]')?.lang || '').slice(0,32)}));
            }, correction ? 0 : 90);
          }
          function replace(state, text, count) {
            const at = state.value.length;
            const field = pending.field;
            cancel();
            if (field.maxLength >= 0 && at - count + text.length > field.maxLength) return false;
            editing = true;
            try {
              if (count) state.set(at - count, at);
              if (document.execCommand('insertText', false, text)) return true;
              if (count && field.isConnected) state.set(at, at);
            } finally { editing = false; }
            return false;
          }
          globalThis.applyWriting = (key, text) => {
            const state = current();
            if (!state || pending.key !== key) return;
            const {field, correction, word} = pending;
            if (correction) return replace(state, text + state.value.slice(-1), word.length + 1);
            const style = getComputedStyle(field), size = parseFloat(style.fontSize);
            if (style.direction !== 'ltr' || style.writingMode !== 'horizontal-tb') return;
            const box = field.getBoundingClientRect();
            const right = box.right - parseFloat(style.paddingRight) - field.clientLeft;
            let x, y;
            if (field.isContentEditable) {
              const rect = getSelection().getRangeAt(0).getBoundingClientRect();
              x = rect.right; y = rect.top;
            } else {
              if (!['left','start'].includes(style.textAlign)) return;
              const line = state.value.slice(state.value.lastIndexOf('\n') + 1);
              if (line.length > 512 || line.includes('\t')) return;
              const pen = document.createElement('canvas').getContext('2d');
              pen.font = style.font;
              pen.letterSpacing = style.letterSpacing;
              x = box.left + field.clientLeft + parseFloat(style.paddingLeft) +
                  pen.measureText(line).width - field.scrollLeft;
              y = box.top + (box.height - size * 1.2) / 2;
              if (field instanceof HTMLTextAreaElement) {
                const height = parseFloat(style.lineHeight) || size * 1.2;
                if (state.value.length > 2048) return;
                const lines = state.value.split('\n');
                if (lines.some(l => pen.measureText(l).width > field.clientWidth -
                    parseFloat(style.paddingLeft) - parseFloat(style.paddingRight))) return;
                y = box.top + field.clientTop + parseFloat(style.paddingTop) +
                    (lines.length - 1) * height - field.scrollTop;
              }
            }
            if (x < box.left || y < box.top || y + size > box.bottom || x + size > Math.min(innerWidth, right)) return;
            if (field.maxLength >= 0 && state.value.length + text.length > field.maxLength) return;
            return {x, y, size, room:right - x, width:innerWidth};
          };
          globalThis.showWriting = (key, text) => {
            if (pending?.key !== key || !current()) return false;
            tail = text;
            return true;
          };
          function keydown(event) {
            if (!event.isTrusted || !pending) return;
            if (event.key === 'ArrowRight' && !event.defaultPrevented && !event.isComposing &&
                !event.shiftKey && !event.altKey && !event.ctrlKey && !event.metaKey && tail &&
                event.composedPath()[0] === pending.field) {
              const state = current();
              if (state && replace(state, tail, 0)) event.preventDefault();
            }
            cancel();
          }
          const signal = listeners.signal;
          document.addEventListener('input', typed, {capture:true,signal});
          document.addEventListener('keydown', keydown, {signal});
          for (const name of ['scroll','blur','resize','pointerdown','compositionstart','pagehide'])
            addEventListener(name, cancel, {capture:true,signal});
          document.addEventListener('selectionchange', () => { if (pending && !current()) cancel(); }, {signal});
          globalThis.stopWriting = () => {
            cancel(); listeners.abort(); delete globalThis.applyWriting; delete globalThis.showWriting;
          };
        })
        """;
}
