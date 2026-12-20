using FFXIVClientStructs.FFXIV.Client.Graphics.Kernel;
using FFXIVClientStructs.FFXIV.Client.Graphics.Render;
using TerraFX.Interop.DirectX;

namespace AcrylicXIV.Graphics;

/// <summary>
/// Classifies the *bound D3D resource* using game-owned target identities. A matching resource by itself only
/// establishes frame identity; ownership by the swap chain/RTM supplies the scene semantics. Foreign UI capture
/// targets (including Gaolbreak's) remain unknown to this classifier and are handled separately by the command
/// stream mask collector when their actual Texture* is supplied by SetTarget.
/// </summary>
internal static unsafe class RenderTargetClassifier
{
    internal enum TargetKind { None, SceneBackBuffer, ToneAdjustSource, Unknown }

    internal static TargetKind ClassifyCurrent(ID3D11DeviceContext* context, bool sceneUsesToneAdjust, out nint resource)
    {
        resource = 0;
        if (context == null)
            return TargetKind.None;

        ID3D11RenderTargetView* rtv = null;
        context->OMGetRenderTargets(1, &rtv, null);
        if (rtv == null)
            return TargetKind.None;

        ID3D11Resource* bound = null;
        try
        {
            rtv->GetResource(&bound);
            if (bound == null)
                return TargetKind.None;

            resource = (nint)bound;
            if (Matches(bound, GetSemanticSceneTexture(sceneUsesToneAdjust)))
                return TargetKind.SceneBackBuffer;

            if (!sceneUsesToneAdjust && Matches(bound, GetToneAdjustTexture()))
                return TargetKind.ToneAdjustSource;

            return TargetKind.Unknown;
        }
        finally
        {
            if (bound != null)
                bound->Release();
            rtv->Release();
        }
    }

    internal static bool IsSceneTexture(Texture* texture)
    {
        if (texture == null || texture->D3D11Texture2D == null)
            return false;

        return Matches((ID3D11Resource*)texture->D3D11Texture2D, GetSwapChainTexture());
    }

    internal static bool IsToneAdjustTexture(Texture* texture)
    {
        if (texture == null || texture->D3D11Texture2D == null)
            return false;
        return Matches((ID3D11Resource*)texture->D3D11Texture2D, GetToneAdjustTexture());
    }

    /// <summary>
    /// Returns an AddRef'd view/resource for the semantic scene target. The caller owns both references.
    /// This is used when native UI rendering is redirected to a foreign texture and the compose pass must bind
    /// the scene explicitly instead of trusting the current D3D target.
    /// </summary>
    internal static bool TryGetSceneRenderTarget(bool sceneUsesToneAdjust,
        out ID3D11RenderTargetView* rtv, out ID3D11Resource* resource)
        => TryGetSceneRenderTarget(GetSemanticSceneTexture(sceneUsesToneAdjust), out rtv, out resource);

    // Do not substitute the other target if the frame's scene is unavailable during a resize.
    private static Texture* GetSemanticSceneTexture(bool sceneUsesToneAdjust)
        => sceneUsesToneAdjust ? GetToneAdjustTexture() : GetSwapChainTexture();

    private static Texture* GetToneAdjustTexture()
    {
        var rtm = RenderTargetManager.Instance();
        return rtm != null ? rtm->ToneAdjustSource : null;
    }

    private static Texture* GetSwapChainTexture()
    {
        var device = Device.Instance();
        var swapChain = device != null ? device->SwapChain : null;
        return swapChain != null ? swapChain->BackBuffer : null;
    }

    private static bool TryGetSceneRenderTarget(Texture* texture,
        out ID3D11RenderTargetView* rtv, out ID3D11Resource* resource)
    {
        rtv = null;
        resource = null;
        if (texture == null || texture->MipRenderTargets == null)
            return false;

        var mipTarget = texture->GetMipRenderTarget(0, 0);
        if (mipTarget == null)
            return false;
        var view = (ID3D11RenderTargetView*)mipTarget->D3D11RenderTargetViewOrDepthStencilView;
        if (view == null)
            return false;

        ID3D11Resource* foundResource = null;
        view->GetResource(&foundResource);
        if (foundResource == null)
            return false;
        view->AddRef();
        rtv = view;
        resource = foundResource;
        return true;
    }

    private static bool Matches(ID3D11Resource* resource, Texture* texture)
        => texture != null && texture->D3D11Texture2D != null && resource == (ID3D11Resource*)texture->D3D11Texture2D;
}
