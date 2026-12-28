using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Search.Core;

public sealed partial class Preferences
{
    // An open review belongs to one opt-in. Only the preference survives a restart.
    internal object? LocalAutomationSession { get; private set; }

    [JsonPropertyName("developer.localAutomation")]
    public bool EnableLocalAutomation
    {
        get => LocalAutomationSession != null;
        set => LocalAutomationSession = value ? LocalAutomationSession ?? new object() : null;
    }
}

public sealed class LocalAutomationPlan
{
    public const int MaxBytes = 16 * 1024;
    public const int MaxSteps = 40;
    public const int MaxWaitMilliseconds = 5_000;
    public const int MaxTotalWaitMilliseconds = 30_000;
    public const string Scheme = "search-test";

    public sealed record Fixture(string Name, string Url, string Title);

    private static readonly Fixture First = new("first", Scheme + "://fixtures/first", "First test page");
    private static readonly Fixture Second = new("second", Scheme + "://fixtures/second", "Second test page");

    public static Fixture? FixtureByName(string name) => name switch
    {
        "first" => First,
        "second" => Second,
        _ => null
    };

    public static Fixture? FixtureAt(string url) => url == First.Url ? First : url == Second.Url ? Second : null;

    public enum Operation { Open, AssertTitle, AssertUrl, Wait, Back, Forward, Reload, Benchmark }

    public sealed record Step(Operation Action, string Value = "", int Milliseconds = 0)
    {
        public string Description => Action switch
        {
            Operation.Open => $"Open fixture: {Value}",
            Operation.AssertTitle => $"Assert title: \"{Value}\"",
            Operation.AssertUrl => $"Assert URL: {Value}",
            Operation.Wait => $"Wait {Milliseconds} ms",
            Operation.Back => "Go back",
            Operation.Forward => "Go forward",
            Operation.Reload => "Reload fixture",
            Operation.Benchmark => LocalBenchmark.Description(Value),
            _ => throw new InvalidOperationException()
        };
    }

    public IReadOnlyList<Step> Steps { get; }

    private LocalAutomationPlan(Step[] steps) => Steps = Array.AsReadOnly(steps);

    internal static LocalAutomationPlan Benchmarks() => Parse("""
        {"steps":[
          {"op":"open","fixture":"first"},
          {"op":"benchmark","scenario":"ranking"},
          {"op":"benchmark","scenario":"typing"},
          {"op":"benchmark","scenario":"rowOrder"},
          {"op":"benchmark","scenario":"finding"}
        ]}
        """u8.ToArray());

    public static LocalAutomationPlan Parse(ReadOnlyMemory<byte> utf8)
    {
        if (utf8.Length > MaxBytes) throw new FormatException("The plan must be 16 KB or smaller.");
        if (utf8.Span.StartsWith(new byte[] { 0xEF, 0xBB, 0xBF })) utf8 = utf8[3..];

        JsonDocument document;
        try { document = JsonDocument.Parse(utf8, new JsonDocumentOptions { MaxDepth = 5 }); }
        catch (JsonException) { throw new FormatException("Choose a valid UTF-8 JSON plan."); }

        using (document)
        {
            var root = document.RootElement;
            if (!HasFields(root, 1) || !root.TryGetProperty("steps", out var steps) || steps.ValueKind != JsonValueKind.Array)
                throw new FormatException("The plan must be a JSON object containing only a steps array.");
            if (steps.GetArrayLength() is 0 or > MaxSteps)
                throw new FormatException($"The plan must have 1 to {MaxSteps} steps.");

            var parsed = new Step[steps.GetArrayLength()];
            var totalWait = 0;
            var benchmarks = new HashSet<string>(StringComparer.Ordinal);
            var index = 0;
            foreach (var item in steps.EnumerateArray())
            {
                var step = ParseStep(item, index + 1);
                if (step.Action == Operation.Benchmark && !benchmarks.Add(step.Value))
                    throw new FormatException("Each benchmark can run only once in a plan.");
                totalWait += step.Milliseconds;
                parsed[index++] = step;
            }
            if (parsed[0].Action != Operation.Open) throw new FormatException("The first step must open a fixture.");
            if (totalWait > MaxTotalWaitMilliseconds)
                throw new FormatException($"The combined wait time must be {MaxTotalWaitMilliseconds} ms or less.");
            return new LocalAutomationPlan(parsed);
        }
    }

    private static Step ParseStep(JsonElement item, int number)
    {
        var op = item.ValueKind == JsonValueKind.Object ? ReadString(item, "op") : null;
        if (HasFields(item, 1))
        {
            if (op == "back") return new Step(Operation.Back);
            if (op == "forward") return new Step(Operation.Forward);
            if (op == "reload") return new Step(Operation.Reload);
        }
        if (HasFields(item, 2))
        {
            if (op == "benchmark" && ReadString(item, "scenario") is { } scenario &&
                scenario is "ranking" or "typing" or "rowOrder" or "finding")
                return new Step(Operation.Benchmark, scenario);
            if (op == "open" && ReadString(item, "fixture") is { } fixture && FixtureByName(fixture) is not null)
                return new Step(Operation.Open, fixture);
            if (op == "assertTitle" && ReadString(item, "title") is { Length: > 0 and <= 100 } title &&
                title.All(character => character is >= ' ' and <= '~'))
                return new Step(Operation.AssertTitle, title);
            if (op == "assertUrl" && ReadString(item, "url") is { } url && FixtureAt(url) is not null)
                return new Step(Operation.AssertUrl, url);
            if (op == "wait" && item.TryGetProperty("ms", out var time) && time.ValueKind == JsonValueKind.Number &&
                time.TryGetInt32(out var ms) && ms is >= 1 and <= MaxWaitMilliseconds)
                return new Step(Operation.Wait, Milliseconds: ms);
        }
        throw new FormatException($"Step {number} is invalid. Use open, assertTitle, assertUrl, wait, back, forward, reload or benchmark with its supported fields.");
    }

