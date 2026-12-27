using System.Globalization;
using System.Text.Json;

namespace Search.Core;

// CDP reports monotonic seconds for requestTime and millisecond offsets for individual phases.
public sealed record DeveloperResourceTiming(double Base, double? DnsStart, double? DnsEnd,
    double? ConnectStart, double? ConnectEnd, double? SslStart, double? SslEnd,
    double SendStart, double? SendEnd, double? Headers)
{
    internal static DeveloperResourceTiming? Read(JsonElement timing)
    {
        double? Offset(string key) => timing.Number(key) is >= 0 and var value ? value : null;
        return timing.Number("requestTime") is > 0 and double origin && Offset("sendStart") is double send
            ? new(origin, Offset("dnsStart"), Offset("dnsEnd"), Offset("connectStart"), Offset("connectEnd"),
                Offset("sslStart"), Offset("sslEnd"), send, Offset("sendEnd"), Offset("receiveHeadersEnd"))
            : null;
    }

    public double Sent => Base + SendStart / 1000;
    public double? Received => Base + Headers / 1000;
}

public enum NetworkPhase { BeforeSend, Waiting, Receiving, Total }
public readonly record struct NetworkSegment(NetworkPhase Phase, double Start, double End);
public sealed record NetworkTimingPhase(string Section, string Label, double Start, double End);
public sealed record NetworkServerMetric(string Name, string Description, double? Duration);

public readonly record struct DeveloperNetworkTiming
{
    public double Origin { get; }
    public double Span { get; }
    public double End => Origin + Span;

    public DeveloperNetworkTiming(double origin, double span) =>
        (Origin, Span) = (origin, Math.Max(.000001, span));

    public DeveloperNetworkTiming(IEnumerable<DeveloperNetworkRequest> requests, params double[] marks)
    {
        var first = double.PositiveInfinity;
        var last = double.NegativeInfinity;
        foreach (var request in requests)
        {
            if (request.Started is not double start) continue;
            first = Math.Min(first, start);
            last = Math.Max(last, Math.Max(start, request.Ended ?? request.Received ?? start));
        }
        foreach (var mark in marks)
            if (mark >= first && mark - first < 600) last = Math.Max(last, mark);
        Origin = double.IsFinite(first) ? first : 0;
        Span = double.IsFinite(last - first) ? Math.Max(.1, last - first) : .1;
    }

    public double Time(double fraction) => Origin + Math.Clamp(fraction, 0, 1) * Span;
    public double Fraction(double time) => double.IsFinite(time) ? Math.Clamp((time - Origin) / Span, 0, 1) : 0;
    public bool Overlaps(DeveloperNetworkRequest request) => request.Started is double start &&
        start <= End && Math.Max(start, request.Ended ?? request.Received ?? double.PositiveInfinity) >= Origin;

    public IEnumerable<(double Offset, double Fraction)> Ticks(double width)
    {
        var wanted = Span / Math.Max(2, (int)(width / 67));
        var power = Math.Pow(10, Math.Floor(Math.Log10(wanted)));
        var interval = new[] { 1, 2, 5, 10 }.FirstOrDefault(n => n * power >= wanted, 10) * power;
        for (var index = 0; index * interval <= Span; index++)
            yield return (index * interval, index * interval / Span);
    }

    public static IEnumerable<NetworkSegment> Segments(DeveloperNetworkRequest request)
    {
        if (request.Started is not double start) yield break;
        var finish = request.Ended >= start ? request.Ended : null;
        if (request.Received is not double response || response < start || response > finish)
        {
            yield return new(NetworkPhase.Total, start, finish ?? start);
            yield break;
        }
        if (request.Timing?.Sent is double sent && sent > start && sent < response)
        {
            yield return new(NetworkPhase.BeforeSend, start, sent);
            start = sent;
        }
        yield return new(NetworkPhase.Waiting, start, response);
        if (finish is double end && end > response) yield return new(NetworkPhase.Receiving, response, end);
    }

    public static IReadOnlyList<NetworkTimingPhase> Phases(DeveloperNetworkRequest request)
    {
        const string schedule = "Resource scheduling", connection = "Connection start", exchange = "Request/Response";
        const string waiting = "Waiting for server response", download = "Content download";
        if (request.Started is not double start) return [];
        var phases = new List<NetworkTimingPhase>();
        if (request.Timing is not { } timing)
        {
            foreach (var segment in Segments(request))
            {
                if (segment.Phase == NetworkPhase.Total) continue;
                var stalled = segment.Phase == NetworkPhase.BeforeSend;
                Add(stalled ? schedule : exchange, stalled ? "Stalled" : segment.Phase == NetworkPhase.Waiting ? waiting : download,
                    (segment.Start - start) * 1000, (segment.End - start) * 1000);
            }
            return phases;
        }
        var offset = (timing.Base - start) * 1000;
        var sent = offset + timing.SendStart;
        var sentEnd = timing.SendEnd >= timing.SendStart ? offset + timing.SendEnd.Value : sent;
        var response = (request.Received - start) * 1000;
        var end = (request.Ended - start) * 1000;
        Add(schedule, "Queueing", 0, Math.Max(0, offset));
        Add(schedule, "Stalled", Math.Max(0, offset), offset + (timing.DnsStart ?? timing.ConnectStart ?? timing.SendStart));
        Add(connection, "DNS lookup", offset + timing.DnsStart, offset + timing.DnsEnd);
        Add(connection, "Initial connection", offset + timing.ConnectStart, offset + timing.ConnectEnd);
        Add(connection, "SSL", offset + timing.SslStart, offset + (timing.SslEnd ?? timing.ConnectEnd));
        Add(exchange, "Request sent", sent, sentEnd);
        Add(exchange, waiting, sentEnd, response ?? end);
        Add(exchange, download, response, end);
        return phases;

        void Add(string section, string label, double? from, double? to)
        {
            if (from is double low && to is double high && high >= low)
                phases.Add(new(section, label, low, high));
        }
    }

    public static IEnumerable<NetworkServerMetric> ServerTiming(IEnumerable<DeveloperNetworkHeader> headers)
    {
        foreach (var header in headers.Where(h => h.Name.Equals("Server-Timing", StringComparison.OrdinalIgnoreCase)))
        foreach (var entry in Split(header.Value, ','))
        {
            using var parts = Split(entry, ';').GetEnumerator();
            if (!parts.MoveNext() || parts.Current.Length == 0) continue;
            var name = parts.Current;
            string description = "";
            double? duration = null;
            while (parts.MoveNext())
            {
                var pair = parts.Current.Split('=', 2, StringSplitOptions.TrimEntries);
                if (pair.Length != 2) continue;
                var value = pair[1].Trim('"');
                if (pair[0].Equals("desc", StringComparison.OrdinalIgnoreCase)) description = value;
                if (pair[0].Equals("dur", StringComparison.OrdinalIgnoreCase) &&
                    double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var ms) && double.IsFinite(ms))
                    duration = ms;
            }
            yield return new(name, description, duration);
        }

        static IEnumerable<string> Split(string text, char delimiter)
        {
            var quoted = false;
            var start = 0;
            for (var i = 0; i < text.Length; i++)
            {
                if (quoted && text[i] == '\\') { i++; continue; }
                if (text[i] == '"') quoted = !quoted;
                if (quoted || text[i] != delimiter) continue;
                yield return text[start..i].Trim();
                start = i + 1;
            }
            yield return text[start..].Trim();
        }
    }

    // The release's HSL palette converted to 8-bit sRGB.
    public static int ResourceColor(DeveloperNetworkRequest request)
    {
        if (request.MimeType?.StartsWith("application/wasm", StringComparison.OrdinalIgnoreCase) == true) return 0x8cd9d2;
        if (request.MimeType?.StartsWith("application/manifest+json", StringComparison.OrdinalIgnoreCase) == true ||
            request.Address?.AbsolutePath.EndsWith(".webmanifest", StringComparison.OrdinalIgnoreCase) == true) return 0xb3b3b3;
        return request.Type.ToLowerInvariant() switch
        {
            "document" => 0x99c4ff,
            "stylesheet" => 0xceabed,
            "script" => 0xffce99,
            "xhr" or "fetch" => 0xfff399,
            "image" or "media" or "audio" or "video" => 0xcce6b3,
            "font" => 0xffa799,
            _ => 0xb3b3b3
        };
    }
}

