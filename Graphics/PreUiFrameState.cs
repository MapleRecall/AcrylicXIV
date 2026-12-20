using System;

namespace AcrylicXIV.Graphics;

/// <summary>
/// Game-thread state paired with one pre-UI marker, with an optional read-only fade snapshot.
/// </summary>
internal readonly record struct PreUiFrameState
{
    public long FrameId { get; init; }
    public float EffectOpacity { get; init; }
    public bool SkipEffect { get; init; }
    public bool SceneUsesToneAdjust { get; init; }
    public bool ExcludeNameplates { get; init; }
    public bool ExcludeFlyText { get; init; }
    public bool ExcludeAddons => ExcludeNameplates || ExcludeFlyText;
    public int BeaconCommandIndex { get; init; }
    public int BeaconDrawCount { get; init; }
    public WindowFadeRegions? WindowFades { get; init; }

    public static PreUiFrameState Create(bool skipEffect, float effectOpacity) => new()
    {
        SkipEffect = skipEffect,
        EffectOpacity = Math.Clamp(effectOpacity, 0f, 1f),
    };
}

internal readonly record struct PostUiFrameState(long FrameId, bool Failed);
