using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

using Dalamud.Hooking;
using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Plugin.Services;

using FFXIVClientStructs.FFXIV.Client.Graphics.Kernel;
using FFXIVClientStructs.FFXIV.Client.Graphics.Render;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;
using TerraFX.Interop.DirectX;

namespace AcrylicXIV.Graphics;

/// <summary>
/// Queues pre/post-UI markers on the main thread and handles them on the render thread, where D3D work is safe.
/// </summary>
internal sealed unsafe class RenderHooks : IDisposable
{
    private Hook<ImmediateContext.Delegates.DoSetTargetCommand>? setRenderTargetHook;
    private Hook<AtkServer.Delegates.ProcessUICommandsAlt>? processUiAltHook;
    private Hook<AtkServer.Delegates.ProcessUICommandsAlt>? processUiHook;
    private Hook<UIModule.Delegates.Draw2D>? draw2DHook;
    private Hook<AtkServer.Delegates.Draw>? atkServerDrawHook;
    private Hook<ClipMaskDelegate>? clipMaskHook;
    private Hook<CommitCommandDelegate>? commitCommandHook;
    private Hook<Context.Delegates.PushBackCommand>? pushCommandHook;
    private readonly UiAddonCommandTracker addonCommands;
    private readonly NativeUiCoverageCapture nativeCoverage;
    private AtkUICommandClipMask* coverageBoundaryCommands;
    private AtkUICommandEntry* coverageEntries;
    private int coverageEntriesCapacity;
    private bool coverageListInstalled;
    private long coverageListsConsumed;
    private volatile int recordingEligibleThreadId;
    private long recordingFrameId;
    private bool recordingFrameFailed;
    private bool needsPostUiMarker;
    private bool producerFrameActive;
    private long captureFrameId;
    private bool captureUsesToneAdjust;
    private long producerErrorThrottle;
    private bool injectingCoverageMarkers;
    private bool filteredCoverageFrame;
    private PreUiFrameState recordingFrame;
    private readonly List<WindowFadeRegion> windowFadeScratch = new();
    private long fadeCaptureErrorThrottle;
    private int excludedNamePlateDraws;
    private int excludedTargetCursorDraws;
    private int excludedFlyTextDraws;

    // Same native ClipMask entry point as Gaolbreak. This is a command-stream boundary, not a shader hash.
    private const string ClipMaskSig = "40 53 55 57 41 56 48 81 EC ?? ?? ?? ?? 48 8B 05 ?? ?? ?? ?? 48 33 C4 48 89 84 24 ?? ?? ?? ?? 65 48 8B 04 25 ?? ?? ?? ??";
    private delegate void ClipMaskDelegate(long drawState, byte begin, Texture* target, float* matrix, byte emitMask);
    private const string CommitCommandSig = "48 89 5C 24 ?? 83 41 68 FF";
    private delegate ulong CommitCommandDelegate(long* drawState, long record, ushort seq);
    private const int DrawStateCursorIndex = 11;
    private const float BeaconTokenA = 93721.125f;
    private const float BeaconTokenB = -31415.5f;
    private AtkUICommandClipMask* beaconBoundaryCommand;
    private AtkUICommandEntry* beaconEntries;
    private int beaconEntriesCapacity;
    private bool beaconBoundaryInstalled;
    private bool beaconBoundaryReached;
    private int beaconCommandIndex = -1;
    private int beaconDrawCount;
    private long beaconMissingThrottle;
    private long beaconMarkersQueued;
    private long uiMaskTargetsCaptured;
    private long uiMaskComposes;

    private readonly BackdropBlurRenderer renderer;
    private readonly Func<Configuration> getConfig;
    private readonly RenderPipelineInjector injector;
    private readonly RestBeaconAddon restBeacon;

    // Synchronizes render callbacks with D3D resource disposal.
    private readonly object renderLock = new();
    private readonly object commandStreamLock = new();
    private volatile bool disposed;

    private long renderErrorThrottle;
    private bool uiFadeWasActive;
    private long uiFadeRecoveryStarted;
    private long diagnosticFrames;
    private RenderTargetClassifier.TargetKind preTargetKind;
    private nint preTargetResource;
    private bool preCaptureSucceeded;
    private string preSkipReason = "none";
    private int preBeaconIndex;
    private int preBeaconDraws;
    private int redirectedTargetObserved;
    private bool uiMaskActive;
    private ID3D11Resource* trackedForeignResource;
    private ID3D11ShaderResourceView* trackedForeignSrv;
    private bool hasRenderSample;
    private RenderTargetClassifier.TargetKind postTargetKind;
    private nint postTargetResource;
    private bool postComposed;
    private bool postSceneUsesToneAdjust;
    private string postSkipReason = "none";
    private int postMaskTargets;

    public string DiagnosticsSnapshot
    {
        get
        {
            lock (renderLock)
                return !hasRenderSample ? "No render sample yet." :
                    $"origin=RestBeacon beaconIndex={preBeaconIndex} beaconDraws={preBeaconDraws} " +
                    $"scene={(postSceneUsesToneAdjust ? "ToneAdjust" : "SwapChain")}; " +
                    $"pre={preTargetKind} 0x{preTargetResource:X} capture={preCaptureSucceeded} skip={preSkipReason}; " +
                    $"post={postTargetKind} 0x{postTargetResource:X} compose={postComposed} maskTargets={postMaskTargets} skip={postSkipReason}";
        }
    }

