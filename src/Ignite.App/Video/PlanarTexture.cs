using Ignite.Media;
using Vortice.Direct3D;
using Vortice.Direct3D11;

namespace Ignite.App.Video;

/// <summary>An NV12 or P010 texture with a view of each plane for compute shaders.</summary>
internal sealed class PlanarTexture : IDisposable
{
    public PlanarTexture(ID3D11Device device, VideoPixelFormat format, int width, int height, bool writable = false)
    {
        Format = StoredFormat(format);
        Width = width;
        Height = height;
        var p010 = Format == VideoPixelFormat.P010;
        var textureFormat = p010 ? Vortice.DXGI.Format.P010 : Vortice.DXGI.Format.NV12;
        var lumaFormat = p010 ? Vortice.DXGI.Format.R16_UNorm : Vortice.DXGI.Format.R8_UNorm;
        var chromaFormat = p010 ? Vortice.DXGI.Format.R16G16_UNorm : Vortice.DXGI.Format.R8G8_UNorm;
        var bindFlags = writable ? BindFlags.ShaderResource | BindFlags.UnorderedAccess : BindFlags.ShaderResource;

        Texture = device.CreateTexture2D(new Texture2DDescription(textureFormat, (uint)width, (uint)height, 1, 1, bindFlags));
        // On a planar texture the view format selects the plane.
        LumaView = device.CreateShaderResourceView(Texture, new ShaderResourceViewDescription(Texture, ShaderResourceViewDimension.Texture2D, lumaFormat));
        ChromaView = device.CreateShaderResourceView(Texture, new ShaderResourceViewDescription(Texture, ShaderResourceViewDimension.Texture2D, chromaFormat));
        if (writable)
        {
            LumaAccess = device.CreateUnorderedAccessView(Texture, new UnorderedAccessViewDescription(UnorderedAccessViewDimension.Texture2D, lumaFormat));
            ChromaAccess = device.CreateUnorderedAccessView(Texture, new UnorderedAccessViewDescription(UnorderedAccessViewDimension.Texture2D, chromaFormat));
        }
    }

    /// <summary>NV12 or P010.</summary>
    public VideoPixelFormat Format { get; }

    public int Width { get; }

    public int Height { get; }

    public ID3D11Texture2D Texture { get; }

    public ID3D11ShaderResourceView LumaView { get; }

    public ID3D11ShaderResourceView ChromaView { get; }

    /// <summary>Set when the texture was created writable.</summary>
    public ID3D11UnorderedAccessView? LumaAccess { get; }

    public ID3D11UnorderedAccessView? ChromaAccess { get; }

    /// <summary>The format a picture is kept in on the GPU: planar 8-bit 4:2:0 becomes NV12.</summary>
    public static VideoPixelFormat StoredFormat(VideoPixelFormat format) =>
        format == VideoPixelFormat.P010 ? VideoPixelFormat.P010 : VideoPixelFormat.Nv12;

    public bool Fits(int width, int height, VideoPixelFormat format) =>
        Width == width && Height == height && Format == StoredFormat(format);

    public void Dispose()
    {
        ChromaAccess?.Dispose();
        LumaAccess?.Dispose();
        ChromaView.Dispose();
        LumaView.Dispose();
        Texture.Dispose();
    }
}
