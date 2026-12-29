using System.Text;
using System.Text.Json;
using System.Windows.Automation;
using System.Windows.Data;
using Microsoft.Web.WebView2.Core;

namespace Search.Windows
{
internal sealed partial class InspectorView
{
    private readonly Border applicationPane = new();

    private void BuildApplicationPane() => applicationPane.Child = new ApplicationPanel(this);

    private sealed class ApplicationPanel : DockPanel
    {
        private const string Local = "Local storage", Session = "Session storage", Workers = "Service workers",
            ResourcesSection = "Developer resources";
        private static readonly string[] Sections = [
            "Manifest", Workers, "Dedicated workers", "Storage", Local, Session, "IndexedDB", "Cookies", "Cache storage",
            "Origin private file system", "Frames", ResourcesSection
        ];

        private sealed record Entry(string Name, string Value, string Info = "", string Details = "",
            SourceFile? Source = null, bool Editable = false)
        {
            public string First => Brief(Name);
            public string Second => Brief(Value);
            public string Third => Brief(Info);
            private static string Brief(string s) =>
                (s.Length > 240 ? s[..240] + "…" : s).ReplaceLineEndings(" ");
        }

        private sealed record Snapshot(long Document, string Address, int Context, string Token, string Section);
        private readonly InspectorView owner;
        private readonly ListBox navigation = new() { ItemsSource = Sections, SelectedItem = Local };
        private readonly ListView table = new() { SelectionMode = SelectionMode.Single };
        private readonly GridView columns = new() { AllowsColumnReorder = false };
        private readonly TextBox query = new();
        private readonly TextBlock status = Design.Text("", "Muted", 12);
        private readonly TextBox preview = new()
        {
            IsReadOnly = true, IsUndoEnabled = false, TextWrapping = TextWrapping.Wrap, FontFamily = ChromeFonts.Mono,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };
        private readonly CheckBox decode = Design.Tick("Show URL-decoded", false);
        private readonly TreeView valueTree = new() { Visibility = Visibility.Collapsed };
        private readonly DockPanel previewPanel = new();
        private readonly WrapPanel commands = new();
        private readonly DockPanel editor = new() { Visibility = Visibility.Collapsed };
        private readonly TextBox key = new() { IsUndoEnabled = false };
        private readonly TextBox value = new()
        {
            IsUndoEnabled = false, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, FontFamily = ChromeFonts.Mono
        };
        private readonly List<Entry> rows = [];
        private Snapshot? snapshot;
        private Entry? editing;
        private int revision;
        private bool busy;
        private string note = "";
        private int sort = -1;
        private bool descending;

        private string Section => (string)navigation.SelectedItem;
        private Entry? Selected => table.SelectedItem as Entry;

