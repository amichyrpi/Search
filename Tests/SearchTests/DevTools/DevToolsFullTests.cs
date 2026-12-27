using System.Text.Json;
using Search.Core;
using Xunit;

namespace Search.Tests;

public sealed class DevToolsFullTests
{
    [Theory]
    [InlineData("""{"type":"number","value":1e20}""", "100000000000000000000")]
    [InlineData("""{"type":"number","value":-1e20}""", "-100000000000000000000")]
    [InlineData("""{"type":"number","value":123456789012345678901}""", "123456789012345680000")]
    [InlineData("""{"type":"number","value":1e21}""", "1e+21")]
    [InlineData("""{"type":"number","value":1.25e-6}""", "0.00000125")]
    [InlineData("""{"type":"number","value":1e-7}""", "1e-7")]
    [InlineData("""{"type":"number","unserializableValue":"-0","description":"-0"}""", "-0")]
    [InlineData("""{"type":"number","unserializableValue":"NaN"}""", "NaN")]
    [InlineData("""{"type":"number","unserializableValue":"Infinity"}""", "Infinity")]
    [InlineData("""{"type":"bigint","unserializableValue":"123n"}""", "123n")]
    [InlineData("""{"type":"number","value":42}""", "42")]
    [InlineData("""{"type":"string","value":"hello from the page"}""", "hello from the page")]
    public void ConsoleShowsRemoteValuesAsJavaScriptDoes(string json, string expected)
    {
        using var remote = JsonDocument.Parse(json);
        Assert.Equal(expected, DeveloperConsoleObjects.Describe(remote.RootElement));
    }

    [Fact]
    public void ConsolePreviewsObjectsAndKeepsExceptionDescriptions()
    {
        using var remote = JsonDocument.Parse("""
            {"type":"object","description":"Object","objectId":"12.1.1","preview":
              {"type":"object","description":"Object","overflow":true,"properties":
                [{"name":"score","type":"number","value":"27"},{"name":"message","type":"string","value":"ok"}]}}
            """);
        using var exception = JsonDocument.Parse("""
            {"text":"Uncaught","exception":{"type":"object","subtype":"error","description":"TypeError: test"}}
            """);
        Assert.Equal("{score: 27, message: \"ok\", …}", DeveloperConsoleObjects.Describe(remote.RootElement));
        Assert.Equal("TypeError: test", DeveloperConsoleObjects.ExceptionText(exception.RootElement));
        Assert.Equal("({score: 27})", DeveloperConsoleObjects.ObjectExpression(" {score: 27}; "));
        Assert.Null(DeveloperConsoleObjects.ObjectExpression("await Promise.resolve(64)"));
    }

    [Fact]
    public void ConsoleHistoryRestoresDraftAndKeepsEditsUntilSubmission()
    {
        var history = new DeveloperConsoleHistory();
        var cursor = new DeveloperConsoleHistoryCursor();
        Assert.Null(cursor.Move(-1, "draft", history));
        history.Remember("first");
        history.Remember("second");
        history.Remember("second");
        history.Remember(" ");

        Assert.Equal("second", cursor.Move(-1, "draft", history));
        Assert.Equal("first", cursor.Move(-1, "edited second", history));
        Assert.Equal("edited second", cursor.Move(1, "first", history));
        Assert.Equal("draft", cursor.Move(1, "edited second", history));
        Assert.Equal("edited second", cursor.Move(-1, "new draft", history));

        history.Remember("executed");
        cursor.Reset();
        Assert.Equal("executed", cursor.Move(-1, "", history));
        Assert.Equal("second", cursor.Move(-1, "executed", history));
    }

    [Fact]
    public void ConsoleHistoryIsBoundedAndSeparateStoresDoNotShareEntries()
    {
        var history = new DeveloperConsoleHistory();
        for (var index = 0; index <= 300; index++) history.Remember("command " + index);
        var cursor = new DeveloperConsoleHistoryCursor();
        Assert.Equal("command 1", cursor.Move(-300, "", history));
        Assert.Null(new DeveloperConsoleHistoryCursor().Move(-1, "", new DeveloperConsoleHistory()));
    }

