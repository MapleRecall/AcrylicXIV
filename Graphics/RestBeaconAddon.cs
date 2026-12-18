using System;
using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.System.Memory;
using FFXIVClientStructs.FFXIV.Client.System.String;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;
using FFXIVClientStructs.Interop;

namespace AcrylicXIV.Graphics;

/// <summary>
/// Invisible native UI draw used as REST's existing FFXIV UI shader trigger. The addon construction is adapted
/// from Gaolbreak/RestBeaconAddon.cs (sourpuh/ffxiv_gaolbreak, AGPL-3.0-or-later), itself based on KamiToolKit.
/// The command identity tracking is Acrylic-specific: it proves where this addon's draw lands in AtkServer's
/// actual UI command list before a scene-capture marker is inserted.
/// </summary>
internal sealed unsafe class RestBeaconAddon : IDisposable
{
    internal const string InternalName = "AcrylicXIVRestBeacon";
    internal const int MaxCommands = 64;
    private readonly IAddonLifecycle lifecycle;
    private readonly nint[] drawCommands = new nint[MaxCommands];
    private AtkUnitBase* addon;
    private AtkServer* drawServer;
    private int drawCommandCount;
    private bool drawing;
    private bool disposed;
    private bool active;
    private long preDrawCalls;
    private long postDrawCalls;
    private long boundaryChecks;
    private int lastRecordedCommands;
    private string? boundaryError = "not checked";
    private int boundaryFound;
    private int boundaryDraws;
    private int boundaryFirstOther;
    private bool boundaryValid;

    internal string DiagnosticState =>
        $"active={active} addon={(addon == null ? "null" : addon->IsVisible ? "visible" : "hidden")} " +
        $"preDraw={preDrawCalls} postDraw={postDrawCalls} recorded={lastRecordedCommands} " +
        $"checks={boundaryChecks} boundary={boundaryError ?? $"found={boundaryFound} draws={boundaryDraws} firstOther={boundaryFirstOther} movedToFront={boundaryValid}"}";

    internal RestBeaconAddon(IAddonLifecycle lifecycle)
    {
        this.lifecycle = lifecycle;
        lifecycle.RegisterListener(AddonEvent.PreFinalize, InternalName, OnPreFinalize);
        lifecycle.RegisterListener(AddonEvent.PostHide, InternalName, OnPostHide);
        lifecycle.RegisterListener(AddonEvent.PreDraw, InternalName, OnPreDraw);
        lifecycle.RegisterListener(AddonEvent.PostDraw, InternalName, OnPostDraw);
    }

    private static AtkServer* CurrentServer()
    {
        var module = RaptureAtkModule.Instance();
        return module == null ? null : module->AtkServer;
    }

    private void OnPreFinalize(AddonEvent _, AddonArgs __)
    {
        addon = null;
        drawing = false;
        drawCommandCount = 0;
    }

    private void OnPostHide(AddonEvent _, AddonArgs __)
    {
        if (active && !disposed && addon != null && !addon->IsVisible)
            addon->Open(depthLayer: 0);
    }

    private void OnPreDraw(AddonEvent _, AddonArgs __)
    {
        preDrawCalls++;
        drawCommandCount = 0;
        drawServer = CurrentServer();
        drawing = true;
    }

    private void OnPostDraw(AddonEvent _, AddonArgs __)
    {
        postDrawCalls++;
        drawing = false;
        lastRecordedCommands = drawCommandCount;
        if (drawCommandCount == MaxCommands)
            boundaryError = "beacon command capacity exceeded";
    }

    // AtkServer.UICommandCount is not incremented during the addon's Draw callback on this client. The game
    // commits each entry through its draw-state function instead; record the command pointer there, while the
    // native addon is drawing. This follows Gaolbreak's CommitCommand hook without writing to game padding.
    internal void RecordCommittedCommand(AtkUICommandEntry* entry)
    {
        if (!drawing || entry == null || drawCommandCount >= MaxCommands)
            return;
        drawCommands[drawCommandCount++] = (nint)entry->Command;
    }

    internal bool IsBeaconCommand(AtkUICommand* command)
    {
        for (var i = 0; i < drawCommandCount; i++)
            if (drawCommands[i] == (nint)command) return true;
        return false;
    }

