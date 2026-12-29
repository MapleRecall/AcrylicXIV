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
    private readonly IGameInteropProvider interop;
    private CoverageDrawHook<DrawDelegate>? drawHook;
    private CoverageDrawHook<DrawIndexedDelegate>? drawIndexedHook;
    private CoverageDrawHook<DrawInstancedDelegate>? drawInstancedHook;
    private CoverageDrawHook<DrawIndexedInstancedDelegate>? drawIndexedInstancedHook;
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
        this.interop = interop;
        var device = Device.Instance();
        gameContext = device != null ? (ID3D11DeviceContext*)device->D3D11DeviceContext : null;
        if (gameContext == null || gameContext->lpVtbl == null) return;
        try
        {
            var entries = ReadDrawEntries();
            drawHook = new(entries.Draw, CreateDrawHook);
            drawIndexedHook = new(entries.Indexed, CreateDrawIndexedHook);
            drawInstancedHook = new(entries.Instanced, CreateDrawInstancedHook);
            drawIndexedInstancedHook = new(entries.IndexedInstanced, CreateDrawIndexedInstancedHook);
        }
        catch (Exception ex)
        {
            DisposeHooks();
            Plugin.Log.Error(ex, "Native Addon coverage capture hooks unavailable.");
        }
    }

    private (nint Draw, nint Indexed, nint Instanced, nint IndexedInstanced) ReadDrawEntries()
    {
        var table = gameContext->lpVtbl;
        return ((nint)table[13], (nint)table[12], (nint)table[21], (nint)table[20]);
    }

    internal void SetEnabled(bool value)
    {
        if (!Ready) return;
        if (valid)
        {
            if (enabled == value) return;
            throw new InvalidOperationException("Coverage hooks may only change between captures.");
        }

        // Flush can switch entries in place. Recheck both render boundaries even when already enabled.
        var device = value ? Device.Instance() : null;
        value = device != null && device->D3D11DeviceContext == gameContext && gameContext->lpVtbl != null;
        var entries = value ? ReadDrawEntries() : default;
        try
        {
            drawHook!.Update(value, entries.Draw);
            drawIndexedHook!.Update(value, entries.Indexed);
            drawInstancedHook!.Update(value, entries.Instanced);
            drawIndexedInstancedHook!.Update(value, entries.IndexedInstanced);
            enabled = value;
        }
        catch (Exception ex)
        {
            enabled = false;
            if (errorThrottle++ % 600 == 0) Plugin.Log.Error(ex, "Updating UI coverage hooks failed (throttled).");
        }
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

    private Hook<DrawDelegate> CreateDrawHook(nint entry)
    {
        Hook<DrawDelegate>? hook = null;
        hook = interop.HookFromAddress<DrawDelegate>(entry, (context, count, start) =>
        {
            var original = hook!.Original;
            using var scope = Capture(context, original, count, 0, start, 0, 0);
            original(context, count, start);
        });
        return hook;
    }

    private Hook<DrawIndexedDelegate> CreateDrawIndexedHook(nint entry)
    {
        Hook<DrawIndexedDelegate>? hook = null;
        hook = interop.HookFromAddress<DrawIndexedDelegate>(entry, (context, count, start, baseVertex) =>
        {
            var original = hook!.Original;
            using var scope = Capture(context, original, count, 0, start, baseVertex, 0);
            original(context, count, start, baseVertex);
        });
        return hook;
    }

    private Hook<DrawInstancedDelegate> CreateDrawInstancedHook(nint entry)
    {
        Hook<DrawInstancedDelegate>? hook = null;
        hook = interop.HookFromAddress<DrawInstancedDelegate>(entry, (context, count, instances, start, startInstance) =>
        {
            var original = hook!.Original;
            using var scope = Capture(context, original, count, instances, start, 0, startInstance);
            original(context, count, instances, start, startInstance);
        });
        return hook;
    }

    private Hook<DrawIndexedInstancedDelegate> CreateDrawIndexedInstancedHook(nint entry)
    {
        Hook<DrawIndexedInstancedDelegate>? hook = null;
        hook = interop.HookFromAddress<DrawIndexedInstancedDelegate>(entry, (context, count, instances, start, baseVertex, startInstance) =>
        {
            var original = hook!.Original;
            using var scope = Capture(context, original, count, instances, start, baseVertex, startInstance);
            original(context, count, instances, start, baseVertex, startInstance);
        });
        return hook;
    }

    [InlineArray(8)] private struct TargetViews { internal nint first; }

    // A post-flush entry can forward to the other hooked entry during the visible draw.
    private readonly ref struct CaptureScope(NativeUiCoverageCapture? owner)
    {
        public void Dispose()
        {
            if (owner != null) owner.active = owner.valid;
        }
    }

    private CaptureScope Capture(ID3D11DeviceContext* context, Delegate original, uint count, uint instances,
        uint start, int baseVertex, uint startInstance)
    {
        if (!active || context != gameContext || !valid) return default;
        active = false;
        Mirror(context, original, count, instances, start, baseVertex, startInstance);
        return new(this);
    }

    private void Mirror(ID3D11DeviceContext* context, Delegate original, uint count, uint instances,
        uint start, int baseVertex, uint startInstance)
    {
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
            switch (original)
            {
                case DrawDelegate draw: draw(context, count, start); break;
                case DrawIndexedDelegate draw: draw(context, count, start, baseVertex); break;
                case DrawInstancedDelegate draw: draw(context, count, instances, start, startInstance); break;
                case DrawIndexedInstancedDelegate draw: draw(context, count, instances, start, baseVertex, startInstance); break;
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
