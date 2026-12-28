using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using System.Windows.Automation;
using System.Windows.Data;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;

namespace Search.Windows;

internal sealed record InspectorConsoleEntry(string Text, DateTimeOffset Stamp, bool Network, bool Cors,
    InspectorConsoleRepeats? Repeats = null)
{
    public string Timestamp => Stamp.ToLocalTime().ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture);
    public override string ToString() => Text;
}

internal sealed class InspectorConsoleRepeats(string text, string scope) : INotifyPropertyChanged
{
    internal (string Text, string Scope) Key { get; } = (text, scope);
    internal Queue<InspectorConsoleEntry> Entries { get; } = new();
    public bool Repeated => Entries.Count > 1;
    public string Label => Entries.Count.ToString(CultureInfo.InvariantCulture);
    public event PropertyChangedEventHandler? PropertyChanged;

    internal void Update()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Repeated)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Label)));
    }
}

internal sealed partial class InspectorView
{
    private bool consoleNetworkMessages = true;
    private bool consoleCorsErrors = true;
    private bool consoleLogRequests;
    private bool consoleTimestamps;
    private bool consoleGroupSimilar = true;
    private readonly Dictionary<(string Text, string Scope), InspectorConsoleRepeats> consoleGroups = new();
    private bool consoleEagerEvaluation = true;
    private bool consoleHistoryAutocomplete = true;
    private bool consoleUserActivation = true;
    private readonly DispatcherTimer consolePreviewDelay = new(DispatcherPriority.Background)
        { Interval = TimeSpan.FromMilliseconds(150) };
    private readonly TextBlock consoleHistoryHint = new() { Visibility = Visibility.Collapsed };
    private readonly TextBlock consolePreview = new() { Visibility = Visibility.Collapsed };
    private string? consoleCompletion;
    private int consolePreviewRevision;
    private readonly Dictionary<string, (string Type, string Method, string Url)> consoleRequests = new(StringComparer.Ordinal);

    private void ChangeConsoleOptions(bool network, bool cors, bool requests, bool timestamps, bool group)
    {
        ApplyConsoleOptions(network, cors, requests, timestamps, group);
        Target.RememberInspectorPresentation(prefs =>
        {
            prefs.InspectorConsoleNetworkMessages = network;
            prefs.InspectorConsoleCorsErrors = cors;
            prefs.InspectorConsoleLogRequests = requests;
            prefs.InspectorConsoleTimestamps = timestamps;
            prefs.InspectorConsoleGroupSimilar = group;
        });
    }

    private void ApplyConsoleOptions(bool network, bool cors, bool requests, bool timestamps, bool group)
    {
        var refresh = consoleNetworkMessages != network || consoleCorsErrors != cors || consoleGroupSimilar != group;
        var style = consoleTimestamps != timestamps || consoleGroupSimilar != group;
        consoleNetworkMessages = network;
        consoleCorsErrors = cors;
        consoleLogRequests = requests;
        if (!requests) consoleRequests.Clear();
        consoleTimestamps = timestamps;
        consoleGroupSimilar = group;
        if (style) UpdateConsoleLineTemplate();
        if (refresh) visibleMessages.Refresh();
    }

    private bool ConsoleLineVisible(InspectorConsoleEntry row) =>
        (consoleNetworkMessages || !row.Network) && (consoleCorsErrors || !row.Cors) &&
        (!consoleGroupSimilar || row.Repeats is null || ReferenceEquals(row.Repeats.Entries.Peek(), row)) &&
        row.Text.Contains(ConsoleQuery, StringComparison.OrdinalIgnoreCase);

    private void UpdateConsoleLineTemplate() =>
        console.ItemTemplate = ConsoleLineTemplates[(consoleTimestamps ? 1 : 0) + (consoleGroupSimilar ? 2 : 0)];

    private static readonly DataTemplate?[] ConsoleLineTemplates =
        [null, ConsoleLineTemplate(stamp: true, repeat: false), ConsoleLineTemplate(stamp: false, repeat: true),
            ConsoleLineTemplate(stamp: true, repeat: true)];

    private static DataTemplate ConsoleLineTemplate(bool stamp, bool repeat)
    {
        var row = new FrameworkElementFactory(typeof(StackPanel));
        row.SetValue(StackPanel.OrientationProperty, Orientation.Horizontal);
        if (stamp)
        {
            var clock = new FrameworkElementFactory(typeof(TextBlock));
            clock.SetBinding(TextBlock.TextProperty, new Binding(nameof(InspectorConsoleEntry.Timestamp)));
            clock.SetValue(OpacityProperty, .68);
            clock.SetValue(MarginProperty, new Thickness(0, 0, 8, 0));
            row.AppendChild(clock);
        }
        if (repeat)
        {
            var badge = new FrameworkElementFactory(typeof(Border));
            badge.SetValue(Border.CornerRadiusProperty, new CornerRadius(8));
            badge.SetValue(Border.PaddingProperty, new Thickness(5, 0, 5, 0));
            badge.SetValue(MarginProperty, new Thickness(0, 0, 5, 0));
            badge.SetResourceReference(Border.BackgroundProperty, "Wash");
            badge.SetBinding(VisibilityProperty, new Binding("Repeats.Repeated")
                { Converter = new BooleanToVisibilityConverter(), FallbackValue = Visibility.Collapsed });
            var count = new FrameworkElementFactory(typeof(TextBlock));
            count.SetBinding(TextBlock.TextProperty, new Binding("Repeats.Label"));
            badge.AppendChild(count);
            row.AppendChild(badge);
        }
        var message = new FrameworkElementFactory(typeof(TextBlock));
        message.SetBinding(TextBlock.TextProperty, new Binding(nameof(InspectorConsoleEntry.Text)));
        row.AppendChild(message);
        return new DataTemplate { VisualTree = row };
    }

