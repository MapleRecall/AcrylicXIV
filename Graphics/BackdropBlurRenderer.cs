using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

using FFXIVClientStructs.FFXIV.Client.Graphics.Kernel;

using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;

namespace AcrylicXIV.Graphics;

/// <summary>
/// Captures scene sharp/blur layers on the render thread. The scene RGB is left untouched before the native HUD:
/// only alpha is reset for native scene UI coverage. A redirected HUD cannot leave the whole scene blurred.
///
/// This blur shows only UNDER the UI: native UI draws over the sharp scene and accumulates per-pixel coverage
/// in alpha; the compose pass blends an offscreen blurred scene beneath that coverage.
/// </summary>
internal sealed unsafe class BackdropBlurRenderer : IDisposable
{
    // Created D3D resources (owned). Device/context are borrowed from the game each frame.
    private ComPtr<ID3D11VertexShader> vertexShader;
    private ComPtr<ID3D11PixelShader> pixelShaderZeroAlpha;
    private ComPtr<ID3D11PixelShader> pixelShaderAlphaViz;
    private ComPtr<ID3D11PixelShader> pixelShaderDownsample; // dual-Kawase downsample (Dalamud-style)
    private ComPtr<ID3D11PixelShader> pixelShaderUpsample;   // dual-Kawase upsample (Dalamud-style)
    private ComPtr<ID3D11PixelShader> pixelShaderGaussian;   // separable 9-tap Gaussian (direction via constant)
    private ComPtr<ID3D11PixelShader> pixelShaderExtractUiMask;
    private ComPtr<ID3D11SamplerState> sampler;
    private ComPtr<ID3D11Buffer> constantBuffer;
    private ComPtr<ID3D11BlendState> blendOpaque;
    private ComPtr<ID3D11BlendState> blendWriteAll;
    private ComPtr<ID3D11BlendState> blendAlphaOnly;
    private ComPtr<ID3D11BlendState> blendMaskMax;
    private ComPtr<ID3D11RasterizerState> rasterizer;
    private ComPtr<ID3D11DepthStencilState> depthDisabled;

    private RenderTargetSlot scratch;
    private RenderTargetSlot sharp;
    private RenderTargetSlot blur;
    private bool useSharpAsBlur;

    // Borrowed for this frame from NativeUiCoverageCapture; contains only addons eligible for the material.
    private ID3D11ShaderResourceView* blurCoverage;

    // Validity of the pre-UI capture for this frame, and the resource it was taken from. Compose must only run
    // when a matching pre-UI capture exists for the same bound back buffer (else it would ghost a stale frame).
    private volatile bool underUiCaptureValid;
    private bool underUiCoverageDiagnostic;
    private ComPtr<ID3D11Resource> underUiCaptureResourceRef;
    private ComPtr<ID3D11RenderTargetView> underUiCaptureRtvRef;
    private float underUiEffectOpacity = 1f;

    // Acrylic-owned half-resolution alpha mask. It is filled from the actual render targets used by native UI,
    // including foreign targets created by redirecting plugins. Only the alpha coverage is retained.
    private RenderTargetSlot uiMask;
    private bool uiMaskValid;

    // Half-res mask that scales the blur down over windows that are fading in or out. It's 1 everywhere else.
    // Windows are written in ascending opacity, so overlapping regions retain the strongest effect.
    private RenderTargetSlot fadeMask;
    private bool underUiFadeValid;
    private ComPtr<ID3D11DeviceContext1> deviceContext1;
    private bool deviceContext1Unavailable;
    private int uiMaskTargetCount;

    // Resolution-matched debug visualization, updated from either the unioned redirected mask or native
    // back-buffer alpha. It is only rendered while the Debug tab requests it.
    private ComPtr<ID3D11PixelShader> pixelShaderUiCoveragePreview;
    private const int UiCoveragePreviewBufferCount = 2;
    private readonly RenderTargetSlot[] uiCoveragePreviews = new RenderTargetSlot[UiCoveragePreviewBufferCount];
    private readonly System.Collections.Generic.List<(RenderTargetSlot Slot, long ReleaseFrame)> retiredPreviews = new();
    private long previewFrame;
    private int uiCoveragePreviewPresentIndex = -1;
    private readonly object previewLock = new();
    private int uiCoveragePreviewReleaseCountdown;
    private int uiCoveragePreviewSourceWidth;
    private int uiCoveragePreviewSourceHeight;
    private bool uiCoveragePreviewValid;
    internal volatile bool DebugUiCoveragePreviewRequested;

    internal bool HasUnderUiCapture => underUiCaptureValid;
    internal bool HasPendingMaintenance
    {
        get
        {
            lock (previewLock)
                return uiCoveragePreviews[0].Texture.Get() != null || retiredPreviews.Count != 0;
        }
    }
    internal bool IsUiCoverageDiagnostic => underUiCaptureValid && underUiCoverageDiagnostic;
    internal nint UnderUiCaptureResource => (nint)underUiCaptureResourceRef.Get();
    internal void SetBlurCoverage(ID3D11ShaderResourceView* coverage) => blurCoverage = coverage;
    // This records that at least one eligible UI target was accumulated. It deliberately does not claim that
    // the GPU mask contains non-zero pixels; proving that would require a readback and stall the render thread.
    internal bool HasCapturedUiTargets => uiMaskValid && uiMaskTargetCount > 0;
    internal bool MatchesUiMaskSize(uint width, uint height)
        => underUiCaptureValid && sharp.Width == width && sharp.Height == height;
    internal int UiMaskTargetCount => uiMaskTargetCount;
    internal UiCoveragePreview DebugUiCoveragePreview
    {
        get
        {
            lock (previewLock)
            {
                var index = uiCoveragePreviewPresentIndex;
                var valid = uiCoveragePreviewValid &&
                    index >= 0 && index < UiCoveragePreviewBufferCount;
                return new UiCoveragePreview(
                    valid ? (nint)uiCoveragePreviews[index].Srv.Get() : 0,
                    (uint)Math.Max(0, uiCoveragePreviewSourceWidth),
                    (uint)Math.Max(0, uiCoveragePreviewSourceHeight),
                    valid);
            }
        }
    }

    // Blur pyramid: progressively halved render targets (1/2, 1/4, 1/8, 1/16, 1/32) used by the low-res Gaussian
    // and Kawase algorithms, plus a separable-blur temp at the working (1/4) resolution. All are render-target +
    // shader-resource so we can render into them and sample them. Downsampling + bilinear upsampling is what
    // removes the box blur's blocky grid on fine detail (text) — and it is far cheaper for large blur.
    private const int PyramidLevels = 5;
    private readonly RenderTargetSlot[] pyramid = new RenderTargetSlot[PyramidLevels];
    private RenderTargetSlot gaussTemp;

    private ComPtr<ID3D11PixelShader> pixelShaderComposeUnderUi;
    private ComPtr<ID3D11PixelShader> pixelShaderFullscreenState;

    // Ping-ponged 1x1 GPU state. Full-screen UI writes recovery progress 0; after it closes the value returns
    // to 1 over the configured duration. This avoids CPU readback and evaluates the 12x12 grid only once/frame.
    private readonly RenderTargetSlot[] fullscreenStates = new RenderTargetSlot[2];
    private int fullscreenStateReadIndex;
    private bool fullscreenStateWasEnabled;
    private long fullscreenStateTimestamp;

    private bool pipelineReady;
    private bool pipelineFailed;

    [StructLayout(LayoutKind.Sequential)]
    private struct BlurConstants
    {
        public float TexelX;      // source pixel size (1/srcWidth)
        public float TexelY;      // source pixel size (1/srcHeight)
        public float Padding0;    // 16-byte cbuffer alignment.
        public float OutputAlpha; // alpha written by passthrough/blur passes
        public float MaskStart;   // compose: UI-alpha where bg blur starts
        public float MaskEnd;     // compose: UI-alpha where bg blur is full
        public float SkipFullscreen;
        public float DirX;        // gaussian axis / kawase offset (x, in UV)
        public float DirY;        // gaussian axis / kawase offset (y, in UV)
        public float Strength;    // kawase spread (1 + strength)
        public float GrainAmount;
        public float GrainScale;
        public float GrainSoft;   // 1 = soft value-noise grain, 0 = sharp per-pixel grain
        public float TintR;
        public float TintG;
        public float TintB;
        public float TintAmount;
        public float DistortAmount;
        public float DistortScale;
        public float FullscreenTest;
        public float Brightness;
        public float Saturation;
        public float Contrast;
        public float UseBlurCoverage;
        public float EffectOpacity;
        public float UiCoverageInRed;
        public float UseFadeMask;
        public float Padding3;
    }

    /// <summary>Overwrite the bound target with its own alpha channel as greyscale (UI-coverage diagnostic).</summary>
    public nint VisualizeBoundAlpha()
    {
        try { return VisualizeBoundAlphaCore(); }
        finally { InvalidateUnderUiCapture(); }
    }

    /// <summary>Flood the bound scene, or the recorded scene target when UI is redirected, with the diagnostic colour.</summary>
    public nint DebugClearBound(bool useSemanticSceneTarget, bool sceneUsesToneAdjust)
    {
        var deviceStruct = Device.Instance();
        if (deviceStruct == null)
            return 0;
        var context = (ID3D11DeviceContext*)deviceStruct->D3D11DeviceContext;
        if (context == null)
            return 0;

        ID3D11RenderTargetView* rtv = null;
        ID3D11Resource* semanticResource = null;
        if (useSemanticSceneTarget)
        {
            // A redirected UI producer may leave its capture texture bound at the marker. DebugClear is a
            // diagnostic for the scene layer, so never clear that foreign target; resolve the game-owned scene
            // target explicitly just like the mask composition path.
            if (!RenderTargetClassifier.TryGetSceneRenderTarget(sceneUsesToneAdjust, out rtv, out semanticResource))
                return 0;
        }
        else
        {
            context->OMGetRenderTargets(1, &rtv, null);
        }
        if (rtv == null)
            return 0;
        try
        {
            var fill = stackalloc float[4] { 0.5f, 0.75f, 0.5f, 1f };
            context->ClearRenderTargetView(rtv, fill);
            return 1;
        }
        finally
        {
            if (semanticResource != null)
                semanticResource->Release();
            rtv->Release();
        }
    }

