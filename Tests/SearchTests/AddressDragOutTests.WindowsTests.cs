using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using ComData = System.Runtime.InteropServices.ComTypes.IDataObject;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static void ExerciseAddressDragOut()
    {
        const string page = "https://example.test/course?v=1&x=%41#part";
        var data = AddressFieldMenu.DraggedLink(new Uri(page.Replace("://", "://me:made-up@")), "A course: part 1")!;
        Check(AddressFieldMenu.Read(() => data, true) == page &&
            data.GetData(DataFormats.UnicodeText) as string == page, "Drag carries a credential-free URL and plain text.");
        var file = VirtualFile(data);
        Check(file.Name == "A course- part 1.url" && file.Content == $"[InternetShortcut]\r\nURL={page}\r\n",
            "The Windows shell gets a named Internet Shortcut with the same destination.");
        foreach (var (title, wanted) in new[]
        {
            (new string('a', 300), new string('a', 193)),
            (new string('長', 100), new string('長', 85)),
            (string.Concat(Enumerable.Repeat("👍🏽", 40)), string.Concat(Enumerable.Repeat("👍🏽", 31))),
            ("CON", "_CON"), ("lpt1.foo", "_lpt1.foo"), ("../folder/name", "..-folder-name"),
            ("...", "example.test")
        })
            Check(VirtualFile(AddressFieldMenu.DraggedLink(new Uri(page), title)!).Name == wanted + ".url",
                "Shortcut title respects character, byte and Windows filename limits for " + title);
        foreach (var target in new Uri?[] { null, new("search://settings"), new("file:///W:/test"), new("about:blank") })
            Check(AddressFieldMenu.DraggedLink(target, "other") == null, "Internal and file addresses cannot be dragged.");

        static (string Name, string Content) VirtualFile(ComData source)
        {
            var descriptor = ReadFormat(source, "FileGroupDescriptorW", -1, 596);
            Check(BitConverter.ToInt32(descriptor) == 1, "The shell receives one virtual file.");
            var name = Encoding.Unicode.GetString(descriptor, 76, 520).TrimEnd('\0');
            var size = BitConverter.ToInt32(descriptor, 72);
            Check(size is > 0 and < 1024, "Shortcut has a valid file size.");
            var bytes = ReadFormat(source, "FileContents", 0, size);
            return (name, Encoding.ASCII.GetString(bytes));
        }

        static byte[] ReadFormat(ComData source, string format, int index, int size)
        {
            var request = new FORMATETC
            {
                cfFormat = unchecked((short)DataFormats.GetDataFormat(format).Id),
                dwAspect = DVASPECT.DVASPECT_CONTENT, lindex = index, tymed = TYMED.TYMED_HGLOBAL
            };
            Check(source.QueryGetData(ref request) == 0, "Shell can request " + format);
            source.GetData(ref request, out var medium);
            try
            {
                Check(medium.tymed == TYMED.TYMED_HGLOBAL && GlobalSize(medium.unionmember) >= (nuint)size,
                    "Shell receives enough data for " + format);
                var pointer = GlobalLock(medium.unionmember);
                Check(pointer != 0, "Shell can read " + format);
                try
                {
                    var bytes = new byte[size];
                    Marshal.Copy(pointer, bytes, 0, size);
                    return bytes;
                }
                finally { GlobalUnlock(medium.unionmember); }
            }
            finally { ReleaseStgMedium(ref medium); }
        }
    }

    [DllImport("kernel32.dll")] private static extern nuint GlobalSize(nint memory);
    [DllImport("kernel32.dll")] private static extern nint GlobalLock(nint memory);
    [DllImport("kernel32.dll")] private static extern bool GlobalUnlock(nint memory);
    [DllImport("ole32.dll")] private static extern void ReleaseStgMedium(ref STGMEDIUM medium);
}
