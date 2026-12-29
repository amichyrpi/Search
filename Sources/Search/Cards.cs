using Microsoft.Web.WebView2.Core;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Search.Windows;

internal sealed record AddressOffer(string Id, string Title, string Detail, Dictionary<string, string> Values);

internal sealed record SavedAddress
{
    private static readonly char[] LineBreaks = ['\r', '\n', '\v', '\f', '\u0085', '\u2028', '\u2029'];

    public Guid Id { get; init; } = Guid.NewGuid();
    public string Name { get; init; } = "";
    public string Organization { get; init; } = "";
    public string Street { get; init; } = "";
    public string City { get; init; } = "";
    public string Region { get; init; } = "";
    public string PostalCode { get; init; } = "";
    public string Country { get; init; } = "";
    public string CountryName { get; init; } = "";
    public string Email { get; init; } = "";
    public string Phone { get; init; } = "";

    internal bool IsEmpty => new[] { Name, Organization, Street, City, Region, PostalCode, Country, CountryName, Email, Phone }
        .All(string.IsNullOrWhiteSpace);

    internal string[] StreetLines => Street.Replace("\r\n", "\n").Split(LineBreaks);

    internal string OneLine => string.Join(", ", new[] { StreetLines[0].Trim(), City.Trim() }.Where(value => value.Length > 0));

    internal AddressOffer? Offer(string kind)
    {
        var lines = StreetLines.Select(line => line.Trim()).Where(line => line.Length > 0).ToArray();
        var names = Name.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var fields = new Dictionary<string, string>
        {
            ["name"] = Name,
            ["given-name"] = names.Length > 1 ? string.Join(" ", names[..^1]) : Name,
            ["family-name"] = names.Length > 1 ? names[^1] : "",
            ["organization"] = Organization,
            ["email"] = Email,
            ["tel"] = Phone,
            ["tel-national"] = Regex.Replace(Phone, @"^\s*\+\d{1,3}[\s.\-]+", ""),
            ["street-address"] = string.Join("\n", lines),
            ["address-line1"] = lines.FirstOrDefault() ?? "",
            ["address-line2"] = string.Join(", ", lines.Skip(1)),
            ["address-level2"] = City,
            ["address-level1"] = Region,
            ["postal-code"] = PostalCode,
            ["country"] = Country.ToUpperInvariant(),
            ["country-name"] = CountryName.Length > 0 ? CountryName : NameOfCountry(Country)
        };
        var title = fields.GetValueOrDefault(kind == "country" ? "country-name" : kind, "");
        if (title.Length == 0) return null;
        if (kind == "street-address") title = title.Replace("\n", ", ");
        var detail = new[] { Name, OneLine }.Where(value => value.Length > 0 && value != title).Append("Saved in Search");
        return new AddressOffer("saved-" + Id.ToString("D"), title, string.Join(" · ", detail),
            fields.Where(field => field.Value.Length > 0).ToDictionary());
    }

    internal static string NameOfCountry(string country)
    {
        if (country.Length != 2) return "";
        var code = country.ToUpperInvariant();
        try
        {
            var region = new RegionInfo(code);
            return region.TwoLetterISORegionName == code ? region.DisplayName : "";
        }
        catch (ArgumentException) { return ""; }
    }
}

internal static partial class SavedAddresses
{
    private const string FileName = "SavedAddresses.dat";
    private static readonly byte[] Scope = "Search saved addresses"u8.ToArray();
    private static readonly object Gate = new();
    private static long revision;

    internal static long Revision => Interlocked.Read(ref revision);

    internal static IEnumerable<AddressOffer> Offers(string directory, string kind)
    {
        try { return Read(directory).Select(address => address.Offer(kind)).OfType<AddressOffer>().Take(4).ToArray(); }
        catch (Exception error) when (Unavailable(error)) { return []; }
    }

