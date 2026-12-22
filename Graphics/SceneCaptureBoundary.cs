using System;
using FFXIVClientStructs.FFXIV.Component.GUI;

namespace AcrylicXIV.Graphics;

/// <summary>
/// Chooses where the scene capture is taken inside the finalized UI command list.
/// </summary>
/// <remarks>
/// The REST beacon has to stay first, but the capture does not have to follow it immediately. Nameplates are part
/// of what a window covers: if they are drawn after the capture they are missing from the blurred scene and stay
/// sharp through the window. Moving only the capture sentinel past them fixes that without reordering any visible
/// command.
///
/// List order alone is not execution order. The game keeps depth-priority UI (the beacon, and every nameplate
/// except the current target's) in a lower SortKey band than ordinary UI, so all of it executes first. The sentinel
/// therefore stays in the beacon's band, directly behind an excluded draw of that band.
/// </remarks>
internal static unsafe class SceneCaptureBoundary
{
    // AtkUICommandDraw's priority flags. ProcessUICommands turns these bits into Context.SortKey's band.
    private const int PriorityFlagsOffset = 0x30;
    private const uint PriorityBandMask = 0xF00;

    /// <summary>
    /// Index of the entry the sentinel at <paramref name="sentinel"/> belongs behind; <paramref name="sentinel"/>
    /// itself when it must stay where it is.
    /// </summary>
    internal static int Find(ReadOnlySpan<AtkUICommandEntry> entries, int sentinel, UiAddonCommandTracker addons,
        in PreUiFrameState frame)
    {
        var band = 0u;
        for (var i = sentinel - 1; i >= 0 && band == 0; i--)
            if (IsDraw(entries[i].Command))
                band = PriorityBand(entries[i].Command);
        if (band == 0)
            return sentinel; // The beacon is not depth-prioritized, so nothing is known about what runs before it.

        var result = sentinel;
        for (var i = sentinel + 1; i < entries.Length; i++)
        {
            var command = entries[i].Command;
            if (command == null || command->Type == AtkUICommandType.ClipRect)
                continue;
            // A ClipMask may redirect the UI, and coverage tracking for that starts at the capture.
            if (!IsDraw(command))
                break;
            var priority = PriorityBand(command);
            if (priority == 0)
                continue; // Ordinary UI executes after the whole band, wherever it is in the list.
            // A draw that needs its own coverage must never execute before the capture.
            if (priority != band || !addons.IsExcluded(command, frame))
                break;
            result = i;
        }
        return result;
    }

    private static bool IsDraw(AtkUICommand* command)
        => command != null && (uint)command->Type > (uint)AtkUICommandType.ClipRect;

    private static uint PriorityBand(AtkUICommand* command)
        => *(uint*)((byte*)command + PriorityFlagsOffset) & PriorityBandMask;
}