    /// <summary>Find the addon's own committed draws in the finalized command list.</summary>
    internal bool TryFindBoundary(AtkServer* server, Span<int> indices, out int entryCount, out int beaconDraws)
    {
        boundaryChecks++;
        entryCount = 0;
        beaconDraws = 0;
        if (drawing || server == null || server != drawServer || drawCommandCount == 0 || server->UICommandList == null ||
            server->UICommandCount == 0 || server->UICommandCount > 65536 || indices.Length < drawCommandCount)
        {
            boundaryError = drawing ? "incomplete addon draw" : server != drawServer ? "server mismatch" :
                drawCommandCount == 0 ? "no recorded commands" : "invalid command list";
            return false;
        }

        var found = 0;
        var firstNonBeaconDraw = -1;
        for (var i = 0; i < server->UICommandCount; i++)
        {
            var command = server->UICommandList[i].Command;
            if (command == null)
                continue;
            var mine = IsBeaconCommand(command);
            if (mine)
            {
                if (found >= indices.Length)
                {
                    drawCommandCount = 0;
                    boundaryError = "beacon entry capacity exceeded";
                    return false;
                }
                indices[found++] = i;
                if ((uint)command->Type > (uint)AtkUICommandType.ClipRect)
                    beaconDraws++;
            }
            else if ((uint)command->Type > (uint)AtkUICommandType.ClipRect && firstNonBeaconDraw < 0)
            {
                firstNonBeaconDraw = i;
            }
        }

        entryCount = found;
        var valid = found == drawCommandCount && beaconDraws > 0 && found < MaxCommands;
        boundaryError = null;
        boundaryFound = found;
        boundaryDraws = beaconDraws;
        boundaryFirstOther = firstNonBeaconDraw;
        boundaryValid = valid;
        return valid;
    }

    // Keep identity through synchronous list consumption so the coverage collector can reject beacon draws.
    // Clear only after Draw returns; pointers must never survive into another frame.
    internal void ClearFrameCommands() => drawCommandCount = 0;

    internal void SetActive(bool enabled)
    {
        if (disposed)
            return;
        if (active != enabled)
        {
            active = enabled;
            if (!enabled && addon != null)
                addon->Close(false);
        }
        if (active)
            Open();
    }

    private void Open()
    {
        if (disposed)
            return;
        if (addon != null)
        {
            if (!addon->IsVisible)
                addon->Open(depthLayer: 0);
            return;
        }
        var stage = AtkStage.Instance();
        if (stage == null || stage->RaptureAtkUnitManager == null)
            return;

        addon = IMemorySpace.GetUISpace()->Create<AtkUnitBase>();
        if (addon == null)
            return;
        var local = addon;
        using var name = new Utf8String(InternalName);
        stage->RaptureAtkUnitManager->InitializeAddon(&local, name.StringPtr, 0, null);
        if (local == null)
        {
            addon = null;
            return;
        }

        addon->UldManager.InitializeResourceRendererManager();
        addon->UldManager.ResourceFlags |= AtkUldManagerResourceFlag.Initialized;
        BuildNodes(addon);
        addon->Flags1A3 |= 0x80; // No mouse collision.
        addon->Flags1B4 |= 0x00E00000; // Do not let game visibility updates hide it.
        addon->DisableCloseOnLoadScreen = true;
        addon->DisableFocusability = true;
        addon->DisableFocusOnShow = true;
        addon->Open(depthLayer: 0);
    }

    private static void BuildNodes(AtkUnitBase* self)
    {
        var widget = UiAlloc<AtkUldWidgetInfo>(1, 16);
        self->UldManager.Objects = (AtkUldObjectInfo*)widget;
        self->UldManager.ObjectCount = 1;
        self->UldManager.ResourceFlags |= AtkUldManagerResourceFlag.ArraysAllocated;

        var textNode = IMemorySpace.GetUISpace()->Create<AtkTextNode>();
        var text = (AtkResNode*)textNode;
        text->Type = NodeType.Text;
        text->NodeFlags = NodeFlags.Visible | NodeFlags.Enabled | NodeFlags.UseDepthBasedPriority;
        text->Depth = -1f;
        textNode->SetText("Acrylic REST beacon"u8);
        self->RootNode = text;

        var nodeList = UiAlloc<Pointer<AtkResNode>>(1);
        nodeList[0] = text;
        widget->NodeList = (AtkResNode**)nodeList;
        widget->NodeCount = 1;
        self->UldManager.UpdateDrawNodeList();
        self->UldManager.LoadedState = AtkLoadState.Loaded;
        self->LoadState = AtkUnitBaseLoadState.FullyLoaded;
        self->WasLoadUldByNameCalled = true;
    }

    private static T* UiAlloc<T>(uint count = 1, ulong alignment = 8) where T : unmanaged
    {
        var size = (ulong)sizeof(T) * count;
        var memory = (T*)IMemorySpace.GetUISpace()->Malloc(size, alignment);
        if (memory != null)
            IMemorySpace.Memset(memory, 0, size);
        return memory;
    }

    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;
        lifecycle.UnregisterListener(OnPreFinalize);
        lifecycle.UnregisterListener(OnPostHide);
        lifecycle.UnregisterListener(OnPreDraw);
        lifecycle.UnregisterListener(OnPostDraw);
        if (addon != null)
            addon->Close(false);
        addon = null;
        drawCommandCount = 0;
    }
}
