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
    public string Url { get; }
    internal Uri? Address { get; }
    public string Method { get; }
    public string Type { get; internal set; } = "Other";
    public string? DocumentUrl { get; internal set; }
    public string? ReferrerPolicy { get; internal set; }
    public string? Initiator { get; internal set; }
    public double? Started { get; }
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
    public string? Priority { get; internal set; }
    public bool Cached { get; internal set; }
    public bool FromServiceWorker { get; internal set; }
    public bool IsRunning => Ended is null && Failure is null;
    public IReadOnlyList<DeveloperNetworkHeader> RequestHeaders { get; internal set; } = [];
    public IReadOnlyList<DeveloperNetworkHeader> ResponseHeaders { get; internal set; } = [];
    internal bool HasActualRequestHeaders { get; set; }
    internal bool HasWireResponseHeaders { get; set; }
    internal bool ResponseExtraExpected { get; set; }
    internal bool ResponseSeen { get; set; }
    internal IReadOnlyList<DeveloperNetworkCookie> AssociatedCookies { get; set; } = [];

    public string Name => Address is { Host.Length: > 0 } address
        ? (address.Segments.LastOrDefault()?.TrimEnd('/') is { Length: > 0 } last ? last : address.Host)
        : Url;
}
