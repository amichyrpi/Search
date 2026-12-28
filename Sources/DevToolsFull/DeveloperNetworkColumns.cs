using System.Globalization;

namespace Search.Core;

public enum DeveloperNetworkColumn
{
    Number, Name, Status, Method, Type, Size, Time, StartTime, ResponseTime, EndTime, TotalDuration, Latency
}

public sealed record DeveloperNetworkHeaderColumn(string Name, bool IsRequest)
{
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
    public static string Status(DeveloperNetworkRequest request) =>
        request.Status?.ToString(CultureInfo.InvariantCulture) ?? (request.IsRunning ? "(pending)" : "(failed)");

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
        DeveloperNetworkColumn.Latency => requests.Order(r => r.Received - r.Started is >= 0 and double seconds
            ? seconds : double.PositiveInfinity, ascending),
        _ => requests.Order(request => request.Name, ascending, StringComparer.CurrentCultureIgnoreCase)
    };

    // LINQ's stable ordering preserves capture order for ties in either direction.
    internal static IEnumerable<DeveloperNetworkRequest> Order<T>(this IEnumerable<DeveloperNetworkRequest> requests,
        Func<DeveloperNetworkRequest, T> value, bool ascending, IComparer<T>? comparer = null) =>
        ascending ? requests.OrderBy(value, comparer) : requests.OrderByDescending(value, comparer);
}