        internal ApplicationPanel(InspectorView owner)
        {
            this.owner = owner;
            Margin = new Thickness(5, 3, 5, 3);
            var toolbar = new DockPanel();
            var reload = Design.Button("Refresh", "Refresh Application", () => _ = Reload());
            AutomationProperties.SetAutomationId(reload, "ApplicationRefresh");
            toolbar.Children.Add(reload);
            SetEntry(query, "ApplicationFilter", "Filter rows");
            query.TextChanged += (_, _) => Render();
            toolbar.Children.Add(query);
            SetDock(toolbar, Dock.Top);
            Children.Add(toolbar);

            status.Margin = new Thickness(4, 3, 4, 3);
            status.TextTrimming = TextTrimming.CharacterEllipsis;
            AutomationProperties.SetAutomationId(status, "ApplicationStatus");
            SetDock(status, Dock.Bottom);
            Children.Add(status);

            StyleList(navigation, "ApplicationSections", "Application sections");
            navigation.Padding = new Thickness(0, 0, 10, 0);
            navigation.SelectionChanged += (_, _) =>
            {
                sort = -1;
                query.Clear();
                _ = Reload();
            };
            navigation.MaxWidth = 180;
            Children.Add(SectionPicker(this, navigation));
            Children.Add(navigation);

            var content = new Grid();
            content.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            content.RowDefinitions.Add(new RowDefinition { Height = new GridLength(3, GridUnitType.Star) });
            content.RowDefinitions.Add(new RowDefinition { Height = new GridLength(2, GridUnitType.Star) });
            content.Children.Add(commands);
            StyleList(table, "ApplicationRows", "Application data");
            table.View = columns;
            table.SelectionChanged += (_, _) => ShowEntry();
            table.MouseDoubleClick += (_, _) =>
            {
                if (Selected?.Editable == true) Edit(Selected);
                else OpenInSources();
            };
            Grid.SetRow(table, 1);
            content.Children.Add(table);
            SetEntry(preview, "ApplicationPreview", "Selection details");
            SetDock(preview, Dock.Bottom);
            previewPanel.Children.Add(preview);
            StyleList(valueTree, "ApplicationValueTree", "Storage JSON value");
            previewPanel.Children.Add(valueTree);
            Grid.SetRow(previewPanel, 2);
            content.Children.Add(previewPanel);
            decode.IsChecked = owner.inspectorOwner.PrivateWindow ? false : owner.inspectorOwner.Prefs.DeveloperStorageShowURLDecoded;
            decode.Click += (_, _) =>
            {
                if (DeveloperStorageValuePreview.ShouldPersist(owner.inspectorOwner.PrivateWindow))
                {
                    owner.inspectorOwner.Prefs.DeveloperStorageShowURLDecoded = decode.IsChecked == true;
                    owner.inspectorOwner.SaveInspectorPreference();
                }
                ShowPreview();
            };

            SetEntry(key, "ApplicationKey", "Storage key");
            SetDock(key, Dock.Top);
            editor.Children.Add(key);
            StyleList(value, "ApplicationValue", "Storage value");
            value.Padding = new Thickness(5);
            editor.Children.Add(value);
            Grid.SetRow(editor, 1);
            Grid.SetRowSpan(editor, 2);
            content.Children.Add(editor);
            Children.Add(content);

            IsVisibleChanged += (_, _) => _ = Reload();
            owner.Subscribe("Page.frameNavigated", message =>
            {
                if (IsVisible && !message.GetProperty("frame").TryGetProperty("parentId", out _)) _ = Reload();
            });
            owner.Subscribe("Page.navigatedWithinDocument", message =>
            {
                if (IsVisible && snapshot?.Address != owner.inspectedCore?.Source) _ = Reload();
            });
            // The navigation event can precede WebView2's SourceChanged notification.
            owner.Subscribe("Page.domContentEventFired", message =>
            {
                if (IsVisible && (snapshot == null || !Current(snapshot))) _ = Reload();
            });
        }

        private void Message(string text) => status.ToolTip = status.Text = text;

        private void ShowEntry()
        {
            commands.Children.Clear();
            if (snapshot == null || busy) return;
            void ActionButton(string caption, Action run, bool enabled = true)
            {
                var button = Design.Button(caption, caption, run);
                button.IsEnabled = enabled;
                AutomationProperties.SetAutomationId(button, "Application" + caption.Replace(" ", ""));
                commands.Children.Add(button);
            }
            if (editor.Visibility == Visibility.Visible)
            {
                ActionButton("Save", () => _ = Mutate("save", editing));
                ActionButton("Cancel", EndEdit);
                return;
            }
            if (Section is Local or Session)
            {
                ActionButton("Add", () => Edit(null));
                ActionButton("Edit", () => Edit(Selected), Selected?.Editable == true);
                ActionButton("Delete", () => Confirm("delete"), Selected?.Editable == true);
            }
            if (Section is Local or Session or "Cookies") commands.Children.Add(decode);
            if (Section == Workers)
            {
                ActionButton("Update", () => _ = Mutate("update", Selected), Selected != null);
                ActionButton("Unregister", () => Confirm("unregister"), Selected != null);
            }
            if (Section is "Frames" or ResourcesSection)
                ActionButton("Open in Sources", OpenInSources, Selected?.Source != null);
            ShowPreview();
        }

        private void ShowPreview()
        {
            valueTree.Items.Clear();
            valueTree.Visibility = Visibility.Collapsed;
            preview.MaxHeight = double.PositiveInfinity;
            if (Selected is not { } row)
            {
                preview.Clear();
                return;
            }
            var text = row.Value.Length > 262144 ? row.Value[..262144] + "… (preview truncated)" : row.Value;
            if ((Section is Local or Session or "Cookies") && decode.IsChecked == true) text = DecodeValue(text);
            if ((Section is Local or Session or "Cookies") && DeveloperStorageValuePreview.Json(text) is { } json)
            {
                var root = owner.JsonItem(json, status);
                valueTree.Items.Add(root);
                root.IsExpanded = true;
                valueTree.Visibility = Visibility.Visible;
                preview.MaxHeight = 48;
                text = "";
            }
            preview.Text = string.Join("\n", new[] { row.Name, text, row.Info, row.Details }.Where(s => s.Length > 0));
            preview.ScrollToHome();
        }

