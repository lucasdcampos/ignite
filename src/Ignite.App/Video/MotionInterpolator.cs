using System.Runtime.InteropServices;
using Ignite.Media;
using Vortice.D3DCompiler;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace Ignite.App.Video;

/// <summary>
/// Builds the picture halfway between the two latest pictures with Direct3D 11 compute shaders
/// (docs/architecture.md#smooth-motion). Pictures are kept as NV12 or P010 textures; each one
/// gets a luma pyramid when it arrives, and <see cref="Interpolate"/> estimates motion from the
/// coarsest level down and writes the midpoint into <see cref="Output"/>.
/// Like every use of the renderer's device, it must run on the render thread.
/// </summary>
internal sealed unsafe class MotionInterpolator : IDisposable
{
    // Level pixels per motion vector; must match CellSize in the shader.
    private const int CellSize = 4;
    private const int Levels = 4;
    // On the coarsest level (1/16): ±8 level pixels, ±128 full-resolution pixels between pictures.
    private const int SearchRadius = 8;
    private const int GroupSize = 8;

    private readonly ID3D11Device _device;
    private readonly ID3D11DeviceContext _context;
    private readonly ID3D11ComputeShader _downsample;
    private readonly ID3D11ComputeShader _search;
    private readonly ID3D11ComputeShader _refine;
    private readonly ID3D11ComputeShader _median;
    private readonly ID3D11ComputeShader _compose;
    private readonly ID3D11SamplerState _sampler;
    private readonly ID3D11Buffer _constants;
    private readonly Picture[] _pictures = new Picture[2];
    private readonly Surface[] _fields = new Surface[Levels];
    private readonly Surface[] _filtered = new Surface[Levels];
    private ID3D11Texture2D? _upload;
    private OutputTexture? _output;
    private int _latest;
    private int _count;

    private MotionInterpolator(ID3D11Device device, ReadOnlySpan<ReadOnlyMemory<byte>> shaders)
    {
        _device = device;
        // Vortice hands out one shared wrapper of the immediate context per device, so it is
        // left to the device's owner to dispose.
        _context = device.ImmediateContext;
        _downsample = device.CreateComputeShader(shaders[0].Span);
        _search = device.CreateComputeShader(shaders[1].Span);
        _refine = device.CreateComputeShader(shaders[2].Span);
        _median = device.CreateComputeShader(shaders[3].Span);
        _compose = device.CreateComputeShader(shaders[4].Span);
        _sampler = device.CreateSamplerState(new SamplerDescription(Filter.MinMagMipLinear, TextureAddressMode.Clamp));
        _constants = device.CreateBuffer(new BufferDescription((uint)sizeof(Constants), BindFlags.ConstantBuffer));
    }

