using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Input;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseWebTyping(App app, string origin, CancellationToken token)
    {
        if (!app.IsTest || !new Uri(origin).IsLoopback)
            throw new InvalidOperationException("Web typing tests require a loopback test profile.");

        var saved = (app.Prefs.Autocorrect, app.Prefs.InlinePredictions, app.Prefs.UseWindowsCorrections);
        var window = app.OpenWindow(new WindowSession { Width = 1040, Height = 730 }, show: false);
        window.ShowActivated = window.ShowInTaskbar = false;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = window.Top = -30000;
        var native = Design.Entry("Find on page", "keep this text");
        var password = Design.Entry("Password");
        password.InputScope = new InputScope { Names = { new InputScopeName(InputScopeNameValue.Password) } };
        try
        {
            window.Show();
            app.Prefs.InlinePredictions = null;
            app.Prefs.Autocorrect = true;
            app.Prefs.UseWindowsCorrections = false;
            await app.ApplyWebTypingPreference().WaitAsync(token);
            Check(MenuChoice("Correct Spelling Automatically").IsChecked && MenuChoice("Show Inline Predictions").IsChecked &&
                native.InputScope == null && app.Prefs.InlinePredictions == null,
                "The menu leaves default writing policy untouched until the user chooses.");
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
            await TypeInPage(page);

            await page.Execute("""
                document.getElementById('explicit').setAttribute('autocorrect', 'off');
                globalThis.detachedTypingEditor = document.getElementById('editor');
                detachedTypingEditor.remove();
                document.body.insertAdjacentHTML('beforeend', '<textarea id="dynamic"></textarea>');
                document.body.insertAdjacentHTML('beforeend', '<div id="lateShadow"></div>');
                document.getElementById('lateShadow').attachShadow({mode: 'open'}).innerHTML = '<textarea></textarea>';
                globalThis.lateShadowArea = () => document.getElementById('lateShadow').shadowRoot.querySelector('textarea');
                lateShadowArea().focus();
                """);
            await WaitForDocumentCheck(page, "typingHint('dynamic') === 'off' && lateShadowArea().autocorrect === false && !detachedTypingEditor.hasAttribute('autocorrect')",
                "New fields and a dynamically attached shadow editor get the preference. Detached fields recover their original hint.", token);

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

            await SetPredictions(page, false, viaMenu: true);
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
                const batch = document.createElement('section');
                document.body.append(batch);
                const row = document.createElement('div');
                batch.append(row);
                row.insertAdjacentHTML('beforeend', '<textarea id="later"></textarea>');
                const moved = document.createElement('input');
                moved.id = 'movedAccount';
                row.append(moved);
                document.getElementById('changing').append(moved);
                """);
            await WaitForDocumentCheck(page, """
                noSuggestionHint('plain') && noSuggestionHint('account') && suggestionHint('nested') === 'false' &&
                !detachedNotes.hasAttribute('writingsuggestions') && suggestionHint('later') === 'false' &&
                noSuggestionHint('movedAccount')
                """, "The preference follows field eligibility and releases removed editors.", token);

            await SetAutocorrect(false);
            await SetPredictions(page, true);
            await WaitForDocumentCheck(page, """
                suggestionHint('notes') === 'TRUE' && noSuggestionHint('later') && typingHint('later') === 'off' &&
                suggestionHint('dynamic') === 'false' && suggestionHint('off') === 'false' &&
                noSuggestionHint('nested') && noSuggestionHint('inherits') && document.getElementById('inherits').writingSuggestions === 'false' &&
                frameArea().writingSuggestions === 'true' && shadowArea().writingSuggestions === 'true'
                """, "Allowing predictions preserves page choices and leaves the autocorrect override in place.", token);

            if (Environment.GetEnvironmentVariable("SEARCH_CHECK_NATIVE_TYPING") == "fr-FR")
                await ExerciseFrenchWriting(page);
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
            (app.Prefs.Autocorrect, app.Prefs.InlinePredictions, app.Prefs.UseWindowsCorrections) = saved;
            app.PreferencesChanged();
            await app.ApplyWebTypingPreference();
        }

        MenuItem MenuChoice(string label)
        {
            var group = window.BuildMainMenu(window).Items.OfType<MenuItem>()
                .Single(item => item.Header as string == "Spelling and Grammar");
            var choice = group.Items.OfType<MenuItem>().Single(item => item.Header as string == label);
            Check(choice.IsCheckable && choice.IsEnabled, label + " must be a checkable command.");
            return choice;
        }

        async Task SetPredictions(TabPage page, bool allow, bool viaMenu = false)
        {
            window.ShowSettingsCategory("Browsing");
            await Idle(window, token);
            var settings = VisualChildren(window).OfType<WpfSettings>().Single();
            var search = VisualChildren(settings).OfType<TextBox>().Single(box =>
                AutomationProperties.GetName(box) == "Find a setting");
            if (viaMenu)
                Check(search.Text.Length == 0 && !VisualChildren(settings).OfType<CheckBox>().Any(box =>
                    AutomationProperties.GetName(box) is "Show inline predictions" or "Correct spelling as you type"),
                    "Typing options belong to the menu and Settings search, outside the ordinary Browsing list.");
            search.Text = "spelling";
            await WaitForSettingsSearch(window, settings, search.Text, token);
            if (viaMenu)
            {
                var spell = VisualChildren(settings).OfType<CheckBox>().Single(box =>
                    AutomationProperties.GetName(box) == "Correct spelling as you type");
                var command = MenuChoice("Correct Spelling Automatically");
                var provider = (IToggleProvider)new CheckBoxAutomationPeer(spell);
                provider.Toggle();
                await WaitForDocumentCheck(page, "typingHint('notes') === 'off' && noSuggestionHint('editable')",
                    "Autocorrect in Settings reaches the background page without changing predictions.", token);
                Check(!command.IsChecked && !app.Prefs.Autocorrect && app.Prefs.InlinePredictions == null,
                    "Settings updates the autocorrect command without creating a prediction override.");
                await SetAutocorrect(true);
                Check(spell.IsChecked == true, "The menu updates an already open Settings result.");
                await WaitForDocumentCheck(page, "typingHint('notes') === null",
                    "The autocorrect command restores the background page.", token);
            }
            var toggle = VisualChildren(settings).OfType<CheckBox>().Single(box =>
                AutomationProperties.GetName(box) == "Show inline predictions");
            var menu = MenuChoice("Show Inline Predictions");
            Check(toggle.IsEnabled && toggle.IsChecked == !allow && menu.IsChecked == !allow,
                "Settings and the menu reflect the current prediction policy.");
            var correction = app.Prefs.Autocorrect;
            if (viaMenu) ((IInvokeProvider)new MenuItemAutomationPeer(menu)).Invoke();
            else ((IToggleProvider)new CheckBoxAutomationPeer(toggle)).Toggle();
            await Idle(window, token);
            Check(toggle.IsChecked == allow && menu.IsChecked == allow &&
                app.Prefs.InlinePredictions == allow && app.Prefs.Autocorrect == correction,
                "The menu and Settings update together without changing autocorrect.");
            foreach (var field in new[] { native, search, Design.Entry("New field") })
                Check(allow ? field.InputScope == null :
                    field.InputScope?.Names[0] is InputScopeName name && (int)name.NameValue == 52,
                    "Existing and new Search fields follow the prediction choice.");
            Check(native.Text == "keep this text" && password.InputScope.Names[0] is InputScopeName secret &&
                secret.NameValue == InputScopeNameValue.Password, "Typing preferences preserve text and password scopes.");
            window.Select(page.Tab, focus: false);
            await Idle(window, token);
        }

        async Task SetAutocorrect(bool allow)
        {
            var menu = MenuChoice("Correct Spelling Automatically");
            Check(menu.IsChecked == !allow, "The autocorrect command reflects the current policy.");
            var predictions = app.Prefs.InlinePredictions;
            ((IInvokeProvider)new MenuItemAutomationPeer(menu)).Invoke();
            await Idle(window, token);
            Check(menu.IsChecked == allow && app.Prefs.Autocorrect == allow && app.Prefs.InlinePredictions == predictions,
                "The autocorrect menu item changes only autocorrect.");
        }

        async Task ExerciseFrenchWriting(TabPage page)
        {
            var core = page.Core!;
            var language = InputLanguageManager.Current.CurrentInputLanguage;
            Check(language.TwoLetterISOLanguageName == "fr", "Select the French keyboard for the native writing fixture.");
            await core.CallDevToolsProtocolMethodAsync("Emulation.setFocusEmulationEnabled", """{"enabled":true}""");
            try
            {
                await page.Execute("""
                    document.body.insertAdjacentHTML('beforeend', '<input id="french" lang="fr" style="position:fixed;left:20px;top:20px;width:340px;font:18px sans-serif">');
                    globalThis.testWord = document.getElementById('french');
                    testWord.focus();
                    """);
                await Type("bonj");
                await WaitForTail();
                Check(await page.Execute("testWord.value === 'bonj' && typeof __searchWriting === 'undefined'") == "true",
                    "The visible prediction hasn't changed the text or exposed a binding to the page.");
                await Key("Escape");
                await Task.Delay(150, token);
                Check(Tail() == null && await page.Execute("testWord.value === 'bonj'") == "true",
                    "Escape dismisses the suffix without accepting it.");
                await page.Execute("testWord.value = ''; testWord.maxLength = 6");
                await Type("bonj");
                await Task.Delay(300, token);
                await Key("ArrowRight");
                Check(Tail() == null && await page.Execute("testWord.value === 'bonj'") == "true",
                    "Right arrow never inserts a completion that cannot fit.");
                await page.Execute("testWord.value = ''; testWord.removeAttribute('maxlength')");
                await Type("bonj");
                await WaitForTail();
                await Key("ArrowRight");
                await WaitForDocumentCheck(page, "testWord.value === 'bonjour'", "Right arrow accepts the native completion.", token);
                await page.Execute("testWord.value = ''");
                await Type("bonjoru ");
                await Task.Delay(250, token);
                var unchanged = await page.Execute("testWord.value");
                Check(unchanged == "\"bonjoru \"", "Correction stays off independently. Got " + unchanged);
                await SetAutocorrect(true);
                await app.ApplyWebTypingPreference().WaitAsync(token);
                await page.Execute("testWord.value = ''; testWord.focus()");
                await Type("bonjoru ");
                await WaitForDocumentCheck(page, "testWord.value === 'bonjour '", "Windows corrects a transposed letter.", token);
                Check(await page.Execute("document.execCommand('undo') && testWord.value === 'bonjoru '") == "true",
                    "The original word is available through the editor's undo stack.");
                foreach (var attribute in new[] { "type=password", "autocomplete=off", "spellcheck=false",
                    "autocomplete=one-time-code", "autocomplete=cc-name", "autocomplete=username" })
                {
                    await page.Execute($$"""
                        testWord.outerHTML = '<input lang="fr" id="french" {{attribute}}>';
                        testWord = document.getElementById('french'); testWord.focus();
                        """);
                    await Type("bonj");
                    await Task.Delay(220, token);
                    Check(Tail() == null, "Sensitive and opted-out editors never show predictions.");
                    await Type("oru ");
                    await Task.Delay(180, token);
                    Check(await page.Execute("testWord.value === 'bonjoru '") == "true", "Sensitive and opted-out editors never receive edits.");
                }
                await SetAutocorrect(false);
            }
            finally { await core.CallDevToolsProtocolMethodAsync("Emulation.setFocusEmulationEnabled", """{"enabled":false}"""); }

            TextBlock? Tail() => VisualChildren(page.View).OfType<TextBlock>()
                .SingleOrDefault(item => AutomationProperties.GetAutomationId(item) == "InlinePrediction");
            async Task WaitForTail()
            {
                for (var n = 0; n < 100 && Tail() == null; n++) await Task.Delay(30, token);
                await Idle(window, token);
                Check(Tail() is { IsVisible: true, ActualWidth: > 0, Text: "our" },
                    "Windows must render the French completion for bonj. Got " + Tail()?.Text);
            }
            async Task Type(string text)
            {
                foreach (var character in text)
                {
                    var key = character.ToString();
                    foreach (var type in new[] { "rawKeyDown", "char", "keyUp" })
                        await core.CallDevToolsProtocolMethodAsync("Input.dispatchKeyEvent", JsonSerializer.Serialize(
                            new { type, key, text = type == "char" ? key : "" })).WaitAsync(token);
                }
            }
            Task Key(string key) => core.CallDevToolsProtocolMethodAsync("Input.dispatchKeyEvent",
                JsonSerializer.Serialize(new { type = "rawKeyDown", key, code = key })).WaitAsync(token);
        }

        async Task TypeInPage(TabPage page)
        {
            var core = page.Core!;
            // Direct input to this loopback renderer only, even when Search is off screen.
            await core.CallDevToolsProtocolMethodAsync("Emulation.setFocusEmulationEnabled", """{"enabled":true}""");
            try
            {
                foreach (var id in new[] { "explicit", "editor" })
                {
                    await page.Execute($$"""
                        globalThis.targetEditor = document.getElementById('{{id}}');
                        targetEditor.textContent = '';
                        targetEditor.focus();
                        globalThis.typed = 0;
                        targetEditor.addEventListener('input', e => { if (e.isTrusted) ++typed; });
                        """);
                    const string text = "teh adress ";
                    foreach (var ch in text)
                        await core.CallDevToolsProtocolMethodAsync("Input.dispatchKeyEvent", JsonSerializer.Serialize(
                            new { type = "char", text = ch.ToString() })).WaitAsync(token);
                    await WaitForDocumentCheck(page, $$"""
                        document.activeElement === targetEditor && !targetEditor.autocorrect &&
                        typed === {{text.Length}} &&
                        (targetEditor.value ?? targetEditor.textContent).replaceAll('\u00a0', ' ') === '{{text}}'
                        """, $"The {id} editor should retain the typed misspelling and space.", token);
                }
            }
            finally
            {
                await core.CallDevToolsProtocolMethodAsync("Emulation.setFocusEmulationEnabled", """{"enabled":false}""");
            }
        }
    }
}
