using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.Windows.Windows;
using static TerraFX.Interop.DirectX.D3D11_BIND_FLAG;
using static TerraFX.Interop.DirectX.D3D11_BLEND;
using static TerraFX.Interop.DirectX.D3D11_BLEND_OP;
using static TerraFX.Interop.DirectX.DXGI_FORMAT;
using static WorldLyrics.Core.DepthOcclusion.GpuResources;

namespace WorldLyrics.Core.DepthOcclusion;

internal unsafe sealed class DepthPipeline : IDisposable
{
    private ComPtr<ID3D11Device> device;
    private ComPtr<ID3D11DeviceContext> immediate, deferred;
    private ComPtr<ID3D11VertexShader> planeVs, resolveVs;
    private ComPtr<ID3D11PixelShader> planePs, resolvePs, clearPs;
    private ComPtr<ID3D11DepthStencilState> test;
    private ComPtr<ID3D11RasterizerState> raster;
    private ComPtr<ID3D11BlendState> blend;
    private ComPtr<ID3D11SamplerState> sampler;
    private ComPtr<ID3D11InputLayout> inputLayout;
    private ComPtr<ID3D11Buffer> vertices, cropBuffer;
    private ComPtr<ID3D11ShaderResourceView> whiteView;
    private int capacity, vertexCursor;
    private bool batching, pendingCommands;
    private int remainingItems;
    internal int CommandSubmissions { get; private set; }
    private readonly DepthOutputPool outputs = new();
    private ColorTarget? layer;
    private ComPtr<ID3D11Texture2D> depthSnapshot;
    private ComPtr<ID3D11DepthStencilView> scene;
    internal DXGI_FORMAT Format { get; private set; }
    internal bool DeviceRemoved => device.Get()->GetDeviceRemovedReason().Value < 0;
    internal bool HasScene { get; private set; }

    internal DepthPipeline(nint handle)
    {
        try
        {
            if (handle == 0) throw new InvalidOperationException("D3D11 设备不可用");
            using ComPtr<ID3D11Device> dev = default;
            Check(((IUnknown*)handle)->QueryInterface(__uuidof<ID3D11Device>(), (void**)dev.GetAddressOf()));
            device = new(dev);
            using ComPtr<ID3D11DeviceContext> ctx = default, recorder = default;
            dev.Get()->GetImmediateContext(ctx.GetAddressOf());
            if (ctx.Get() == null) throw new InvalidOperationException("D3D11 即时上下文不可用");
            Check(dev.Get()->CreateDeferredContext(0, recorder.GetAddressOf()));
            immediate = new(ctx);
            deferred = new(recorder);
            Initialize();
        }
        catch { Dispose(); throw; }
    }