    /// <summary>Creates the interpolator, or returns null when the shaders cannot be compiled or created.</summary>
    public static MotionInterpolator? TryCreate(ID3D11Device device)
    {
        try
        {
            var source = ShaderSource();
            string[] entryPoints = ["Downsample", "Search", "Refine", "Median", "Compose"];
            var shaders = entryPoints
                .Select(entry => Compiler.Compile(source, entry, "MotionInterpolation.hlsl", "cs_5_0", ShaderFlags.OptimizationLevel3, EffectFlags.None))
                .ToArray();
            return new MotionInterpolator(device, shaders);
        }
        catch (Exception e) when (e is SharpGen.Runtime.SharpGenException or DllNotFoundException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>Format of the pictures and of <see cref="Output"/>: NV12 or P010.</summary>
    public VideoPixelFormat Format { get; private set; }

    public int Width { get; private set; }

    public int Height { get; private set; }

    /// <summary>Two pictures have arrived since the last change of size or format.</summary>
    public bool HasPair => _count >= 2;

    /// <summary>The newest picture.</summary>
    public ID3D11Texture2D Latest => _pictures[_latest].Texture;

    /// <summary>The picture written by the last <see cref="Interpolate"/>.</summary>
    public ID3D11Texture2D Output => _output?.Texture ?? throw new InvalidOperationException("No picture yet.");

    /// <summary>Takes a decoded picture that is on the GPU (a slice of the decoder's texture array).</summary>
    public void Push(ID3D11Resource source, int subresource, int width, int height, VideoPixelFormat format)
    {
        var picture = Advance(width, height, format);
        _context.CopySubresourceRegion(picture.Texture, 0, 0, 0, 0, source, (uint)subresource, new Box(0, 0, 0, width, height, 1));
        BuildPyramid(picture);
    }

    /// <summary>
    /// Takes a picture in system memory. Planar 4:2:0 is interleaved into NV12 on the way.
    /// </summary>
    /// <param name="planes">Y and UV for NV12 and P010; Y, U and V for <see cref="VideoPixelFormat.Yuv420P"/>.</param>
    public void Upload(ReadOnlySpan<byte> data, IReadOnlyList<(int Offset, int Stride)> planes, int width, int height, VideoPixelFormat format)
    {
        var picture = Advance(width, height, format);
        var mapped = _context.Map(_upload!, 0, MapMode.WriteDiscard);
        try
        {
            var bytesPerSample = Format == VideoPixelFormat.P010 ? 2 : 1;
            var rowBytes = width * bytesPerSample;
            var pitch = (int)mapped.RowPitch;
            var destination = new Span<byte>((void*)mapped.DataPointer, pitch * (height + (height / 2)));
            CopyRows(data, planes[0], destination, pitch, rowBytes, height);
            var chroma = destination[(pitch * height)..];
            if (format == VideoPixelFormat.Yuv420P)
                InterleaveChroma(data, planes[1], planes[2], chroma, pitch, width / 2, height / 2);
            else
                CopyRows(data, planes[1], chroma, pitch, rowBytes, height / 2);
        }
        finally
        {
            _context.Unmap(_upload!, 0);
        }

        _context.CopyResource(picture.Texture, _upload!);
        BuildPyramid(picture);
    }

    /// <summary>Writes the picture halfway between the previous and the newest one into <see cref="Output"/>.</summary>
    public void Interpolate()
    {
        if (!HasPair || _output is null)
            throw new InvalidOperationException("Two pictures are needed.");
        var previous = _pictures[1 - _latest];
        var next = _pictures[_latest];

        var coarsest = Levels - 1;
        var levelSize = previous.Pyramid[coarsest].Size;
        Run(_search, new Constants(_fields[coarsest].Size, levelSize, default, 1 << Levels, SearchRadius),
            [previous.Pyramid[coarsest].View, next.Pyramid[coarsest].View], fieldOutput: _fields[coarsest].Access);
        RemoveOutliers(coarsest);

        for (var level = coarsest - 1; level >= 0; level--)
        {
            Run(_refine, new Constants(_fields[level].Size, previous.Pyramid[level].Size, _filtered[level + 1].Size, 1 << (level + 1), 0),
                [previous.Pyramid[level].View, next.Pyramid[level].View, _filtered[level + 1].View], fieldOutput: _fields[level].Access);
            RemoveOutliers(level);
        }

        Run(_compose, new Constants((Width / 2, Height / 2), (Width, Height), _filtered[0].Size, 2, 0),
            [previous.LumaView, next.LumaView, _filtered[0].View, previous.ChromaView, next.ChromaView],
            lumaOutput: _output.LumaAccess, chromaOutput: _output.ChromaAccess);
    }

    /// <summary>Forgets the stored pictures, so the next one does not pair with an old one.</summary>
    public void Reset() => _count = 0;

    public void Dispose()
    {
        Release();
        _constants.Dispose();
        _sampler.Dispose();
        _compose.Dispose();
        _median.Dispose();
        _refine.Dispose();
        _search.Dispose();
        _downsample.Dispose();
    }

    private static string ShaderSource()
    {
        using var stream = typeof(MotionInterpolator).Assembly.GetManifestResourceStream("Ignite.App.Video.Shaders.MotionInterpolation.hlsl")
            ?? throw new InvalidOperationException("The interpolation shader is missing.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private void RemoveOutliers(int level) =>
        Run(_median, new Constants(_filtered[level].Size, default, default, 1 << (level + 1), 0),
            [null, null, _fields[level].View], fieldOutput: _filtered[level].Access);

    /// <summary>Moves to the other picture slot, recreating every texture when the shape changed.</summary>
    private Picture Advance(int width, int height, VideoPixelFormat format)
    {
        var storedFormat = format == VideoPixelFormat.P010 ? VideoPixelFormat.P010 : VideoPixelFormat.Nv12;
        if (_output is null || width != Width || height != Height || storedFormat != Format)
            Allocate(width, height, storedFormat);
        _latest = 1 - _latest;
        _count++;
        return _pictures[_latest];
    }

    private void Allocate(int width, int height, VideoPixelFormat format)
    {
        Release();
        Width = width;
        Height = height;
        Format = format;
        var p010 = format == VideoPixelFormat.P010;
        var textureFormat = p010 ? Vortice.DXGI.Format.P010 : Vortice.DXGI.Format.NV12;
        var lumaFormat = p010 ? Vortice.DXGI.Format.R16_UNorm : Vortice.DXGI.Format.R8_UNorm;
        var chromaFormat = p010 ? Vortice.DXGI.Format.R16G16_UNorm : Vortice.DXGI.Format.R8G8_UNorm;

        for (var i = 0; i < _pictures.Length; i++)
            _pictures[i] = new Picture(_device, textureFormat, lumaFormat, chromaFormat, width, height);
        _output = new OutputTexture(_device, textureFormat, lumaFormat, chromaFormat, width, height);
        _upload = _device.CreateTexture2D(new Texture2DDescription(
            textureFormat, (uint)width, (uint)height, 1, 1, BindFlags.ShaderResource, ResourceUsage.Dynamic, CpuAccessFlags.Write));

        var (levelWidth, levelHeight) = (width, height);
        for (var level = 0; level < Levels; level++)
        {
            (levelWidth, levelHeight) = (Half(levelWidth), Half(levelHeight));
            var cells = (Cells(levelWidth), Cells(levelHeight));
            _fields[level] = new Surface(_device, Vortice.DXGI.Format.R32G32_Float, cells);
            _filtered[level] = new Surface(_device, Vortice.DXGI.Format.R32G32_Float, cells);
        }
    }

    private void Release()
    {
        foreach (var picture in _pictures)
            picture?.Dispose();
        Array.Clear(_pictures);
        foreach (var surface in _fields.Concat(_filtered))
            surface?.Dispose();
        Array.Clear(_fields);
        Array.Clear(_filtered);
        _output?.Dispose();
        _output = null;
        _upload?.Dispose();
        _upload = null;
        _count = 0;
    }

    private void BuildPyramid(Picture picture)
    {
        var source = picture.LumaView;
        var sourceSize = (Width, Height);
        foreach (var level in picture.Pyramid)
        {
            Run(_downsample, new Constants(level.Size, sourceSize, default, 0, 0), [source], levelOutput: level.Access);
            source = level.View;
            sourceSize = level.Size;
        }
    }

    private void Run(
        ID3D11ComputeShader shader,
        Constants constants,
        ID3D11ShaderResourceView?[] inputs,
        ID3D11UnorderedAccessView? levelOutput = null,
        ID3D11UnorderedAccessView? fieldOutput = null,
        ID3D11UnorderedAccessView? lumaOutput = null,
        ID3D11UnorderedAccessView? chromaOutput = null)
    {
        _context.UpdateSubresource(constants, _constants);
        _context.CSSetShader(shader);
        _context.CSSetConstantBuffer(0, _constants);
        _context.CSSetSampler(0, _sampler);
        _context.CSSetShaderResources(0, inputs!);
        ID3D11UnorderedAccessView?[] outputs = [levelOutput, fieldOutput, lumaOutput, chromaOutput];
        _context.CSSetUnorderedAccessViews(0, outputs!);
        _context.Dispatch(Groups(constants.DestWidth), Groups(constants.DestHeight), 1);

        // Unbound right away: the next pass reads what this one wrote, and the renderer copies
        // the output, which must not stay bound for writing.
        _context.CSSetShaderResources(0, new ID3D11ShaderResourceView[inputs.Length]);
        _context.CSSetUnorderedAccessViews(0, new ID3D11UnorderedAccessView[outputs.Length]);
        _context.CSSetShader(null);
    }

    private static void CopyRows(ReadOnlySpan<byte> data, (int Offset, int Stride) plane, Span<byte> destination, int pitch, int rowBytes, int rows)
    {
        for (var y = 0; y < rows; y++)
            data.Slice(plane.Offset + (y * plane.Stride), rowBytes).CopyTo(destination.Slice(y * pitch, rowBytes));
    }

    private static void InterleaveChroma(ReadOnlySpan<byte> data, (int Offset, int Stride) u, (int Offset, int Stride) v, Span<byte> destination, int pitch, int width, int rows)
    {
        for (var y = 0; y < rows; y++)
        {
            var uRow = data.Slice(u.Offset + (y * u.Stride), width);
            var vRow = data.Slice(v.Offset + (y * v.Stride), width);
            var row = destination.Slice(y * pitch, width * 2);
            for (var x = 0; x < width; x++)
            {
                row[2 * x] = uRow[x];
                row[(2 * x) + 1] = vRow[x];
            }
        }
    }

    private static int Half(int size) => (size + 1) / 2;

    private static int Cells(int size) => (size + CellSize - 1) / CellSize;

    private static uint Groups(uint size) => (size + GroupSize - 1) / GroupSize;

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct Constants((int Width, int Height) dest, (int Width, int Height) source, (int Width, int Height) parent, float levelScale, int searchRadius)
    {
        public readonly uint DestWidth = (uint)dest.Width;
        public readonly uint DestHeight = (uint)dest.Height;
        public readonly uint SourceWidth = (uint)source.Width;
        public readonly uint SourceHeight = (uint)source.Height;
        public readonly uint ParentWidth = (uint)parent.Width;
        public readonly uint ParentHeight = (uint)parent.Height;
        public readonly float LevelScale = levelScale;
        public readonly int SearchRadius = searchRadius;
    }

    /// <summary>A single-channel or two-channel float texture that one pass writes and the next reads.</summary>
    private sealed class Surface : IDisposable
    {
        private readonly ID3D11Texture2D _texture;

        public Surface(ID3D11Device device, Format format, (int Width, int Height) size)
        {
            Size = size;
            _texture = device.CreateTexture2D(new Texture2DDescription(
                format, (uint)size.Width, (uint)size.Height, 1, 1, BindFlags.ShaderResource | BindFlags.UnorderedAccess));
            View = device.CreateShaderResourceView(_texture);
            Access = device.CreateUnorderedAccessView(_texture);
        }

        public (int Width, int Height) Size { get; }

        public ID3D11ShaderResourceView View { get; }

        public ID3D11UnorderedAccessView Access { get; }

        public void Dispose()
        {
            Access.Dispose();
            View.Dispose();
            _texture.Dispose();
        }
    }

    /// <summary>A stored picture with views of its planes and its luma pyramid.</summary>
    private sealed class Picture : IDisposable
    {
        public Picture(ID3D11Device device, Format format, Format lumaFormat, Format chromaFormat, int width, int height)
        {
            Texture = device.CreateTexture2D(new Texture2DDescription(format, (uint)width, (uint)height, 1, 1, BindFlags.ShaderResource));
            // On a planar texture the view format selects the plane.
            LumaView = device.CreateShaderResourceView(Texture, new ShaderResourceViewDescription(Texture, ShaderResourceViewDimension.Texture2D, lumaFormat));
            ChromaView = device.CreateShaderResourceView(Texture, new ShaderResourceViewDescription(Texture, ShaderResourceViewDimension.Texture2D, chromaFormat));
            var levels = new Surface[Levels];
            for (var level = 0; level < Levels; level++)
            {
                (width, height) = (Half(width), Half(height));
                levels[level] = new Surface(device, Vortice.DXGI.Format.R16_Float, (width, height));
            }

            Pyramid = levels;
        }

        public ID3D11Texture2D Texture { get; }

        public ID3D11ShaderResourceView LumaView { get; }

        public ID3D11ShaderResourceView ChromaView { get; }

        /// <summary>Half, quarter, eighth and sixteenth resolution luma.</summary>
        public Surface[] Pyramid { get; }

        public void Dispose()
        {
            foreach (var level in Pyramid)
                level.Dispose();
            ChromaView.Dispose();
            LumaView.Dispose();
            Texture.Dispose();
        }
    }

    private sealed class OutputTexture : IDisposable
    {
        public OutputTexture(ID3D11Device device, Format format, Format lumaFormat, Format chromaFormat, int width, int height)
        {
            Texture = device.CreateTexture2D(new Texture2DDescription(
                format, (uint)width, (uint)height, 1, 1, BindFlags.ShaderResource | BindFlags.UnorderedAccess));
            LumaAccess = device.CreateUnorderedAccessView(Texture, new UnorderedAccessViewDescription(UnorderedAccessViewDimension.Texture2D, lumaFormat));
            ChromaAccess = device.CreateUnorderedAccessView(Texture, new UnorderedAccessViewDescription(UnorderedAccessViewDimension.Texture2D, chromaFormat));
        }

        public ID3D11Texture2D Texture { get; }

        public ID3D11UnorderedAccessView LumaAccess { get; }

        public ID3D11UnorderedAccessView ChromaAccess { get; }

        public void Dispose()
        {
            ChromaAccess.Dispose();
            LumaAccess.Dispose();
            Texture.Dispose();
        }
    }
}
