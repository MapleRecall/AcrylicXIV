using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using FFXIVClientStructs.FFXIV.Client.Graphics.Kernel;
using FFXIVClientStructs.Interop;

namespace AcrylicXIV.Graphics;

/// <summary>
/// Queues sentinel render commands for <see cref="RenderHooks"/> to consume on the render thread.
/// </summary>
internal sealed unsafe class RenderPipelineInjector : IDisposable
{
    internal const int BlurMarker = 0x1B70;
    internal const int PostUiMarker = 0x1B71;
    internal const int UiCoverageDrawBeginMarker = 0x1B72;
    internal const int UiCoverageDrawEndMarker = 0x1B73;

    private readonly object markerLock = new();
    private readonly Queue<PreUiFrameState> preUiFrameStates = new(8);
    private readonly Queue<PostUiFrameState> postUiFrameStates = new(8);
    private TaskCompletionSource<bool>? drainCompletion;
    private int pendingMarkers;
    private volatile bool acceptingMarkers = true;
    private bool disposed;

    public bool Available =>
        !disposed &&
        ThreadLocals.Addresses.NtCurrentTeb.Value != 0 &&
        Context.Addresses.AllocateCommand.Value != 0 &&
        Context.Addresses.PushBackCommand.Value != 0;

    /// <summary>
    /// Must run on the command-recording thread so the marker uses that thread's graphics context.
    /// </summary>
    public bool QueuePostUiMarker(long frameId, bool failed)
        => QueueMarkerCore(PostUiMarker, postUiFrameStates, new PostUiFrameState(frameId, failed));

    internal bool QueueUiDraw(Context* context, void* drawCommand, Context.Delegates.PushBackCommand submit)
    {
        lock (markerLock)
        {
            // Allocate the complete envelope before submitting anything. A missing end marker must never
            // leave capture enabled for an unrelated world draw. The visible command is always submitted once.
            if (!acceptingMarkers || !Available || context == null)
            {
                submit(context, drawCommand);
                return false;
            }
            var begin = (RenderCommandSetTarget*)context->AllocateCommand((ulong)sizeof(RenderCommandSetTarget));
            var end = (RenderCommandSetTarget*)context->AllocateCommand((ulong)sizeof(RenderCommandSetTarget));
            if (begin == null || end == null)
            {
                submit(context, drawCommand);
                return false;
            }
            *begin = default;
            *end = default;
            begin->Type = end->Type = RenderCommandType.SetTarget;
            begin->RenderTargetCount = UiCoverageDrawBeginMarker;
            end->RenderTargetCount = UiCoverageDrawEndMarker;
            var sortKey = context->SortKey;
            Interlocked.Add(ref pendingMarkers, 2);
            submit(context, begin);
            try { submit(context, drawCommand); }
            finally
            {
                var afterKey = context->SortKey;
                context->SortKey = sortKey;
                submit(context, end);
                context->SortKey = afterKey;
            }
            return true;
        }
    }

    /// <summary>
    /// Queue a pre-UI marker together with its matching frame state. Both sides use <c>markerLock</c>, so
    /// the render thread cannot consume the native command before its state has been enqueued.
    /// </summary>
    public bool QueuePreUiMarker(PreUiFrameState frameState)
        => QueueMarkerCore(BlurMarker, preUiFrameStates, frameState);

    private bool QueueMarkerCore<T>(int sentinel, Queue<T> states, T frameState) where T : struct
    {
        lock (markerLock)
        {
            if (!acceptingMarkers || !Available)
                return false;

            var threadLocals = ThreadLocals.ThreadLocalInstance();
            if (threadLocals == null || !threadLocals->IsInitialized)
                return false;
            var context = threadLocals->GraphicsKernelContext;
            if (context == null)
                return false;

            var command = (RenderCommandSetTarget*)context->AllocateCommand((ulong)sizeof(RenderCommandSetTarget));
            if (command == null)
                return false;

            *command = default;
            command->Type = RenderCommandType.SetTarget;
            command->RenderTargetCount = sentinel;

            // Ensure any managed allocation happens before the irreversible native queue operation. The render
            // thread blocks on markerLock until both the pending count and matching frame state are visible.
            states.EnsureCapacity(states.Count + 1);
            states.Enqueue(frameState);
            Interlocked.Increment(ref pendingMarkers);
            context->PushBackCommand(command);
            return true;
        }
    }

    public bool TryTakePreUiFrameState(out PreUiFrameState frameState)
        => TryTakeFrameState(preUiFrameStates, out frameState);

    public bool TryTakePostUiFrameState(out PostUiFrameState frameState)
        => TryTakeFrameState(postUiFrameStates, out frameState);

    private bool TryTakeFrameState<T>(Queue<T> states, out T frameState) where T : struct
    {
        lock (markerLock)
        {
            if (states.Count == 0)
            {
                frameState = default;
                return false;
            }

            frameState = states.Dequeue();
            return true;
        }
    }

    public Task BeginDrain()
    {
        lock (markerLock)
        {
            acceptingMarkers = false;
            // Publish shutdown before reading the count: the final consumer can otherwise see the old flag
            // and skip completion while this thread still observes a pending marker.
            Thread.MemoryBarrier();
            if (Volatile.Read(ref pendingMarkers) == 0)
                return Task.CompletedTask;

            drainCompletion ??= new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            return drainCompletion.Task;
        }
    }

    public void MarkerConsumed()
    {
        var remaining = Interlocked.Decrement(ref pendingMarkers);
        if (remaining < 0)
            throw new InvalidOperationException("A render marker was consumed without a matching enqueue.");
        if (remaining != 0 || acceptingMarkers) return;
        lock (markerLock)
        {
            if (Volatile.Read(ref pendingMarkers) == 0)
                drainCompletion?.TrySetResult(true);
        }
    }

    public void Dispose()
    {
        lock (markerLock)
        {
            acceptingMarkers = false;
            disposed = true;
            preUiFrameStates.Clear();
            postUiFrameStates.Clear();
        }
    }
}
