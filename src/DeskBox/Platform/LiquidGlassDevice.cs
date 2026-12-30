using System.Numerics;
using System.Runtime.InteropServices;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX.Direct3D11;
using Microsoft.UI.Composition;
using WinRT;

namespace DeskBox.Platform;

/// <summary>One hardware pipeline per widget dispatcher. The capture texture stays on the GPU.</summary>
internal sealed unsafe class LiquidGlassDevice : IDisposable
{
    // Layout mirrors the Lens constant buffer in Assets/Materials/LiquidGlass.hlsl.
    [StructLayout(LayoutKind.Sequential, Size = 80)]
    internal record struct Lens
    {
        public Vector2 AtlasOrigin, Extent, DesktopOrigin, Texel;
        public float Radius, Dpi, Strength, Opacity;
        public Vector3 Tint;
        public float Dark, Blur;
        public Vector2 PyramidScale;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Viewport
    {
        public float Left, Top, Width, Height, MinDepth, MaxDepth;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SamplerDesc
    {
        public uint Filter, AddressU, AddressV, AddressW;
        public float MipBias;
        public uint Anisotropy, Comparison;
        public Vector4 BorderColor;
        public float MinLod, MaxLod;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TextureDesc
    {
        public uint Width, Height, Mips, Layers, Format, Samples, Quality, Usage, Bind, CpuAccess, Misc;
    }

    private const int MaxLevels = 8;
    private const uint PyramidFormat = (uint)Windows.Graphics.DirectX.DirectXPixelFormat.R10G10B10A2UIntNormalized;
    private static readonly Guid Texture2D = new("6F15AAF2-D208-4E89-9AB4-489535D34F9C");
    private static readonly Guid SurfaceInterop = new("2D6355C2-AD57-4EAE-92E4-4C3EFF65D578");
    private static readonly Guid DxgiAccess = new("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1");
    private static readonly Lazy<(byte[] Vertex, byte[] Pixel, byte[] Gaussian)> Shaders = new(CompileShaders);

    private nint _device, _context, _vertex, _pixel, _reduce, _sampler, _constants;
    private nint _pyramidView, _original;
    private struct Level
    {
        public nint Source, Target;
        public Lens Filter;
    }
    private Level[] _levels = [];
    private int _readyLevels;
    private uint _width, _height;
    private Vector2 _pyramidScale;
    internal IDirect3DDevice CaptureDevice { get; private set; } = null!;

    private LiquidGlassDevice() { }

    internal static void Precompile()
    {
        // CPU work only. Never start capture or create a D3D device at login.
        _ = Task.Run(() =>
        {
            try { _ = Shaders.Value; }
            catch (Exception) { /* Create observes the same Lazy exception and applies fallback. */ }
        });
    }

    internal static LiquidGlassDevice Create()
    {
        var result = new LiquidGlassDevice();
        try
        {
            result.Initialize();
            return result;
        }
        catch
        {
            result.Dispose();
            throw;
        }
    }

    private static nint* Methods(nint instance) => *(nint**)instance;

    internal CompositionGraphicsDevice CreateGraphicsDevice(Compositor compositor)
    {
        // Microsoft.UI.Composition.Interop.h, ICompositorInterop::CreateGraphicsDevice.
        nint interop = Query(((IWinRTObject)compositor).NativeObject.ThisPtr, new("FAB19398-6D19-4D8A-B752-8F096C396069"));
        try
        {
            var create = (delegate* unmanaged[Stdcall]<nint, nint, out nint, int>)Methods(interop)[3];
            Marshal.ThrowExceptionForHR(create(interop, _device, out nint device));
            try { return MarshalInterface<CompositionGraphicsDevice>.FromAbi(device); }
            finally { Marshal.Release(device); }
        }
        finally { Marshal.Release(interop); }
    }

    private static nint Query(nint instance, Guid iid)
    {
        Marshal.ThrowExceptionForHR(Marshal.QueryInterface(instance, in iid, out nint result));
        return result;
    }

    private void Initialize()
    {
        // D3D_DRIVER_TYPE_HARDWARE, BGRA support. Never run a live shader on WARP.
        Marshal.ThrowExceptionForHR(MonitorAndBackdropInterop.D3D11CreateDevice(
            0, 1, 0, 0x20, 0, 0, 7, out _device, out int featureLevel, out _context));
        if (featureLevel < 0xb000) throw new NotSupportedException("Glass requires D3D feature level 11.");

        nint guard = Query(_context, new("9B7E4E00-342C-4106-A19F-4F2704F689F0"));
        try
        {
            // ID3D11Multithread::SetMultithreadProtected for WGC and Composition.
            ((delegate* unmanaged[Stdcall]<nint, int, int>)Methods(guard)[5])(guard, 1);
        }
        finally { Marshal.Release(guard); }

        nint dxgi = Query(_device, new("54EC77FA-1377-44E6-8C32-88FD5F44C84C"));
        try
        {
            Marshal.ThrowExceptionForHR(CreateDirect3D11DeviceFromDXGIDevice(dxgi, out nint inspectable));
            try { CaptureDevice = MarshalInterface<IDirect3DDevice>.FromAbi(inspectable); }
            finally { Marshal.Release(inspectable); }
        }
        finally { Marshal.Release(dxgi); }

        var code = Shaders.Value;
        _vertex = CreateShader(12, code.Vertex); // ID3D11Device::CreateVertexShader
        _pixel = CreateShader(15, code.Pixel);   // ID3D11Device::CreatePixelShader
        _reduce = CreateShader(15, code.Gaussian);
        var desc = new SamplerDesc
        {
            Filter = 0x15, AddressU = 3, AddressV = 3, AddressW = 3, // linear, clamp
            Comparison = 1, Anisotropy = 1, MaxLod = float.MaxValue
        };
        var createSampler = (delegate* unmanaged[Stdcall]<nint, SamplerDesc*, out nint, int>)Methods(_device)[23];
        Marshal.ThrowExceptionForHR(createSampler(_device, &desc, out _sampler));

        // D3D11_BUFFER_DESC: default usage, constant-buffer bind, no CPU access.
        uint* buffer = stackalloc uint[6] { (uint)sizeof(Lens), 0, 4, 0, 0, 0 };
        var createBuffer = (delegate* unmanaged[Stdcall]<nint, uint*, nint, out nint, int>)Methods(_device)[3];
        Marshal.ThrowExceptionForHR(createBuffer(_device, buffer, 0, out _constants));
    }

    private nint CreateShader(int slot, byte[] code)
    {
        var create = (delegate* unmanaged[Stdcall]<nint, byte*, nuint, nint, out nint, int>)Methods(_device)[slot];
        fixed (byte* bytes = code)
        {
            Marshal.ThrowExceptionForHR(create(_device, bytes, (nuint)code.Length, 0, out nint shader));
            return shader;
        }
    }

    private static (byte[], byte[], byte[]) CompileShaders()
    {
        using var stream = typeof(LiquidGlassDevice).Assembly.GetManifestResourceStream("DeskBox.LiquidGlass.hlsl")
            ?? throw new InvalidOperationException("Missing glass shader.");
        byte[] source = new byte[stream.Length];
        stream.ReadExactly(source);
        return (Compile("Vertex", "vs_5_0"), Compile("Pixel", "ps_5_0"), Compile("GaussianReduce", "ps_5_0"));

        byte[] Compile(string entry, string profile)
        {
            fixed (byte* src = source)
            {
                int hr = D3DCompile(src, (nuint)source.Length, 0, 0, 0, entry, profile, 0, 0,
                    out nint blob, out nint errors);
                if (errors != 0) Marshal.Release(errors);
                Marshal.ThrowExceptionForHR(hr);
                try
                {
                    var bytes = ((delegate* unmanaged[Stdcall]<nint, void*>)Methods(blob)[3])(blob);
                    var length = ((delegate* unmanaged[Stdcall]<nint, nuint>)Methods(blob)[4])(blob);
                    return new ReadOnlySpan<byte>(bytes, checked((int)length)).ToArray();
                }
                finally { Marshal.Release(blob); }
            }
        }
    }

    private nint CreateView(int slot, nint texture, int mip = -1)
    {
        // D3D11_{SRV,RTV}_DIMENSION_TEXTURE2D = 4. For an SRV the final
        // argument limits access to a single mip, for an RTV it is unused.
        uint* viewDesc = stackalloc uint[6] { PyramidFormat, 4, (uint)Math.Max(0, mip), 1, 0, 0 };
        var create = (delegate* unmanaged[Stdcall]<nint, nint, nint, out nint, int>)Methods(_device)[slot];
        Marshal.ThrowExceptionForHR(create(_device, texture, mip < 0 ? 0 : (nint)viewDesc, out nint view));
        return view;
    }

    // Pad at the right/bottom with clamp samples. Even on an odd-sized desktop
    // every reduction must land halfway between texels, not drift out of phase.
    internal static uint FirstLevelSize(uint pixels)
    {
        const uint alignment = 1u << MaxLevels;
        return ((pixels + alignment - 1) / alignment) * (alignment / 2);
    }

    // The optional 10-bit pyramid adds 5 MiB at 2560x1440, shared by all panes.
    private void CreatePyramid()
    {
        uint width = FirstLevelSize(_width), height = FirstLevelSize(_height);
        _pyramidScale = new(_width / (2f * width), _height / (2f * height));
        _levels = new Level[MaxLevels];
        var desc = new TextureDesc
        {
            Width = width, Height = height, Mips = (uint)_levels.Length, Layers = 1, Samples = 1,
            Format = PyramidFormat,
            Bind = 0x28 // shader resource + render target
        };
        var create = (delegate* unmanaged[Stdcall]<nint, TextureDesc*, nint, out nint, int>)Methods(_device)[5];
        Marshal.ThrowExceptionForHR(create(_device, &desc, 0, out nint pyramid));
        try
        {
            _pyramidView = CreateView(7, pyramid);
            uint inputWidth = _width, inputHeight = _height;
            for (int i = 0; i < _levels.Length; i++)
            {
                ref Level level = ref _levels[i];
                // Read only the previous subresource, never the active target.
                if (i > 0) level.Source = CreateView(7, pyramid, i - 1);
                level.Target = CreateView(9, pyramid, i);
                level.Filter.Texel = new(1f / inputWidth, 1f / inputHeight);
                inputWidth = width >> i;
                inputHeight = height >> i;
                level.Filter.Extent = new(inputWidth, inputHeight);
            }
        }
        finally { Marshal.Release(pyramid); }
    }

    internal void SetFrame(Direct3D11CaptureFrame frame)
    {
        var size = frame.ContentSize;
        _width = (uint)size.Width;
        _height = (uint)size.Height;
        using var surface = frame.Surface;
        nint access = Query(((IWinRTObject)surface).NativeObject.ThisPtr, DxgiAccess);
        try
        {
            var getTexture = (delegate* unmanaged[Stdcall]<nint, in Guid, out nint, int>)Methods(access)[3];
            Marshal.ThrowExceptionForHR(getTexture(access, in Texture2D, out nint texture));
            try
            {
                Release(ref _original);
                _original = CreateView(7, texture);
                _readyLevels = 0;
            }
            finally { Marshal.Release(texture); }
        }
        finally { Marshal.Release(access); }
    }

    // Match the variance of GaussianReduce + cubic reconstruction in HLSL.
    // Include the second level in the blend even at exact LOD boundaries.
    internal static int RequiredLevels(float sigma)
    {
        if (sigma <= 1) return 0;
        const float variance = 0.97970708f / 3;
        const float first = 4 * (variance + 1f / 3);
        float lod = 0.5f * MathF.Log2((sigma * sigma + variance) / first);
        return Math.Clamp(2 + (int)MathF.Floor(lod + 0.0001f), 1, MaxLevels);
    }

    internal void Draw(CompositionDrawingSurface surface, Lens lens)
    {
        int needed = RequiredLevels(24 * lens.Blur * lens.Dpi);
        if (needed > 0 && _pyramidView == 0) CreatePyramid();
        lens.PyramidScale = _pyramidScale;
        // A frame is shared across all panes. Moving a pane or decreasing
        // the slider only samples levels already built for that frame.
        while (_readyLevels < Math.Min(needed, _levels.Length))
        {
            ref Level level = ref _levels[_readyLevels];
            DrawPass(level.Target, _readyLevels == 0 ? _original : level.Source, _reduce, level.Filter);
            _readyLevels++;
        }
        nint interop = Query(((IWinRTObject)surface).NativeObject.ThisPtr, SurfaceInterop);
        try
        {
            var begin = (delegate* unmanaged[Stdcall]<nint, nint, in Guid, out nint, out Windows.Graphics.PointInt32, int>)Methods(interop)[3];
            var end = (delegate* unmanaged[Stdcall]<nint, int>)Methods(interop)[4];
            Marshal.ThrowExceptionForHR(begin(interop, 0, in Texture2D, out nint texture, out var offset));
            try
            {
                lens.AtlasOrigin = new(offset.X, offset.Y);
                nint target = CreateView(9, texture);
                try { DrawPass(target, _pyramidView, _pixel, lens); }
                finally { Marshal.Release(target); }
            }
            finally
            {
                Marshal.Release(texture);
                Marshal.ThrowExceptionForHR(end(interop));
            }
        }
        finally { Marshal.Release(interop); }
    }

    private void DrawPass(nint target, nint source, nint shader, Lens lens)
    {
        var ctx = _context;
        var methods = Methods(ctx);
        var bindTargets = (delegate* unmanaged[Stdcall]<nint, uint, nint*, nint, void>)methods[33];
        var bindSource = (delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)methods[8];
        nint* sources = stackalloc nint[2] { source, _original };
        try
        {
            var viewport = new Viewport
            {
                Left = lens.AtlasOrigin.X, Top = lens.AtlasOrigin.Y,
                Width = lens.Extent.X, Height = lens.Extent.Y, MaxDepth = 1
            };
            nint sampler = _sampler, buffer = _constants;
            // ID3D11DeviceContext: set the atlas viewport, then draw a single full-screen triangle.
            ((delegate* unmanaged[Stdcall]<nint, uint, Viewport*, void>)methods[44])(ctx, 1, &viewport);
            ((delegate* unmanaged[Stdcall]<nint, nint, uint, nint, Lens*, uint, uint, void>)methods[48])(
                ctx, buffer, 0, 0, &lens, 0, 0);
            ((delegate* unmanaged[Stdcall]<nint, uint, void>)methods[24])(ctx, 4); // triangle list
            ((delegate* unmanaged[Stdcall]<nint, nint, nint, uint, void>)methods[11])(ctx, _vertex, 0, 0);
            ((delegate* unmanaged[Stdcall]<nint, nint, nint, uint, void>)methods[9])(ctx, shader, 0, 0);
            ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)methods[10])(ctx, 0, 1, &sampler);
            ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)methods[16])(ctx, 0, 1, &buffer);
            bindTargets(ctx, 1, &target, 0);
            bindSource(ctx, 0, 2, sources);
            ((delegate* unmanaged[Stdcall]<nint, uint, uint, void>)methods[13])(ctx, 3, 0);
        }
        finally
        {
            sources[0] = sources[1] = 0;
            bindSource(ctx, 0, 2, sources);
            bindTargets(ctx, 0, null, 0);
        }
    }

    private static void Release(ref nint value)
    {
        if (value != 0) Marshal.Release(value);
        value = 0;
    }

    internal void ReleaseFrame()
    {
        Release(ref _original);
        Release(ref _pyramidView);
        foreach (ref Level level in _levels.AsSpan())
        {
            Release(ref level.Source);
            Release(ref level.Target);
        }
        _levels = [];
        _readyLevels = 0;
        _pyramidScale = default;
    }

    public void Dispose()
    {
        ReleaseFrame();
        Release(ref _reduce);
        Release(ref _constants);
        Release(ref _sampler);
        Release(ref _pixel);
        Release(ref _vertex);
        Release(ref _context);
        CaptureDevice?.Dispose();
        CaptureDevice = null!;
        Release(ref _device);
    }

    [DllImport("d3d11.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int CreateDirect3D11DeviceFromDXGIDevice(nint device, out nint result);

    [DllImport("d3dcompiler_47.dll", ExactSpelling = true, CharSet = CharSet.Ansi)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int D3DCompile(void* source, nuint length, nint fileName, nint defines,
        nint includes, string entry, string profile, uint flags, uint effectFlags, out nint code, out nint errors);
}
