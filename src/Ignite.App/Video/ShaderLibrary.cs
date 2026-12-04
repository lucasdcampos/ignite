using Vortice.D3DCompiler;
using Vortice.Direct3D11;

namespace Ignite.App.Video;

/// <summary>Compiles the embedded HLSL files with Windows' d3dcompiler_47.dll.</summary>
internal static class ShaderLibrary
{
    /// <summary>Compiles the given compute shader entry points of an embedded shader file.</summary>
    /// <exception cref="SharpGen.Runtime.SharpGenException">The source does not compile or the device refuses a shader.</exception>
    /// <exception cref="DllNotFoundException">d3dcompiler_47.dll is missing.</exception>
    public static ID3D11ComputeShader[] CreateComputeShaders(ID3D11Device device, string file, params string[] entryPoints)
    {
        var source = Source(file);
        var bytecode = entryPoints
            .Select(entry => Compiler.Compile(source, entry, file, "cs_5_0", ShaderFlags.OptimizationLevel3, EffectFlags.None))
            .ToArray();
        return bytecode.Select(code => device.CreateComputeShader(code.Span)).ToArray();
    }

    /// <summary>True for the exceptions <see cref="CreateComputeShaders"/> documents.</summary>
    public static bool IsUnavailable(Exception exception) =>
        exception is SharpGen.Runtime.SharpGenException or DllNotFoundException or InvalidOperationException;

    private static string Source(string file)
    {
        using var stream = typeof(ShaderLibrary).Assembly.GetManifestResourceStream($"Ignite.App.Video.Shaders.{file}")
            ?? throw new InvalidOperationException($"The shader {file} is missing.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
