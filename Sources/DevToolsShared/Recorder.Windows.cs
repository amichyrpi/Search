using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Text.Json;
using System.Windows.Automation;
using Microsoft.Web.WebView2.Core;
using Microsoft.Win32;

namespace Search.Windows;

internal sealed partial class BrowserWindow
{
    internal bool CanShowRecorder => WebInspectorTarget is { SupportsDeveloperLite: true };

    internal void ShowRecorder()
    {
        if (WebInspectorTarget is { SupportsDeveloperLite: true } target)
            OpenWebInspector(target, InspectorTool.Recorder)?.FocusTool();
    }
}

internal sealed class InspectorRecorderPane : DockPanel
{
    private readonly TabPage target;
    private readonly ObservableCollection<RecorderStep> steps = [];
    private readonly TextBox title = new() { MaxLength = 200, Margin = new(0, 3, 0, 3) };
    private readonly CheckBox values = new() { Content = "Capture eligible field values", Margin = new(0, 3, 0, 3) };
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap, Margin = new(0, 3, 0, 3) };
    private readonly ListBox list = new() { DisplayMemberPath = nameof(RecorderStep.Summary) };
    private readonly Button record, stop, play, import, export, remove;
    private RecorderCapture? capture;
    private CancellationTokenSource? playback;
    private bool ready, closed;
    private long lastInput;
    private string? lastAddress;
    private int capturedBytes;

    internal bool Recording => ready;
    internal bool Busy => capture is not null || playback is not null;
    internal IReadOnlyList<RecorderStep> Steps => steps;
    internal string Status => status.Text;
    internal event Action? Changed;

    internal InspectorRecorderPane(TabPage target)
    {
        this.target = target;
        Margin = new Thickness(6, 3, 6, 4);
        AutomationProperties.SetAutomationId(this, "InspectorRecorder");
        var actions = new WrapPanel();
        record = Action("Record", "Record", () => _ = Start());
        stop = Action("Stop", "Stop", () => Stop());
        play = Action("Replay", "Replay", () => _ = Replay());
        import = Action("Import…", "Import", PickImport);
        export = Action("Export…", "Export", PickExport);
        remove = Action("Remove step", "Remove", RemoveStep);
        DockPanel.SetDock(actions, Dock.Top);
        Children.Add(actions);
        Add(title, "Title", "Recording title");
        Add(values, "Values", "Capture eligible field values");
        values.ToolTip = "Capture typed values in eligible fields. Passwords, payment fields and pasted values are excluded.";
        var help = new TextBlock
        {
            Text = "Replay can submit forms. Review the steps before replaying or sharing a recording.",
            TextWrapping = TextWrapping.Wrap,
            Margin = new(0, 3, 0, 3)
        };
        Design.Use(help, TextBlock.ForegroundProperty, "Ink");
        Add(help, "Help", "");
        Design.Use(status, TextBlock.ForegroundProperty, "Ink");
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        Add(status, "Status", "Recording status");
        Design.Use(title, Control.BackgroundProperty, "Ground");
        Design.Use(title, Control.ForegroundProperty, "Ink");
        Design.Use(list, Control.BackgroundProperty, "Ground");
        Design.Use(list, Control.ForegroundProperty, "Ink");
        Design.Use(values, Control.ForegroundProperty, "Ink");
        list.ItemsSource = steps;
        list.SelectionChanged += (_, _) => UpdateControls();
        AutomationProperties.SetAutomationId(list, "RecorderSteps");
        AutomationProperties.SetName(list, "Recording steps");
        Children.Add(list);
        UpdateControls("Ready to record");

        Button Action(string label, string id, Action invoke)
        {
            var button = Design.Button(label, label, invoke);
            AutomationProperties.SetAutomationId(button, "Recorder" + id);
            actions.Children.Add(button);
            return button;
        }

        void Add(FrameworkElement element, string id, string label)
        {
            AutomationProperties.SetAutomationId(element, "Recorder" + id);
            if (label.Length != 0) AutomationProperties.SetName(element, label);
            DockPanel.SetDock(element, Dock.Top);
            Children.Add(element);
        }
    }

    private bool Available => !closed && target.SupportsDeveloperLite && target.CanUseInspector;

    internal void FocusSteps() => (steps.Count == 0 ? (Control)record : list).Focus();
    internal void MoveStep(bool backwards)
    {
        if (steps.Count == 0) return;
        var index = list.SelectedIndex;
        list.SelectedIndex = index < 0 ? (backwards ? steps.Count - 1 : 0)
            : (index + (backwards ? steps.Count - 1 : 1)) % steps.Count;
        list.ScrollIntoView(list.SelectedItem);
    }

    internal void UpdateControls(string? message = null)
    {
        if (message is not null && status.Text != message)
        {
            status.Text = message;
            System.Windows.Automation.Peers.UIElementAutomationPeer.FromElement(status)?
                .RaiseAutomationEvent(System.Windows.Automation.Peers.AutomationEvents.LiveRegionChanged);
        }
        var available = Available;
        var idle = available && !Busy;
        record.IsEnabled = values.IsEnabled = import.IsEnabled = title.IsEnabled = idle;
        export.IsEnabled = play.IsEnabled = idle && steps.Count > 0;
        remove.IsEnabled = idle && list.SelectedIndex >= 0;
        stop.IsEnabled = capture is not null || playback is { IsCancellationRequested: false };
        Changed?.Invoke();
    }

    private async Task Start()
    {
        if (Busy || !Available || target.Core is not { } core) return;
        var own = new RecorderCapture(core, values.IsChecked == true, Receive);
        capture = own;
        UpdateControls("Starting recording…");
        try
        {
            var measurement = await InspectorProtocol.Call(core, "Page.getLayoutMetrics");
            var viewport = measurement.GetProperty("cssLayoutViewport");
            var width = viewport.GetProperty("clientWidth").GetInt32();
            var height = viewport.GetProperty("clientHeight").GetInt32();
            if (capture != own) return;
            if (!await own.Install() || !Available || RecorderStep.Navigation(target.Source) is not { } start)
            {
                if (capture == own) Stop("Recording is unavailable on this page.");
                return;
            }
            if (capture != own) return;
            title.Text = $"Recording {DateTime.Now:g}";
            steps.Clear();
            lastInput = 0;
            lastAddress = start.Url;
            capturedBytes = 0;
            Append(RecorderStep.Viewport(width, height));
            Append(start);
            ready = true;
            UpdateControls("Recording this tab");
        }
        catch (Exception error) when (InspectorProtocol.Unavailable(error))
        {
            if (capture == own) Stop("Recording is unavailable on this page.");
        }
    }

    internal void SourceChanged(bool newDocument)
    {
        if (!target.SupportsDeveloperLite)
        {
            Stop("Recording stopped when this tab left the web page.");
            return;
        }
        if (!ready || !Available || RecorderStep.Navigation(target.Source) is not { } step) return;
        if (!newDocument && step.Url == lastAddress) return;
        lastAddress = step.Url;
        var time = Stopwatch.GetTimestamp();
        if (lastInput != 0 && Stopwatch.GetElapsedTime(lastInput, time) < TimeSpan.FromSeconds(5) &&
            steps.LastOrDefault() is { Navigates: false, Action: RecorderAction.click or RecorderAction.doubleClick
                or RecorderAction.keyDown or RecorderAction.keyUp or RecorderAction.change } previous)
        {
            ReplaceLast(previous with { Navigates = true });
        }
        else Append(step);
        lastInput = 0;
        if (newDocument) DocumentReady();
    }

    internal void DocumentReady()
    {
        if (ready && Available && capture is { } own) _ = own.Arm();
    }

    private void Receive(string payload)
    {
        if (!ready || !Available || payload.Length > 40_000) return;
        try
        {
            using var json = JsonDocument.Parse(payload, new JsonDocumentOptions { MaxDepth = 12 });
            var step = RecorderStep.Read(json.RootElement);
            if (step.Action is RecorderAction.setViewport or RecorderAction.navigate or RecorderAction.waitForElement) return;
            var time = Stopwatch.GetTimestamp();
            if (lastInput != 0 && steps.LastOrDefault() is { Navigates: false } last &&
                step.Selectors.Length > 0 && last.Selectors.Length > 0 &&
                step.Selectors[0].SequenceEqual(last.Selectors[0]) &&
                (step.Action == RecorderAction.change && last.Action == RecorderAction.change ||
                 step.Action == RecorderAction.doubleClick && last.Action == RecorderAction.click && last.Button is null &&
                 Stopwatch.GetElapsedTime(lastInput, time) < TimeSpan.FromSeconds(1)))
            {
                ReplaceLast(step);
            }
            else Append(step);
            lastInput = time;
        }
        catch (Exception error) when (error is JsonException or InvalidDataException or InvalidOperationException) { }
    }

    private void Append(RecorderStep step, bool replace = false)
    {
        var size = JsonSerializer.SerializeToUtf8Bytes(step.ToJson()).Length;
        if (replace) size -= JsonSerializer.SerializeToUtf8Bytes(steps[^1].ToJson()).Length;
        if ((!replace && steps.Count == RecorderFlow.MostSteps) || capturedBytes + size > RecorderFlow.LargestFile - 4096)
        {
            Stop("Recording stopped at its size limit.");
            return;
        }
        capturedBytes += size;
        if (replace) steps[^1] = step;
        else steps.Add(step);
    }

    private void ReplaceLast(RecorderStep step) => Append(step, replace: true);

    internal void Deactivate() => Stop("Stopped when the tab left the inspector.");

    internal void Close()
    {
        closed = true;
        Stop();
        title.Clear();
        steps.Clear();
    }

    private void Stop(string? message = null)
    {
        if (!Busy) return;
        if (capture is { } own)
        {
            capture = null;
            ready = false;
            _ = own.Close();
        }
        playback?.Cancel();
        UpdateControls(message ?? $"Stopped · {steps.Count} steps");
    }

    private async Task Replay()
    {
        if (Busy || !Available || steps.Count == 0 || target.Core is not { } core) return;
        using var run = new CancellationTokenSource();
        playback = run;
        var index = 0;
        var message = "Replay finished";
        try
        {
            using var navigation = new RecorderNavigation(core);
            await WaitFor(() => !target.Loading, "The page is still loading.", TimeSpan.FromSeconds(15), run.Token);
            for (; index < steps.Count; index++)
            {
                RequireTarget(run.Token);
                var step = steps[index];
                list.SelectedIndex = index;
                list.ScrollIntoView(step);
                UpdateControls($"Replaying {index + 1} of {steps.Count}");
                if (step.Action == RecorderAction.setViewport)
                {
                    if (target.DeveloperLite is { } device && step.Width is { } width && step.Height is { } height)
                        await device.SetRecorderViewport(width, height).WaitAsync(run.Token);
                    continue;
                }
                var before = navigation.Version;
                if (step.Action == RecorderAction.navigate)
                {
                    target.Navigate(new Uri(step.Url!));
                }
                else
                {
                    await ReplayStep(core, step, () => navigation.Version == before, run.Token);
                    if (!step.Navigates) await Task.Delay(150, run.Token);
                }
                if (step.Action == RecorderAction.navigate || step.Navigates || navigation.Version != before)
                {
                    await WaitFor(() => navigation.Version != before && !navigation.Loading && !target.Loading,
                        "The expected navigation did not finish.", TimeSpan.FromSeconds(15), run.Token);
                    if (!navigation.Succeeded) throw new InvalidDataException("Page navigation failed.");
                    if (step.Destination is { } expected && step.Action != RecorderAction.navigate &&
                        target.Source != new Uri(expected)) throw new InvalidDataException("The tab loaded a different address.");
                }
            }
        }
        catch (OperationCanceledException) { message = status.Text; }
        catch (InvalidDataException error) { message = $"Step {index + 1}: {error.Message}"; }
        catch (Exception error) when (InspectorProtocol.Unavailable(error) || error is TimeoutException)
        {
            message = $"Step {index + 1}: The page could not run this step.";
        }
        finally
        {
            playback = null;
            if (!closed) UpdateControls(message);
        }
    }

    private async Task ReplayStep(CoreWebView2 core, RecorderStep step, Func<bool> samePage, CancellationToken token)
    {
        var context = await RecorderCapture.World(core, "SearchRecorderPlayback").WaitAsync(TimeSpan.FromSeconds(5), token);
        var arguments = new[] { new { value = step.ToJson() } };
        await WaitForAsyncStep(async () =>
        {
            RequireTarget(token);
            if (!samePage()) throw new InvalidDataException("The page changed while waiting for the step.");
            var response = await InspectorProtocol.Call(core, "Runtime.callFunctionOn", new
            {
                functionDeclaration = RecorderScripts.Replay,
                executionContextId = context,
                arguments,
                returnByValue = true
            }).WaitAsync(TimeSpan.FromSeconds(5), token);
            var result = response.TryGetProperty("exceptionDetails", out _) ? null
                : response.GetProperty("result").GetProperty("value").GetString();
            return result switch
            {
                "ok" => true,
                "missing" => false,
                "blocked" => throw new InvalidDataException("This target cannot be changed or activated by Recorder."),
                _ => throw new InvalidDataException("The page could not run this step.")
            };
        }, token);
    }

    private static async Task WaitForAsyncStep(Func<Task<bool>> condition, CancellationToken token)
    {
        var start = Stopwatch.GetTimestamp();
        do
        {
            if (await condition()) return;
            await Task.Delay(100, token);
        }
        while (Stopwatch.GetElapsedTime(start) < TimeSpan.FromSeconds(5));
        throw new InvalidDataException("No element matches the step’s selectors.");
    }

    private async Task WaitFor(Func<bool> condition, string message, TimeSpan timeout, CancellationToken token)
    {
        var start = Stopwatch.GetTimestamp();
        do
        {
            RequireTarget(token);
            if (condition()) return;
            await Task.Delay(75, token);
        }
        while (Stopwatch.GetElapsedTime(start) < timeout);
        throw new InvalidDataException(message);
    }

    private void RequireTarget(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!Available) throw new InvalidDataException("The inspected tab is unavailable.");
    }

    private void RemoveStep()
    {
        if (!Busy && Available && list.SelectedIndex >= 0) steps.RemoveAt(list.SelectedIndex);
        UpdateControls();
    }

    private void PickImport()
    {
        var picker = new OpenFileDialog { Filter = "Recorder JSON|*.json", Title = "Import recording" };
        if (picker.ShowDialog(Window.GetWindow(this)) == true) ImportFile(picker.FileName);
    }

    private void PickExport()
    {
        var name = new string(title.Text.Take(80).Select(c => char.IsLetterOrDigit(c) || c is ' ' or '-' ? c : '-').ToArray()).Trim();
        var picker = new SaveFileDialog { Filter = "Recorder JSON|*.json", DefaultExt = ".json",
            Title = "Export recording", FileName = name.Length == 0 ? "Recording" : name };
        if (picker.ShowDialog(Window.GetWindow(this)) == true) ExportFile(picker.FileName);
    }

    internal bool ImportFile(string path)
    {
        if (Busy || !Available) return false;
        try
        {
            using var file = File.OpenRead(path);
            if (file.Length > RecorderFlow.LargestFile) throw new InvalidDataException("The recording exceeds 5 MB.");
            var bytes = new byte[(int)file.Length];
            file.ReadExactly(bytes);
            if (file.ReadByte() != -1) throw new InvalidDataException("The recording changed while it was being read.");
            var flow = RecorderFlow.Import(bytes);
            title.Text = flow.Title;
            steps.Clear();
            foreach (var step in flow.Steps) steps.Add(step);
            UpdateControls($"Imported · {steps.Count} steps");
            return true;
        }
        catch (InvalidDataException error) { UpdateControls(error.Message); }
        catch (JsonException) { UpdateControls("The file is not valid Recorder JSON."); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            UpdateControls("The recording could not be read.");
        }
        return false;
    }

    internal bool ExportFile(string path)
    {
        if (Busy || !Available || steps.Count == 0) return false;
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var bytes = new RecorderFlow(title.Text, steps).Export();
            File.WriteAllBytes(temporary, bytes);
            File.Move(temporary, path, overwrite: true);
            UpdateControls($"Exported · {steps.Count} steps");
            return true;
        }
        catch (InvalidDataException error) { UpdateControls(error.Message); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            UpdateControls("The recording could not be saved.");
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
        return false;
    }
}

