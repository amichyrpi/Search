namespace Search.Core;

internal sealed class TypedAddressNavigation
{
    internal sealed record Submission(Uri Address, DateTimeOffset At);

    private (Uri Request, Submission Source)? issued;
    private (ulong Id, Submission Source)? loading;

    internal void Issue(Uri request, Submission? source)
    {
        loading = null;
        issued = source == null ? null : (request, source);
    }

    internal void Starting(Uri? request, ulong id, bool redirected, bool browserDocument)
    {
        // WebView2 gives server redirects the same navigation ID.
        if (redirected) return;
        loading = browserDocument && request != null && issued is { } sent &&
            Uri.Compare(sent.Request, request, UriComponents.AbsoluteUri, UriFormat.UriEscaped, StringComparison.Ordinal) == 0
            ? (id, sent.Source) : null;
        issued = null;
    }

    internal Submission? Complete(ulong id, DateTimeOffset now)
    {
        if (loading is not { } current || current.Id != id) return null;
        loading = null;
        return now - current.Source.At < TimeSpan.FromSeconds(30) ? current.Source : null;
    }
}
