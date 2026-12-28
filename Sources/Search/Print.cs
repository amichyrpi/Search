namespace Search.Core;

public sealed partial class Tab
{
    internal PrintRequests PrintRequests { get; } = new();
}

// Only page-initiated printing is rate limited. A fresh document on the same origin
// keeps its tab's history. A visit elsewhere discards it, even if it never prints.
internal sealed class PrintRequests
{
    private string? origin;
    private long? cancelledAt;
    private object? pending;
    internal bool Blocked { get; private set; }

    internal void Committed(Uri? address)
    {
        Retire();
        var next = address is { IsAbsoluteUri: true }
            ? address.GetComponents(UriComponents.SchemeAndServer, UriFormat.UriEscaped) : null;
        if (next == origin) return;
        origin = next;
        cancelledAt = null;
        Blocked = false;
    }

    internal object? Begin()
    {
        if (Blocked || pending != null) return null;
        return pending = new object();
    }

    internal void Retire() => pending = null;

    internal bool Complete(object ticket, bool accepted, long now)
    {
        if (ticket != pending) return false;
        pending = null;
        if (accepted) return true;
        Blocked = cancelledAt is { } last && now - last is >= 0 and < 10_000;
        cancelledAt = now;
        return false;
    }
}
