using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Graphics.Kernel;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;

namespace AcrylicXIV.Graphics;

/// <summary>
/// Mirrors eligible native UI draws into one transparent coverage layer using their real shaders, viewport,
/// clipping and depth test. The visible UI draw always runs once on its original target. Only coverage is
/// consumed; this class never presents UI colour or takes ownership of another plugin's capture texture.
/// </summary>
internal sealed unsafe class NativeUiCoverageCapture : IDisposable
{
    private delegate void DrawDelegate(ID3D11DeviceContext* context, uint count, uint start);
    private delegate void DrawIndexedDelegate(ID3D11DeviceContext* context, uint count, uint start, int baseVertex);
    private delegate void DrawInstancedDelegate(ID3D11DeviceContext* context, uint count, uint instances, uint start, uint startInstance);
    private delegate void DrawIndexedInstancedDelegate(ID3D11DeviceContext* context, uint count, uint instances, uint start, int baseVertex, uint startInstance);
    private Hook<DrawDelegate>? drawHook;
    private Hook<DrawIndexedDelegate>? drawIndexedHook;
    private Hook<DrawInstancedDelegate>? drawInstancedHook;
    private Hook<DrawIndexedInstancedDelegate>? drawIndexedInstancedHook;
    private readonly ID3D11DeviceContext* gameContext;
    private readonly Dictionary<nint, BlendCopy> blends = new();
    private readonly Dictionary<nint, DepthCopy> depths = new();
    private ComPtr<ID3D11Texture2D> texture;
    private ComPtr<ID3D11RenderTargetView> rtv;
    private ComPtr<ID3D11ShaderResourceView> srv;
    private uint width;
    private uint height;
    private volatile bool valid;
    private volatile bool active;
    private volatile bool enabled;
    internal bool IsEnabled => enabled;
    private long errorThrottle;
    internal long Draws { get; private set; }
    internal bool Ready => drawHook != null && drawIndexedHook != null &&
        drawInstancedHook != null && drawIndexedInstancedHook != null;
    internal ID3D11ShaderResourceView* Coverage => valid ? srv.Get() : null;

    private sealed class BlendCopy : IDisposable
    {
        internal ComPtr<ID3D11BlendState> Original;
        internal ComPtr<ID3D11BlendState> Capture;
        public void Dispose() { Capture.Dispose(); Original.Dispose(); }
    }

    private sealed class DepthCopy : IDisposable
    {
        internal ComPtr<ID3D11DepthStencilState> Original;
        internal ComPtr<ID3D11DepthStencilState> Capture;
        public void Dispose() { Capture.Dispose(); Original.Dispose(); }
    }

    internal NativeUiCoverageCapture(IGameInteropProvider interop)
    {
        var device = Device.Instance();
        gameContext = device != null ? (ID3D11DeviceContext*)device->D3D11DeviceContext : null;
        if (gameContext == null) return;
        try
        {
            // ID3D11DeviceContext's published COM method slots. No game signatures or shader hashes.
            drawHook = interop.HookFromAddress<DrawDelegate>((nint)gameContext->lpVtbl[13], DrawDetour);
            drawIndexedHook = interop.HookFromAddress<DrawIndexedDelegate>((nint)gameContext->lpVtbl[12], DrawIndexedDetour);
            drawInstancedHook = interop.HookFromAddress<DrawInstancedDelegate>((nint)gameContext->lpVtbl[21], DrawInstancedDetour);
            drawIndexedInstancedHook = interop.HookFromAddress<DrawIndexedInstancedDelegate>((nint)gameContext->lpVtbl[20], DrawIndexedInstancedDetour);
        }
        catch (Exception ex)
        {
            DisposeHooks();
            Plugin.Log.Error(ex, "Native Addon coverage capture hooks unavailable.");
        }
    }

