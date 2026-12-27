namespace Search.Core;

/// <summary>Per-user application capabilities. Windows retains control of each user's default choice.</summary>
public static class BrowserRegistration
{
    public const string ApplicationName = "Search Browser";
    public const string LaunchSwitch = "--open-url";
    public const string Protocol = "SearchBrowser.URL";
    public const string MailProtocol = "SearchBrowser.Mailto";
    public const string Document = "SearchBrowser.HTML";
    private const string RegisteredPath = @"Software\Clients\StartMenuInternet\SearchBrowser";
    private const string Capabilities = RegisteredPath + @"\Capabilities";
    private const string UrlAssociations = Capabilities + @"\URLAssociations";

    public sealed record Entry(string Key, string Name, string Value);
    public static string SettingsUri => "ms-settings:defaultapps?registeredAppUser=" + Uri.EscapeDataString(ApplicationName);

    public static void Write(string executable, bool includeMail, Func<string, string, string?> read, Action<Entry> write)
    {
        // A later browser registration can point to a new copy of Search.exe.
        // Keep the command for any mail association already offered by Search up to date too.
        var offersMail = includeMail || string.Equals(read(UrlAssociations, "mailto"), MailProtocol, StringComparison.OrdinalIgnoreCase);
        foreach (var entry in Plan(executable, offersMail)) write(entry);
    }

    public static IReadOnlyList<Entry> Plan(string executable, bool includeMail)
    {
        executable = executable.Replace('/', '\\');
        if (executable.Length < 4 || !char.IsAsciiLetter(executable[0]) || executable[1] != ':' || executable[2] != '\\' ||
            !executable.EndsWith(@"\Search.exe", StringComparison.OrdinalIgnoreCase) || executable.Any(char.IsControl) ||
            executable.AsSpan(2).IndexOfAny("<>:\"|?*") >= 0)
            throw new InvalidOperationException("Launch Search.exe to register it with Windows.");

        var icon = $"\"{executable}\",0";
        var entries = new List<Entry>
        {
            new(RegisteredPath, "", ApplicationName),
            new(RegisteredPath + @"\DefaultIcon", "", icon),
            new(RegisteredPath + @"\shell\open\command", "", $"\"{executable}\""),
            new(Capabilities, "ApplicationName", ApplicationName),
            new(Capabilities, "ApplicationDescription", "Search is a browser for Windows."),
            new(Capabilities, "ApplicationIcon", icon)
        };
        WriteClass(Protocol, "Search URL", protocol: true);
        WriteClass(Document, "Search HTML document", protocol: false);
        entries.Add(new(UrlAssociations, "http", Protocol));
        entries.Add(new(UrlAssociations, "https", Protocol));
        entries.Add(new(Capabilities + @"\FileAssociations", ".htm", Document));
        entries.Add(new(Capabilities + @"\FileAssociations", ".html", Document));
        if (includeMail)
        {
            WriteClass(MailProtocol, "Search email link", protocol: true);
            entries.Add(new(UrlAssociations, "mailto", MailProtocol));
        }
        entries.Add(new(@"Software\RegisteredApplications", ApplicationName, Capabilities));
        return entries;

        void WriteClass(string id, string label, bool protocol)
        {
            var key = @"Software\Classes\" + id;
            entries.Add(new(key, "", label));
            if (protocol) entries.Add(new(key, "URL Protocol", ""));
            entries.Add(new(key + @"\DefaultIcon", "", icon));
            entries.Add(new(key + @"\shell\open\command", "", $"\"{executable}\" {LaunchSwitch} \"%1\""));
        }
    }

    /// <summary>A registered link must be exactly one target. Never interpret any part as a startup option.</summary>
    public static string? LaunchTarget(IReadOnlyList<string> args)
    {
        if (args.Count != 2 || args[0] != LaunchSwitch) return null;
        var raw = args[1];
        if (raw.Length == 0 || raw.Contains('"') || raw.Any(char.IsControl)) return null;
        if (MailDraft.IsMailto(raw))
            return raw.Length <= 16382 ? raw : MailDraft.Parse(raw)?.SystemLink()?.OriginalString;
        if (Uri.TryCreate(raw, UriKind.Absolute, out var link))
        {
            if (link.Scheme is "http" or "https" && Address.TryNavigate(raw, out var page)) return page.AbsoluteUri;
            if (raw.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
            {
                if (!link.IsFile || link.IsUnc || link.Host.Length != 0 || link.Query.Length != 0 || link.Fragment.Length != 0)
                    return null;
                raw = link.LocalPath;
            }
        }
        if (Address.LocalFile(raw) is not { } file) return null;
        return Path.GetExtension(file.LocalPath).ToLowerInvariant() is ".htm" or ".html" ? file.AbsoluteUri : null;
    }

    public static bool HandlesWeb(string? http, string? https) =>
        string.Equals(http, Protocol, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(https, Protocol, StringComparison.OrdinalIgnoreCase);

    public static bool HandlesMail(string? id, string? executable) =>
        string.Equals(id, MailProtocol, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(id, Protocol, StringComparison.OrdinalIgnoreCase) ||
        executable?.Replace('/', '\\').EndsWith(@"\Search.exe", StringComparison.OrdinalIgnoreCase) == true;
}