    private void Initialize()
    {
        using var stream = typeof(DepthPipeline).Assembly.GetManifestResourceStream("WorldLyrics.Core.DepthOcclusion.DepthPlane.hlsl")
            ?? throw new InvalidOperationException("深度着色器资源缺失");
        using var reader = new StreamReader(stream);
        var shader = reader.ReadToEnd();
        using (var vsCode = Compile(shader, "PlaneVS", "vs_5_0"))
        {
            using ComPtr<ID3D11VertexShader> vs = default;
            Check(device.Get()->CreateVertexShader(vsCode.Get()->GetBufferPointer(), vsCode.Get()->GetBufferSize(), null, vs.GetAddressOf()));
            planeVs = new(vs);

            fixed (byte* posName = "POSITION\0"u8, uvName = "TEXCOORD\0"u8, colName = "COLOR\0"u8)
            {
                D3D11_INPUT_ELEMENT_DESC* elements = stackalloc D3D11_INPUT_ELEMENT_DESC[3]
                {
                    new() { SemanticName = (sbyte*)posName, Format = DXGI_FORMAT_R32G32B32_FLOAT, AlignedByteOffset = 0 },
                    new() { SemanticName = (sbyte*)uvName, Format = DXGI_FORMAT_R32G32_FLOAT, AlignedByteOffset = 12 },
                    new() { SemanticName = (sbyte*)colName, Format = DXGI_FORMAT_R8G8B8A8_UNORM, AlignedByteOffset = 20 },
                };
                using ComPtr<ID3D11InputLayout> layout = default;
                Check(device.Get()->CreateInputLayout(elements, 3, vsCode.Get()->GetBufferPointer(), vsCode.Get()->GetBufferSize(), layout.GetAddressOf()));
                inputLayout = new(layout);
            }
        }
        resolveVs = VertexShader("ResolveVS");
        planePs = PixelShader("PlanePS");
        resolvePs = PixelShader("ResolvePS");
        clearPs = PixelShader("ClearPS");
        var dev = device.Get();
        D3D11_DEPTH_STENCIL_DESC ds = new() { DepthEnable = true,
            DepthWriteMask = D3D11_DEPTH_WRITE_MASK.D3D11_DEPTH_WRITE_MASK_ZERO,
            DepthFunc = D3D11_COMPARISON_FUNC.D3D11_COMPARISON_GREATER_EQUAL };
        using ComPtr<ID3D11DepthStencilState> depth = default;
        Check(dev->CreateDepthStencilState(&ds, depth.GetAddressOf()));
        test = new(depth);
        D3D11_RASTERIZER_DESC rs = new() { FillMode = D3D11_FILL_MODE.D3D11_FILL_SOLID,
            CullMode = D3D11_CULL_MODE.D3D11_CULL_NONE, DepthClipEnable = true, ScissorEnable = true };
        using ComPtr<ID3D11RasterizerState> rasterizer = default;
        Check(dev->CreateRasterizerState(&rs, rasterizer.GetAddressOf()));
        raster = new(rasterizer);
        D3D11_BLEND_DESC bs = default;
        bs.RenderTarget[0] = new() { BlendEnable = true, SrcBlend = D3D11_BLEND_SRC_ALPHA,
            DestBlend = D3D11_BLEND_INV_SRC_ALPHA, BlendOp = D3D11_BLEND_OP_ADD,
            SrcBlendAlpha = D3D11_BLEND_ONE, DestBlendAlpha = D3D11_BLEND_INV_SRC_ALPHA,
            BlendOpAlpha = D3D11_BLEND_OP_ADD, RenderTargetWriteMask = 15 };
        using ComPtr<ID3D11BlendState> blending = default;
        Check(dev->CreateBlendState(&bs, blending.GetAddressOf()));
        blend = new(blending);
        D3D11_SAMPLER_DESC ss = new() { Filter = D3D11_FILTER.D3D11_FILTER_MIN_MAG_MIP_LINEAR,
            AddressU = D3D11_TEXTURE_ADDRESS_MODE.D3D11_TEXTURE_ADDRESS_WRAP,
            AddressV = D3D11_TEXTURE_ADDRESS_MODE.D3D11_TEXTURE_ADDRESS_WRAP,
            AddressW = D3D11_TEXTURE_ADDRESS_MODE.D3D11_TEXTURE_ADDRESS_WRAP,
            ComparisonFunc = D3D11_COMPARISON_FUNC.D3D11_COMPARISON_ALWAYS, MaxLOD = float.MaxValue, MaxAnisotropy = 1 };
        using ComPtr<ID3D11SamplerState> sampling = default;
        Check(dev->CreateSamplerState(&ss, sampling.GetAddressOf()));
        sampler = new(sampling);
        D3D11_BUFFER_DESC cb = new() { ByteWidth = 16, BindFlags = (uint)D3D11_BIND_CONSTANT_BUFFER };
        using ComPtr<ID3D11Buffer> buffer = default;
        Check(dev->CreateBuffer(&cb, null, buffer.GetAddressOf()));
        cropBuffer = new(buffer);

        uint whitePixel = 0xFFFFFFFFu;
        D3D11_TEXTURE2D_DESC whiteDesc = new() { Width = 1, Height = 1, MipLevels = 1, ArraySize = 1,
            Format = DXGI_FORMAT_R8G8B8A8_UNORM, SampleDesc = new() { Count = 1 }, BindFlags = (uint)D3D11_BIND_SHADER_RESOURCE };
        D3D11_SUBRESOURCE_DATA whiteInit = new() { pSysMem = &whitePixel, SysMemPitch = 4 };
        using ComPtr<ID3D11Texture2D> whiteTex = default;
        using ComPtr<ID3D11ShaderResourceView> whiteSrv = default;
        Check(dev->CreateTexture2D(&whiteDesc, &whiteInit, whiteTex.GetAddressOf()));
        Check(dev->CreateShaderResourceView((ID3D11Resource*)whiteTex.Get(), null, whiteSrv.GetAddressOf()));
        whiteView = new(whiteSrv);

        ComPtr<ID3D11VertexShader> VertexShader(string entry)
        {
            using var code = Compile(shader, entry, "vs_5_0");
            using ComPtr<ID3D11VertexShader> result = default;
            Check(device.Get()->CreateVertexShader(code.Get()->GetBufferPointer(), code.Get()->GetBufferSize(), null, result.GetAddressOf()));
            return new(result);
        }
        ComPtr<ID3D11PixelShader> PixelShader(string entry)
        {
            using var code = Compile(shader, entry, "ps_5_0");
            using ComPtr<ID3D11PixelShader> result = default;
            Check(device.Get()->CreatePixelShader(code.Get()->GetBufferPointer(), code.Get()->GetBufferSize(), null, result.GetAddressOf()));
            return new(result);
        }
    }