    internal void SetEnabled(bool value)
    {
        value &= Ready;
        if (enabled == value) return;
        if (valid) throw new InvalidOperationException("Coverage hooks may only change between captures.");
        if (value)
        {
            drawHook!.Enable(); drawIndexedHook!.Enable();
            drawInstancedHook!.Enable(); drawIndexedInstancedHook!.Enable();
        }
        else
        {
            drawHook!.Disable(); drawIndexedHook!.Disable();
            drawInstancedHook!.Disable(); drawIndexedInstancedHook!.Disable();
        }
        enabled = value;
    }

    internal bool BeginFrame(uint sceneWidth, uint sceneHeight)
    {
        active = false;
        valid = false;
        if (!enabled || gameContext == null || sceneWidth == 0 || sceneHeight == 0) return false;
        var deviceStruct = Device.Instance();
        var device = deviceStruct != null ? (ID3D11Device*)deviceStruct->D3D11Forwarder : null;
        if (device == null) return false;
        if (texture.Get() == null || rtv.Get() == null || srv.Get() == null || width != sceneWidth || height != sceneHeight)
        {
            srv.Dispose(); rtv.Dispose(); texture.Dispose();
            var desc = new D3D11_TEXTURE2D_DESC
            {
                Width = sceneWidth, Height = sceneHeight, MipLevels = 1, ArraySize = 1,
                Format = DXGI_FORMAT.DXGI_FORMAT_R8G8B8A8_UNORM,
                SampleDesc = new DXGI_SAMPLE_DESC { Count = 1 },
                Usage = D3D11_USAGE.D3D11_USAGE_DEFAULT,
                BindFlags = (uint)(D3D11_BIND_FLAG.D3D11_BIND_RENDER_TARGET | D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE),
            };
            ID3D11Texture2D* createdTexture = null;
            if (device->CreateTexture2D(&desc, null, &createdTexture).FAILED) return false;
            texture.Attach(createdTexture);
            ID3D11RenderTargetView* createdView = null;
            if (device->CreateRenderTargetView((ID3D11Resource*)texture.Get(), null, &createdView).FAILED) return false;
            rtv.Attach(createdView);
            ID3D11ShaderResourceView* createdSrv = null;
            if (device->CreateShaderResourceView((ID3D11Resource*)texture.Get(), null, &createdSrv).FAILED) return false;
            srv.Attach(createdSrv);
            width = sceneWidth; height = sceneHeight;
        }
        var clear = stackalloc float[4] { 0f, 0f, 0f, 0f };
        gameContext->ClearRenderTargetView(rtv.Get(), clear);
        valid = true;
        return true;
    }

    internal void SetDrawActive(bool value) => active = value && valid;
    internal void Invalidate() { active = false; valid = false; }

    private void DrawDetour(ID3D11DeviceContext* context, uint count, uint start)
    {
        Mirror(context, 0, count, 0, start, 0, 0);
        drawHook!.Original(context, count, start);
    }
    private void DrawIndexedDetour(ID3D11DeviceContext* context, uint count, uint start, int baseVertex)
    {
        Mirror(context, 1, count, 0, start, baseVertex, 0);
        drawIndexedHook!.Original(context, count, start, baseVertex);
    }
    private void DrawInstancedDetour(ID3D11DeviceContext* context, uint count, uint instances, uint start, uint startInstance)
    {
        Mirror(context, 2, count, instances, start, 0, startInstance);
        drawInstancedHook!.Original(context, count, instances, start, startInstance);
    }
    private void DrawIndexedInstancedDetour(ID3D11DeviceContext* context, uint count, uint instances, uint start, int baseVertex, uint startInstance)
    {
        Mirror(context, 3, count, instances, start, baseVertex, startInstance);
        drawIndexedInstancedHook!.Original(context, count, instances, start, baseVertex, startInstance);
    }

    [InlineArray(8)] private struct TargetViews { internal nint first; }

