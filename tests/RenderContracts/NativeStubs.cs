// Deterministic command recording and addon callbacks for CPU contract tests. These are deliberately not
// ABI or GPU emulation; the production sources are compiled unchanged against this small test surface.
using System.Runtime.InteropServices;

namespace Dalamud.Hooking
{
    public sealed class Hook<T>(nint address) : IDisposable where T : Delegate
    {
        public nint Address => address;
        public bool Enabled { get; private set; }
        public bool Disposed { get; private set; }
        public bool FailEnable { get; init; }
        public void Enable()
        {
            if (FailEnable || Enabled || Disposed) throw new InvalidOperationException();
            Enabled = true;
        }
        public void Disable() => Enabled = false;
        public void Dispose() { Disable(); Disposed = true; }
    }
}

namespace Dalamud.Game.Addon.Lifecycle
{
    public enum AddonEvent { PreDraw, PostDraw }
}

namespace Dalamud.Game.Addon.Lifecycle.AddonArgTypes
{
    public sealed class AddonArgs(string name) { public string AddonName => name; }
}

namespace Dalamud.Plugin.Services
{
    using Dalamud.Game.Addon.Lifecycle;
    using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
    public interface IAddonLifecycle
    {
        void RegisterListener(AddonEvent evt, Action<AddonEvent, AddonArgs> callback);
        void UnregisterListener(Action<AddonEvent, AddonArgs> callback);
    }
    public sealed class TestLifecycle : IAddonLifecycle
    {
        private readonly Dictionary<AddonEvent, Action<AddonEvent, AddonArgs>> callbacks = new();
        public int ListenerCount => callbacks.Count;
        public void RegisterListener(AddonEvent evt, Action<AddonEvent, AddonArgs> callback) => callbacks.Add(evt, callback);
        public void UnregisterListener(Action<AddonEvent, AddonArgs> callback)
        {
            foreach (var evt in callbacks.Keys.ToArray())
                if (callbacks[evt] == callback) callbacks.Remove(evt);
        }
        public void Emit(AddonEvent evt, string name) => callbacks[evt](evt, new AddonArgs(name));
    }
}

namespace FFXIVClientStructs.FFXIV.Component.GUI
{
    public enum AtkUICommandType : uint { ClipMask = 1, ClipRect = 2, DrawTriangleList = 0x20 }
    public struct AtkUICommand { public AtkUICommandType Type; }
    public unsafe struct AtkUICommandEntry { public AtkUICommand* Command; }
}

namespace FFXIVClientStructs.FFXIV.Client.Graphics.Kernel
{
    public sealed class Address { public nint Value = 1; }
    public enum RenderCommandType { SetTarget, Draw = 5 }
    [StructLayout(LayoutKind.Explicit, Size = 0x40)]
    public struct RenderCommandSetTarget
    {
        [FieldOffset(0)] public RenderCommandType Type;
        [FieldOffset(4)] public int RenderTargetCount;
    }
    public unsafe struct Context
    {
        public uint SortKey;
        public static class Addresses
        {
            public static readonly Address AllocateCommand = new();
            public static readonly Address PushBackCommand = new();
        }
        public static class Delegates { public unsafe delegate void PushBackCommand(Context* context, void* command); }
        public static readonly List<(nint Pointer, uint SortKey)> Submitted = new();
        private static readonly List<nint> allocations = new();
        public static int AllocationCalls;
        public static int FailAllocationAt;
        public void* AllocateCommand(ulong size)
        {
            if (++AllocationCalls == FailAllocationAt) return null;
            var ptr = NativeMemory.AllocZeroed((nuint)size);
            allocations.Add((nint)ptr);
            return ptr;
        }
        public void PushBackCommand(void* command) => Submitted.Add(((nint)command, SortKey));
        public static void Submit(Context* context, void* command) => context->PushBackCommand(command);
        public static void Reset()
        {
            Submitted.Clear();
            foreach (var ptr in allocations) NativeMemory.Free((void*)ptr);
            allocations.Clear();
            AllocationCalls = FailAllocationAt = 0;
        }
    }
}

namespace FFXIVClientStructs.Interop
{
    using FFXIVClientStructs.FFXIV.Client.Graphics.Kernel;
    public unsafe struct ThreadLocals
    {
        public bool IsInitialized;
        public Context* GraphicsKernelContext;
        public static ThreadLocals* Current;
        public static class Addresses { public static readonly Address NtCurrentTeb = new(); }
        public static ThreadLocals* ThreadLocalInstance() => Current;
    }
}