    public string BeaconHookState =>
        $"drawHook={atkServerDrawHook != null} clipHook={clipMaskHook != null} commitHook={commitCommandHook != null} " +
        $"sentinel={beaconBoundaryCommand != null} reached={beaconBoundaryReached} " +
        $"markers=beacon:{beaconMarkersQueued},maskTargets:{uiMaskTargetsCaptured},maskCompose:{uiMaskComposes} " +
        $"redirected={Volatile.Read(ref redirectedTargetObserved) != 0} " +
        $"addonFilter={filteredCoverageFrame} coverageLists={coverageListsConsumed} coverageDraws={nativeCoverage.Draws} excluded=NamePlate:{excludedNamePlateDraws},_TargetCursor:{excludedTargetCursorDraws},_FlyText:{excludedFlyTextDraws} " +
        $"beacon={restBeacon.DiagnosticState}";

    public bool RestBeaconReady => !disposed && injector.Available &&
        setRenderTargetHook != null && draw2DHook != null &&
        beaconBoundaryCommand != null && atkServerDrawHook != null && clipMaskHook != null && commitCommandHook != null;

    private bool AddonCoverageReady => coverageBoundaryCommands != null && pushCommandHook != null &&
        processUiAltHook != null && processUiHook != null && nativeCoverage.Ready;

    public RenderHooks(BackdropBlurRenderer renderer, Func<Configuration> getConfig,
        RenderPipelineInjector injector, IGameInteropProvider gameInterop,
        RestBeaconAddon restBeacon, IAddonLifecycle addonLifecycle)
    {
        this.renderer = renderer;
        this.getConfig = getConfig;
        this.injector = injector;
        this.restBeacon = restBeacon;
        addonCommands = new UiAddonCommandTracker(addonLifecycle);
        nativeCoverage = new NativeUiCoverageCapture(gameInterop);
        pushCommandHook = TryCreateHook<Context.Delegates.PushBackCommand>(gameInterop,
            Context.Addresses.PushBackCommand.Value, PushCommandDetour, "UI coverage command ordering");

        setRenderTargetHook = TryCreateHook<ImmediateContext.Delegates.DoSetTargetCommand>(gameInterop,
            ImmediateContext.Addresses.DoSetTargetCommand.Value, SetRenderTargetDetour, "render-thread");
        processUiAltHook = TryCreateHook<AtkServer.Delegates.ProcessUICommandsAlt>(gameInterop,
            AtkServer.Addresses.ProcessUICommandsAlt.Value, ProcessUiAltDetour, "UI coverage alternate list consumer");
        // Both documented native consumers have the same ABI. Cover either branch of AtkServer.Draw.
        processUiHook = TryCreateHook<AtkServer.Delegates.ProcessUICommandsAlt>(gameInterop,
            AtkServer.Addresses.ProcessUICommands.Value, ProcessUiDetour, "UI coverage list consumer");
        draw2DHook = TryCreateHook<UIModule.Delegates.Draw2D>(gameInterop,
            UIModule.Addresses.Draw2D.Value, Draw2DDetour, "post-UI");
        atkServerDrawHook = TryCreateHook<AtkServer.Delegates.Draw>(gameInterop,
            AtkServer.Addresses.Draw.Value, AtkServerDrawDetour, "UI command stream");
        try
        {
            clipMaskHook = gameInterop.HookFromSignature<ClipMaskDelegate>(ClipMaskSig, ClipMaskDetour);
            commitCommandHook = gameInterop.HookFromSignature<CommitCommandDelegate>(CommitCommandSig, CommitCommandDetour);
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning(ex, "Native REST beacon boundary unavailable; Acrylic rendering is inactive.");
        }

        if (atkServerDrawHook != null && clipMaskHook != null && commitCommandHook != null)
        {
            beaconBoundaryCommand = (AtkUICommandClipMask*)NativeMemory.AllocZeroed((nuint)sizeof(AtkUICommandClipMask));
            beaconBoundaryCommand->Type = AtkUICommandType.ClipMask;
            beaconBoundaryCommand->Format = AtkUICommandFormat.ClipMask;
            beaconBoundaryCommand->Transform.M12 = BeaconTokenA;
            beaconBoundaryCommand->Transform.M13 = BeaconTokenB;
            coverageBoundaryCommands = (AtkUICommandClipMask*)NativeMemory.AllocZeroed(2 * (nuint)sizeof(AtkUICommandClipMask));
            for (var i = 0; i < 2; i++)
            {
                coverageBoundaryCommands[i].Type = AtkUICommandType.ClipMask;
                coverageBoundaryCommands[i].Format = AtkUICommandFormat.ClipMask;
                coverageBoundaryCommands[i].Transform.M12 = BeaconTokenA;
                coverageBoundaryCommands[i].Transform.M13 = i == 0 ? 1f : 0f;
            }
        }

        if (!RestBeaconReady)
        {
            addonCommands.Dispose();
            return;
        }

        // Enable the consumer before any producer can publish a sentinel.
        setRenderTargetHook!.Enable();
        processUiAltHook?.Enable();
        processUiHook?.Enable();
        draw2DHook!.Enable();
        clipMaskHook!.Enable();
        commitCommandHook!.Enable();
        atkServerDrawHook!.Enable();
        pushCommandHook?.Enable();
    }

    private static Hook<T>? TryCreateHook<T>(IGameInteropProvider gameInterop, nint address, T detour, string name)
        where T : Delegate
    {
        try
        {
            return gameInterop.HookFromAddress(address, detour);
        }
        catch (Exception ex)
        {
            Plugin.Log.Error(ex, "Creating the {HookName} hook failed.", name);
            return null;
        }
    }

