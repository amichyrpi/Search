using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace Search.Windows;

internal static class DownloadMark
{
    private const string ZoneHeader = "[ZoneTransfer]";

    internal static void Apply(string path, string? source = null)
    {
        try
        {
            var stream = path + ":Zone.Identifier";
            List<string> lines;
            try { lines = [.. File.ReadAllLines(stream)]; }
            catch (FileNotFoundException)
            {
                using var policy = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Policies\Attachments");
                if (policy?.GetValue("SaveZoneInformation") is 1) return;
                lines = [ZoneHeader, "ZoneId=3"];
            }

            // WebView2 can include both URLs in its own mark. Keep its security zone and
            // other metadata, and use only the same sanitized origin as the Downloads list.
            lines.RemoveAll(line =>
            {
                var separator = line.IndexOf('=');
                if (separator < 0) return false;
                var key = line.AsSpan(0, separator).Trim();
                return key.Equals("HostUrl", StringComparison.OrdinalIgnoreCase) ||
                    key.Equals("ReferrerUrl", StringComparison.OrdinalIgnoreCase);
            });
            var header = lines.FindIndex(line => line.Trim().Equals(ZoneHeader, StringComparison.OrdinalIgnoreCase));
            if (header < 0)
            {
                lines.InsertRange(0, [ZoneHeader, "ZoneId=3"]);
                header = 0;
            }
            var address = Loot.AddressOf(source);
            if (address.Length != 0) lines.Insert(header + 1, "HostUrl=" + address);
            File.WriteAllLines(stream, lines);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException or
            System.Security.SecurityException)
        {
            // Some destinations, including FAT and exFAT, do not support zone streams.
        }
    }
}

internal static class DownloadRecycleBin
{
    internal static void Recycle(string path, IntPtr owner)
    {
        // Request recycling explicitly. Keep the shell's warning if a volume cannot recycle the file.
        const uint silent = 0x0004, allowUndo = 0x0040, noErrorUi = 0x0400, noConnectedFiles = 0x2000,
            warnBeforePermanentDelete = 0x4000, recycleOnDelete = 0x00080000, earlyFailure = 0x00100000;
        var type = Type.GetTypeFromCLSID(new Guid("3AD05575-8857-4850-9277-11B85BDB8E09"), throwOnError: true)!;
        var operation = (IFileOperation)Activator.CreateInstance(type)!;
        try
        {
            operation.SetOwnerWindow(owner);
            operation.SetOperationFlags(silent | allowUndo | noErrorUi | noConnectedFiles |
                warnBeforePermanentDelete | recycleOnDelete | earlyFailure);
            var itemId = new Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE");
            Marshal.ThrowExceptionForHR(SHCreateItemFromParsingName(path, IntPtr.Zero, in itemId, out var item));
            try
            {
                operation.DeleteItem(item, IntPtr.Zero);
                operation.PerformOperations();
                operation.GetAnyOperationsAborted(out var aborted);
                if (aborted) throw new IOException("Windows couldn't recycle the previous file.");
            }
            finally { Marshal.Release(item); }
        }
        finally { Marshal.ReleaseComObject(operation); }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHCreateItemFromParsingName(string path, IntPtr bindContext, in Guid interfaceId, out IntPtr item);

    [ComImport, Guid("947AAB5F-0A5C-4C13-B4D6-4BF7836FC9F8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileOperation
    {
        // The declarations follow the shell interface's vtable order.
        void Advise(IntPtr sink, out uint cookie);
        void Unadvise(uint cookie);
        void SetOperationFlags(uint flags);
        void SetProgressMessage([MarshalAs(UnmanagedType.LPWStr)] string message);
        void SetProgressDialog(IntPtr dialog);
        void SetProperties(IntPtr properties);
        void SetOwnerWindow(IntPtr window);
        void ApplyPropertiesToItem(IntPtr item);
        void ApplyPropertiesToItems(IntPtr items);
        void RenameItem(IntPtr item, [MarshalAs(UnmanagedType.LPWStr)] string name, IntPtr sink);
        void RenameItems(IntPtr items, [MarshalAs(UnmanagedType.LPWStr)] string name);
        void MoveItem(IntPtr item, IntPtr destination, [MarshalAs(UnmanagedType.LPWStr)] string name, IntPtr sink);
        void MoveItems(IntPtr items, IntPtr destination);
        void CopyItem(IntPtr item, IntPtr destination, [MarshalAs(UnmanagedType.LPWStr)] string name, IntPtr sink);
        void CopyItems(IntPtr items, IntPtr destination);
        void DeleteItem(IntPtr item, IntPtr sink);
        void DeleteItems(IntPtr items);
        void NewItem(IntPtr destination, uint attributes, [MarshalAs(UnmanagedType.LPWStr)] string name,
            [MarshalAs(UnmanagedType.LPWStr)] string template, IntPtr sink);
        void PerformOperations();
        void GetAnyOperationsAborted([MarshalAs(UnmanagedType.Bool)] out bool aborted);
    }
}