    /// <summary>
    /// Run one full-screen pass that samples a snapshot of the currently-bound target and writes back to it.
    /// The snapshot supplies both the optional Debug thumbnail and the full-screen coverage diagnostic.
    /// </summary>
    private nint VisualizeBoundAlphaCore()
    {
        var deviceStruct = Device.Instance();
        if (deviceStruct == null)
            return 0;

        var device = (ID3D11Device*)deviceStruct->D3D11Forwarder;
        var context = (ID3D11DeviceContext*)deviceStruct->D3D11DeviceContext;
        if (device == null || context == null)
            return 0;

        if (pipelineFailed)
            return 0;
        if (!pipelineReady && !InitializePipeline(device))
            return 0;

        ID3D11RenderTargetView* rtv = null;
        context->OMGetRenderTargets(1, &rtv, null);
        if (rtv == null)
            return 0;

        ID3D11Resource* res = null;
        try
        {
            rtv->GetResource(&res);
            if (res == null)
                return 0;

            // Safe cast: D3D11 uses single-inheritance COM (one vtable), and this resource is a Texture2D.
            var tex2d = (ID3D11Texture2D*)res;
            if (!scratch.EnsureCopy(device, tex2d))
                return 0;

            // Snapshot the target, then run the pass sampling that snapshot back onto the live target.
            context->CopyResource((ID3D11Resource*)scratch.Texture.Get(), res);
            if (DebugUiCoveragePreviewRequested)
                UpdateDebugUiCoveragePreview(scratch.Srv.Get(), false, scratch.Width, scratch.Height);
            var c = PassConstants(scratch.Width, scratch.Height, 1f);
            CaptureAndRender(context, rtv, scratch.Width, scratch.Height, pixelShaderAlphaViz.Get(), blendOpaque.Get(),
                scratch.Srv.Get(), c);

            return (nint)res;
        }
        finally
        {
            if (res != null)
                res->Release();
            rtv->Release();
        }
    }

    /// <summary>
    /// Pre-UI: capture the sharp scene, generate blur offscreen, and reset only bound-target alpha so the native UI
    /// can accumulate coverage. If another plugin redirects UI, the presented scene RGB remains sharp.
    /// </summary>
    public nint BeginUnderUi(Configuration config, float effectOpacity, bool useSemanticSceneTarget,
        bool sceneUsesToneAdjust, NativeUiCoverageCapture? coverageCapture, WindowFadeRegions? windowFades)
    {
        InvalidateUnderUiCapture();
        underUiEffectOpacity = Math.Clamp(effectOpacity, 0f, 1f);

        var deviceStruct = Device.Instance();
        if (deviceStruct == null)
            return 0;

        var device = (ID3D11Device*)deviceStruct->D3D11Forwarder;
        var context = (ID3D11DeviceContext*)deviceStruct->D3D11DeviceContext;
        if (device == null || context == null)
            return 0;

        if (pipelineFailed)
            return 0;
        if (!pipelineReady && !InitializePipeline(device))
            return 0;

        ID3D11RenderTargetView* rtv = null;
        ID3D11Resource* res = null;
        if (useSemanticSceneTarget)
        {
            // A redirecting UI plugin can leave its capture target bound when the scene marker executes. Use
            // the game-owned semantic scene target in that case instead of treating the current OM target as
            // authoritative. The classifier returns AddRef'd views/resources, released by the common finally.
            if (!RenderTargetClassifier.TryGetSceneRenderTarget(sceneUsesToneAdjust, out rtv, out res))
                return 0;
        }
        else
        {
            context->OMGetRenderTargets(1, &rtv, null);
            if (rtv == null)
                return 0;
        }
        try
        {
            if (res == null)
                rtv->GetResource(&res);
            if (res == null)
                return 0;

            var tex2d = (ID3D11Texture2D*)res;
            var coverageDiagnostic = config.DebugShowUiMask && !config.FullscreenTest;
            underUiCoverageDiagnostic = coverageDiagnostic;
            if (!sharp.EnsureCopy(device, tex2d))
                return 0;
            // Coverage must be available before spending GPU time copying or blurring the scene.
            if (coverageCapture != null && !coverageCapture.BeginFrame(sharp.Width, sharp.Height))
                return 0;
            useSharpAsBlur = !config.BlurEnabled ||
                (config.BlurAlgorithm == BlurAlgorithm.Kawase && Math.Clamp(config.KawaseStrength, 0f, 8f) < 0.5f);
            if (!coverageDiagnostic && !useSharpAsBlur &&
                !blur.Ensure(device, sharp.Width, sharp.Height, sharp.Format))
                return 0;

            // Failure only disables fade masking for this frame; the main blur pipeline remains usable.
            if (!coverageDiagnostic)
                RenderFadeMask(device, context, sharp.Width, sharp.Height, windowFades);

            // Keep a sharp copy for the compose stage.
            context->CopyResource((ID3D11Resource*)sharp.Texture.Get(), res);

            // Generate SceneBlur without changing the presented scene. The old path blurred the bound target
            // in place; a redirected HUD could then leave that full-screen blur visible (Gaolbreak issue #3).
            if (!coverageDiagnostic && !useSharpAsBlur && !BlurPyramid(device, context, blur.Rtv.Get(), tex2d, config))
                return 0;

            // UI coverage still comes from the game's native alpha blending in the scene target. The alpha-only
            // write leaves scene RGB untouched, so a redirected UI cannot expose a pre-written full-screen blur.
            CaptureAndRender(context, rtv, sharp.Width, sharp.Height, pixelShaderZeroAlpha.Get(),
                blendAlphaOnly.Get(), null, PassConstants(sharp.Width, sharp.Height, 0f));

            // Keep the exact scene resource alive through compose/resizes; a raw address alone can be reused.
            res->AddRef();
            underUiCaptureResourceRef.Attach(res);
            rtv->AddRef();
            underUiCaptureRtvRef.Attach(rtv);
            underUiCaptureValid = true;
            return (nint)res;
        }
        finally
        {
            if (res != null)
                res->Release();
            rtv->Release();
        }
    }

    /// <summary>
    /// Post-UI: the bound target holds native UI over the unchanged sharp scene. Its alpha supplies native UI
    /// coverage. Compose adds only the desired sharp-to-blur background delta beneath actual UI pixels.
    /// </summary>
    public nint ComposeUnderUi(Configuration config)
    {
        if (!underUiCaptureValid)
            return 0;

        try
        {
            return ComposeUnderUiCore(config, maskOnly: false);
        }
        finally
        {
            InvalidateUnderUiCapture();
        }
    }

    /// <summary>
    /// Starts the independent native-UI coverage mask for the current scene capture. The mask is deliberately
    /// separate from the scene alpha channel so a redirected UI target cannot make the whole scene look covered.
    /// </summary>
    internal bool BeginUiMaskCapture()
    {
        uiMaskTargetCount = 0;
        uiMaskValid = false;
        return underUiCaptureValid;
    }

    internal void MaintainDebugUiCoveragePreview(bool effectEnabled)
    {
        lock (previewLock)
        {
            previewFrame++;
            for (var i = retiredPreviews.Count - 1; i >= 0; i--)
            {
                if (retiredPreviews[i].ReleaseFrame > previewFrame) continue;
                var slot = retiredPreviews[i].Slot;
                slot.Dispose();
                retiredPreviews.RemoveAt(i);
            }
            if (effectEnabled && DebugUiCoveragePreviewRequested)
                uiCoveragePreviewReleaseCountdown = 2;
            else if (uiCoveragePreviews[0].Texture.Get() != null && uiCoveragePreviewReleaseCountdown-- <= 0)
                RetireDebugUiCoveragePreview();
        }
    }

    /// <summary>
    /// Accumulates alpha from one completed native-UI render target. The caller passes a resource obtained from
    /// an actual SetTarget command, never a guessed address. MAX blending unions multiple BG/FG-like targets.
    /// </summary>
    internal bool AccumulateUiMask(ID3D11Resource* source, ID3D11ShaderResourceView* sourceSrv)
    {
        if (!underUiCaptureValid || source == null)
            return false;

        var deviceStruct = Device.Instance();
        if (deviceStruct == null)
            return false;
        var device = (ID3D11Device*)deviceStruct->D3D11Forwarder;
        var context = (ID3D11DeviceContext*)deviceStruct->D3D11DeviceContext;
        if (device == null || context == null || pipelineFailed || !pipelineReady)
            return false;

        if (!uiMaskValid)
        {
            var width = DebugUiCoveragePreviewRequested ? sharp.Width : Math.Max(1u, (sharp.Width + 1) / 2);
            var height = DebugUiCoveragePreviewRequested ? sharp.Height : Math.Max(1u, (sharp.Height + 1) / 2);
            if (!uiMask.Ensure(device, width, height, DXGI_FORMAT.DXGI_FORMAT_R8_UNORM)) return false;
            var clear = stackalloc float[4] { 0f, 0f, 0f, 0f };
            context->ClearRenderTargetView(uiMask.Rtv.Get(), clear);
            uiMaskValid = true;
        }

        using var temporarySrv = default(ComPtr<ID3D11ShaderResourceView>);
        var srv = sourceSrv;
        if (srv == null)
        {
            if (device->CreateShaderResourceView(source, null, temporarySrv.GetAddressOf()).FAILED)
                return false;
            srv = temporarySrv.Get();
        }

        CaptureAndRender(context, uiMask.Rtv.Get(), uiMask.Width, uiMask.Height,
            pixelShaderExtractUiMask.Get(), blendMaskMax.Get(), srv,
            PassConstants(sharp.Width, sharp.Height, 0f));
        uiMaskTargetCount++;
        return true;
    }

    /// <summary>Clears the debug preview when the current frame has no usable UI coverage.</summary>
    internal void ClearDebugUiCoveragePreview()
    {
        lock (previewLock)
            uiCoveragePreviewValid = false;
    }

