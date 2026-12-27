using System.Text;
using System.Text.Json;

namespace Search.Core;

public sealed record DeveloperNetworkHeader(string Name, string Value)
{
    internal static DeveloperNetworkHeader[] Read(JsonElement headers) =>
        headers.ValueKind == JsonValueKind.Object
            ? headers.EnumerateObject().Where(header => header.Value.ValueKind == JsonValueKind.String)
                .SelectMany(header => header.Value.GetString()!.Split('\n')
                    .Select(value => new DeveloperNetworkHeader(header.Name, value.TrimEnd('\r')))).ToArray()
            : [];
}

public static class DeveloperNetworkDetails
{
    public static string Describe(DeveloperNetworkRequest request)
    {
        var text = new StringBuilder();
        text.AppendLine(request.Url);
        text.AppendLine("Request method: " + request.Method);
        text.AppendLine("Status: " + DeveloperNetworkColumns.Status(request) +
            (string.IsNullOrEmpty(request.StatusText) ? "" : " " + request.StatusText));
        if (request.Failure is { } failure) text.AppendLine(failure);
        if (!string.IsNullOrEmpty(request.ReferrerPolicy)) text.AppendLine("Referrer policy: " + request.ReferrerPolicy);
        if (!string.IsNullOrEmpty(request.Protocol)) text.AppendLine("Protocol: " + request.Protocol);
        if (!string.IsNullOrEmpty(request.Initiator)) text.AppendLine("Initiator: " + request.Initiator);
        if (request.Cached) text.AppendLine("Served from cache");
        if (request.FromServiceWorker) text.AppendLine("Served by a service worker");
        AppendHeaders("Response headers", request.ResponseHeaders);
        AppendHeaders("Request headers", request.RequestHeaders);
        return text.ToString().TrimEnd('\r', '\n');

        void AppendHeaders(string label, IReadOnlyList<DeveloperNetworkHeader> headers)
        {
            if (headers.Count == 0) return;
            text.AppendLine().AppendLine(label);
            foreach (var header in headers) text.AppendLine(header.Name + ": " + header.Value);
        }
    }
}
