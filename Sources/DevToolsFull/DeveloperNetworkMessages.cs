using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Search.Core;

public enum DeveloperMessageKind { Sent, Received, Error }

public sealed record DeveloperNetworkMessage(long Id, DeveloperMessageKind Kind, int? Opcode, string Data,
    int Length, double? Time, string? EventId, string? EventName, bool Truncated)
{
    public string Summary => Opcode switch
    {
        2 => "Binary Message",
        8 => "Connection Close Message",
        9 => "Ping Message",
        10 => "Pong Message",
        _ => Data.Replace('\r', ' ').Replace('\n', ' ')
    };

    public string Direction => Kind switch { DeveloperMessageKind.Sent => "↑ Send", DeveloperMessageKind.Error => "Error", _ => "↓ Receive" };
    public string Clock => Time is >= -62135596800 and < 253402300799 and double time
        ? DateTimeOffset.UnixEpoch.AddSeconds(time).ToLocalTime().ToString("HH:mm:ss.fff") : "";

    public string Preview()
    {
        if (Opcode == 2)
        {
            try
            {
                var bytes = Convert.FromBase64String(Data);
                var output = new StringBuilder();
                for (var i = 0; i < Math.Min(4096, bytes.Length); i++)
                {
                    if (i % 16 == 0) output.Append(i == 0 ? "" : "\n").Append(i.ToString("x8")).Append(' ');
                    output.Append(' ').Append(bytes[i].ToString("x2"));
                }
                return output.ToString();
            }
            catch (FormatException) { return Data; }
        }
        try { return DeveloperJsonRow.Parse(Data, "application/json")?.Pretty() ?? Data; }
        catch (InvalidDataException) { return Data; }
    }
}

// One linked list per recording tracks the age of retained frames across all sockets and event streams.
// A request can drop its own oldest message in constant time without leaving a stale reference in that list.
public sealed class DeveloperNetworkMessages
{
    internal sealed class Budget
    {
        internal readonly LinkedList<DeveloperNetworkMessages> Order = new();
        internal long Characters;
    }

    private readonly Queue<(DeveloperNetworkMessage Frame, LinkedListNode<DeveloperNetworkMessages> Node)> messages = new();
    public IEnumerable<DeveloperNetworkMessage> Items => messages.Select(pair => pair.Frame);
    public long Total { get; private set; }
    public long Dropped => Total - messages.Count;

    internal void Add(Budget budget, bool events, DeveloperMessageKind kind, int? opcode, string data, double? time,
        string? eventId = null, string? eventName = null, int? payloadLength = null, bool imported = false)
    {
        var limit = imported ? 16_384 : 65_536;
        var length = payloadLength ?? (opcode == 2 ? Math.Max(0, data.Length / 4 * 3 -
            (data.EndsWith("==", StringComparison.Ordinal) ? 2 : data.EndsWith('=') ? 1 : 0)) : Encoding.UTF8.GetByteCount(data));
        var frame = new DeveloperNetworkMessage(++Total, kind, opcode, Prefix(data, limit), length, time,
            eventId == null ? null : Prefix(eventId, limit), eventName == null ? null : Prefix(eventName, limit),
            data.Length > limit || eventId?.Length > limit || eventName?.Length > limit);
        messages.Enqueue((frame, budget.Order.AddLast(this)));
        budget.Characters += Characters(frame);
        if (messages.Count > (events ? 512 : 2000)) Drop(budget);
        while (budget.Characters > 8 * 1024 * 1024 || budget.Order.Count > 32_768)
            budget.Order.First!.Value.Drop(budget);
    }

    internal void Clear(Budget budget)
    {
        while (messages.Count > 0) Drop(budget);
    }

    private static string Prefix(string text, int limit) => text.Length <= limit ? text :
        text[..(char.IsHighSurrogate(text[limit - 1]) ? limit - 1 : limit)];

    private static int Characters(DeveloperNetworkMessage message) =>
        message.Data.Length + (message.EventId?.Length ?? 0) + (message.EventName?.Length ?? 0);

    private void Drop(Budget budget)
    {
        var (frame, node) = messages.Dequeue();
        budget.Characters -= Characters(frame);
        budget.Order.Remove(node);
    }

    public IReadOnlyList<DeveloperNetworkMessage> Filter(string expression, DeveloperMessageKind? kind = null, long after = 0)
    {
        Regex? pattern = null;
        if (expression.Length != 0)
        {
            try { pattern = new Regex(expression, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(10)); }
            catch (ArgumentException) { } // Treat an incomplete regular expression as literal text.
        }
        var result = new List<DeveloperNetworkMessage>();
        foreach (var frame in Items)
        {
            if (frame.Id <= after || kind != null && kind != frame.Kind) continue;
            if (expression.Length == 0) { result.Add(frame); continue; }
            var text = frame.EventId == null && frame.EventName == null ? frame.Data :
                string.Join(' ', new[] { frame.EventName, frame.EventId, frame.Data }.Where(value => value != null));
            try
            {
                if (pattern?.IsMatch(text) ?? text.Contains(expression, StringComparison.OrdinalIgnoreCase)) result.Add(frame);
            }
            catch (RegexMatchTimeoutException) { return []; }
        }
        return result;
    }

    internal void ReadHar(JsonElement entry, Budget budget)
    {
        var frames = entry.Field("_webSocketMessages");
        var events = frames.ValueKind != JsonValueKind.Array;
        if (events) frames = entry.Field("_eventSourceMessages");
        if (frames.ValueKind != JsonValueKind.Array) return;
        foreach (var frame in frames.EnumerateArray().Take(200))
            Add(budget, events, frame.Text("type") == "send" ? DeveloperMessageKind.Sent : DeveloperMessageKind.Received,
                events ? null : frame.Integer("opcode") ?? 1, frame.Text("data") ?? "", frame.Number("time"),
                events ? frame.Text("eventId") : null, events ? frame.Text("eventName") : null, imported: true);
    }
}
