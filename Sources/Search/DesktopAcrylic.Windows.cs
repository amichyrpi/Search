using System.Numerics;
using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Composition.SystemBackdrops;
using Windows.System;
using Windows.UI.Composition;
using Windows.UI.Composition.Desktop;
using WinRT;

namespace Search.Windows;

internal sealed class DesktopAcrylic : IDisposable
{
    private const int UseHostBackdropBrush = 17;
    private const string RuntimeFamily = "Microsoft.WindowsAppRuntime.1.8_8wekyb3d8bbwe";
    private static readonly Lazy<bool> RuntimeAttached = new(AttachRuntime);
    // The WPF UI thread and the package graph both live until the process exits.
    private static DispatcherQueueController? queue;
    private static Compositor? compositor;

    private readonly nint hwnd;
    private readonly DesktopAcrylicController controller;
    private readonly DesktopWindowTarget target;
    private readonly SystemBackdropConfiguration configuration;

    private DesktopAcrylic(nint hwnd, DesktopAcrylicController controller, DesktopWindowTarget target,
        SystemBackdropConfiguration configuration)
    {
        this.hwnd = hwnd;
        this.controller = controller;
        this.target = target;
        this.configuration = configuration;
    }

    internal static DesktopAcrylic? TryAttach(nint hwnd, bool dark, bool active)
    {
        try
        {
            return RuntimeAttached.Value ? Create(hwnd, dark, active) : null;
        }
        catch (Exception error) when (error is COMException or InvalidCastException or InvalidOperationException or
            TypeLoadException or DllNotFoundException or EntryPointNotFoundException or FileNotFoundException or BadImageFormatException)
        {
            return null;
        }
    }

    private static DesktopAcrylic? Create(nint hwnd, bool dark, bool active)
    {
        if (!DesktopAcrylicController.IsSupported() || !SetHostBrush(hwnd, true)) return null;

        DesktopWindowTarget? target = null;
        DesktopAcrylicController? controller = null;
        bool attached = false;
        try
        {
            if (DispatcherQueue.GetForCurrentThread() == null)
                queue ??= CreateQueue();
            compositor ??= new Compositor();
            var interop = compositor.As<ICompositorDesktopInterop>();
            interop.CreateDesktopWindowTarget(hwnd, false, out var pointer);
            try { target = DesktopWindowTarget.FromAbi(pointer); }
            finally { Marshal.Release(pointer); }

            // SetTarget needs a sized composition root before its first dispatcher callback.
            target.Root = compositor.CreateContainerVisual();
            target.Root.RelativeSizeAdjustment = Vector2.One;
            controller = new DesktopAcrylicController();
            var configuration = new SystemBackdropConfiguration { Theme = Theme(dark), IsInputActive = active };
            controller.SetSystemBackdropConfiguration(configuration);
            attached = controller.SetTarget(Win32Interop.GetWindowIdFromWindow(hwnd), target);
            return attached ? new DesktopAcrylic(hwnd, controller, target, configuration) : null;
        }
        finally
        {
            if (!attached) Release(hwnd, controller, target);
        }
    }

    internal void UpdateTheme(bool dark) => configuration.Theme = Theme(dark);
    internal void UpdateActivation(bool active) => configuration.IsInputActive = active;

    private static SystemBackdropTheme Theme(bool dark) => dark ? SystemBackdropTheme.Dark : SystemBackdropTheme.Light;

    public void Dispose() => Release(hwnd, controller, target);

    private static void Release(nint hwnd, DesktopAcrylicController? controller, DesktopWindowTarget? target)
    {
        try { controller?.Dispose(); }
        finally
        {
            try { target?.Dispose(); }
            finally { SetHostBrush(hwnd, false); }
        }
    }

    private static bool SetHostBrush(nint hwnd, bool enabled)
    {
        int value = enabled ? 1 : 0;
        return DwmSetWindowAttribute(hwnd, UseHostBackdropBrush, ref value, sizeof(int)) >= 0;
    }

    private static bool AttachRuntime()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22621)) return false;
        // The 1.8 package family pins the runtime line. Windows resolves the installed architecture
        // and keeps the selected framework available for the lifetime of the process.
        if (TryCreatePackageDependency(0, RuntimeFamily, 0, 0, 0, null, 0, out var id) < 0) return false;
        try { return AddPackageDependency(id, 0, 0, out _, 0) >= 0; }
        finally { HeapFree(GetProcessHeap(), 0, id); }
    }

    private static DispatcherQueueController CreateQueue()
    {
        var options = new QueueOptions(Marshal.SizeOf<QueueOptions>(), 2, 2); // Current thread, COM STA
        Marshal.ThrowExceptionForHR(CreateDispatcherQueueController(options, out var pointer));
        try { return DispatcherQueueController.FromAbi(pointer); }
        finally { Marshal.Release(pointer); }
    }

    [ComImport, Guid("29E691FA-4567-4DCA-B319-D0F207EB6807"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ICompositorDesktopInterop
    {
        void CreateDesktopWindowTarget(nint hwnd, [MarshalAs(UnmanagedType.Bool)] bool topmost, out nint target);
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct QueueOptions(int Size, int ThreadType, int ApartmentType);

    [DllImport("CoreMessaging.dll")]
    private static extern int CreateDispatcherQueueController(QueueOptions options, out nint controller);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint hwnd, int attribute, ref int enabled, int size);

    [DllImport("kernelbase.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int TryCreatePackageDependency(nint sid, string family, ulong minVersion, int architecture,
        int lifetime, string? artifact, int options, out nint id);

    [DllImport("kernelbase.dll", ExactSpelling = true)]
    private static extern int AddPackageDependency(nint id, int rank, int options, out nint context, nint packageFullName);

    [DllImport("kernel32.dll")]
    private static extern nint GetProcessHeap();

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool HeapFree(nint heap, int flags, nint memory);
}