    private void Mirror(ID3D11DeviceContext* context, int kind, uint count, uint instances,
        uint start, int baseVertex, uint startInstance)
    {
        if (!active || context != gameContext || !valid) return;
        active = false; // Our own draw, and any nested draw from an addon such as ReShade, cannot recurse.
        TargetViews oldTargets = default;
        ID3D11DepthStencilView* dsv = null;
        ID3D11BlendState* blend = null;
        ID3D11DepthStencilState* depth = null;
        ID3D11Resource* resource = null;
        var factor = stackalloc float[4];
        uint sampleMask = 0, stencilRef = 0;
        var bound = false;
        try
        {
            context->OMGetRenderTargets(8, (ID3D11RenderTargetView**)&oldTargets[0], &dsv);
            if (oldTargets[0] == 0) return;
            ((ID3D11RenderTargetView*)oldTargets[0])->GetResource(&resource);
            if (resource == null || resource == (ID3D11Resource*)texture.Get()) return;
            D3D11_TEXTURE2D_DESC sourceDesc;
            ((ID3D11Texture2D*)resource)->GetDesc(&sourceDesc);
            // Exclude baked nameplate atlases and other intermediate surfaces. Only screen-space UI qualifies.
            if (sourceDesc.Width != width || sourceDesc.Height != height || sourceDesc.SampleDesc.Count != 1) return;
            context->OMGetBlendState(&blend, factor, &sampleMask);
            context->OMGetDepthStencilState(&depth, &stencilRef);
            var captureBlend = GetBlend(blend);
            var captureDepth = GetDepth(depth);
            if (captureBlend == null || captureDepth == null) { valid = false; return; }
            var target = rtv.Get();
            context->OMSetRenderTargets(1, &target, dsv);
            context->OMSetBlendState(captureBlend, factor, sampleMask);
            context->OMSetDepthStencilState(captureDepth, stencilRef);
            bound = true;
            // Draw before the visible draw so its depth/stencil writes cannot hide our coverage. Capture uses
            // the same tests but never modifies the game's depth or stencil. All other shader/clip state stays.
            switch (kind)
            {
                case 0: drawHook!.Original(context, count, start); break;
                case 1: drawIndexedHook!.Original(context, count, start, baseVertex); break;
                case 2: drawInstancedHook!.Original(context, count, instances, start, startInstance); break;
                case 3: drawIndexedInstancedHook!.Original(context, count, instances, start, baseVertex, startInstance); break;
            }
            Draws++;
        }
        catch (Exception ex)
        {
            valid = false;
            if (errorThrottle++ % 600 == 0) Plugin.Log.Error(ex, "Native UI coverage draw failed (throttled).");
        }
        finally
        {
            if (bound)
            {
                context->OMSetRenderTargets(8, (ID3D11RenderTargetView**)&oldTargets[0], dsv);
                context->OMSetBlendState(blend, factor, sampleMask);
                context->OMSetDepthStencilState(depth, stencilRef);
            }
            for (var i = 0; i < 8; i++) if (oldTargets[i] != 0) ((ID3D11RenderTargetView*)oldTargets[i])->Release();
            if (dsv != null) dsv->Release();
            if (blend != null) blend->Release();
            if (depth != null) depth->Release();
            if (resource != null) resource->Release();
            active = valid;
        }
    }

