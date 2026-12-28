namespace Search.Core;

public sealed class DeveloperConsoleHistory
{
    private const int Limit = 300;
    private readonly List<string> entries = [];

    public void Remember(string expression)
    {
        var entry = expression.Length > 20_000 ? expression[..20_000] : expression;
        if (string.IsNullOrWhiteSpace(entry) || (entries.Count > 0 && entries[^1] == entry)) return;
        if (entries.Count == Limit) entries.RemoveAt(0);
        entries.Add(entry);
    }

    internal string? Complete(string prefix) => prefix.Length == 0 || prefix.Contains('\n') ? null :
        entries.LastOrDefault(entry => entry.Length > prefix.Length &&
            entry.StartsWith(prefix, StringComparison.Ordinal) && !entry.Contains('\n'));

    internal string[] Snapshot() => entries.ToArray();
}