    internal bool TryBeginScene(SceneDepth source, out string reason)
    {
        HasScene = false;
        var texture = (ID3D11Texture2D*)source.Texture;
        if (texture == null)
        {
            reason = "场景深度纹理为空";
            return false;
        }
        using ComPtr<ID3D11Texture2D> heldTexture = new(texture);
        using ComPtr<ID3D11Device> owner = default;
        texture->GetDevice(owner.GetAddressOf());
        if (owner.Get() != device.Get())
        {
            reason = "场景深度与 Dalamud 使用不同设备";
            return false;
        }
        D3D11_TEXTURE2D_DESC desc;
        texture->GetDesc(&desc);
        var format = DepthFormat(desc, source.Width, source.Height);
        if (format == DXGI_FORMAT_UNKNOWN)
        {
            reason = $"不兼容的深度纹理 {desc.Format} {desc.Width}×{desc.Height}（有效 {source.Width}×{source.Height}）MSAA {desc.SampleDesc.Count}";
            return false;
        }
        if (layer == null || layer.Width != desc.Width || layer.Height != desc.Height || Format != format)
        {
            ResetTargets();
            D3D11_TEXTURE2D_DESC snapshotDesc = new() { Width = desc.Width, Height = desc.Height,
                Format = format, ArraySize = 1, MipLevels = 1, SampleDesc = desc.SampleDesc,
                BindFlags = (uint)D3D11_BIND_DEPTH_STENCIL };
            using ComPtr<ID3D11Texture2D> snapshot = default;
            Check(device.Get()->CreateTexture2D(&snapshotDesc, null, snapshot.GetAddressOf()));
            D3D11_DEPTH_STENCIL_VIEW_DESC view = new() { Format = format,
                ViewDimension = D3D11_DSV_DIMENSION.D3D11_DSV_DIMENSION_TEXTURE2D,
                Flags = (uint)D3D11_DSV_FLAG.D3D11_DSV_READ_ONLY_DEPTH };
            if (format is DXGI_FORMAT_D24_UNORM_S8_UINT or DXGI_FORMAT_D32_FLOAT_S8X24_UINT)
                view.Flags |= (uint)D3D11_DSV_FLAG.D3D11_DSV_READ_ONLY_STENCIL;
            using ComPtr<ID3D11DepthStencilView> dsv = default;
            Check(device.Get()->CreateDepthStencilView((ID3D11Resource*)snapshot.Get(), &view, dsv.GetAddressOf()));
            layer = new(device.Get(), (int)desc.Width, (int)desc.Height, DXGI_FORMAT_R16G16B16A16_FLOAT);
            depthSnapshot = new(snapshot);
            scene = new(dsv);
            Format = format;
        }
        immediate.Get()->CopyResource((ID3D11Resource*)depthSnapshot.Get(), (ID3D11Resource*)texture);
        HasScene = true;
        reason = "";
        return true;
    }

