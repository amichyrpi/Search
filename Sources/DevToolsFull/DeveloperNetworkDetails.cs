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
    public static string Describe(DeveloperNetworkRequest request, IEnumerable<DeveloperNetworkRequest>? recording = null)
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
        if (request.Type == "WebSocket" || request.IsEventSource)
            text.AppendLine($"Messages: {request.Messages.Total} (select Messages to inspect)");
        AppendHeaders("Response headers", request.ResponseHeaders);
        AppendHeaders("Request headers", request.RequestHeaders);
        foreach (var section in DeveloperNetworkTiming.Phases(request).GroupBy(p => p.Section))
        {
            text.AppendLine().AppendLine(section.Key);
            foreach (var phase in section)
                text.AppendLine($"{phase.Label}: {phase.End - phase.Start:0.##} ms (+{phase.Start:0.##} ms)");
        }
        foreach (var metric in DeveloperNetworkTiming.ServerTiming(request.ResponseHeaders))
            text.AppendLine($"Server timing: {metric.Name}" + (metric.Duration is double ms ? $" {ms:0.##} ms" : "") +
                (metric.Description.Length > 0 ? $" ({metric.Description})" : ""));
        if (recording != null)
        {
            text.AppendLine().AppendLine("Request initiator chain");
            foreach (var step in new DeveloperNetworkInitiators(recording).Chain(request))
                text.Append(' ', step.Depth * 2).Append(step.Current ? "> " : "  ").AppendLine(step.Url);
        }
        return text.ToString().TrimEnd('\r', '\n');

        void AppendHeaders(string label, IReadOnlyList<DeveloperNetworkHeader> headers)
        {
            if (headers.Count == 0) return;
            text.AppendLine().AppendLine(label);
            foreach (var header in headers) text.AppendLine(header.Name + ": " + header.Value);
        }
    }
}
