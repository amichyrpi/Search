using System.Security.Cryptography;
using System.Windows.Media.Imaging;

namespace Search.Windows;

// Store only the small preview already captured while a non-private tab was
// visible. A delete-on-close handle owns the file even if the process quits.
internal sealed class KeptPicture : IDisposable
{
    private readonly FileStream file;
    private WeakReference<BitmapSource>? cache;
    internal string FileName => file.Name;

    private KeptPicture(FileStream file) => this.file = file;

    internal static KeptPicture? Store(string directory, BitmapSource picture, bool isPrivate)
    {
        if (isPrivate || !picture.IsFrozen || (long)picture.PixelWidth * picture.PixelHeight > 1024 * 1024) return null;
        FileStream? stream = null;
        try
        {
            using var png = new MemoryStream();
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(picture));
            encoder.Save(png);
            var encrypted = ProtectedData.Protect(png.ToArray(), null, DataProtectionScope.CurrentUser);
            stream = new FileStream(Path.Combine(directory, $"preview-{Guid.NewGuid():N}.tmp"),
                FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 4096,
                FileOptions.DeleteOnClose);
            stream.Write(encrypted);
            stream.Flush();
            return new KeptPicture(stream);
        }
        catch (Exception error) when (Unavailable(error))
        {
            stream?.Dispose();
            return null;
        }
    }

    internal BitmapSource? Read()
    {
        if (cache != null && cache.TryGetTarget(out var existing)) return existing;
        try
        {
            file.Position = 0;
            var bytes = new byte[file.Length];
            file.ReadExactly(bytes);
            using var png = new MemoryStream(ProtectedData.Unprotect(bytes, null, DataProtectionScope.CurrentUser));
            var image = BitmapFrame.Create(png, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
            image.Freeze();
            cache = new(image);
            return image;
        }
        catch (Exception error) when (Unavailable(error)) { return null; }
    }

    private static bool Unavailable(Exception error) => error is IOException or UnauthorizedAccessException
        or InvalidOperationException or CryptographicException or NotSupportedException or ArgumentException
        or System.Runtime.InteropServices.COMException;

    public void Dispose() => file.Dispose();
}

internal sealed partial class TabPage
{
    private KeptPicture? sleepingPreview;
    internal string? SleepingPreviewFile => sleepingPreview?.FileName;

    private async Task ParkPreview()
    {
        var isPrivate = Tab.Private;
        if (disposed || isPrivate || !Tab.Suspended || lastPreview is not { } image) return;
        var directory = app.DataPath;
        var document = currentNavigationId;
        var result = await Task.Run(() => KeptPicture.Store(directory, image, isPrivate));
        if (result == null) return;
        if (disposed || Tab.Private || !Tab.Suspended || document != currentNavigationId || image != lastPreview)
        {
            result.Dispose();
            return;
        }
        ReleaseSleepingPreview();
        sleepingPreview = result;
        lastPreview = null;
        // The switcher can hold another strong reference to this exact frame.
        // It can now read the same preview through PreviewImage when needed.
        owner.ForgetSwitcherPreview(this);
    }

    private void ReleaseSleepingPreview()
    {
        sleepingPreview?.Dispose();
        sleepingPreview = null;
    }
}
