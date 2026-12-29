using System.Text.Json;

namespace Search.Core;

/// <summary>Collects Network domain events for one inspected target.</summary>
public sealed class DeveloperNetworkLog
{
    private const int PendingExtrasPerChain = 32;

    public static IReadOnlyList<string> Events { get; } = Array.AsReadOnly(new[]
    {
        "Network.requestWillBeSent", "Network.requestWillBeSentExtraInfo", "Network.responseReceived",
        "Network.responseReceivedExtraInfo", "Network.requestServedFromCache", "Network.resourceChangedPriority",
        "Network.loadingFinished", "Network.loadingFailed", "Network.webSocketCreated",
        "Network.webSocketWillSendHandshakeRequest", "Network.webSocketHandshakeResponseReceived",
        "Network.webSocketFrameSent", "Network.webSocketFrameReceived", "Network.webSocketFrameError",
        "Network.webSocketClosed", "Network.eventSourceMessageReceived"
    });

    private sealed class RequestChain
    {
        internal RequestHop? Current;
        internal readonly Queue<RequestHop> ExpectRequest = new();
        internal readonly Queue<RequestHop> ExpectResponse = new();
        internal readonly Queue<RequestExtra> RequestExtras = new();
        internal readonly Queue<ResponseExtra> ResponseExtras = new();
    }

    private sealed class RequestHop(DeveloperNetworkRequest request)
    {
        internal DeveloperNetworkRequest? Request = request;
        internal bool ExtraExpected;
        internal bool ResponseSeen;
    }

    private sealed record RequestExtra(DeveloperNetworkHeader[] Headers, DeveloperNetworkCookie[] Cookies);
    private sealed record ResponseExtra(DeveloperNetworkHeader[] Headers, int? Status);

    private readonly int capacity;
    private readonly LinkedList<RequestHop> requests = new();
    private readonly Dictionary<string, RequestChain> chains = new(StringComparer.Ordinal);
    private readonly Queue<string> chainOrder = new();
    private readonly DeveloperNetworkMessages.Budget messageBudget = new();
    private long nextNumber;

