using System.Text;
using System.Text.Json;
using Search.Core;
using Xunit;

namespace Search.Tests;

public sealed class RecorderTests
{
    [Fact]
    public void ReadsAndWritesChromeRecorderStepsAsData()
    {
        var flow = Read("""
            {"title":"Checkout","steps":[
                {"type":"setViewport","width":390,"height":700,"deviceScaleFactor":2},
                {"type":"navigate","url":"https://example.test/form?example=yes"},
                {"type":"click","target":"main","frame":[],"selectors":["#name",["aria/Name"]],"offsetX":1.5,"offsetY":2},
                {"type":"change","selectors":[["#name"]],"value":"'); window.injected = true; //"},
                {"type":"keyDown","key":"Enter"},
                {"type":"keyUp","key":"Enter"},
                {"type":"scroll","x":0,"y":250},
                {"type":"doubleClick","selectors":[["#send"]],"assertedEvents":[{"type":"navigation","url":"https://example.test/done"}]},
                {"type":"waitForElement","selectors":[["#host","#inner"],["#done"]]}
            ]}
            """);
        var roundTrip = RecorderFlow.Import(flow.Export());

        Assert.Equal("Checkout", roundTrip.Title);
        Assert.Equal(Enum.GetValues<RecorderAction>().Order(), roundTrip.Steps.Select(step => step.Action).Order());
        Assert.Equal((390, 700), (roundTrip.Steps[0].Width, roundTrip.Steps[0].Height));
        Assert.Equal("https://example.test/form?example=yes", roundTrip.Steps[1].Url);
        Assert.Equal(new[] { "#name", "aria/Name" }, roundTrip.Steps[2].Selectors.Select(selector => selector[0]));
        Assert.Equal(1.5, roundTrip.Steps[2].OffsetX);
        Assert.Equal("'); window.injected = true; //", roundTrip.Steps[3].Value);
        Assert.Equal("Change #name", roundTrip.Steps[3].Summary);
        Assert.Equal(250, roundTrip.Steps[6].Y);
        Assert.True(roundTrip.Steps[7].Navigates);
        Assert.Equal("https://example.test/done", roundTrip.Steps[7].Destination);
        Assert.Equal(new[] { "#host", "#inner" }, roundTrip.Steps[8].Selectors[0]);
    }

    [Theory]
    [InlineData("""{"type":"customStep","parameters":{"code":"alert(1)"}}""")]
    [InlineData("""{"type":"1","url":"https://example.test"}""")]
    [InlineData("""{"type":"navigate","url":"javascript:alert(1)"}""")]
    [InlineData("""{"type":"navigate","url":"file:///W:/example.txt"}""")]
    [InlineData("""{"type":"navigate","url":"https://user:password@example.test/"}""")]
    [InlineData("""{"type":"navigate","url":"https://"}""")]
    [InlineData("""{"type":"click","frame":[0],"selectors":["#a"]}""")]
    [InlineData("""{"type":"click","target":"about:blank","selectors":["#a"]}""")]
    [InlineData("""{"type":"click","selectors":[]}""")]
    [InlineData("""{"type":"click","selectors":[[]]}""")]
    [InlineData("""{"type":"click","selectors":["#a"],"offsetX":true}""")]
    [InlineData("""{"type":"click","selectors":["#a"],"button":"back"}""")]
    [InlineData("""{"type":"change","selectors":["#a"],"value":7}""")]
    [InlineData("""{"type":"scroll","y":1e300}""")]
    [InlineData("""{"type":"setViewport","width":50.5,"height":400}""")]
    [InlineData("""{"type":"setViewport","width":6000,"height":400}""")]
    [InlineData("""{"type":"keyDown","key":""}""")]
    [InlineData("""{"type":"click","selectors":["#a"],"assertedEvents":[{"type":"navigation","url":"data:text/html,test"}]}""")]
    public void RejectsUnsupportedOrMalformedSteps(string step)
    {
        Assert.Throws<InvalidDataException>(() => Read("{\"steps\":[" + step + "]}"));
    }

    [Fact]
    public void BoundsImportsAndExports()
    {
        var tooManySteps = new { steps = Enumerable.Repeat(new { type = "keyDown", key = "a" }, RecorderFlow.MostSteps + 1) };
        Assert.Throws<InvalidDataException>(() => RecorderFlow.Import(JsonSerializer.SerializeToUtf8Bytes(tooManySteps)));
        Assert.Throws<InvalidDataException>(() => RecorderFlow.Import(new byte[RecorderFlow.LargestFile + 1]));
        Assert.Throws<InvalidDataException>(() => Read("""{"steps":"no"}"""));
        Assert.Throws<InvalidDataException>(() => Read("[]"));
        var oversized = JsonSerializer.SerializeToUtf8Bytes(new
        {
            steps = new[] { new { type = "change", selectors = new[] { "#a" }, value = new string('a', 100_001) } }
        });
        Assert.Throws<InvalidDataException>(() => RecorderFlow.Import(oversized));
        var clamp = RecorderStep.Viewport(1, 10_000);
        Assert.Equal((50, 4096), (clamp.Width, clamp.Height));
        var tooManyToExport = Enumerable.Repeat(clamp, RecorderFlow.MostSteps + 1).ToArray();
        Assert.Throws<InvalidDataException>(() => new RecorderFlow("long", tooManyToExport).Export());
    }

    [Fact]
    public void ReportsInvalidUnicodeFromAnImportedFile()
    {
        var data = Encoding.ASCII.GetBytes("""{"title":"@","steps":[]}""");
        data[Array.IndexOf(data, (byte)'@')] = 255;
        Assert.Throws<InvalidDataException>(() => RecorderFlow.Import(data));
    }

    [Fact]
    public void CapturedAddressesOmitCredentialsAndPersonalParameters()
    {
        var captured = RecorderStep.Navigation(new Uri("https://name:secret@example.test:8443/work%20flow?code=private#token"));
        Assert.Equal("https://example.test:8443/work%20flow", captured?.Url);
        Assert.Null(RecorderStep.Navigation(new Uri("file:///W:/example.txt")));
        Assert.Null(RecorderStep.Navigation(new Uri("about:blank")));
        Assert.Null(RecorderStep.Navigation(new Uri("/form", UriKind.Relative)));
    }

    private static RecorderFlow Read(string json) => RecorderFlow.Import(Encoding.UTF8.GetBytes(json));
}