    [Fact]
    public void NetworkCaptureShowsStatusReferrerPolicyAndHeadersInBothDirections()
    {
        var log = new DeveloperNetworkLog();
        Assert.False(Event(log, "requestWillBeSentExtraInfo", """
            {"requestId":"css","headers":{"X-Parity-Fixture":"column-value","Cookie":"session=sample"},
             "associatedCookies":[{"blockedReasons":[],"cookie":{"name":"session","value":"sample","domain":".example.test","path":"/"}},
                                  {"blockedReasons":["SecureOnly"],"cookie":{"name":"blocked"}}]}
            """));
        Assert.True(Event(log, "requestWillBeSent", """
            {"requestId":"css","type":"Fetch","timestamp":10,"documentURL":"https://example.test/",
             "request":{"url":"https://example.test/app.css?network-parity","method":"GET","referrerPolicy":"no-referrer",
                        "initialPriority":"High","headers":{"X-Parity-Fixture":"provisional"}}}
            """));
        Assert.True(Event(log, "responseReceived", """
            {"requestId":"css","type":"Fetch","timestamp":10.15,"hasExtraInfo":true,
             "response":{"status":200,"statusText":"OK","mimeType":"text/css","protocol":"h2","headers":{"Content-Type":"text/css"}}}
            """));
        Assert.True(Event(log, "loadingFinished", """{"requestId":"css","timestamp":10.25,"encodedDataLength":2000}"""));
        Assert.True(Event(log, "responseReceivedExtraInfo", """
            {"requestId":"css","statusCode":200,"headers":{"Content-Type":"text/css",
              "Set-Cookie":"token=one; Expires=Wed, 21 Oct 2015 07:28:00 GMT; Domain=.example.test, folded=yes\nflag=two; Secure"}}
            """));

        var request = Assert.Single(log.Requests);
        Assert.Equal(1, request.Number);
        Assert.Equal("app.css", request.Name);
        Assert.Equal(200, request.Status);
        Assert.Equal("no-referrer", request.ReferrerPolicy);
        Assert.Equal(250, request.Duration);
        Assert.Equal(2000, request.Bytes);
        Assert.Contains(new DeveloperNetworkHeader("X-Parity-Fixture", "column-value"), request.RequestHeaders);
        Assert.Contains(new DeveloperNetworkHeader("Content-Type", "text/css"), request.ResponseHeaders);
        Assert.Equal(2, request.ResponseHeaders.Count(header => header.Name == "Set-Cookie"));
        var requestColumn = Assert.Single(DeveloperNetworkHeaderColumn.Choices(log.Requests, isRequest: true),
            column => column.Name == "x-parity-fixture");
        Assert.Equal("column-value", requestColumn.Value(request));
        Assert.Contains("X-Parity-Fixture: column-value", DeveloperNetworkDetails.Describe(request));
        Assert.Contains("Referrer policy: no-referrer", DeveloperNetworkDetails.Describe(request));
        Assert.Same(request, Assert.Single(Query(log, """
            network-parity /app\.css/ domain:*.test status-code:200 method:GET mime-type:text/css priority:high
            """)));
        Assert.Same(request, Assert.Single(Query(log, """
            has-request-header:x-parity-fixture has-response-header:CONTENT-TYPE larger-than:2k -is:running
            cookie-domain:.example.test cookie-path:/ cookie-value:sample -cookie-name:blocked
            set-cookie-name:folded set-cookie-name:flag set-cookie-domain:.example.test set-cookie-value:one
            """)));
        Assert.Empty(Query(log, "larger-than:2.1k"));
        Assert.Empty(Query(log, "status-code:200 -method:POST", invert: true));
        Assert.Same(request, Assert.Single(Query(log, "status-code:404 -method:GET", invert: true)));
    }

