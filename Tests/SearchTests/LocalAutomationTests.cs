using System.Text;
using System.Text.Json;
using Search.Core;
using Xunit;

namespace Search.Tests;

public sealed class LocalAutomationTests
{
    [Fact]
    public void OptInDefaultsOffAndRoundTrips()
    {
        Assert.False(Preferences.FreshInstall().EnableLocalAutomation);
        Assert.False(JsonSerializer.Deserialize<Preferences>("{}")!.EnableLocalAutomation);
        var saved = JsonSerializer.Serialize(new Preferences { EnableLocalAutomation = true });
        Assert.True(JsonSerializer.Deserialize<Preferences>(saved)!.EnableLocalAutomation);
        Assert.True(JsonDocument.Parse(saved).RootElement.GetProperty("developer.localAutomation").GetBoolean());
    }

    [Fact]
    public void ReenablingOrRestoringThePreferenceInvalidatesPreviousReviews()
    {
        var prefs = new Preferences { EnableLocalAutomation = true };
        var prior = prefs.LocalAutomationSession;
        Assert.NotNull(prior);
        prefs.EnableLocalAutomation = true;
        Assert.Same(prior, prefs.LocalAutomationSession);
        prefs.EnableLocalAutomation = false;
        Assert.Null(prefs.LocalAutomationSession);
        prefs.EnableLocalAutomation = true;
        Assert.NotSame(prior, prefs.LocalAutomationSession);
        var saved = JsonSerializer.Serialize(prefs);
        Assert.DoesNotContain("LocalAutomationSession", saved);
        var restored = JsonSerializer.Deserialize<Preferences>(saved)!;
        Assert.True(restored.EnableLocalAutomation);
        Assert.NotSame(prefs.LocalAutomationSession, restored.LocalAutomationSession);
    }

    [Fact]
    public void ReadsEveryAllowedStepWithExactFixtureAddresses()
    {
        var plan = Parse("""
            {"steps":[
              {"op":"open","fixture":"first"},
              {"op":"assertTitle","title":"First test page"},
              {"op":"open","fixture":"second"},
              {"op":"wait","ms":200},
              {"op":"back"},
              {"op":"assertUrl","url":"search-test://fixtures/first"},
              {"op":"forward"},
              {"op":"reload"},
              {"op":"assertUrl","url":"search-test://fixtures/second"}
            ]}
            """);
        Assert.Equal(9, plan.Steps.Count);
        Assert.Equal(LocalAutomationPlan.Operation.Reload, plan.Steps[7].Action);
        Assert.Equal(200, plan.Steps[3].Milliseconds);
        Assert.Equal(LocalAutomationPlan.Operation.Back, plan.Steps[4].Action);
        Assert.Equal(LocalAutomationPlan.FixtureByName("second"), LocalAutomationPlan.FixtureAt(plan.Steps[^1].Value));
        Assert.Single(Parse("\uFEFF{\"steps\":[{\"op\":\"open\",\"fixture\":\"first\"}]}").Steps);
    }

    [Theory]
    [InlineData("""{"op":"open","fixture":"file:///W:/private"}""")]
    [InlineData("""{"op":"open","fixture":"first","tab":"active"}""")]
    [InlineData("""{"op":"open","url":"https://example.test/"}""")]
    [InlineData("""{"op":"open","fixture":"second","fixture":"first"}""")]
    [InlineData("""{"op":"script","source":"document.title"}""")]
    [InlineData("""{"op":"assertUrl","url":"search-test://fixtures/first?token=x"}""")]
    [InlineData("""{"op":"assertUrl","url":"search-test://fixtures/first#x"}""")]
    [InlineData("""{"op":"assertTitle","title":"\uD800"}""")]
    [InlineData("""{"op":"assertTitle","title":"Test\u202e"}""")]
    [InlineData("""{"op":"wait","ms":5001}""")]
    [InlineData("""{"op":"wait","ms":0}""")]
    [InlineData("""{"op":"wait","ms":3.5}""")]
    [InlineData("""{"op":"back","target":"last"}""")]
    [InlineData("""{"op":"reload","url":"https://example.test/"}""")]
    [InlineData("""{"op":"benchmark","scenario":"script"}""")]
    [InlineData("""{"op":"benchmark","scenario":"ranking","samples":999999}""")]
    [InlineData("""{"op":"benchmark","scenario":"ranking","history":"profile"}""")]
    [InlineData("""{"op":"benchmark","scenario":"finding","query":"read"}""")]
    [InlineData("""{"op":"benchmark","scenario":"ranking","scenario":"finding"}""")]
    [InlineData("""{"op":"benchmark","scenario":"typing","output":"file:///W:/other"}""")]
    public void RejectsUnsupportedAndAmbiguousSteps(string step)
    {
        var error = Assert.Throws<FormatException>(() =>
            Parse("{\"steps\":[{\"op\":\"open\",\"fixture\":\"first\"}," + step + "]}"));
        Assert.NotEmpty(error.Message);
    }