    private void ProcessUiAltDetour(AtkServer* atkServer, bool value)
        => ConsumeUiList(atkServer, value, processUiAltHook!.Original);

    private void ProcessUiDetour(AtkServer* atkServer, bool value)
        => ConsumeUiList(atkServer, value, processUiHook!.Original);

    private void ConsumeUiList(AtkServer* atkServer, bool value, AtkServer.Delegates.ProcessUICommandsAlt consume)
    {
        // This is inside the game's Draw, after outer Draw detours (including Gaolbreak) have finished
        // transforming the list. Never expose per-draw coverage sentinels to another plugin's grouping pass.
        if (!beaconBoundaryInstalled || coverageListInstalled || disposed ||
            !recordingFrame.ExcludeAddons || recordingFrame.SkipEffect || !AddonCoverageReady ||
            atkServer->UICommandList == null || atkServer->UICommandCount == 0 || atkServer->UICommandCount > 65536)
        {
            consume(atkServer, value);
            return;
        }

        var oldList = atkServer->UICommandList;
        var oldCount = atkServer->UICommandCount;
        var needed = (int)oldCount * 2 + 1;
        if (coverageEntriesCapacity < needed)
        {
            var resized = (AtkUICommandEntry*)NativeMemory.Realloc(coverageEntries,
                (nuint)(needed * sizeof(AtkUICommandEntry)));
            coverageEntries = resized;
            coverageEntriesCapacity = needed;
        }
        var entries = new ReadOnlySpan<AtkUICommandEntry>(oldList, (int)oldCount);
        var captureFrom = -1;
        for (var i = 0; i < entries.Length && captureFrom < 0; i++)
            if (entries[i].Command == (AtkUICommand*)beaconBoundaryCommand)
                captureFrom = i;
        var captureAfter = captureFrom < 0 ? -1
            : SceneCaptureBoundary.Find(entries, captureFrom, addonCommands, recordingFrame);

        var outputIndex = 0;
        var recording = false;
        for (var i = 0; i < oldCount; i++)
        {
            var entry = oldList[i];
            var command = entry.Command;
            if (i == captureFrom && captureAfter != captureFrom)
                continue; // Re-emitted below, behind the excluded draws that belong in the captured scene.
            var eligible = command != null && (uint)command->Type > (uint)AtkUICommandType.ClipRect &&
                !addonCommands.IsExcluded(command, recordingFrame) && !restBeacon.IsBeaconCommand(command);
            if (eligible != recording)
            {
                coverageEntries[outputIndex] = entry;
                coverageEntries[outputIndex++].Command = (AtkUICommand*)&coverageBoundaryCommands[eligible ? 0 : 1];
                recording = eligible;
            }
            coverageEntries[outputIndex++] = entry;
            if (i == captureAfter && captureAfter != captureFrom)
            {
                coverageEntries[outputIndex] = entry;
                coverageEntries[outputIndex++].Command = (AtkUICommand*)beaconBoundaryCommand;
            }
        }
        if (recording)
        {
            coverageEntries[outputIndex] = oldList[oldCount - 1];
            coverageEntries[outputIndex++].Command = (AtkUICommand*)&coverageBoundaryCommands[1];
        }
        coverageListInstalled = true;
        coverageListsConsumed++;
        atkServer->UICommandList = coverageEntries;
        atkServer->UICommandCount = (uint)outputIndex;
        try { consume(atkServer, value); }
        finally
        {
            recordingEligibleThreadId = 0;
            atkServer->UICommandList = oldList;
            atkServer->UICommandCount = oldCount;
            coverageListInstalled = false;
        }
    }

    private PreUiFrameState CreateFrameState(Configuration config)
    {
        var unitManager = RaptureAtkUnitManager.Instance();
        var isUiFading = unitManager != null && unitManager->IsUiFading;
        var skipFade = config.SkipUiFading && isUiFading;
        var effectOpacity = UpdateUiFadeRecovery(config, isUiFading);
        var filter = !config.FullscreenTest && !config.DebugShowUiMask;
        var followFade = filter && !skipFade && config.FollowWindowFade;
        // AtkServer.Draw is about to record this target. The next frame can overwrite the RTM slot during replay.
        var rtm = RenderTargetManager.Instance();
        var toneAdjust = rtm != null ? rtm->ToneAdjustSource : null;
        return PreUiFrameState.Create(skipFade, effectOpacity) with
        {
            FrameId = recordingFrameId,
            SceneUsesToneAdjust = toneAdjust != null && rtm->SwapChainBackBuffer == toneAdjust,
            ExcludeNameplates = filter && config.ExcludeTargetNameplate,
            ExcludeFlyText = filter && config.ExcludeFlyText,
            BeaconCommandIndex = beaconCommandIndex,
            BeaconDrawCount = beaconDrawCount,
            WindowFades = followFade && unitManager != null ? CaptureWindowFades(unitManager) : null,
        };
    }