    private void AddMessage(string line, bool network = false, bool cors = false, DateTimeOffset? stamp = null,
        string? repeatScope = null)
    {
        var refresh = messages.Count >= 400 && RemoveOldConsoleMessage();
        InspectorConsoleRepeats? group = null;
        if (repeatScope is not null && line.Length <= 8192)
        {
            var key = (line, repeatScope);
            if (!consoleGroups.TryGetValue(key, out group))
                consoleGroups.Add(key, group = new InspectorConsoleRepeats(line, repeatScope));
        }
        if (line.Length > 8192) line = line[..8192] + "\u2026";
        var entry = new InspectorConsoleEntry(line, stamp ?? DateTimeOffset.UtcNow, network, cors, group);
        group?.Entries.Enqueue(entry);
        group?.Update();
        messages.Add(entry);
        if (refresh) visibleMessages.Refresh();
        if (console.IsVisible && visibleMessages.Contains(entry)) console.ScrollIntoView(entry);
    }

    private bool RemoveOldConsoleMessage()
    {
        var group = messages[0].Repeats;
        messages.RemoveAt(0);
        if (group is null) return false;
        group.Entries.Dequeue();
        if (group.Entries.Count == 0) consoleGroups.Remove(group.Key);
        group.Update();
        return consoleGroupSimilar && group.Entries.Count != 0;
    }

    private static string? ConsoleRepeatScope(string? type, JsonElement message, JsonElement args)
    {
        if (type != "log" || args.EnumerateArray().Any(arg =>
            arg.GetProperty("type").GetString() is "object" or "function")) return null;
        if (!message.TryGetProperty("stackTrace", out var stack) ||
            !stack.TryGetProperty("callFrames", out var frames) || frames.GetArrayLength() == 0) return null;
        var frame = frames[0];
        return $"{frame.GetProperty("scriptId").GetString()}:{frame.GetProperty("lineNumber").GetInt32()}";
    }

    private static DateTimeOffset? ConsoleTimestamp(JsonElement data)
    {
        if (!data.TryGetProperty("timestamp", out var stamp) || !stamp.TryGetDouble(out var milliseconds) ||
            !double.IsFinite(milliseconds) || milliseconds < 0 || milliseconds >= 253402300800000d) return null;
        return DateTimeOffset.FromUnixTimeMilliseconds((long)milliseconds);
    }

    private void ChangeConsoleEvaluation(bool eager, bool autocomplete, bool userActivation)
    {
        ApplyConsoleEvaluation(eager, autocomplete, userActivation);
        Target.RememberInspectorPresentation(prefs =>
        {
            prefs.InspectorConsoleEagerEvaluation = eager;
            prefs.InspectorConsoleHistoryAutocomplete = autocomplete;
            prefs.InspectorConsoleUserActivation = userActivation;
        });
    }

    private void ApplyConsoleEvaluation(bool eager, bool autocomplete, bool userActivation)
    {
        var changed = consoleEagerEvaluation != eager || consoleHistoryAutocomplete != autocomplete;
        consoleEagerEvaluation = eager;
        consoleHistoryAutocomplete = autocomplete;
        consoleUserActivation = userActivation;
        if (changed) UpdateConsoleAssistance();
    }

    private void BuildConsoleAssistance()
    {
        var hints = new StackPanel();
        foreach (var hint in new[] { consoleHistoryHint, consolePreview })
        {
            Design.Use(hint, TextBlock.ForegroundProperty, "Muted");
            hint.TextTrimming = TextTrimming.CharacterEllipsis;
            hint.Margin = new Thickness(7, 1, 7, 2);
            hints.Children.Add(hint);
        }
        DockPanel.SetDock(hints, Dock.Bottom);
        consolePane.Children.Add(hints);
        AutomationProperties.SetAutomationId(consoleHistoryHint, "WebInspectorConsoleHistoryHint");
        AutomationProperties.SetAutomationId(consolePreview, "WebInspectorConsoleEagerPreview");
        consoleHistoryHint.ToolTip = "Tab or Right Arrow accepts the earlier command.";
        prompt.TextChanged += (_, _) => UpdateConsoleAssistance();
        prompt.SelectionChanged += (_, _) => UpdateConsoleCompletion();
        prompt.IsVisibleChanged += (_, _) => UpdateConsoleAssistance();
        messages.CollectionChanged += (_, args) =>
        {
            if (args.Action == NotifyCollectionChangedAction.Reset) consoleGroups.Clear();
        };
        UpdateConsoleLineTemplate();
        consolePreviewDelay.Tick += (_, _) =>
        {
            consolePreviewDelay.Stop();
            _ = PreviewConsole(prompt.Text, consolePreviewRevision);
        };
    }

