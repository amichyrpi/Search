using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;

namespace Search.Windows;

internal sealed partial class BrowserWindow
{
    private MenuItem SubstitutionsMenu()
    {
        var menu = new MenuItem { Header = "Substitutions" };
        Add("Smart Quotes", Prefs.SmartQuotes, value => Prefs.SmartQuotes = value);
        Add("Smart Dashes", Prefs.SmartDashes, value => Prefs.SmartDashes = value);
        return menu;

        void Add(string title, bool enabled, Action<bool> set)
        {
            var item = new MenuItem { Header = title, IsCheckable = true, IsChecked = enabled };
            item.Click += (_, _) =>
            {
                set(item.IsChecked);
                app.Dirty();
                app.RefreshSubstitutions();
            };
            menu.Items.Add(item);
        }
    }
}

internal sealed partial class App
{
    private readonly ConditionalWeakTable<CoreWebView2, WebSubstitutions> substitutions = new();

    private Task AttachSubstitutions(CoreWebView2 core) =>
        substitutions.GetValue(core, _ => new WebSubstitutions()).Apply(core, Prefs);

    internal void RefreshSubstitutions()
    {
        foreach (var (core, state) in substitutions)
            _ = state.Apply(core, Prefs);
    }
}

internal sealed class WebSubstitutions
{
    private readonly SemaphoreSlim updates = new(1, 1);
    private string? identifier;
    private (bool Quotes, bool Dashes) current;

    internal async Task Apply(CoreWebView2 core, Preferences prefs)
    {
        await updates.WaitAsync();
        try
        {
            var choice = (prefs.SmartQuotes, prefs.SmartDashes);
            if (choice == current) return;
            // Each registration also updates existing documents in the same isolated
            // world. An opt-out removes the handler without exposing text to the host.
            if (identifier != null)
            {
                await core.CallDevToolsProtocolMethodAsync("Page.removeScriptToEvaluateOnNewDocument",
                    JsonSerializer.Serialize(new { identifier }));
                identifier = null;
            }
            var source = Script + "(" + JsonSerializer.Serialize(choice.SmartQuotes) + "," +
                JsonSerializer.Serialize(choice.SmartDashes) + ")";
            using var reply = JsonDocument.Parse(await core.CallDevToolsProtocolMethodAsync(
                "Page.addScriptToEvaluateOnNewDocument",
                JsonSerializer.Serialize(new { source, worldName = "Search.Substitutions", runImmediately = true })));
            identifier = reply.RootElement.GetProperty("identifier").GetString();
            current = choice;
        }
        catch (Exception error) when (error is COMException or InvalidOperationException or ArgumentException or
            JsonException or KeyNotFoundException or NotSupportedException or OperationCanceledException) { }
        finally { updates.Release(); }
    }

    internal const string Script = """
        ((quotes, dashes) => {
          globalThis.stopSubstitutions?.();
          if (!quotes && !dashes) return;
          function substitute(event) {
            if (!event.isTrusted || !event.cancelable || event.defaultPrevented || event.isComposing ||
                event.inputType !== 'insertText') return;
            const key = event.data;
            if (!(quotes && (key === '"' || key === "'") || dashes && key === '-')) return;
            const field = event.composedPath()[0];
            if (!(field instanceof HTMLTextAreaElement || field instanceof HTMLInputElement && field.type === 'text') ||
                field.disabled || field.readOnly || field.selectionStart !== field.selectionEnd ||
                field.closest('code, pre, [spellcheck=false i], [autocomplete]:not([autocomplete=on i]), [inputmode]:not([inputmode=text i])') ||
                field.form?.querySelector('input[type=password i]')) return;
            const at = field.selectionStart;
            const previous = at ? field.value[at - 1] : '';
            const opening = !previous || /[\s([{—]/.test(previous);
            if (key === '-' && previous !== '-') return;
            const text = key === '-' ? '—' : key === '"' ? (opening ? '“' : '”') : (opening ? '‘' : '’');
            // Let Chromium own the edit, undo record and input notification.
            if (key === '-') field.setSelectionRange(at - 1, at);
            if (document.execCommand('insertText', false, text)) event.preventDefault();
            else if (key === '-') field.setSelectionRange(at, at);
          }
          document.addEventListener('beforeinput', substitute);
          globalThis.stopSubstitutions = () => document.removeEventListener('beforeinput', substitute);
        })
        """;
}