    private WindowFadeRegions? CaptureWindowFades(RaptureAtkUnitManager* manager)
    {
        var regions = windowFadeScratch;
        regions.Clear();
        try
        {
            var device = Device.Instance();
            var width = device != null ? device->Width : 0;
            var height = device != null ? device->Height : 0;
            if (width == 0 || height == 0)
                return null;

            foreach (ref var list in manager->AtkUnitManager.DepthLayers)
            {
                var count = Math.Min((int)list.Count, list.Entries.Length);
                for (var i = 0; i < count; ++i)
                {
                    var addon = list.Entries[i].Value;
                    var root = addon != null ? addon->RootNode : null;
                    if (root == null || root->Color.A == byte.MaxValue)
                        continue;
                    var alpha = root->Color.A;
                    if (addon->RootNodeTween.State != SimpleTweenState.Tweening)
                        continue;

                    // Addon visibility clears before the root's closing animation finishes.
                    var visibility = addon->VisibilityState;
                    var closing = (visibility & (AtkUnitBaseVisibilityState.Hide | AtkUnitBaseVisibilityState.TransitionComplete))
                        == AtkUnitBaseVisibilityState.Hide;
                    if (!addon->IsVisible && (!closing || alpha == 0))
                        continue;
                    if (!TryGetWindowFadeRect(addon, root, width, height, out var rect))
                        continue;

                    regions.Add(new WindowFadeRegion(rect, alpha));
                }
            }

            var fadeCount = regions.Count;
            if (fadeCount == 0)
                return null;

            // A steady, visible window must keep its effect regardless of its depth relative to the tween.
            foreach (ref var list in manager->AtkUnitManager.DepthLayers)
            {
                var count = Math.Min((int)list.Count, list.Entries.Length);
                for (var i = 0; i < count; ++i)
                {
                    var addon = list.Entries[i].Value;
                    var root = addon != null ? addon->RootNode : null;
                    if (root == null || !addon->IsVisible || root->Color.A == 0 ||
                        (root->Color.A < byte.MaxValue && addon->RootNodeTween.State == SimpleTweenState.Tweening) ||
                        !TryGetWindowFadeRect(addon, root, width, height, out var rect))
                        continue;
                    WindowFadeRegions.TryAddProtection(regions, fadeCount, rect);
                }
            }

            return new WindowFadeRegions(regions);
        }
        catch (Exception ex)
        {
            if (fadeCaptureErrorThrottle++ % 600 == 0)
                Plugin.Log.Error(ex, "Capturing window fades failed (throttled); rendering without fade masking.");
            return null;
        }
    }

    private static bool TryGetWindowFadeRect(AtkUnitBase* addon, AtkResNode* root, uint width, uint height,
        out Vector4 rect)
    {
        rect = default;
        if (!root->IsVisible())
            return false;

        ReadOnlySpan<byte> name = addon->Name;
        var end = name.IndexOf((byte)0);
        if (end >= 0)
            name = name[..end];
        if (name.SequenceEqual("NamePlate"u8) || name.SequenceEqual("_TargetCursor"u8) ||
            name.SequenceEqual("_FlyText"u8) || name.SequenceEqual("ScreenLog"u8) || name.SequenceEqual("_ScreenLog"u8) ||
            name.SequenceEqual("AcrylicXIVRestBeacon"u8) || name.SequenceEqual("GaolbreakRestBeacon"u8) ||
            name.StartsWith("Fade"u8))
            return false;

        FFXIVClientStructs.FFXIV.Common.Math.Bounds bounds;
        root->GetBounds(&bounds);
        rect = new Vector4(MathF.Max(0, bounds.Pos1.X), MathF.Max(0, bounds.Pos1.Y),
            MathF.Min(width, bounds.Pos2.X), MathF.Min(height, bounds.Pos2.Y));
        var rectWidth = rect.Z - rect.X;
        var rectHeight = rect.W - rect.Y;
        return rectWidth > 0 && rectHeight > 0 && (rectWidth < width * 0.95f || rectHeight < height * 0.95f);
    }

    private void AtkServerDrawDetour(AtkServer* server, bool value)
    {
        // A native UI sentinel lives only for the synchronous Draw call. Disposal waits for that call before
        // disabling the ClipMask consumer or releasing the sentinel's unmanaged storage.
        lock (commandStreamLock)
        {
            try { AtkServerDrawCore(server, value); }
            finally
            {
                recordingEligibleThreadId = 0;
                addonCommands.Clear();
                restBeacon.ClearFrameCommands();
            }
        }
    }

