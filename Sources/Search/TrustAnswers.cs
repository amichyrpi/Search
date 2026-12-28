namespace Search.Core;

/// <summary>
/// Coalesces certificate questions on the UI thread. Scope one instance to
/// a browsing context. Agent WebViews always reject certificate errors.
/// </summary>
internal sealed class TrustAnswers
{
    internal static readonly TimeSpan Lingers = TimeSpan.FromSeconds(5);
    private readonly Dictionary<(Guid Tab, string Certificate), List<Action<bool>>> waiting = [];
    private readonly Dictionary<string, DateTimeOffset> accepted = [];
    private readonly Dictionary<string, DateTimeOffset> refused = [];

    private static string Host(string certificate) => certificate.Split('|', 2)[0];

    // True means the caller owns the prompt. Otherwise the callback takes
    // either a recent answer or the answer to an existing question.
    internal bool Join(string certificate, Guid tab, Action<bool> reply, DateTimeOffset now)
    {
        Expire(refused, now);
        Expire(accepted, now);
        var host = Host(certificate);
        if (host.Length == 0 || certificate.Length <= host.Length + 1 || refused.ContainsKey(host))
        {
            reply(false);
            return false;
        }
        if (accepted.ContainsKey(certificate))
        {
            reply(true);
            return false;
        }
        if (waiting.TryGetValue((tab, certificate), out var others))
        {
            others.Add(reply);
            return false;
        }
        waiting.Add((tab, certificate), [reply]);
        return true;
    }

    internal void Answer(string certificate, Guid tab, bool ok, DateTimeOffset now)
    {
        // A dismissed or already answered prompt cannot seed a new acceptance.
        if (!waiting.Remove((tab, certificate), out var replies)) return;
        if (ok) accepted[certificate] = now;
        else
        {
            var host = Host(certificate);
            refused[host] = now;
            foreach (var key in waiting.Keys.Where(k => k.Tab == tab && Host(k.Certificate) == host).ToArray())
                if (waiting.Remove(key, out var others)) replies.AddRange(others);
        }
        foreach (var reply in replies) reply(ok);
    }

    private static void Expire(Dictionary<string, DateTimeOffset> answers, DateTimeOffset now)
    {
        foreach (var (key, at) in answers)
            if (now < at || now - at >= Lingers) answers.Remove(key);
    }
}
