using Microsoft.Web.WebView2.Core;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExercisePageDrafts(BrowserWindow window, TabPage page, Tab previous,
        string origin, CancellationToken token)
    {
        var core = page.Core!;
        async Task Edit(string prepare)
        {
            await page.Execute(prepare);
            await core.CallDevToolsProtocolMethodAsync("Input.insertText", """{"text":"draft"}""").WaitAsync(token);
            Check(await page.CheckSleep() is { Typed: true }, "Trusted input protects the current editor.");
        }

        page.FocusPage();
        await Edit("""
            window.editor = document.createElement('textarea');
            document.body.append(editor);
            editor.focus();
            """);
        await page.Execute("editor.remove()");
        Check(await page.CheckSleep() is { Typed: false }, "A detached editor releases draft protection.");
        await page.Execute("document.body.append(editor)");
        Check(await page.CheckSleep() is { Typed: true }, "Reattaching the edited field restores draft protection.");
        await Edit("""
            window.replacement = document.createElement('div');
            replacement.contentEditable = 'true';
            document.body.append(replacement);
            replacement.focus();
            """);
        await page.Execute("replacement.remove()");
        Check(await page.CheckSleep() is { Typed: true }, "Removing one editor does not lose another field's draft.");
        await page.Execute("editor.value = ''");
        Check(await page.CheckSleep() is { Typed: false }, "Clearing the remaining field frees the page.");
        await Edit("editor.focus()");
        await page.Execute("editor.remove(); delete window.editor; delete window.replacement;");
        Check(await page.CheckSleep() is { Typed: false }, "Removing a re-edited field releases its draft.");

        foreach (var html in new[] { "<input>", "<textarea></textarea>", "<div contenteditable></div>" })
        {
            await Edit($$"""
                window.component = document.createElement('div');
                document.body.append(component);
                component.attachShadow({mode:'open'}).innerHTML = '{{html}}';
                component.shadowRoot.firstElementChild.focus();
                """);
            await page.Execute("component.remove(); delete window.component");
            Check(await page.CheckSleep() is { Typed: false }, "Removing a component releases its shadow editor.");
        }

        // The parent uses 127.0.0.1. The other hostname gives the embedded editor
        // a separate origin while keeping all traffic on the fixture server.
        var ready = new TaskCompletionSource<CoreWebView2Frame>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Created(object? sender, CoreWebView2FrameCreatedEventArgs args) => ready.TrySetResult(args.Frame);
        core.FrameCreated += Created;
        try
        {
            await page.Execute($$"""
                window.embedded = document.createElement('iframe');
                embedded.src = 'http://localhost:{{new Uri(origin).Port}}/sleep-draft-frame';
                document.body.append(embedded);
                """);
            var frame = await ready.Task.WaitAsync(token);
            const string loaded = "location.hostname === 'localhost' && document.readyState === 'complete'";
            for (var n = 0; n < 120 && await frame.ExecuteScriptAsync(loaded) != "true"; n++)
                await Task.Delay(30, token);
            Check(await frame.ExecuteScriptAsync(loaded) == "true" && await page.Execute("embedded.contentDocument === null") == "true",
                "The embedded draft fixture has a separate origin.");
            await frame.ExecuteScriptAsync("""
                document.body.innerHTML = '<textarea></textarea>';
                window.box = document.querySelector('textarea');
                box.focus();
                document.execCommand('insertText', false, 'draft');
                """);
            Check(await frame.ExecuteScriptAsync("box.value === 'draft'") == "true" &&
                await page.CheckSleep() is { Typed: true }, "A cross-origin iframe protects the entire tab.");
            window.Select(previous, focus: false);
            Check(await window.PutToSleep(page.Tab) == "holding something typed" && !core.IsSuspended,
                "Background sleep respects the embedded draft.");
            window.Select(page.Tab, focus: false);
            await frame.ExecuteScriptAsync("box.value = ''");
            Check(await page.CheckSleep() is { Typed: false }, "Resetting the embedded field releases the draft.");
            await frame.ExecuteScriptAsync("box.focus(); document.execCommand('insertText', false, 'again')");
            Check(await page.CheckSleep() is { Typed: true }, "An embedded editor can protect the tab again.");
            await page.Execute("embedded.remove(); delete window.embedded");
            for (var n = 0; n < 60 && await page.CheckSleep() is not { Typed: false }; n++)
                await Task.Delay(20, token);
            Check(await page.CheckSleep() is { Typed: false }, "Removing the embedded frame releases draft protection.");
        }
        finally { core.FrameCreated -= Created; }
    }
}
