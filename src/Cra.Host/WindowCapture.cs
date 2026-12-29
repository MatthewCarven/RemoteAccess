using System.Runtime.InteropServices;
using Windows.Graphics;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using WinRT;

namespace Cra.Host;

/// <summary>One captured picture of one window: tightly packed premultiplied BGRA.</summary>
public sealed class WindowFrame
{
    public int Width, Height;
    public byte[] Pixels = [];
}

/// <summary>
/// Captures a single top-level window through Windows.Graphics.Capture, whatever is on top of it.
/// Windows only hands over a frame when the window has drawn something new.
/// </summary>
public sealed unsafe class WindowCapture : IDisposable
{
    static readonly Guid IID_IGraphicsCaptureItem = new("79C3F95B-31F7-4EC2-A464-632EF5D30760");
    static readonly Guid IID_IGraphicsCaptureItemInterop = new("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356");
    static readonly Guid IID_IGraphicsCaptureSession3 = new("F2CDD966-22AE-5EA1-9596-3A289344C3BE");

    readonly D3D _d3d;
    readonly GraphicsCaptureItem _item;
    readonly Direct3D11CaptureFramePool _pool;
    readonly GraphicsCaptureSession _session;
    SizeInt32 _poolSize;
    Direct3D11CaptureFrame? _newest;
    nint _staging;
    int _stagingWidth, _stagingHeight;

    /// <summary>False when this Windows refused to drop the coloured capture border.</summary>
    public bool BorderTurnedOff { get; }
    public bool Closed { get; private set; }

    public WindowCapture(D3D d3d, nint hwnd)
    {
        _d3d = d3d;
        _item = ItemFor(hwnd);
        _item.Closed += (_, _) => Closed = true;
        _poolSize = AtLeastOne(_item.Size);
        _pool = Direct3D11CaptureFramePool.CreateFreeThreaded(d3d.WinRtDevice, DirectXPixelFormat.B8G8R8A8UIntNormalized, 2, _poolSize);
        _session = _pool.CreateCaptureSession(_item);
        _session.IsCursorCaptureEnabled = false;
        BorderTurnedOff = TryTurnBorderOff(_session);
        _session.StartCapture();
    }

    /// <summary>The newest frame that wasn't fetched yet, or false when the window has drawn nothing new.</summary>
    /// <param name="fetch">
    /// False to leave it for later, which costs next to nothing. Still call this often: Windows stops capturing when its two
    /// buffers are full, so a frame picked up late would also be an old one.
    /// </param>
    public bool TryGetFrame(WindowFrame into, bool fetch = true)
    {
        while (_pool.TryGetNextFrame() is { } next)
        {
            _newest?.Dispose();
            _newest = next;
        }
        if (_newest is not { } newest || !fetch) return false;

        _newest = null;
        using (newest)
        {
            SizeInt32 content = AtLeastOne(newest.ContentSize);
            int width = Math.Min(content.Width, _poolSize.Width), height = Math.Min(content.Height, _poolSize.Height);
            bool resized = content.Width != _poolSize.Width || content.Height != _poolSize.Height;

            EnsureStaging(width, height);
            if (into.Pixels.Length != width * height * 4) into.Pixels = new byte[width * height * 4];
            into.Width = width;
            into.Height = height;
            nint texture = D3D.TextureOf(newest.Surface);
            try { _d3d.ReadBack(texture, _staging, width, height, into.Pixels); }
            finally { Marshal.Release(texture); }

            if (resized)
            {
                // The buffers are still the old size, so this picture is cropped. The next one won't be.
                _poolSize = content;
                _pool.Recreate(_d3d.WinRtDevice, DirectXPixelFormat.B8G8R8A8UIntNormalized, 2, _poolSize);
            }
        }
        return true;
    }

    void EnsureStaging(int width, int height)
    {
        if (_staging != 0 && _stagingWidth == width && _stagingHeight == height) return;
        if (_staging != 0) Marshal.Release(_staging);
        _staging = _d3d.CreateStaging(width, height);
        (_stagingWidth, _stagingHeight) = (width, height);
    }

    static SizeInt32 AtLeastOne(SizeInt32 s) => new() { Width = Math.Max(1, s.Width), Height = Math.Max(1, s.Height) };

    static GraphicsCaptureItem ItemFor(nint hwnd)
    {
        const string className = "Windows.Graphics.Capture.GraphicsCaptureItem";
        Marshal.ThrowExceptionForHR(WindowsCreateString(className, className.Length, out nint name));
        try
        {
            Guid interopId = IID_IGraphicsCaptureItemInterop, itemId = IID_IGraphicsCaptureItem;
            Marshal.ThrowExceptionForHR(RoGetActivationFactory(name, in interopId, out nint factory));
            try
            {
                nint item;
                var createForWindow = (delegate* unmanaged<nint, nint, Guid*, nint*, int>)D3D.Slot(factory, 3);
                Marshal.ThrowExceptionForHR(createForWindow(factory, hwnd, &itemId, &item));
                try { return GraphicsCaptureItem.FromAbi(item); }
                finally { Marshal.Release(item); }
            }
            finally { Marshal.Release(factory); }
        }
        finally { WindowsDeleteString(name); }
    }

    static bool TryTurnBorderOff(GraphicsCaptureSession session)
    {
        // IGraphicsCaptureSession3 is newer than the SDK this targets, so it is reached by hand.
        nint unk = MarshalInspectable<GraphicsCaptureSession>.FromManaged(session);
        try
        {
            Guid iid = IID_IGraphicsCaptureSession3;
            if (Marshal.QueryInterface(unk, in iid, out nint session3) < 0) return false;
            try
            {
                if (((delegate* unmanaged<nint, byte, int>)D3D.Slot(session3, 7))(session3, 0) < 0) return false;
                byte required;
                return ((delegate* unmanaged<nint, byte*, int>)D3D.Slot(session3, 6))(session3, &required) >= 0 && required == 0;
            }
            finally { Marshal.Release(session3); }
        }
        finally { Marshal.Release(unk); }
    }

    public void Dispose()
    {
        _session.Dispose();
        _newest?.Dispose();
        _pool.Dispose();
        if (_staging != 0) { Marshal.Release(_staging); _staging = 0; }
    }

    [DllImport("combase.dll", CharSet = CharSet.Unicode)]
    static extern int WindowsCreateString(string source, int length, out nint hstring);
    [DllImport("combase.dll")]
    static extern int WindowsDeleteString(nint hstring);
    [DllImport("combase.dll")]
    static extern int RoGetActivationFactory(nint className, in Guid iid, out nint factory);
}
