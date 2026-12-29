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
        var policy = request.ReferrerPolicy ?? request.RequestHeaders.Concat(request.ResponseHeaders)
            .FirstOrDefault(h => h.Name.Equals("referrer-policy", StringComparison.OrdinalIgnoreCase))?.Value;
        if (!string.IsNullOrEmpty(policy)) text.AppendLine("Referrer policy: " + policy);
        if (!string.IsNullOrEmpty(request.RemoteAddress)) text.AppendLine("Remote address: " + request.RemoteAddress);
        if (!string.IsNullOrEmpty(request.Protocol)) text.AppendLine("Protocol: " + request.Protocol);
        if (request.ConnectionId is { } connection) text.AppendLine("Connection ID: " + connection);
        if (!string.IsNullOrEmpty(request.Priority)) text.AppendLine("Priority: " + request.Priority);
        if (request.OverriddenContent || request.OverriddenHeaders)
            text.AppendLine("Local overrides: " + DeveloperNetworkColumns.Value(request, DeveloperNetworkColumn.HasOverrides));
        if (!string.IsNullOrEmpty(request.Initiator)) text.AppendLine("Initiator: " + request.Initiator);
        if (request.Cached) text.AppendLine("Served from cache");
        if (request.FromServiceWorker) text.AppendLine("Served by a service worker");
        if (request.Type == "WebSocket" || request.IsEventSource)
            text.AppendLine($"Messages: {request.Messages.Total} (select Messages to inspect)");
        AppendHeaders("Response headers", request.ResponseHeaders);
        AppendHeaders("Request headers", request.RequestHeaders);
        var timing = Timing(request);
        if (timing.Length != 0) text.AppendLine().AppendLine(timing);
        if (recording != null) text.AppendLine().AppendLine(Initiator(request, recording));
        return text.ToString().TrimEnd('\r', '\n');

        void AppendHeaders(string label, IReadOnlyList<DeveloperNetworkHeader> headers)
        {
            if (headers.Count == 0) return;
            text.AppendLine().AppendLine(label);
            foreach (var header in headers) text.AppendLine(header.Name + ": " + header.Value);
        }
    }

    public static string Timing(DeveloperNetworkRequest request, double? origin = null)
    {
        var text = new StringBuilder();
        var phases = DeveloperNetworkTiming.Phases(request);
        if (request.Started is double start && origin is double first)
        {
            var queued = Math.Max(0, (start - first) * 1000);
            var delay = phases.FirstOrDefault(p => p.Label == "Queueing")?.End ?? 0;
            text.AppendLine("Queued at " + DeveloperNetworkCookie.Duration(queued));
            text.AppendLine("Started at " + DeveloperNetworkCookie.Duration(queued + Math.Max(0, delay)));
        }
        foreach (var section in phases.GroupBy(p => p.Section))
        {
            text.AppendLine().AppendLine(section.Key);
            foreach (var phase in section)
                text.AppendLine($"{phase.Label}: {phase.End - phase.Start:0.##} ms (+{phase.Start:0.##} ms)");
        }
        foreach (var metric in DeveloperNetworkTiming.ServerTiming(request.ResponseHeaders))
            text.AppendLine($"Server timing: {metric.Name}" + (metric.Duration is double ms ? $" {ms:0.##} ms" : "") +
                (metric.Description.Length > 0 ? $" ({metric.Description})" : ""));
        return text.ToString().Trim();
    }

    public static string Initiator(DeveloperNetworkRequest request, IEnumerable<DeveloperNetworkRequest> recording,
        IReadOnlyList<DeveloperInitiatorFrame>? displayed = null)
    {
        var text = new StringBuilder();
        if (request.CallStack.Count > 0)
        {
            text.AppendLine("Request call stack");
            foreach (var frame in displayed ?? request.CallStack) text.AppendLine(frame.Text);
            text.AppendLine();
        }
        text.AppendLine("Request initiator chain");
        foreach (var step in new DeveloperNetworkInitiators(recording).Chain(request))
            text.Append(' ', step.Depth * 2).Append(step.Current ? "> " : "  ").AppendLine(step.Url);
        return text.ToString().TrimEnd('\r', '\n');
    }
}
