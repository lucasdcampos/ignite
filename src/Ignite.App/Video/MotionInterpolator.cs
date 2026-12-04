using System.Runtime.InteropServices;
using Ignite.Media;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace Ignite.App.Video;

/// <summary>
/// Builds pictures between the two latest pictures with Direct3D 11 compute shaders
/// (docs/architecture.md#smooth-motion). Pictures are kept as NV12 or P010 textures; each one
/// gets a luma pyramid when it arrives, and <see cref="Interpolate"/> estimates motion from the
/// coarsest level down once per pair and writes each requested position into <see cref="Output"/>.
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
    private PlanarTexture? _output;
    private int _latest;
    private int _count;
    private bool _motionReady;

    private MotionInterpolator(ID3D11Device device, ID3D11ComputeShader[] shaders)
    {
        _device = device;
        // Vortice hands out one shared wrapper of the immediate context per device, so it is
        // left to the device's owner to dispose.
        _context = device.ImmediateContext;
        _downsample = shaders[0];
        _search = shaders[1];
        _refine = shaders[2];
        _median = shaders[3];
        _compose = shaders[4];
        _sampler = device.CreateSamplerState(new SamplerDescription(Filter.MinMagMipLinear, TextureAddressMode.Clamp));
        _constants = device.CreateBuffer(new BufferDescription((uint)sizeof(Constants), BindFlags.ConstantBuffer));
    }

    /// <summary>Creates the interpolator, or returns null when the shaders cannot be compiled or created.</summary>
    public static MotionInterpolator? TryCreate(ID3D11Device device)
    {
        try
        {
            return new MotionInterpolator(device, ShaderLibrary.CreateComputeShaders(
                device, "MotionInterpolation.hlsl", "Downsample", "Search", "Refine", "Median", "Compose"));
        }
        catch (Exception e) when (ShaderLibrary.IsUnavailable(e))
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
    public ID3D11Texture2D Latest => _pictures[_latest].Planes.Texture;

    /// <summary>The picture written by the last <see cref="Interpolate"/>.</summary>
    public ID3D11Texture2D Output => _output?.Texture ?? throw new InvalidOperationException("No picture yet.");

    /// <summary>
    /// Takes a picture that is on the GPU: a slice of the decoder's texture array, an upload
    /// (<see cref="PictureUploader"/>) or a sharpened picture.
    /// </summary>
    /// <param name="format">NV12 or P010.</param>
    public void Push(ID3D11Resource source, int subresource, int width, int height, VideoPixelFormat format)
    {
        var picture = Advance(width, height, format);
        _context.CopySubresourceRegion(picture.Planes.Texture, 0, 0, 0, 0, source, (uint)subresource, new Box(0, 0, 0, width, height, 1));
        BuildPyramid(picture);
    }

    /// <summary>Writes a position between the previous (0) and newest (1) pictures into <see cref="Output"/>.</summary>
    public void Interpolate(float position)
    {
        if (!float.IsFinite(position) || position < 0 || position > 1)
            throw new ArgumentOutOfRangeException(nameof(position));
        if (!HasPair || _output is null)
            throw new InvalidOperationException("Two pictures are needed.");
        if (!_motionReady)
            EstimateMotion();
        var previous = _pictures[1 - _latest];
        var next = _pictures[_latest];

        Run(_compose, new Constants((Width / 2, Height / 2), (Width, Height), _filtered[0].Size, 2, 0, position),
            [previous.Planes.LumaView, next.Planes.LumaView, _filtered[0].View, previous.Planes.ChromaView, next.Planes.ChromaView],
            lumaOutput: _output.LumaAccess, chromaOutput: _output.ChromaAccess);
    }

    private void EstimateMotion()
    {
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

        _motionReady = true;
    }

    /// <summary>Forgets the stored pictures, so the next one does not pair with an old one.</summary>
    public void Reset()
    {
        _count = 0;
        _motionReady = false;
    }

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

    private void RemoveOutliers(int level) =>
        Run(_median, new Constants(_filtered[level].Size, default, default, 1 << (level + 1), 0),
            [null, null, _fields[level].View], fieldOutput: _filtered[level].Access);

    /// <summary>Moves to the other picture slot, recreating every texture when the shape changed.</summary>
    private Picture Advance(int width, int height, VideoPixelFormat format)
    {
        if (_output is null || !_output.Fits(width, height, format))
            Allocate(width, height, PlanarTexture.StoredFormat(format));
        _latest = 1 - _latest;
        _count++;
        _motionReady = false;
        return _pictures[_latest];
    }

    private void Allocate(int width, int height, VideoPixelFormat format)
    {
        Release();
        Width = width;
        Height = height;
        Format = format;
        for (var i = 0; i < _pictures.Length; i++)
            _pictures[i] = new Picture(_device, format, width, height);
        _output = new PlanarTexture(_device, format, width, height, writable: true);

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
        _count = 0;
    }

    private void BuildPyramid(Picture picture)
    {
        var source = picture.Planes.LumaView;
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

    private static int Half(int size) => (size + 1) / 2;

    private static int Cells(int size) => (size + CellSize - 1) / CellSize;

    private static uint Groups(uint size) => (size + GroupSize - 1) / GroupSize;

    [StructLayout(LayoutKind.Sequential, Size = 48)]
    private readonly struct Constants((int Width, int Height) dest, (int Width, int Height) source, (int Width, int Height) parent, float levelScale, int searchRadius, float position = 0.5f)
    {
        public readonly uint DestWidth = (uint)dest.Width;
        public readonly uint DestHeight = (uint)dest.Height;
        public readonly uint SourceWidth = (uint)source.Width;
        public readonly uint SourceHeight = (uint)source.Height;
        public readonly uint ParentWidth = (uint)parent.Width;
        public readonly uint ParentHeight = (uint)parent.Height;
        public readonly float LevelScale = levelScale;
        public readonly int SearchRadius = searchRadius;
        public readonly float Position = position;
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

    /// <summary>A stored picture with its luma pyramid.</summary>
    private sealed class Picture : IDisposable
    {
        public Picture(ID3D11Device device, VideoPixelFormat format, int width, int height)
        {
            Planes = new PlanarTexture(device, format, width, height);
            var levels = new Surface[Levels];
            for (var level = 0; level < Levels; level++)
            {
                (width, height) = (Half(width), Half(height));
                levels[level] = new Surface(device, Vortice.DXGI.Format.R16_Float, (width, height));
            }

            Pyramid = levels;
        }

        public PlanarTexture Planes { get; }

        /// <summary>Half, quarter, eighth and sixteenth resolution luma.</summary>
        public Surface[] Pyramid { get; }

        public void Dispose()
        {
            foreach (var level in Pyramid)
                level.Dispose();
            Planes.Dispose();
        }
    }
}