        private void OpenInSources()
        {
            if (Selected?.Source is not { } file || snapshot is not { } current || !Current(current)) return;
            owner.ShowTool(InspectorTool.Sources);
            owner.SelectSourceItem(file);
        }

        private void Edit(Entry? row)
        {
            if (busy || snapshot == null || Section is not (Local or Session) || row is { Editable: false }) return;
            editing = row;
            key.Text = row?.Name ?? "";
            value.Text = row?.Value ?? "";
            editor.Visibility = Visibility.Visible;
            table.Visibility = previewPanel.Visibility = Visibility.Collapsed;
            query.IsEnabled = false;
            ShowEntry();
            key.Focus();
            Message($"Key and value · {Section} · {Origin(snapshot.Address)}");
        }

        private void EndEdit()
        {
            editing = null;
            editor.IsEnabled = true;
            key.Clear();
            value.Clear();
            editor.Visibility = Visibility.Collapsed;
            table.Visibility = preview.Visibility = Visibility.Visible;
            query.IsEnabled = true;
            ShowEntry();
            ShowCount();
        }

        private void Confirm(string action)
        {
            if (snapshot is not { } current || Selected is not { } row || !Current(current)) return;
            var question = action == "delete" ? $"Delete this {Section.ToLowerInvariant()} entry?" : "Unregister this service worker?";
            if (MessageBox.Show(owner.inspectorOwner, $"{question}\n\n{Origin(current.Address)}\n{row.First}", "Application",
                MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes &&
                snapshot == current && Current(current)) _ = Mutate(action, row);
        }

        private void MakeColumns()
        {
            string[] names = Section switch
            {
                Local or Session => new[] { "Key", "Value", "Size" },
                "Dedicated workers" => ["Script", "Target", "Event"],
                Workers => ["Scope", "Workers", "Controller"],
                "Cookies" => ["Name", "Value", "Domain and path"],
                "Frames" => ["Frame / type", "URL", "MIME type"],
                ResourcesSection => ["Authored URL", "Initiator", "Content"],
                "IndexedDB" => ["Database", "Version", "Stores"],
                "Origin private file system" => ["Name", "Kind", "Size"],
                _ => ["Name", "Value", "Details"]
            };
            columns.Columns.Clear();
            var paths = new[] { nameof(Entry.First), nameof(Entry.Second), nameof(Entry.Third) };
            for (var i = 0; i < names.Length; ++i)
            {
                int index = i;
                var heading = MakeColumnHeader(names[i]);
                heading.Click += (_, _) =>
                {
                    descending = sort == index && !descending;
                    sort = index;
                    Render();
                };
                columns.Columns.Add(new GridViewColumn
                {
                    Header = heading, Width = i switch { 0 => 166, 1 => 285, _ => 156 },
                    DisplayMemberBinding = new Binding(paths[i])
                });
            }
        }

        private void Render()
        {
            if (snapshot == null || busy) return;
            var selected = Selected;
            IEnumerable<Entry> filtered = rows;
            if (Section == ResourcesSection)
            {
                foreach (var term in query.Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
                {
                    bool exclude = term.Length > 1 && term[0] == '-';
                    var word = exclude ? term[1..] : term;
                    filtered = filtered.Where(row => row.Name.Contains(word, StringComparison.OrdinalIgnoreCase) != exclude);
                }
            }
            else if (query.Text.Length > 0)
                filtered = rows.Where(row => row.Name.Contains(query.Text, StringComparison.OrdinalIgnoreCase) ||
                    row.Value.Contains(query.Text, StringComparison.OrdinalIgnoreCase) ||
                    row.Info.Contains(query.Text, StringComparison.OrdinalIgnoreCase));
            string Column(Entry row) => sort switch { 0 => row.Name, 1 => row.Value, _ => row.Info };
            if (sort >= 0) filtered = descending ? filtered.OrderByDescending(Column, StringComparer.OrdinalIgnoreCase)
                : filtered.OrderBy(Column, StringComparer.OrdinalIgnoreCase);
            table.ItemsSource = filtered.ToArray();
            table.SelectedItem = selected;
            if (table.SelectedIndex < 0 && table.Items.Count > 0) table.SelectedIndex = 0;
            ShowEntry();
            ShowCount();
        }

        private void ShowCount()
        {
            if (snapshot is not { } current) return;
            Message($"{table.Items.Count:N0} of {rows.Count:N0} · {Origin(current.Address)}" +
                (note.Length > 0 ? $" · {note}" : ""));
        }

        private bool Current(Snapshot page) => IsVisible && owner.CurrentDocument(page.Document) &&
            owner.Target.CanUseInspector && owner.inspectedCore?.Source == page.Address && Section == page.Section;

        private static string Origin(string address) => Uri.TryCreate(address, UriKind.Absolute, out var url)
            ? url.GetComponents(UriComponents.SchemeAndServer, UriFormat.UriEscaped) : "";

        private async Task Reload()
        {
            var request = ++revision;
            snapshot = null;
            rows.Clear();
            note = "";
            table.ItemsSource = null;
            preview.Clear();
            EndEdit();
            Message("");
            if (!IsVisible || owner.dead || owner.inspectedCore is not { } core) return;
            busy = true;
            Message("Loading…");
            MakeColumns();
            try
            {
                var page = new Snapshot(owner.Target.InspectorDocument, core.Source, 0,
                    Guid.NewGuid().ToString("N"), Section);
                if (!Current(page)) { Message("Page unavailable. Refresh after loading."); return; }
                var address = new Uri(page.Address);
                if (Section is not ("Frames" or ResourcesSection) && address.Scheme is not ("http" or "https"))
                {
                    Message("Select an HTTP or HTTPS page for this section.");
                    return;
                }
                var result = new List<Entry>();
                string summary = "";
                switch (page.Section)
                {
                    case "Dedicated workers":
                        foreach (var (id, url) in owner.workerStarts)
                            result.Add(new(url.Length == 0 ? "Worker" : url, id, "Started"));
                        summary = "Last 100 dedicated workers started since opening the inspector or navigating";
                        break;
                    case "Frames":
                        var tree = await InspectorProtocol.Call(core, "Page.getResourceTree");
                        if (request != revision || !Current(page)) return;
                        ReadFrames(tree.GetProperty("frameTree"), result);
                        if (result.Count >= 2000) summary = "Limited to 2,000 rows";
                        break;
                    case ResourcesSection:
                        long size = 0;
                        foreach (var (file, original) in owner.authored.TakeLast(2000))
                        {
                            var bytes = original.Text == null ? 0 : Encoding.UTF8.GetByteCount(original.Text);
                            size += bytes;
                            result.Add(new(file.Url, original.Parent.Url, original.Text == null ? "No content" : Bytes(bytes),
                                Source: original.Text == null ? null : file));
                        }
                        summary = result.Count == 0 ? "Open Sources to discover authored files" :
                            $"{Bytes(size)} of authored text" + (owner.authored.Count > 2000 ? " · Last 2,000 files" : "");
                        break;
                    case "Cookies":
                        var cookies = await InspectorProtocol.Call(core, "Network.getCookies", new { urls = new[] { page.Address } });
                        ReadCookies(cookies, address, result);
                        break;
                    case "Manifest":
                        var manifest = await InspectorProtocol.Call(core, "Page.getAppManifest").WaitAsync(TimeSpan.FromSeconds(10));
                        ReadManifest(manifest, result);
                        if (result.Count == 0) summary = "No manifest found";
                        break;
                    default:
                        var frames = await InspectorProtocol.Call(core, "Page.getFrameTree");
                        if (request != revision || !Current(page)) return;
                        var frameId = frames.GetProperty("frameTree").GetProperty("frame").GetProperty("id").GetString();
                        var world = await InspectorProtocol.Call(core, "Page.createIsolatedWorld",
                            new { frameId, worldName = "Search.Application" });
                        if (request != revision || !Current(page)) return;
                        page = page with { Context = world.GetProperty("executionContextId").GetInt32() };
                        var data = await Evaluate(core, page, null);
                        if (data.TryGetProperty("error", out var error))
                        {
                            if (request == revision) Message(error.GetString()!);
                            return;
                        }
                        summary = ReadRows(data, result);
                        break;
                }
                if (request != revision || !Current(page)) return;
                snapshot = page;
                rows.AddRange(result);
                note = summary;
                busy = false;
                Render();
            }
            catch (Exception error) when (Unavailable(error))
            {
                if (request == revision) Message($"Couldn’t read {Section}. Refresh after the page loads.");
            }
        }

        private static bool Unavailable(Exception error) => InspectorProtocol.Unavailable(error) ||
            error is TimeoutException or OperationCanceledException or FormatException or OverflowException;

        private async Task Mutate(string action, Entry? row)
        {
            if (busy || snapshot is not { } page || owner.inspectedCore is not { } core) return;
            if (!Current(page)) { Message("Page changed. Refresh before editing."); return; }
            if (action == "save" && (key.Text.Length > 8192 || value.Text.Length > 262144))
            {
                Message("Use a key up to 8 KiB and a value up to 256 KiB.");
                return;
            }
            var request = revision;
            busy = true;
            editor.IsEnabled = false;
            ShowEntry();
            Message("Applying change…");
            try
            {
                var data = await Evaluate(core, page, new
                {
                    action, previous = row?.Name, expected = row?.Value, key = key.Text, value = value.Text
                });
                if (request != revision || !Current(page)) return;
                if (data.TryGetProperty("error", out var error)) Message(error.GetString()!);
                else if (data.TryGetProperty("saved", out var saved) && saved.GetBoolean()) await Reload();
                else Message("Couldn’t confirm the change. Refresh to check the current state.");
            }
            catch (Exception error) when (Unavailable(error))
            {
                if (request == revision) Message("Couldn’t confirm the change. Refresh to check the current state.");
            }
            finally
            {
                if (request == revision)
                {
                    busy = false;
                    editor.IsEnabled = true;
                    ShowEntry();
                }
            }
        }

        private static async Task<JsonElement> Evaluate(CoreWebView2 core, Snapshot page, object? change)
        {
            var args = JsonSerializer.Serialize(new
            {
                address = page.Address, token = page.Token, section = page.Section, change
            });
            var reply = await InspectorProtocol.Call(core, "Runtime.evaluate", new
            {
                contextId = page.Context, expression = $"({Collector})({args})", returnByValue = true,
                awaitPromise = true, silent = true, timeout = 5000
            }).WaitAsync(TimeSpan.FromSeconds(10));
            return reply.GetProperty("result").GetProperty("value");
        }

        private static string Field(JsonElement obj, string key) =>
            obj.TryGetProperty(key, out var field) ? field.ToString() : "";

        private static string Bytes(double bytes)
        {
            if (!double.IsFinite(bytes)) return "—";
            bytes = Math.Max(0, bytes);
            string[] units = ["B", "kB", "MB", "GB", "TB"];
            var unit = 0;
            while (bytes >= 1000 && unit < units.Length - 1) { bytes /= 1000; unit++; }
            return (unit > 0 && bytes < 100 ? bytes.ToString("N1") : bytes.ToString("N0")) + " " + units[unit];
        }

        private static string ReadRows(JsonElement data, List<Entry> result)
        {
            foreach (var row in data.GetProperty("rows").EnumerateArray())
            {
                var value = row.TryGetProperty("bytes", out var b) && b.ValueKind == JsonValueKind.Number
                    ? Bytes(b.GetDouble()) : Field(row, "value");
                var info = row.TryGetProperty("size", out var size) && size.ValueKind == JsonValueKind.Number
                    ? Bytes(size.GetDouble()) : Field(row, "info");
                result.Add(new(Field(row, "name"), value, info, Field(row, "details"),
                    Editable: row.TryGetProperty("editable", out var edit) && edit.ValueKind == JsonValueKind.True));
            }
            return Field(data, "note");
        }

        private void ReadFrames(JsonElement tree, List<Entry> result)
        {
            var files = owner.sourceFiles.ToLookup(file => (file.FrameId, file.Url));
            Walk(tree, 0);

            void Walk(JsonElement node, int depth)
            {
                if (depth >= 32 || result.Count >= 2000) return;
                var frame = node.GetProperty("frame");
                var id = Field(frame, "id");
                var url = Field(frame, "url");
                var prefix = new string(' ', depth * 3);
                var title = depth == 0 ? "top" : Field(frame, "name") is { Length: > 0 } name ? name : "iframe";
                var details = new StringBuilder();
                foreach (var (field, label) in new[] { ("securityOrigin", "Origin"), ("secureContextType", "Secure context"),
                    ("crossOriginIsolatedContextType", "Cross-origin isolation"), ("unreachableUrl", "Unreachable URL") })
                    if (Field(frame, field) is { Length: > 0 } text) details.AppendLine($"{label}  {text}");
                result.Add(new(prefix + title, url, Field(frame, "mimeType"), details.ToString(), files[(id, url)].FirstOrDefault()));
                if (node.TryGetProperty("resources", out var assets))
                {
                    foreach (var asset in assets.EnumerateArray())
                    {
                        if (result.Count >= 2000) break;
                        var address = Field(asset, "url");
                        result.Add(new(prefix + "   " + Field(asset, "type"), address, Field(asset, "mimeType"),
                            $"Frame  {url}", files[(id, address)].FirstOrDefault()));
                    }
                }
                if (node.TryGetProperty("childFrames", out var children))
                    foreach (var child in children.EnumerateArray()) Walk(child, depth + 1);
            }
        }

        private static void ReadManifest(JsonElement response, List<Entry> result)
        {
            if (Field(response, "url") is { Length: > 0 } url) result.Add(new("Manifest URL", url));
            if (response.TryGetProperty("errors", out var errors))
                foreach (var error in errors.EnumerateArray())
                    result.Add(new("Diagnostic", Field(error, "message"), $"Line {Field(error, "line")}"));
            if (Field(response, "data") is not { Length: > 0 } raw) return;
            try
            {
                using var json = JsonDocument.Parse(raw);
                if (json.RootElement.ValueKind == JsonValueKind.Object)
                {
                    foreach (var property in json.RootElement.EnumerateObject())
                        result.Add(new(property.Name, property.Value.ValueKind == JsonValueKind.String
                            ? property.Value.GetString()! : property.Value.GetRawText(), property.Value.ValueKind.ToString()));
                    return;
                }
            }
            catch (JsonException) { }
            result.Add(new("Raw manifest", raw, "Expected a JSON object"));
        }

        private static void ReadCookies(JsonElement response, Uri address, List<Entry> result)
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000d;
            foreach (var cookie in response.GetProperty("cookies").EnumerateArray())
            {
                var domain = Field(cookie, "domain");
                var path = Field(cookie, "path");
                var secure = cookie.GetProperty("secure").GetBoolean();
                var expires = cookie.GetProperty("expires").GetDouble();
                var session = cookie.GetProperty("session").GetBoolean();
                if (cookie.TryGetProperty("partitionKey", out _) ||
                    cookie.TryGetProperty("partitionKeyOpaque", out var opaque) && opaque.GetBoolean() ||
                    !session && expires <= now || secure && address.Scheme != "https" ||
                    !MatchesCookie(address, domain, path)) continue;
                var sameSite = Field(cookie, "sameSite");
                var lifetime = session ? "Session" : expires is >= 0 and < 253402300800
                    ? DateTimeOffset.FromUnixTimeSeconds((long)expires).ToString("u") : "Unknown";
                var attributes = $"Expires  {lifetime}\nSecure  {secure}\nHttpOnly  {Field(cookie, "httpOnly")}\n" +
                    $"SameSite  {(sameSite.Length == 0 ? "Unspecified" : sameSite)}";
                if (sameSite == "None" && !secure) attributes += "\nSameSite=None requires Secure.";
                result.Add(new(Field(cookie, "name"), Field(cookie, "value"), domain + path, attributes));
            }
        }

        private static bool MatchesCookie(Uri address, string domain, string path)
        {
            var host = address.IdnHost;
            if (domain.StartsWith('.'))
            {
                if (domain.Length == 1 || !(host.Equals(domain[1..], StringComparison.OrdinalIgnoreCase) ||
                    host.EndsWith(domain, StringComparison.OrdinalIgnoreCase))) return false;
            }
            else if (!host.Equals(domain, StringComparison.OrdinalIgnoreCase)) return false;
            if (path.Length == 0) path = "/";
            var request = address.AbsolutePath;
            return request == path || request.StartsWith(path, StringComparison.Ordinal) &&
                (path.EndsWith('/') || request[path.Length] == '/');
        }

        private static string DecodeValue(string text)
            => DeveloperStorageValuePreview.UrlDecoded(text);

        // Run only in the main frame's isolated world. A write reuses the context and
        // token from its read. Retire that token even when pagehide enters the BFCache.
        private const string Collector = """
            async ({address, token, section, change}) => {
                const stale = {error: "Page or entry changed. Refresh before editing."};
                const here = () => location.href === new URL(address).href &&
                    location.origin === new URL(address).origin && /^https?:$/.test(location.protocol);
                if (!here()) return stale;
                if (!change) {
                    if (typeof globalThis.__searchApplicationToken !== "string") {
                        const retire = event => {
                            if (!event.isTrusted) return;
                            delete globalThis.__searchApplicationToken;
                            removeEventListener("pagehide", retire, true);
                        };
                        addEventListener("pagehide", retire, true);
                    }
                    globalThis.__searchApplicationToken = token;
                }
                const current = () => here() && globalThis.__searchApplicationToken === token;
                if (!current()) return stale;
                const rows = [];
                let note = "";
                const encoder = new TextEncoder();
                const fits = (s, limit) => typeof s === "string" && s.length <= limit &&
                    encoder.encode(s).length <= limit && !/[\u0000\uD800-\uDFFF]/u.test(s);
                const safeKey = s => fits(s, 8192) && !/[\r\n]/.test(s);
                try {
                    switch (section) {
                    case "Local storage":
                    case "Session storage": {
                        const store = section === "Local storage" ? localStorage : sessionStorage;
                        if (change) {
                            const {action, previous, expected, key, value} = change;
                            // Compare and write without yielding. Never overwrite another key on rename.
                            if (previous !== null && (!safeKey(previous) || typeof expected !== "string" ||
                                store.getItem(previous) !== expected)) return stale;
                            if (action === "delete" && previous !== null) store.removeItem(previous);
                            else if (action === "save") {
                                if (!safeKey(key) || !fits(value, 262144))
                                    return {error: "Use a single-line key up to 8 KiB and a value up to 256 KiB without null characters."};
                                if (previous !== key && store.getItem(key) !== null)
                                    return {error: "That key already exists. Select it to edit its value."};
                                store.setItem(key, value);
                                if (previous !== null && previous !== key) store.removeItem(previous);
                            } else return stale;
                            return {saved: true};
                        }
                        let remaining = 1024 * 1024;
                        const count = store.length;
                        for (let i = 0; i < Math.min(count, 500); ++i) {
                            if (remaining <= 0) break;
                            const name = store.key(i);
                            if (name === null) continue;
                            const value = store.getItem(name);
                            if (value === null) continue;
                            const editable = safeKey(name) && fits(value, Math.min(remaining, 262144));
                            if (editable) {
                                const size = encoder.encode(value).length;
                                remaining -= size + encoder.encode(name).length;
                                rows.push({name, value, size, editable});
                            } else {
                                rows.push({name: JSON.stringify(name.slice(0, 120)), value: "Not shown",
                                    info: "Read-only", details: "Large entry, unsupported characters or snapshot size limit."});
                            }
                        }
                        if (rows.length < count) note = "Limited snapshot of " + count + " keys";
                        break;
                    }
                    case "Storage": {
                        const estimate = await navigator.storage?.estimate?.();
                        if (estimate) {
                            rows.push({name: "Usage", bytes: estimate.usage}, {name: "Quota", bytes: estimate.quota});
                            for (const [name, bytes] of Object.entries(estimate.usageDetails || {}))
                                rows.push({name, bytes, info: estimate.usage ? (100 * bytes / estimate.usage).toFixed(1) + "% of usage" : ""});
                        }
                        if (navigator.storage?.persisted)
                            rows.push({name: "Persistent", value: await navigator.storage.persisted() ? "Yes" : "No"});
                        for (const name of ["localStorage", "sessionStorage"]) {
                            try { rows.push({name, value: window[name].length + " keys"}); }
                            catch { rows.push({name, value: "Unavailable"}); }
                        }
                        break;
                    }
                    case "Service workers": {
                        if (!navigator.serviceWorker) return {error: "Service workers unavailable in this context."};
                        const registrations = await navigator.serviceWorker.getRegistrations();
                        const describe = r => ["active", "waiting", "installing"].filter(role => r[role])
                            .map(role => role + " (" + r[role].state + ")  " + r[role].scriptURL).join("\n");
                        if (change) {
                            const reg = registrations.find(r => r.scope === change.previous);
                            if (!reg || !current() || describe(reg) !== change.expected) return stale;
                            if (change.action === "update") await reg.update();
                            else if (change.action !== "unregister" || !await reg.unregister()) return stale;
                            return {saved: true};
                        }
                        for (const reg of registrations.slice(0, 500)) {
                            rows.push({name: reg.scope, value: describe(reg),
                                info: reg.active && reg.active === navigator.serviceWorker.controller ? "Controls page" : "",
                                details: "Update via cache  " + reg.updateViaCache + "\nBackground sync  " + ("sync" in reg)});
                        }
                        if (registrations.length > rows.length) note = "First 500 registrations";
                        break;
                    }
                    case "IndexedDB": {
                        const databases = await indexedDB.databases();
                        for (const db of databases.slice(0, 50)) {
                            if (!current()) return stale;
                            if (typeof db.name !== "string") continue;
                            const stores = await new Promise(resolve => {
                                // A database removed after enumeration must not be re-created.
                                const request = indexedDB.open(db.name);
                                request.onupgradeneeded = () => request.transaction.abort();
                                request.onerror = request.onblocked = () => resolve("Unavailable");
                                request.onsuccess = () => {
                                    resolve(Array.from(request.result.objectStoreNames).slice(0, 100).join(", "));
                                    request.result.close();
                                };
                            });
                            rows.push({name: db.name, value: String(db.version), info: stores});
                        }
                        note = "Up to 50 databases and 100 stores each";
                        break;
                    }
                    case "Cache storage": {
                        const names = await caches.keys();
                        for (const name of names.slice(0, 500)) rows.push({name, value: "Cache"});
                        if (names.length > rows.length) note = "First 500 caches";
                        break;
                    }
                    case "Origin private file system": {
                        const root = await navigator.storage.getDirectory();
                        for await (const [name, entry] of root.entries()) {
                            if (rows.length === 100) { note = "First 100 root entries"; break; }
                            let size;
                            if (entry.kind === "file") {
                                try { size = (await entry.getFile()).size; } catch {}
                            }
                            rows.push({name, value: entry.kind, size});
                        }
                        break;
                    }
                    default: return {error: "Section unavailable."};
                    }
                    return current() ? {rows, note} : stale;
                } catch (error) {
                    return {error: error.name === "QuotaExceededError" ? "Storage quota exceeded." :
                        section + " unavailable or access denied."};
                }
            }
            """;
    }

