using System.Runtime.InteropServices;
using System.Text.Json;

namespace Search.Windows;

// A user-initiated, read-only snapshot for PowerShell (Get-Clipboard -Raw |
// ConvertFrom-Json). The isolated agent bridge has no route to this data.
internal sealed partial class BrowserWindow
{
    internal void CopyWindowTabsJson()
    {
        if (closed || PrivateWindow || Transient || Active is not { Private: false } active) return;
        try
        {
            var json = WindowTabsJson(CurrentTabs, active, browser.Space.Name,
                AddressProfileName(CurrentProfile, browser.Space.Name), tab =>
                {
                    if (!web.TryGetValue(tab.Id, out var page))
                        return (Uri.TryCreate(tab.Url, UriKind.Absolute, out var saved) ? saved : null, tab.Title);
                    // Never substitute a typed address or a destination still loading.
                    if (page.Loading || page.Core is not { } core) return (null, null);
                    return (page.Source, core.DocumentTitle);
                });
            WriteAddressClipboard(new DataObject(DataFormats.UnicodeText, json));
            Status("Window tabs copied as JSON.");
        }
        catch (COMException) { Status("Could not copy window tabs."); }
    }

    internal static string WindowTabsJson(IEnumerable<Tab> tabs, Tab? active, string space, string profile,
        Func<Tab, (Uri? Source, string? Title)> page)
    {
        var shown = tabs.Where(tab => !tab.Private).ToArray();
        var index = Array.FindIndex(shown, tab => tab == active);
        var rows = shown.Select(tab =>
        {
            var (source, title) = page(tab);
            if (source is not { Scheme: "https" or "http" }) return new { url = "", name = "" };
            // A browser-generated title may repeat the raw address.
            return new { url = Address.ForCopy(source), name = source.UserInfo.Length == 0 ? title ?? "" : "" };
        }).ToArray();
        return JsonSerializer.Serialize(new
        {
            tabs = rows,
            currentTab = index >= 0 ? rows[index] : null,
            space = index >= 0 ? space : null,
            profile = index >= 0 ? profile : null
        });
    }
}