internal sealed class RecorderCapture(CoreWebView2 core, bool values, Action<string> receive)
{
    private readonly string channel = "SearchRecorder" + Guid.NewGuid().ToString("N");
    private CoreWebView2DevToolsProtocolEventReceiver? receiver;
    private Task<bool>? installation;
    private string? script;
    private bool binding, closed;

    internal Task<bool> Install() => installation = InstallOnce();

    private async Task<bool> InstallOnce()
    {
        receiver = core.GetDevToolsProtocolEventReceiver("Runtime.bindingCalled");
        receiver.DevToolsProtocolEventReceived += Message;
        await InspectorProtocol.Call(core, "Runtime.addBinding", new { name = channel, executionContextName = channel });
        binding = true;
        if (closed) return false;
        var source = RecorderScripts.Capture(channel, values);
        var added = await InspectorProtocol.Call(core, "Page.addScriptToEvaluateOnNewDocument", new { source, worldName = channel });
        script = added.GetProperty("identifier").GetString();
        return await Arm();
    }

    internal async Task<bool> Arm()
    {
        if (closed) return false;
        try
        {
            var contextId = await World(core, channel);
            if (closed) return false;
            var value = await Evaluate(contextId, RecorderScripts.Capture(channel, values));
            return !closed && value.TryGetProperty("result", out var result) &&
                result.TryGetProperty("value", out var active) && active.ValueKind == JsonValueKind.True;
        }
        catch (Exception error) when (InspectorProtocol.Unavailable(error)) { return false; }
    }