    [Fact]
    public void RejectsPlansOutsideResourceLimitsAndSchema()
    {
        Assert.Throws<FormatException>(() => Parse("""{"steps":[{"op":"back"}]}"""));
        Assert.Throws<FormatException>(() => Parse("""{"steps":[],"steps":[]}"""));
        Assert.Throws<FormatException>(() => Parse("[" + new string(' ', LocalAutomationPlan.MaxBytes) + "]"));
        const string open = """{"op":"open","fixture":"first"}""";
        const string wait = """{"op":"wait","ms":5000}""";
        const string bench = """{"op":"benchmark","scenario":"typing"}""";
        Assert.Throws<FormatException>(() => Parse(Plan([bench])));
        Assert.Throws<FormatException>(() => Parse(Plan([open, bench, open, bench])));
        Assert.Throws<FormatException>(() => Parse(Plan(Enumerable.Repeat(open, LocalAutomationPlan.MaxSteps + 1))));
        Assert.Throws<FormatException>(() => Parse(Plan(Enumerable.Repeat(wait, 7).Prepend(open))));
        Assert.Equal(7, Parse(Plan(Enumerable.Repeat(wait, 6).Prepend(open))).Steps.Count);

        static string Plan(IEnumerable<string> steps) => "{\"steps\":[" + string.Join(",", steps) + "]}";
    }

    [Fact]
    public void BuiltInBenchmarksReviewFixedWorkloadsAndReportUpperMedian()
    {
        var steps = LocalAutomationPlan.Benchmarks().Steps;
        Assert.Equal(LocalAutomationPlan.Operation.Open, steps[0].Action);
        Assert.Equal(["ranking", "typing", "rowOrder", "finding"], steps.Skip(1).Select(step => step.Value));
        Assert.All(steps.Skip(1), step => Assert.Equal(LocalAutomationPlan.Operation.Benchmark, step.Action));
        Assert.Equal(new LocalBenchmark.Result(4, 3, 10), LocalBenchmark.Result.Summarize([4, 1, 3, 2]));
        Assert.Equal(new LocalBenchmark.Result(3, 2, 6), LocalBenchmark.Result.Summarize([1, 3, 2]));
        Assert.Equal(default, LocalBenchmark.Result.Summarize([]));
    }

    [Fact]
    public void SpeedFixturesUseTheReleaseHistoryGroupsAndSplitPairs()
    {
        var library = LocalBenchmark.HistoryFixture(CancellationToken.None);
        Assert.Equal(3000, library.History.Count);
        Assert.Equal("github pull page 20", library.History[20].Title);
        Assert.Equal(3, library.HistorySuggestions("github").Count);
        Assert.Empty(library.HistorySuggestions("zqxw"));
        var browser = LocalBenchmark.RowFixture();
        Assert.Equal(200, browser.TabKeyOrder().Count);
        Assert.Equal(10, browser.Space.Groups.Count);
        Assert.All(browser.Space.Groups, group => Assert.Equal(15, browser.DrawnTabs.Count(tab => tab.GroupId == group.Id)));
        Assert.Equal(10, browser.Space.Splits.Count);
        Assert.All(browser.Space.Splits, split => Assert.Equal(2, split.Count));
    }

    [Theory]
    [InlineData("ranking", 100)]
    [InlineData("typing", 20)]
    [InlineData("rowOrder", 40)]
    public void BenchmarksHaveBoundedSamplesAndHonorCancellation(string scenario, int samples)
    {
        Assert.Throws<OperationCanceledException>(() => LocalBenchmark.Measure(scenario, new CancellationToken(true)));
        var result = LocalBenchmark.Measure(scenario, CancellationToken.None);
        Assert.Equal(samples, result.Samples);
        Assert.InRange(result.MedianMs, 0, result.TotalMs);
    }

    private static LocalAutomationPlan Parse(string json) => LocalAutomationPlan.Parse(Encoding.UTF8.GetBytes(json));
}
