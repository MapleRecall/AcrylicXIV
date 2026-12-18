using System;
using System.Collections.Generic;
using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Component.GUI;

namespace AcrylicXIV.Graphics;

/// <summary>
/// Game-thread attribution, following Gaolbreak's AddonLayer/CommitCommand approach. Identity lives in an
/// Acrylic-owned table, never in the entry padding used by Gaolbreak. Entries are consumed in the same Draw.
/// </summary>
internal sealed unsafe class UiAddonCommandTracker : IDisposable
{
    private readonly IAddonLifecycle lifecycle;
    [Flags] private enum AddonKind { None = 0, Nameplate = 1, TargetCursor = 2, FlyText = 4 }
    private readonly Stack<AddonKind> addonStack = new();
    private readonly Dictionary<nint, AddonKind> commands = new();
    private AddonKind currentAddon;
    private bool disposed;
    internal int NamePlateCommands { get; private set; }
    internal int TargetCursorCommands { get; private set; }
    internal int FlyTextCommands { get; private set; }
    internal UiAddonCommandTracker(IAddonLifecycle lifecycle)
    {
        this.lifecycle = lifecycle;
        lifecycle.RegisterListener(AddonEvent.PreDraw, OnPreDraw);
        lifecycle.RegisterListener(AddonEvent.PostDraw, OnPostDraw);
    }

    private void OnPreDraw(AddonEvent _, AddonArgs args)
    {
        addonStack.Push(currentAddon);
        currentAddon |= args.AddonName switch
        {
            "NamePlate" => AddonKind.Nameplate,
            "_TargetCursor" => AddonKind.TargetCursor,
            "_FlyText" => AddonKind.FlyText,
            _ => AddonKind.None,
        };
    }

    private void OnPostDraw(AddonEvent _, AddonArgs __)
    {
        currentAddon = addonStack.TryPop(out var previous) ? previous : AddonKind.None;
    }

    internal void Record(AtkUICommandEntry* entry)
    {
        if (currentAddon == AddonKind.None || entry == null || entry->Command == null ||
            (uint)entry->Command->Type <= (uint)AtkUICommandType.ClipRect)
            return;
        commands[(nint)entry->Command] = currentAddon;
        if ((currentAddon & AddonKind.Nameplate) != 0) NamePlateCommands++;
        if ((currentAddon & AddonKind.TargetCursor) != 0) TargetCursorCommands++;
        if ((currentAddon & AddonKind.FlyText) != 0) FlyTextCommands++;
    }

    internal bool IsExcluded(AtkUICommand* command, in PreUiFrameState frame)
    {
        if (!commands.TryGetValue((nint)command, out var addon)) return false;
        var excluded = frame.ExcludeNameplates ? AddonKind.Nameplate | AddonKind.TargetCursor : AddonKind.None;
        if (frame.ExcludeFlyText) excluded |= AddonKind.FlyText;
        return (addon & excluded) != 0;
    }

    internal void Clear()
    {
        commands.Clear();
        addonStack.Clear();
        currentAddon = AddonKind.None;
        NamePlateCommands = 0;
        TargetCursorCommands = 0;
        FlyTextCommands = 0;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        lifecycle.UnregisterListener(OnPreDraw);
        lifecycle.UnregisterListener(OnPostDraw);
        Clear();
    }
}