    private void UpdateDebugUiCoveragePreview(ID3D11ShaderResourceView* source, bool redChannel,
        uint sourceWidth, uint sourceHeight)
    {
        var deviceStruct = Device.Instance();
        if (source == null || sourceWidth == 0 || sourceHeight == 0 || deviceStruct == null)
        {
            ClearDebugUiCoveragePreview();
            return;
        }
        var device = (ID3D11Device*)deviceStruct->D3D11Forwarder;
        var context = (ID3D11DeviceContext*)deviceStruct->D3D11DeviceContext;
        if (device == null || context == null ||
            !EnsureDebugUiCoveragePreview(device, sourceWidth, sourceHeight))
        {
            ClearDebugUiCoveragePreview();
            return;
        }

        int presentIndex;
        lock (previewLock)
            presentIndex = uiCoveragePreviewPresentIndex;
        var writeIndex = presentIndex == 0 ? 1 : 0;
        var constants = PassConstants(sourceWidth, sourceHeight, 1f);
        constants.UiCoverageInRed = redChannel ? 1f : 0f;
        CaptureAndRender(context, uiCoveragePreviews[writeIndex].Rtv.Get(),
            uiCoveragePreviews[writeIndex].Width, uiCoveragePreviews[writeIndex].Height,
            pixelShaderUiCoveragePreview.Get(), blendWriteAll.Get(), source, constants);
        lock (previewLock)
        {
            uiCoveragePreviewSourceWidth = (int)Math.Min(uiCoveragePreviews[writeIndex].Width, int.MaxValue);
            uiCoveragePreviewSourceHeight = (int)Math.Min(uiCoveragePreviews[writeIndex].Height, int.MaxValue);
            uiCoveragePreviewPresentIndex = writeIndex;
            uiCoveragePreviewValid = true;
        }
    }

    private bool EnsureDebugUiCoveragePreview(ID3D11Device* device, uint width, uint height)
    {
        lock (previewLock)
        {
            if (uiCoveragePreviews[0].Matches(width, height, DXGI_FORMAT.DXGI_FORMAT_R8G8B8A8_UNORM) &&
                uiCoveragePreviews[1].Matches(width, height, DXGI_FORMAT.DXGI_FORMAT_R8G8B8A8_UNORM))
                return true;

            RetireDebugUiCoveragePreview();
            for (var i = 0; i < UiCoveragePreviewBufferCount; i++)
            {
                if (uiCoveragePreviews[i].Ensure(device, width, height, DXGI_FORMAT.DXGI_FORMAT_R8G8B8A8_UNORM))
                    continue;
                RetireDebugUiCoveragePreview();
                return false;
            }
            uiCoveragePreviewReleaseCountdown = 2;
            return true;
        }
    }

    private void RetireDebugUiCoveragePreview()
    {
        lock (previewLock)
        {
            uiCoveragePreviewValid = false;
            uiCoveragePreviewPresentIndex = -1;
            uiCoveragePreviewSourceWidth = 0;
            uiCoveragePreviewSourceHeight = 0;
            for (var i = 0; i < UiCoveragePreviewBufferCount; i++)
            {
                if (uiCoveragePreviews[i].Texture.Get() != null)
                    retiredPreviews.Add((uiCoveragePreviews[i], previewFrame + 2));
                uiCoveragePreviews[i] = default; // Transfer ownership to the retirement queue.
            }
        }
    }

    private void ReleaseDebugUiCoveragePreview()
    {
        lock (previewLock)
        {
            RetireDebugUiCoveragePreview();
            foreach (var retired in retiredPreviews)
            {
                var slot = retired.Slot;
                slot.Dispose();
            }
            retiredPreviews.Clear();
        }
    }

    /// <summary>Compose the mask-captured UI over the semantic scene target, even when the current target is foreign.</summary>
    internal nint ComposeUnderUiFromMask(Configuration config)
    {
        if (!underUiCaptureValid || !HasCapturedUiTargets)
            return 0;

        var sceneRtv = underUiCaptureRtvRef.Get();
        try
        {
            if (sceneRtv == null)
                return 0;
            return ComposeUnderUiCore(config, maskOnly: true);
        }
        finally
        {
            InvalidateUnderUiCapture();
        }
    }

    /// <summary>Shows the captured foreign UI alpha on the semantic scene target for diagnostics.</summary>
    internal nint VisualizeUiMaskOnScene()
    {
        if (!underUiCaptureValid || !HasCapturedUiTargets)
            return 0;

        var deviceStruct = Device.Instance();
        if (deviceStruct == null)
            return 0;
        var device = (ID3D11Device*)deviceStruct->D3D11Forwarder;
        var context = (ID3D11DeviceContext*)deviceStruct->D3D11DeviceContext;
        if (device == null || context == null)
            return 0;

        var sceneRtv = underUiCaptureRtvRef.Get();
        try
        {
            if (sceneRtv == null)
                return 0;
            var constants = PassConstants(uiMask.Width, uiMask.Height, 1f);
            constants.UiCoverageInRed = 1f;
            if (DebugUiCoveragePreviewRequested)
                UpdateDebugUiCoveragePreview(uiMask.Srv.Get(), true, sharp.Width, sharp.Height);
            CaptureAndRender(context, sceneRtv, sharp.Width, sharp.Height,
                pixelShaderAlphaViz.Get(), blendOpaque.Get(), uiMask.Srv.Get(), constants);
            return UnderUiCaptureResource;
        }
        finally
        {
            InvalidateUnderUiCapture();
        }
    }

    private nint ComposeUnderUiCore(Configuration config, bool maskOnly)
    {
        var useBlurCoverage = blurCoverage != null;
        var useFadeMask = underUiFadeValid;
        var effectOpacity = underUiEffectOpacity;

        var deviceStruct = Device.Instance();
        if (deviceStruct == null)
            return 0;

        var device = (ID3D11Device*)deviceStruct->D3D11Forwarder;
        var context = (ID3D11DeviceContext*)deviceStruct->D3D11DeviceContext;
        if (device == null || context == null)
            return 0;

        if (pipelineFailed || !pipelineReady)
            return 0;
        if (sharp.Texture.Get() == null || (!useSharpAsBlur && blur.Texture.Get() == null))
            return 0;

        ID3D11RenderTargetView* rtv = maskOnly ? underUiCaptureRtvRef.Get() : null;
        var ownsRtv = !maskOnly;
        if (ownsRtv)
            context->OMGetRenderTargets(1, &rtv, null);
        if (rtv == null)
            return 0;

        ID3D11Resource* res = null;
        try
        {
            rtv->GetResource(&res);
            if (res == null)
                return 0;

            // Only compose if this is the SAME back buffer we captured pre-UI; otherwise we'd blend mismatched
            // frames and ghost. Consume the capture either way so a stale one can't be reused next frame.
            if ((nint)res != UnderUiCaptureResource)
                return 0;

            var color = sharp.Srv.Get();
            var coverage = uiMask.Srv.Get();
            if (!maskOnly)
            {
                if (!scratch.EnsureCopy(device, (ID3D11Texture2D*)res)) return 0;
                context->CopyResource((ID3D11Resource*)scratch.Texture.Get(), res);
                color = coverage = scratch.Srv.Get();
            }
            if (DebugUiCoveragePreviewRequested)
                UpdateDebugUiCoveragePreview(coverage, maskOnly, sharp.Width, sharp.Height);
            var fullscreenStateSrv = UpdateFullscreenState(device, context, config, coverage, maskOnly);
            var constants = ComposeConstants(config, sharp.Width, sharp.Height, useBlurCoverage,
                fullscreenStateSrv != null, effectOpacity);
            constants.UiCoverageInRed = maskOnly ? 1f : 0f;
            constants.UseFadeMask = useFadeMask ? 1f : 0f;
            CaptureAndRender(context, rtv, sharp.Width, sharp.Height, pixelShaderComposeUnderUi.Get(),
                blendOpaque.Get(), color, constants,
                sharp.Srv.Get(), useSharpAsBlur ? sharp.Srv.Get() : blur.Srv.Get(),
                blurCoverage, fullscreenStateSrv, maskOnly ? coverage : null,
                useFadeMask ? fadeMask.Srv.Get() : null);

            return (nint)res;
        }
        finally
        {
            if (res != null)
                res->Release();
            if (ownsRtv)
                rtv->Release();
        }
    }

    /// <summary>Consume this frame's scene and coverage views so a later compose cannot reuse stale input.</summary>
    public void InvalidateUnderUiCapture()
    {
        underUiCaptureValid = false;
        underUiCoverageDiagnostic = false;
        underUiEffectOpacity = 1f;
        underUiFadeValid = false;
        blurCoverage = null;
        uiMaskValid = false;
        uiMaskTargetCount = 0;
        underUiCaptureResourceRef.Dispose();
        underUiCaptureRtvRef.Dispose();
    }

    private void RenderFadeMask(ID3D11Device* device, ID3D11DeviceContext* context,
        uint fullWidth, uint fullHeight, WindowFadeRegions? windowFades)
    {
        underUiFadeValid = false;
        if (windowFades == null || fullWidth == 0 || fullHeight == 0)
            return;

        var maskWidth = Math.Max(1u, (fullWidth + 1) / 2);
        var maskHeight = Math.Max(1u, (fullHeight + 1) / 2);
        if (!fadeMask.Ensure(device, maskWidth, maskHeight, DXGI_FORMAT.DXGI_FORMAT_R8_UNORM))
            return;
        if (!EnsureDeviceContext1(context))
            return;

        // R8 only consumes the first component. Clear last frame's rectangles back to full blur first.
        var one = stackalloc float[4] { 1f, 0f, 0f, 0f };
        context->ClearRenderTargetView(fadeMask.Rtv.Get(), one);

        var scaleX = maskWidth / (float)fullWidth;
        var scaleY = maskHeight / (float)fullHeight;
        var value = stackalloc float[4] { 1f, 0f, 0f, 0f };
        RECT rect;
        var wroteAny = false;
        foreach (var region in windowFades.Entries)
        {
            var r = region.Rect;
            var left = Math.Clamp((int)MathF.Floor(r.X * scaleX), 0, (int)maskWidth);
            var top = Math.Clamp((int)MathF.Floor(r.Y * scaleY), 0, (int)maskHeight);
            var right = Math.Clamp((int)MathF.Ceiling(r.Z * scaleX), 0, (int)maskWidth);
            var bottom = Math.Clamp((int)MathF.Ceiling(r.W * scaleY), 0, (int)maskHeight);
            if (left >= right || top >= bottom)
                continue;

            rect = new RECT(left, top, right, bottom);
            value[0] = region.Alpha / 255f;
            deviceContext1.Get()->ClearView((ID3D11View*)fadeMask.Rtv.Get(), value, &rect, 1);
            wroteAny |= region.Alpha < byte.MaxValue;
        }
        underUiFadeValid = wroteAny;
    }