    private void AtkServerDrawCore(AtkServer* server, bool value)
    {
        Span<int> beaconIndices = stackalloc int[RestBeaconAddon.MaxCommands];
        if (disposed || !producerFrameActive || beaconBoundaryCommand == null || !getConfig().Enabled ||
            !restBeacon.TryFindBoundary(server, beaconIndices, out var beaconEntryCount, out var draws))
        {
            beaconCommandIndex = -1;
            atkServerDrawHook!.Original(server, value);
            return;
        }

        var oldList = server->UICommandList;
        var oldCount = server->UICommandCount;
        var needed = (int)oldCount + 1;
        if (beaconEntriesCapacity < needed)
        {
            var newCapacity = needed + 128;
            var resized = (AtkUICommandEntry*)NativeMemory.Realloc(beaconEntries,
                (nuint)(newCapacity * sizeof(AtkUICommandEntry)));
            beaconEntries = resized;
            beaconEntriesCapacity = newCapacity;
        }

        var source = new ReadOnlySpan<AtkUICommandEntry>(oldList, (int)oldCount);
        var destination = new Span<AtkUICommandEntry>(beaconEntries, needed);
        for (var i = 0; i < beaconEntryCount; i++)
            destination[i] = source[beaconIndices[i]];
        destination[beaconEntryCount] = default;
        destination[beaconEntryCount].Command = (AtkUICommand*)beaconBoundaryCommand;
        destination[beaconEntryCount].SortKey = source[beaconIndices[beaconEntryCount - 1]].SortKey;
        var outputIndex = beaconEntryCount + 1;
        var matchedIndex = 0;
        for (var i = 0; i < source.Length; i++)
        {
            if (matchedIndex < beaconEntryCount && beaconIndices[matchedIndex] == i)
            {
                matchedIndex++;
                continue;
            }
            destination[outputIndex++] = source[i];
        }

        beaconCommandIndex = beaconEntryCount;
        beaconDrawCount = draws;
        recordingFrame = CreateFrameState(getConfig());
        excludedNamePlateDraws = recordingFrame.ExcludeNameplates ? addonCommands.NamePlateCommands : 0;
        excludedTargetCursorDraws = recordingFrame.ExcludeNameplates ? addonCommands.TargetCursorCommands : 0;
        excludedFlyTextDraws = recordingFrame.ExcludeFlyText ? addonCommands.FlyTextCommands : 0;
        beaconBoundaryReached = false;
        beaconBoundaryInstalled = true;
        server->UICommandList = beaconEntries;
        server->UICommandCount = (uint)outputIndex;
        try
        {
            atkServerDrawHook!.Original(server, value);
        }
        finally
        {
            server->UICommandList = oldList;
            server->UICommandCount = oldCount;
            beaconBoundaryInstalled = false;
            if (!beaconBoundaryReached && getConfig().DebugRenderPipeline && beaconMissingThrottle++ % 300 == 0)
                Plugin.Log.Warning("Acrylic REST beacon command was inserted at {Index} but its ClipMask boundary was not consumed.", beaconCommandIndex);
        }
    }

    private void ClipMaskDetour(long drawState, byte begin, Texture* target, float* matrix, byte emitMask)
    {
        if (beaconBoundaryInstalled && target == null && matrix != null && matrix[1] == BeaconTokenA &&
            (matrix[2] == 1f || matrix[2] == 0f))
        {
            recordingEligibleThreadId = matrix[2] == 1f && !recordingFrameFailed
                ? Environment.CurrentManagedThreadId : 0;
            return;
        }
        if (beaconBoundaryInstalled && target == null && matrix != null &&
            matrix[1] == BeaconTokenA && matrix[2] == BeaconTokenB)
        {
            beaconBoundaryReached = true;
            if (!disposed && !recordingFrameFailed)
            {
                try
                {
                    if (injector.QueuePreUiMarker(recordingFrame))
                    {
                        beaconMarkersQueued++;
                        needsPostUiMarker = true;
                    }
                    else
                        FailRecordingFrame("Scene capture marker was not queued.");
                }
                catch (Exception ex)
                {
                    FailRecordingFrame("Queuing post-beacon scene capture failed.", ex);
                }
            }
            return; // Acrylic's sentinel must never reach the game's ClipMask handler.
        }
        clipMaskHook!.Original(drawState, begin, target, matrix, emitMask);
    }

    private ulong CommitCommandDetour(long* drawState, long record, ushort seq)
    {
        var result = commitCommandHook!.Original(drawState, record, seq);
        if (!disposed && drawState != null)
        {
            var cursor = drawState[DrawStateCursorIndex];
            if (cursor != 0)
            {
                restBeacon.RecordCommittedCommand((AtkUICommandEntry*)cursor - 1);
                addonCommands.Record((AtkUICommandEntry*)cursor - 1);
            }
        }
        return result;
    }

    private void PushCommandDetour(Context* context, void* command)
    {
        var eligibleThread = recordingEligibleThreadId;
        if (eligibleThread == 0 || eligibleThread != Environment.CurrentManagedThreadId ||
            injectingCoverageMarkers || disposed || command == null ||
            ((RenderCommand*)command)->Type is not (RenderCommandType.Draw or RenderCommandType.DrawIndexed or RenderCommandType.DrawIndexedInstanced))
        {
            pushCommandHook!.Original(context, command);
            return;
        }
        // Context.PushBackCommand stamps SortKey at this exact point. Enclose every emitted command with the
        // same actual key, including depth-priority bands; the AtkUI callback/list order alone is insufficient.
        injectingCoverageMarkers = true;
        try
        {
            if (!injector.QueueUiDraw(context, command, pushCommandHook!.Original))
            {
                FailRecordingFrame("Queuing UI coverage boundaries failed; incomplete coverage will not be composed.");
            }
        }
        finally { injectingCoverageMarkers = false; }
    }

    private void FailRecordingFrame(string reason, Exception? exception = null)
    {
        recordingFrameFailed = true;
        recordingEligibleThreadId = 0;
        if (producerErrorThrottle++ % 600 == 0)
            Plugin.Log.Warning(exception, "Acrylic skipped a render frame: {Reason}", reason);
    }

    private void Draw2DDetour(UIModule* uiModule)
    {
        recordingFrameId++;
        recordingFrameFailed = false;
        producerFrameActive = true;
        try { draw2DHook!.Original(uiModule); }
        finally { producerFrameActive = false; }

        if (disposed) return;
        var config = getConfig();
        if (!config.Enabled && !renderer.HasPendingMaintenance && !nativeCoverage.IsEnabled &&
            !renderer.HasUnderUiCapture && !needsPostUiMarker)
            return;
        try
        {
            // A queued scene capture still needs a closing boundary if settings changed before it was replayed.
            if (injector.QueuePostUiMarker(recordingFrameId, recordingFrameFailed))
                needsPostUiMarker = false;
            else
                FailRecordingFrame("Post-UI marker was not queued.");
        }
        catch (Exception ex)
        {
            FailRecordingFrame("Queuing post-UI marker failed.", ex);
        }
    }