    private void SaveInspectorPreference() => inspectorOwner.SaveInspectorPreference();
}
}

namespace Search.Windows
{
    internal static class DeveloperStorageValuePreview
    {
        internal const int MaximumJsonCharacters = 128 * 1024;

        internal static bool ShouldPersist(bool isPrivate) => !isPrivate;

        internal static string UrlDecoded(string text)
        {
            if (!text.Contains('%')) return text;
            var bytes = Encoding.UTF8.GetBytes(text);
            var length = 0;
            for (int i = 0; i < bytes.Length; i++)
            {
                if (bytes[i] != '%') bytes[length++] = bytes[i];
                else if (i + 2 < bytes.Length && byte.TryParse(bytes.AsSpan(i + 1, 2),
                    System.Globalization.NumberStyles.AllowHexSpecifier, null, out var octet))
                {
                    bytes[length++] = octet;
                    i += 2;
                }
                else return text;
            }
            try { return new UTF8Encoding(false, true).GetString(bytes, 0, length); }
            catch (DecoderFallbackException) { return text; }
        }

        internal static DeveloperJsonRow? Json(string text) =>
            text.Length <= MaximumJsonCharacters ? DeveloperJsonRow.Parse(text, null) : null;
    }
}

namespace Search.Windows
{
    internal sealed partial class BrowserWindow
    {
        internal void SaveInspectorPreference() => app.Dirty();
    }
}