    [Fact]
    public void NetworkCaptureKeepsRedirectHopsAndRevalidatedResponseDistinct()
    {
        var log = new DeveloperNetworkLog();
        Start(log, "r", "https://example.test/start");
        Event(log, "requestWillBeSent", """
            {"requestId":"r","timestamp":2,"request":{"url":"https://example.test/end","method":"GET"},
             "redirectHasExtraInfo":true,"redirectResponse":{"status":302,"headers":{"Location":"/end"}}}
            """);
        Event(log, "requestWillBeSentExtraInfo", """{"requestId":"r","headers":{"X-Hop":"first"}}""");
        Event(log, "requestWillBeSentExtraInfo", """{"requestId":"r","headers":{"X-Hop":"second"}}""");
        Event(log, "responseReceivedExtraInfo", """{"requestId":"r","statusCode":302,"headers":{"Location":"/end"}}""");
        Event(log, "responseReceivedExtraInfo", """{"requestId":"r","statusCode":304,"headers":{"ETag":"sample"}}""");
        Event(log, "requestServedFromCache", """{"requestId":"r"}""");
        Event(log, "responseReceived", """
            {"requestId":"r","type":"Document","hasExtraInfo":true,"response":{"status":200,"statusText":"OK","headers":{"ETag":"old"}}}
            """);
        Event(log, "loadingFinished", """{"requestId":"r","timestamp":3,"encodedDataLength":200}""");

        Assert.Collection(log.Requests, redirect =>
        {
            Assert.Equal(1, redirect.Number);
            Assert.Equal(302, redirect.Status);
            Assert.Equal("first", Assert.Single(redirect.RequestHeaders).Value);
            Assert.False(redirect.IsRunning);
        }, final =>
        {
            Assert.Equal(2, final.Number);
            Assert.Equal(304, final.Status);
            Assert.Equal("second", Assert.Single(final.RequestHeaders).Value);
            Assert.Contains(new DeveloperNetworkHeader("ETag", "sample"), final.ResponseHeaders);
            Assert.DoesNotContain("304 OK", DeveloperNetworkDetails.Describe(final));
            Assert.True(final.Cached);
        });
        Assert.Equal(2, Assert.Single(Query(log, "is:from-cache status-code:304")).Number);
    }

    [Fact]
    public void NetworkExtrasSkipRedirectsThatHaveNoneAndPreserveWireStatusOnFailure()
    {
        var log = new DeveloperNetworkLog();
        Start(log, "r", "https://example.test/start");
        Event(log, "responseReceivedExtraInfo", """{"requestId":"r","statusCode":403,"headers":{"X-Final":"value"}}""");
        Event(log, "requestWillBeSent", """
            {"requestId":"r","timestamp":2,"request":{"url":"https://example.test/end","method":"GET"},
             "redirectHasExtraInfo":false,"redirectResponse":{"status":307,"headers":{"Location":"/end"}}}
            """);
        Assert.Single(Query(log, "is:running"));
        Event(log, "loadingFailed", """{"requestId":"r","type":"Fetch","timestamp":3,"errorText":"net::ERR_FAILED"}""");

        Assert.Empty(Query(log, "is:running"));
        Assert.Equal(1, Assert.Single(Query(log, "status-code:307 -has-response-header:x-final")).Number);
        var failure = Assert.Single(Query(log, "status-code:403 has-response-header:x-final resource-type:fetch"));
        Assert.Equal(2, failure.Number);
        Assert.Contains("net::ERR_FAILED", DeveloperNetworkDetails.Describe(failure));
    }

    [Fact]
    public void NetworkClearKeepsLateRedirectHeadersOffTheNewHopAndBoundsVisibleRows()
    {
        var log = new DeveloperNetworkLog(capacity: 2);
        Start(log, "r", "https://example.test/start");
        var oldHop = Assert.Single(log.Requests);
        log.Clear();
        Event(log, "requestWillBeSent", """
            {"requestId":"r","timestamp":2,"request":{"url":"https://example.test/end","method":"GET"},
             "redirectHasExtraInfo":true,"redirectResponse":{"status":302}}
            """);
        Event(log, "requestWillBeSentExtraInfo", """{"requestId":"r","headers":{"X-Old-Hop":"hidden"}}""");
        Event(log, "responseReceivedExtraInfo", """{"requestId":"r","statusCode":302,"headers":{"X-Old-Hop":"hidden"}}""");

        var newHop = Assert.Single(log.Requests);
        Assert.Equal(1, newHop.Number);
        Assert.Empty(newHop.RequestHeaders);
        Assert.Empty(newHop.ResponseHeaders);
        Assert.Empty(oldHop.RequestHeaders);
        Assert.Empty(oldHop.ResponseHeaders);
        Start(log, "s", "https://example.test/second");
        Start(log, "t", "https://example.test/third");
        Assert.Equal(new long[] { 2, 3 }, log.Requests.Select(request => request.Number));
    }

