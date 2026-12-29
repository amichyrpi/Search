namespace Search.Core;

public sealed class DeveloperNetworkRequest
{
    internal DeveloperNetworkRequest(long number, string url, string method, double? started)
    {
        Number = number;
        Url = url;
        Method = method;
        Started = started;
        Address = Uri.TryCreate(url, UriKind.Absolute, out var address) ? address : null;
    }

    public long Number { get; }
    public string? ResponseId { get; internal set; }
    public double? WallTime { get; internal set; }
    public string? RemoteAddress { get; internal set; }
    public DeveloperNetworkBody? ImportedBody { get; internal set; }
    public string? ImportedPostData { get; internal set; }
    public bool HasPostData { get; internal set; }

    // Extension panels receive only a copy of the active main document's own
    // completed requests. Do not copy headers, query strings, cookies, bodies,
    // frames, stack traces, authentication data or the peer address.
    public DeveloperNetworkRequest? PanelMetadata(Uri page, string frameId, string loaderId)
    {
        if (ResponseId == null || FrameId != frameId || LoaderId != loaderId || frameId.Length == 0 || loaderId.Length == 0 ||
            Address is not { Scheme: "https" or "http", UserInfo: "" } origin || Url.Length > 8192 ||
            origin.GetLeftPart(UriPartial.Authority) != page.GetLeftPart(UriPartial.Authority)) return null;
        return new DeveloperNetworkRequest(Number, origin.GetLeftPart(UriPartial.Path), Method, Started)
        {
            Type = Type, WallTime = WallTime, Ended = Ended, Received = Received, Timing = Timing,
            ResponseStatus = Status, Bytes = Bytes, Cached = Cached, Protocol = Protocol, MimeType = MimeType
        };
    }
    internal string? ImportedContentType { get; set; }
    public string? RequestContentType => RequestHeaders.FirstOrDefault(h =>
        h.Name.Equals("content-type", StringComparison.OrdinalIgnoreCase))?.Value ?? ImportedContentType;
    public bool Multipart => RequestContentType?.TrimStart().StartsWith("multipart/", StringComparison.OrdinalIgnoreCase) == true;
    public IReadOnlyList<DeveloperFormField> ImportedFields { get; internal set; } = [];

    // Only the explicit copy operation gets the payload. Keep request history
    // and HAR export independent of the lifetime of the user's clipboard.
    public DeveloperNetworkRequest ForCopy(string body)
    {
        var copy = (DeveloperNetworkRequest)MemberwiseClone();
        copy.ImportedPostData = body;
        return copy;
    }
    public string Url { get; }
    internal Uri? Address { get; }
    public string Method { get; }
    public string Type { get; internal set; } = "Other";
    public string? DocumentUrl { get; internal set; }
    public string? ReferrerPolicy { get; internal set; }
    public string? Initiator { get; internal set; }
    public string? InitiatorType { get; internal set; }
    public string? InitiatorUrl { get; internal set; }
    public IReadOnlyList<DeveloperInitiatorFrame> CallStack { get; internal set; } = [];
    public string? FrameId { get; internal set; }
    public double? Started { get; internal set; }
    public DeveloperNetworkMessages Messages { get; } = new();
    public bool IsEventSource => Type == "EventSource" || MimeType?.Equals("text/event-stream", StringComparison.OrdinalIgnoreCase) == true;
    public double? Received { get; internal set; }
    public DeveloperResourceTiming? Timing { get; internal set; }
    public double? Ended { get; internal set; }
    public double? Duration => Started is { } start && Ended is { } end ? Math.Max(0, (end - start) * 1000) : null;
    public double? Bytes { get; internal set; }
    internal int? ResponseStatus { get; set; }
    internal int? WireStatus { get; set; }
    public int? Status => WireStatus ?? ResponseStatus;
    internal string? ResponseStatusText { get; set; }
    public string? StatusText => Status == ResponseStatus ? ResponseStatusText : null;
    public string? Failure { get; internal set; }
    public string? MimeType { get; internal set; }
    public string? Protocol { get; internal set; }
    public long? ConnectionId { get; internal set; }
    public bool OverriddenContent { get; internal set; }
    public bool OverriddenHeaders { get; internal set; }
    public bool BlockedByInspector { get; internal set; }
    public string? Priority { get; internal set; }
    internal string? LoaderId { get; set; }
    public bool Cached { get; internal set; }
    public bool FromServiceWorker { get; internal set; }
    public bool IsRunning => Ended is null && Failure is null;
    public IReadOnlyList<DeveloperNetworkHeader> RequestHeaders { get; internal set; } = [];
    public IReadOnlyList<DeveloperNetworkHeader> ResponseHeaders { get; internal set; } = [];
    internal bool HasActualRequestHeaders { get; set; }
    internal bool HasWireResponseHeaders { get; set; }
    internal IReadOnlyList<DeveloperNetworkCookie> AssociatedCookies { get; set; } = [];

    public string Name => Address is { Host.Length: > 0 } address
        ? (address.Segments.LastOrDefault()?.TrimEnd('/') is { Length: > 0 } last ? last : address.Host)
        : Url;
}
