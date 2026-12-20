using System.Runtime.InteropServices;
using Windows.Graphics.DirectX.Direct3D11;
using WinRT;

namespace Cra.Host;

/// <summary>
/// The few Direct3D 11 calls capture needs, made straight through the COM vtables so the host has no
/// third-party dependency. Slot numbers follow the declaration order in d3d11.h.
/// One device is shared by every window; <see cref="Lock"/> guards its immediate context.
/// </summary>
public sealed unsafe class D3D : IDisposable
{
    static readonly Guid IID_IDXGIDevice = new("54ec77fa-1377-44e6-8c32-88fd5f44c84c");
    static readonly Guid IID_ID3D11Texture2D = new("6f15aaf2-d208-4e89-9ab4-489535d34f9c");
    static readonly Guid IID_IDirect3DDxgiInterfaceAccess = new("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1");

    nint _device, _context;
    public readonly Lock Lock = new();
    public IDirect3DDevice WinRtDevice { get; }

    public D3D()
    {
        const int DriverHardware = 1, DriverWarp = 5;
        const uint BgraSupport = 0x20, SdkVersion = 7;
        int hr = D3D11CreateDevice(0, DriverHardware, 0, BgraSupport, null, 0, SdkVersion, out _device, out _, out _context);
        if (hr < 0)
            hr = D3D11CreateDevice(0, DriverWarp, 0, BgraSupport, null, 0, SdkVersion, out _device, out _, out _context);
        Marshal.ThrowExceptionForHR(hr);

        Guid iid = IID_IDXGIDevice;
        Marshal.ThrowExceptionForHR(Marshal.QueryInterface(_device, in iid, out nint dxgi));
        try
        {
            Marshal.ThrowExceptionForHR(CreateDirect3D11DeviceFromDXGIDevice(dxgi, out nint inspectable));
            try { WinRtDevice = MarshalInterface<IDirect3DDevice>.FromAbi(inspectable); }
            finally { Marshal.Release(inspectable); }
        }
        finally { Marshal.Release(dxgi); }
    }

    /// <summary>The ID3D11Texture2D behind a captured frame. The caller releases it.</summary>
    public static nint TextureOf(IDirect3DSurface surface)
    {
        nint unk = MarshalInterface<IDirect3DSurface>.FromManaged(surface);
        try
        {
            Guid access = IID_IDirect3DDxgiInterfaceAccess, tex = IID_ID3D11Texture2D;
            Marshal.ThrowExceptionForHR(Marshal.QueryInterface(unk, in access, out nint acc));
            try
            {
                nint result;
                var getInterface = (delegate* unmanaged<nint, Guid*, nint*, int>)Slot(acc, 3);
                Marshal.ThrowExceptionForHR(getInterface(acc, &tex, &result));
                return result;
            }
            finally { Marshal.Release(acc); }
        }
        finally { Marshal.Release(unk); }
    }

    public nint CreateStaging(int width, int height)
    {
        var desc = new Texture2DDesc
        {
            Width = (uint)width, Height = (uint)height, MipLevels = 1, ArraySize = 1,
            Format = 87 /* B8G8R8A8_UNORM */, SampleCount = 1,
            Usage = 3 /* STAGING */, CpuAccessFlags = 0x20000 /* READ */,
        };
        nint texture;
        var create = (delegate* unmanaged<nint, Texture2DDesc*, void*, nint*, int>)Slot(_device, 5);
        Marshal.ThrowExceptionForHR(create(_device, &desc, null, &texture));
        return texture;
    }

    /// <summary>Copies the top-left width x height of a GPU texture into tightly packed BGRA.</summary>
    public void ReadBack(nint texture, nint staging, int width, int height, Span<byte> destination)
    {
        if (destination.Length < width * height * 4) throw new ArgumentException("Destination is too small.");
        lock (Lock)
        {
            var box = new Box { Right = (uint)width, Bottom = (uint)height, Back = 1 };
            var copy = (delegate* unmanaged<nint, nint, uint, uint, uint, uint, nint, uint, Box*, void>)Slot(_context, 46);
            copy(_context, staging, 0, 0, 0, 0, texture, 0, &box);

            Mapped mapped;
            var map = (delegate* unmanaged<nint, nint, uint, int, uint, Mapped*, int>)Slot(_context, 14);
            Marshal.ThrowExceptionForHR(map(_context, staging, 0, 1 /* READ */, 0, &mapped));
            try
            {
                for (int y = 0; y < height; y++)
                    new ReadOnlySpan<byte>((byte*)mapped.Data + (long)y * mapped.RowPitch, width * 4)
                        .CopyTo(destination.Slice(y * width * 4, width * 4));
            }
            finally
            {
                ((delegate* unmanaged<nint, nint, uint, void>)Slot(_context, 15))(_context, staging, 0);
            }
        }
    }

    internal static nint Slot(nint com, int index) => (*(nint**)com)[index];

    public void Dispose()
    {
        (WinRtDevice as IDisposable)?.Dispose();
        if (_context != 0) { Marshal.Release(_context); _context = 0; }
        if (_device != 0) { Marshal.Release(_device); _device = 0; }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct Texture2DDesc
    {
        public uint Width, Height, MipLevels, ArraySize, Format, SampleCount, SampleQuality, Usage, BindFlags, CpuAccessFlags, MiscFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct Box { public uint Left, Top, Front, Right, Bottom, Back; }

    [StructLayout(LayoutKind.Sequential)]
    struct Mapped { public nint Data; public uint RowPitch, DepthPitch; }

    [DllImport("d3d11.dll")]
    static extern int D3D11CreateDevice(nint adapter, int driverType, nint software, uint flags, int[]? levels, uint levelCount,
        uint sdkVersion, out nint device, out int level, out nint context);

    [DllImport("d3d11.dll")]
    static extern int CreateDirect3D11DeviceFromDXGIDevice(nint dxgiDevice, out nint graphicsDevice);
}
