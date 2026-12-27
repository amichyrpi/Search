using System.Windows;
using System.Windows.Controls;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseWebTyping(App app, string origin, CancellationToken token)
    {
        if (!app.IsTest || !new Uri(origin).IsLoopback)
            throw new InvalidOperationException("Web typing tests require a loopback test profile.");

        var saved = (app.Prefs.Autocorrect, app.Prefs.InlinePredictions);
        var window = app.OpenWindow(new WindowSession { Width = 1040, Height = 730 });
        try
        {
            app.Prefs.InlinePredictions = null;
            await SetAutocorrect(true);
            var page = window.GetPage(window.OpenTab(origin + "/typing"));
            await WaitFor(page, "/typing", token);
            Check(await page.Execute("'autocorrect' in HTMLElement.prototype") == "true",
                "The smoke runtime needs WebView2 support for the autocorrect hint.");

            await page.Execute("""
                document.body.innerHTML = `
                  <form autocorrect="on">
                    <input id="implicit" spellcheck="false" autocomplete="off" value="test text">
                    <input id="sensitive" type="password">
                    <input id="url" type="url">
                    <textarea id="explicit" autocorrect="ON"></textarea>
                    <textarea id="authorOff" autocorrect="off"></textarea>
                    <div id="editor" contenteditable="plaintext-only">Editable</div>
                    <div id="static" contenteditable="false">Uneditable</div>
                  </form><div id="shadow"></div><iframe srcdoc="<textarea id='area'></textarea>"></iframe>`;
                document.getElementById('shadow').attachShadow({mode: 'open'}).innerHTML = '<textarea></textarea>';
                globalThis.typingHint = id => document.getElementById(id).getAttribute('autocorrect');
                globalThis.frameArea = () => document.querySelector('iframe').contentDocument?.getElementById('area');
                globalThis.shadowArea = () => document.getElementById('shadow').shadowRoot.querySelector('textarea');
                """);
            await WaitForDocumentCheck(page, "Boolean(frameArea())", "The local child document should be ready.", token);
            Check(await page.Execute("typingHint('implicit') === null && typingHint('explicit') === 'ON' && frameArea().autocorrect === true") == "true",
                "Allowing autocorrect keeps the page's original HTML hints.");

            await SetAutocorrect(false);
            await page.Execute("shadowArea().focus()");
            await WaitForDocumentCheck(page, """
                ['implicit', 'explicit', 'authorOff', 'editor'].every(id => typingHint(id) === 'off') &&
                ['implicit', 'explicit', 'authorOff', 'editor'].every(id => !document.getElementById(id).autocorrect) &&
                ['sensitive', 'url', 'static'].every(id => typingHint(id) === null) &&
                frameArea().autocorrect === false && shadowArea().autocorrect === false
                """, "Turning autocorrect off updates eligible fields, a loaded iframe and a focused shadow editor.", token);

            await page.Execute("""
                document.getElementById('explicit').setAttribute('autocorrect', 'off');
                globalThis.detachedTypingEditor = document.getElementById('editor');
                detachedTypingEditor.remove();
                document.body.insertAdjacentHTML('beforeend', '<textarea id="dynamic"></textarea>');
                """);
            await WaitForDocumentCheck(page, "typingHint('dynamic') === 'off' && !detachedTypingEditor.hasAttribute('autocorrect')",
                "New fields get the preference and detached fields recover their original hint.", token);

            await SetAutocorrect(true);
            await WaitForDocumentCheck(page, """
                typingHint('implicit') === null && typingHint('explicit') === 'off' &&
                typingHint('authorOff') === 'off' && typingHint('dynamic') === null &&
                frameArea().autocorrect === true && shadowArea().autocorrect === true &&
                document.getElementById('implicit').getAttribute('spellcheck') === 'false' &&
                document.getElementById('implicit').getAttribute('autocomplete') === 'off' &&
                document.getElementById('implicit').value === 'test text'
                """, "Allowing autocorrect restores page hints and keeps the existing document and field contents.", token);

            Check(await page.Execute("'writingSuggestions' in HTMLElement.prototype") == "true",
                "The smoke runtime needs WebView2 support for native writing suggestions.");
            await page.Execute("""
                document.body.insertAdjacentHTML('beforeend', `
                    <input id="plain"><textarea id="notes" writingsuggestions="TRUE"></textarea>
                    <div id="editable" contenteditable="true"></div>
                    <input id="off" writingsuggestions="false">
                    <div writingsuggestions="false"><textarea id="inherits"></textarea></div>
                    <div id="policy" writingsuggestions="false"><textarea id="nested"></textarea></div>
                    <input id="username" autocomplete="username"><input id="otp" autocomplete="one-time-code">
                    <input id="payment" autocomplete="cc-number"><input id="digits" inputmode="numeric">
                    <input id="read" readonly><textarea id="disabled" disabled></textarea>
                    <input id="private" autocomplete="off"><input id="spelling" spellcheck="false">
                    <form id="changing"><input id="account"></form>`);
                globalThis.suggestionHint = id => document.getElementById(id).getAttribute('writingsuggestions');
                globalThis.noSuggestionHint = id => suggestionHint(id) === null;
                """);
            Check(await page.Execute("""
                noSuggestionHint('plain') && suggestionHint('notes') === 'TRUE' &&
                document.getElementById('plain').writingSuggestions === 'true'
                """) == "true", "The default preference does not touch the native suggestion policy.");

            await SetPredictions(page, false);
            await WaitForDocumentCheck(page, """
                ['plain', 'notes', 'editable', 'dynamic', 'account'].every(id =>
                    document.getElementById(id).writingSuggestions === 'false' && typingHint(id) === null) &&
                shadowArea().writingSuggestions === 'false' && frameArea().writingSuggestions === 'false' &&
                ['implicit', 'explicit', 'sensitive', 'url', 'username', 'otp', 'payment', 'digits', 'read',
                  'disabled', 'private', 'spelling', 'inherits', 'nested', 'static'].every(noSuggestionHint)
                """, "Suppression covers ordinary editors, frames and shadow roots while skipping sensitive or opted-out fields.", token);
            await page.Execute("""
                document.getElementById('policy').removeAttribute('writingsuggestions');
                document.getElementById('plain').type = 'password';
                document.getElementById('changing').insertAdjacentHTML('beforeend', '<input type="password">');
                document.getElementById('dynamic').setAttribute('writingsuggestions', 'false');
                globalThis.detachedNotes = document.getElementById('editable');
                detachedNotes.remove();
                document.body.insertAdjacentHTML('beforeend', '<textarea id="later"></textarea>');
                """);
            await WaitForDocumentCheck(page, """
                noSuggestionHint('plain') && noSuggestionHint('account') && suggestionHint('nested') === 'false' &&
                !detachedNotes.hasAttribute('writingsuggestions') && suggestionHint('later') === 'false'
                """, "The preference follows field eligibility and releases removed editors.", token);

            await SetAutocorrect(false);
            await SetPredictions(page, true);
            await WaitForDocumentCheck(page, """
                suggestionHint('notes') === 'TRUE' && noSuggestionHint('later') && typingHint('later') === 'off' &&
                suggestionHint('dynamic') === 'false' && suggestionHint('off') === 'false' &&
                noSuggestionHint('nested') && noSuggestionHint('inherits') && document.getElementById('inherits').writingSuggestions === 'false' &&
                frameArea().writingSuggestions === 'true' && shadowArea().writingSuggestions === 'true'
                """, "Allowing predictions preserves page choices and leaves the autocorrect override in place.", token);

            await SetPredictions(page, false);
            await WaitForDocumentCheck(page, "suggestionHint('later') === 'false'",
                "The Settings change reaches the loaded page before navigation.", token);
            page.Navigate(new Uri(origin + "/typing-next"));
            await WaitFor(page, "/typing-next", token);
            await page.Execute("document.body.insertAdjacentHTML('beforeend', '<textarea id=next></textarea>')");
            await WaitForDocumentCheck(page, """
                document.getElementById('next').autocorrect === false &&
                document.getElementById('next').writingSuggestions === 'false'
                """, "Both preferences also apply to newly navigated documents.", token);
        }
        finally
        {
            if (!window.IsClosed) window.CloseRequested();
            (app.Prefs.Autocorrect, app.Prefs.InlinePredictions) = saved;
            app.PreferencesChanged();
            await app.ApplyWebTypingPreference();
        }

        async Task SetPredictions(TabPage page, bool allow)
        {
            window.ShowSettingsCategory("Browsing");
            await Idle(window, token);
            var settings = VisualChildren(window).OfType<WpfSettings>().Single();
            var toggle = VisualChildren(settings).OfType<CheckBox>().Single(box =>
                System.Windows.Automation.AutomationProperties.GetName(box) == "Show inline predictions");
            Check(toggle.IsEnabled && toggle.IsChecked == !allow, "The prediction switch reflects the current policy.");
            var correction = app.Prefs.Autocorrect;
            toggle.IsChecked = allow;
            toggle.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
            Check(app.Prefs.InlinePredictions == allow && app.Prefs.Autocorrect == correction,
                "The Browsing switch changes predictions independently of autocorrect.");
            window.Select(page.Tab, focus: false);
            await Idle(window, token);
        }

        Task SetAutocorrect(bool allow)
        {
            app.Prefs.Autocorrect = allow;
            return app.ApplyWebTypingPreference().WaitAsync(token);
        }
    }
}
