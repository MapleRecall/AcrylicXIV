using System;
using System.Collections.Generic;
using System.Numerics;

namespace AcrylicXIV.Graphics;

internal readonly record struct WindowFadeRegion(Vector4 Rect, byte Alpha);

internal sealed class WindowFadeRegions
{
    private readonly WindowFadeRegion[] entries;

    public WindowFadeRegions(List<WindowFadeRegion> regions)
    {
        entries = regions.ToArray();
        // ClearView overwrites: ascending opacity implements MAX inside the union of the regions.
        Array.Sort(entries, static (a, b) => a.Alpha.CompareTo(b.Alpha));
    }

    public ReadOnlySpan<WindowFadeRegion> Entries => entries;

    internal static bool TryAddProtection(List<WindowFadeRegion> regions, int fadeCount, Vector4 rect)
    {
        for (var i = 0; i < fadeCount; ++i)
        {
            var fade = regions[i].Rect;
            if (rect.X < fade.Z && rect.Z > fade.X && rect.Y < fade.W && rect.W > fade.Y)
            {
                regions.Add(new WindowFadeRegion(rect, byte.MaxValue));
                return true;
            }
        }
        return false;
    }
}
