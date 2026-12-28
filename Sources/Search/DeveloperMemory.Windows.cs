using System.Text;
using System.Text.Json;
using System.Windows.Automation;
using Microsoft.Web.WebView2.Core;
using Microsoft.Win32;

namespace Search.Windows;

// WebView2 returns V8's flat node table. Its schema is in the snapshot,
// so the fields can move between Chromium versions.
internal sealed record InspectorHeap(byte[] Data, InspectorHeap.Row[] Rows, long Nodes, long Bytes)
{
    internal const int Limit = 64 * 1024 * 1024;
    internal sealed record Row(string Name, string Category, long Count, long Bytes, bool Detached);

    internal static InspectorHeap Read(byte[] data)
    {
        if (data.Length > Limit) throw new InvalidDataException("A heap snapshot must fit in 64 MiB.");
        using var document = JsonDocument.Parse(data);
        var root = document.RootElement;
        var meta = root.GetProperty("snapshot").GetProperty("meta");
        var columns = meta.GetProperty("node_fields");
        if (columns.GetArrayLength() is 0 or > 64) throw new InvalidDataException("Invalid V8 node fields.");
        var fields = columns.EnumerateArray().Select(field => field.GetString()).ToArray();
        int Column(string name) => Array.IndexOf(fields, name);
        var type = Column("type");
        var name = Column("name");
        var size = Column("self_size");
        var detached = Column("detachedness");
        var nodes = root.GetProperty("nodes");
        if (type < 0 || name < 0 || size < 0 || nodes.GetArrayLength() % fields.Length != 0)
            throw new InvalidDataException("This file has no complete V8 heap node table.");
        var definitions = meta.GetProperty("node_types")[type];
        if (definitions.GetArrayLength() is 0 or > 256) throw new InvalidDataException("Invalid V8 node types.");
        var types = definitions.EnumerateArray().Select(item => item.GetString() ?? "").ToArray();
        var strings = root.GetProperty("strings");
        if (types.Any(kind => kind.Length > 100) || strings.EnumerateArray().Any(item => item.ValueKind != JsonValueKind.String))
            throw new InvalidDataException("Invalid V8 string table.");
        var names = new Dictionary<int, string>();
        var rows = new Dictionary<(string Name, string Category, bool Detached), (long Count, long Bytes)>();
        long bytes = 0, count = 0;
        var row = new long[fields.Length];
        var index = 0;
        foreach (var value in nodes.EnumerateArray())
        {
            row[index++] = value.GetInt64();
            if (index != fields.Length) continue;
            index = 0;
            if (row[type] < 0 || row[type] >= types.Length || row[name] < 0 ||
                row[name] >= strings.GetArrayLength() || row[size] < 0) throw new InvalidDataException("Invalid heap node.");
            var kind = types[row[type]];
            var label = kind;
            // String nodes contain page text. Only aggregate them by type.
            if (kind is "object" or "native" or "closure" or "regexp")
            {
                var key = (int)row[name];
                if (!names.TryGetValue(key, out label))
                {
                    if (names.Count >= 100_000) throw new InvalidDataException("Too many heap classes.");
                    var text = strings[key].GetString() ?? "";
                    label = names[key] = text.Length == 0 ? kind : text[..Math.Min(text.Length, 160)];
                }
            }
            var category = kind switch
            {
                "closure" or "code" or "regexp" => "Code",
                "string" or "sliced string" or "concatenated string" => "Strings",
                "array" => "JS arrays",
                "native" => "Native",
                "hidden" or "synthetic" => "System",
                _ when label == "Array" => "JS arrays",
                _ when label is "ArrayBuffer" or "DataView" || label.EndsWith("Array", StringComparison.Ordinal) => "Typed arrays",
                _ => "Other JS objects"
            };
            var group = (label, category, detached >= 0 && row[detached] == 2);
            var total = rows.GetValueOrDefault(group);
            bytes = checked(bytes + row[size]);
            rows[group] = (total.Count + 1, total.Bytes + row[size]);
            count++;
        }
        return new(data, rows.Select(pair => new Row(pair.Key.Name, pair.Key.Category, pair.Value.Count,
            pair.Value.Bytes, pair.Key.Detached)).OrderByDescending(item => item.Bytes).ToArray(), count, bytes);
    }

