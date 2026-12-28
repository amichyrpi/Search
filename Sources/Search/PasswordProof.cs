namespace Search.Core;

public sealed class SavedLogin
{
    public SavedLogin(string userName, string password)
    {
        UserName = userName;
        Password = password;
    }

    public string UserName { get; }
    public string Password { get; }

    public bool IsValid => UserName is { Length: <= 512 } && Password is { Length: > 0 and <= 4096 } &&
        UserName.IndexOfAny(['\0', '\r', '\n']) < 0 && Password.IndexOfAny(['\0', '\r', '\n']) < 0;
}

public sealed record SavedLoginSite
{
    private SavedLoginSite(string profile, string origin)
    {
        Profile = profile;
        Origin = origin;
    }

    public string Profile { get; }
    public string Origin { get; }
    public HttpAuthSpace? Http { get; private init; }
    public string StorageScope => Http == null ? Origin :
        "HTTP authentication\n" + Origin + "\n" + Http.Method + "\n" + Http.Realm;

    public static SavedLoginSite? ForHttp(string profile, HttpAuthSpace space, Uri? page, bool regular)
    {
        if (!space.CanRemember(page, regular) || space.Method is not ("BASIC" or "DIGEST" or "NTLM") ||
            space.Realm is { Length: 0 or > 8192 } || space.Realm?.Any(char.IsControl) == true ||
            For(profile, page, regular) is not { } site) return null;
        return site with { Http = space };
    }

    public static SavedLoginSite? For(string profile, Uri? page, bool regular)
    {
        if (!regular || string.IsNullOrEmpty(profile) || page?.IsAbsoluteUri != true ||
            page.Scheme != Uri.UriSchemeHttps || page.UserInfo.Length != 0 ||
            page.HostNameType is not (UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6))
            return null;

        var host = page.IdnHost.ToLowerInvariant();
        if (page.HostNameType == UriHostNameType.IPv6) host = "[" + host.Trim('[', ']') + "]";
        return new(profile, "https://" + host + (page.IsDefaultPort ? "" : ":" + page.Port));
    }
}

public interface ISavedLoginStore
{
    bool Contains(SavedLoginSite site);
    SavedLogin? Read(SavedLoginSite site);
    void Save(SavedLoginSite site, SavedLogin login);
    void Remove(SavedLoginSite site);
}

public enum SavedLoginFillResult
{
    Filled,
    Unavailable,
    VerificationFailed,
    SiteChanged,
    FieldsChanged,
    Cancelled
}

public sealed class PasswordProof
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(1);
    private readonly object gate = new();
    private readonly TimeProvider clock;
    private object? verifiedWindow;
    private long verifiedAt;
    private WeakReference<object>? cardWindow;
    private SavedLoginSite? cardSite;
    private long cardVerifiedAt;
    private long generation;
    private bool verifying;
    private bool sessionAvailable = true;

    public event Action? SessionUnavailable;

    public PasswordProof(TimeProvider? clock = null) => this.clock = clock ?? TimeProvider.System;

    public void Invalidate()
    {
        lock (gate) Clear();
    }

    public void SetSessionAvailable(bool available)
    {
        lock (gate)
        {
            sessionAvailable = available;
            Clear();
        }
        if (!available) SessionUnavailable?.Invoke();
    }

    // Managing secrets always asks again. A fill's proof does not authorize management,
    // and a management prompt does not populate the fill cache.
    public async Task<bool> ManageAsync(Func<bool> isCurrent, Func<Task<bool>> verify, Action use)
    {
        if (!isCurrent()) return false;
        long requestGeneration;
        lock (gate)
        {
            if (!sessionAvailable || verifying) return false;
            requestGeneration = generation;
            verifying = true;
        }

        try
        {
            if (!await verify()) return false;
            lock (gate)
            {
                if (generation != requestGeneration || !isCurrent()) return false;
                use();
                return true;
            }
        }
        finally
        {
            lock (gate) verifying = false;
        }
    }

    // A card selection can reuse the biometric prompt only. The checkout
    // form and the document are checked again on every explicit selection.
    public Task<bool> CardFillAsync(object window, SavedLoginSite site, Func<bool> isCurrent,
        Func<Task<bool>> verify, Func<Task<bool>> checkFields, Action use)
    {
        if (site.Http != null) return Task.FromResult(false);
        bool FreshCard() => cardSite == site && cardWindow != null && cardWindow.TryGetTarget(out var last) &&
            ReferenceEquals(last, window) && clock.GetElapsedTime(cardVerifiedAt) < Lifetime;
        bool reuse = false;
        return ManageAsync(() => isCurrent() && (!reuse || FreshCard()), async () =>
        {
            lock (gate) reuse = FreshCard();
            return (reuse || await verify()) && isCurrent() && await checkFields();
        }, () =>
        {
            if (!reuse)
            {
                cardWindow = new(window);
                cardSite = site;
                cardVerifiedAt = clock.GetTimestamp();
            }
            use();
        });
    }

    private void Clear()
    {
        cardSite = null;
        cardWindow = null;
        verifiedWindow = null;
        generation++;
    }

    public Task<SavedLoginFillResult> FillAsync(SavedLoginSite site, object window, bool requireProof,
        Func<bool> isCurrent, Func<Task<bool>> verify, ISavedLoginStore store, Func<SavedLogin, Task<bool>> fill) =>
        FillAsync(window, requireProof, isCurrent, verify, () => store.Contains(site), () => store.Read(site), fill);

    public async Task<SavedLoginFillResult> FillAsync(object window, bool requireProof,
        Func<bool> isCurrent, Func<Task<bool>> verify, Func<bool> contains, Func<SavedLogin?> read,
        Func<SavedLogin, Task<bool>> fill)
    {
        if (!isCurrent()) return SavedLoginFillResult.SiteChanged;
        if (!contains()) return SavedLoginFillResult.Unavailable;

        long requestGeneration;
        bool requestProof;
        lock (gate)
        {
            if (!sessionAvailable || verifying) return SavedLoginFillResult.VerificationFailed;
            requestGeneration = generation;
            requestProof = requireProof && !Fresh(window);
            if (requestProof) verifying = true;
        }

        if (requestProof)
        {
            try
            {
                if (!await verify()) return SavedLoginFillResult.VerificationFailed;
                lock (gate)
                {
                    if (generation != requestGeneration || !isCurrent()) return SavedLoginFillResult.SiteChanged;
                    verifiedWindow = window;
                    verifiedAt = clock.GetTimestamp();
                }
            }
            finally
            {
                lock (gate) verifying = false;
            }
        }

        Task<bool> filling;
        lock (gate)
        {
            if (generation != requestGeneration || !sessionAvailable || !isCurrent())
                return SavedLoginFillResult.SiteChanged;
            if (requireProof && !Fresh(window)) return SavedLoginFillResult.VerificationFailed;
            if (read() is not { IsValid: true } login) return SavedLoginFillResult.Unavailable;
            if (generation != requestGeneration || !sessionAvailable || !isCurrent())
                return SavedLoginFillResult.SiteChanged;
            filling = fill(login);
        }
        return await filling ? SavedLoginFillResult.Filled : SavedLoginFillResult.FieldsChanged;
    }

    private bool Fresh(object window) =>
        ReferenceEquals(verifiedWindow, window) && clock.GetElapsedTime(verifiedAt) < Lifetime;
}
