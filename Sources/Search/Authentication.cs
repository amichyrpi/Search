using System.Text;
using System.Text.RegularExpressions;

namespace Search.Core;

public sealed record HttpAuthSpace(string Origin, string Method, string? Realm)
{
    private static readonly Regex Parameter = new(
        """\G\s*([!#$%&'*+.^_|~0-9A-Za-z-]+)\s*=\s*(?:"((?:[^"\\]|\\.)*)"|([!#$%&'*+.^_|~0-9A-Za-z-]+))\s*(,|$)""",
        RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    public static HttpAuthSpace? Parse(Uri? server, string challenge, bool proxy = false)
    {
        if (proxy || server?.IsAbsoluteUri != true || server.Scheme is not ("http" or "https") ||
            server.UserInfo.Length != 0 || server.Port <= 0 ||
            server.HostNameType is not (UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6) ||
            challenge.Length is 0 or > 8192 || challenge.Any(c => char.IsControl(c) && c != '\t')) return null;
        var host = server.IdnHost.ToLowerInvariant();
        if (server.HostNameType == UriHostNameType.IPv6) host = "[" + host.Trim('[', ']') + "]";
        var origin = server.Scheme + "://" + host + (server.IsDefaultPort ? "" : ":" + server.Port);
        var parts = challenge.Trim().Split([' ', '\t'], 2, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return null;
        var method = parts[0].ToUpperInvariant();
        if (method is not ("BASIC" or "DIGEST" or "NTLM")) return null;
        string? realm = null;
        if (parts.Length == 2 && method != "NTLM")
        {
            var parameters = parts[1];
            try
            {
                for (var start = 0; start < parameters.Length;)
                {
                    var match = Parameter.Match(parameters, start);
                    if (!match.Success) return null;
                    start += match.Length;
                    if (start == parameters.Length && match.Groups[4].Length != 0) return null;
                    if (!match.Groups[1].Value.Equals("realm", StringComparison.OrdinalIgnoreCase)) continue;
                    if (realm != null) return null;
                    var raw = match.Groups[2].Success ? match.Groups[2].Value : match.Groups[3].Value;
                    var text = new StringBuilder();
                    for (var i = 0; i < raw.Length; i++)
                    {
                        if (raw[i] == '\\') i++;
                        text.Append(raw[i]);
                    }
                    realm = text.ToString();
                }
            }
            catch (RegexMatchTimeoutException) { return null; }
        }
        return new(origin, method, string.IsNullOrEmpty(realm) ? null : realm);
    }

    public bool CanRemember(Uri? page, bool regular) => regular && page?.IsAbsoluteUri == true &&
        page.Scheme == "https" && Parse(page, Method)?.Origin == Origin;
}

public sealed record ClientIdentity(string Fingerprint, string Name, string Issuer, DateTime ValidFrom, DateTime ValidTo)
{
    public string Label => $"{Name} — issued by {Issuer}, expires {ValidTo:d} · {Fingerprint[^Math.Min(12, Fingerprint.Length)..]}";

    public static ClientIdentity[] Eligible(IEnumerable<ClientIdentity> offered, DateTime now) =>
        offered.Where(c => c.ValidFrom <= now && now < c.ValidTo && c.Fingerprint.Length > 0)
            .DistinctBy(c => c.Fingerprint).ToArray();
}

// Keep only a public certificate fingerprint. The engine must offer that same
// identity for the new request before it can be used again.
public sealed class ClientCertificateChoices
{
    private readonly Dictionary<(string Profile, string Host, int Port), string> selected = [];

    public void Remember(string profile, string host, int port, ClientIdentity identity) =>
        selected[(profile, host.ToLowerInvariant(), port)] = identity.Fingerprint;

    public ClientIdentity? Recall(string profile, string host, int port, IEnumerable<ClientIdentity> offered) =>
        selected.TryGetValue((profile, host.ToLowerInvariant(), port), out var id)
            ? offered.FirstOrDefault(c => c.Fingerprint == id) : null;
}
