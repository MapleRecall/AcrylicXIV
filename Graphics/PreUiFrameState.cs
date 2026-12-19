using System;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace AcrylicXIV.Graphics;

/// <summary>
/// Game-thread state paired with one pre-UI marker, copied through the queue without per-frame allocations.
/// </summary>
internal readonly record struct PreUiFrameState
{
    public long FrameId { get; init; }
    public float EffectOpacity { get; init; }
    public bool SkipEffect { get; init; }
    public bool ExcludeNameplates { get; init; }
    public bool ExcludeFlyText { get; init; }
    public bool ExcludeAddons => ExcludeNameplates || ExcludeFlyText;
    public int BeaconCommandIndex { get; init; }
    public int BeaconDrawCount { get; init; }
    public WindowFadeRegions WindowFades { get; init; }

    public static PreUiFrameState Create(bool skipEffect, float effectOpacity) => new()
    {
        SkipEffect = skipEffect,
        EffectOpacity = Math.Clamp(effectOpacity, 0f, 1f),
    };
}

internal readonly record struct PostUiFrameState(long FrameId, bool Failed);

/// <summary>
/// Screen rects and opacities of windows, bottom to top, starting from the first one that isn't fully opaque
/// (usually a window mid open/close animation). Empty when nothing is fading.
/// </summary>
internal struct WindowFadeRegions
{
    internal const int Capacity = 64;

    [InlineArray(Capacity)]
    private struct RectangleBuffer
    {
        private Vector4 element0;
    }

    [InlineArray(Capacity)]
    private struct ValueBuffer
    {
        private float element0;
    }

    private RectangleBuffer rectangles;
    private ValueBuffer values;

    public int Count { get; private set; }

    public bool TryAdd(Vector4 rectangle, float value)
    {
        if (Count >= Capacity)
            return false;
        rectangles[Count] = rectangle;
        values[Count] = Math.Clamp(value, 0f, 1f);
        Count++;
        return true;
    }

    public readonly int CopyTo(Span<Vector4> rectangleDestination, Span<float> valueDestination)
    {
        var count = Math.Min(Count, Math.Min(rectangleDestination.Length, valueDestination.Length));
        for (var i = 0; i < count; i++)
        {
            rectangleDestination[i] = rectangles[i];
            valueDestination[i] = values[i];
        }
        return count;
    }
}
