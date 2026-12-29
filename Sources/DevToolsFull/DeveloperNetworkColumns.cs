using System.Globalization;
using System.Text.Json.Serialization;

namespace Search.Core;

public sealed partial class Preferences
{
    [JsonPropertyName("developerTools.network.throttlingProfiles")]
    public DeveloperNetworkProfile[] InspectorThrottleProfiles { get; set; } = [];

    [JsonPropertyName("developerTools.network.columns")]
    public DeveloperNetworkLayout? InspectorNetworkColumns { get; set; }
}

public sealed record DeveloperNetworkProfile(string Id, string Label, int Latency, int DownKbps, int UpKbps)
{
    public static IEnumerable<DeveloperNetworkProfile> Valid(IEnumerable<DeveloperNetworkProfile>? profiles,
        IEnumerable<string> reservedNames)
    {
        var names = new HashSet<string>(reservedNames, StringComparer.OrdinalIgnoreCase);
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var profile in profiles ?? [])
        {
            if (profile is not { Label.Length: > 0 and <= 64, Latency: >= 0 and <= 5000,
                    DownKbps: >= 0 and <= 10_000_000, UpKbps: >= 0 and <= 10_000_000 } ||
                !Guid.TryParseExact(profile.Id, "N", out _) || profile.Label.Trim() != profile.Label ||
                profile.Label.Any(char.IsControl) || names.Contains(profile.Label) || !ids.Add(profile.Id)) continue;
            names.Add(profile.Label);
            yield return profile;
        }
    }
}

// Only the column configuration belongs to the layout. Request values, URLs,
// filters, and the active throttling profile all remain local to the inspector.
public sealed record DeveloperNetworkLayout(DeveloperNetworkColumn[] Hidden, DeveloperNetworkColumn[] Fields,
    DeveloperNetworkHeaderColumn[] Headers, Dictionary<string, double> Widths, bool GroupByFrame,
    string[]? CustomHeaders = null, bool BigRows = false)
{
    public IEnumerable<DeveloperNetworkHeaderColumn> HeaderColumns() => (Headers ?? [])
        .Where(header => DeveloperNetworkHeaderColumn.HeaderName(header?.Name) != null)
        .Select(header => header with { Name = header.Name.Trim().ToLowerInvariant() }).Distinct();

    public IEnumerable<string> CustomHeaderNames() => (CustomHeaders ?? [])
        .Select(DeveloperNetworkHeaderColumn.HeaderName).OfType<string>()
        .Except(DeveloperNetworkHeaderColumn.ResponseHeaders, StringComparer.Ordinal);
}

public enum DeveloperNetworkColumn
{
    Number, Name, Status, Method, Type, Size, Time, StartTime, ResponseTime, EndTime, TotalDuration, Latency,
    Path, Url, Protocol, Scheme, Domain, RemoteAddress, Initiator, Cookies, SetCookies, Priority, ConnectionId,
    HasOverrides, RenderBlocking, MimeType
}

public sealed record DeveloperNetworkHeaderColumn(string Name, bool IsRequest)
{
    public static IReadOnlyList<string> ResponseHeaders { get; } =
        ["cache-control", "connection", "content-encoding", "content-length", "etag", "keep-alive", "last-modified", "server", "vary"];
    public static IReadOnlyList<string> RequestHeaders { get; } =
        ["accept", "accept-encoding", "accept-language", "cache-control", "content-type", "origin", "referer", "user-agent"];

    public static string? HeaderName(string? input)
    {
        var name = input?.Trim();
        return name is { Length: > 0 and <= 256 } && name.All(character =>
            char.IsAsciiLetterOrDigit(character) || "!#$%&'*+-.^_`|~".Contains(character)) ? name.ToLowerInvariant() : null;
    }

    public static IEnumerable<DeveloperNetworkHeaderColumn> Choices(
        IEnumerable<DeveloperNetworkRequest> requests, bool isRequest) =>
        requests.SelectMany(request => isRequest ? request.RequestHeaders : request.ResponseHeaders)
            .Select(header => header.Name.ToLowerInvariant())
            .Where(name => name.Length > 0 && !name.Any(character => char.IsWhiteSpace(character) || character == ':'))
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)
            .Select(name => new DeveloperNetworkHeaderColumn(name, isRequest));

    public string Value(DeveloperNetworkRequest request)
    {
        var headers = IsRequest ? request.RequestHeaders : request.ResponseHeaders;
        return string.Join(", ", headers.Where(header => header.Name.Equals(Name, StringComparison.OrdinalIgnoreCase))
            .Select(header => header.Value));
    }

    public IEnumerable<DeveloperNetworkRequest> Sort(IEnumerable<DeveloperNetworkRequest> requests, bool ascending) =>
        DeveloperNetworkColumns.Order(requests, Value, ascending, StringComparer.CurrentCultureIgnoreCase);
}

public static class DeveloperNetworkColumns
{
    public static string Folder(DeveloperNetworkRequest request)
    {
        if (request.Address is not { Host.Length: > 0 } address) return "";
        var path = address.AbsolutePath;
        var slash = path.LastIndexOf('/');
        return address.Authority + (slash < 0 ? path : path[..slash]);
    }