    // ClearView (used to draw the fade mask rectangles) needs ID3D11DeviceContext1.
    private bool EnsureDeviceContext1(ID3D11DeviceContext* context)
    {
        if (deviceContext1.Get() == null && !deviceContext1Unavailable)
        {
            fixed (Guid* iid = &IID.IID_ID3D11DeviceContext1)
            {
                if (context->QueryInterface(iid, (void**)deviceContext1.GetAddressOf()).FAILED)
                {
                    deviceContext1Unavailable = true;
                    Plugin.Log.Warning("ID3D11DeviceContext1 is unavailable; fade masking is disabled.");
                }
            }
        }
        return deviceContext1.Get() != null;
    }

    private void CaptureAndRender(ID3D11DeviceContext* context, ID3D11RenderTargetView* rtv,
        uint targetWidth, uint targetHeight, ID3D11PixelShader* ps, ID3D11BlendState* blend,
        ID3D11ShaderResourceView* srv0, in BlurConstants constants,
        ID3D11ShaderResourceView* srv1 = null, ID3D11ShaderResourceView* srv2 = null,
        ID3D11ShaderResourceView* srv3 = null, ID3D11ShaderResourceView* srv4 = null,
        ID3D11ShaderResourceView* srv5 = null, ID3D11ShaderResourceView* srv6 = null)
    {
        var srvCount = srv6 != null ? 7 : srv5 != null ? 6 : srv4 != null ? 5 : srv3 != null ? 4 : srv2 != null ? 3 : srv1 != null ? 2 : 1;

        // --- Capture the pipeline state we are about to clobber (each Get* AddRefs; released after restore). ---
        var oldRtvs = stackalloc ID3D11RenderTargetView*[8];
        ID3D11DepthStencilView* oldDsv = null;
        context->OMGetRenderTargets(8, oldRtvs, &oldDsv);

        var oldViewports = stackalloc D3D11_VIEWPORT[16];
        uint oldViewportCount = 16;
        context->RSGetViewports(&oldViewportCount, oldViewports);

        ID3D11RasterizerState* oldRaster = null;
        context->RSGetState(&oldRaster);

        ID3D11BlendState* oldBlend = null;
        var oldBlendFactor = stackalloc float[4];
        uint oldSampleMask = 0;
        context->OMGetBlendState(&oldBlend, oldBlendFactor, &oldSampleMask);

        ID3D11DepthStencilState* oldDepth = null;
        uint oldStencilRef = 0;
        context->OMGetDepthStencilState(&oldDepth, &oldStencilRef);

        ID3D11InputLayout* oldInputLayout = null;
        context->IAGetInputLayout(&oldInputLayout);

        D3D_PRIMITIVE_TOPOLOGY oldTopology;
        context->IAGetPrimitiveTopology(&oldTopology);

        ID3D11VertexShader* oldVs = null;
        context->VSGetShader(&oldVs, null, null);

        ID3D11PixelShader* oldPs = null;
        context->PSGetShader(&oldPs, null, null);

        // A geometry shader left bound by the game would run our fullscreen-triangle VS output through it,
        // corrupting or suppressing the blur draw. Same for the tessellation (hull/domain) stages: if they are
        // left bound while we draw a non-patch topology, the draw is invalid and can be silently dropped.
        // Capture all three so we can null them for the pass and restore afterwards.
        ID3D11GeometryShader* oldGs = null;
        context->GSGetShader(&oldGs, null, null);

        ID3D11HullShader* oldHs = null;
        context->HSGetShader(&oldHs, null, null);

        ID3D11DomainShader* oldDs = null;
        context->DSGetShader(&oldDs, null, null);

        var oldSrvs = stackalloc ID3D11ShaderResourceView*[7];
        context->PSGetShaderResources(0, (uint)srvCount, oldSrvs);

        ID3D11SamplerState* oldSampler = null;
        context->PSGetSamplers(0, 1, &oldSampler);

        ID3D11Buffer* oldCb = null;
        context->PSGetConstantBuffers(0, 1, &oldCb);

        // Restore scratch buffers must be allocated outside the finally block (stackalloc is disallowed there).
        var restoreSamplers = stackalloc ID3D11SamplerState*[1];
        var restoreCbs = stackalloc ID3D11Buffer*[1];

        try
        {
            UploadConstants(context, constants);

            var rtvs = stackalloc ID3D11RenderTargetView*[1];
            rtvs[0] = rtv;
            context->OMSetRenderTargets(1, rtvs, null);

            var vp = new D3D11_VIEWPORT
            {
                TopLeftX = 0,
                TopLeftY = 0,
                Width = targetWidth,
                Height = targetHeight,
                MinDepth = 0,
                MaxDepth = 1,
            };
            context->RSSetViewports(1, &vp);
            context->RSSetState(rasterizer);

            context->OMSetBlendState(blend, null, 0xffffffff);
            context->OMSetDepthStencilState(depthDisabled, 0);

            context->IASetInputLayout(null);
            context->IASetPrimitiveTopology(D3D_PRIMITIVE_TOPOLOGY.D3D_PRIMITIVE_TOPOLOGY_TRIANGLELIST);

            context->VSSetShader(vertexShader, null, 0);
            context->PSSetShader(ps, null, 0);
            context->GSSetShader(null, null, 0);
            context->HSSetShader(null, null, 0);
            context->DSSetShader(null, null, 0);

            var srvs = stackalloc ID3D11ShaderResourceView*[7];
            srvs[0] = srv0;
            srvs[1] = srv1;
            srvs[2] = srv2;
            srvs[3] = srv3;
            srvs[4] = srv4;
            srvs[5] = srv5;
            srvs[6] = srv6;
            context->PSSetShaderResources(0, (uint)srvCount, srvs);

            var samplers = stackalloc ID3D11SamplerState*[1];
            samplers[0] = sampler.Get();
            context->PSSetSamplers(0, 1, samplers);

            var cbs = stackalloc ID3D11Buffer*[1];
            cbs[0] = constantBuffer.Get();
            context->PSSetConstantBuffers(0, 1, cbs);

            context->Draw(3, 0);
        }
        finally
        {
            // --- Restore + release captured references. ---
            context->OMSetRenderTargets(8, oldRtvs, oldDsv);
            context->RSSetViewports(oldViewportCount, oldViewports);
            context->RSSetState(oldRaster);
            context->OMSetBlendState(oldBlend, oldBlendFactor, oldSampleMask);
            context->OMSetDepthStencilState(oldDepth, oldStencilRef);
            context->IASetInputLayout(oldInputLayout);
            context->IASetPrimitiveTopology(oldTopology);
            context->VSSetShader(oldVs, null, 0);
            context->PSSetShader(oldPs, null, 0);
            context->GSSetShader(oldGs, null, 0);
            context->HSSetShader(oldHs, null, 0);
            context->DSSetShader(oldDs, null, 0);

            context->PSSetShaderResources(0, (uint)srvCount, oldSrvs);

            restoreSamplers[0] = oldSampler;
            context->PSSetSamplers(0, 1, restoreSamplers);

            restoreCbs[0] = oldCb;
            context->PSSetConstantBuffers(0, 1, restoreCbs);

            for (var i = 0; i < 8; i++)
                if (oldRtvs[i] != null)
                    oldRtvs[i]->Release();
            if (oldDsv != null) oldDsv->Release();
            if (oldRaster != null) oldRaster->Release();
            if (oldBlend != null) oldBlend->Release();
            if (oldDepth != null) oldDepth->Release();
            if (oldInputLayout != null) oldInputLayout->Release();
            if (oldVs != null) oldVs->Release();
            if (oldPs != null) oldPs->Release();
            if (oldGs != null) oldGs->Release();
            if (oldHs != null) oldHs->Release();
            if (oldDs != null) oldDs->Release();
            for (var i = 0; i < srvCount; i++)
                if (oldSrvs[i] != null)
                    oldSrvs[i]->Release();
            if (oldSampler != null) oldSampler->Release();
            if (oldCb != null) oldCb->Release();
        }
    }

    private void UploadConstants(ID3D11DeviceContext* context, in BlurConstants constants)
    {
        fixed (BlurConstants* p = &constants)
            context->UpdateSubresource((ID3D11Resource*)constantBuffer.Get(), 0, null, p, 0, 0);
    }

    private ID3D11ShaderResourceView* UpdateFullscreenState(
        ID3D11Device* device, ID3D11DeviceContext* context, Configuration config,
        ID3D11ShaderResourceView* coverage, bool coverageInRed)
    {
        if (!config.SkipFullscreenUi)
        {
            fullscreenStateWasEnabled = false;
            fullscreenStateTimestamp = 0;
            return null;
        }

        var created = fullscreenStates[0].Texture.Get() == null || fullscreenStates[1].Texture.Get() == null;
        for (var i = 0; i < 2; i++)
        {
            if (!fullscreenStates[i].Ensure(device, 1, 1, DXGI_FORMAT.DXGI_FORMAT_R32_FLOAT))
                return null;
        }

        if (created || !fullscreenStateWasEnabled)
        {
            var fullyRecovered = stackalloc float[4] { 1f, 0f, 0f, 0f };
            context->ClearRenderTargetView(fullscreenStates[0].Rtv.Get(), fullyRecovered);
            context->ClearRenderTargetView(fullscreenStates[1].Rtv.Get(), fullyRecovered);
            fullscreenStateReadIndex = 0;
            fullscreenStateTimestamp = Stopwatch.GetTimestamp();
            fullscreenStateWasEnabled = true;
        }

        var now = Stopwatch.GetTimestamp();
        var elapsed = fullscreenStateTimestamp == 0
            ? 0.0
            : (now - fullscreenStateTimestamp) / (double)Stopwatch.Frequency;
        fullscreenStateTimestamp = now;

        var duration = Math.Clamp(config.UiRecoveryFadeDuration, 0f, 2f);
        var recoveryStep = duration <= 0f ? 1f : Math.Clamp((float)(elapsed / duration), 0f, 1f);
        var writeIndex = 1 - fullscreenStateReadIndex;
        var constants = PassConstants(sharp.Width, sharp.Height, recoveryStep);
        constants.UiCoverageInRed = coverageInRed ? 1f : 0f;
        CaptureAndRender(context, fullscreenStates[writeIndex].Rtv.Get(), 1, 1,
            pixelShaderFullscreenState.Get(), blendOpaque.Get(),
            coverage, constants, fullscreenStates[fullscreenStateReadIndex].Srv.Get());
        fullscreenStateReadIndex = writeIndex;
        return fullscreenStates[fullscreenStateReadIndex].Srv.Get();
    }