    private void UpdateConsoleAssistance()
    {
        UpdateConsoleCompletion();
        CancelConsolePreview();
        if (consoleEagerEvaluation && prompt.IsVisible && prompt.Text.Length is > 0 and <= 2000)
            consolePreviewDelay.Start();
    }

    private void UpdateConsoleCompletion()
    {
        consoleCompletion = consoleHistoryAutocomplete && prompt.IsVisible && prompt.SelectionLength == 0 &&
            prompt.CaretIndex == prompt.Text.Length ? history.Complete(prompt.Text) : null;
        consoleHistoryHint.Text = consoleCompletion ?? "";
        consoleHistoryHint.Visibility = consoleCompletion is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private bool AcceptConsoleHistoryCompletion()
    {
        if (consoleCompletion is not { } entry) return false;
        prompt.Text = entry;
        prompt.CaretIndex = entry.Length;
        return true;
    }

    private void CancelConsolePreview()
    {
        consolePreviewDelay.Stop();
        consolePreviewRevision++;
        consolePreview.Text = "";
        consolePreview.Visibility = Visibility.Collapsed;
    }

    private async Task PreviewConsole(string input, int revision)
    {
        if (dead || !Target.CanUseInspector || inspectedCore is not { } core) return;
        var document = Target.InspectorDocument;
        var objectGroup = "search-console-preview-" + Guid.NewGuid().ToString("N");
        try
        {
            var result = await InspectorProtocol.Call(core, "Runtime.evaluate", new
            {
                expression = DeveloperConsoleObjects.ObjectExpression(input) ?? input,
                objectGroup, throwOnSideEffect = true, silent = true, userGesture = false, timeout = 100
            });
            if (!CurrentDocument(document) || revision != consolePreviewRevision || !prompt.IsVisible ||
                result.TryGetProperty("exceptionDetails", out _)) return;
            var text = DeveloperConsoleObjects.Describe(result.GetProperty("result"));
            if (string.IsNullOrEmpty(text) || text == input.Trim()) return;
            consolePreview.Text = text.Length <= 200 ? text : text[..200] + "\u2026";
            consolePreview.Visibility = Visibility.Visible;
        }
        catch (Exception error) when (InspectorProtocol.Unavailable(error)) { }
        finally
        {
            try { await InspectorProtocol.Call(core, "Runtime.releaseObjectGroup", new { objectGroup }); }
            catch (Exception error) when (InspectorProtocol.Unavailable(error)) { }
        }
    }

    private static async Task EnableBrowserLog(CoreWebView2 core)
    {
        try { await InspectorProtocol.Call(core, "Log.enable"); }
        catch (Exception error) when (InspectorProtocol.Unavailable(error)) { }
    }

    private void ReadBrowserLog(JsonElement message)
    {
        var entry = message.GetProperty("entry");
        var source = entry.GetProperty("source").GetString();
        var level = entry.GetProperty("level").GetString();
        var messageText = entry.GetProperty("text").GetString() ?? "";
        var cors = entry.TryGetProperty("category", out var category) && category.GetString() == "cors" ||
            level == "error" && source is ("network" or "security" or "javascript") &&
            (messageText.Contains("CORS", StringComparison.Ordinal) ||
                messageText.Contains("Access-Control-Allow", StringComparison.Ordinal));
        var network = source == "network";
        if (network || cors) AddMessage($"[{level}] {messageText}", network, cors, ConsoleTimestamp(entry));
    }

    private void ReadConsoleRequest(string method, JsonElement message)
    {
        if (!consoleLogRequests || method is not ("Network.requestWillBeSent" or "Network.loadingFinished" or "Network.loadingFailed") ||
            !message.TryGetProperty("requestId", out var id) || id.GetString() is not { } key) return;
        if (method == "Network.requestWillBeSent")
        {
            if (!message.TryGetProperty("type", out var type) || type.GetString() is not ("XHR" or "Fetch") ||
                !message.TryGetProperty("request", out var request)) return;
            if (consoleRequests.Count == 400 && !consoleRequests.ContainsKey(key))
                consoleRequests.Remove(consoleRequests.Keys.First());
            consoleRequests[key] = (type.GetString()!, request.GetProperty("method").GetString() ?? "",
                request.GetProperty("url").GetString() ?? "");
        }
        else if (consoleRequests.Remove(key, out var resource) && method == "Network.loadingFinished")
            AddMessage($"[{resource.Type}] finished loading: {resource.Method} \"{resource.Url}\".", network: true);
    }
}