    public DeveloperNetworkLog(int capacity = 1000)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        this.capacity = capacity;
    }

    public IEnumerable<DeveloperNetworkRequest> Requests => requests.Select(hop => hop.Request!);

    public DeveloperNetworkRequest? Finished(string requestId) =>
        chains.GetValueOrDefault(requestId)?.Current?.Request is { ResponseId: { } id } row && id == requestId ? row : null;

    // Fetch's networkId identifies the actual request. Matching only by URL
    // would mark child frames and subsequent loads of the same script too.
    public void MarkOverride(string networkId, string url, bool headers)
    {
        if (chains.GetValueOrDefault(networkId)?.Current?.Request is not { } request || request.Url != url) return;
        request.OverriddenContent = true;
        request.OverriddenHeaders = headers;
    }

    // Keep correlation for pending events so a late extra for a cleared redirect cannot attach to its successor.
    public void Clear()
    {
        while (requests.First is { } first) Remove(first);
        nextNumber = 0;
    }

    public void KeepDocument(string loaderId)
    {
        for (var node = requests.First; node is not null;)
        {
            var next = node.Next;
            if (node.Value.Request!.LoaderId != loaderId) Remove(node);
            node = next;
        }
    }

    private void Remove(LinkedListNode<RequestHop> node)
    {
        // Keep only enough state to consume late extra events for this hop.
        node.Value.Request?.Messages.Clear(messageBudget);
        node.Value.Request = null;
        requests.Remove(node);
    }

    public bool Apply(string name, JsonElement message)
    {
        if (message.Text("requestId") is not { Length: > 0 } id) return false;
        var chain = chains.GetValueOrDefault(id);
        switch (name)
        {
            case "Network.webSocketCreated":
                if (message.Text("url") is not { Length: > 0 } socketUrl) return false;
                chain ??= AddChain(id);
                var source = message.Field("initiator");
                var socketStack = DeveloperInitiatorFrame.Read(source);
                var sourceUrl = InitiatorUrl(source, socketStack);
                chain.Current = new RequestHop(new DeveloperNetworkRequest(++nextNumber, socketUrl, "GET", message.Number("timestamp"))
                {
                    Type = "WebSocket", InitiatorUrl = sourceUrl, Initiator = sourceUrl ?? source.Text("type"), CallStack = socketStack
                });
                requests.AddLast(chain.Current);
                if (requests.Count > capacity) Remove(requests.First!);
                return true;

            case "Network.requestWillBeSent":
                var request = message.Field("request");
                if (request.Text("url") is not { Length: > 0 } url || request.Text("method") is not { Length: > 0 } method) return false;
                chain ??= AddChain(id);
                var timestamp = message.Number("timestamp");
                if (chain.Current is { } previous && message.Field("redirectResponse") is { ValueKind: JsonValueKind.Object } redirect)
                {
                    if (previous.Request is { } previousRequest)
                    {
                        ReadResponse(previousRequest, redirect);
                        previousRequest.Ended = timestamp;
                    }
                    if (message.Flag("redirectHasExtraInfo")) ExpectExtras(chain, previous);
                }
                var initiator = message.Field("initiator");
                var callStack = DeveloperInitiatorFrame.Read(initiator);
                var initiatorUrl = InitiatorUrl(initiator, callStack);
                chain.Current = new RequestHop(new DeveloperNetworkRequest(++nextNumber, url, method, timestamp)
                {
                    WallTime = message.Number("wallTime"),
                    Type = message.Text("type") ?? "Other",
                    LoaderId = message.Text("loaderId"),
                    DocumentUrl = message.Text("documentURL"),
                    ReferrerPolicy = request.Text("referrerPolicy"),
                    FrameId = message.Text("frameId"),
                    InitiatorUrl = initiatorUrl,
                    InitiatorType = initiator.Text("type"),
                    CallStack = callStack,
                    Initiator = initiatorUrl ?? initiator.Text("type"),
                    Priority = request.Text("initialPriority"),
                    HasPostData = request.Flag("hasPostData"),
                    RequestHeaders = DeveloperNetworkHeader.Read(request.Field("headers"))
                });
                requests.AddLast(chain.Current);
                if (requests.Count > capacity) Remove(requests.First!);
                return true;

            case "Network.requestWillBeSentExtraInfo":
                chain ??= AddChain(id);
                Enqueue(chain.RequestExtras, new RequestExtra(
                    DeveloperNetworkHeader.Read(message.Field("headers")), ReadAssociatedCookies(message)));
                return ApplyExtras(chain);

            case "Network.responseReceivedExtraInfo":
                chain ??= AddChain(id);
                Enqueue(chain.ResponseExtras, new ResponseExtra(
                    DeveloperNetworkHeader.Read(message.Field("headers")), message.Integer("statusCode")));
                return ApplyExtras(chain);
        }

        if (chain?.Current is not { } hop) return false;
        if (name == "Network.responseReceived")
        {
            hop.ResponseSeen = true;
            if (hop.Request is { } requestWithResponse)
            {
                requestWithResponse.Type = message.Text("type") ?? requestWithResponse.Type;
                ReadResponse(requestWithResponse, message.Field("response"));
                requestWithResponse.Received ??= message.Number("timestamp");
            }
            if (message.Flag("hasExtraInfo")) ExpectExtras(chain, hop);
            return hop.Request is not null;
        }
        if (name == "Network.loadingFailed" && !hop.ResponseSeen) ExpectExtras(chain, hop);
        if (hop.Request is not { } current) return false;
        if (name.StartsWith("Network.webSocket", StringComparison.Ordinal) && current.Type != "WebSocket") return false;
        switch (name)
        {
            case "Network.webSocketWillSendHandshakeRequest":
                current.Started = message.Number("timestamp") ?? current.Started;
                current.WallTime = message.Number("wallTime");
                current.RequestHeaders = DeveloperNetworkHeader.Read(message.Field("request").Field("headers"));
                break;
            case "Network.webSocketHandshakeResponseReceived":
                ReadResponse(current, message.Field("response"));
                current.Received = message.Number("timestamp");
                break;
            case "Network.webSocketClosed":
                current.Ended = message.Number("timestamp");
                break;
            case "Network.webSocketFrameSent":
            case "Network.webSocketFrameReceived":
            case "Network.webSocketFrameError":
            case "Network.eventSourceMessageReceived":
                if (current.Ended != null) return false;
                var events = name == "Network.eventSourceMessageReceived";
                if (events) current.Type = "EventSource";
                var frame = message.Field("response");
                var kind = name switch
                {
                    "Network.webSocketFrameSent" => DeveloperMessageKind.Sent,
                    "Network.webSocketFrameError" => DeveloperMessageKind.Error,
                    _ => DeveloperMessageKind.Received
                };
                var data = events ? message.Text("data") : kind == DeveloperMessageKind.Error
                    ? message.Text("errorMessage") : frame.Text("payloadData");
                if (data == null) return false;
                var time = current.WallTime + (message.Number("timestamp") - current.Started);
                current.Messages.Add(messageBudget, events, kind, frame.Integer("opcode"), data, time,
                    message.Text("eventId"), message.Text("eventName"), frame.Integer("payloadLength"));
                break;
            case "Network.requestServedFromCache":
                current.Cached = true;
                break;
            case "Network.resourceChangedPriority":
                current.Priority = message.Text("newPriority") ?? current.Priority;
                break;
            case "Network.loadingFinished":
                current.ResponseId = id;
                current.Ended = message.Number("timestamp");
                current.Bytes = message.Number("encodedDataLength") ?? current.Bytes;
                break;
            case "Network.loadingFailed":
                current.Ended = message.Number("timestamp");
                current.Type = message.Text("type") ?? current.Type;
                current.Failure = message.Text("errorText") ?? "Failed";
                current.BlockedByInspector = message.Text("blockedReason") == "inspector";
                break;
            default:
                return false;
        }
        return true;
    }

    private RequestChain AddChain(string id)
    {
        if (chains.Count >= (long)capacity * 2) chains.Remove(chainOrder.Dequeue());
        var chain = new RequestChain();
        chains.Add(id, chain);
        chainOrder.Enqueue(id);
        return chain;
    }

    private static string? InitiatorUrl(JsonElement initiator, IReadOnlyList<DeveloperInitiatorFrame> stack) =>
        initiator.Text("url") is { Length: > 0 } url ? url : stack.FirstOrDefault()?.Url;

    private static void ReadResponse(DeveloperNetworkRequest request, JsonElement response)
    {
        request.RemoteAddress = response.Text("remoteIPAddress");
        request.Timing = DeveloperResourceTiming.Read(response.Field("timing"));
        request.Received = request.Timing?.Received;
        request.ResponseStatus = response.Integer("status");
        request.ResponseStatusText = response.Text("statusText");
        request.MimeType = response.Text("mimeType");
        request.Protocol = response.Text("protocol");
        if (response.Field("connectionId") is { ValueKind: JsonValueKind.Number } connection &&
            connection.TryGetInt64(out var connectionId)) request.ConnectionId = connectionId;
        request.Cached |= response.Flag("fromDiskCache") || response.Flag("fromPrefetchCache");
        request.FromServiceWorker = response.Flag("fromServiceWorker");
        request.Bytes = response.Number("encodedDataLength") is >= 0 and var bytes ? bytes : null;
        if (!request.HasWireResponseHeaders)
            request.ResponseHeaders = DeveloperNetworkHeader.Read(response.Field("headers"));
        if (!request.HasActualRequestHeaders && response.Field("requestHeaders").ValueKind == JsonValueKind.Object)
            request.RequestHeaders = DeveloperNetworkHeader.Read(response.Field("requestHeaders"));
    }

    // Extra events can precede their base events. A redirect reuses the request ID, so only pair
    // the two streams after the base event identifies which hop actually has extra information.
    private static void ExpectExtras(RequestChain chain, RequestHop hop)
    {
        if (hop.ExtraExpected) return;
        hop.ExtraExpected = true;
        Enqueue(chain.ExpectRequest, hop);
        Enqueue(chain.ExpectResponse, hop);
        ApplyExtras(chain);
    }

    private static bool ApplyExtras(RequestChain chain)
    {
        var changed = false;
        while (chain.ExpectRequest.Count > 0 && chain.RequestExtras.TryDequeue(out var extra))
        {
            if (chain.ExpectRequest.Dequeue().Request is not { } request) continue;
            request.HasActualRequestHeaders = true;
            request.RequestHeaders = extra.Headers;
            request.AssociatedCookies = extra.Cookies;
            changed = true;
        }
        while (chain.ExpectResponse.Count > 0 && chain.ResponseExtras.TryDequeue(out var extra))
        {
            if (chain.ExpectResponse.Dequeue().Request is not { } request) continue;
            request.HasWireResponseHeaders = true;
            request.ResponseHeaders = extra.Headers;
            request.WireStatus = extra.Status;
            changed = true;
        }
        return changed;
    }

    private static void Enqueue<T>(Queue<T> queue, T value)
    {
        if (queue.Count == PendingExtrasPerChain) queue.Dequeue();
        queue.Enqueue(value);
    }

    private static DeveloperNetworkCookie[] ReadAssociatedCookies(JsonElement message)
    {
        var associated = message.Field("associatedCookies");
        if (associated.ValueKind != JsonValueKind.Array) return [];
        return associated.EnumerateArray()
            .Where(item => item.Field("blockedReasons") is { ValueKind: JsonValueKind.Array } reasons && reasons.GetArrayLength() == 0)
            .Select(item => item.Field("cookie"))
            .Where(cookie => cookie.ValueKind == JsonValueKind.Object)
            .Select(cookie => new DeveloperNetworkCookie(cookie.Text("name") ?? "", cookie.Text("value") ?? "",
                cookie.Text("domain") ?? "", cookie.Text("path") ?? ""))
            .ToArray();
    }
}