    /// <summary>Constants for the final compose pass (mask thresholds, full-screen skip, glass material).</summary>
    private BlurConstants ComposeConstants(Configuration config, uint width, uint height,
        bool useBlurCoverage, bool useFullscreenState, float effectOpacity)
    {
        var start = Math.Clamp(Math.Min(config.MaskAlphaStart, config.MaskAlphaEnd), 0f, 1f);
        var end = Math.Clamp(Math.Max(config.MaskAlphaStart, config.MaskAlphaEnd), 0f, 1f);
        return new BlurConstants
        {
            TexelX = width > 0 ? 1f / width : 0f,
            TexelY = height > 0 ? 1f / height : 0f,
            OutputAlpha = 1f,
            MaskStart = start,
            MaskEnd = end,
            SkipFullscreen = useFullscreenState ? 1f : 0f,
            GrainAmount = config.GrainEnabled ? Math.Clamp(config.GrainAmount, 0f, 1f) : 0f,
            GrainScale = Math.Max(config.GrainScale, 1f),
            GrainSoft = config.GrainSoft ? 1f : 0f,
            TintR = config.TintColor.X,
            TintG = config.TintColor.Y,
            TintB = config.TintColor.Z,
            TintAmount = config.TintEnabled ? Math.Clamp(config.TintAmount, 0f, 1f) : 0f,
            DistortAmount = config.DistortEnabled ? Math.Max(config.DistortAmount, 0f) : 0f,
            DistortScale = Math.Max(config.DistortScale, 0.1f),
            FullscreenTest = config.FullscreenTest ? 1f : 0f,
            Brightness = config.AdjustEnabled ? config.Brightness : 1f,
            Saturation = config.AdjustEnabled ? config.Saturation : 1f,
            Contrast = config.AdjustEnabled ? config.Contrast : 1f,
            UseBlurCoverage = useBlurCoverage ? 1f : 0f,
            EffectOpacity = Math.Clamp(effectOpacity, 0f, 1f),
        };
    }

    /// <summary>Constants for a pass sampling a source of the given pixel size, writing the given alpha.</summary>
    private static BlurConstants PassConstants(uint srcWidth, uint srcHeight, float outputAlpha)
        => new()
        {
            TexelX = srcWidth > 0 ? 1f / srcWidth : 0f,
            TexelY = srcHeight > 0 ? 1f / srcHeight : 0f,
            OutputAlpha = outputAlpha,
            EffectOpacity = 1f,
        };

    // Produce the blurred scene into an Acrylic-owned render target via a downsample/upsample pyramid (Gaussian or
    // Kawase). Returns false on failure (caller aborts the frame's capture).
    private bool BlurPyramid(ID3D11Device* device, ID3D11DeviceContext* context,
        ID3D11RenderTargetView* boundRtv, ID3D11Texture2D* boundTex, Configuration config)
    {
        D3D11_TEXTURE2D_DESC desc;
        boundTex->GetDesc(&desc);
        uint fullW = desc.Width, fullH = desc.Height;

        var gaussian = config.BlurAlgorithm == BlurAlgorithm.Gaussian;
        var radius = Math.Clamp(gaussian ? config.GaussianStrength : config.KawaseStrength, 0f, 8f);

        int levels;
        float strength;   // Kawase per-pass offset (down/up). 0 for Gaussian (its blur is the separable pass).
        float gaussScale; // Gaussian kernel scale. 0 for Kawase (no separable pass).
        if (gaussian)
        {
            // Gaussian: the Downsample slider is the working resolution (it softens even at 0 strength) and the
            // strength is the kernel size. Two independent axes; the down/up passes just resample (offset 0).
            levels = Math.Clamp(config.DownsampleLevels, 0, PyramidLevels);
            strength = 0f;
            gaussScale = radius * 0.25f;
        }
        else
        {
            // Kawase: a single strength controls everything (its blur IS the down/up pyramid — no separate
            // resolution knob). Map the strength smoothly to a pyramid depth + per-pass offset so there is no
            // jump when a level is added, and strength 0 = no blur (pass the sharp scene through).
            var octave = radius / 2f;
            var fullOct = (int)Math.Floor(octave);
            levels = Math.Clamp(1 + fullOct, 1, PyramidLevels);
            strength = levels < PyramidLevels ? octave - fullOct : Math.Clamp(octave - (PyramidLevels - 1), 0f, 4f);
            gaussScale = 0f;
        }

        // Downsample = Full: blur at full resolution. Use a separable Gaussian (Kawase is a multi-resolution
        // kernel, so at a single full-res level the Gaussian is the natural full-res blur for both algorithms).
        if (levels == 0)
        {
            if (!gaussTemp.Ensure(device, fullW, fullH, desc.Format))
                return false;

            var ch = PassConstants(fullW, fullH, 1f);
            ch.DirX = (fullW > 0 ? 1f / fullW : 0f) * gaussScale;
            ch.DirY = 0f;
            CaptureAndRender(context, gaussTemp.Rtv.Get(), fullW, fullH, pixelShaderGaussian.Get(),
                blendOpaque.Get(), sharp.Srv.Get(), ch);

            var cv = PassConstants(fullW, fullH, 0f);
            cv.DirX = 0f;
            cv.DirY = (fullH > 0 ? 1f / fullH : 0f) * gaussScale;
            CaptureAndRender(context, boundRtv, fullW, fullH, pixelShaderGaussian.Get(),
                blendWriteAll.Get(), gaussTemp.Srv.Get(), cv);
            return true;
        }

        if (!EnsurePyramid(device, fullW, fullH, desc.Format, levels))
            return false;
        var bottom = levels - 1;
        if (gaussian && !gaussTemp.Ensure(device, pyramid[bottom].Width, pyramid[bottom].Height, desc.Format))
            return false;

        // Downsample chain: sharp scene (full) -> pyr[0] (1/2) -> ... -> pyr[levels-1].
        var srcSrv = sharp.Srv.Get();
        uint srcW = fullW, srcH = fullH;
        for (var i = 0; i < levels; i++)
        {
            var c = PassConstants(srcW, srcH, 1f);
            c.Strength = strength;
            CaptureAndRender(context, pyramid[i].Rtv.Get(), pyramid[i].Width, pyramid[i].Height, pixelShaderDownsample.Get(),
                blendOpaque.Get(), srcSrv, c);
            srcSrv = pyramid[i].Srv.Get();
            srcW = pyramid[i].Width;
            srcH = pyramid[i].Height;
        }

        if (gaussian)
        {
            var scale = gaussScale;
            // Horizontal: pyr[bottom] -> gaussTemp.
            var ch = PassConstants(pyramid[bottom].Width, pyramid[bottom].Height, 1f);
            ch.DirX = (pyramid[bottom].Width > 0 ? 1f / pyramid[bottom].Width : 0f) * scale;
            ch.DirY = 0f;
            CaptureAndRender(context, gaussTemp.Rtv.Get(), gaussTemp.Width, gaussTemp.Height, pixelShaderGaussian.Get(),
                blendOpaque.Get(), pyramid[bottom].Srv.Get(), ch);
            // Vertical: gaussTemp -> pyr[bottom].
            var cv = PassConstants(gaussTemp.Width, gaussTemp.Height, 1f);
            cv.DirX = 0f;
            cv.DirY = (gaussTemp.Height > 0 ? 1f / gaussTemp.Height : 0f) * scale;
            CaptureAndRender(context, pyramid[bottom].Rtv.Get(), pyramid[bottom].Width, pyramid[bottom].Height, pixelShaderGaussian.Get(),
                blendOpaque.Get(), gaussTemp.Srv.Get(), cv);
        }

        // Upsample chain: pyr[bottom] -> ... -> pyr[0], then pyr[0] -> offscreen SceneBlur.
        for (var i = bottom; i >= 1; i--)
        {
            var c = PassConstants(pyramid[i].Width, pyramid[i].Height, 1f);
            c.Strength = strength;
            CaptureAndRender(context, pyramid[i - 1].Rtv.Get(), pyramid[i - 1].Width, pyramid[i - 1].Height, pixelShaderUpsample.Get(),
                blendOpaque.Get(), pyramid[i].Srv.Get(), c);
        }

        var cf = PassConstants(pyramid[0].Width, pyramid[0].Height, 0f);
        cf.Strength = strength;
        CaptureAndRender(context, boundRtv, fullW, fullH, pixelShaderUpsample.Get(), blendWriteAll.Get(),
            pyramid[0].Srv.Get(), cf);
        return true;
    }

    private bool EnsurePyramid(ID3D11Device* device, uint fullW, uint fullH, DXGI_FORMAT format, int levels)
    {
        for (var i = 0; i < levels; i++)
        {
            if (!pyramid[i].Ensure(device, Math.Max(1u, fullW >> (i + 1)),
                    Math.Max(1u, fullH >> (i + 1)), format))
                return false;
        }
        return true;
    }

    private struct RenderTargetSlot : IDisposable
    {
        internal ComPtr<ID3D11Texture2D> Texture;
        internal ComPtr<ID3D11RenderTargetView> Rtv;
        internal ComPtr<ID3D11ShaderResourceView> Srv;
        internal uint Width;
        internal uint Height;
        internal DXGI_FORMAT Format;
        private D3D11_TEXTURE2D_DESC description;

        internal readonly bool Matches(uint width, uint height, DXGI_FORMAT format, bool renderTarget = true)
            => Texture.Get() != null && Srv.Get() != null && (!renderTarget || Rtv.Get() != null) &&
                Width == width && Height == height && Format == format;

        internal bool EnsureCopy(ID3D11Device* device, ID3D11Texture2D* target)
        {
            D3D11_TEXTURE2D_DESC desc;
            target->GetDesc(&desc);
            desc.Usage = D3D11_USAGE.D3D11_USAGE_DEFAULT;
            desc.BindFlags = (uint)D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE;
            desc.CPUAccessFlags = desc.MiscFlags = 0;
            return Ensure(device, desc, renderTarget: false);
        }