    private static SavedAddress[] Read(string directory)
    {
        var path = Path.Combine(directory, FileName);
        byte[] encrypted;
        lock (Gate)
        {
            try { encrypted = File.ReadAllBytes(path); }
            catch (FileNotFoundException) { return []; }
            catch (DirectoryNotFoundException) { return []; }
        }
        var bytes = ProtectedData.Unprotect(encrypted, Scope, DataProtectionScope.CurrentUser);
        try
        {
            var addresses = JsonSerializer.Deserialize<SavedAddress[]>(bytes) ?? throw new JsonException();
            return addresses.OrderBy(address => address.OneLine, StringComparer.Ordinal).ToArray();
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    internal static bool Keep(string directory, SavedAddress address)
    {
        if (address.IsEmpty) return false;
        lock (Gate)
        {
            var addresses = Read(directory).Where(item => item.Id != address.Id).Append(address).ToArray();
            Write(directory, addresses);
            return true;
        }
    }

    internal static void Remove(string directory, Guid id)
    {
        lock (Gate)
        {
            var addresses = Read(directory);
            var remaining = addresses.Where(item => item.Id != id).ToArray();
            if (remaining.Length != addresses.Length) Write(directory, remaining);
        }
    }

    private static void Write(string directory, SavedAddress[] addresses)
    {
        var path = Path.Combine(directory, FileName);
        if (addresses.Length == 0) File.Delete(path);
        else
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(addresses);
            var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                var encrypted = ProtectedData.Protect(bytes, Scope, DataProtectionScope.CurrentUser);
                Directory.CreateDirectory(directory);
                File.WriteAllBytes(temp, encrypted);
                File.Move(temp, path, overwrite: true);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(bytes);
                try { File.Delete(temp); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
        }
        Interlocked.Increment(ref revision);
    }

    private static bool Unavailable(Exception error) =>
        error is IOException or UnauthorizedAccessException or CryptographicException or JsonException;
}

internal readonly record struct CardExpiry(int Month, int Year)
{
    internal string MonthText => Month.ToString("D2", CultureInfo.InvariantCulture);
    internal string YearText => Year.ToString("D4", CultureInfo.InvariantCulture);
    internal string Short => MonthText + "/" + YearText[2..];
    internal bool Valid => Month is >= 1 and <= 12 && Year is >= 2000 and <= 2099;
    internal bool Expired(DateTime now) => Year < now.Year || Year == now.Year && Month < now.Month;

    internal static CardExpiry? Parse(string text)
    {
        var parts = text.Trim().Split(['/', '-', '.', ' '], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 1 && parts[0].Length is 3 or 4 or 6)
        {
            var split = parts[0].Length == 3 ? 1 : 2;
            parts = [parts[0][..split], parts[0][split..]];
        }
        if (parts.Length != 2 || parts.Any(part => !part.All(char.IsAsciiDigit))) return null;
        if (parts[0].Length == 4) Array.Reverse(parts);
        if (parts[0].Length > 2 || parts[1].Length is not (2 or 4)) return null;
        var expiry = new CardExpiry(int.Parse(parts[0], CultureInfo.InvariantCulture),
            int.Parse(parts[1], CultureInfo.InvariantCulture) + (parts[1].Length == 2 ? 2000 : 0));
        return expiry.Valid ? expiry : null;
    }
}

internal static class CardNumber
{
    internal static string? Clean(string value)
    {
        var digits = value.Trim().Replace(" ", "").Replace("-", "");
        if (digits.Length is < 12 or > 19 || !digits.All(char.IsAsciiDigit)) return null;
        var sum = 0;
        for (var i = 0; i < digits.Length; ++i)
        {
            var digit = digits[digits.Length - 1 - i] - '0';
            if (i % 2 == 1) digit *= 2;
            sum += digit > 9 ? digit - 9 : digit;
        }
        if (sum % 10 != 0) return null;
        var validLength = Brand(digits) switch
        {
            "Visa" => digits.Length is 13 or 16 or 19,
            "Mastercard" => digits.Length == 16,
            "American Express" => digits.Length == 15,
            "Discover" or "JCB" or "UnionPay" => digits.Length >= 16,
            "Diners Club" => digits.Length >= 14,
            _ => true
        };
        return validLength ? digits : null;
    }

    internal static string Brand(string digits) => int.Parse(digits.AsSpan(0, 4), CultureInfo.InvariantCulture) switch
    {
        >= 4000 and <= 4999 => "Visa",
        >= 3400 and <= 3499 or >= 3700 and <= 3799 => "American Express",
        >= 2221 and <= 2720 or >= 5100 and <= 5599 => "Mastercard",
        6011 or >= 6440 and <= 6599 => "Discover",
        >= 3528 and <= 3589 => "JCB",
        >= 3000 and <= 3059 or >= 3090 and <= 3099 or >= 3600 and <= 3699 or >= 3800 and <= 3999 => "Diners Club",
        >= 6200 and <= 6299 => "UnionPay",
        >= 5000 and <= 5099 or >= 5600 and <= 5899 or >= 6300 and <= 6399 or >= 6700 and <= 6799 => "Maestro",
        _ => "Card"
    };
}

internal sealed record SavedCard(Guid Id, string Brand, string LastFour, CardExpiry Expiry, string Nickname)
{
    internal string Title => Brand + " •••• " + LastFour;
    internal string Detail => (Nickname.Length == 0 ? "" : Nickname + " · ") +
        (Expiry.Expired(DateTime.Now) ? "Expired " : "Expires ") + Expiry.Short;
}

// There is deliberately no field for a security code, including in the on-disk format.
internal sealed record CardSecret(string Number, string Holder, CardExpiry Expiry)
{
    public override string ToString() => "CardSecret(redacted)";

    internal Dictionary<string, string> Fields(IEnumerable<string> kinds)
    {
        var fields = new Dictionary<string, string>();
        var names = Holder.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        foreach (var kind in kinds)
        {
            switch (kind)
            {
                case "cc-number": fields[kind] = Number; break;
                case "cc-name" when Holder.Length > 0: fields[kind] = Holder; break;
                case "cc-given-name" when names.Length > 0:
                    fields[kind] = names.Length > 1 ? string.Join(" ", names[..^1]) : Holder;
                    break;
                case "cc-family-name" when names.Length > 1: fields[kind] = names[^1]; break;
                case "cc-exp": case "cc-exp-month": case "cc-exp-year":
                    fields["cc-exp-month"] = Expiry.MonthText;
                    fields["cc-exp-year"] = Expiry.YearText;
                    break;
            }
        }
        return fields;
    }
}

// The outer envelope contains only masked summaries and individually protected
// payloads. Listing, deleting and replacing a card never opens any payload.
internal sealed class SavedCards(string directory, Func<byte[], byte[], byte[]> protect, Func<byte[], byte[], byte[]> unprotect)
{
    internal SavedCards(string directory) : this(directory,
        (bytes, scope) => ProtectedData.Protect(bytes, scope, DataProtectionScope.CurrentUser),
        (bytes, scope) => ProtectedData.Unprotect(bytes, scope, DataProtectionScope.CurrentUser)) { }

    private sealed record Entry(SavedCard Summary, byte[] Payload);
    private static readonly byte[] Scope = "Search saved payment cards"u8.ToArray();
    private static readonly object Gate = new();
    private readonly string path = Path.Combine(directory, "SavedCards.dat");

    private Entry[] Read()
    {
        byte[] ciphertext;
        try { ciphertext = File.ReadAllBytes(path); }
        catch (FileNotFoundException) { return []; }
        catch (DirectoryNotFoundException) { return []; }
        var bytes = unprotect(ciphertext, Scope);
        try
        {
            var entries = JsonSerializer.Deserialize<Entry[]>(bytes) ?? throw new JsonException();
            if (entries.Any(item => item?.Summary is not { LastFour.Length: 4, Nickname: not null, Expiry.Valid: true } ||
                !item.Summary.LastFour.All(char.IsAsciiDigit) || item.Payload is not { Length: > 0 })) throw new JsonException();
            return entries;
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    internal SavedCard[] List()
    {
        lock (Gate) return Read().Select(entry => entry.Summary).ToArray();
    }

    internal SavedCard? Keep(CardSecret secret, string nickname, Guid? replacing = null)
    {
        if (CardNumber.Clean(secret.Number) != secret.Number || !secret.Expiry.Valid) return null;
        lock (Gate)
        {
            var entries = Read();
            if (replacing != null && !entries.Any(item => item.Summary.Id == replacing)) return null;
            var summary = new SavedCard(Guid.NewGuid(), CardNumber.Brand(secret.Number), secret.Number[^4..], secret.Expiry, nickname);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(secret);
            try
            {
                var entry = new Entry(summary, protect(bytes, summary.Id.ToByteArray()));
                Write(entries.Where(item => item.Summary.Id != replacing).Append(entry).ToArray());
                return summary;
            }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
    }

    internal void Remove(Guid id)
    {
        lock (Gate)
        {
            var entries = Read();
            var remaining = entries.Where(item => item.Summary.Id != id).ToArray();
            if (remaining.Length != entries.Length) Write(remaining);
        }
    }

    private void Write(Entry[] entries)
    {
        if (entries.Length == 0) { File.Delete(path); return; }
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var bytes = JsonSerializer.SerializeToUtf8Bytes(entries);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(temp, protect(bytes, Scope));
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
            try { File.Delete(temp); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    internal async Task<CardSecret?> Open(SavedCard card, PasswordProof proof, Func<bool> current, Func<Task<bool>> verify,
        (object Window, SavedLoginSite Site, Func<Task<bool>> CheckFields)? checkout = null)
    {
        CardSecret? secret = null;
        if (checkout is { } fill)
            await proof.CardFillAsync(fill.Window, fill.Site, current, verify, fill.CheckFields, ReadNumber);
        else
            await proof.ManageAsync(current, verify, ReadNumber);
        return secret;

        void ReadNumber()
        {
            lock (Gate)
            {
                var entry = Read().FirstOrDefault(item => item.Summary == card);
                if (entry == null) return;
                var bytes = unprotect(entry.Payload, card.Id.ToByteArray());
                try
                {
                    var value = JsonSerializer.Deserialize<CardSecret>(bytes);
                    if (value is { Number: not null, Holder: not null } && value.Expiry == card.Expiry &&
                        CardNumber.Clean(value.Number) == value.Number && value.Number.EndsWith(card.LastFour, StringComparison.Ordinal) &&
                        CardNumber.Brand(value.Number) == card.Brand) secret = value;
                }
                finally { CryptographicOperations.ZeroMemory(bytes); }
            }
        }
    }
}

internal sealed partial class TabPage
{
    internal const int MinimumPaymentOfferAge = 500;
#if SEARCH_SMOKE_TESTS
    // The smoke fixture may supply only its synthetic vault and approved proof
    // callback. The normal chooser, target checks, field recheck, and fill script
    // still run through this production path.
    internal bool TestPaymentProviderReady(string address) => paymentSessions.Values.Any(provider =>
        provider.Ready && provider.Address.AbsoluteUri == address);
    internal bool TestPaymentFillPending => fillingSavedLogin;
    internal SavedCards? TestPaymentCardStore { get; set; }
    internal PasswordProof? TestPaymentCardProof { get; set; }
    internal Func<SavedCard, SavedLoginSite, Func<bool>, Task<bool>>? TestPaymentCardVerify { get; set; }
#endif

    // Runs only in the password fill world's approved HTTPS document, after
    // the native side has checked the preference and the trusted click.
    internal const string PreparePaymentCard = """
        function(id) {
          if (!isSecureContext || location.protocol !== 'https:' ||
              !globalThis.searchSavedLogins?.cardTarget(id)) return false;
          const focused = document.activeElement, form = focused.form, href = location.href;
          const scope = form || focused.parentElement;
          const kindOf = x => {
            if (!(x instanceof HTMLSelectElement || (x instanceof HTMLInputElement && ['text','tel','number'].includes(x.type))) ||
                x.form !== form || !scope.contains(x) || !x.isConnected || x.readOnly || x.tabIndex < 0 ||
                x.matches(':disabled, :autofill, [is]') || x.closest('[hidden],[inert],[aria-hidden="true" i],[aria-disabled="true" i],[aria-readonly="true" i]') ||
                !x.checkVisibility({opacityProperty:true,visibilityProperty:true}) ||
                x.getBoundingClientRect().width <= 3 || x.getBoundingClientRect().height <= 3) return '';
            const ac = (x.getAttribute('autocomplete') || '').toLowerCase().trim().split(/\s+/).pop();
            const words = [x.name, x.id, x.getAttribute('aria-label'), x.placeholder,
              ...Array.from(x.labels || [], l => l.textContent),
              ...(x.getAttribute('aria-labelledby') || '').split(/\s+/).map(key => document.getElementById(key)?.textContent)
            ].join(' ').toLowerCase();
            if (/gift|coupon|promo|voucher|loyalty|member|reward|fid[eé]lit|cadeau|geschenk|regalo/.test(words)) return '';
            if (ac === 'cc-csc' || /cvc|cvv|cvn|\bcsc\b|\bcid\b|security.?code|card.?verif|verification.?(code|number|value)|code.?de.?s[eé]curit|cryptogram|pr[uü]f(nummer|ziffer)|c[oó]digo.?de.?seguridad|codice.?di.?sicurezza/.test(words)) return 'cc-csc';
            if (/^cc-(number|exp|exp-month|exp-year|name|given-name|family-name)$/.test(ac)) return ac;
            if (ac && !['on','off'].includes(ac)) return '';
            if (/card.?num|card.?no\b|cc.?num|num[eé]ro.?de.?(la.?)?carte|kartennummer|n[uú]mero.?de.?(la.?)?tarjeta|numero.?(della.?)?carta|^\s*pan\s*$/.test(words)) return 'cc-number';
            if (/(exp|valid|ablauf|venc|scad|card|cc).*(month|mois|monat|mes|mese)|(month|mois|monat|mes|mese).*exp/.test(words)) return 'cc-exp-month';
            if (/(exp|valid|ablauf|venc|scad|card|cc).*(year|ann[eé]e|jahr|a[nñ]o|anno)|(year|ann[eé]e|jahr|a[nñ]o|anno).*exp/.test(words)) return 'cc-exp-year';
            if (/expir|exp.?date|^\s*exp\s*$|valid.?(thru|through|until|till)|mm\s*\/\s*(yy|aa|jj)|date.?d.?exp|ablaufdatum|g[uü]ltig.?bis|vencimiento|caducidad|scadenza/.test(words)) return 'cc-exp';
            if (/(card|cc).?holder|name.?on.?(the.?)?card|card.?name|cc.?name|titulaire|karteninhaber|titular|intestatario/.test(words)) return 'cc-name';
            return '';
          };
          const kind = kindOf(focused);
          if (!kind || kind === 'cc-csc') return false;
          const boxes = [];
          for (const x of scope.querySelectorAll('input,select')) {
            const role = kindOf(x);
            if (role) boxes.push({x,role,ac:x.getAttribute('autocomplete')});
            if (boxes.length === 24) break;
          }
          if (!boxes.some(b => b.x === focused)) return false;
          if (!/\bcc-/.test(focused.autocomplete) && !(boxes.some(b => b.role === 'cc-number') &&
              boxes.some(b => /^cc-(exp|csc)/.test(b.role)))) return false;
          const same = b => b.x.getAttribute('autocomplete') === b.ac && kindOf(b.x) === b.role;
          const anchor = boxes.find(b => b.x === focused);
          const current = key => key === id && location.href === href && document.activeElement === focused && same(anchor);
          const eligible = b => same(b) && (b.x === focused || !b.x.value.trim());
          function expiry(x, month, year) {
            const hint = x.placeholder || '', max = x.maxLength;
            const four = /yyyy|aaaa|jjjj/i.test(hint);
            if (max === 4) return month + year.slice(2);
            if (max === 6 && four) return month + year;
            let value = month + (/\s\/\s/.test(hint) ? ' / ' : '/') + (four ? year : year.slice(2));
            if (max > 0 && value.length > max) value = month + '/' + year.slice(2);
            return value;
          }
          globalThis.searchPaymentPick = {
            kinds(key) {
              if (!current(key)) return [];
              return [...new Set(boxes.filter(b => b.role !== 'cc-csc' && eligible(b)).map(b => b.role))];
            },
            fill(key, data) {
              if (!current(key)) return false;
              delete globalThis.searchPaymentPick;
              const values = JSON.parse(data), month = values['cc-exp-month'], year = values['cc-exp-year'];
              let filled = false;
              for (const b of boxes) {
                if (!current(key)) break;
                if (b.role === 'cc-csc' || !eligible(b)) continue;
                const x = b.x, list = x instanceof HTMLSelectElement;
                let v = values[b.role];
                if (list) {
                  if (!v || !['cc-exp-month','cc-exp-year'].includes(b.role)) continue;
                  const numbers = b.role === 'cc-exp-year' ? [+year, +year.slice(2)] : [+month];
                  v = Array.from(x.options).find(o => !o.matches(':disabled') && o.value &&
                    numbers.includes(/^\d+$/.test(o.value) ? +o.value : parseInt(o.text, 10)))?.value;
                } else if (b.role === 'cc-exp' && month && year) v = expiry(x, month, year);
                else if (b.role === 'cc-exp-year' && year && (x.maxLength === 2 || /^\s*(yy|aa|jj)\s*$/i.test(x.placeholder))) v = year.slice(2);
                if (!v || x.maxLength >= 0 && v.length > x.maxLength) continue;
                const proto = list ? HTMLSelectElement.prototype : HTMLInputElement.prototype;
                Object.getOwnPropertyDescriptor(proto,'value').set.call(x,v);
                x.dispatchEvent(new Event('input',{bubbles:true}));
                x.dispatchEvent(new Event('change',{bubbles:true}));
                filled = true;
              }
              if (filled && current(key)) boxes.find(b => b.role === 'cc-csc' && eligible(b))?.x.focus();
              return filled;
            }
          };
          return true;
        }
        """;

    // Numeric execution context IDs are renderer-local. Keep the child session,
    // unique isolated world and committed document together for the entire choice.
    private sealed class PaymentSession(string session, string frame, string parent, Uri address)
    {
        internal readonly string Id = session, Frame = frame, Parent = parent;
        internal readonly Uri Address = address;
        internal readonly TaskCompletionSource ContextCreated = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal string? Loader, Context;
        internal int ContextId;
        internal bool Ready;

        internal void Created(JsonElement context)
        {
            if (Context != null || context.GetProperty("name").GetString() != PasswordFillWorld ||
                !context.TryGetProperty("auxData", out var aux) ||
                !aux.TryGetProperty("frameId", out var frameId) || frameId.GetString() != Frame ||
                !aux.TryGetProperty("type", out var type) || type.GetString() != "isolated" ||
                !context.TryGetProperty("uniqueId", out var unique) || unique.GetString() is not { Length: > 0 } id ||
                !SameOrigin(Address, context.GetProperty("origin").GetString())) return;
            ContextId = context.GetProperty("id").GetInt32();
            Context = id;
            ContextCreated.TrySetResult();
        }

        internal static bool SameOrigin(Uri expected, string? value) =>
            Uri.TryCreate(value, UriKind.Absolute, out var actual) && actual.Scheme == "https" &&
            actual.UserInfo.Length == 0 && actual.IdnHost == expected.IdnHost && actual.Port == expected.Port;
    }

    private readonly Dictionary<string, PaymentSession> paymentSessions = [];
    private long paymentFrameRevision;
    private bool findingPaymentFrames, repeatPaymentScan;

    private void ObservePaymentFrames(CoreWebView2 core)
    {
        core.NavigationStarting += (_, _) =>
        {
            paymentFrameRevision++;
            foreach (var provider in paymentSessions.Values.ToArray()) RemovePaymentSession(core, provider);
        };
        core.FrameNavigationStarting += (_, _) => paymentFrameRevision++;
        core.FrameNavigationCompleted += (_, args) =>
        {
            if (args.IsSuccess && !disposed) _ = FindPaymentFrames();
        };
        core.GetDevToolsProtocolEventReceiver("Target.detachedFromTarget").DevToolsProtocolEventReceived += (_, args) =>
        {
            using var json = JsonDocument.Parse(args.ParameterObjectAsJson);
            if (json.RootElement.GetProperty("sessionId").GetString() is { } id &&
                paymentSessions.Remove(id, out var provider)) provider.ContextCreated.TrySetCanceled();
        };
    }

    private void RemovePaymentSession(CoreWebView2 core, PaymentSession provider)
    {
        if (!paymentSessions.Remove(provider.Id)) return;
        provider.ContextCreated.TrySetCanceled();
        _ = DetachPaymentSession(core, provider.Id);
    }

    private static async Task DetachPaymentSession(CoreWebView2 core, string sessionId)
    {
        try { await PaymentCall(core, null, "Target.detachFromTarget", new { sessionId }); }
        catch (Exception error) when (SavedLoginUnavailable(error)) { }
    }

    private static async Task<string?> AttachPaymentSession(CoreWebView2 core, string frame)
    {
        var call = core.CallDevToolsProtocolMethodAsync("Target.attachToTarget",
            JsonSerializer.Serialize(new { targetId = frame, flatten = true }));
        try { return Session(await call.WaitAsync(TimeSpan.FromSeconds(2))); }
        catch (TimeoutException)
        {
            // Timing out the wait does not cancel the underlying WebView2 call.
            // A late session must be detached without ever enabling bindings.
            _ = DetachLate();
            return null;
        }

        static string? Session(string reply)
        {
            using var json = JsonDocument.Parse(reply);
            return json.RootElement.GetProperty("sessionId").GetString();
        }

        async Task DetachLate()
        {
            try
            {
                if (Session(await call) is { Length: > 0 } id) await DetachPaymentSession(core, id);
            }
            catch (Exception error) when (SavedLoginUnavailable(error)) { }
        }
    }

    private static async Task<JsonElement> PaymentCall(CoreWebView2 core, string? session, string method, object request)
    {
        var json = JsonSerializer.Serialize(request);
        var call = session == null ? core.CallDevToolsProtocolMethodAsync(method, json) :
            core.CallDevToolsProtocolMethodForSessionAsync(session, method, json);
        using var result = JsonDocument.Parse(await call.WaitAsync(TimeSpan.FromSeconds(2)));
        return result.RootElement.Clone();
    }

    // Target discovery spans tabs. Only attach to a direct child of this
    // document, and never replace the worker observer's auto-attach filter.
    private async Task FindPaymentFrames()
    {
        if (findingPaymentFrames) { repeatPaymentScan = true; return; }
        if (!app.Prefs.FillsSavedAddresses || app.AgentFor(owner) != null ||
            PasswordDocument() is not { } target) return;
        findingPaymentFrames = true;
        var core = target.Core;
        var page = new Uri(target.Address);
        var setting = app.Prefs.AddressFillRevision;
        bool Current() => app.Prefs.FillsSavedAddresses && app.Prefs.AddressFillRevision == setting &&
            app.AgentFor(owner) == null && PasswordDocument() == target;
        try
        {
            var tree = await PaymentCall(core, null, "Page.getFrameTree", new { });
            var root = tree.GetProperty("frameTree").GetProperty("frame");
            if (root.GetProperty("id").GetString() is not { Length: > 0 } parent ||
                !PaymentSession.SameOrigin(page, root.GetProperty("url").GetString()) || !Current()) return;
            var targets = await PaymentCall(core, null, "Target.getTargets", new { filter = new[] { new { type = "iframe" } } });
            foreach (var info in targets.GetProperty("targetInfos").EnumerateArray())
            {
                if (!Current()) return;
                if (info.GetProperty("type").GetString() != "iframe" ||
                    !info.TryGetProperty("parentFrameId", out var ownerFrame) || ownerFrame.GetString() != parent ||
                    info.GetProperty("targetId").GetString() is not { Length: > 0 } frame ||
                    !Uri.TryCreate(info.GetProperty("url").GetString(), UriKind.Absolute, out var uri) ||
                    !PaymentOriginAllowed(page, uri)) continue;
                try
                {
                    // A frame can keep its target ID through a new document.
                    // Completion can precede the old context's destruction event.
                    if (paymentSessions.Values.FirstOrDefault(item => item.Frame == frame) is { } existing)
                    {
                        if (await VerifyPaymentFrame(target, existing) && paymentSessions.ContainsKey(existing.Id)) continue;
                        RemovePaymentSession(core, existing);
                    }
                    if (!Current() || await AttachPaymentSession(core, frame) is not { Length: > 0 } session) continue;
                    var provider = new PaymentSession(session, frame, parent, uri);
                    paymentSessions.Add(session, provider);
                    try
                    {
                        if (!Current() || !await VerifyPaymentFrame(target, provider)) continue;
                        await PaymentCall(core, session, "Runtime.enable", new { });
                        await PaymentCall(core, session, "Runtime.addBinding",
                            new { name = "__searchLoginOffer", executionContextName = PasswordFillWorld });
                        var world = await PaymentCall(core, session, "Page.createIsolatedWorld",
                            new { frameId = frame, worldName = PasswordFillWorld });
                        // WebView2 can deliver the reply before its executionContextCreated event.
                        await provider.ContextCreated.Task.WaitAsync(TimeSpan.FromSeconds(2));
                        if (provider.Context is not { } context || world.GetProperty("executionContextId").GetInt32() != provider.ContextId ||
                            !Current() || !paymentSessions.ContainsKey(session)) continue;
                        var result = await PaymentCall(core, session, "Runtime.evaluate", new
                        {
                            uniqueContextId = context, expression = PasswordFillFields, silent = true
                        });
                        provider.Ready = !result.TryGetProperty("exceptionDetails", out _) && Current() &&
                            await VerifyPaymentFrame(target, provider) && Current() && paymentSessions.ContainsKey(session);
                    }
                    finally { if (!provider.Ready) RemovePaymentSession(core, provider); }
                }
                catch (Exception error) when (SavedLoginUnavailable(error)) { }
            }
        }
        catch (Exception error) when (SavedLoginUnavailable(error)) { }
        finally
        {
            findingPaymentFrames = false;
            if (repeatPaymentScan) { repeatPaymentScan = false; _ = FindPaymentFrames(); }
        }
    }

    private static async Task<bool> VerifyPaymentFrame(SavedLoginDocument target, PaymentSession provider)
    {
        var page = new Uri(target.Address);
        if (!PaymentOriginAllowed(page, provider.Address)) return false;
        var details = await PaymentCall(target.Core, provider.Id, "Target.getTargetInfo", new { });
        var info = details.GetProperty("targetInfo");
        if (info.GetProperty("type").GetString() != "iframe" ||
            info.GetProperty("targetId").GetString() != provider.Frame ||
            info.GetProperty("parentFrameId").GetString() != provider.Parent ||
            !PaymentSession.SameOrigin(provider.Address, info.GetProperty("url").GetString())) return false;
        var tree = await PaymentCall(target.Core, provider.Id, "Page.getFrameTree", new { });
        var frame = tree.GetProperty("frameTree").GetProperty("frame");
        if (frame.GetProperty("id").GetString() != provider.Frame ||
            (frame.TryGetProperty("parentId", out var parent) && parent.GetString() != provider.Parent) ||
            !PaymentSession.SameOrigin(provider.Address, frame.GetProperty("url").GetString()) ||
            !PaymentSession.SameOrigin(provider.Address, frame.GetProperty("securityOrigin").GetString()) ||
            frame.GetProperty("loaderId").GetString() is not { Length: > 0 } loader) return false;
        provider.Loader ??= loader;
        return provider.Loader == loader;
    }

    private async Task<bool> OfferPaymentCard(SavedLoginDocument target, string context, string id, int revision,
        double left, double top, double bottom, double width, PaymentSession? provider = null)
    {
        if (!app.Prefs.FillsSavedAddresses || app.AgentFor(owner) != null) return false;
#if SEARCH_SMOKE_TESTS
        if (app.IsTest && (TestPaymentCardStore == null || TestPaymentCardProof == null ||
            TestPaymentCardVerify == null)) return false;
#else
        if (app.IsTest) return false;
#endif
        var frameRevision = paymentFrameRevision;
        var setting = app.Prefs.AddressFillRevision;
        bool FrameCurrent() => provider == null || (provider.Ready && paymentFrameRevision == frameRevision &&
            paymentSessions.GetValueOrDefault(provider.Id) == provider && provider.Context == context);
        if (!FrameCurrent() || await PaymentFrameOffset(target, context, provider) is not { } offset) return false;
        left += offset.X;
        top += offset.Y;
        bottom += offset.Y;
        if (left >= container.ActualWidth || top >= container.ActualHeight ||
            bottom <= 0 || left + width <= 0 || !owner.IsActive || revision != loginOfferRevision ||
            PasswordDocument() != target) return false;
        bool Current() => FrameCurrent() && owner.IsActive && app.AgentFor(owner) == null && PasswordDocument() == target && app.Prefs.FillsSavedAddresses &&
            app.Prefs.AddressFillRevision == setting;
        if (!Current() || !await CallFillWorld(target.Core, provider?.Id, context, PreparePaymentCard, id).WaitAsync(TimeSpan.FromSeconds(2))) return false;
        if (!Current() || revision != loginOfferRevision) return true;
#if SEARCH_SMOKE_TESTS
        var store = app.IsTest ? TestPaymentCardStore! : new SavedCards(app.DataPath);
        var proof = app.IsTest ? TestPaymentCardProof! : PasswordProofWindows.Shared.Proof;
        var testVerify = app.IsTest ? TestPaymentCardVerify : null;
#else
        var store = new SavedCards(app.DataPath);
        var proof = PasswordProofWindows.Shared.Proof;
#endif
        var cards = store.List();
        if (cards.Length == 0) return true;
        var shown = Environment.TickCount64;
        ShowLoginOffer(target, left, top, bottom, width, cards.Select(card =>
            (card.Title, "Fill " + card.Title, (Func<Task>)(() => Choose(card)))),
            cards.Select(card => new AddressOffer("card-" + card.Id, card.Title, card.Detail, [])).ToArray());
        return true;

        async Task Choose(SavedCard card)
        {
            if (fillingSavedLogin || !Current() || Environment.TickCount64 - shown < MinimumPaymentOfferAge) return;
            fillingSavedLogin = true;
            try
            {
                string[] kinds = [];
                async Task<bool> CheckFields()
                {
                    if (!Current() || await PaymentFrameOffset(target, context, provider) != offset || !Current()) return false;
                    var response = await PaymentCall(target.Core, provider?.Id, "Runtime.callFunctionOn", new
                        {
                            uniqueContextId = context,
                            functionDeclaration = "function(id) { return globalThis.searchPaymentPick?.kinds(id); }",
                            arguments = new[] { new { value = id } }, returnByValue = true, silent = true
                        });
                    if (response.GetProperty("result").TryGetProperty("value", out var value))
                        kinds = value.Deserialize<string[]>() ?? [];
                    return kinds.Length > 0;
                }
                var secret = await store.Open(card, proof, Current,
#if SEARCH_SMOKE_TESTS
                    () => testVerify != null
                        ? testVerify(card, target.Site, Current)
                        : PasswordProofWindows.VerifyAction(owner, "fill " + card.Title + " for " + target.Site.Origin, Current),
#else
                    () => PasswordProofWindows.VerifyAction(owner, "fill " + card.Title + " for " + target.Site.Origin, Current),
#endif
                    (owner, target.Site, CheckFields));
                if (!Current()) return;
                if (secret == null || !await CallFillWorld(target.Core, provider?.Id, context,
                    "function(id, data, sentAt) { return Math.abs(Date.now() - Number(sentAt)) < 2000 && " +
                    "globalThis.searchPaymentPick?.fill(id, data) === true; }",
                    id, JsonSerializer.Serialize(secret.Fields(kinds)), DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                        .ToString(CultureInfo.InvariantCulture)).WaitAsync(TimeSpan.FromSeconds(2)))
                    owner.Status("Search couldn’t verify and fill this card.");
            }
            catch (Exception error) when (SavedLoginUnavailable(error))
            {
                if (Current()) owner.Status("Search couldn’t fill this card.");
            }
            finally { fillingSavedLogin = false; }
        }
    }

    internal static bool PaymentOriginAllowed(Uri page, Uri source)
    {
        if (page.Scheme != "https" || source.Scheme != "https" || page.UserInfo.Length != 0 ||
            source.UserInfo.Length != 0) return false;
        if (page.IdnHost == source.IdnHost && page.Port == source.Port) return true;
        if (source.IsLoopback || source.Port != 443 || page.IsLoopback) return false;
        if (Registrable.SameSite(page.IdnHost, source.IdnHost, Registrable.PublicSuffix)) return true;
        var host = source.IdnHost.ToLowerInvariant();
        return host is "js.stripe.com" or "js.checkout.com" or "www.paypal.com" or "www.sandbox.paypal.com"
            or "web.squarecdn.com" or "sandbox.web.squarecdn.com" or "js.mollie.com" or "api.recurly.com"
            or "checkout.pci.shopifyinc.com" or "core.spreedly.com" ||
            host.EndsWith(".braintreegateway.com", StringComparison.Ordinal) ||
            Regex.IsMatch(host, @"^checkoutshopper-[a-z0-9-]+\.adyen\.com$", RegexOptions.CultureInvariant);
    }

    // Recheck the exact isolated world and the complete frame chain after proof.
    private async Task<Point?> PaymentFrameOffset(SavedLoginDocument target, string context, PaymentSession? provider)
    {
        if (!Uri.TryCreate(target.Address, UriKind.Absolute, out var page)) return null;
        var frame = provider == null ? passwordFillFrameContexts.FirstOrDefault(entry =>
            passwordFillContexts.GetValueOrDefault(entry.Key) == context).Value :
            (FrameId: provider.Frame, Origin: provider.Address.AbsoluteUri);
        if (string.IsNullOrEmpty(frame.FrameId) || !Uri.TryCreate(frame.Origin, UriKind.Absolute, out var source) ||
            !PaymentOriginAllowed(page, source)) return null;

        async Task<JsonDocument> Call(string method, object request) =>
            JsonDocument.Parse(await target.Core.CallDevToolsProtocolMethodAsync(method, JsonSerializer.Serialize(request))
                .WaitAsync(TimeSpan.FromSeconds(2)));

        try
        {
            using var tree = await Call("Page.getFrameTree", new { });
            var root = tree.RootElement.GetProperty("frameTree");
            bool Allowed(JsonElement node)
            {
                var descriptor = node.GetProperty("frame");
                if (!Uri.TryCreate(descriptor.GetProperty("url").GetString(), UriKind.Absolute, out var uri) ||
                    !PaymentOriginAllowed(page, uri)) return false;
                if (descriptor.GetProperty("id").GetString() == frame.FrameId)
                    return uri.IdnHost == source.IdnHost && uri.Port == source.Port;
                return node.TryGetProperty("childFrames", out var children) && children.EnumerateArray().Any(Allowed);
            }
            if (provider != null)
            {
                var main = root.GetProperty("frame");
                if (main.GetProperty("id").GetString() != provider.Parent ||
                    !PaymentSession.SameOrigin(page, main.GetProperty("url").GetString()) ||
                    !await VerifyPaymentFrame(target, provider)) return null;
            }
            else if (!Allowed(root)) return null;
            if (root.GetProperty("frame").GetProperty("id").GetString() == frame.FrameId) return new Point();
            // The input's rectangle is relative to the frame's content box.
            using var element = await Call("DOM.getFrameOwner", new { frameId = frame.FrameId });
            using var bounds = await Call("DOM.getBoxModel", new {
                backendNodeId = element.RootElement.GetProperty("backendNodeId").GetInt32()
            });
            var content = bounds.RootElement.GetProperty("model").GetProperty("content");
            if (content.GetArrayLength() != 8 || content[2].GetDouble() <= content[0].GetDouble() ||
                content[5].GetDouble() <= content[1].GetDouble()) return null;
            return new Point(content[0].GetDouble() * control.ZoomFactor, content[1].GetDouble() * control.ZoomFactor);
        }
        catch (Exception error) when (SavedLoginUnavailable(error) || error is FormatException) { return null; }
    }
}
