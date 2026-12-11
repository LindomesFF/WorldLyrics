using System.Runtime.InteropServices;
using System.Text;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Textures.TextureWraps;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.DirectX.D3D11_BIND_FLAG;
using static TerraFX.Interop.DirectX.DXGI_FORMAT;

namespace WorldLyrics.Core.DepthOcclusion;

internal static unsafe class GpuResources
{
    internal static void Check(HRESULT hr) => Marshal.ThrowExceptionForHR(hr.Value);

    internal static ComPtr<ID3DBlob> Compile(string source, string entry, string profile)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(source);
        ComPtr<ID3DBlob> code = default, errors = default;
        try
        {
            fixed (byte* data = bytes, name = Encoding.ASCII.GetBytes(entry + "\0"), model = Encoding.ASCII.GetBytes(profile + "\0"))
            {
                var hr = DirectX.D3DCompile(data, (nuint)bytes.Length, null, null, null, (sbyte*)name, (sbyte*)model,
                    0, 0, code.GetAddressOf(), errors.GetAddressOf());
                if (hr.Value < 0)
                    throw new InvalidOperationException(errors.Get() == null ? $"D3DCompile {hr.Value:X8}" :
                        Marshal.PtrToStringAnsi((nint)errors.Get()->GetBufferPointer()));
            }
            return new(code);
        }
        finally { code.Dispose(); errors.Dispose(); }
    }

    internal static DXGI_FORMAT DepthFormat(in D3D11_TEXTURE2D_DESC desc, uint width, uint height)
    {
        if (desc.Width != width || desc.Height != height || desc.SampleDesc.Count != 1 || desc.SampleDesc.Quality != 0 ||
            desc.ArraySize != 1 || desc.MipLevels != 1 || (desc.BindFlags & (uint)D3D11_BIND_DEPTH_STENCIL) == 0)
            return DXGI_FORMAT_UNKNOWN;
        return desc.Format switch
        {
            DXGI_FORMAT_R32_TYPELESS or DXGI_FORMAT_D32_FLOAT => DXGI_FORMAT_D32_FLOAT,
            DXGI_FORMAT_R24G8_TYPELESS or DXGI_FORMAT_D24_UNORM_S8_UINT => DXGI_FORMAT_D24_UNORM_S8_UINT,
            DXGI_FORMAT_R32G8X24_TYPELESS or DXGI_FORMAT_D32_FLOAT_S8X24_UINT => DXGI_FORMAT_D32_FLOAT_S8X24_UINT,
            DXGI_FORMAT_R16_TYPELESS or DXGI_FORMAT_D16_UNORM => DXGI_FORMAT_D16_UNORM,
            _ => DXGI_FORMAT_UNKNOWN,
        };
    }
}

internal unsafe sealed class ColorTarget : IDalamudTextureWrap
{
    private ComPtr<ID3D11Texture2D> tex;
    private ComPtr<ID3D11RenderTargetView> rtv;
    private ComPtr<ID3D11ShaderResourceView> srv;
    internal ID3D11Resource* Resource => (ID3D11Resource*)tex.Get();
    internal ID3D11RenderTargetView* Rtv => rtv.Get();
    internal ID3D11ShaderResourceView* Srv => srv.Get();
    public ImTextureID Handle => new(srv.Get());
    public int Width { get; }
    public int Height { get; }

    internal ColorTarget(ID3D11Device* device, int width, int height, DXGI_FORMAT format)
    {
        Width = width;
        Height = height;
        D3D11_TEXTURE2D_DESC desc = new() { Width = (uint)width, Height = (uint)height, MipLevels = 1, ArraySize = 1,
            Format = format, SampleDesc = new() { Count = 1 }, BindFlags = (uint)(D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE) };
        using ComPtr<ID3D11Texture2D> texture = default;
        using ComPtr<ID3D11RenderTargetView> output = default;
        using ComPtr<ID3D11ShaderResourceView> input = default;
        GpuResources.Check(device->CreateTexture2D(&desc, null, texture.GetAddressOf()));
        GpuResources.Check(device->CreateRenderTargetView((ID3D11Resource*)texture.Get(), null, output.GetAddressOf()));
        GpuResources.Check(device->CreateShaderResourceView((ID3D11Resource*)texture.Get(), null, input.GetAddressOf()));
        tex = new(texture);
        rtv = new(output);
        srv = new(input);
    }

    public void Dispose() { rtv.Dispose(); srv.Dispose(); tex.Dispose(); }
}