    private ID3D11BlendState* GetBlend(ID3D11BlendState* original)
    {
        var key = (nint)original;
        if (blends.TryGetValue(key, out var cached)) return cached.Capture.Get();
        var deviceStruct = Device.Instance();
        var device = deviceStruct != null ? (ID3D11Device*)deviceStruct->D3D11Forwarder : null;
        if (device == null) return null;
        var copy = new BlendCopy();
        if (original != null) { original->AddRef(); copy.Original.Attach(original); }
        D3D11_BLEND_DESC desc = default;
        if (original != null) original->GetDesc(&desc);
        else desc.RenderTarget.e0.RenderTargetWriteMask = 15;
        var writesColor = (desc.RenderTarget.e0.RenderTargetWriteMask & 7) != 0;
        // Colour keeps the native blend, alpha independently records source-over coverage. Additive colour is
        // retained as an additional coverage signal; alpha-only clip/mask writes must not enter this layer.
        desc.IndependentBlendEnable = false;
        ref var target = ref desc.RenderTarget.e0;
        if (!target.BlendEnable) { target.SrcBlend = D3D11_BLEND.D3D11_BLEND_ONE; target.DestBlend = D3D11_BLEND.D3D11_BLEND_ZERO; target.BlendOp = D3D11_BLEND_OP.D3D11_BLEND_OP_ADD; }
        target.BlendEnable = true;
        target.SrcBlendAlpha = D3D11_BLEND.D3D11_BLEND_ONE;
        target.DestBlendAlpha = D3D11_BLEND.D3D11_BLEND_INV_SRC_ALPHA;
        target.BlendOpAlpha = D3D11_BLEND_OP.D3D11_BLEND_OP_ADD;
        target.RenderTargetWriteMask = writesColor ? (byte)15 : (byte)0;
        ID3D11BlendState* created = null;
        if (device->CreateBlendState(&desc, &created).FAILED) { copy.Dispose(); return null; }
        copy.Capture.Attach(created);
        blends.Add(key, copy);
        return copy.Capture.Get();
    }

    private ID3D11DepthStencilState* GetDepth(ID3D11DepthStencilState* original)
    {
        var key = (nint)original;
        if (depths.TryGetValue(key, out var cached)) return cached.Capture.Get();
        var deviceStruct = Device.Instance();
        var device = deviceStruct != null ? (ID3D11Device*)deviceStruct->D3D11Forwarder : null;
        if (device == null) return null;
        var copy = new DepthCopy();
        if (original != null) { original->AddRef(); copy.Original.Attach(original); }
        D3D11_DEPTH_STENCIL_DESC desc = default;
        if (original != null) original->GetDesc(&desc);
        else { desc.DepthEnable = true; desc.DepthFunc = D3D11_COMPARISON_FUNC.D3D11_COMPARISON_LESS; }
        desc.DepthWriteMask = D3D11_DEPTH_WRITE_MASK.D3D11_DEPTH_WRITE_MASK_ZERO;
        desc.StencilWriteMask = 0;
        desc.FrontFace.StencilFailOp = desc.FrontFace.StencilDepthFailOp = desc.FrontFace.StencilPassOp = D3D11_STENCIL_OP.D3D11_STENCIL_OP_KEEP;
        desc.BackFace.StencilFailOp = desc.BackFace.StencilDepthFailOp = desc.BackFace.StencilPassOp = D3D11_STENCIL_OP.D3D11_STENCIL_OP_KEEP;
        if (!desc.StencilEnable) { desc.FrontFace.StencilFunc = desc.BackFace.StencilFunc = D3D11_COMPARISON_FUNC.D3D11_COMPARISON_ALWAYS; }
        ID3D11DepthStencilState* created = null;
        if (device->CreateDepthStencilState(&desc, &created).FAILED) { copy.Dispose(); return null; }
        copy.Capture.Attach(created);
        depths.Add(key, copy);
        return copy.Capture.Get();
    }

    private void DisposeHooks()
    {
        drawHook?.Dispose(); drawHook = null;
        drawIndexedHook?.Dispose(); drawIndexedHook = null;
        drawInstancedHook?.Dispose(); drawInstancedHook = null;
        drawIndexedInstancedHook?.Dispose(); drawIndexedInstancedHook = null;
    }

    public void Dispose()
    {
        Invalidate();
        DisposeHooks();
        foreach (var copy in blends.Values) copy.Dispose();
        foreach (var copy in depths.Values) copy.Dispose();
        blends.Clear(); depths.Clear();
        srv.Dispose(); rtv.Dispose(); texture.Dispose();
    }
}