public enum NetworkDrag { Choose, Lower, Upper, Slide }

public readonly record struct NetworkOverviewDrag(DeveloperNetworkTiming Scale, DeveloperNetworkTiming? Selection,
    double Width, double Start)
{
    public NetworkDrag Mode
    {
        get
        {
            if (Selection is not { } range) return NetworkDrag.Choose;
            var left = Start - Scale.Fraction(range.Origin) * Width;
            var right = Scale.Fraction(range.End) * Width - Start;
            if (Math.Min(Math.Abs(left), Math.Abs(right)) <= 5)
                return Math.Abs(left) <= Math.Abs(right) ? NetworkDrag.Lower : NetworkDrag.Upper;
            return left > 0 && right > 0 ? NetworkDrag.Slide : NetworkDrag.Choose;
        }
    }

    public DeveloperNetworkTiming? Move(double x)
    {
        if (Width < 1 || (Mode == NetworkDrag.Choose && Math.Abs(x - Start) < 3)) return Selection;
        var anchor = Start;
        if (Selection is { } range)
        {
            if (Mode == NetworkDrag.Slide)
            {
                var length = Math.Min(Scale.Span, range.Span);
                var delta = (x - Start) / Width * Scale.Span;
                return new(Math.Clamp(range.Origin + delta, Scale.Origin, Math.Max(Scale.Origin, Scale.End - length)), length);
            }
            if (Mode == NetworkDrag.Lower) anchor = Scale.Fraction(range.End) * Width;
            if (Mode == NetworkDrag.Upper) anchor = Scale.Fraction(range.Origin) * Width;
        }
        var low = Math.Clamp(Math.Min(x, anchor), 0, Width - 1);
        var high = Math.Clamp(Math.Max(x, anchor), low + 1, Width);
        return new(Scale.Time(low / Width), (high - low) / Width * Scale.Span);
    }
}
