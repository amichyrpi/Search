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
        "Network.loadingFinished", "Network.loadingFailed"
    });

    private sealed class RequestChain
    {
        internal DeveloperNetworkRequest? Current;
        internal readonly Queue<DeveloperNetworkRequest> ExpectRequest = new();
        internal readonly Queue<DeveloperNetworkRequest> ExpectResponse = new();
        internal readonly Queue<RequestExtra> RequestExtras = new();
        internal readonly Queue<ResponseExtra> ResponseExtras = new();
    }

    private sealed record RequestExtra(DeveloperNetworkHeader[] Headers, DeveloperNetworkCookie[] Cookies);
    private sealed record ResponseExtra(DeveloperNetworkHeader[] Headers, int? Status);

    private readonly int capacity;
    private readonly LinkedList<DeveloperNetworkRequest> requests = new();
    private readonly Dictionary<string, RequestChain> chains = new(StringComparer.Ordinal);
    private readonly Queue<string> chainOrder = new();
    private long nextNumber;

    public DeveloperNetworkLog(int capacity = 1000)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        this.capacity = capacity;
    }

    public IEnumerable<DeveloperNetworkRequest> Requests => requests;

    // Keep correlation for pending events so a late extra for a cleared redirect cannot attach to its successor.
    public void Clear()
    {
        requests.Clear();
        nextNumber = 0;
    }

    public bool Apply(string name, JsonElement message)
    {
        if (message.Text("requestId") is not { Length: > 0 } id) return false;
        var chain = chains.GetValueOrDefault(id);
        switch (name)
        {
            case "Network.requestWillBeSent":
                var request = message.Field("request");
                if (request.Text("url") is not { Length: > 0 } url || request.Text("method") is not { Length: > 0 } method) return false;
                chain ??= AddChain(id);
                var timestamp = message.Number("timestamp");
                if (chain.Current is { } previous && message.Field("redirectResponse") is { ValueKind: JsonValueKind.Object } redirect)
                {
                    ReadResponse(previous, redirect);
                    previous.Ended = timestamp;
                    if (message.Flag("redirectHasExtraInfo")) ExpectExtras(chain, previous);
                }
                var initiator = message.Field("initiator");
                chain.Current = new DeveloperNetworkRequest(++nextNumber, url, method, timestamp)
                {
                    Type = message.Text("type") ?? "Other",
                    DocumentUrl = message.Text("documentURL"),
                    ReferrerPolicy = request.Text("referrerPolicy"),
                    Initiator = initiator.Text("url") ?? initiator.Text("type"),
                    Priority = request.Text("initialPriority"),
                    RequestHeaders = DeveloperNetworkHeader.Read(request.Field("headers"))
                };
                requests.AddLast(chain.Current);
                if (requests.Count > capacity) requests.RemoveFirst();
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

        if (chain?.Current is not { } current) return false;
        switch (name)
        {
            case "Network.responseReceived":
                current.ResponseSeen = true;
                current.Type = message.Text("type") ?? current.Type;
                ReadResponse(current, message.Field("response"));
                if (message.Flag("hasExtraInfo")) ExpectExtras(chain, current);
                break;
            case "Network.requestServedFromCache":
                current.Cached = true;
                break;
            case "Network.resourceChangedPriority":
                current.Priority = message.Text("newPriority") ?? current.Priority;
                break;
            case "Network.loadingFinished":
                current.Ended = message.Number("timestamp");
                current.Bytes = message.Number("encodedDataLength") ?? current.Bytes;
                break;
            case "Network.loadingFailed":
                current.Ended = message.Number("timestamp");
                current.Type = message.Text("type") ?? current.Type;
                current.Failure = message.Text("errorText") ?? "Failed";
                if (!current.ResponseSeen) ExpectExtras(chain, current);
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

    private static void ReadResponse(DeveloperNetworkRequest request, JsonElement response)
    {
        request.ResponseStatus = response.Integer("status");
        request.ResponseStatusText = response.Text("statusText");
        request.MimeType = response.Text("mimeType");
        request.Protocol = response.Text("protocol");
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
    private static void ExpectExtras(RequestChain chain, DeveloperNetworkRequest request)
    {
        if (request.ResponseExtraExpected) return;
        request.ResponseExtraExpected = true;
        Enqueue(chain.ExpectRequest, request);
        Enqueue(chain.ExpectResponse, request);
        ApplyExtras(chain);
    }

    private static bool ApplyExtras(RequestChain chain)
    {
        var changed = false;
        while (chain.ExpectRequest.Count > 0 && chain.RequestExtras.TryDequeue(out var extra))
        {
            var request = chain.ExpectRequest.Dequeue();
            request.HasActualRequestHeaders = true;
            request.RequestHeaders = extra.Headers;
            request.AssociatedCookies = extra.Cookies;
            changed = true;
        }
        while (chain.ExpectResponse.Count > 0 && chain.ResponseExtras.TryDequeue(out var extra))
        {
            var request = chain.ExpectResponse.Dequeue();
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
