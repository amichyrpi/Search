using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace Search.Windows;

internal sealed partial class App
{
    internal DefaultBrowser.Registration? RegistrationForTest { get; set; }
}

internal static class DefaultBrowser
{
    private const uint IsProtocol = 0x1000;
    private const uint AssociationChanged = 0x08000000;
    private const uint Flush = 0x1000;
    internal enum AssociationString : uint { Executable = 2, FriendlyAppName = 4, ProgId = 20 }

    // Ask the shell for the effective handler. UserChoice is owned by Windows.
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int AssocQueryStringW(uint flags, AssociationString kind, string protocol, string? verb,
        StringBuilder output, ref uint length);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern void SHChangeNotify(uint eventId, uint flags, nint item1, nint item2);

    internal sealed record Registration(string Executable, Func<string, string, string?> Read,
        Action<BrowserRegistration.Entry> Write, Action<string> Open);

    private static App? Test => Application.Current is App { IsTest: true } test ? test : null;

    internal static string? Handler(string protocol, AssociationString kind) => Test is { } test
        ? test.DefaultAssociationForTest?.Invoke(protocol, kind) : QueryWindowsHandler(protocol, kind);

    internal static string? QueryWindowsHandler(string protocol, AssociationString kind)
    {
        var value = new StringBuilder(32768);
        var length = (uint)value.Capacity;
        return AssocQueryStringW(IsProtocol, kind, protocol, null, value, ref length) == 0 && value.Length != 0
            ? value.ToString() : null;
    }

    // All installations share the same ProgIDs. Keep Make default available
    // when an older copy is registered or its executable can no longer be resolved.
    private static bool CurrentCopy(string? executable) =>
        !string.IsNullOrEmpty(executable) && string.Equals(executable,
            Test?.RegistrationForTest?.Executable ?? Environment.ProcessPath, StringComparison.OrdinalIgnoreCase);

    internal static string? MailHandlerName => Handler("mailto", AssociationString.FriendlyAppName);
    internal static bool IsBrowserDefault =>
        BrowserRegistration.HandlesWeb(Handler("http", AssociationString.ProgId), Handler("https", AssociationString.ProgId)) &&
        CurrentCopy(Handler("http", AssociationString.Executable)) && CurrentCopy(Handler("https", AssociationString.Executable));

    private static (string? Id, string? App) MailHandler =>
        (Handler("mailto", AssociationString.ProgId), Handler("mailto", AssociationString.Executable));

    internal static bool IsMailDefault => CurrentCopy(Handler("mailto", AssociationString.Executable));

    // Switching back to "Your mail app" can leave Search registered for mailto. Never
    // invoke ourselves again. Let the user pick another handler if there is no safe default.
    internal static bool PickMailApp
    {
        get
        {
            var (id, app) = MailHandler;
            return (id == null && app == null) || BrowserRegistration.HandlesMail(id, app);
        }
    }

    internal static void OpenPicker() => Register(includeMail: false);
    internal static void OpenMailPicker() => Register(includeMail: true);

    private static void Register(bool includeMail)
    {
        var registration = Test is { } test ? test.RegistrationForTest : WindowsRegistration();
        if (registration == null) return;
        BrowserRegistration.Write(registration.Executable, includeMail, registration.Read, registration.Write);
        registration.Open(BrowserRegistration.SettingsUri);
    }

    private static Registration WindowsRegistration()
    {
        var executable = Environment.ProcessPath ?? throw new InvalidOperationException("Search couldn't locate its executable.");
        var user = Registry.CurrentUser;
        return new(executable, (path, name) =>
        {
            using var key = user.OpenSubKey(path);
            return key?.GetValue(name) as string;
        }, entry =>
        {
            using var key = user.CreateSubKey(entry.Key);
            key.SetValue(entry.Name, entry.Value, RegistryValueKind.String);
        }, uri =>
        {
            SHChangeNotify(AssociationChanged, Flush, 0, 0);
            App.OpenSystem(uri);
        });
    }
}