    private void SetRenderTargetDetour(ImmediateContext* immediateContext, RenderCommandSetTarget* command)
    {
        // Sentinel commands must never reach the game's handler.
        if (command != null)
        {
            var n = command->RenderTargetCount;
            if (n == RenderPipelineInjector.UiCoverageDrawBeginMarker || n == RenderPipelineInjector.UiCoverageDrawEndMarker)
            {
                try
                {
                    nativeCoverage.SetDrawActive(!disposed && filteredCoverageFrame &&
                        n == RenderPipelineInjector.UiCoverageDrawBeginMarker);
                }
                finally { injector.MarkerConsumed(); }
                return;
            }
            if (n == RenderPipelineInjector.BlurMarker)
            {
                try
                {
                    if (!injector.TryTakePreUiFrameState(out var frameState))
                    {
                        DiscardCurrentFrame(clearPreview: true);
                        if (renderErrorThrottle++ % 600 == 0)
                            Plugin.Log.Error("Acrylic pre-UI marker had no matching frame state; the frame was skipped.");
                        return;
                    }
                    captureFrameId = frameState.FrameId;
                    captureUsesToneAdjust = frameState.SceneUsesToneAdjust;
                    preBeaconIndex = frameState.BeaconCommandIndex;
                    preBeaconDraws = frameState.BeaconDrawCount;
                    filteredCoverageFrame = frameState.ExcludeAddons;
                    HandlePreUiMarker(frameState.SkipEffect, frameState.EffectOpacity, frameState.WindowFades);
                }
                finally
                {
                    injector.MarkerConsumed();
                }
                return;
            }
            if (n == RenderPipelineInjector.PostUiMarker)
            {
                try
                {
                    if (injector.TryTakePostUiFrameState(out var frameState))
                        HandlePostUiMarker(frameState);
                    else
                    {
                        DiscardCurrentFrame(clearPreview: true);
                        if (renderErrorThrottle++ % 600 == 0)
                            Plugin.Log.Error("Acrylic post-UI marker had no matching frame state; the frame was skipped.");
                    }
                }
                finally
                {
                    injector.MarkerConsumed();
                }
                return;
            }
        }

        // A foreign UI target is captured at the actual command-stream boundary. The source is sampled before
        // the next target is bound, so no callback ordering or final-backbuffer assumption is involved.
        if (uiMaskActive && trackedForeignResource != null && command != null)
        {
            var nextTarget = command->RenderTargetCount > 0 ? command->RenderTargets[0].Value : null;
            lock (renderLock)
            {
                if (!disposed && trackedForeignResource != null && (nextTarget == null ||
                    (ID3D11Resource*)nextTarget->D3D11Texture2D != trackedForeignResource))
                    CaptureTrackedForeignTarget();
            }
        }

        setRenderTargetHook!.Original(immediateContext, command);

        if (uiMaskActive && command != null)
        {
            var texture = command->RenderTargetCount > 0 ? command->RenderTargets[0].Value : null;
            if (texture != null && texture->D3D11Texture2D != null &&
                texture->TextureFormat == TextureFormat.B8G8R8A8_UNORM &&
                renderer.MatchesUiMaskSize(texture->AllocatedWidth, texture->AllocatedHeight) &&
                !RenderTargetClassifier.IsSceneTexture(texture) && !RenderTargetClassifier.IsToneAdjustTexture(texture))
            {
                lock (renderLock)
                {
                    if (!disposed) TrackForeignTarget(texture);
                }
            }
        }
    }

    private void TrackForeignTarget(Texture* texture)
    {
        Volatile.Write(ref redirectedTargetObserved, 1);

        var resource = (ID3D11Resource*)texture->D3D11Texture2D;
        if (trackedForeignResource == resource)
            return;

        ReleaseTrackedForeignTarget();
        resource->AddRef();
        trackedForeignResource = resource;
        if (texture->D3D11ShaderResourceView != null)
        {
            trackedForeignSrv = (ID3D11ShaderResourceView*)texture->D3D11ShaderResourceView;
            trackedForeignSrv->AddRef();
        }
    }

    private void CaptureTrackedForeignTarget()
    {
        if (trackedForeignResource == null)
            return;

        try
        {
            if (renderer.AccumulateUiMask(trackedForeignResource, trackedForeignSrv))
                uiMaskTargetsCaptured++;
        }
        catch (Exception ex)
        {
            if (renderErrorThrottle++ % 600 == 0)
                Plugin.Log.Error(ex, "Capturing redirected UI alpha failed (throttled).");
        }
        finally
        {
            ReleaseTrackedForeignTarget();
        }
    }

    private void ReleaseTrackedForeignTarget()
    {
        if (trackedForeignSrv != null)
        {
            trackedForeignSrv->Release();
            trackedForeignSrv = null;
        }
        if (trackedForeignResource != null)
        {
            trackedForeignResource->Release();
            trackedForeignResource = null;
        }
    }

