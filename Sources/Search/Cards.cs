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