    private static bool HasFields(JsonElement item, int count) =>
        item.ValueKind == JsonValueKind.Object && item.EnumerateObject().Count() == count;

    private static string? ReadString(JsonElement item, string field)
    {
        if (!item.TryGetProperty(field, out var value) || value.ValueKind != JsonValueKind.String) return null;
        try { return value.GetString(); }
        catch (InvalidOperationException) { throw new FormatException("Choose a valid UTF-8 JSON plan."); }
    }
}

// SpeedBench fixtures live entirely in memory. Their synthetic addresses are never navigated.
internal static class LocalBenchmark
{
    internal const string Phrase = "github pull requests";
    private static readonly string[] Queries =
    [
        "g", "gi", "git", "gith", "githu", "github", "github p", "github pu", "github pul", "github pull",
        "zq", "zqx", "zqxw", "issu", "issue", "issues", "isuses", "documnet", "docum", "documen"
    ];

    internal static string Description(string scenario) => scenario switch
    {
        "ranking" => "History ranking · 100 queries over 3,000 visits",
        "typing" => "Address suggestions · 20 prefixes over 60 tabs and 3,000 visits",
        "rowOrder" => "Tab order · 40 passes over 200 tabs, 10 groups and 10 pairs",
        "finding" => "Find on page · 20 prefixes in the offline fixture",
        _ => throw new ArgumentOutOfRangeException(nameof(scenario))
    };

    internal readonly record struct Result(int Samples, double MedianMs, double TotalMs)
    {
        internal static Result Summarize(double[] milliseconds)
        {
            if (milliseconds.Length == 0) return default;
            // Match SpeedBench's upper middle sample for even-length runs.
            Array.Sort(milliseconds);
            return new(milliseconds.Length, milliseconds[milliseconds.Length / 2], milliseconds.Sum());
        }
    }

    internal static Result Measure(string scenario, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (scenario == "rowOrder")
        {
            var browser = RowFixture();
            return Time(40, index =>
            {
                var shown = browser.DrawnTabs.ToArray();
                _ = browser.TabKeyOrder().Count;
                _ = browser.SwitcherTabs().Count;
                foreach (var group in browser.Space.Groups)
                    _ = shown.Count(tab => tab.GroupId == group.Id);
            });
        }

        if (scenario is not ("ranking" or "typing")) throw new ArgumentOutOfRangeException(nameof(scenario));
        var library = HistoryFixture(token);
        if (scenario == "ranking")
            return Time(5 * Queries.Length, i => library.HistorySuggestions(Queries[i % Queries.Length]));

        var tabs = Tabs(60);
        return Time(Phrase.Length, i =>
        {
            var typed = Phrase[..(i + 1)];
            _ = History.TabOffers(typed, tabs, tabs[0]).ToArray();
            _ = History.Places(library, typed, afterHistory: false).ToArray();
        });

        Result Time(int count, Action<int> sample)
        {
            var times = new double[count];
            for (var index = 0; index < count; index++)
            {
                token.ThrowIfCancellationRequested();
                var start = Stopwatch.GetTimestamp();
                sample(index);
                times[index] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            }
            return Result.Summarize(times);
        }
    }

    internal static Library HistoryFixture(CancellationToken token)
    {
        string[] words = ["github", "issues", "pull", "requests", "docs", "document", "search", "mail", "news", "maps"];
        var library = new Library();
        var now = DateTimeOffset.UtcNow;
        for (var i = 0; i < 3000; i++)
        {
            token.ThrowIfCancellationRequested();
            library.History.Add(new Visit($"{words[i % 10]} {words[i / 10 % 10]} page {i}", $"https://site{i}.example/page", now));
        }
        return library;
    }

    private static List<Tab> Tabs(int count) => Enumerable.Range(0, count)
        .Select(i => new Tab { Title = $"Tab {i}", Url = $"https://tab{i}.example/" }).ToList();

    internal static Browser RowFixture()
    {
        var tabs = Tabs(200);
        var space = new Workspace { Tabs = tabs, ActiveId = tabs[0].Id };
        for (var start = 0; start < tabs.Count; start += 20)
        {
            var group = new TabGroup();
            space.Groups.Add(group);
            for (var i = start; i < start + 15; i++) tabs[i].GroupId = group.Id;
            space.Splits.Add([tabs[start + 16].Id, tabs[start + 17].Id]);
        }
        return new Browser(new WindowSession { Spaces = [space], SpaceId = space.Id }, new Preferences());
    }
}
