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

    internal string[] Snapshot() => entries.ToArray();
}