        internal bool Ensure(ID3D11Device* device, uint width, uint height, DXGI_FORMAT format,
            bool renderTarget = true)
        {
            var desc = new D3D11_TEXTURE2D_DESC
            {
                Width = width, Height = height, MipLevels = 1, ArraySize = 1, Format = format,
                SampleDesc = new DXGI_SAMPLE_DESC { Count = 1 },
                Usage = D3D11_USAGE.D3D11_USAGE_DEFAULT,
                BindFlags = (uint)D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE |
                    (renderTarget ? (uint)D3D11_BIND_FLAG.D3D11_BIND_RENDER_TARGET : 0u),
            };
            return Ensure(device, desc, renderTarget);
        }

        private bool Ensure(ID3D11Device* device, D3D11_TEXTURE2D_DESC desc, bool renderTarget)
        {
            if (Matches(desc.Width, desc.Height, desc.Format, renderTarget) &&
                description.MipLevels == desc.MipLevels && description.ArraySize == desc.ArraySize &&
                description.SampleDesc.Count == desc.SampleDesc.Count &&
                description.SampleDesc.Quality == desc.SampleDesc.Quality)
                return true;
            Dispose();
            using var texture = default(ComPtr<ID3D11Texture2D>);
            using var srv = default(ComPtr<ID3D11ShaderResourceView>);
            using var rtv = default(ComPtr<ID3D11RenderTargetView>);
            if (device->CreateTexture2D(&desc, null, texture.GetAddressOf()).FAILED ||
                device->CreateShaderResourceView((ID3D11Resource*)texture.Get(), null, srv.GetAddressOf()).FAILED ||
                (renderTarget && device->CreateRenderTargetView((ID3D11Resource*)texture.Get(), null, rtv.GetAddressOf()).FAILED))
                return false;
            texture.Swap(ref Texture);
            srv.Swap(ref Srv);
            rtv.Swap(ref Rtv);
            Width = desc.Width; Height = desc.Height; Format = desc.Format;
            description = desc;
            return true;
        }

        public void Dispose()
        {
            Srv.Dispose(); Rtv.Dispose(); Texture.Dispose();
            Width = Height = 0;
            Format = default;
        }
    }

    private bool InitializePipeline(ID3D11Device* device)
    {
        try
        {
            using (var vsBlob = CompileShader(ShaderSource, "VsMain\0"u8, "vs_5_0\0"u8))
            using (var psZeroAlpha = CompileShader(ShaderSource, "PsZeroAlpha\0"u8, "ps_5_0\0"u8))
            using (var psAlphaViz = CompileShader(ShaderSource, "PsAlphaViz\0"u8, "ps_5_0\0"u8))
            using (var psCompose = CompileShader(ShaderSource, "PsComposeUnderUi\0"u8, "ps_5_0\0"u8))
            using (var psExtractUiMask = CompileShader(ShaderSource, "PsExtractUiMask\0"u8, "ps_5_0\0"u8))
            using (var psUiCoveragePreview = CompileShader(ShaderSource, "PsUiCoveragePreview\0"u8, "ps_5_0\0"u8))
            using (var psFullscreenState = CompileShader(ShaderSource, "PsFullscreenState\0"u8, "ps_5_0\0"u8))
            using (var psDown = CompileShader(ShaderSource, "PsDownsample\0"u8, "ps_5_0\0"u8))
            using (var psUp = CompileShader(ShaderSource, "PsUpsample\0"u8, "ps_5_0\0"u8))
            using (var psGauss = CompileShader(ShaderSource, "PsGaussian\0"u8, "ps_5_0\0"u8))
            {
                fixed (ID3D11VertexShader** pp = &vertexShader.GetPinnableReference())
                    Check(device->CreateVertexShader(vsBlob.Get()->GetBufferPointer(), vsBlob.Get()->GetBufferSize(), null, pp), "CreateVertexShader");

                fixed (ID3D11PixelShader** pp = &pixelShaderZeroAlpha.GetPinnableReference())
                    Check(device->CreatePixelShader(psZeroAlpha.Get()->GetBufferPointer(), psZeroAlpha.Get()->GetBufferSize(), null, pp), "CreatePixelShader(ZeroAlpha)");

                fixed (ID3D11PixelShader** pp = &pixelShaderAlphaViz.GetPinnableReference())
                    Check(device->CreatePixelShader(psAlphaViz.Get()->GetBufferPointer(), psAlphaViz.Get()->GetBufferSize(), null, pp), "CreatePixelShader(AlphaViz)");

                fixed (ID3D11PixelShader** pp = &pixelShaderComposeUnderUi.GetPinnableReference())
                    Check(device->CreatePixelShader(psCompose.Get()->GetBufferPointer(), psCompose.Get()->GetBufferSize(), null, pp), "CreatePixelShader(ComposeUnderUi)");

                fixed (ID3D11PixelShader** pp = &pixelShaderExtractUiMask.GetPinnableReference())
                    Check(device->CreatePixelShader(psExtractUiMask.Get()->GetBufferPointer(), psExtractUiMask.Get()->GetBufferSize(), null, pp), "CreatePixelShader(ExtractUiMask)");

                fixed (ID3D11PixelShader** pp = &pixelShaderUiCoveragePreview.GetPinnableReference())
                    Check(device->CreatePixelShader(psUiCoveragePreview.Get()->GetBufferPointer(), psUiCoveragePreview.Get()->GetBufferSize(), null, pp), "CreatePixelShader(UiCoveragePreview)");

                fixed (ID3D11PixelShader** pp = &pixelShaderFullscreenState.GetPinnableReference())
                    Check(device->CreatePixelShader(psFullscreenState.Get()->GetBufferPointer(), psFullscreenState.Get()->GetBufferSize(), null, pp), "CreatePixelShader(FullscreenState)");

                fixed (ID3D11PixelShader** pp = &pixelShaderDownsample.GetPinnableReference())
                    Check(device->CreatePixelShader(psDown.Get()->GetBufferPointer(), psDown.Get()->GetBufferSize(), null, pp), "CreatePixelShader(Downsample)");

                fixed (ID3D11PixelShader** pp = &pixelShaderUpsample.GetPinnableReference())
                    Check(device->CreatePixelShader(psUp.Get()->GetBufferPointer(), psUp.Get()->GetBufferSize(), null, pp), "CreatePixelShader(Upsample)");

                fixed (ID3D11PixelShader** pp = &pixelShaderGaussian.GetPinnableReference())
                    Check(device->CreatePixelShader(psGauss.Get()->GetBufferPointer(), psGauss.Get()->GetBufferSize(), null, pp), "CreatePixelShader(Gaussian)");

            }

            var samplerDesc = new D3D11_SAMPLER_DESC
            {
                Filter = D3D11_FILTER.D3D11_FILTER_MIN_MAG_MIP_LINEAR,
                AddressU = D3D11_TEXTURE_ADDRESS_MODE.D3D11_TEXTURE_ADDRESS_CLAMP,
                AddressV = D3D11_TEXTURE_ADDRESS_MODE.D3D11_TEXTURE_ADDRESS_CLAMP,
                AddressW = D3D11_TEXTURE_ADDRESS_MODE.D3D11_TEXTURE_ADDRESS_CLAMP,
                ComparisonFunc = D3D11_COMPARISON_FUNC.D3D11_COMPARISON_ALWAYS,
                MinLOD = 0,
                MaxLOD = 0,
            };
            fixed (ID3D11SamplerState** pp = &sampler.GetPinnableReference())
                Check(device->CreateSamplerState(&samplerDesc, pp), "CreateSamplerState");

            var bufferDesc = new D3D11_BUFFER_DESC(
                (uint)sizeof(BlurConstants),
                (uint)D3D11_BIND_FLAG.D3D11_BIND_CONSTANT_BUFFER,
                D3D11_USAGE.D3D11_USAGE_DEFAULT);
            fixed (ID3D11Buffer** pp = &constantBuffer.GetPinnableReference())
                Check(device->CreateBuffer(&bufferDesc, null, pp), "CreateBuffer");

            var blendDesc = new D3D11_BLEND_DESC
            {
                RenderTarget =
                {
                    e0 =
                    {
                        BlendEnable = false,
                        // Write colour only; leave the destination alpha channel untouched (the game uses it).
                        RenderTargetWriteMask = (byte)(D3D11_COLOR_WRITE_ENABLE.D3D11_COLOR_WRITE_ENABLE_RED
                            | D3D11_COLOR_WRITE_ENABLE.D3D11_COLOR_WRITE_ENABLE_GREEN
                            | D3D11_COLOR_WRITE_ENABLE.D3D11_COLOR_WRITE_ENABLE_BLUE),
                    },
                },
            };
            fixed (ID3D11BlendState** pp = &blendOpaque.GetPinnableReference())
                Check(device->CreateBlendState(&blendDesc, pp), "CreateBlendState");

            // Same as blendOpaque but also writes the alpha channel (used to reset the mask baseline to 0).
            var blendAllDesc = new D3D11_BLEND_DESC
            {
                RenderTarget =
                {
                    e0 =
                    {
                        BlendEnable = false,
                        RenderTargetWriteMask = (byte)D3D11_COLOR_WRITE_ENABLE.D3D11_COLOR_WRITE_ENABLE_ALL,
                    },
                },
            };
            fixed (ID3D11BlendState** pp = &blendWriteAll.GetPinnableReference())
                Check(device->CreateBlendState(&blendAllDesc, pp), "CreateBlendState(WriteAll)");

            var blendAlphaDesc = new D3D11_BLEND_DESC
            {
                RenderTarget =
                {
                    e0 =
                    {
                        BlendEnable = false,
                        RenderTargetWriteMask = (byte)D3D11_COLOR_WRITE_ENABLE.D3D11_COLOR_WRITE_ENABLE_ALPHA,
                    },
                },
            };
            fixed (ID3D11BlendState** pp = &blendAlphaOnly.GetPinnableReference())
                Check(device->CreateBlendState(&blendAlphaDesc, pp), "CreateBlendState(AlphaOnly)");

            var blendMaskDesc = new D3D11_BLEND_DESC
            {
                RenderTarget =
                {
                    e0 =
                    {
                        BlendEnable = true,
                        SrcBlend = D3D11_BLEND.D3D11_BLEND_ONE,
                        DestBlend = D3D11_BLEND.D3D11_BLEND_ONE,
                        BlendOp = D3D11_BLEND_OP.D3D11_BLEND_OP_MAX,
                        SrcBlendAlpha = D3D11_BLEND.D3D11_BLEND_ONE,
                        DestBlendAlpha = D3D11_BLEND.D3D11_BLEND_ONE,
                        BlendOpAlpha = D3D11_BLEND_OP.D3D11_BLEND_OP_MAX,
                        RenderTargetWriteMask = (byte)D3D11_COLOR_WRITE_ENABLE.D3D11_COLOR_WRITE_ENABLE_RED,
                    },
                },
            };
            fixed (ID3D11BlendState** pp = &blendMaskMax.GetPinnableReference())
                Check(device->CreateBlendState(&blendMaskDesc, pp), "CreateBlendState(MaskMax)");

            var rasterDesc = new D3D11_RASTERIZER_DESC
            {
                FillMode = D3D11_FILL_MODE.D3D11_FILL_SOLID,
                CullMode = D3D11_CULL_MODE.D3D11_CULL_NONE,
                ScissorEnable = false,
                DepthClipEnable = false,
            };
            fixed (ID3D11RasterizerState** pp = &rasterizer.GetPinnableReference())
                Check(device->CreateRasterizerState(&rasterDesc, pp), "CreateRasterizerState");

            var depthDesc = new D3D11_DEPTH_STENCIL_DESC
            {
                DepthEnable = false,
                StencilEnable = false,
            };
            fixed (ID3D11DepthStencilState** pp = &depthDisabled.GetPinnableReference())
                Check(device->CreateDepthStencilState(&depthDesc, pp), "CreateDepthStencilState");

            pipelineReady = true;
            Plugin.Log.Information("Backdrop blur pipeline initialized.");
            return true;
        }
        catch (Exception ex)
        {
            pipelineFailed = true;
            Plugin.Log.Error(ex, "Failed to initialize backdrop blur pipeline; disabling blur.");
            return false;
        }
    }