    private void Message(object? sender, CoreWebView2DevToolsProtocolEventReceivedEventArgs args)
    {
        if (closed || args.ParameterObjectAsJson is not { Length: <= 250_000 } raw) return;
        try
        {
            using var data = JsonDocument.Parse(raw);
            var message = data.RootElement;
            if (message.GetProperty("name").GetString() == channel && message.GetProperty("payload").GetString() is { } payload)
                receive(payload);
        }
        catch (Exception error) when (InspectorProtocol.Unavailable(error)) { }
    }

    internal async Task Close()
    {
        closed = true;
        if (receiver is not null)
        {
            try { receiver.DevToolsProtocolEventReceived -= Message; }
            catch (Exception error) when (InspectorProtocol.Unavailable(error)) { }
            receiver = null;
        }
        if (installation is not null) await Ignore(async () => { await installation; });
        if (script is not null)
        {
            await Ignore(() => InspectorProtocol.Call(core, "Page.removeScriptToEvaluateOnNewDocument", new { identifier = script }));
            await Ignore(async () =>
            {
                var contextId = await World(core, channel);
                await Evaluate(contextId, $"globalThis.searchRecorderStop?.(); delete globalThis['{channel}']; true");
            });
        }
        if (binding) await Ignore(() => InspectorProtocol.Call(core, "Runtime.removeBinding", new { name = channel }));
    }

