using System.Runtime.InteropServices;
using Ignite.Core.Settings;
using Ignite.Media;
using Vortice.Direct3D11;
using Vortice.Mathematics;

namespace Ignite.App.Video;

/// <summary>
/// Sharpens decoded NV12 and P010 pictures with a Direct3D 11 compute shader
/// (docs/architecture.md#sharpening). Like every use of the renderer's device, it must run on
/// the render thread.
/// </summary>
internal sealed unsafe class Sharpener : IDisposable
{
    private const int GroupSize = 8;

    private readonly ID3D11Device _device;
    private readonly ID3D11DeviceContext _context;
    private readonly ID3D11ComputeShader _shader;
    private readonly ID3D11Buffer _constants;
    private PlanarTexture? _input;
    private PlanarTexture? _output;

    private Sharpener(ID3D11Device device, ID3D11ComputeShader shader)
    {
        _device = device;
        // Shared with the device's owner, who disposes it.
        _context = device.ImmediateContext;
        _shader = shader;
        _constants = device.CreateBuffer(new BufferDescription((uint)sizeof(Constants), BindFlags.ConstantBuffer));
    }

    /// <summary>Creates the sharpener, or returns null when the shader cannot be compiled or created.</summary>
    public static Sharpener? TryCreate(ID3D11Device device)
    {
        try
        {
            return new Sharpener(device, ShaderLibrary.CreateComputeShaders(device, "Sharpen.hlsl", "Sharpen")[0]);
        }
        catch (Exception e) when (ShaderLibrary.IsUnavailable(e))
        {
            return null;
        }
    }

    /// <summary>Amount of the unsharp mask for each setting.</summary>
    public static float StrengthOf(Sharpness sharpness) => sharpness switch
    {
        Sharpness.Low => 0.5f,
        Sharpness.Medium => 1f,
        Sharpness.High => 2f,
        _ => 0,
    };

    /// <summary>Sharpens a picture that is on the GPU.</summary>
    /// <param name="format">NV12 or P010.</param>
    /// <returns>The sharpened picture, in the same format, valid until the next call.</returns>
    public ID3D11Texture2D Apply(ID3D11Resource source, int subresource, int width, int height, VideoPixelFormat format, float strength)
    {
        if (_input is null || _output is null || !_input.Fits(width, height, format))
        {
            Release();
            _input = new PlanarTexture(_device, format, width, height);
            _output = new PlanarTexture(_device, format, width, height, writable: true);
        }

        // The decoder's textures cannot be read by shaders, so the picture is copied first.
        _context.CopySubresourceRegion(_input.Texture, 0, 0, 0, 0, source, (uint)subresource, new Box(0, 0, 0, width, height, 1));
        _context.UpdateSubresource(new Constants((uint)width, (uint)height, strength), _constants);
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
    private readonly struct Constants(uint width, uint height, float strength)
    {
        public readonly uint Width = width;
        public readonly uint Height = height;
        public readonly float Strength = strength;
        public readonly float Padding = 0;
    }
}