    [Fact]
    public void NetworkCommitKeepsTheIncomingNavigationAndDropsPreviousDocumentDetails()
    {
        var log = new DeveloperNetworkLog();
        Start(log, "old-request", "https://example.test/old");
        Event(log, "requestWillBeSent", """
            {"requestId":"navigation","loaderId":"new-document","type":"Document",
             "request":{"url":"https://example.test/start","method":"GET"}}
            """);
        Event(log, "requestWillBeSent", """
            {"requestId":"navigation","loaderId":"new-document","type":"Document",
             "request":{"url":"https://example.test/end","method":"GET"},
             "redirectResponse":{"status":302}}
            """);
        log.KeepDocument("new-document");
        Assert.False(Event(log, "responseReceived", """
            {"requestId":"old-request","hasExtraInfo":true,"response":{"status":200}}
            """));
        Assert.False(Event(log, "responseReceivedExtraInfo", """
            {"requestId":"old-request","statusCode":200,"headers":{"Set-Cookie":"retired=value"}}
            """));
        Assert.Equal(new[] { "start", "end" }, log.Requests.Select(request => request.Name));
        Assert.Empty(Query(log, "has-response-header:set-cookie"));
    }

    [Fact]
    public void NetworkColumnsSortNumbersAndKeepTiesInCaptureOrder()
    {
        var log = new DeveloperNetworkLog();
        for (var number = 1; number <= 3; number++) Start(log, number.ToString(), "https://example.test/item" + number);
        Event(log, "loadingFinished", """{"requestId":"1","timestamp":2,"encodedDataLength":90}""");
        Event(log, "loadingFinished", """{"requestId":"2","timestamp":3,"encodedDataLength":100}""");
        Event(log, "loadingFinished", """{"requestId":"3","timestamp":2,"encodedDataLength":90}""");

        Assert.Equal(new long[] { 1, 3, 2 }, Sorted(DeveloperNetworkColumn.Size, true));
        Assert.Equal(new long[] { 2, 1, 3 }, Sorted(DeveloperNetworkColumn.Size, false));
        Assert.Equal(new long[] { 2, 1, 3 }, Sorted(DeveloperNetworkColumn.Time, false));
        IEnumerable<long> Sorted(DeveloperNetworkColumn column, bool ascending) =>
            DeveloperNetworkColumns.Sort(log.Requests, column, ascending).Select(request => request.Number);
    }

    [Fact]
    public void NetworkHeaderColumnsUseObservedNamesAndSortTheirValues()
    {
        var log = new DeveloperNetworkLog();
        Event(log, "requestWillBeSent", """
            {"requestId":"one","request":{"url":"https://example.test/one","method":"GET",
              "headers":{"X-Test":"zulu",":authority":"example.test"}}}
            """);
        Event(log, "requestWillBeSent", """
            {"requestId":"two","request":{"url":"https://example.test/two","method":"GET","headers":{"x-test":"alpha"}}}
            """);
        Event(log, "responseReceived", """
            {"requestId":"two","response":{"status":200,"fromServiceWorker":true,"headers":{"X-Test":"server\nworker"}}}
            """);
        var requestColumn = Assert.Single(DeveloperNetworkHeaderColumn.Choices(log.Requests, isRequest: true));
        var responseColumn = Assert.Single(DeveloperNetworkHeaderColumn.Choices(log.Requests, isRequest: false));
        Assert.Equal("x-test", requestColumn.Name);
        Assert.NotEqual(requestColumn, responseColumn);
        Assert.Equal(new long[] { 2, 1 }, requestColumn.Sort(log.Requests, ascending: true).Select(request => request.Number));
        var intercepted = Assert.Single(Query(log, "is:service-worker-intercepted"));
        Assert.Equal("server, worker", responseColumn.Value(intercepted));
    }

    private static void Start(DeveloperNetworkLog log, string id, string url) =>
        Assert.True(Event(log, "requestWillBeSent", JsonSerializer.Serialize(new
        {
            requestId = id, timestamp = 1, request = new { url, method = "GET" }
        })));

    private static bool Event(DeveloperNetworkLog log, string name, string json)
    {
        var protocolEvent = "Network." + name;
        Assert.Contains(protocolEvent, DeveloperNetworkLog.Events);
        using var message = JsonDocument.Parse(json);
        return log.Apply(protocolEvent, message.RootElement);
    }

    private static IEnumerable<DeveloperNetworkRequest> Query(DeveloperNetworkLog log, string text, bool invert = false) =>
        new DeveloperNetworkFilter(text, invert).Apply(log.Requests);
}
