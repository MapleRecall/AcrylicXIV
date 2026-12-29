using System;
using Dalamud.Hooking;

namespace AcrylicXIV.Graphics;

/// <summary>Tracks the draw and post-flush entry points of one D3D11 context slot.</summary>
internal sealed class CoverageDrawHook<T>(nint entry, Func<nint, Hook<T>> create) : IDisposable where T : Delegate
{
    private readonly Hook<T> initial = create(entry);
    private Hook<T>? alternate;
    private nint attemptedEntry;
    private bool enabled;

    public void Update(bool enable, nint current)
    {
        if (enabled != enable)
        {
            if (enable)
            {
                initial.Enable();
                try { alternate?.Enable(); }
                catch
                {
                    initial.Disable();
                    throw;
                }
            }
            else
            {
                alternate?.Disable();
                initial.Disable();
            }
            enabled = enable;
        }

        // Dalamud can resolve a jump, so compare both the raw slot and the actual hook address.
        if (!enable || alternate != null || current == 0 || current == entry ||
            current == initial.Address || current == attemptedEntry) return;

        attemptedEntry = current;
        var candidate = create(current);
        try
        {
            if (candidate.Address == initial.Address) return;
            candidate.Enable();
            alternate = candidate;
        }
        finally
        {
            if (alternate == null) candidate.Dispose();
        }
    }

    public void Dispose()
    {
        alternate?.Dispose();
        initial.Dispose();
    }
}