    internal IEnumerable<Row> Filter(string query, int mode)
    {
        IEnumerable<Row> entries = Rows;
        if (mode == 2) entries = entries.Where(entry => entry.Detached);
        if (mode == 1)
            entries = entries.GroupBy(entry => entry.Category).Select(group =>
                new Row(group.Key, "", group.Sum(item => item.Count), group.Sum(item => item.Bytes), false))
                .OrderByDescending(entry => entry.Bytes);
        return entries.Where(entry => entry.Name.Contains(query.Trim(), StringComparison.OrdinalIgnoreCase));
    }
}

internal sealed partial class InspectorView
{
    private readonly DockPanel memoryPane = new() { Margin = new Thickness(6) };
    private readonly ListBox heapRows = new();
    private readonly TextBox heapFilter = new();
    private readonly ComboBox heapMode = new() { ItemsSource = new[] { "Summary", "Statistics", "Detached objects" }, SelectedIndex = 0 };
    private readonly TextBlock heapStatus = Design.Text("Take a snapshot of this page or load a V8 heap snapshot.", "Muted", 12);
    private Button heapCapture = null!, heapLoad = null!, heapSave = null!;
    private InspectorHeap? heap;

    private void FocusMemory() => heapCapture.Focus();

    private void BuildMemory()
    {
        AutomationProperties.SetAutomationId(memoryPane, "WebInspectorMemory");
        StyleList(heapRows, "WebInspectorMemoryRows", "Heap snapshot classes");
        StyleList(heapMode, "WebInspectorMemoryMode", "Heap snapshot view");
        AutomationProperties.SetAutomationId(heapStatus, "WebInspectorMemoryStatus");
        SetEntry(heapFilter, "WebInspectorMemoryFilter", "Filter heap classes");
        var bar = new WrapPanel();
        Button Tool(string title, string id, Action run)
        {
            var button = Design.Button(title, title, run);
            AutomationProperties.SetAutomationId(button, "WebInspectorMemory" + id);
            button.Padding = new Thickness(6, 3, 6, 3);
            bar.Children.Add(button);
            return button;
        }
        heapCapture = Tool("Take snapshot", "Capture", () => _ = ReadMemory(false));
        heapLoad = Tool("Load…", "Load", () => _ = ReadMemory(true));
        heapSave = Tool("Save…", "Save", () => _ = SaveMemory());
        heapSave.IsEnabled = false;
        Tool("Clear", "Clear", () =>
        {
            if (!heapCapture.IsEnabled) return;
            heap = null;
            heapSave.IsEnabled = false;
            heapRows.ItemsSource = null;
            heapStatus.Text = "Snapshot cleared.";
        });
        heapFilter.Width = 155;
        bar.Children.Add(heapMode);
        bar.Children.Add(heapFilter);
        heapStatus.TextWrapping = TextWrapping.Wrap;
        heapStatus.Margin = new Thickness(3, 6, 3, 6);
        DockPanel.SetDock(bar, Dock.Top);
        DockPanel.SetDock(heapStatus, Dock.Top);
        memoryPane.Children.Add(bar);
        memoryPane.Children.Add(heapStatus);
        memoryPane.Children.Add(heapRows);
        heapFilter.TextChanged += (_, _) => RenderMemory();
        heapMode.SelectionChanged += (_, _) => RenderMemory();
    }

    private void RenderMemory()
    {
        if (heap == null) return;
        var shown = heap.Filter(heapFilter.Text, heapMode.SelectedIndex).ToArray();
        heapStatus.Text = $"{shown.Sum(item => item.Count):N0} of {heap.Nodes:N0} objects · " +
            $"{shown.Sum(item => item.Bytes):N0} bytes shallow size";
        heapRows.ItemsSource = shown.Select(row =>
            $"{row.Bytes,12:N0} B    {row.Count,8:N0} × {row.Name}" + (row.Detached ? "  (detached)" : "")).ToArray();
    }

