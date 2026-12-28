using System.Globalization;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text.Json.Serialization;
using System.Xml;
using System.Xml.Linq;

namespace Search.Core;

public sealed partial record ExtensionEntry
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ExtensionUpdate? Update { get; set; }
}

public sealed class ExtensionUpdate
{
    public bool Automatic { get; set; }
    public string? Available { get; set; }
    public DateTimeOffset? Checked { get; set; }
    public DateTimeOffset? Retry { get; set; }
    public int Failures { get; set; }

    public static readonly TimeSpan Interval = TimeSpan.FromHours(20);
    public static TimeSpan RetryDelay(int failures) =>
        TimeSpan.FromHours(Math.Min(1 << (Math.Clamp(failures, 1, 6) - 1), Interval.TotalHours));

    public bool Due(DateTimeOffset now) => Retry is { } retry ? retry - now <= TimeSpan.FromMinutes(5) :
        Checked == null || now - Checked.Value > Interval;

    public void Failed(DateTimeOffset now)
    {
        Failures = Math.Clamp(Failures, 0, 5) + 1;
        Retry = now + RetryDelay(Failures);
    }

    public void Succeeded(DateTimeOffset now, string? available)
    {
        Checked = now;
        Failures = 0;
        Retry = null;
        Available = available;
    }

    // Store versions are one to four unsigned 16-bit integers. Omitted
    // components compare as zero. Never accept a downgrade or version_name.
    private static Version? Parse(string? version)
    {
        if (version is not { Length: > 0 and <= 23 }) return null;
        var parts = version.Split('.');
        if (parts.Length > 4) return null;
        var number = new ushort[4];
        for (var i = 0; i < parts.Length; i++)
            if (parts[i].Length > 1 && parts[i][0] == '0' || !parts[i].All(char.IsAsciiDigit) ||
                !ushort.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out number[i])) return null;
        return number.Any(n => n > 0) ? new Version(number[0], number[1], number[2], number[3]) : null;
    }

    public static bool Newer(string? candidate, string? current) =>
        Parse(candidate) is { } offered && Parse(current) is { } installed && offered > installed;

    public static HttpRequestMessage Request(string id, string installed, string browser)
    {
        var product = browser.Split(' ', 2)[0];
        if (ChromeExtensionPackage.StoreId(id) != id || Parse(installed) == null || !Version.TryParse(product, out _))
            throw new InvalidDataException("This extension or browser version cannot be checked.");
        var arm = RuntimeInformation.ProcessArchitecture == Architecture.Arm64;
        var architecture = arm ? "arch=arm64&os_arch=arm64&nacl_arch=arm" : "arch=x64&os_arch=x86_64&nacl_arch=x86-64";
        var x = Uri.EscapeDataString($"id={id}&v={installed}&installsource=ondemand&installedby=internal&uc");
        var request = new HttpRequestMessage(HttpMethod.Get,
            "https://clients2.google.com/service/update2/crx?response=updatecheck&os=win&" + architecture +
            $"&prod=chromecrx&prodchannel=&prodversion={product}&acceptformat=crx3&x={x}");
        request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };
        request.Headers.Add("X-Goog-Update-Interactivity", "fg");
        request.Headers.Add("X-Goog-Update-AppId", id);
        request.Headers.Add("X-Goog-Update-Updater", "chromecrx-" + product);
        return request;
    }

    public static string? Read(Stream xml, string id, string current)
    {
        using var reader = XmlReader.Create(xml, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 256 * 1024
        });
        var root = XDocument.Load(reader).Root;
        var apps = root?.Elements().Where(e => e.Name.LocalName == "app").ToArray();
        if (apps is not [var app] || (string?)app.Attribute("appid") != id ||
            app.Elements().Where(e => e.Name.LocalName == "updatecheck").ToArray() is not [var check])
            throw new InvalidDataException("The Store did not answer for this extension.");
        if ((string?)check.Attribute("status") == "noupdate") return null;
        var version = (string?)check.Attribute("version");
        if ((string?)check.Attribute("status") != "ok" || Parse(version) == null || Parse(current) == null)
            throw new InvalidDataException("The Store did not return a valid extension version.");
        // Never follow a codebase supplied in XML. The reviewed package goes
        // through the normal, signed Store download for the requested ID.
        return Newer(version, current) ? version : null;
    }
}