    public static double? Latency(DeveloperNetworkRequest request) =>
        request.Received - request.Started is >= 0 and double seconds ? seconds * 1000 : null;

    public static string Status(DeveloperNetworkRequest request) =>
        request.BlockedByInspector ? "(blocked:devtools)" :
        request.Status?.ToString(CultureInfo.InvariantCulture) ?? (request.IsRunning ? "(pending)" : "(failed)");

    public static string Value(DeveloperNetworkRequest request, DeveloperNetworkColumn column) => column switch
    {
        DeveloperNetworkColumn.Path => request.Address?.PathAndQuery ?? request.Url,
        DeveloperNetworkColumn.Url => request.Url,
        DeveloperNetworkColumn.Scheme => request.Address?.Scheme ?? "",
        DeveloperNetworkColumn.Domain => request.Address?.Host ?? "",
        DeveloperNetworkColumn.Protocol => request.Protocol ?? "",
        DeveloperNetworkColumn.RemoteAddress => request.RemoteAddress ?? "",
        DeveloperNetworkColumn.Initiator => request.Initiator ?? "",
        DeveloperNetworkColumn.Priority => request.Priority ?? "",
        DeveloperNetworkColumn.ConnectionId => request.ConnectionId?.ToString(CultureInfo.InvariantCulture) ?? "",
        DeveloperNetworkColumn.MimeType => request.MimeType ?? "",
        DeveloperNetworkColumn.Cookies or DeveloperNetworkColumn.SetCookies =>
            CookieCount(request, column).ToString(CultureInfo.InvariantCulture),
        DeveloperNetworkColumn.HasOverrides => (request.OverriddenContent, request.OverriddenHeaders) switch
        {
            (true, true) => "content, headers", (true, false) => "content", (false, true) => "headers", _ => ""
        },
        DeveloperNetworkColumn.RenderBlocking => RenderBlocking(request),
        _ => request.Name
    };

    private static int CookieCount(DeveloperNetworkRequest request, DeveloperNetworkColumn column) =>
        DeveloperNetworkCookie.ForDisplay(request).Count(cookie => cookie.Received == (column == DeveloperNetworkColumn.SetCookies));

    private static string RenderBlocking(DeveloperNetworkRequest request)
    {
        if (request.Type is "XHR" or "Fetch") return "";
        var type = request.Type is "Stylesheet" or "Script" ? request.Type : DeveloperNetworkBody.ResourceType(request.MimeType);
        if (type is not ("Stylesheet" or "Script")) return "";
        if (request.InitiatorType != "parser") return "Non-blocking dynamic";
        return type == "Stylesheet" ? "Blocking" : "Potentially blocking";
    }

    public static IEnumerable<DeveloperNetworkRequest> Sort(IEnumerable<DeveloperNetworkRequest> requests,
        DeveloperNetworkColumn column, bool ascending) => column switch
    {
        DeveloperNetworkColumn.Number => requests.Order(request => request.Number, ascending),
        DeveloperNetworkColumn.Status => requests.Order(request => request.Status ?? -1, ascending),
        DeveloperNetworkColumn.Size => requests.Order(request => request.Bytes ?? -1, ascending),
        DeveloperNetworkColumn.Time => requests.Order(request => request.Duration ?? -1, ascending),
        DeveloperNetworkColumn.Method => requests.Order(request => request.Method, ascending, StringComparer.CurrentCultureIgnoreCase),
        DeveloperNetworkColumn.Type => requests.Order(request => request.Type, ascending, StringComparer.CurrentCultureIgnoreCase),
        DeveloperNetworkColumn.StartTime => requests.Order(r => r.Started ?? double.PositiveInfinity, ascending),
        DeveloperNetworkColumn.ResponseTime => requests.Order(r => r.Received ?? double.PositiveInfinity, ascending),
        DeveloperNetworkColumn.EndTime => requests.Order(r => r.Ended ?? double.PositiveInfinity, ascending),
        DeveloperNetworkColumn.TotalDuration => requests.Order(r => r.Duration ?? double.PositiveInfinity, ascending),
        DeveloperNetworkColumn.Latency => requests.Order(r => Latency(r) ?? double.PositiveInfinity, ascending),
        DeveloperNetworkColumn.Cookies or DeveloperNetworkColumn.SetCookies =>
            requests.Order(request => CookieCount(request, column), ascending),
        _ => requests.Order(request => Value(request, column), ascending, StringComparer.CurrentCultureIgnoreCase)
    };

    // LINQ's stable ordering preserves capture order for ties in either direction.
    internal static IEnumerable<DeveloperNetworkRequest> Order<T>(this IEnumerable<DeveloperNetworkRequest> requests,
        Func<DeveloperNetworkRequest, T> value, bool ascending, IComparer<T>? comparer = null) =>
        ascending ? requests.OrderBy(value, comparer) : requests.OrderByDescending(value, comparer);
}
