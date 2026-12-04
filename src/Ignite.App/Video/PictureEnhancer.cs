using System.Runtime.InteropServices;
using Ignite.Core.Settings;
using Ignite.Media;
using Vortice.Direct3D11;
using Vortice.Mathematics;

namespace Ignite.App.Video;

/// <summary>Strength of each enhancement: no sharpening is 0, unchanged saturation is 1.</summary>
internal readonly record struct Enhancement(float Sharpening, float Saturation)
{
    public static Enhancement From(AppSettings settings) =>
        new(SharpeningOf(settings.Sharpness), settings.SaturationPercent / 100f);

    public bool ChangesPicture => Sharpening > 0 || Saturation != 1;

    /// <summary>Amount of the unsharp mask for each setting.</summary>
    public static float SharpeningOf(Sharpness sharpness) => sharpness switch
    {
        Sharpness.Low => 0.5f,
        Sharpness.Medium => 1f,
        Sharpness.High => 2f,
        _ => 0,
    };
}

/// <summary>
/// Sharpens decoded NV12 and P010 pictures and changes their saturation with a Direct3D 11
/// compute shader (docs/architecture.md#picture-enhancement). Like every use of the renderer's
/// device, it must run on the render thread.
/// </summary>
internal sealed unsafe class PictureEnhancer : IDisposable
{
    private const int GroupSize = 8;

    private readonly ID3D11Device _device;
    private readonly ID3D11DeviceContext _context;
    private readonly ID3D11ComputeShader _shader;
    private readonly ID3D11Buffer _constants;
    private PlanarTexture? _input;
    private PlanarTexture? _output;

    private PictureEnhancer(ID3D11Device device, ID3D11ComputeShader shader)
    {
        _device = device;
        // Shared with the device's owner, who disposes it.
        _context = device.ImmediateContext;
        _shader = shader;
        _constants = device.CreateBuffer(new BufferDescription((uint)sizeof(Constants), BindFlags.ConstantBuffer));
    }

    /// <summary>Creates the enhancer, or returns null when the shader cannot be compiled or created.</summary>
    public static PictureEnhancer? TryCreate(ID3D11Device device)
    {
        try
        {
            return new PictureEnhancer(device, ShaderLibrary.CreateComputeShaders(device, "Enhance.hlsl", "Enhance")[0]);
        }
        catch (Exception e) when (ShaderLibrary.IsUnavailable(e))
        {
            return null;
        }
    }

    /// <summary>Enhances a picture that is on the GPU.</summary>
    /// <param name="format">NV12 or P010.</param>
    /// <returns>The enhanced picture, in the same format, valid until the next call.</returns>
    public ID3D11Texture2D Apply(ID3D11Resource source, int subresource, int width, int height, VideoPixelFormat format, Enhancement enhancement)
    {
        if (_input is null || _output is null || !_input.Fits(width, height, format))
        {
            Release();
            _input = new PlanarTexture(_device, format, width, height);
            _output = new PlanarTexture(_device, format, width, height, writable: true);
        }

        // The decoder's textures cannot be read by shaders, so the picture is copied first.
        _context.CopySubresourceRegion(_input.Texture, 0, 0, 0, 0, source, (uint)subresource, new Box(0, 0, 0, width, height, 1));
        _context.UpdateSubresource(new Constants((uint)width, (uint)height, enhancement, _input.Format), _constants);
        _context.CSSetShader(_shader);
        _context.CSSetConstantBuffer(0, _constants);
        _context.CSSetShaderResources(0, [_input.LumaView, _input.ChromaView]);
        _context.CSSetUnorderedAccessViews(0, [_output.LumaAccess!, _output.ChromaAccess!]);
        _context.Dispatch(Groups(width), Groups(height), 1);

        // The renderer copies the output, which must not stay bound for writing.
        _context.CSSetShaderResources(0, new ID3D11ShaderResourceView[2]);
        _context.CSSetUnorderedAccessViews(0, new ID3D11UnorderedAccessView[2]);
        _context.CSSetShader(null);
        return _output.Texture;
    }

    public void Dispose()
    {
        Release();
        _constants.Dispose();
        _shader.Dispose();
    }

    private void Release()
    {
        _input?.Dispose();
        _input = null;
        _output?.Dispose();
        _output = null;
    }

    private static uint Groups(int size) => (uint)((size + GroupSize - 1) / GroupSize);

    // Constant buffers are sized in multiples of 16 bytes.
    [StructLayout(LayoutKind.Sequential)]
    private readonly struct Constants
    {
        public readonly uint Width;
        public readonly uint Height;
        public readonly float Sharpening;
        public readonly float Saturation;
        public readonly float ChromaNeutral;
        public readonly float ChromaLowest;
        public readonly float ChromaHighest;
        public readonly float Padding;

        /// <param name="format">NV12 or P010.</param>
        public Constants(uint width, uint height, Enhancement enhancement, VideoPixelFormat format)
        {
            Width = width;
            Height = height;
            Sharpening = enhancement.Sharpening;
            Saturation = enhancement.Saturation;
            // Limited range chroma: 16 to 240 around 128 in 8 bits, 64 to 960 around 512 in the
            // high 10 bits of P010's 16-bit words.
            var (scale, step) = format == VideoPixelFormat.P010 ? (65535f, 256f) : (255f, 1f);
            ChromaNeutral = 128 * step / scale;
            ChromaLowest = 16 * step / scale;
            ChromaHighest = 240 * step / scale;
        }
    }
}