    private static ComPtr<ID3DBlob> CompileShader(string source, ReadOnlySpan<byte> entryPoint, ReadOnlySpan<byte> target)
    {
        var srcBytes = Encoding.ASCII.GetBytes(source);
        var code = default(ComPtr<ID3DBlob>);
        var errors = default(ComPtr<ID3DBlob>);
        try
        {
            HRESULT hr;
            fixed (byte* pSrc = srcBytes)
            fixed (byte* pEntry = entryPoint)
            fixed (byte* pTarget = target)
            {
                hr = DirectX.D3DCompile(
                    pSrc,
                    (nuint)srcBytes.Length,
                    null,
                    null,
                    null,
                    (sbyte*)pEntry,
                    (sbyte*)pTarget,
                    0,
                    0,
                    code.GetAddressOf(),
                    errors.GetAddressOf());
            }

            if (hr.FAILED)
            {
                var message = "unknown error";
                if (errors.Get() != null)
                    message = new string((sbyte*)errors.Get()->GetBufferPointer());
                throw new InvalidOperationException($"D3DCompile failed (0x{(uint)hr.Value:X8}): {message}");
            }

            // Transfer ownership without changing the COM reference count.
            var result = default(ComPtr<ID3DBlob>);
            result.Attach(code.Detach());
            return result;
        }
        finally
        {
            code.Dispose();
            errors.Dispose();
        }
    }

    private static void Check(HRESULT hr, string what)
    {
        if (hr.FAILED)
            throw new InvalidOperationException($"{what} failed: 0x{(uint)hr.Value:X8}");
    }

    public void Dispose()
    {
        InvalidateUnderUiCapture();
        for (var i = 0; i < PyramidLevels; i++) pyramid[i].Dispose();
        gaussTemp.Dispose();
        for (var i = 0; i < 2; i++) fullscreenStates[i].Dispose();
        uiMask.Dispose();
        fadeMask.Dispose();
        deviceContext1.Dispose();
        ReleaseDebugUiCoveragePreview();
        blur.Dispose();
        sharp.Dispose();
        scratch.Dispose();
        depthDisabled.Dispose();
        rasterizer.Dispose();
        blendWriteAll.Dispose();
        blendMaskMax.Dispose();
        blendAlphaOnly.Dispose();
        blendOpaque.Dispose();
        constantBuffer.Dispose();
        sampler.Dispose();
        pixelShaderGaussian.Dispose();
        pixelShaderUpsample.Dispose();
        pixelShaderDownsample.Dispose();
        pixelShaderFullscreenState.Dispose();
        pixelShaderComposeUnderUi.Dispose();
        pixelShaderUiCoveragePreview.Dispose();
        pixelShaderExtractUiMask.Dispose();
        pixelShaderAlphaViz.Dispose();
        pixelShaderZeroAlpha.Dispose();
        vertexShader.Dispose();
    }