    internal int PooledOutputCount => outputs.Count;

    internal void BeginBatch(int itemCount)
    {
        batching = true;
        remainingItems = itemCount;
    }

    internal void EndBatch()
    {
        batching = false;
        SubmitPending();
    }

    private void SubmitPending()
    {
        if (!pendingCommands) return;
        pendingCommands = false;
        vertexCursor = 0;
        using ComPtr<ID3D11CommandList> list = default;
        Check(deferred.Get()->FinishCommandList(false, list.GetAddressOf()));
        immediate.Get()->ExecuteCommandList(list.Get(), true);
        CommandSubmissions++;
        Check(device.Get()->GetDeviceRemovedReason());
    }

    internal void EndScene(bool trimOutputs = true)
    {
        EndBatch();
        HasScene = false;
        outputs.EndFrame(trimOutputs);
    }

    internal ColorTarget? Render(ReadOnlySpan<DepthVertex> mesh, ReadOnlySpan<DepthBatch> batches, PixelRect crop)
    {
        if (!HasScene || layer == null || batches.IsEmpty) throw new InvalidOperationException("图元或深度视图不可用");
        var ctx = deferred.Get();
        if (batching && remainingItems > 0) remainingItems--;
        long maxItemBytes = (long)((layer.Width + 63) & ~63) * ((layer.Height + 63) & ~63) * 4;
        var slot = outputs.Acquire(device.Get(), crop, batching ? remainingItems * maxItemBytes : 0);
        if (slot == null) return null;
        uint firstVertex = Upload(mesh);
        var output = slot.Target;
        var color = layer.Rtv;
        ctx->OMSetRenderTargets(1, &color, null);
        ctx->OMSetBlendState(null, null, uint.MaxValue);
        ctx->RSSetState(raster.Get());
        D3D11_VIEWPORT viewport = new() { Width = layer.Width, Height = layer.Height, MaxDepth = 1 };
        ctx->RSSetViewports(1, &viewport);
        ctx->IASetPrimitiveTopology(D3D_PRIMITIVE_TOPOLOGY.D3D_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
        RECT clearRect = new() { left = crop.X, top = crop.Y, right = crop.X + crop.Width, bottom = crop.Y + crop.Height };
        ctx->RSSetScissorRects(1, &clearRect);
        ctx->IASetInputLayout(null);
        ctx->VSSetShader(resolveVs.Get(), null, 0);
        ctx->PSSetShader(clearPs.Get(), null, 0);
        ctx->Draw(3, 0);

        ctx->OMSetRenderTargets(1, &color, scene.Get());
        ctx->OMSetDepthStencilState(test.Get(), 0);
        ctx->OMSetBlendState(blend.Get(), null, uint.MaxValue);
        ctx->IASetInputLayout(inputLayout.Get());
        var vb = vertices.Get();
        uint stride = (uint)sizeof(DepthVertex), offset = 0;
        ctx->IASetVertexBuffers(0, 1, &vb, &stride, &offset);
        ctx->VSSetShader(planeVs.Get(), null, 0);
        ctx->PSSetShader(planePs.Get(), null, 0);
        var sample = sampler.Get();
        ctx->PSSetSamplers(0, 1, &sample);

        int cropRight = Math.Min(layer.Width, crop.X + crop.Width);
        int cropBottom = Math.Min(layer.Height, crop.Y + crop.Height);
        foreach (ref readonly var batch in batches)
        {
            int left = Math.Max(Math.Max(0, crop.X), batch.Scissor.X);
            int top = Math.Max(Math.Max(0, crop.Y), batch.Scissor.Y);
            int right = Math.Min(cropRight, batch.Scissor.X + batch.Scissor.Width);
            int bottom = Math.Min(cropBottom, batch.Scissor.Y + batch.Scissor.Height);
            if (right <= left || bottom <= top || batch.VertexCount <= 0) continue;
            RECT scissor = new() { left = left, top = top, right = right, bottom = bottom };
            ctx->RSSetScissorRects(1, &scissor);
            var srv = batch.Texture != 0 ? (ID3D11ShaderResourceView*)batch.Texture : whiteView.Get();
            ctx->PSSetShaderResources(0, 1, &srv);
            ctx->Draw((uint)batch.VertexCount, firstVertex + (uint)batch.StartVertex);
        }

        var dest = output.Rtv;
        ctx->OMSetRenderTargets(1, &dest, null);
        ctx->OMSetBlendState(null, null, uint.MaxValue);
        ctx->OMSetDepthStencilState(null, 0);
        viewport.Width = Math.Max(slot.LastWidth, crop.Width);
        viewport.Height = Math.Max(slot.LastHeight, crop.Height);
        slot.LastWidth = crop.Width;
        slot.LastHeight = crop.Height;
        ctx->RSSetViewports(1, &viewport);
        RECT resolveRect = new() { right = (int)viewport.Width, bottom = (int)viewport.Height };
        ctx->RSSetScissorRects(1, &resolveRect);
        var cb = cropBuffer.Get();
        ctx->UpdateSubresource((ID3D11Resource*)cb, 0, null, &crop, 0, 0);
        ctx->PSSetConstantBuffers(0, 1, &cb);
        var src = layer.Srv;
        ctx->PSSetShaderResources(0, 1, &src);
        ctx->IASetInputLayout(null);
        ctx->VSSetShader(resolveVs.Get(), null, 0);
        ctx->PSSetShader(resolvePs.Get(), null, 0);
        ctx->Draw(3, 0);

        ID3D11ShaderResourceView* unbound = null;
        ctx->PSSetShaderResources(0, 1, &unbound);
        if (!batching) SubmitPending();
        return output;
    }

    private uint Upload(ReadOnlySpan<DepthVertex> mesh)
    {
        if (mesh.Length == 0) throw new ArgumentException(nameof(mesh));
        if (capacity < mesh.Length)
        {
            int newCapacity = checked((int)BitOperations.RoundUpToPowerOf2((uint)Math.Max(mesh.Length, 4096)));
            D3D11_BUFFER_DESC desc = new() { ByteWidth = checked((uint)(newCapacity * sizeof(DepthVertex))),
                BindFlags = (uint)D3D11_BIND_VERTEX_BUFFER, Usage = D3D11_USAGE.D3D11_USAGE_DYNAMIC,
                CPUAccessFlags = (uint)D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_WRITE };
            using ComPtr<ID3D11Buffer> buffer = default;
            Check(device.Get()->CreateBuffer(&desc, null, buffer.GetAddressOf()));
            capacity = newCapacity;
            vertices.Dispose();
            vertices = new(buffer);
            vertexCursor = 0;
        }
        if (mesh.Length > capacity - vertexCursor) vertexCursor = 0;
        var ctx = deferred.Get();
        var bufferResource = (ID3D11Resource*)vertices.Get();
        D3D11_MAPPED_SUBRESOURCE mapped;
        Check(ctx->Map(bufferResource, 0, vertexCursor == 0 ? D3D11_MAP.D3D11_MAP_WRITE_DISCARD :
            D3D11_MAP.D3D11_MAP_WRITE_NO_OVERWRITE, 0, &mapped));
        mesh.CopyTo(new Span<DepthVertex>((DepthVertex*)mapped.pData + vertexCursor, mesh.Length));
        ctx->Unmap(bufferResource, 0);
        pendingCommands = true;
        int first = vertexCursor;
        vertexCursor += mesh.Length;
        return (uint)first;
    }

    internal void ResetTargets()
    {
        try { EndBatch(); }
        finally
        {
            HasScene = false;
            scene.Dispose();
            depthSnapshot.Dispose();
            layer?.Dispose();
            layer = null;
            outputs.Dispose();
        }
    }

    public void Dispose()
    {
        pendingCommands = false;
        deferred.Dispose();
        ResetTargets();
        vertices.Dispose(); inputLayout.Dispose(); whiteView.Dispose(); cropBuffer.Dispose();
        blend.Dispose(); sampler.Dispose(); raster.Dispose(); test.Dispose();
        planeVs.Dispose(); planePs.Dispose(); resolveVs.Dispose(); resolvePs.Dispose(); clearPs.Dispose();
        immediate.Dispose(); device.Dispose();
    }
}
