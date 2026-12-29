using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Web.WebView2.Core;
using Microsoft.Win32.SafeHandles;

namespace Search.Windows;

internal static class FileReadRoot
{
    // Tracking registers a file: filter for views using this handler. It only
    // narrows file: requests and never enables Chromium's file access flags.
    internal static Action<CoreWebView2WebResourceRequestedEventArgs, string> Observe(
        CoreWebView2 core, CoreWebView2Environment environment, string home)
    {
        (ulong Id, string Path)? opening = null;
        string? root = null, physicalRoot = null;
        core.NavigationStarting += (_, args) =>
        {
            if (args.Cancel) return;
            opening = Uri.TryCreate(args.Uri, UriKind.Absolute, out var url) && url.IsFile && url.Host.Length == 0
                ? (args.NavigationId, url.LocalPath) : null;
        };
        core.ContentLoading += (_, args) =>
        {
            root = physicalRoot = null;
            if (!args.IsErrorPage && opening is { } page && page.Id == args.NavigationId &&
                Path.GetDirectoryName(page.Path) is { } folder && ForFolder(folder, home) is { } allowed)
            {
                root = allowed + Path.DirectorySeparatorChar;
                if (FinalPath(allowed) is { } actual) physicalRoot = actual + Path.DirectorySeparatorChar;
            }
            if (opening?.Id == args.NavigationId) opening = null;
        };
        core.NavigationCompleted += (_, args) =>
        {
            if (opening?.Id == args.NavigationId) opening = null;
        };
        // Use the existing request handler so ordinary web resources incur
        // no second WebView2 callback or COM round trip to read the URL.
        return (args, address) =>
        {
            if (Uri.TryCreate(address, UriKind.Absolute, out var url) && url.IsFile && url.Host.Length == 0)
            {
                var path = url.LocalPath;
                if (args.ResourceContext == CoreWebView2WebResourceContext.Document &&
                    Same(path, opening?.Path)) return;
                if (root != null && physicalRoot != null && path.StartsWith(root, StringComparison.OrdinalIgnoreCase) &&
                    FinalPath(path) is { } resolved && resolved.StartsWith(physicalRoot, StringComparison.Ordinal)) return;
            }
            args.Response = environment.CreateWebResourceResponse(null, 403, "Forbidden", "");
        };
    }

    // Keep the address as opened (including query and fragment). Compare the
    // actual folders too, so junctions and alternate spellings cannot widen it.
    internal static string? ForFolder(string folder, string home)
    {
        var physicalHome = FinalPath(home);
        var physical = FinalPath(folder);
        if (physicalHome == null || physical == null || TooWide(folder, home) || TooWide(physical, physicalHome))
            return null;
        var root = folder;
        for (var level = 0; level < 2; level++)
        {
            var up = Path.GetDirectoryName(root);
            if (up == null || Broad(up, home) || FinalPath(up) is not { } actual || Broad(actual, physicalHome) ||
                !Same(Path.GetDirectoryName(physical), actual)) break;
            root = up;
            physical = actual;
        }
        return root;

        static bool TooWide(string path, string home) =>
            Path.GetDirectoryName(path) == null || Same(path, home) || Same(path, Path.GetDirectoryName(home));
        static bool Broad(string path, string home) =>
            TooWide(path, home) || Path.GetDirectoryName(path) is not { } parent || TooWide(parent, home);
    }

    private static bool Same(string? left, string? right) => left != null && right != null &&
        string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    internal static string? FinalPath(string path)
    {
        if (path.Length < 3 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] != '\\' ||
            path.AsSpan(2).Contains(':')) return null;
        using var handle = CreateFileW(path, 0, FileShare.ReadWrite | FileShare.Delete, IntPtr.Zero,
            FileMode.Open, 0x02000000 /* FILE_FLAG_BACKUP_SEMANTICS for directories */, IntPtr.Zero);
        if (handle.IsInvalid) return null;
        var buffer = new StringBuilder(32768);
        var length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Capacity, 0);
        if (length == 0 || length >= buffer.Capacity) return null;
        var final = buffer.ToString();
        return final.StartsWith(@"\\?\", StringComparison.Ordinal) && final.Length >= 7 && final[5] == ':'
            ? final[4..] : null;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share, IntPtr security,
        FileMode mode, uint flags, IntPtr template);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, StringBuilder path, uint size, uint flags);
}