    private const string HeapFileFilter = "Heap snapshots|*.heapsnapshot;*.json";
    private async Task SaveMemory()
    {
        if (dead || Target.Tab.Private || heap is not { } current) return;
        var dialog = new SaveFileDialog { Filter = HeapFileFilter, FileName = "Snapshot.heapsnapshot",
            Title = "Save heap snapshot (may contain sensitive page data)" };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        try { await File.WriteAllBytesAsync(dialog.FileName, current.Data); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { heapStatus.Text = "The snapshot could not be saved."; }
    }

    private async Task ReadMemory(bool fromFile)
    {
        if (dead || !heapCapture.IsEnabled || !Target.CanUseInspector) return;
        var document = Target.InspectorDocument;
        heapCapture.IsEnabled = heapLoad.IsEnabled = heapSave.IsEnabled = false;
        try
        {
            byte[] data;
            if (fromFile)
            {
                var dialog = new OpenFileDialog { Filter = HeapFileFilter };
                if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
                await using var file = File.OpenRead(dialog.FileName);
                if (file.Length > InspectorHeap.Limit) throw new InvalidDataException("A heap snapshot must fit in 64 MiB.");
                data = new byte[file.Length];
                await file.ReadExactlyAsync(data);
            }
            else
            {
                heapStatus.Text = "Taking a heap snapshot…";
                data = await CaptureHeap(document);
            }
            var result = await Task.Run(() => InspectorHeap.Read(data));
            if (dead || Target.InspectorDocument != document) { heapStatus.Text = "The page changed."; return; }
            heap = result;
            heapFilter.Clear();
            heapMode.SelectedIndex = 0;
            RenderMemory();
        }
        catch (Exception error) when (InspectorProtocol.Unavailable(error) ||
            error is InvalidDataException or IOException or UnauthorizedAccessException or TimeoutException or
                OverflowException or FormatException or IndexOutOfRangeException or KeyNotFoundException or OperationCanceledException)
        {
            heapStatus.Text = error is InvalidDataException ? error.Message : "Could not read the V8 heap snapshot.";
        }
        finally
        {
            heapCapture.IsEnabled = heapLoad.IsEnabled = true;
            heapSave.IsEnabled = heap != null && !Target.Tab.Private;
        }
    }

    private async Task<byte[]> CaptureHeap(long document)
    {
        if (inspectedCore is not { } core) throw new InvalidOperationException();
        var receiver = core.GetDevToolsProtocolEventReceiver("HeapProfiler.addHeapSnapshotChunk");
        using var output = new MemoryStream();
        var invalid = false;
        void Chunk(object? sender, CoreWebView2DevToolsProtocolEventReceivedEventArgs args)
        {
            if (dead || Target.InspectorDocument != document || invalid) return;
            try
            {
                using var message = JsonDocument.Parse(args.ParameterObjectAsJson);
                var bytes = Encoding.UTF8.GetBytes(message.RootElement.GetProperty("chunk").GetString() ?? "");
                if (output.Length + bytes.Length > InspectorHeap.Limit) invalid = true;
                else output.Write(bytes);
            }
            catch (Exception error) when (InspectorProtocol.Unavailable(error) || error is KeyNotFoundException) { invalid = true; }
        }
        receiver.DevToolsProtocolEventReceived += Chunk;
        try
        {
            await InspectorProtocol.Call(core, "HeapProfiler.takeHeapSnapshot").WaitAsync(TimeSpan.FromSeconds(60));
            if (invalid) throw new InvalidDataException("Invalid snapshot or larger than 64 MiB.");
            if (dead || Target.InspectorDocument != document) throw new OperationCanceledException();
            return output.ToArray();
        }
        finally { receiver.DevToolsProtocolEventReceived -= Chunk; }
    }
}
