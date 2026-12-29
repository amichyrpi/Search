using System.Text.Json;

namespace Search.Core;

public sealed partial class Preferences
{
    [System.Text.Json.Serialization.JsonPropertyName("inspector.watches")]
    public string[] InspectorWatches { get; set; } = [];

    [System.Text.Json.Serialization.JsonPropertyName("inspector.application.urlDecoded")]
    public bool DeveloperStorageShowURLDecoded { get; set; }
}

/// One inspector session. Keep URL breakpoints across reloads, but never reuse a
/// script id, call frame or scope handle from a previous document.
public sealed class DeveloperDebugger
{
    public sealed record Location(string Url, int Line, int? Column = null);
    public sealed record Scope(string Name, string ObjectId)
    {
        public override string ToString() => Name;
    }

    public sealed record Frame(string Id, string Function, Location Location, int Column, IReadOnlyList<Scope> Scopes)
    {
        public override string ToString() => $"{Function}  {Location.Url[(Location.Url.LastIndexOf('/') + 1)..]}:{Location.Line}:{Column}";
    }

    private readonly Dictionary<string, string> scripts = [];
    private sealed record Breakpoint(string Id, string Condition);
    private readonly Dictionary<Location, Breakpoint> breakpoints = [];
    private readonly HashSet<Location> changing = [];
    public IReadOnlyCollection<Location> Breakpoints => breakpoints.Keys;
    public IReadOnlyList<Frame> Frames { get; private set; } = [];
    public string? PauseReason { get; private set; }

    public void ScriptParsed(JsonElement message)
    {
        if (message.Text("scriptId") is { } id && message.Text("url") is { Length: > 0 } url)
            scripts[id] = url;
    }

    public void ResetDocument()
    {
        scripts.Clear();
        Resumed();
    }

    public void Resumed()
    {
        PauseReason = null;
        Frames = [];
    }

    public void Paused(JsonElement message)
    {
        var frames = new List<Frame>();
        if (message.Field("callFrames") is { ValueKind: JsonValueKind.Array } stack)
            foreach (var frame in stack.EnumerateArray())
            {
                var location = frame.Field("location");
                if (frame.Text("callFrameId") is not { } id || location.Integer("lineNumber") is not int line) continue;
                var url = frame.Text("url");
                if (string.IsNullOrEmpty(url))
                    url = scripts.GetValueOrDefault(location.Text("scriptId") ?? "") ?? "";
                var scopes = new List<Scope>();
                if (frame.Field("scopeChain") is { ValueKind: JsonValueKind.Array } chain)
                    foreach (var scope in chain.EnumerateArray())
                    {
                        if (scope.Field("object").Text("objectId") is not { } handle) continue;
                        var type = scope.Text("type") ?? "scope";
                        scopes.Add(new Scope(scope.Text("name") is { Length: > 0 } name ? $"{type} ({name})" : type, handle));
                    }
                // CDP uses zero-based coordinates, the editor and breakpoint list use one-based coordinates.
                frames.Add(new Frame(id, frame.Text("functionName") is { Length: > 0 } function ? function : "(anonymous)",
                    new Location(url, line + 1), (location.Integer("columnNumber") ?? 0) + 1, scopes));
            }
        Frames = frames;
        PauseReason = message.Field("hitBreakpoints") is { ValueKind: JsonValueKind.Array } hits && hits.GetArrayLength() > 0
            ? "Paused on breakpoint"
            : message.Text("reason") switch
            {
                "exception" => "Paused on exception",
                "promiseRejection" => "Paused on promise rejection",
                "step" => "Paused after step",
                "XHR" => "Paused on XHR/fetch",
                "DOM" => message.Field("data").Text("type") switch
                {
                    "subtree-modified" => "Paused on subtree modification",
                    "attribute-modified" => "Paused on attribute modification",
                    "node-removed" => "Paused on node removal",
                    _ => "Paused on DOM breakpoint"
                },
                _ => "Paused"
            };
    }

    public string? ConditionAt(Location location) => breakpoints.GetValueOrDefault(location)?.Condition;

    public Task ToggleBreakpoint(Location location, Func<string, object, Task<JsonElement>> send) =>
        SetBreakpoint(location, breakpoints.ContainsKey(location) ? null : "", send);

    /// Null removes a breakpoint. An empty condition installs an unconditional one.
    public async Task SetBreakpoint(Location location, string? condition, Func<string, object, Task<JsonElement>> send)
    {
        if (location.Line <= 0 || location.Url.Length == 0 || !changing.Add(location)) return;
        try
        {
            condition = condition?.Trim();
            if (condition == ConditionAt(location)) return;
            if (breakpoints.TryGetValue(location, out var existing))
            {
                await send("Debugger.removeBreakpoint", new { breakpointId = existing.Id });
                breakpoints.Remove(location);
            }
            if (condition is null) return;
            try { await Install(condition); }
            catch when (existing is not null)
            {
                // CDP cannot update a condition in place. Restore the original
                // breakpoint if the replacement was refused.
                await Install(existing.Condition);
                throw;
            }
        }
        finally { changing.Remove(location); }

        async Task Install(string expression)
        {
            var result = await send("Debugger.setBreakpointByUrl", new { url = location.Url,
                lineNumber = location.Line - 1, columnNumber = location.Column ?? 0, condition = expression });
            var id = result.Text("breakpointId") ?? throw new JsonException("Missing breakpoint ID.");
            breakpoints[location] = new Breakpoint(id, expression);
        }
    }

    public static string[] LoadWatches(Preferences prefs, bool isPrivate) => isPrivate ? [] :
        (prefs.InspectorWatches ?? []).Where(item => !string.IsNullOrWhiteSpace(item)).Take(50).ToArray();

    public static async Task<string> EvaluateWatch(string expression, string? frameId, string objectGroup,
        Func<string, object, Task<JsonElement>> send)
    {
        // Saved expressions may be evaluated again on a different document.
        // Side-effect checks prevent a refresh from mutating the inspected page.
        var result = frameId is null
            ? await send("Runtime.evaluate", new { expression, objectGroup, generatePreview = true, silent = true,
                throwOnSideEffect = true, timeout = 500 })
            : await send("Debugger.evaluateOnCallFrame", new { callFrameId = frameId, expression, objectGroup,
                generatePreview = true, silent = true, throwOnSideEffect = true, timeout = 500 });
        if (result.Field("exceptionDetails").ValueKind == JsonValueKind.Object ||
            result.Field("result") is not { ValueKind: JsonValueKind.Object } remote) return "<not available>";
        return DeveloperConsoleObjects.Describe(remote);
    }

    public static IEnumerable<string> Properties(JsonElement response)
    {
        if (response.Field("result") is not { ValueKind: JsonValueKind.Array } properties) yield break;
        foreach (var property in properties.EnumerateArray())
        {
            var value = property.Field("value");
            var description = value.ValueKind == JsonValueKind.Object ? DeveloperConsoleObjects.Describe(value) : "(accessor)";
            yield return $"{property.Text("name")} = {description}";
        }
    }
}