    private float UpdateUiFadeRecovery(Configuration config, bool isUiFading)
    {
        if (!config.SkipUiFading)
        {
            uiFadeWasActive = false;
            uiFadeRecoveryStarted = 0;
            return 1f;
        }

        if (isUiFading)
        {
            uiFadeWasActive = true;
            uiFadeRecoveryStarted = 0;
            return 0f;
        }

        if (uiFadeWasActive)
        {
            uiFadeWasActive = false;
            uiFadeRecoveryStarted = Stopwatch.GetTimestamp();
        }

        var duration = Math.Clamp(config.UiRecoveryFadeDuration, 0f, 2f);
        if (uiFadeRecoveryStarted == 0 || duration <= 0f)
            return 1f;

        var elapsed = Stopwatch.GetElapsedTime(uiFadeRecoveryStarted).TotalSeconds;
        if (elapsed >= duration)
        {
            uiFadeRecoveryStarted = 0;
            return 1f;
        }

        var t = Math.Clamp((float)(elapsed / duration), 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    private void HandlePreUiMarker(bool skipEffect, float effectOpacity, WindowFadeRegions? windowFades)
    {
        preCaptureSucceeded = false;
        preSkipReason = "none";
        preTargetKind = RenderTargetClassifier.TargetKind.None;
        preTargetResource = 0;
        lock (renderLock)
        {
            ReleaseTrackedForeignTarget();
            uiMaskActive = false;
            nativeCoverage.Invalidate();
        }
        Volatile.Write(ref redirectedTargetObserved, 0);
        if (skipEffect)
        {
            preSkipReason = "UI fade";
            DiscardCurrentFrame();
            return;
        }

        var config = getConfig();
        if (!config.Enabled)
        {
            preSkipReason = "disabled";
            DiscardCurrentFrame();
            return;
        }

        lock (renderLock)
        {
            if (disposed)
                return;

            try
            {
                nativeCoverage.SetEnabled(filteredCoverageFrame && AddonCoverageReady);
                if (filteredCoverageFrame && !AddonCoverageReady)
                {
                    preSkipReason = "Addon coverage capture unavailable";
                    DiscardCurrentFrame(clearPreview: true);
                    return;
                }
                var device = Device.Instance();
                var context = device != null ? (TerraFX.Interop.DirectX.ID3D11DeviceContext*)device->D3D11DeviceContext : null;
                preTargetKind = RenderTargetClassifier.ClassifyCurrent(context, captureUsesToneAdjust, out preTargetResource);
                // This marker has one producer: the proven post-beacon boundary. A redirected current target
                // changes only where we resolve the scene, never when it is captured.
                var semanticTarget = preTargetKind != RenderTargetClassifier.TargetKind.SceneBackBuffer;
                preCaptureSucceeded = BeginSceneCapture(config, effectOpacity, semanticTarget, windowFades);
                if (preCaptureSucceeded)
                {
                    preTargetKind = RenderTargetClassifier.TargetKind.SceneBackBuffer;
                    preTargetResource = renderer.UnderUiCaptureResource;
                    if (semanticTarget) preSkipReason = "semantic scene target";
                    uiMaskActive = renderer.BeginUiMaskCapture();
                }
                if (!preCaptureSucceeded && !config.DebugClear && preSkipReason == "none")
                    preSkipReason = "scene capture failed";
            }
            catch (Exception ex)
            {
                preSkipReason = "capture exception";
                preCaptureSucceeded = false;
                DiscardCurrentFrame(clearPreview: true);
                if (renderErrorThrottle++ % 600 == 0)
                    Plugin.Log.Error(ex, "Backdrop blur draw failed (throttled).");
            }
        }
    }

    private void HandlePostUiMarker(PostUiFrameState frameState)
    {
        lock (renderLock)
        {
            if (disposed) return;
            var config = getConfig();
            renderer.MaintainDebugUiCoveragePreview(config.Enabled);
            var failed = frameState.Failed || frameState.FrameId != captureFrameId;
            if (failed || !config.Enabled || (config.FullscreenTest && config.DebugClear))
            {
                DiscardCurrentFrame(clearPreview: true);
                nativeCoverage.SetEnabled(ShouldEnableCoverageHooks(config));
                LogRenderDiagnostics(config, RenderTargetClassifier.TargetKind.None, 0, false,
                    !config.Enabled ? "disabled" : failed ? "incomplete frame" : "debug clear", 0);
                return;
            }

            try
            {
                CaptureTrackedForeignTarget();
                uiMaskActive = false;
                nativeCoverage.SetDrawActive(false);
                var device = Device.Instance();
                var context = device != null ? (TerraFX.Interop.DirectX.ID3D11DeviceContext*)device->D3D11DeviceContext : null;
                var postKind = RenderTargetClassifier.ClassifyCurrent(context, captureUsesToneAdjust, out var postResource);
                var hasMask = renderer.HasCapturedUiTargets;
                var maskTargets = renderer.UiMaskTargetCount;
                if (!renderer.HasUnderUiCapture)
                {
                    preCaptureSucceeded = false;
                    renderer.ClearDebugUiCoveragePreview();
                    LogRenderDiagnostics(config, postKind, postResource, false,
                        "no scene capture", maskTargets);
                    return;
                }
                if (filteredCoverageFrame)
                {
                    if (nativeCoverage.Coverage == null)
                    {
                        renderer.InvalidateUnderUiCapture();
                        renderer.ClearDebugUiCoveragePreview();
                        LogRenderDiagnostics(config, postKind, postResource, false,
                            "Addon coverage capture unavailable", maskTargets);
                        return;
                    }
                    renderer.SetBlurCoverage(nativeCoverage.Coverage);
                }
                nint result;
                string skipReason;
                var usedMask = false;
                if (postKind == RenderTargetClassifier.TargetKind.SceneBackBuffer)
                {
                    result = renderer.IsUiCoverageDiagnostic
                        ? renderer.VisualizeBoundAlpha()
                        : renderer.ComposeUnderUi(config);
                    skipReason = result != 0 ? "none" : "compose returned no frame";
                }
                else if (hasMask)
                {
                    // The native UI was rendered into one or more foreign targets. Bind the semantic scene
                    // target explicitly and apply only the captured alpha mask; no late callback or UI replay is
                    // needed, and Gaolbreak can present its own BG/FG textures afterwards.
                    result = renderer.IsUiCoverageDiagnostic
                        ? renderer.VisualizeUiMaskOnScene()
                        : renderer.ComposeUnderUiFromMask(config);
                    skipReason = result != 0 ? "mask scene target" : "mask compose returned no frame";
                    usedMask = true;
                }
                else
                {
                    renderer.InvalidateUnderUiCapture();
                    result = 0;
                    skipReason = "post target " + postKind;
                }
                if (result != 0 && usedMask) uiMaskComposes++;
                if (result == 0) renderer.ClearDebugUiCoveragePreview();
                LogRenderDiagnostics(config, postKind, postResource, result != 0,
                    skipReason, maskTargets);
            }
            catch (Exception ex)
            {
                DiscardCurrentFrame(clearPreview: true);
                if (renderErrorThrottle++ % 600 == 0)
                    Plugin.Log.Error(ex, "Backdrop compose failed (throttled).");
            }
            finally
            {
                nativeCoverage.Invalidate();
                nativeCoverage.SetEnabled(ShouldEnableCoverageHooks(config));
            }
        }
    }

    private bool ShouldEnableCoverageHooks(Configuration config)
        => config.Enabled && !config.FullscreenTest && !config.DebugShowUiMask &&
            (config.ExcludeTargetNameplate || config.ExcludeFlyText) && AddonCoverageReady;

    private void DiscardCurrentFrame(bool clearPreview = false)
    {
        lock (renderLock)
        {
            if (disposed)
                return;
            ReleaseTrackedForeignTarget();
            uiMaskActive = false;
            renderer.InvalidateUnderUiCapture();
            nativeCoverage.Invalidate();
            if (clearPreview)
                renderer.ClearDebugUiCoveragePreview();
        }
    }

    private bool BeginSceneCapture(Configuration config, float effectOpacity, bool useSemanticSceneTarget,
        WindowFadeRegions? windowFades)
    {
        if (config.FullscreenTest && config.DebugClear)
        {
            renderer.InvalidateUnderUiCapture();
            preSkipReason = renderer.DebugClearBound(useSemanticSceneTarget, captureUsesToneAdjust) != 0
                ? "debug clear" : "debug clear target unavailable";
            return false;
        }

        return renderer.BeginUnderUi(config, effectOpacity, useSemanticSceneTarget, captureUsesToneAdjust,
            filteredCoverageFrame ? nativeCoverage : null, windowFades) != 0;
    }

    private void LogRenderDiagnostics(Configuration config, RenderTargetClassifier.TargetKind postKind,
        nint postResource, bool composed, string postSkipReason, int maskTargets)
    {
        hasRenderSample = true;
        postTargetKind = postKind;
        postTargetResource = postResource;
        postComposed = composed;
        postSceneUsesToneAdjust = captureUsesToneAdjust;
        this.postSkipReason = postSkipReason;
        postMaskTargets = maskTargets;
        if (config.DebugRenderPipeline && ++diagnosticFrames % 300 == 1)
            Plugin.Log.Warning("Acrylic pipeline: {Snapshot}", DiagnosticsSnapshot);
    }

    /// <summary>
    /// Stops marker production without disabling the consumer; call <see cref="Dispose"/> after queued markers drain.
    /// </summary>
    public Task BeginDispose()
    {
        if (disposed)
            return injector.BeginDrain();

        // Stop producers first, but keep the consumer enabled until queued markers drain. Otherwise a sentinel
        // RenderTargetCount can reach the game handler and crash the render thread.
        draw2DHook?.Disable();
        processUiAltHook?.Disable();
        processUiHook?.Disable();
        lock (commandStreamLock)
        {
            atkServerDrawHook?.Disable();
            clipMaskHook?.Disable();
            commitCommandHook?.Disable();
            pushCommandHook?.Disable();
            addonCommands.Dispose();
        }
        lock (renderLock)
        {
            ReleaseTrackedForeignTarget();
            uiMaskActive = false;
            nativeCoverage.Invalidate();
            disposed = true;
        }
        return injector.BeginDrain();
    }

    public void Dispose()
    {
        var drainTask = BeginDispose();
        if (!drainTask.IsCompletedSuccessfully)
            throw new InvalidOperationException("Queued render markers must drain before disposing the consumer hook.");

        setRenderTargetHook?.Disable();
        draw2DHook?.Dispose();
        processUiAltHook?.Dispose();
        processUiHook?.Dispose();
        atkServerDrawHook?.Dispose();
        clipMaskHook?.Dispose();
        commitCommandHook?.Dispose();
        pushCommandHook?.Dispose();
        nativeCoverage.Dispose();
        setRenderTargetHook?.Dispose();
        if (beaconEntries != null)
            NativeMemory.Free(beaconEntries);
        if (beaconBoundaryCommand != null)
            NativeMemory.Free(beaconBoundaryCommand);
        if (coverageBoundaryCommands != null)
            NativeMemory.Free(coverageBoundaryCommands);
        if (coverageEntries != null)
            NativeMemory.Free(coverageEntries);
    }
}