    private const string ShaderSource = @"
Texture2D SceneTexture : register(t0);
Texture2D SharpTexture : register(t1);
Texture2D BlurTexture  : register(t2);
Texture2D BlurCoverage : register(t3);
Texture2D FullscreenState : register(t4);
Texture2D UiCoverage : register(t5);
Texture2D FadeMask : register(t6);
SamplerState SceneSampler : register(s0);

cbuffer BlurConstants : register(b0)
{
    float2 Texel;
    float  Padding0;
    float  OutputAlpha;
    float  MaskStart;
    float  MaskEnd;
    float  SkipFullscreen;
    float  DirX;
    float  DirY;
    float  Strength;
    float  GrainAmount;
    float  GrainScale;
    float  GrainSoft;
    float  TintR;
    float  TintG;
    float  TintB;
    float  TintAmount;
    float  DistortAmount;
    float  DistortScale;
    float  FullscreenTest;
    float  Brightness;
    float  Saturation;
    float  Contrast;
    float  UseBlurCoverage;
    float  EffectOpacity;
    float UiCoverageInRed;
    float  UseFadeMask;
    float  ConstantsPadding;
};

struct VsOut
{
    float4 pos : SV_Position;
    float2 uv  : TEXCOORD0;
};

VsOut VsMain(uint id : SV_VertexID)
{
    VsOut o;
    o.uv  = float2((id << 1) & 2, id & 2);
    o.pos = float4(o.uv.x * 2.0 - 1.0, 1.0 - o.uv.y * 2.0, 0.0, 1.0);
    return o;
}

// Writes alpha 0 through an alpha-only blend state; target RGB stays sharp while later native UI draws
// accumulate coverage in alpha.
float4 PsZeroAlpha(VsOut input) : SV_Target
{
    return 0.0;
}

// Extract UI coverage from a completed native UI target. Normal source-over draws use alpha; additive UI can
// intentionally preserve destination alpha, so visible RGB also contributes. Gaolbreak's premultiplied capture
// can also carry a saturated alpha with premultiplied colour; in that case prefer the visible colour so a
// translucent panel does not become an opaque mask. The R8 destination stores coverage in red and MAX blending
// unions coverage from multiple redirected targets.
float4 PsExtractUiMask(VsOut input) : SV_Target
{
    float4 source = SceneTexture.Sample(SceneSampler, input.uv);
    float visibleRgb = saturate(max(max(source.r, source.g), source.b));
    float alpha = saturate(source.a);
    float coverage = alpha > 0.98 ? visibleRgb : max(alpha, visibleRgb);
    return float4(coverage, 0.0, 0.0, 1.0);
}

// Standalone debug thumbnail of the complete unioned UI coverage. White marks the captured UI and alpha carries
// coverage, so the image is transparent outside the region and the Debug tab can draw an optional background.
// UiCoverageInRed selects red for Acrylic's R8 foreign-target mask and alpha for a native scene snapshot.
float4 PsUiCoveragePreview(VsOut input) : SV_Target
{
    float4 source = SceneTexture.Sample(SceneSampler, input.uv);
    float coverage = UiCoverageInRed > 0.5 ? source.r : source.a;
    return float4(1.0, 1.0, 1.0, coverage);
}

// Diagnostic: show the complete native UI coverage as greyscale, including excluded Addons.
float4 PsAlphaViz(VsOut input) : SV_Target
{
    float a = UiCoverageInRed > 0.5
        ? SceneTexture.Sample(SceneSampler, input.uv).r
        : SceneTexture.Sample(SceneSampler, input.uv).a;
    return float4(a, a, a, 1.0);
}

// Update one pixel of persistent full-screen-cover recovery state. The expensive 12x12 coverage test runs only
// here (once per frame), rather than redundantly in every output pixel of the final compose pass.
float4 PsFullscreenState(VsOut input) : SV_Target
{
    const int GRID = 12;
    float minCoverage = 1.0;
    [loop] for (int gy = 0; gy < GRID; gy++)
    {
        [loop] for (int gx = 0; gx < GRID; gx++)
        {
            float2 c = (float2(gx, gy) + 0.5) / GRID;
            float4 coverageSample = SceneTexture.SampleLevel(SceneSampler, c, 0);
            float coverage = UiCoverageInRed > 0.5 ? coverageSample.r : coverageSample.a;
            minCoverage = min(minCoverage, saturate(coverage));
        }
    }

    float fullscreen = smoothstep(0.004, 0.02, minCoverage);
    float previous = saturate(SharpTexture.SampleLevel(SceneSampler, float2(0.5, 0.5), 0).r);
    float recovered = min(previous + OutputAlpha, 1.0);
    return float4(lerp(recovered, 0.0, fullscreen), 0.0, 0.0, 1.0);
}

// Cheap hash -> [0,1). Stable per screen pixel, so procedural grain / bump do not shimmer over time.
float Hash12(float2 p)
{
    float3 p3 = frac(float3(p.xyx) * 0.1031);
    p3 += dot(p3, p3.yzx + 33.33);
    return frac((p3.x + p3.y) * p3.z);
}

// Smooth value noise (bilinear-interpolated hash): softer frost grain and the Distortion bump field.
float ValueNoise(float2 p)
{
    float2 i = floor(p);
    float2 f = frac(p);
    float2 u = f * f * (3.0 - 2.0 * f);
    float a = Hash12(i);
    float b = Hash12(i + float2(1.0, 0.0));
    float c = Hash12(i + float2(0.0, 1.0));
    float d = Hash12(i + float2(1.0, 1.0));
    return lerp(lerp(a, b, u.x), lerp(c, d, u.x), u.y);
}

// How much the UI changed the sharp background at this pixel: 0 = not at all.
float UiChange(int2 pixel)
{
    return smoothstep(0.0, 0.003, length(SceneTexture.Load(int3(pixel, 0)).rgb - SharpTexture.Load(int3(pixel, 0)).rgb));
}

// Compose the 'only under the UI' result.
//   t0 = native UI over the unchanged sharp scene, with UI coverage in alpha.
//   t1 = SceneSharp; t2 = SceneBlur. For ordinary source-over UI blending:
//   final = compositedSharp + (blur - sharp) * remappedCoverage * (1 - rawCoverage).
// Only UI-covered background pixels receive the scene delta. Open-world pixels never re-inject stale scene detail.
float4 PsComposeUnderUi(VsOut input) : SV_Target
{
    float4 composited = SceneTexture.Sample(SceneSampler, input.uv);
    float3 sharp = SharpTexture.Sample(SceneSampler, input.uv).rgb;
    float3 blurred = BlurTexture.Sample(SceneSampler, input.uv).rgb;

    float rawCoverage = UiCoverageInRed > 0.5
        ? saturate(UiCoverage.Sample(SceneSampler, input.uv).r)
        : saturate(composited.a);
    float remapped;

    if (FullscreenTest > 0.5)
    {
        // Whole-screen test: apply blur + material everywhere, ignoring the alpha mask (no phantom / full-screen
        // gating). The UI still stays crisp on top because the material below is weighted by (1 - coverage).
        remapped = 1.0;
    }
    else
    {
        float4 eligible = UseBlurCoverage > 0.5 ? BlurCoverage.Sample(SceneSampler, input.uv) : 0.0;
        float triggerCoverage = UseBlurCoverage > 0.5
            ? saturate(max(eligible.a, max(max(eligible.r, eligible.g), eligible.b)))
            : rawCoverage;
        remapped = saturate((triggerCoverage - MaskStart) / max(MaskEnd - MaskStart, 0.001));

        // Reject 'phantom' coverage: some UI image nodes write back-buffer alpha while staying visually transparent
        // (they don't change RGB) -- e.g. Bard/Astrologian/Monk job-gauge frames -- which would otherwise blur an
        // empty rectangle. Trust coverage only where the UI actually changed the sharp background it drew over.
        // A background pixel that already has the window's colour (a nameplate's black outline behind a dark window)
        // doesn't change either, so also look at close neighbours with the same coverage: a real window changed those.
        int2 pixel = int2(input.pos.xy);
        float uiChanged = UiCoverageInRed > 0.5 ? 1.0 : UiChange(pixel);
        [branch] if (uiChanged < 1.0 && remapped > 0.0)
        {
            [loop] for (int i = 0; i < 8; i++)
            {
                int reach = 1 + (i >> 2);
                int2 neighbour = pixel + ((i & 1) ? reach : -reach) * ((i & 2) ? int2(0, 1) : int2(1, 0));
                if (abs(SceneTexture.Load(int3(neighbour, 0)).a - composited.a) < 0.01)
                    uiChanged = max(uiChanged, UiChange(neighbour));
            }
        }
        rawCoverage *= uiChanged;
        remapped *= uiChanged;

        // Full-screen-cover skip and recovery are evaluated once per frame into a 1x1 ping-ponged state texture.
        if (SkipFullscreen > 0.5)
        {
            float recovery = saturate(FullscreenState.SampleLevel(SceneSampler, float2(0.5, 0.5), 0).r);
            remapped *= recovery * recovery * (3.0 - 2.0 * recovery);
        }

        remapped *= EffectOpacity;

        // UI alpha only tells us whether a window is there, and past MaskEnd it's all-or-nothing, so a window
        // that's halfway faded out still gets full blur. Scale by the window's actual opacity instead.
        if (UseFadeMask > 0.5)
            remapped *= FadeMask.Sample(SceneSampler, input.uv).r;

    }

    // MaskOnly contains coverage but no UI colour. Its producer (for example Gaolbreak) blends the UI later, so
    // attenuating the scene delta by (1 - coverage) here would apply UI transparency twice. The mask only decides
    // where Acrylic is active; the later UI presentation supplies the one and only background attenuation.
    float backgroundCoverage = UiCoverageInRed > 0.5 ? 0.0 : rawCoverage;
    float3 result = composited.rgb + (blurred - sharp) * (remapped * (1.0 - backgroundCoverage));

    // Frosted-glass material: restyle ONLY the blurred background actually visible through the UI. frostW is the
    // weight of the pre-UI blurred background in the final image (0 in the open world and under fully opaque UI;
    // positive under semi-transparent UI), so the crisp UI and the sharp world are never touched.
    float adjust = abs(Brightness - 1.0) + abs(Saturation - 1.0) + abs(Contrast - 1.0);
    float frostW = remapped * (1.0 - backgroundCoverage);
    if (frostW > 0.0009 && ((GrainAmount + TintAmount + DistortAmount) > 0.0 || adjust > 0.0001))
    {
        float2 pix = input.pos.xy;
        float3 styled = blurred;

        // Distortion: displace the blurred read by a procedural bump gradient (uneven-glass warp).
        if (DistortAmount > 0.0)
        {
            float2 q = pix / DistortScale;
            float n0 = ValueNoise(q);
            float2 grad = float2(ValueNoise(q + float2(1.0, 0.0)) - n0,
                                 ValueNoise(q + float2(0.0, 1.0)) - n0);
            styled = BlurTexture.Sample(SceneSampler, input.uv + grad * DistortAmount * Texel).rgb;
        }

        // Tint: recolour the frosted background toward the tint hue while preserving each pixel's luminance —
        // like a CSS sepia() filter (a tonal recolour that keeps detail), rather than a flat wash to a colour.
        float3 tintCol = float3(TintR, TintG, TintB);
        float3 lumW = float3(0.299, 0.587, 0.114);
        float3 tinted = tintCol * (dot(styled, lumW) / max(dot(tintCol, lumW), 0.001));
        styled = lerp(styled, tinted, TintAmount);

        // Background adjust: brightness, then saturation, then contrast (colour-grade the frosted background).
        if (adjust > 0.0001)
        {
            styled *= Brightness;
            float lum = dot(styled, lumW);
            styled = lerp(float3(lum, lum, lum), styled, Saturation);
            styled = (styled - 0.5) * Contrast + 0.5;
        }

        // Grain: soft value-noise (frost) or sharp quantized cells, centred so mean brightness is unchanged.
        // Both use GrainScale as the cell size — the sharp path floors to cells so the size (not just the noise
        // position) changes with it; the soft path boosts contrast so fine frost stays visible.
        if (GrainAmount > 0.0)
        {
            float2 gp = pix / GrainScale;
            float g = (GrainSoft > 0.5)
                ? (ValueNoise(gp) - 0.5) * 1.5
                : (Hash12(floor(gp)) - 0.5);
            styled += g * GrainAmount;
        }

        result += (styled - blurred) * frostW;
    }

    return float4(result, 1.0);
}

// Dual-Kawase downsample (ported from Dalamud's kawase-downsample.ps.hlsl). Halves resolution while blurring:
// centre x4 plus four diagonal taps at half-a-pixel * (1 + strength). Texel = full source-texel size.
float4 PsDownsample(VsOut input) : SV_Target
{
    float2 halfPixel = Texel * 0.5;
    float2 ofs = halfPixel * (1.0 + Strength);
    float4 sum  = SceneTexture.Sample(SceneSampler, input.uv) * 4.0;
    sum += SceneTexture.Sample(SceneSampler, input.uv - ofs);
    sum += SceneTexture.Sample(SceneSampler, input.uv + ofs);
    sum += SceneTexture.Sample(SceneSampler, input.uv + float2( ofs.x, -ofs.y));
    sum += SceneTexture.Sample(SceneSampler, input.uv + float2(-ofs.x,  ofs.y));
    return float4(sum.rgb * 0.125, OutputAlpha);
}

// Dual-Kawase upsample (ported from Dalamud's kawase-upsample.ps.hlsl). Doubles resolution while blurring:
// eight taps around the pixel (edge taps x1, corner taps x2). Texel = full source-texel size.
float4 PsUpsample(VsOut input) : SV_Target
{
    float2 hp = Texel * 0.5; // half a source texel
    float2 fp = Texel;       // one full source texel
    float ofs = 1.0 + Strength;
    float4 sum  = SceneTexture.Sample(SceneSampler, input.uv + float2(-fp.x, 0.0) * ofs);
    sum += SceneTexture.Sample(SceneSampler, input.uv + float2(-hp.x,  hp.y) * ofs) * 2.0;
    sum += SceneTexture.Sample(SceneSampler, input.uv + float2( 0.0,  fp.y) * ofs);
    sum += SceneTexture.Sample(SceneSampler, input.uv + float2( hp.x,  hp.y) * ofs) * 2.0;
    sum += SceneTexture.Sample(SceneSampler, input.uv + float2( fp.x, 0.0) * ofs);
    sum += SceneTexture.Sample(SceneSampler, input.uv + float2( hp.x, -hp.y) * ofs) * 2.0;
    sum += SceneTexture.Sample(SceneSampler, input.uv + float2( 0.0, -fp.y) * ofs);
    sum += SceneTexture.Sample(SceneSampler, input.uv + float2(-hp.x, -hp.y) * ofs) * 2.0;
    return float4(sum.rgb * (1.0 / 12.0), OutputAlpha);
}

// Separable Gaussian (9-tap, weights from ReShade KeepUIX). Dir = axis * scale, in UV. Run twice (H then V).
float4 PsGaussian(VsOut input) : SV_Target
{
    float2 axis = float2(DirX, DirY);
    float3 c  = SceneTexture.Sample(SceneSampler, input.uv).rgb * 0.227027;
    c += SceneTexture.Sample(SceneSampler, input.uv + axis * 1.0).rgb * 0.194595;
    c += SceneTexture.Sample(SceneSampler, input.uv - axis * 1.0).rgb * 0.194595;
    c += SceneTexture.Sample(SceneSampler, input.uv + axis * 2.0).rgb * 0.121622;
    c += SceneTexture.Sample(SceneSampler, input.uv - axis * 2.0).rgb * 0.121622;
    c += SceneTexture.Sample(SceneSampler, input.uv + axis * 3.0).rgb * 0.054054;
    c += SceneTexture.Sample(SceneSampler, input.uv - axis * 3.0).rgb * 0.054054;
    c += SceneTexture.Sample(SceneSampler, input.uv + axis * 4.0).rgb * 0.016216;
    c += SceneTexture.Sample(SceneSampler, input.uv - axis * 4.0).rgb * 0.016216;
    return float4(c, OutputAlpha);
}

";
}