    private Task<JsonElement> Evaluate(int contextId, string expression) =>
        InspectorProtocol.Call(core, "Runtime.evaluate", new { expression, contextId, returnByValue = true });

    private static async Task Ignore(Func<Task> action)
    {
        try { await action(); }
        catch (Exception error) when (InspectorProtocol.Unavailable(error)) { }
    }

    internal static async Task<int> World(CoreWebView2 core, string name)
    {
        var tree = await InspectorProtocol.Call(core, "Page.getFrameTree");
        var frameId = tree.GetProperty("frameTree").GetProperty("frame").GetProperty("id").GetString();
        var world = await InspectorProtocol.Call(core, "Page.createIsolatedWorld", new { frameId, worldName = name });
        return world.GetProperty("executionContextId").GetInt32();
    }
}

internal sealed class RecorderNavigation : IDisposable
{
    private readonly CoreWebView2 core;
    private ulong currentId;
    internal long Version { get; private set; }
    internal bool Loading { get; private set; }
    internal bool Succeeded { get; private set; }

    internal RecorderNavigation(CoreWebView2 core)
    {
        this.core = core;
        core.NavigationStarting += Starting;
        core.NavigationCompleted += Completed;
        core.SourceChanged += Changed;
    }

    private void Starting(object? sender, CoreWebView2NavigationStartingEventArgs args)
    {
        if (args.Cancel) return;
        if (currentId != args.NavigationId) Version++;
        currentId = args.NavigationId;
        Loading = true;
    }

    private void Completed(object? sender, CoreWebView2NavigationCompletedEventArgs args)
    {
        if (currentId != args.NavigationId) return;
        Loading = false;
        Succeeded = args.IsSuccess;
    }

    private void Changed(object? sender, CoreWebView2SourceChangedEventArgs args)
    {
        if (Loading || args.IsNewDocument) return;
        Version++;
        Succeeded = true;
    }

    public void Dispose()
    {
        try { core.NavigationStarting -= Starting; }
        catch (Exception error) when (InspectorProtocol.Unavailable(error)) { }
        try { core.NavigationCompleted -= Completed; }
        catch (Exception error) when (InspectorProtocol.Unavailable(error)) { }
        try { core.SourceChanged -= Changed; }
        catch (Exception error) when (InspectorProtocol.Unavailable(error)) { }
    }
}
