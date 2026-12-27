namespace Search.Core;

public sealed class DNSRetry
{
    public const string Trying = "Couldn't find this site. Trying again…";
    public const string GaveUp = "Couldn't find this site.\nCheck the address or your connection.";

    public static TimeSpan? Delay(int done) => done switch
    {
        0 => TimeSpan.FromSeconds(1),
        1 => TimeSpan.FromSeconds(3),
        2 => TimeSpan.FromSeconds(8),
        _ => null
    };

    public static bool MayRetry(Uri url, string? method, bool form, bool guessed, bool known) =>
        url is { IsAbsoluteUri: true, Scheme: "http" or "https", UserInfo.Length: 0 } &&
        url.IdnHost.Split('.', StringSplitOptions.RemoveEmptyEntries).Length >= 2 &&
        (method?.ToUpperInvariant() is null or "GET" or "HEAD") && !form && (!guessed || known);

    public int Done { get; private set; }
    public TimeSpan? NextWait { get; private set; }
    public bool WaitingForSight { get; private set; }
    public bool Pending => NextWait != null;
    public bool IsFailedAddress(Uri address) => target?.AbsoluteUri == address.AbsoluteUri;
    private Uri? target;
    private bool eligible;

    public void Going(Uri address)
    {
        if (target?.AbsoluteUri != address.AbsoluteUri) Stop();
        NextWait = null;
        WaitingForSight = false;
    }

    public void Stop()
    {
        target = null;
        eligible = WaitingForSight = false;
        NextWait = null;
        Done = 0;
    }

    public string Failed(Uri address, string? method, bool form, bool guessed, bool known, bool visible)
    {
        Going(address);
        var allowed = MayRetry(address, method, form, guessed, known);
        eligible = target == null ? allowed : eligible && allowed;
        target = address;
        NextWait = eligible ? Delay(Done) : null;
        WaitingForSight = Pending && !visible;
        return Pending ? Trying : GaveUp;
    }

    public Uri? Fire(bool visible)
    {
        if (!Pending) return null;
        WaitingForSight = !visible;
        if (!visible) return null;
        NextWait = null;
        Done++;
        return target;
    }
}
