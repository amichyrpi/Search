using System.Runtime.InteropServices;
using Windows.Graphics.Effects;
using Windows.UI.Composition;
using Windows.UI.Composition.Desktop;
using WinRT;

namespace Search.Windows;

// WPF draws below a DesktopWindowTarget attached to its own HWND. Give the
// blur a non-interactive surface immediately behind Search so it can sample
// the desktop without blurring or obscuring any WPF or WebView content.
internal sealed class DesktopGlass : IDisposable
{
    private const string BlurRadius = "Blur.StandardDeviation";
    private readonly nint window;
    private nint layer;
    private Compositor? compositor;
    private DesktopWindowTarget? target;
    private global::Windows.UI.Composition.ContainerVisual? sheet;
    private readonly List<SpriteVisual> panes = [];
    internal Rect? Hole { get; private set; }
#if SEARCH_SMOKE_TESTS
    internal nint Handle => layer;
#endif
    private Size client;
    private CompositionEffectBrush? effect;
    private CompositionBackdropBrush? background;
    private bool placing;

    private DesktopGlass(nint window) => this.window = window;

    internal static DesktopGlass? Create(nint window, GlassStyle style, bool square)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000)) return null;
        var glass = new DesktopGlass(window);
        try
        {
            glass.Open(style);
            glass.Place(square);
            return glass;
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException or NotSupportedException
            or ArgumentException or InvalidOperationException or UnauthorizedAccessException)
        {
            glass.Dispose();
            return null;
        }
    }

    private void Open(GlassStyle style)
    {
        const uint noActivate = 0x08000000, noRedirectionBitmap = 0x00200000, toolWindow = 0x80, transparent = 0x20;
        const uint popup = 0x80000000, disabled = 0x08000000;
        layer = CreateWindowEx(noActivate | noRedirectionBitmap | toolWindow | transparent,
            "Static", "", popup | disabled, 0, 0, 0, 0, 0, 0, 0, 0);
        if (layer == 0) throw new InvalidOperationException("Could not create the glass surface.");

        EnsureQueue();
        compositor = new Compositor();
        compositor.As<ICompositorDesktopInterop>().CreateDesktopWindowTarget(layer, false, out var pointer);
        try { target = DesktopWindowTarget.FromAbi(pointer); }
        finally { Marshal.Release(pointer); }

        var blur = new DesktopBlur(Radius(style));
        using var factory = compositor.CreateEffectFactory(blur, [BlurRadius]);
        if (factory.ExtendedError is { } error) throw new InvalidOperationException("Desktop blur unavailable.", error);
        effect = factory.CreateBrush();
        background = compositor.CreateBackdropBrush();
        effect.SetSourceParameter(DesktopBlur.Input, background);
        sheet = compositor.CreateContainerVisual();
        sheet.RelativeSizeAdjustment = new(1, 1);
        for (var i = 0; i < 4; i++)
        {
            var pane = compositor.CreateSpriteVisual();
            pane.Brush = effect;
            panes.Add(pane);
            sheet.Children.InsertAtTop(pane);
        }
        target.Root = sheet;
    }

    private float Radius(GlassStyle style) =>
        (style == GlassStyle.Liquid ? 8f : 17f) * GetDpiForWindow(window) / 96f;

    internal bool TrySetStyle(GlassStyle style)
    {
        if (effect == null) return false;
        try
        {
            effect.Properties.InsertScalar(BlurRadius, Radius(style));
            return true;
        }
        catch (Exception error) when (error is COMException or InvalidOperationException or ArgumentException)
        {
            return false;
        }
    }

    internal void Place(bool square)
    {
        if (layer == 0 || placing) return;
        placing = true;
        try
        {
            if (!IsWindowVisible(window) || IsIconic(window) || !GetClientRect(window, out var rect) ||
                rect.Right <= 0 || rect.Bottom <= 0 || !ClientToScreen(window, ref rect))
            {
                ShowWindow(layer, 0);
                return;
            }

            // ClientToScreen maps the first POINT only. Right/Bottom retain
            // the client width and height, excluding the maximized resize frame.
            var size = new Size(rect.Right, rect.Bottom);
            if (size != client)
            {
                client = size;
                LayoutWhole();
            }
            UpdateCorners(square);
            const uint noActivate = 0x10, show = 0x40, noOwnerZOrder = 0x200;
            SetWindowPos(layer, window, rect.Left, rect.Top, rect.Right, rect.Bottom, noActivate | show | noOwnerZOrder);
        }
        finally { placing = false; }
    }

    // Explicitly resize the sampling visual when the HWND changes extent.
    // A relative visual alone can keep sampling the pre-restore frame.
    // Once still, four non-overlapping strips avoid sampling the desktop
    // under opaque web content. Coordinates on this target are device pixels.
    internal void Whole()
    {
        if (Hole == null) return;
        LayoutWhole();
    }

    private void LayoutWhole()
    {
        Hole = null;
        panes[0].Size = new((float)client.Width, (float)client.Height);
        for (var i = 1; i < panes.Count; i++)
        {
            panes[i].Size = default;
            panes[i].Offset = default;
        }
    }

    internal void Cut(Rect screen, double scale)
    {
        if (layer == 0 || !GetClientRect(window, out var rect) || !ClientToScreen(window, ref rect)) return;
        screen.Offset(-rect.Left, -rect.Top);
        screen.Inflate(-16 * scale, -16 * scale);
        screen.Intersect(new Rect(client));
        if (screen.Width <= 40 * scale || screen.Height <= 40 * scale) return;
        var left = Math.Ceiling(screen.Left);
        var right = Math.Floor(screen.Right);
        var top = Math.Ceiling(screen.Top);
        var bottom = Math.Floor(screen.Bottom);
        Hole = new Rect(left, top, right - left, bottom - top);
        PlacePane(0, 0, 0, client.Width, top);
        PlacePane(1, 0, bottom, client.Width, client.Height - bottom);
        PlacePane(2, 0, top, left, bottom - top);
        PlacePane(3, right, top, client.Width - right, bottom - top);

        void PlacePane(int index, double x, double y, double width, double height)
        {
            panes[index].Offset = new((float)x, (float)y, 0);
            panes[index].Size = new((float)width, (float)height);
        }
    }

    private int lastCorners;

    internal void UpdateCorners(bool square)
    {
        if (layer == 0) return;
        int corners = square || IsZoomed(window) ? 1 : 2;
        if (corners != lastCorners)
        {
            _ = DwmSetWindowAttribute(layer, 33, ref corners, sizeof(int));
            lastCorners = corners;
        }
    }

    public void Dispose()
    {
        if (layer == 0) return;
        var handle = layer;
        layer = 0;
        DestroyWindow(handle);
        target?.Dispose();
        foreach (var pane in panes) pane.Dispose();
        panes.Clear();
        sheet?.Dispose();
        effect?.Dispose();
        background?.Dispose();
        compositor?.Dispose();
    }

    // WebView or another component may already own the thread's queue.
    [ThreadStatic] private static global::Windows.System.DispatcherQueueController? queue;

    private static void EnsureQueue()
    {
        if (queue != null || global::Windows.System.DispatcherQueue.GetForCurrentThread() != null) return;
        var options = new QueueOptions { Size = Marshal.SizeOf<QueueOptions>(), Thread = 2, Apartment = 2 }; // current STA
        Marshal.ThrowExceptionForHR(CreateDispatcherQueueController(options, out var pointer));
        try { queue = global::Windows.System.DispatcherQueueController.FromAbi(pointer); }
        finally { Marshal.Release(pointer); }
        System.Windows.Threading.Dispatcher.CurrentDispatcher.ShutdownStarted += (_, _) => _ = queue?.ShutdownQueueAsync();
    }

    [StructLayout(LayoutKind.Sequential)] private struct QueueOptions { public int Size, Thread, Apartment; }
    [StructLayout(LayoutKind.Sequential)] private struct Bounds { public int Left, Top, Right, Bottom; }

    [ComImport, Guid("29E691FA-4567-4DCA-B319-D0F207EB6807"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ICompositorDesktopInterop
    {
        void CreateDesktopWindowTarget(nint hwnd, [MarshalAs(UnmanagedType.Bool)] bool onTop, out nint target);
    }

    [DllImport("CoreMessaging.dll")] private static extern int CreateDispatcherQueueController(QueueOptions options, out nint queue);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint CreateWindowEx(uint exStyle, string name, string title, uint style, int x, int y, int width, int height,
        nint parent, nint menu, nint instance, nint param);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")] private static extern bool ShowWindow(nint hwnd, int command);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(nint hwnd);
    [DllImport("user32.dll")] private static extern bool IsZoomed(nint hwnd);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll")] private static extern bool GetClientRect(nint hwnd, out Bounds bounds);
    [DllImport("user32.dll")] private static extern bool ClientToScreen(nint hwnd, ref Bounds bounds);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(nint hwnd);
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(nint hwnd, int attribute, ref int value, int size);
}

// The compositor consumes this Direct2D effect description at factory creation.
// No desktop capture, per-frame callbacks or Win2D runtime are needed.
[ComVisible(true), Guid("2FC57384-A068-44D7-A331-30982FCF7177"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IGraphicsEffectD2D1Interop
{
    void GetEffectId(out Guid id);
    void GetNamedPropertyMapping([MarshalAs(UnmanagedType.LPWStr)] string name, out uint index, out uint mapping);
    void GetPropertyCount(out uint count);
    void GetProperty(uint index, out nint value);
    void GetSource(uint index, out nint source);
    void GetSourceCount(out uint count);
}

[ComVisible(true)]
public sealed class DesktopBlur(float radius) : IGraphicsEffect, IGraphicsEffectSource, IGraphicsEffectD2D1Interop, ICustomQueryInterface
{
    internal const string Input = "desktop";
    private readonly CompositionEffectSourceParameter parameter = new(Input);
    public string Name { get; set; } = "Blur";

    public CustomQueryInterfaceResult GetInterface(ref Guid iid, out nint pointer)
    {
        pointer = 0;
        if (iid != typeof(IGraphicsEffectD2D1Interop).GUID) return CustomQueryInterfaceResult.NotHandled;
        pointer = Marshal.GetComInterfaceForObject(this, typeof(IGraphicsEffectD2D1Interop), CustomQueryInterfaceMode.Ignore);
        return CustomQueryInterfaceResult.Handled;
    }

    public void GetEffectId(out Guid id) => id = new Guid("1feb6d69-2fe6-4ac9-8c58-1d7f93e7a6a5");
    public void GetNamedPropertyMapping(string name, out uint index, out uint mapping)
    {
        index = name switch { "StandardDeviation" => 0, "Optimization" => 1, "BorderMode" => 2, _ => throw new ArgumentException(nameof(name)) };
        mapping = 1; // direct
    }

    public void GetPropertyCount(out uint count) => count = 3;
    public void GetProperty(uint index, out nint value)
    {
        // Standard deviation in physical pixels, balanced quality, hard
        // borders. Clamp samples rather than fading through the screen edge.
        if (index >= 3) throw new ArgumentOutOfRangeException(nameof(index));
        var boxed = index == 0 ? MarshalInspectable<object>.FromManaged(radius) : MarshalInspectable<object>.FromManaged(1u);
        try
        {
            var property = new Guid("4BD682DD-7554-40E9-9A9B-82654EDE7E62"); // IPropertyValue
            Marshal.ThrowExceptionForHR(Marshal.QueryInterface(boxed, ref property, out value));
        }
        finally { Marshal.Release(boxed); }
    }

    public void GetSourceCount(out uint count) => count = 1;
    public void GetSource(uint index, out nint source)
    {
        if (index != 0) throw new ArgumentOutOfRangeException(nameof(index));
        source = MarshalInterface<IGraphicsEffectSource>.FromManaged(parameter);
    }
}
