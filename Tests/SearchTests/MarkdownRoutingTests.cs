using System.Text;
using System.Text.Json;
using System.Windows.Automation;
using System.Windows.Controls.Primitives;
using Microsoft.Web.WebView2.Core;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseMarkdownRouting(BrowserWindow window, string origin, CancellationToken token)
    {
        ExerciseLocalRasterAssets(token);
        await ExerciseMarkdownHistory(window, token);
        await ExerciseMarkdownLifecycle(window, origin, token);
        await ExerciseMarkdownDialogs(window, token);
        var page = window.GetPage(window.Active!);
        var core = page.Core ?? throw new InvalidOperationException("The remote preview needs an initialized WebView2.");
        var enabled = window.Prefs.PreviewMarkdown;
        var requests = 0;
        const string archive = "/outputs/warehouse-access.MD?revision=2";
        const string markdown = "/outputs/explicit";
        const string legacy = "/outputs/legacy";
        const string login = "/outputs/login.md";
        const string denied = "/outputs/denied.md";
        const string tooManyLines = "/outputs/large.md";
        const string binary = "/outputs/binary.md";
        const string attachment = "/outputs/attachment.md";
        void Respond(object? sender, CoreWebView2WebResourceRequestedEventArgs args)
        {
            if (args.ResourceContext != CoreWebView2WebResourceContext.Document) return;
            var url = new Uri(args.Request.Uri);
            if (url.GetLeftPart(UriPartial.Authority) != origin) return;
            var path = url.PathAndQuery;
            if (path is not (archive or markdown or legacy or login or denied or tooManyLines or binary or attachment)) return;
            if (path == archive) requests++;
            var content = path switch
            {
                login => "<title>Sign in</title><pre># Sign in</pre>",
                denied => "# Access denied",
                markdown => "# Explicit",
                legacy => "# Legacy",
                tooManyLines => "# Over budget\n" + new string('\n', 50_000),
                _ => "# Café\n\n[Details](details)\n\n<script>bad()</script>"
            };
            var bytes = Encoding.UTF8.GetBytes(content);
            var mime = path switch
            {
                login => "text/html",
                markdown or attachment => "text/markdown",
                legacy or denied => "text/x-markdown",
                binary => "application/octet-stream",
                _ => "text/plain"
            };
            var status = path == denied ? 403 : 200;
            var disposition = path == attachment ? "\r\nContent-Disposition: attachment; filename=notes.md" : "";
            args.Response = core.Environment.CreateWebResourceResponse(new MemoryStream(bytes, writable: false),
                status, status == 403 ? "Forbidden" : "OK",
                $"Content-Type: {mime}; charset=utf-8\r\nContent-Length: {bytes.Length}\r\nCache-Control: no-store{disposition}");
        }

        core.WebResourceRequested += Respond;
        try
        {
            async Task WaitForHeading(string title)
            {
                var until = DateTime.UtcNow.AddSeconds(10);
                var expected = JsonSerializer.Serialize(title);
                while (await page.Execute("document.querySelector('main > h1')?.textContent") is not { } actual ||
                    JsonSerializer.Deserialize<string>(actual) != title)
                {
                    Check(DateTime.UtcNow < until, $"Remote Markdown did not display heading {expected} at {page.Source}.");
                    await Task.Delay(60, token);
                }
            }

            window.Prefs.PreviewMarkdown = true;
            const string anchor = "#caf%C3%A9";
            page.Navigate(new Uri(origin + archive + anchor));
            await WaitFor(page, archive + anchor, token);
            await WaitForHeading("Café");
            Check(requests == 1 && window.CurrentMarkdown == null && window.Active?.Url == origin + archive + anchor,
                "A remote Markdown preview keeps the query and fragment, reads the loaded response once, and stays read-only.");
            Check(await page.Execute("""
                document.querySelector('main > h1')?.id === 'café' &&
                document.querySelector('main a')?.href === location.origin + '/outputs/details' &&
                document.body.textContent.includes('<script>bad()</script>')
                """) == "true", "Remote Markdown retains anchors, resolves relative links and displays raw HTML literally.");

            foreach (var (path, title) in new[] { (markdown, "Explicit"), (legacy, "Legacy") })
            {
                page.Navigate(new Uri(origin + path));
                await WaitFor(page, path, token).WaitAsync(TimeSpan.FromSeconds(10), token);
                await WaitForHeading(title);
            }

            async Task ExpectRaw(string path, string heading)
            {
                page.Navigate(new Uri(origin + path));
                await WaitFor(page, path, token);
                Check(await page.Execute($"document.querySelector('pre')?.textContent === '# {heading}'") == "true",
                    "An HTML login, denied export, or disabled preview keeps its unmodified response.");
            }
            await ExpectRaw(login, "Sign in");
            await ExpectRaw(denied, "Access denied");
            page.Navigate(new Uri(origin + tooManyLines));
            await WaitFor(page, tooManyLines, token);
            Check(await page.Execute("document.querySelector('pre')?.textContent.startsWith('# Over budget\\n')") == "true",
                "A remote response above the line budget retains its loaded source.");

            window.Prefs.PreviewMarkdown = false;
            await ExpectRaw(markdown, "Explicit");

            window.Prefs.PreviewMarkdown = true;
            var asking = window.Prefs.AskToSaveDownloads;
            window.Prefs.AskToSaveDownloads = true;
            try
            {
                foreach (var path in new[] { binary, attachment })
                {
                    var download = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    void Started(object? _, CoreWebView2DownloadStartingEventArgs args)
                    {
                        if (args.DownloadOperation.Uri != origin + path) return;
                        args.Cancel = true;
                        download.TrySetResult();
                    }
                    core.DownloadStarting += Started;
                    try
                    {
                        page.Navigate(new Uri(origin + path));
                        await download.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
                        Check(window.CurrentMarkdown == null && await page.Execute("!!document.querySelector('main > h1')") != "true",
                            "Unsupported MIME and explicit attachments stay on the normal download path.");
                    }
                    finally { core.DownloadStarting -= Started; }
                }
            }
            finally { window.Prefs.AskToSaveDownloads = asking; }
        }
        finally
        {
            core.WebResourceRequested -= Respond;
            window.Prefs.PreviewMarkdown = enabled;
        }
    }

    private static async Task ExerciseMarkdownLifecycle(BrowserWindow window, string origin, CancellationToken token)
    {
        var previous = window.Active!;
        var enabled = window.Prefs.PreviewMarkdown;
        var folder = Directory.CreateTempSubdirectory("search-md-lifecycle-");
        var first = Path.Combine(folder.FullName, "first.md");
        var second = Path.Combine(folder.FullName, "second.markdown");
        var firstUrl = new Uri(first).AbsoluteUri;
        var secondUrl = new Uri(second).AbsoluteUri;
        TextBox? draftSource = null;

        async Task<LocalMarkdownView> WaitForEditor()
        {
            var until = DateTime.UtcNow.AddSeconds(10);
            while (window.CurrentMarkdown == null)
            {
                Check(DateTime.UtcNow < until, "The local Markdown editor did not open.");
                await Task.Delay(20, token);
            }
            return window.CurrentMarkdown;
        }

        async Task WaitForTitle(LocalMarkdownView view, string title)
        {
            var until = DateTime.UtcNow.AddSeconds(10);
            while (view.PreviewCore is not { } core ||
                await core.ExecuteScriptAsync("document.querySelector('main > h1')?.textContent") != $"\"{title}\"")
            {
                Check(DateTime.UtcNow < until, $"The local preview did not display {title}.");
                await Task.Delay(20, token);
            }
        }

        try
        {
            File.WriteAllText(first, "# First");
            File.WriteAllText(second, "# Second");
            window.Prefs.PreviewMarkdown = true;

            var closed = window.OpenTab(firstUrl);
            window.ExecuteCommand("closeTab");
            var tab = window.OpenTab(firstUrl);
            window.Navigate(secondUrl);
            var view = await WaitForEditor();
            await WaitForTitle(view, "Second");
            Check(window.Active == tab && tab.Url == secondUrl && closed.Title != "Second",
                "Closing or superseding a pending local open keeps the newest file in its own tab.");
            var preview = view.PreviewCore!;
            Check(preview.Profile.IsInPrivateModeEnabled && !preview.Settings.IsScriptEnabled &&
                !preview.Settings.IsWebMessageEnabled && !preview.Settings.AreHostObjectsAllowed,
                "The local preview runs in a private WebView2 profile without a page script or host bridge.");
            Check(await preview.ExecuteScriptAsync("""
                (() => {
                  const script = document.createElement('script');
                  script.textContent = "document.body.dataset.ran = 'yes'";
                  document.body.append(script);
                  return !document.body.dataset.ran;
                })()
                """) == "true", "The local preview's own document cannot run a script.");

            var mode = VisualChildren(view).OfType<Button>().Single(button => AutomationProperties.GetName(button) == "Edit Markdown");
            var source = VisualChildren(view).OfType<TextBox>().Single(box => AutomationProperties.GetName(box) == "Markdown source");
            draftSource = source;
            void Toggle() => mode.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Toggle();
            var longDraft = "# Large draft\n" + new string('\n', 50_000);
            source.Text = longDraft;
            Toggle();
            await WaitForTitle(view, "Preview paused");
            Check(view.HasChanges && source.Text == longDraft && File.ReadAllText(second) == "# Second",
                "Pausing the preview leaves the complete draft and the saved file intact.");

            Toggle();
            source.Text = "# Superseded";
            source.Text = "# Latest";
            Toggle();
            await WaitForTitle(view, "Latest");
            Check(view.HasChanges && source.Text == "# Latest", "A later draft replaces pending preview work.");

            foreach (var spelling in new[] { "\u00e9", "e\u0301" })
            {
                Toggle();
                source.Text = $"# Unicode\n\n```\n{spelling}\n```";
                Toggle();
                await view.ShowPreview().WaitAsync(token);
                var until = DateTime.UtcNow.AddSeconds(5);
                while (await preview.ExecuteScriptAsync("document.querySelector('code')?.textContent") is not { } code ||
                    JsonSerializer.Deserialize<string>(code) != spelling)
                {
                    Check(DateTime.UtcNow < until, "The local code preview changed the draft's Unicode spelling.");
                    await Task.Delay(20, token);
                }
            }
            var body = $"\n\n[Jump](#scroll-draft) [Open]({origin}/note-link)" +
                string.Concat(Enumerable.Repeat("\n\nA paragraph to give the preview room to scroll.", 100));
            Toggle();
            source.Text = "# Scroll draft" + body;
            Toggle();
            await WaitForTitle(view, "Scroll draft");
            await ClickLink(0);
            var anchorDeadline = DateTime.UtcNow.AddSeconds(5);
            while (!preview.Source.EndsWith("#scroll-draft", StringComparison.Ordinal))
            {
                Check(DateTime.UtcNow < anchorDeadline, "A local Markdown anchor stays inside the preview.");
                await Task.Delay(20, token);
            }
            await ClickLink(1);
            var linkDeadline = DateTime.UtcNow.AddSeconds(5);
            while (window.Active?.Url != origin + "/note-link")
            {
                Check(DateTime.UtcNow < linkDeadline, "An explicit HTTP link opens a Search tab from the isolated preview.");
                await Task.Delay(20, token);
            }
            Check(window.CurrentMarkdown == null && tab.Url == secondUrl,
                "The original Markdown tab and its file remain in place when a link opens.");
            window.ExecuteCommand("closeTab");
            window.Select(tab, focus: false);
            await WaitForTitle(view, "Scroll draft");

            async Task ClickLink(int index)
            {
                // Off-screen WebViews can suspend animation frames. Wait for the
                // link to settle at a hit-testable position across dispatcher turns.
                var expression = $$"""
                    (() => {
                      const link = document.querySelectorAll('main a')[{{index}}];
                      if (!link || document.readyState !== 'complete' || document.fonts.status !== 'loaded') return null;
                      link.scrollIntoView({block: 'center', behavior: 'instant'});
                      const bounds = link.getBoundingClientRect();
                      const x = bounds.x + bounds.width / 2, y = bounds.y + bounds.height / 2;
                      return link.contains(document.elementFromPoint(x,y)) ? [x,y] : null;
                    })()
                    """;
                var until = DateTime.UtcNow.AddSeconds(5);
                var position = await preview.ExecuteScriptAsync(expression);
                while (true)
                {
                    await Task.Delay(50, token);
                    var next = await preview.ExecuteScriptAsync(expression);
                    if (next != "null" && position == next) break;
                    Check(DateTime.UtcNow < until, "The preview link must be visible and hit-testable.");
                    position = next;
                }
                using var bounds = JsonDocument.Parse(position);
                var x = bounds.RootElement[0].GetDouble();
                var y = bounds.RootElement[1].GetDouble();
                foreach (var (type, buttons) in new[] { ("mousePressed", 1), ("mouseReleased", 0) })
                    await preview.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent", JsonSerializer.Serialize(
                        new { type, x, y, button = "left", buttons, clickCount = 1 })).WaitAsync(token);
            }

            var before = preview.Source;
            Check(await preview.ExecuteScriptAsync("window.scrollTo(0, 480); Math.abs(window.scrollY - 480) < 2") == "true",
                "The local preview fixture must be scrollable before the width changes.");
            var width = VisualChildren(view).OfType<CheckBox>().Single(box => AutomationProperties.GetName(box) == "Full Width");
            width.IsChecked = true;
            width.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            var scrollDeadline = DateTime.UtcNow.AddSeconds(5);
            while (preview.Source == before ||
                await preview.ExecuteScriptAsync("Math.abs(window.scrollY - 480) < 2 && document.querySelector('h1')?.textContent === 'Scroll draft'") != "true")
            {
                Check(DateTime.UtcNow < scrollDeadline, "The latest render should restore the document's scroll position.");
                await Task.Delay(20, token);
            }

            window.Prefs.PreviewMarkdown = false;
            window.Select(previous);
            File.Delete(second);
            window.Select(tab);
            await WaitForTitle(view, "Scroll draft");
            Check(window.CurrentMarkdown == view && view.HasChanges && source.Text == "# Scroll draft" + body,
                "Switching tabs preserves a dirty draft even after preview is disabled and the source is removed.");
            File.WriteAllText(second, "# Second");
            source.Text = "# Second";
            window.ExecuteCommand("reload");
            var raw = window.GetPage(tab);
            await WaitFor(raw, "/second.markdown", token).WaitAsync(TimeSpan.FromSeconds(10), token);
            Check(window.CurrentMarkdown == null, "Reload applies the disabled Markdown setting.");
            window.Prefs.PreviewMarkdown = true;
            window.ExecuteCommand("reload");
            var reopened = await WaitForEditor();
            await WaitForTitle(reopened, "Second");
            var pending = reopened.ShowPreview(debounce: true);
            window.ExecuteCommand("closeTab");
            await pending.WaitAsync(token);
            Check(reopened.PreviewCore == null, "Closing the native note cancels pending preview rendering.");
        }
        finally
        {
            if (draftSource != null) draftSource.Text = "# Second";
            window.Prefs.PreviewMarkdown = enabled;
            window.Select(previous);
            File.Delete(first);
            File.Delete(second);
            folder.Delete();
        }
    }

    private static async Task ExerciseMarkdownDialogs(BrowserWindow window, CancellationToken token)
    {
        var previous = window.Active!;
        var enabled = window.Prefs.PreviewMarkdown;
        var folder = Directory.CreateTempSubdirectory("search-md-dialogs-");
        var path = Path.Combine(folder.FullName, "fixtures.md");
        var copy = Path.Combine(folder.FullName, "copy.md");
        var address = new Uri(path).AbsoluteUri;
        var encoding = new UTF8Encoding(true);
        const string saved = "# Saved\r\n";
        const string draft = "# Draft\r\n";
        LocalMarkdownView? view = null;
        Tab? tab = null;
        try
        {
            File.WriteAllText(path, saved, encoding);
            window.Prefs.PreviewMarkdown = true;
            tab = window.OpenTab(address);
            var until = DateTime.UtcNow.AddSeconds(10);
            while (window.CurrentMarkdown is null)
            {
                Check(DateTime.UtcNow < until, "The disposable Markdown dialog fixture did not open.");
                await Task.Delay(20, token);
            }
            view = window.CurrentMarkdown;
            await Idle(window, token);
            var source = VisualChildren(view).OfType<TextBox>().Single(box =>
                AutomationProperties.GetName(box) == "Markdown source");
            var buttons = VisualChildren(view).OfType<Button>().ToArray();
            var edit = buttons.Single(button => AutomationProperties.GetName(button) == "Edit Markdown");
            var save = buttons.Single(button => Equals(button.Content, "Save"));
            var saveAs = buttons.Single(button => Equals(button.Content, "Save As…"));
            void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

            var reviewPrompts = 0;
            var pickerPrompts = 0;
            var errors = 0;
            view.ShowFileMessage = (message, choices, icon) =>
            {
                if (choices == MessageBoxButton.YesNoCancel)
                {
                    Check(message.StartsWith("Save changes to “fixtures.md”?", StringComparison.Ordinal) &&
                        icon == MessageBoxImage.Question, "Closing or reloading a draft names the file in the save prompt.");
                    reviewPrompts++;
                    return MessageBoxResult.Cancel;
                }
                Check(choices == MessageBoxButton.OK && icon == MessageBoxImage.Error &&
                    message.Contains("The file changed on disk", StringComparison.Ordinal) &&
                    message.Contains("Your edits are still in the tab", StringComparison.Ordinal),
                    "A failed save explains the external change and the retained draft.");
                errors++;
                return MessageBoxResult.OK;
            };
            view.ShowSavePicker = dialog =>
            {
                Check(dialog.Title == "Save Markdown As" && dialog.FileName == "fixtures.md" &&
                    dialog.InitialDirectory == folder.FullName && dialog.AddExtension,
                    "Save As starts with the active document’s name and folder.");
                pickerPrompts++;
                return false;
            };

            Click(edit);
            source.Text = draft;
            var sourceFocused = source.IsKeyboardFocused;
            Check(!window.IsActive || sourceFocused, "Editing the note gives the active window's source editor keyboard focus.");
            foreach (var key in new[] { Key.W, Key.R })
            {
                Check(window.RunShortcut(key, ModifierKeys.Control), $"The dirty document handles Ctrl+{key}.");
                await Idle(window, token);
                Check(window.Active == tab && window.CurrentMarkdown == view && tab.Url == address &&
                    source.IsKeyboardFocused == sourceFocused && source.Text == draft && view.HasChanges &&
                    File.ReadAllText(path) == saved, $"Cancel on Ctrl+{key} preserves the same draft, focus and file.");
            }
            Check(reviewPrompts == 2, "Close and reload each show one save prompt.");

            Check(AutomationProperties.GetAcceleratorKey(saveAs) == "Ctrl+Shift+S" &&
                window.RunShortcut(Key.S, ModifierKeys.Control | ModifierKeys.Shift),
                "The Windows Save As control advertises the active document shortcut.");
            Click(saveAs);
            Check(pickerPrompts == 2 && errors == 0 && window.Active == tab && window.CurrentMarkdown == view &&
                tab.Url == address && view.HasChanges && source.Text == draft &&
                File.ReadAllText(path) == saved && Directory.GetFiles(folder.FullName).SequenceEqual(new[] { path }),
                "Cancelling Save As from the shortcut and toolbar preserves the draft and directory.");

            File.WriteAllText(path, "# From another editor\r\n", encoding);
            Check(window.RunShortcut(Key.S, ModifierKeys.Control) && errors == 1 && view.HasChanges &&
                source.Text == draft && File.ReadAllText(path) == "# From another editor\r\n",
                "Ctrl+S keeps a newer external revision intact and leaves the draft available.");
            view.ShowSavePicker = dialog =>
            {
                dialog.FileName = copy;
                return true;
            };
            Click(saveAs);
            byte[] Bytes(string text) => [.. encoding.GetPreamble(), .. encoding.GetBytes(text)];
            Check(window.Active == tab && window.CurrentMarkdown == view && tab.Url == new Uri(copy).AbsoluteUri &&
                !view.HasChanges && File.ReadAllBytes(copy).SequenceEqual(Bytes(draft)) &&
                File.ReadAllBytes(path).SequenceEqual(Bytes("# From another editor\r\n")),
                "Save As recovers the complete draft and retargets the tab while preserving the original file.");

            const string keyboardSave = "# Keyboard save\r\n";
            source.Text = keyboardSave;
            Check(window.RunShortcut(Key.S, ModifierKeys.Control) && !view.HasChanges &&
                File.ReadAllBytes(copy).SequenceEqual(Bytes(keyboardSave)),
                "Ctrl+S saves the exact bytes of the retargeted document.");

            const string final = "# Toolbar save\r\n";
            source.Text = final;
            Click(edit);
            Check(!view.IsEditing && save.IsEnabled, "Preview mode still offers Save for a dirty draft.");
            Click(save);
            Check(errors == 1 && !view.HasChanges && File.ReadAllBytes(copy).SequenceEqual(Bytes(final)),
                "The preview toolbar writes the edited bytes of the retargeted document.");
        }
        finally
        {
            if (tab != null && window.Active == tab)
            {
                if (view != null) view.ShowFileMessage = (_, _, _) => MessageBoxResult.No;
                window.ExecuteCommand("closeTab");
            }
            window.Prefs.PreviewMarkdown = enabled;
            window.Select(previous);
            File.Delete(copy);
            File.Delete(path);
            folder.Delete();
        }
    }

    private static async Task ExerciseMarkdownHistory(BrowserWindow window, CancellationToken token)
    {
        var previous = window.Active!;
        var enabled = window.Prefs.PreviewMarkdown;
        var folder = Directory.CreateTempSubdirectory("search-md-routing-");
        var start = Path.Combine(folder.FullName, "start.html");
        var index = Path.Combine(folder.FullName, "index.html");
        var first = Path.Combine(folder.FullName, "note.md");
        var second = Path.Combine(folder.FullName, "next.markdown");
        var anchored = Path.Combine(folder.FullName, "anchors.md");
        var invalid = Path.Combine(folder.FullName, "invalid.md");
        var copy = Path.Combine(folder.FullName, "renamed.md");

        async Task<LocalMarkdownView> WaitForNote(string path, string expected)
        {
            var until = DateTime.UtcNow.AddSeconds(8);
            while (window.CurrentMarkdown == null || window.Active?.Url != new Uri(path).AbsoluteUri)
            {
                Check(DateTime.UtcNow < until, $"Opening {Path.GetFileName(path)} failed. The current URL is {window.Active?.Url}.");
                await Task.Delay(20, token);
            }
            await Idle(window, token);
            var view = window.CurrentMarkdown!;
            var source = VisualChildren(view).OfType<TextBox>().Single(box => AutomationProperties.GetName(box) == "Markdown source");
            Check(source.Text == expected && !window.HasLivePage(window.Active!),
                "Only the latest local draft owns the tab, with no site renderer behind it.");
            return view;
        }

        try
        {
            window.Prefs.PreviewMarkdown = true;
            File.WriteAllText(start, "<title>Start</title><a href='index.html'>Index</a>");
            File.WriteAllText(index, "<title>Index</title><a href='note.md'>Note</a><a href='start.html'>Start</a>");
            File.WriteAllText(first, "# First");
            File.WriteAllText(second, "# Second");
            File.WriteAllBytes(invalid, [255, 0, 128]);
            var tab = window.OpenTab(new Uri(start).AbsoluteUri);
            var page = window.GetPage(tab);
            await WaitFor(page, "/start.html", token);
            await page.Execute("document.querySelector('a').click()");
            await WaitFor(page, "/index.html", token);
            await page.Execute("document.querySelector('a').click()");
            await WaitForNote(first, "# First");
            Check(window.CanStep(true) && !window.CanStep(false), "A file link preserves Back from the native note.");

            File.WriteAllText(first, "# Reloaded");
            window.ExecuteCommand("reload");
            await WaitForNote(first, "# Reloaded");
            window.ExecuteCommand("back");
            await WaitFor(window.GetPage(tab), "/index.html", token);
            Check(window.CanStep(false), "The Markdown note stays reachable after going Back.");
            window.ExecuteCommand("back");
            await WaitFor(window.GetPage(tab), "/start.html", token);
            window.ExecuteCommand("forward");
            await WaitFor(window.GetPage(tab), "/index.html", token);
            window.ExecuteCommand("forward");
            await WaitForNote(first, "# Reloaded");
            Check(!window.CanStep(false), "Forward returns to the latest file revision exactly once.");
            window.ExecuteCommand("back");
            page = window.GetPage(tab);
            await WaitFor(page, "/index.html", token);
            await page.Execute("document.querySelector('a:last-child').click()");
            await WaitFor(page, "/start.html", token);
            Check(!window.CanStep(false), "Following a different WebView2 link clears the old Forward path.");

            var anchors = "# First target\n\n" + string.Concat(Enumerable.Repeat("A paragraph to give the preview room to scroll.\n\n", 80)) +
                "## Second target\n\n" + string.Concat(Enumerable.Repeat("More content follows the second heading.\n\n", 24));
            File.WriteAllText(anchored, anchors);
            var firstAnchor = new Uri(anchored).AbsoluteUri + "#first-target";
            var lastAnchor = new Uri(anchored).AbsoluteUri + "#second-target";
            window.Navigate(firstAnchor);
            await WaitForAnchor(firstAnchor, "first-target", scrolls: false);
            window.Navigate(lastAnchor);
            await WaitForAnchor(lastAnchor, "second-target", scrolls: true);
            window.ExecuteCommand("back");
            await WaitForAnchor(firstAnchor, "first-target", scrolls: false);
            window.ExecuteCommand("reload");
            await WaitForAnchor(firstAnchor, "first-target", scrolls: false);
            Check(window.CanStep(false), "Reloading a local anchor preserves Forward to the next anchor.");
            window.ExecuteCommand("forward");
            await WaitForAnchor(lastAnchor, "second-target", scrolls: true);

            async Task WaitForAnchor(string address, string fragment, bool scrolls)
            {
                var until = DateTime.UtcNow.AddSeconds(8);
                while (true)
                {
                    var core = window.CurrentMarkdown?.PreviewCore;
                    if (window.Active?.Url == address && core != null &&
                        await core.ExecuteScriptAsync($$"""
                            location.hash === '#{{fragment}}' && document.getElementById('{{fragment}}') !== null &&
                            {{(scrolls ? "scrollY > 300" : "scrollY < 60")}}
                            """) == "true") return;
                    if (DateTime.UtcNow >= until)
                    {
                        var status = core == null ? "No preview" : await core.ExecuteScriptAsync("[location.href,scrollY,document.title]");
                        throw new InvalidOperationException($"The local Markdown preview did not open and scroll to {address}. " +
                            $"Active URL: {window.Active?.Url}. Preview: {status}.");
                    }
                    await Task.Delay(20, token);
                }
            }

            Check(!window.DropMarkdown(new DataObject(DataFormats.FileDrop, new[] { index })),
                "The Markdown file handler leaves unrelated drops alone.");
            Check(window.DropMarkdown(new DataObject(DataFormats.FileDrop, new[] { first })), "Dropping a Markdown file opens a new tab.");
            var dropped = window.Active!;
            Check(dropped != tab, "A dropped note has its own tab.");
            window.Navigate(new Uri(second).AbsoluteUri);
            var draft = await WaitForNote(second, "# Second");
            Check(window.DropMarkdown(new DataObject(DataFormats.FileDrop, new[] { second })), "The .markdown extension is accepted.");
            var other = window.Active!;
            await WaitForNote(second, "# Second");
            Check(draft.SaveTo(copy) && dropped.Url == new Uri(copy).AbsoluteUri && dropped.Title == "renamed.md" &&
                other.Url == new Uri(second).AbsoluteUri, "Save As retargets only the tab that owns this draft.");
            window.ExecuteCommand("closeTab");
            window.Select(dropped);
            window.ExecuteCommand("closeTab");
            window.Select(tab);
            window.OpenTab(new Uri(invalid).AbsoluteUri);
            while (!VisualChildren(window).OfType<TextBlock>().Any(text =>
                text.Text.StartsWith("Couldn't open invalid.md", StringComparison.Ordinal))) await Task.Delay(20, token);
            Check(window.CurrentMarkdown == null && !window.HasLivePage(window.Active!) &&
                File.ReadAllBytes(invalid).SequenceEqual(new byte[] { 255, 0, 128 }),
                "Binary input opens neither an empty editor nor a site renderer.");
            window.ExecuteCommand("closeTab");
            window.Select(tab);
            window.ExecuteCommand("closeTab");
        }
        finally
        {
            window.Prefs.PreviewMarkdown = enabled;
            window.Select(previous);
            foreach (var path in new[] { start, index, first, second, anchored, invalid, copy }) File.Delete(path);
            folder.Delete();
        }
    }

    private static void ExerciseLocalRasterAssets(CancellationToken token)
    {
        var root = Directory.CreateTempSubdirectory("search-md-");
        var folder = root.CreateSubdirectory("notes");
        var media = folder.CreateSubdirectory("media");
        var image = Path.Combine(media.FullName, "a b.png");
        var unsupported = Path.Combine(media.FullName, "fake.png");
        var outside = Path.Combine(root.FullName, "secret.png");
        var bytes = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+aAvsAAAAASUVORK5CYII=");
        try
        {
            File.WriteAllBytes(image, bytes);
            File.WriteAllBytes(outside, bytes);
            File.WriteAllText(unsupported, "<svg xmlns=\"http://www.w3.org/2000/svg\"/>");
            var document = LocalMarkdownPreview.Render("""
                [next](next.md)

                ![one](media/a%20b.png)

                ![two][img]

                [img]: media/a%20b.png
                ![blocked](../secret.png)
                ![blocked](%2e%2e/secret.png)
                ![blocked](media/fake.png)
                ![blocked](file:///a.png)
                ![blocked](https://test.invalid/pic.png)
                ![blocked](//test.invalid/pic.png)
                ![blocked](data:image/png;base64,AAAA)
                """, new Uri(Path.Combine(folder.FullName, "note.md")), false, true, token);
            var html = Encoding.UTF8.GetString(document.Find(document.Address)!.Bytes);
            var url = new Uri(document.Address, "/image-0");
            var link = new Uri(document.Address, "/link-0");
            Check(html.Contains(link.AbsoluteUri, StringComparison.Ordinal) && !html.Contains("file://", StringComparison.Ordinal) &&
                document.Find(link) == null && document.Link(link)?.LocalPath == Path.Combine(folder.FullName, "next.md"),
                "Local file links are click targets, never resources the preview can read.");
            Check(html.Split("<img ").Length == 3 && html.Split(url.AbsoluteUri).Length == 3 &&
                !html.Contains("test.invalid", StringComparison.Ordinal) && !html.Contains(folder.FullName, StringComparison.Ordinal) &&
                document.Find(url) is { Mime: "image/png" } resource && bytes.SequenceEqual(resource.Bytes) &&
                document.Find(new Uri(url.AbsoluteUri + "/secret.png")) == null,
                "Only local relative raster bytes are served, using the same snapshot for duplicate references.");
            Check(document.IsDocument(new Uri(document.Address, "#notes")) &&
                !document.IsDocument(new Uri("https://example.test/document#notes")), "Anchors stay on the preview's isolated origin.");
        }
        finally
        {
            File.Delete(image);
            File.Delete(unsupported);
            File.Delete(outside);
            media.Delete();
            folder.Delete();
            root.Delete();
        }
    }
}
