using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows.Automation;
using System.Windows.Controls.Primitives;
using System.Windows.Data;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseDeveloperNetwork(App app, CancellationToken token)
    {
        Check(app.IsTest, "The Developer Tools fixture requires a disposable smoke-test profile.");
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        lifetime.CancelAfter(TimeSpan.FromSeconds(45));
        token = lifetime.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var origin = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}";
        var releaseSlow = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var server = ServeDeveloperNetwork(listener, releaseSlow.Task, token);
        var prefs = app.Prefs;
        var saved = (prefs.EnableDeveloperTools, prefs.Welcomed, prefs.PrivateTabsInSeparateWindow);
        var savedNetwork = (prefs.InspectorThrottleProfiles, prefs.InspectorNetworkColumns, prefs.DeveloperToolsLite);
        prefs.EnableDeveloperTools = prefs.Welcomed = true;
        prefs.PrivateTabsInSeparateWindow = false;
        var space = new Workspace { Profile = "Profile-" + Guid.NewGuid().ToString("N") };
        var window = app.OpenWindow(new WindowSession { Width = 1080, Height = 720, SpaceId = space.Id, Spaces = [space] }, show: false);

        try
        {
            window.ShowActivated = false;
            window.Show();
            var regular = window.OpenTab(origin + "/developer-start");
            var page = window.GetPage(regular);
            await WaitFor(page, "/developer-start", token);
            var inspector = Dock(page, InspectorTool.Network);
            // Let the new dock attach before opening Settings. Its first
            // visibility change selects Shortcuts and can replace Preferences.
            await Idle(window, token);
            string? copied = null;
            inspector.NetworkCopySink = value => copied = value;
            void CopyItem(ContextMenu menu, string title)
            {
                copied = null;
                var action = menu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, title));
                action.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, action));
            }
            var list = Element<ListView>(inspector, "WebInspectorNetworkRequests");
            var query = Element<TextBox>(inspector, "WebInspectorNetworkFilter");
            var details = Element<TextBox>(inspector, "WebInspectorNetworkDetails");

            var recording = Element<Button>(inspector, "WebInspectorNetworkRecord");
            Check(inspector.TryInspectorKey(Key.F1, ModifierKeys.None), "F1 opens DevTools settings from Network.");
            await ShowInspectorPreferences(inspector, window, token);
            SetInspectorPreference(inspector, "RecordNetwork", false);
            Check(AutomationProperties.GetName(recording) == "Record network log",
                "The shared record preference updates the Network toolbar.");
            Check(inspector.TryInspectorKey(Key.Escape, ModifierKeys.None), "Closing Preferences returns to Network.");
            await page.Execute("fetch('/developer-unrecorded').then(() => window.recordTestDone = true); void 0;");
            for (var n = 0; n < 100 && await page.Execute("window.recordTestDone") != "true"; n++)
                await Task.Delay(20, token);
            Check(await page.Execute("window.recordTestDone") == "true", "The local request completed during the pause.");
            Check(inspector.TryInspectorKey(Key.E, ModifierKeys.Control) &&
                AutomationProperties.GetName(recording) == "Stop recording network log", "Ctrl+E resumes network capture.");
            query.Text = "developer-unrecorded";
            Check(list.Items.Count == 0, "Requests made while recording was off stay out of the Network log.");
            query.Clear();

            var screenshots = Element<CheckBox>(inspector, "WebInspectorNetworkScreenshots");
            Check(screenshots.IsChecked == false, "Network screenshots are off by default.");
            screenshots.IsChecked = true;
            await page.Execute("""
                fetch('/developer-slow').then(response => response.text()); void 0;
                """);
            query.Text = "is:running /developer-slow/";
            await Until(() => list.Items.Count == 1, "Network did not show the pending fetch.");
            await Until(() => VisualChildren(inspector).OfType<StackPanel>().Any(panel =>
                AutomationProperties.GetAutomationId(panel) == "WebInspectorNetworkFrames" && panel.Children.Count > 0),
                "The pending fetch did not produce an inspected-tab screenshot.");
            screenshots.IsChecked = false;
            query.Text = "/developer-slow/ -is:running";
            Check(list.Items.Count == 0, "A pending request is excluded by a negated running filter.");
            releaseSlow.SetResult();
            await Until(() => list.Items.Count == 1, "The pending fetch did not become a completed row.");
            Check(NetworkCell(list.Items[0], "Size").Length > 0 && NetworkCell(list.Items[0], "Time").Length > 0,
                "A completed fetch displays its transfer size and duration.");
            var overview = Element<DeveloperNetworkOverview>(inspector, "WebInspectorNetworkOverview");
            Check(overview.Scale.Span > 0 && overview.ColorByType, "Network starts with the full recording and type colors.");
            KeyDown(list, Key.End);
            Check(list.SelectedIndex == 0 && details.Text.Contains("Server timing: fixture") &&
                details.Text.Contains("Waiting for server response") && details.Text.Contains("Request initiator chain"),
                "Keyboard selection reveals timing phases, server metrics and the request chain.");
            var mode = Element<ComboBox>(inspector, "WebInspectorResponseMode");
            mode.SelectedItem = "Response";
            await Until(() => details.Text.StartsWith("<!doctype html>"), "The response did not load from WebView2.");
            var find = Element<TextBox>(inspector, "WebInspectorResponseFind");
            find.Text = "fixture";
            KeyDown(find, Key.Enter);
            Check(details.SelectedText == "fixture", "Enter in the response search selects the match.");
            await page.Execute("fetch('/developer-code.js').then(r=>r.text()); void 0");
            query.Text = "developer-code.js -is:running";
            await Until(() => list.Items.Count == 1, "The script response did not complete.");
            list.SelectedIndex = 0;
            var pretty = Element<Button>(inspector, "WebInspectorResponsePretty");
            await Until(() => pretty.IsVisible && details.Text.StartsWith("function fixture()"),
                "The script response does not offer pretty printing.");
            var unformatted = details.Text;
            details.Select(unformatted.IndexOf("return", StringComparison.Ordinal), 6);
            pretty.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Until(() => pretty.IsEnabled && details.Text.Contains("\n    return") && details.SelectedText == "return",
                "Pretty printing must format JavaScript and retain the selection.");
            pretty.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(details.Text == unformatted && details.SelectedText == "return", "Raw restores the original response and selection.");
            await page.Execute("fetch('/developer-json').then(r=>r.json()); fetch('/developer-binary').then(r=>r.arrayBuffer()); void 0");
            query.Text = "developer-json -is:running";
            await Until(() => list.Items.Count == 1, "The JSON response did not complete.");
            list.SelectedIndex = 0;
            mode.SelectedItem = "JSON tree";
            var tree = Element<TreeView>(inspector, "WebInspectorResponseJson");
            await Until(() => tree.Items.Count == 1 && ((TreeViewItem)tree.Items[0]).Items.Count == 2,
                "The JSON preview did not open the root object.");
            var jsonRoot = (TreeViewItem)tree.Items[0];
            var dataRow = (TreeViewItem)jsonRoot.Items[0];
            CopyItem(dataRow.ContextMenu, "Copy object");
            Check(copied == "[\n  true,\n  42,\n  \"one\\ntwo\"\n]", "A collapsed array copies its full pretty JSON.");
            dataRow.IsExpanded = true;
            var stringRow = (TreeViewItem)dataRow.Items[2];
            CopyItem(stringRow.ContextMenu, "Copy value");
            Check(copied == "one\ntwo", "A JSON string copies its original line break.");
            CopyItem(stringRow.ContextMenu, "Copy property path");
            Check(copied == "data[2]", "A JSON child has its own property path.");
            var largeObject = (TreeViewItem)jsonRoot.Items[1];
            largeObject.IsExpanded = true;
            Check(largeObject.Items.Count == 201 && largeObject.Items[^1] is Button, "Large JSON objects are expanded a page at a time.");
            var pager = (Button)largeObject.Items[^1];
            pager.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            pager.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            largeObject.IsExpanded = false;
            largeObject.IsExpanded = true;
            Check(largeObject.Items.Count == 400 && largeObject.Items.OfType<TreeViewItem>()
                .Select(child => ((DeveloperJsonRow)child.Tag).Name).SequenceEqual(Enumerable.Range(0, 400).Select(i => "key" + i)),
                "A full final page has no stale pager, repeated key or skipped property after reopening.");
            CopyItem(((TreeViewItem)largeObject.Items[200]).ContextMenu, "Copy property path");
            Check(copied == "values.key200", "The first property of the second page keeps its complete path.");
            var copyMenu = inspector.NetworkCopyMenu()!;
            CopyItem(copyMenu, "Copy response");
            Check(copied?.Contains("\"key399\":399") == true && !copied.Contains('\n'),
                "Copy response uses the whole original response, independent of the tree and displayed pages.");
            CopyItem(copyMenu, "Copy all listed URLs");
            Check(copied?.EndsWith("/developer-json") == true && !copied.Contains('\n'), "Copy respects the active filter.");
            CopyItem(copyMenu, "Copy all listed as HAR (sanitized)");
            Check(copied != null && DeveloperHar.Import(Encoding.UTF8.GetBytes(copied)).Count == 1,
                "Copy as HAR exports only filtered requests.");
            mode.SelectedItem = "Pretty JSON";
            await Until(() => details.Text.Contains("  \"data\": ["), "The JSON response did not pretty-print.");
            query.Text = "developer-binary -is:running";
            await Until(() => list.Items.Count == 1, "The binary response did not complete.");
            list.SelectedIndex = 0;
            mode.SelectedItem = "Hex viewer";
            await Until(() => details.Text.StartsWith("00000000  00 ff 41"), "The binary hex viewer lost response bytes.");
            mode.SelectedItem = "Base64";
            await Until(() => details.Text == "AP9B", "The Base64 response lost binary data.");
            mode.SelectedItem = "UTF-8";
            await Until(() => details.Text.EndsWith("\uFFFDA"), "The UTF-8 view did not replace malformed bytes.");
            mode.SelectedItem = "Details";

            CopyItem(inspector.NetworkCopyMenu()!, "Copy response");
            await Until(() => copied == "AP9B", "Copy response retrieves binary bytes as base64 from Details.");
            query.Text = "/developer-(json|binary)$/ -is:running";
            await Until(() => list.Items.Count == 2, "Two network requests should match the copy filter.");
            list.SelectedIndex = 0;
            foreach (var format in new[] { "cURL (bash)", "PowerShell", "fetch", "fetch (Node.js)" })
            {
                CopyItem(inspector.NetworkCopyMenu()!, "Copy all listed as " + format);
                Check(copied?.Contains("/developer-json") == true && copied.Contains("/developer-binary") &&
                    !copied.Contains("developer-code.js"), "Bulk " + format + " respects the active list.");
            }

            await page.Execute("""
                window.devSocket = new WebSocket("ws://" + location.host + "/developer-socket");
                devSocket.onopen = () => devSocket.send("fixture-client");
                window.devEvents = new EventSource("/developer-events");
                devEvents.addEventListener("fixture-ready", () => devEvents.close());
                void 0;
                """);
            query.Text = "developer-socket resource-type:websocket status-code:101";
            await Until(() => list.Items.Count == 1, "The loopback WebSocket handshake did not reach the Network list.");
            list.SelectedIndex = 0;
            Check(details.Text.Contains("Sec-WebSocket-Accept", StringComparison.OrdinalIgnoreCase),
                "The WebSocket handshake response shows its server headers.");
            mode.SelectedItem = "Messages";
            var messages = Element<ListView>(inspector, "WebInspectorNetworkMessages");
            var direction = Element<ComboBox>(inspector, "WebInspectorMessageDirection");
            var messageFilter = Element<TextBox>(inspector, "WebInspectorMessageFilter");
            var preview = Element<TextBox>(inspector, "WebInspectorMessagePreview");
            await Until(() => messages.Items.Count == 3, "The socket did not capture one client and two server messages.");
            direction.SelectedItem = "Send";
            Check(messages.Items.Count == 1 && ((DeveloperNetworkMessage)messages.Items[0]).Data == "fixture-client",
                "Sent messages are filtered independently.");
            direction.SelectedItem = "Receive";
            Check(messages.Items.Count == 2, "Received messages include text and binary frames.");
            messageFilter.Text = "FIXTURE-(server|client)";
            messages.SelectedIndex = 0;
            Check(messages.Items.Count == 1 && preview.Text.Contains("  \"message\": \"fixture-server\""),
                "The message filter uses a case-insensitive regular expression and the preview formats JSON.");
            messageFilter.Clear();
            messages.SelectedIndex = 1;
            Check(preview.Text == "00000000  00 ff 41", "The socket preview displays binary data as bytes.");
            direction.SelectedItem = "All";
            Click(inspector, "Clear network messages");
            Check(messages.Items.Count == 0 && preview.Text == "", "Clearing a socket removes its rows and selected preview.");
            await page.Execute("devSocket.send('resume'); void 0");
            await Until(() => messages.Items.Cast<DeveloperNetworkMessage>().Any(frame => frame.Data == "resumed"),
                "The socket did not continue recording after clearing the message view.");
            Check(messages.Items.Cast<DeveloperNetworkMessage>().All(frame => frame.Data != "fixture-client"),
                "Cleared messages stay hidden when new frames arrive.");
            await page.Execute("devSocket.close(); void 0");
            query.Text = "developer-events resource-type:eventsource";
            await Until(() => list.Items.Count == 1, "The EventSource request was not captured.");
            list.SelectedIndex = 0;
            await Until(() => messages.Items.Count == 1, "The SSE message was not captured.");
            messageFilter.Text = "fixture-ready event-27";
            Check(messages.Items.Count == 1 && direction.Visibility == Visibility.Collapsed &&
                ((DeveloperNetworkMessage)messages.Items[0]) is { EventName: "fixture-ready", EventId: "event-27", Data: "fixture-data" },
                "EventSource uses event type and event ID columns and includes both fields in the filter.");
            mode.SelectedItem = "Details";

            await page.Execute("""
                (async () => {
                    const read = async (path, options) => (await fetch(path, options)).text();
                    await read('/developer-redirect', {headers: {'X-Request-Fixture': 'bravo'}});
                    await read('/developer-post', {method: 'POST', body: 'fixture-post-body',
                        headers: {'Authorization': 'Bearer fixture-only', 'X-Request-Fixture': 'alpha'}});
                    await read('/developer-cache');
                    await read('/developer-cache', {cache: 'no-cache'});
                    await read('/developer-fresh-cache');
                    await read('/developer-fresh-cache');
                    try { await read('/developer-failed'); } catch {}
                })(); void 0;
                """);
            query.Text = "developer-redirect status-code:302 has-response-header:location";
            await Until(() => list.Items.Count == 1, "Network did not show the redirect hop and its wire status.");
            list.SelectedIndex = 0;
            Check(details.Text.Contains("X-Hop: redirect") && !details.Text.Contains("X-Hop: final"),
                "The redirect details contain that hop's headers.");
            query.Text = "developer-final method:GET status-code:200 has-request-header:x-request-fixture set-cookie-name:devtools";
            await Until(() => list.Items.Count == 1, "The final hop did not receive its own response and cookie headers.");
            list.SelectedIndex = 0;
            Check(details.Text.Contains("X-Hop: final") && details.Text.Contains("X-Request-Fixture: bravo") &&
                !details.Text.Contains("X-Hop: redirect"), "The final hop shows the actual request and response headers.");
            mode.SelectedItem = "Cookies";
            var cookies = Element<DataGrid>(inspector, "WebInspectorNetworkCookies");
            Check(cookies.Items.Cast<DeveloperNetworkCookie>().Any(cookie => cookie is
                { Received: true, Name: "devtools", Value: "fixture-cookie", Path: "/", HttpOnly: true }),
                "The cookie table shows attributes received in a Set-Cookie header.");
            Check(cookies.Columns.All(column => column.CanUserSort), "Every cookie column supports sorting.");
            mode.SelectedItem = "Raw headers";
            Check(details.Text.Contains("GET /developer-final HTTP/1.1") && details.Text.Contains("HTTP/1.1 200 OK"),
                "Raw headers include the request and response lines.");
            mode.SelectedItem = "Timing";
            Check(details.Text.Contains("Queued at") && details.Text.Contains("Started at"), "Timing shows offsets from the shared ruler.");
            mode.SelectedItem = "Details";

            query.Text = "developer-post method:POST status-code:201 cookie-name:devtools cookie-value:fixture-cookie";
            await Until(() => list.Items.Count == 1, "The POST did not show the cookie sent by WebView2.");
            list.SelectedIndex = 0;
            Check(details.Text.Contains("Authorization: Bearer fixture-only", StringComparison.OrdinalIgnoreCase) &&
                !details.Text.Contains("fixture-post-body"), "Network shows the inspected request headers without retaining the POST payload.");

            var post = await inspector.SelectedRequestForCopy();
            Check(post is { HasPostData: true, ImportedPostData: "fixture-post-body" } &&
                DeveloperRequestCopy.Curl(post).Contains("--data-raw 'fixture-post-body'") &&
                DeveloperRequestCopy.PowerShell(post).Contains("fixture-post-body") &&
                DeveloperRequestCopy.Fetch(post).Contains("fixture-post-body"),
                "Only an explicit request copy retrieves the live POST payload.");
            mode.SelectedItem = "Cookies";
            Check(cookies.Items.Cast<DeveloperNetworkCookie>().Count(cookie => !cookie.Received && cookie.Name == "devtools") == 1,
                "The table avoids duplicating sent cookies from extra protocol events.");
            mode.SelectedItem = "Payload";
            await Until(() => PayloadText() == "fixture-post-body", "The request body did not load when Payload was selected.");
            mode.SelectedItem = "Details";
            Check(PayloadText() == null && !details.Text.Contains("fixture-post-body"), "Leaving Payload releases the transient POST text.");
            Check(await page.Execute("postExamples(); true") == "true", "The page script did not start the form examples.");
            query.Text = "developer-urlencoded -is:running";
            await Until(() => list.Items.Count == 1, "The form request did not complete.");
            list.SelectedIndex = 0;
            mode.SelectedItem = "Initiator";
            Check(details.Text.Contains("postExamples @ ") && details.Text.Contains("Request call stack"),
                "The initiator includes the JavaScript function which called fetch.");
            mode.SelectedItem = "Payload";
            await Until(() => PayloadText()?.Contains("word: first last") == true, "Form fields did not decode.");
            Check(Element<TextBox>(inspector, "WebInspectorPayloadQuery").Text.Contains("key: one two") &&
                PayloadText()!.Contains("word: +"), "The query and form fields distinguish plus signs and encoded spaces.");
            Element<ComboBox>(inspector, "WebInspectorPayloadQueryFormat").SelectedItem = "URL-encoded";
            Check(Element<TextBox>(inspector, "WebInspectorPayloadQuery").Text.Contains("key: %26"),
                "Query parameters can be displayed URL-encoded.");
            Element<ComboBox>(inspector, "WebInspectorPayloadBodyFormat").SelectedItem = "Source";
            Check(PayloadText() == "word=first+last&word=%2B", "The form source preserves the wire encoding.");
            query.Text = "developer-multipart -is:running";
            await Until(() => list.Items.Count == 1, "The multipart request did not complete.");
            list.SelectedIndex = 0;
            await Until(() => PayloadText()?.Contains("alpha: before") == true && PayloadText()?.Contains("alpha: after") == true,
                "The inspector did not parse repeated fields in the browser's multipart form.");
            query.Text = "developer-upload -is:running";
            await Until(() => list.Items.Count == 1, "The upload did not complete.");
            list.SelectedIndex = 0;
            Check(await inspector.SelectedRequestForCopy() == null, "A partial multipart upload never becomes a copied command.");
            CopyItem(inspector.NetworkCopyMenu()!, "Copy all listed as fetch");
            Check(copied == null, "Bulk copies also refuse incomplete multipart uploads.");
            await Until(() => VisualChildren(inspector).OfType<TextBlock>().Any(label => label.Text.Contains("WebView2 omits uploaded")),
                "The payload panel did not explain omitted upload data.");
            query.Text = "developer-request-json -is:running";
            await Until(() => list.Items.Count == 1, "The JSON POST did not complete.");
            list.SelectedIndex = 0;
            await Until(() => VisualChildren(inspector).OfType<TreeView>().Any(view =>
                AutomationProperties.GetAutomationId(view) == "WebInspectorPayloadJson" && view.Items.Count == 1),
                "The JSON request did not render as a tree.");
            var payloadTree = Element<TreeView>(inspector, "WebInspectorPayloadJson");
            CopyItem(((TreeViewItem)((TreeViewItem)payloadTree.Items[0]).Items[0]).ContextMenu, "Copy object");
            Check(copied == "{\n  \"hello\": 1\n}", "Request JSON shares the response tree's copy actions.");
            Element<ComboBox>(inspector, "WebInspectorPayloadBodyFormat").SelectedItem = "Source";
            Check(PayloadText() == """{"data":{"hello":1}}""", "The JSON request source remains available.");
            mode.SelectedItem = "Details";
            string? PayloadText() => VisualChildren(inspector).OfType<TextBox>().FirstOrDefault(box =>
                AutomationProperties.GetAutomationId(box) == "WebInspectorPayloadBody")?.Text;
            query.Text = "developer-cache status-code:304 has-response-header:x-revalidated";
            await Until(() => list.Items.Count == 1, "The revalidated request did not show its 304 status and wire headers.");
            list.SelectedIndex = 0;
            Check(!details.Text.Contains("304 OK"), "A revalidated request does not combine status and text from different responses.");
            query.Text = "developer-fresh-cache is:from-cache";
            await Until(() => list.Items.Count == 1, "A fresh cache hit did not match the cache filter.");
            query.Text = "developer-failed -is:running";
            await Until(() => list.Items.Count == 1, "The failed fetch did not complete as a failed row.");
            list.SelectedIndex = 0;
            Check(details.Text.Contains("net::ERR_EMPTY_RESPONSE"), "The failed row shows WebView2's network error.");

            query.Focus();
            query.Text = "has-request-header:x-request-fix";
            var suggestions = Element<ListBox>(inspector, "NetworkFilterSuggestions");
            Check(suggestions.IsVisible && Equals(suggestions.SelectedItem, "has-request-header:x-request-fixture"),
                "The filter offers live header names from the current recording.");
            KeyDown(query, Key.Tab);
            Check(query.Text == "has-request-header:x-request-fixture" && !suggestions.IsVisible,
                "Tab completes the filter word.");
            query.Text += " -is:";
            KeyDown(query, Key.Down);
            Check(Equals(suggestions.SelectedItem, "-is:running") && inspector.TryInspectorKey(Key.Escape, ModifierKeys.None)
                && !suggestions.IsVisible, "Keyboard selection and Escape operate on the suggestions first.");
            list.Focus();
            query.Text = "has-request-header:x-request-fixture";
            Check(list.Items.Count == 3, "The header filter matches both redirect hops and the POST.");
            var invert = VisualChildren(inspector).OfType<CheckBox>().Single(box => AutomationProperties.GetName(box) == "Invert");
            invert.IsChecked = true;
            Check(list.Items.Cast<object>().All(row => !new[] { "developer-post", "developer-redirect", "developer-final" }
                .Contains(NetworkCell(row, "Name"))), "Invert excludes matching rows.");
            invert.IsChecked = false;
            var columns = (GridView)list.View;
            var menu = columns.ColumnHeaderContextMenu;
            menu.RaiseEvent(new RoutedEventArgs(ContextMenu.OpenedEvent));
            ToggleOption("Color-code resource types", false);
            Check(!overview.ColorByType, "Resource colors can be turned off.");
            ToggleOption("Color-code resource types", true);
            ToggleOption("Big request rows", true);
            Check(NetworkCell(list.Items[^1], "Name").EndsWith("\n" + new Uri(origin).Authority, StringComparison.Ordinal) &&
                NetworkCell(list.Items[^1], "Time").Contains('\n') && prefs.InspectorNetworkColumns?.BigRows == true,
                "Big request rows show the folder and time to first byte.");
            ToggleOption("Big request rows", false);
            KeyDown(list, Key.End);
            await Until(() => list.SelectedIndex == 2 && details.Text.Contains("developer-post"),
                "End selects the last matching request and updates its details.");
            KeyDown(list, Key.Home);
            await Until(() => list.SelectedIndex == 0 && details.Text.Contains("developer-redirect"),
                "Home selects the first matching request and updates its details.");
            var requestHeaders = (MenuItem)menu.Items[0];
            var headerChoice = requestHeaders.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "x-request-fixture"));
            headerChoice.IsChecked = true;
            headerChoice.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            var header = (GridViewColumnHeader)columns.Columns[^1].Header;
            Check(Equals(header.Content, "x-request-fixture"), "The header menu adds a request-header column.");
            header.RaiseEvent(new RoutedEventArgs(GridViewColumnHeader.ClickEvent));
            Check(NetworkCell(list.Items[0], "x-request-fixture") == "alpha", "The header column sorts and displays wire values.");
            header.RaiseEvent(new RoutedEventArgs(GridViewColumnHeader.ClickEvent));
            Check(NetworkCell(list.Items[^1], "x-request-fixture") == "alpha", "Clicking the header reverses its sort.");
            var metadata = menu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "Columns"));
            foreach (var label in new[] { "Path", "Domain", "Connection ID", "Set cookies" })
            {
                var choice = metadata.Items.OfType<MenuItem>().Single(item => Equals(item.Header, label));
                choice.IsChecked = true;
                choice.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            }
            Check(NetworkCell(list.Items[^1], "Path") == "/developer-post" &&
                NetworkCell(list.Items[^1], "Domain") == "127.0.0.1" &&
                NetworkCell(list.Items[^1], "Connection ID").Length > 0,
                "Optional request columns use the recorded address and connection ID.");
            var setCookies = columns.Columns.Select(column => (GridViewColumnHeader)column.Header)
                .Single(item => Equals(item.Content, "Set cookies"));
            setCookies.RaiseEvent(new RoutedEventArgs(GridViewColumnHeader.ClickEvent));
            Check(NetworkCell(list.Items[^1], "Set cookies") == "1" && NetworkCell(list.Items[0], "Set cookies") == "0",
                "Cookie counts sort numerically.");
            menu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "Reset columns"))
                .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Check(columns.Columns.Count == 8 && NetworkCell(list.Items[0], "Name") == "developer-redirect",
                "Reset columns removes metadata and custom headers and restores capture order.");
            await Idle(window, token);
            var rowMenu = ((ListViewItem)list.ItemContainerGenerator.ContainerFromIndex(0)).ContextMenu;
            rowMenu.RaiseEvent(new RoutedEventArgs(ContextMenu.OpenedEvent));
            var headerOptions = rowMenu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "Header Options"));
            var waterfall = headerOptions.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "Waterfall"));
            Check(waterfall.Items.Count == 5, "Row header options include all five waterfall sorts.");
            waterfall.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "Latency"))
                .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            var responses = headerOptions.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "Response headers"));
            responses.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "Manage Header Columns…"))
                .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            var headerName = Element<TextBox>(inspector, "NetworkHeaderName");
            headerName.Text = "not a:header";
            Check(!VisualChildren(inspector).OfType<Button>().Single(button =>
                AutomationProperties.GetName(button) == "Add custom header").IsEnabled, "Invalid header names are rejected.");
            headerName.Text = "  X-Future  ";
            Click(inspector, "Add custom header");
            Check(Equals(((GridViewColumnHeader)columns.Columns[^1].Header).Content, "x-future") &&
                prefs.InspectorNetworkColumns?.CustomHeaderNames().SequenceEqual(["x-future"]) == true,
                "A custom response header is normalized and added before first use.");
            headerName.Text = "x-future";
            Click(inspector, "Add custom header");
            Check(columns.Columns.Count == 9, "Adding the same header twice keeps one column.");
            // The refreshed choices are hosted in a ScrollViewer. Wait for
            // its content presenter to attach before inspecting the row.
            await Idle(window, token);
            var future = VisualChildren(inspector).OfType<CheckBox>().Single(box =>
                AutomationProperties.GetName(box) == "x-future");
            future.IsChecked = false;
            future.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
            Check(columns.Columns.Count == 8 && prefs.InspectorNetworkColumns?.CustomHeaderNames().Single() == "x-future",
                "Hiding a custom header preserves the saved choice.");
            Click(inspector, "Remove x-future");
            Check(prefs.InspectorNetworkColumns?.CustomHeaderNames().Any() == false,
                "Deleting a custom header removes the saved choice.");
            Click(inspector, "Close header columns");
            menu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "Reset columns"))
                .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));

            query.Text = "";
            Click(inspector, "Clear network requests");
            Check(list.Items.Count == 0 && details.Text == "", "Clear removes the Network rows and selected details.");
            await page.Execute("fetch('/developer-before-navigation'); void 0");
            query.Text = "developer-before-navigation status-code:200";
            await Until(() => list.Items.Count == 1, "Network did not resume capture after Clear.");
            Check(NetworkCell(list.Items[0], "#") == "1", "Clear restarts request numbering.");
            query.Clear();

            inspector.ShowTool(InspectorTool.Console);
            var console = Element<ListBox>(inspector, "WebInspectorConsole");
            var prompt = Element<TextBox>(inspector, "WebInspectorPrompt");
            var consoleFilter = Element<TextBox>(inspector, "WebInspectorFilter");
            const string activationOff = "String(navigator.userActivation.isActive) + '-fixture-activation-off'";
            const string activationOn = "String(navigator.userActivation.isActive) + '-fixture-activation-on'";
            Check(inspector.TryInspectorKey(Key.F1, ModifierKeys.None), "Open the Console preferences.");
            await ShowInspectorPreferences(inspector, window, token);
            SetInspectorPreference(inspector, "ConsoleUserActivation", false);
            Check(inspector.TryInspectorKey(Key.Escape, ModifierKeys.None), "Return to Console.");
            // The earlier synthetic page actions can leave native transient activation.
            // Observe its expiry using a protocol read that does not activate the document.
            for (var attempt = 0; attempt < 80; attempt++)
            {
                var state = await InspectorProtocol.Call(page.Core!, "Runtime.evaluate",
                    new { expression = "navigator.userActivation.isActive", userGesture = false, returnByValue = true });
                if (!state.GetProperty("result").GetProperty("value").GetBoolean()) break;
                if (attempt == 79) throw new InvalidOperationException("The fixture document never lost transient activation.");
                await Task.Delay(100, token);
            }
            Submit(prompt, activationOff);
            await Until(() => ConsoleText(console).Any(line => !line.StartsWith("> ", StringComparison.Ordinal) &&
                line.EndsWith("-fixture-activation-off", StringComparison.Ordinal)), "The activation probe did not return.");
            Check(ConsoleText(console).Contains("false-fixture-activation-off"),
                "Submitted code added user activation despite the disabled setting: " +
                string.Join(", ", ConsoleText(console).Where(line => line.EndsWith("-fixture-activation-off", StringComparison.Ordinal))));
            Submit(prompt, "{fixture: 27, label: 'ready'}");
            await Until(() => ConsoleText(console).Contains("{fixture: 27, label: \"ready\"}"), "Console did not preview an object literal.");
            const string historyCommand = "await Promise.resolve('fixture-promise')";
            Submit(prompt, historyCommand);
            await Until(() => ConsoleText(console).Contains("fixture-promise"), "Console did not await the promise.");
            prompt.Text = "fixture draft";
            KeyDown(prompt, Key.Up);
            Check(prompt.Text == historyCommand, "Console Up recalls the latest command.");
            KeyDown(prompt, Key.Down);
            Check(prompt.Text == "fixture draft", "Console Down restores the unsent draft.");
            await page.Execute("console.warn('fixture-warning'); setTimeout(() => { throw new Error('fixture-async-error'); }, 0)");
            await Until(() => ConsoleText(console).Contains("[warning] fixture-warning") &&
                ConsoleText(console).Any(line => line.StartsWith("Error: Error: fixture-async-error", StringComparison.Ordinal)),
                "Console did not capture the page warning and uncaught error.");
            consoleFilter.Text = "FIXTURE-WARNING";
            Check(ConsoleText(console).SequenceEqual(["[warning] fixture-warning"]), "Console filters output without regard to case.");
            consoleFilter.Clear();
            var historyHint = Element<TextBlock>(inspector, "WebInspectorConsoleHistoryHint");
            var eagerPreview = Element<TextBlock>(inspector, "WebInspectorConsoleEagerPreview");
            prompt.Text = "await Promise.";
            prompt.CaretIndex = prompt.Text.Length;
            Check(historyHint.IsVisible && historyHint.Text == historyCommand, "The prompt suggests a matching earlier command.");
            KeyDown(prompt, Key.Tab);
            Check(prompt.Text == historyCommand && prompt.CaretIndex == historyCommand.Length,
                "Tab accepts the history suggestion without evaluating it.");
            var consoleCount = console.Items.Count;
            prompt.Text = "6 * 7";
            await Until(() => eagerPreview.IsVisible && eagerPreview.Text == "42", "Eager evaluation did not preview the expression.");
            Check(console.Items.Count == consoleCount, "An eager preview is not a Console entry.");
            prompt.Text = "globalThis.fixturePreviewSideEffect = true";
            await Task.Delay(250, token);
            Check(await page.Execute("typeof globalThis.fixturePreviewSideEffect") == "\"undefined\"" &&
                !eagerPreview.IsVisible, "Preview suppresses side effects and their error output.");
            Check(inspector.TryInspectorKey(Key.F1, ModifierKeys.None), "Open the Console preferences.");
            await ShowInspectorPreferences(inspector, window, token);
            SetInspectorPreference(inspector, "ConsoleLogRequests", true);
            SetInspectorPreference(inspector, "ConsoleTimestamps", true);
            SetInspectorPreference(inspector, "ConsoleEagerEvaluation", false);
            SetInspectorPreference(inspector, "ConsoleHistoryAutocomplete", false);
            SetInspectorPreference(inspector, "ConsoleUserActivation", false);
            Check(inspector.TryInspectorKey(Key.Escape, ModifierKeys.None), "Return to Console.");
            prompt.Text = "await Promise.";
            prompt.CaretIndex = prompt.Text.Length;
            Check(!historyHint.IsVisible && !eagerPreview.IsVisible, "Disabling prompt assistance removes its two hints.");
            await page.Execute("""
                const request = new XMLHttpRequest();
                request.open('GET', '/developer-console-xhr');
                request.send();
                void 0;
                """);
            await Until(() => console.Items.Cast<InspectorConsoleEntry>().Any(row => row.Network &&
                row.Text.Contains("[XHR] finished loading: GET", StringComparison.Ordinal) &&
                row.Text.Contains("/developer-console-xhr", StringComparison.Ordinal)), "The XHR did not appear in Console.");
            var xhr = console.Items.Cast<InspectorConsoleEntry>().Single(row => row.Network &&
                row.Text.Contains("/developer-console-xhr", StringComparison.Ordinal));
            console.ScrollIntoView(xhr);
            await Idle(window, token);
            Check(VisualChildren(console).OfType<TextBlock>().Any(label => label.Text == xhr.Timestamp),
                "The Console renders the timestamp next to the entry.");
            var corsTarget = origin.Replace("127.0.0.1", "localhost", StringComparison.Ordinal) + "/developer-console-cross-origin";
            await page.Execute($"void fetch({JsonSerializer.Serialize(corsTarget)}).catch(() => {{}})");
            await Until(() => console.Items.Cast<InspectorConsoleEntry>().Any(row => row.Cors &&
                row.Text.Contains("/developer-console-cross-origin", StringComparison.Ordinal)),
                "The cross-origin fixture did not produce a browser CORS log.");
            await page.Execute("""
                for (let i = 0; i != 3; i++) console.log('fixture-repeated-console');
                console.log('fixture-repeated-console');
                """);
            await Until(() =>
            {
                var repeated = console.Items.Cast<InspectorConsoleEntry>()
                    .Where(row => row.Text == "[log] fixture-repeated-console").ToArray();
                return repeated.Length == 2 && repeated.Any(row => row.Repeats?.Label == "3");
            }, "Logs group by location and show the repeat count.");
            Check(inspector.TryInspectorKey(Key.F1, ModifierKeys.None), "Open the Console filters.");
            await ShowInspectorPreferences(inspector, window, token);
            SetInspectorPreference(inspector, "ConsoleGroupSimilar", false);
            Check(ConsoleText(console).Count(line => line == "[log] fixture-repeated-console") == 4,
                "Disabling grouping expands all previous log entries.");
            SetInspectorPreference(inspector, "ConsoleGroupSimilar", true);
            Check(ConsoleText(console).Count(line => line == "[log] fixture-repeated-console") == 2,
                "Re-enabling grouping restores the combined rows.");
            SetInspectorPreference(inspector, "ConsoleCorsErrors", false);
            Check(!console.Items.Cast<InspectorConsoleEntry>().Any(row => row.Cors) && console.Items.Contains(xhr),
                "Hiding CORS errors preserves the ordinary XHR log.");
            SetInspectorPreference(inspector, "ConsoleCorsErrors", true);
            SetInspectorPreference(inspector, "ConsoleNetworkMessages", false);
            Check(!console.Items.Cast<InspectorConsoleEntry>().Any(row => row.Network) &&
                ConsoleText(console).Contains("[warning] fixture-warning"),
                "Hiding network messages preserves page Console calls.");
            SetInspectorPreference(inspector, "ConsoleNetworkMessages", true);
            SetInspectorPreference(inspector, "ConsoleLogRequests", false);
            SetInspectorPreference(inspector, "ConsoleTimestamps", false);
            SetInspectorPreference(inspector, "ConsoleEagerEvaluation", true);
            SetInspectorPreference(inspector, "ConsoleHistoryAutocomplete", true);
            SetInspectorPreference(inspector, "ConsoleUserActivation", true);
            Check(inspector.TryInspectorKey(Key.Escape, ModifierKeys.None), "Return to Console after restoring defaults.");
            Submit(prompt, activationOn);
            await Until(() => ConsoleText(console).Contains("true-fixture-activation-on"),
                "Submitted code did not observe the enabled user activation setting.");
            console.ScrollIntoView(xhr);
            await Idle(window, token);
            Check(console.Items.Contains(xhr) && !VisualChildren(console).OfType<TextBlock>().Any(label => label.Text == xhr.Timestamp),
                "Restoring network messages reveals the previous row and removes the timestamp column.");
            await page.Execute("""
                void fetch('/developer-console-no-request-log').then(response => response.text())
                    .then(() => console.log('fixture-no-request-log-complete'));
                """);
            await Until(() => ConsoleText(console).Contains("[log] fixture-no-request-log-complete"),
                "The local fetch did not complete after disabling request logging.");
            Check(!console.Items.Cast<InspectorConsoleEntry>().Any(row => row.Network &&
                row.Text.Contains("/developer-console-no-request-log", StringComparison.Ordinal)),
                "Turning off request logging leaves subsequent fetches out of Console.");

            await page.Execute("console.clear(); console.log('fixture-after-console-clear')");
            await Until(() => ConsoleText(console).SequenceEqual(["[log] fixture-after-console-clear"]),
                "Page-side Console Clear did not remove prior output.");

            prompt.Text = "unsent fixture draft from the old document";
            window.Navigate(origin + "/developer-document-redirect");
            await WaitFor(page, "/developer-next-document", token);
            Check(!ConsoleText(console).Contains("[log] fixture-after-console-clear") && prompt.Text == "",
                "A new document clears the old console output and unsent prompt.");
            inspector.ShowTool(InspectorTool.Network);
            await Until(() => list.Items.Cast<object>().Any(row => NetworkCell(row, "Name") == "developer-next-document"),
                "Network did not retain the new document request when navigation committed.");
            Check(list.Items.Cast<object>().Any(row => NetworkCell(row, "Name") == "developer-document-redirect"),
                "Network keeps the redirect chain for the new document.");
            Check(list.Items.Cast<object>().All(row => NetworkCell(row, "Name") != "developer-before-navigation"),
                "Network dropped the previous document's requests on navigation.");
            await page.Execute("const frame = document.createElement('iframe'); frame.src = '/developer-frame'; document.body.append(frame); void 0");
            await Until(() => list.Items.Cast<object>().Any(row => NetworkCell(row, "Name") == "developer-frame" &&
                NetworkCell(row, "Status") == "200"), "Network did not capture the iframe document.");
            Check(list.Items.Cast<object>().Any(row => NetworkCell(row, "Name") == "developer-next-document"),
                "An iframe commit keeps its parent document's requests.");
            ToggleOption("Group by frame", true);
            await Until(() => list.Items.Cast<object>().Any(row => NetworkCell(row, "Name").StartsWith("▶")),
                "The subframe requests did not collapse under their own row.");
            var group = list.Items.Cast<object>().First(row => NetworkCell(row, "Name").StartsWith("▶"));
            list.SelectedItem = group;
            KeyDown(list, Key.Return);
            Check(list.Items.Cast<object>().Any(row => NetworkCell(row, "Name") == "developer-frame"),
                "Expanding the subframe restores its document request.");
            ToggleOption("Group by frame", false);
            Check(inspector.TryInspectorKey(Key.F1, ModifierKeys.None), "Network settings reopen in the same inspector.");
            await ShowInspectorPreferences(inspector, window, token);
            SetInspectorPreference(inspector, "PreserveNetwork", true);
            SetInspectorPreference(inspector, "PreserveConsole", true);
            var formatter = SetInspectorPreference(inspector, "CustomFormatters", true);
            await Until(() => formatter.IsEnabled && formatter.IsChecked == true,
                "The Console formatter preference did not reach WebView2.");
            await page.Execute("""
                window.devtoolsFormatters = [{
                    header: value => value?.formatFixture ? ['span', {}, 'fixture-custom-header'] : null,
                    hasBody: () => false
                }];
                console.log({formatFixture: true});
                """);
            await Until(() => ConsoleText(console).Contains("[log] fixture-custom-header"),
                "Enabling the setting did not show the page's inert custom header.");
            SetInspectorPreference(inspector, "CustomFormatters", false);
            await Until(() => formatter.IsEnabled && formatter.IsChecked == false,
                "The Console formatter toggle did not restore ordinary previews.");
            SetInspectorPreference(inspector, "TypeColors", false);
            Check(!overview.ColorByType, "Color coding updates the same Network overview.");
            SetInspectorPreference(inspector, "TypeColors", true);
            Check(inspector.TryInspectorKey(Key.Escape, ModifierKeys.None), "Closing Preferences returns to the current panel.");
            await page.Execute("console.log('fixture-preserve-across-navigation')");
            await Until(() => ConsoleText(console).Contains("[log] fixture-preserve-across-navigation"), "Console did not capture the preservation fixture.");
            window.Navigate(origin + "/developer-preserve-target");
            await WaitFor(page, "/developer-preserve-target", token);
            await Until(() => list.Items.Cast<object>().Any(row => NetworkCell(row, "Name") == "developer-preserve-target"),
                "Network did not capture the new document with Preserve log enabled.");
            Check(list.Items.Cast<object>().Any(row => NetworkCell(row, "Name") == "developer-next-document") &&
                ConsoleText(console).Contains("[log] fixture-preserve-across-navigation"),
                "The two preserve preferences retain Console messages and Network requests across navigation.");

            void ToggleOption(string name, bool enabled)
            {
                var option = menu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, name));
                option.IsChecked = enabled;
                option.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            }

            var secret = window.OpenTab(origin + "/developer-private-document", isPrivate: true);
            var secretPage = window.GetPage(secret);
            await WaitFor(secretPage, "/developer-private-document", token);
            Check(secretPage.Core!.Profile.IsInPrivateModeEnabled, "The private test tab uses an InPrivate WebView2 controller.");
            var secretInspector = Dock(secretPage, InspectorTool.Console);
            var publicKeys = prefs.InspectorShortcuts;
            secretInspector.TryInspectorKey(Key.F1, ModifierKeys.None);
            await Idle(window, token);
            var secretPreset = Element<ComboBox>(secretInspector, "WebInspectorShortcutPreset");
            secretPreset.SelectedIndex = 1;
            Check(secretPreset.IsVisible && ReferenceEquals(prefs.InspectorShortcuts, publicKeys),
                "A private inspector keeps shortcut edits out of shared preferences.");
            var wheelMode = await OpenFlameChartPreferences(secretInspector, window, token);
            var priorWheelMode = wheelMode.SelectedIndex;
            var savedWheelMode = prefs.InspectorFlameChartNavigation;
            wheelMode.SelectedIndex = 1 - priorWheelMode;
            Check(prefs.InspectorFlameChartNavigation == savedWheelMode,
                "A private inspector's wheel mode stays out of shared preferences.");
            secretInspector.TryInspectorKey(Key.Escape, ModifierKeys.None);
            secretInspector.TryInspectorKey(Key.F1, ModifierKeys.None);
            Check(Element<TextBox>(secretInspector, "WebInspectorQuickInput").Text == ">",
                "The private shortcut preset applies to this inspector.");
            secretInspector.TryInspectorKey(Key.Escape, ModifierKeys.None);
            var privatePrompt = Element<TextBox>(secretInspector, "WebInspectorPrompt");
            var privateConsole = Element<ListBox>(secretInspector, "WebInspectorConsole");
            KeyDown(privatePrompt, Key.Up);
            Check(privatePrompt.Text == "", "The private console cannot recall regular commands.");
            Submit(privatePrompt, "'fixture-private-command'");
            await Until(() => ConsoleText(privateConsole).Contains("fixture-private-command"), "The private console did not evaluate its command.");
            await secretPage.Execute("fetch('/developer-private-fetch'); void 0");
            secretInspector.ShowTool(InspectorTool.Network);
            var privateList = Element<ListView>(secretInspector, "WebInspectorNetworkRequests");
            await Until(() => privateList.Items.Cast<object>().Any(row => NetworkCell(row, "Name") == "developer-private-fetch"),
                "The private inspector did not capture its own request.");
            Check(privateList.Items.Cast<object>().All(row => NetworkCell(row, "Name") != "developer-next-document"),
                "The private Network view cannot see the regular page's request.");

            window.Select(regular, focus: false);
            Check(page.Inspector == inspector && list.Items.Cast<object>().All(row => NetworkCell(row, "Name") != "developer-private-fetch"),
                "Returning to the regular tab keeps its own Network inspector without private traffic.");
            inspector.ShowTool(InspectorTool.Console);
            KeyDown(prompt, Key.Up);
            Check(prompt.Text == activationOn &&
                !ConsoleText(console).Contains("fixture-private-command"),
                "The regular console cannot recall or show private commands.");
            window.Select(secret, focus: false);
            Check(window.CloseWebInspector() && !secretPage.WebInspectorOpen, "Closing detaches the private inspector.");
            var reopened = Dock(secretPage, InspectorTool.Console);
            reopened.TryInspectorKey(Key.F1, ModifierKeys.None);
            await Idle(window, token);
            Check(Element<ComboBox>(reopened, "WebInspectorShortcutPreset").SelectedIndex == 0,
                "Closing the private inspector drops its temporary shortcut preset.");
            var reopenedWheelMode = await OpenFlameChartPreferences(reopened, window, token);
            Check(reopenedWheelMode.SelectedIndex == priorWheelMode,
                "Reopening an inspector on the private page loads the saved wheel mode.");
            reopened.TryInspectorKey(Key.Escape, ModifierKeys.None);
            var reopenedPrompt = Element<TextBox>(reopened, "WebInspectorPrompt");
            KeyDown(reopenedPrompt, Key.Up);
            Check(reopenedPrompt.Text == "", "Reopening starts with empty private command history.");
            reopened.ShowTool(InspectorTool.Network);
            Check(Element<ListView>(reopened, "WebInspectorNetworkRequests").Items.Count == 0,
                "Reopening starts with an empty private Network log.");
            var reopenedList = Element<ListView>(reopened, "WebInspectorNetworkRequests");
            var reopenedQuery = Element<TextBox>(reopened, "WebInspectorNetworkFilter");
            await secretPage.Execute("fetch('/developer-fresh-cache').then(r=>r.text()).then(()=>window.cacheWarmed=true); void 0");
            await Until(() => reopenedList.Items.Cast<object>().Any(row => NetworkCell(row, "Name") == "developer-fresh-cache"),
                "The cacheable fixture did not load.");
            for (var i = 0; i < 100 && await secretPage.Execute("window.cacheWarmed") != "true"; i++)
                await Task.Delay(20, token);
            Check(await secretPage.Execute("window.cacheWarmed") == "true", "The cacheable response completed.");
            Check(reopened.TryInspectorKey(Key.F1, ModifierKeys.None), "F1 opens cache preferences.");
            await ShowInspectorPreferences(reopened, window, token);
            var disableCache = SetInspectorPreference(reopened, "DisableCache", true);
            await Until(() => disableCache.IsEnabled && disableCache.IsChecked == true,
                "The controller did not disable caching.");
            Check(reopened.TryInspectorKey(Key.Escape, ModifierKeys.None), "Closing Preferences keeps DevTools open.");
            await secretPage.Execute("fetch('/developer-fresh-cache').then(r=>r.text()); void 0");
            reopenedQuery.Text = "developer-fresh-cache -is:from-cache -is:running";
            await Until(() => reopenedList.Items.Count == 2, "Disabling cache bypasses the existing cached response.");
            Check(window.CloseWebInspector(), "Close DevTools with the cache preference enabled.");
            var afterCache = Dock(secretPage, InspectorTool.Network);
            var afterCacheQuery = Element<TextBox>(afterCache, "WebInspectorNetworkFilter");
            var afterCacheList = Element<ListView>(afterCache, "WebInspectorNetworkRequests");
            await secretPage.Execute("""
                (async () => {
                    for (let attempt = 0; attempt < 2; attempt++)
                        await (await fetch('/developer-fresh-cache')).text();
                })(); void 0;
                """);
            afterCacheQuery.Text = "developer-fresh-cache is:from-cache";
            await Until(() => afterCacheList.Items.Count > 0, "Closing DevTools restores caching on the page.");
            await ExerciseConditionHeaders();

            async Task OpenConditions(InspectorView view)
            {
                Check(view.TryInspectorKey(Key.Escape, ModifierKeys.None), "Open Network drawer.");
                await Idle(window, token);
                Element<Button>(view, "WebInspectorConditions").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await Idle(window, token);
            }

            async Task ConfigureNetwork(InspectorView view, string title)
            {
                var requests = Element<ListView>(view, "WebInspectorNetworkRequests");
                var grid = (GridView)requests.View;
                var choices = grid.ColumnHeaderContextMenu;
                choices.RaiseEvent(new RoutedEventArgs(ContextMenu.OpenedEvent));
                void ToggleColumn(string group, string column, bool selected)
                {
                    var submenu = choices.Items.OfType<MenuItem>().Single(item => Equals(item.Header, group));
                    var choice = submenu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, column));
                    choice.IsChecked = selected;
                    choice.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                }
                ToggleColumn("Columns", "Status", false);
                ToggleColumn("Columns", "Domain", true);
                ToggleColumn("Request headers", "user-agent", true);
                requests.UpdateLayout();
                var name = grid.Columns.Single(column => Equals(((GridViewColumnHeader)column.Header).Content, "Name"));
                name.Width = 177;
                var grip = VisualChildren((GridViewColumnHeader)name.Header).OfType<Thumb>()
                    .Single(thumb => thumb.TemplatedParent == name.Header);
                grip.RaiseEvent(new DragCompletedEventArgs(45, 0, false) { RoutedEvent = Thumb.DragCompletedEvent });
                var picker = Element<ComboBox>(view, "WebInspectorNetworkPreset");
                var editor = Element<Expander>(view, "WebInspectorCustomProfiles");
                editor.IsExpanded = true;
                editor.UpdateLayout();
                Element<TextBox>(view, "WebInspectorProfileName").Text = title;
                Element<TextBox>(view, "WebInspectorProfileLatency").Text = "25";
                Element<Button>(view, "WebInspectorProfileAdd").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await Until(() => picker.IsEnabled && picker.SelectedItem is InspectorNetworkPreset item && item.Label == title,
                    "Custom profile did not apply.");
            }

            async Task CheckNetworkPreferences(InspectorView view, bool persisted)
            {
                await Idle(window, token);
                var grid = (GridView)Element<ListView>(view, "WebInspectorNetworkRequests").View;
                var names = grid.Columns.ToDictionary(column => (string)((GridViewColumnHeader)column.Header).Content);
                Check(names.ContainsKey("Domain") == persisted && names.ContainsKey("user-agent") == persisted &&
                    names.ContainsKey("Status") != persisted && names["Name"].Width == (persisted ? 177 : 132),
                    "Reopening should restore only saved column choices and widths.");
                await OpenConditions(view);
                var picker = Element<ComboBox>(view, "WebInspectorNetworkPreset");
                Check(picker.SelectedValue as string == "unrestricted" &&
                    picker.Items.Cast<InspectorNetworkPreset>().Any(item => item.Label == "Saved test") == persisted &&
                    !picker.Items.Cast<InspectorNetworkPreset>().Any(item => item.Label == "Private test"),
                    "Only regular profiles survive close. Reopening must never reactivate throttling.");
            }

            async Task ExerciseConditionHeaders()
            {
                async Task<(string Agent, string Encoding, string Images)> Headers(TabPage target)
                {
                    var result = await InspectorProtocol.Call(target.Core!, "Runtime.evaluate", new
                    {
                        expression = """
                            (async () => {
                                await new Promise(resolve => {
                                    const image = new Image();
                                    image.onload = image.onerror = resolve;
                                    image.src = '/developer-image-probe?' + Math.random();
                                });
                                return (await fetch('/developer-client-headers', {cache:'no-store'})).json();
                            })()
                            """,
                        awaitPromise = true, returnByValue = true
                    }).WaitAsync(TimeSpan.FromSeconds(5), token);
                    var values = result.GetProperty("result").GetProperty("value");
                    return (values[0].GetString()!, values[1].GetString()!, values[2].GetString()!);
                }

                var before = await Headers(secretPage);
                var regularAgent = await page.Execute("navigator.userAgent");
                await OpenConditions(afterCache);
                var agents = Element<ComboBox>(afterCache, "WebInspectorUserAgent");
                agents.SelectedItem = "Firefox — Windows";
                await Until(() => agents.IsEnabled, "User agent selection did not finish.");
                Check((await Headers(secretPage)).Agent.Contains("Firefox/132.0"), "The server receives the preset user agent.");
                agents.SelectedItem = "Custom…";
                var field = Element<TextBox>(afterCache, "WebInspectorUserAgentText");
                field.Text = "Invalid\u0001Agent";
                Element<Button>(afterCache, "WebInspectorUserAgentApply").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check(afterCache.NetworkUserAgentOverride?.Contains("Firefox/132.0") == true,
                    "Invalid header characters must leave the existing agent in place.");
                field.Text = "SearchTestBrowser/4.2";
                Element<Button>(afterCache, "WebInspectorUserAgentApply").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await Until(() => agents.IsEnabled, "Custom user agent application did not finish.");

                async Task Toggle(string key, bool value)
                {
                    var box = Element<CheckBox>(afterCache, "WebInspector" + key);
                    box.IsChecked = value;
                    box.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
                    await Until(() => box.IsEnabled && box.IsChecked == value, $"Network setting {key} did not apply.");
                }
                await Toggle("DefaultEncodings", false);
                foreach (var name in new[] { "deflate", "br", "zstd" }) await Toggle("Encoding" + name, false);
                await Toggle("DisableImagewebp", true);
                var custom = await Headers(secretPage);
                Check(custom.Agent == field.Text && await secretPage.Execute("navigator.userAgent") == JsonSerializer.Serialize(field.Text) &&
                    await page.Execute("navigator.userAgent") == regularAgent, "User agent overrides are local to the inspected tab.");
                Check(custom.Encoding == "gzip", $"Expected a gzip-only request, received {custom.Encoding}.");
                Check(before.Images.Contains("image/webp") && !custom.Images.Contains("image/webp"),
                    "Disabling WebP changes the image request's Accept header.");
                await Toggle("Encodinggzip", false);
                Check((await Headers(secretPage)).Encoding == "identity", "Empty encodings request uncompressed content.");
                await Toggle("ConditionsDisableCache", true);
                var previousLayout = prefs.InspectorNetworkColumns;
                var previousProfiles = prefs.InspectorThrottleProfiles;
                await ConfigureNetwork(afterCache, "Private test");
                Check(previousLayout == prefs.InspectorNetworkColumns && previousProfiles == prefs.InspectorThrottleProfiles,
                    "Private layout and profile changes must stay out of regular settings.");
                Check(window.CloseWebInspector(), "Close DevTools with network overrides active.");
                await CheckNetworkPreferences(Dock(secretPage, InspectorTool.Network), persisted: false);
                Check(await Headers(secretPage) == before, "Closing the inspector restores the agent, encodings and image types.");

                window.Select(regular, focus: false);
                await Idle(window, token);
                Check(window.CloseWebInspector(), "Close the regular inspector before the settings test.");
                var active = Dock(page, InspectorTool.Network);
                await Idle(window, token);
                await OpenConditions(active);
                await ConfigureNetwork(active, "Saved test");
                var restored = JsonSerializer.Deserialize<Preferences>(JsonSerializer.Serialize(prefs))!;
                Check(window.CloseWebInspector(), "Close with an active regular profile.");
                prefs.InspectorNetworkColumns = restored.InspectorNetworkColumns;
                prefs.InspectorThrottleProfiles = restored.InspectorThrottleProfiles;
                active = Dock(page, InspectorTool.Network);
                await CheckNetworkPreferences(active, persisted: true);

                prefs.DeveloperToolsLite = true;
                var userAgents = Element<ComboBox>(active, "WebInspectorUserAgent");
                userAgents.SelectedItem = "Firefox — Windows";
                window.ToggleDeviceToolbar();
                await Idle(window, token);
                var session = page.DeveloperLite!;
                VisualChildren(session.Toolbar!).OfType<ComboBox>().Single(box =>
                    AutomationProperties.GetAutomationId(box) == "DevicePreset").SelectedItem = "iPhone 16";
                await session.PreviewIdle.WaitAsync(token);
                await Until(() => userAgents.IsEnabled, "The agent override did not finish.");
                Check((await Headers(page)).Agent.Contains("Firefox/132.0"), "Explicit agent overrides take priority over device changes.");
                userAgents.SelectedIndex = 0;
                await Until(() => userAgents.IsEnabled, "Restoring the device agent did not finish.");
                Check((await Headers(page)).Agent.Contains("iPhone"), "Removing an override restores the active device agent.");
                userAgents.SelectedItem = "Firefox — Windows";
                Check(window.CloseWebInspector(), "Close during a competing user agent update.");
                Dock(page, InspectorTool.Network);
                await session.PreviewIdle.WaitAsync(token);
                await Idle(window, token);
                Check(await page.Execute("navigator.userAgent") == regularAgent,
                    "Closing with both overrides in flight restores the browser agent.");
            }

            InspectorView Dock(TabPage target, InspectorTool tool)
            {
                Check(window.CanInspectPage(target), "The inspector target is the selected loopback page.");
                var view = target.OpenWebInspector() ?? throw new InvalidOperationException("Web Inspector did not open.");
                window.ArrangeWebInspector();
                view.ShowTool(tool);
                return view;
            }

            string NetworkCell(object row, string name)
            {
                var column = ((GridView)list.View).Columns.Single(entry => Equals(((GridViewColumnHeader)entry.Header).Content, name));
                var cell = new TextBlock { DataContext = row };
                cell.SetBinding(TextBlock.TextProperty, (BindingBase)column.DisplayMemberBinding);
                return cell.Text;
            }
        }
        finally
        {
            window.Close();
            (prefs.InspectorThrottleProfiles, prefs.InspectorNetworkColumns, prefs.DeveloperToolsLite) = savedNetwork;
            (prefs.EnableDeveloperTools, prefs.Welcomed, prefs.PrivateTabsInSeparateWindow) = saved;
            lifetime.Cancel();
            await server;
        }

        async Task Until(Func<bool> done, string reason)
        {
            for (var attempt = 0; attempt < 160; attempt++)
            {
                if (done()) return;
                await Task.Delay(25, token);
            }
            throw new InvalidOperationException(reason);
        }

        static T Element<T>(InspectorView view, string id) where T : FrameworkElement => VisualChildren(view).OfType<T>()
            .Single(element => AutomationProperties.GetAutomationId(element) == id);

        static void Click(InspectorView view, string name) => VisualChildren(view).OfType<Button>()
            .Single(button => AutomationProperties.GetName(button) == name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

        void Submit(TextBox field, string expression)
        {
            field.Text = expression;
            KeyDown(field, Key.Enter);
        }

        void KeyDown(Control field, Key key) => field.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice,
            PresentationSource.FromVisual(window)!, Environment.TickCount, key) { RoutedEvent = Keyboard.PreviewKeyDownEvent });
    }

    private static async Task ServeDeveloperNetwork(TcpListener listener, Task releaseSlow, CancellationToken token)
    {
        var connections = new List<Task>();
        var imageAccept = "";
        try
        {
            while (!token.IsCancellationRequested)
            {
                var client = await listener.AcceptTcpClientAsync(token).ConfigureAwait(false);
                connections.Add(Respond(client));
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally { await Task.WhenAll(connections).ConfigureAwait(false); }

        async Task Respond(TcpClient client)
        {
            using (client)
            using (var stream = client.GetStream())
            using (var reader = new StreamReader(stream, Encoding.ASCII))
            {
                try
                {
                    var request = await reader.ReadLineAsync(token).ConfigureAwait(false);
                    if (request?.Split(' ') is not [_, var path, _]) return;
                    var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    while (await reader.ReadLineAsync(token).ConfigureAwait(false) is { Length: > 0 } line)
                    {
                        var colon = line.IndexOf(':');
                        if (colon > 0) headers[line[..colon]] = line[(colon + 1)..].Trim();
                    }
                    var payload = "";
                    if (headers.TryGetValue("Content-Length", out var length) && int.TryParse(length, out var bytes) && bytes is > 0 and <= 4096)
                    {
                        var buffer = new char[bytes];
                        var count = await reader.ReadBlockAsync(buffer, token).ConfigureAwait(false);
                        payload = new string(buffer, 0, count);
                    }
                    if (path == "/developer-failed") return;
                    if (path.StartsWith("/developer-image-probe?", StringComparison.Ordinal))
                        Volatile.Write(ref imageAccept, headers.GetValueOrDefault("Accept", ""));
                    if (path == "/developer-events")
                    {
                        var data = "retry: 60000\nid: event-27\nevent: fixture-ready\ndata: fixture-data\n\n";
                        await stream.WriteAsync(Encoding.UTF8.GetBytes("HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\n" +
                            $"Cache-Control: no-store\r\nContent-Length: {data.Length}\r\nConnection: close\r\n\r\n{data}"), token).ConfigureAwait(false);
                        return;
                    }
                    if (path == "/developer-socket" && headers.TryGetValue("Sec-WebSocket-Key", out var key))
                    {
                        // RFC 6455 specifies SHA-1 over the client nonce and the protocol GUID.
                        var accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
                        await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 101 Switching Protocols\r\n" +
                            $"Connection: Upgrade\r\nUpgrade: websocket\r\nSec-WebSocket-Accept: {accept}\r\n\r\n"), token).ConfigureAwait(false);
                        using var socket = WebSocket.CreateFromStream(stream, isServer: true, subProtocol: null, Timeout.InfiniteTimeSpan);
                        var payloadBuffer = new byte[128];
                        await socket.ReceiveAsync(payloadBuffer.AsMemory(), token).ConfigureAwait(false);
                        await socket.SendAsync("{\"message\":\"fixture-server\"}"u8.ToArray().AsMemory(),
                            WebSocketMessageType.Text, true, token).ConfigureAwait(false);
                        await socket.SendAsync(new byte[] { 0, 255, 65 }.AsMemory(), WebSocketMessageType.Binary, true, token).ConfigureAwait(false);
                        if ((await socket.ReceiveAsync(payloadBuffer.AsMemory(), token).ConfigureAwait(false)).MessageType == WebSocketMessageType.Text)
                            await socket.SendAsync("resumed"u8.ToArray().AsMemory(), WebSocketMessageType.Text, true, token).ConfigureAwait(false);
                        await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "", token).ConfigureAwait(false);
                        return;
                    }
                    if (path == "/developer-binary")
                    {
                        await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Type: application/octet-stream\r\nContent-Length: 3\r\nConnection: close\r\n\r\n"u8.ToArray(), token).ConfigureAwait(false);
                        await stream.WriteAsync(new byte[] { 0, 255, 65 }, token).ConfigureAwait(false);
                        return;
                    }
                    if (path == "/developer-slow") await releaseSlow.WaitAsync(token).ConfigureAwait(false);

                    var (status, extra) = path switch
                    {
                        "/developer-slow" => ("200 OK", "Server-Timing: fixture;dur=2.5\r\n"),
                        "/developer-redirect" => ("302 Found", "Location: /developer-final\r\nX-Hop: redirect\r\n"),
                        "/developer-final" => ("200 OK", "X-Hop: final\r\nSet-Cookie: devtools=fixture-cookie; Path=/; HttpOnly\r\n"),
                        "/developer-post" => (payload == "fixture-post-body" ? "201 Created" : "400 Bad Request", ""),
                        "/developer-cache" when headers.ContainsKey("If-None-Match") => ("304 Not Modified", "X-Revalidated: yes\r\n"),
                        "/developer-document-redirect" => ("302 Found", "Location: /developer-next-document\r\n"),
                        _ => ("200 OK", "")
                    };
                    var body = status.StartsWith("304", StringComparison.Ordinal) ? "" : "<!doctype html><title>Developer Tools fixture</title>";
                    if (path == "/developer-client-headers")
                        body = JsonSerializer.Serialize(new[] { headers.GetValueOrDefault("User-Agent", ""),
                            headers.GetValueOrDefault("Accept-Encoding", ""), Volatile.Read(ref imageAccept) });
                    if (path == "/developer-code.js") body = "function fixture(){return 123;}";
                    if (path == "/developer-start") body += """
                        <script>
                        async function postExamples() {
                            const post = async (path, body) => (await fetch(path, {method: 'POST', body})).text();
                            await post('/developer-urlencoded?key=one+two&key=%26',
                                new URLSearchParams([['word','first last'], ['word','+']]));
                            const form = new FormData();
                            form.append('alpha', 'before'); form.append('alpha', 'after');
                            await post('/developer-multipart', form);
                            form.append('upload', new Blob(['fixture-file-data'], {type:'text/plain'}), 'sample.txt');
                            await post('/developer-upload', form);
                            await post('/developer-request-json', JSON.stringify({data: {hello: 1}}));
                        }
                        </script>
                        """;
                    if (path == "/developer-json") body = System.Text.Json.JsonSerializer.Serialize(new
                    {
                        data = new object[] { true, 42, "one\ntwo" },
                        values = Enumerable.Range(0, 400).ToDictionary(index => "key" + index, index => index)
                    });
                    var mime = path switch
                    {
                        "/developer-json" or "/developer-client-headers" => "application/json",
                        "/developer-code.js" => "text/javascript", _ => "text/html"
                    };
                    var cache = path switch
                    {
                        "/developer-cache" => "Cache-Control: no-cache\r\nETag: \"fixture\"\r\n",
                        "/developer-fresh-cache" => "Cache-Control: max-age=600\r\n",
                        _ => "Cache-Control: no-store\r\n"
                    };
                    await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nConnection: close\r\n" +
                        $"Content-Type: {mime}; charset=utf-8\r\nContent-Length: {body.Length}\r\n{cache}{extra}\r\n{body}"), token)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { }
                catch (WebSocketException) { } // The test window may close before the peer sends a close frame.
                catch (IOException) { } // WebView2 may preconnect or cancel its fetch during navigation.
            }
        }
    }
}
