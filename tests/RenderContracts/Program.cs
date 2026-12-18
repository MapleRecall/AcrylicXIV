using AcrylicXIV.Graphics;
using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Graphics.Kernel;
using FFXIVClientStructs.FFXIV.Component.GUI;
using FFXIVClientStructs.Interop;

internal static unsafe class Program
{
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static void Main()
    {
        var context = new Context { SortKey = 0xCE000001 };
        var tls = new ThreadLocals { IsInitialized = true, GraphicsKernelContext = &context };
        ThreadLocals.Current = &tls;
        try
        {
            TestFrameQueue();
            TestDrawEnvelope(&context);
            TestAllocationFailure(&context);
            TestTransientFrameFailure(&tls);
            TestImmediateConsumption(&context);
            TestConcurrentDrain();
            TestAddonFiltering();
            Console.WriteLine("PASS: frame snapshots, allocation recovery, typed post-frame failures, immediate consumption, concurrent drain, shutdown rejection, independent addon attribution.");
        }
        finally { ThreadLocals.Current = null; Context.Reset(); }
    }

    private static void TestFrameQueue()
    {
        Context.Reset();
        using var injector = new RenderPipelineInjector();
        var first = PreUiFrameState.Create(false, -1);
        first = first with { ExcludeNameplates = true };
        Check(injector.QueuePreUiMarker(first), "First pre marker was rejected");
        first = first with { ExcludeNameplates = false }; // Must not change the value already queued for the render thread.
        var second = PreUiFrameState.Create(true, 2);
        second = second with { ExcludeFlyText = true };
        Check(injector.QueuePreUiMarker(second), "Second pre marker was rejected");
        Check(injector.TryTakePreUiFrameState(out var a) && a.ExcludeNameplates && !a.ExcludeFlyText && a.EffectOpacity == 0,
            "First frame was overwritten by a later snapshot");
        Check(injector.TryTakePreUiFrameState(out var b) && b.SkipEffect && b.ExcludeFlyText && b.EffectOpacity == 1,
            "Second frame settings were not preserved");
        var drain = injector.BeginDrain();
        Check(!drain.IsCompleted, "Drain ignored queued render markers");
        injector.MarkerConsumed();
        Check(!drain.IsCompleted, "Drain completed one marker early");
        injector.MarkerConsumed();
        Check(drain.IsCompletedSuccessfully, "Drain did not complete after the last marker");
        Check(!injector.QueuePreUiMarker(first), "Shutdown accepted another pre marker");
        Check(!injector.TryTakePreUiFrameState(out _), "Rejected enqueue left an unmatched frame state");
    }

    private static void TestDrawEnvelope(Context* context)
    {
        Context.Reset();
        using var injector = new RenderPipelineInjector();
        var draw = new RenderCommandSetTarget { Type = RenderCommandType.Draw };
        Check(injector.QueueUiDraw(context, &draw, Context.Submit), "Draw envelope was rejected");
        Check(Context.Submitted.Count == 3 && Context.Submitted[1].Pointer == (nint)(&draw), "Visible draw was dropped or duplicated");
        Check(((RenderCommandSetTarget*)Context.Submitted[0].Pointer)->RenderTargetCount == RenderPipelineInjector.UiCoverageDrawBeginMarker &&
              ((RenderCommandSetTarget*)Context.Submitted[2].Pointer)->RenderTargetCount == RenderPipelineInjector.UiCoverageDrawEndMarker,
            "Begin/draw/end order changed");
        Check(Context.Submitted.All(item => item.SortKey == context->SortKey), "Coverage markers left the draw's depth band");
        var drain = injector.BeginDrain();
        injector.MarkerConsumed();
        Check(!drain.IsCompleted, "End marker was not counted");
        injector.MarkerConsumed();
        Check(drain.IsCompletedSuccessfully, "Coverage markers did not drain");
        Context.Submitted.Clear();
        Check(!injector.QueueUiDraw(context, &draw, Context.Submit) && Context.Submitted.Count == 1,
            "Shutdown must preserve exactly one visible draw without adding markers");
    }

    private static void TestAllocationFailure(Context* context)
    {
        Context.Reset();
        using var injector = new RenderPipelineInjector();
        Context.FailAllocationAt = 2;
        var draw = new RenderCommandSetTarget { Type = RenderCommandType.Draw };
        Check(!injector.QueueUiDraw(context, &draw, Context.Submit), "Missing end allocation was not reported");
        Check(Context.Submitted.Count == 1 && Context.Submitted[0].Pointer == (nint)(&draw),
            "Partial allocation must not queue an unpaired capture marker or duplicate the visible draw");
        Check(injector.BeginDrain().IsCompletedSuccessfully, "Rejected envelope leaked a pending marker");
    }

    private static void TestTransientFrameFailure(ThreadLocals* tls)
    {
        Context.Reset();
        using var injector = new RenderPipelineInjector();
        var frame = PreUiFrameState.Create(false, 1) with { FrameId = 1 };
        tls->IsInitialized = false;
        Check(!injector.QueuePreUiMarker(frame), "Uninitialized TLS accepted a marker");
        tls->IsInitialized = true;
        Context.FailAllocationAt = 1;
        Check(!injector.QueuePreUiMarker(frame), "Failed native allocation accepted a marker");
        Context.FailAllocationAt = 0;
        Check(injector.QueuePreUiMarker(frame), "Transient failure permanently disabled capture");
        Check(injector.QueuePostUiMarker(1, true), "Failed frame lost its post snapshot");
        Check(injector.QueuePreUiMarker(frame with { FrameId = 2 }) && injector.QueuePostUiMarker(2, false),
            "Following frame did not recover");
        Check(injector.TryTakePreUiFrameState(out var pre) && pre.FrameId == 1 &&
            injector.TryTakePostUiFrameState(out var post) && post.FrameId == 1 && post.Failed,
            "Failure was not paired with its own frame");
        Check(injector.TryTakePreUiFrameState(out pre) && pre.FrameId == 2 &&
            injector.TryTakePostUiFrameState(out post) && post.FrameId == 2 && !post.Failed,
            "Failure leaked into the next frame");
        var drain = injector.BeginDrain();
        for (var i = 0; i < 4; i++) injector.MarkerConsumed();
        Check(drain.IsCompletedSuccessfully && !injector.QueuePostUiMarker(3, false),
            "Frame marker drain or shutdown rejection failed");
    }

    private static void TestImmediateConsumption(Context* context)
    {
        Context.Reset();
        using var injector = new RenderPipelineInjector();
        var draw = new RenderCommandSetTarget { Type = RenderCommandType.Draw };
        Check(injector.QueueUiDraw(context, &draw, (ctx, command) =>
        {
            Context.Submit(ctx, command);
            if (((RenderCommandSetTarget*)command)->Type == RenderCommandType.SetTarget)
                injector.MarkerConsumed();
        }), "Immediate render consumption rejected envelope");
        Check(injector.BeginDrain().IsCompletedSuccessfully,
            "Pending count was published after a marker became visible");
    }

    private static void TestConcurrentDrain()
    {
        Context.Reset();
        using (var empty = new RenderPipelineInjector())
            Check(empty.BeginDrain().IsCompletedSuccessfully, "Empty queue did not drain immediately");
        using (var consumed = new RenderPipelineInjector())
        {
            Check(consumed.QueuePostUiMarker(1, false), "Drain setup failed");
            consumed.MarkerConsumed();
            Check(consumed.BeginDrain().IsCompletedSuccessfully,
                "Already consumed queue did not drain immediately");
        }
        for (var iteration = 0; iteration < 256; iteration++)
        {
            Context.Reset();
            using var injector = new RenderPipelineInjector();
            Check(injector.QueuePostUiMarker(1, false), "Concurrent drain setup failed");
            using var start = new ManualResetEventSlim();
            var consumer = Task.Run(() =>
            {
                start.Wait();
                injector.MarkerConsumed();
            });
            start.Set();
            var drain = injector.BeginDrain();
            Check(consumer.Wait(TimeSpan.FromSeconds(5)) && drain.Wait(TimeSpan.FromSeconds(5)),
                "Drain raced the final marker decrement");
        }
    }

    private static void TestAddonFiltering()
    {
        var lifecycle = new TestLifecycle();
        using var tracker = new UiAddonCommandTracker(lifecycle);
        var name = new AtkUICommand { Type = AtkUICommandType.DrawTriangleList };
        var cursor = name;
        var fly = name;
        var nested = name;
        var clip = new AtkUICommand { Type = AtkUICommandType.ClipRect };
        Record(tracker, lifecycle, "NamePlate", &name);
        Record(tracker, lifecycle, "_TargetCursor", &cursor);
        Record(tracker, lifecycle, "_FlyText", &fly);
        for (var flags = 0; flags < 4; flags++)
        {
            var frame = PreUiFrameState.Create(false, 1);
            frame = frame with { ExcludeNameplates = (flags & 1) != 0, ExcludeFlyText = (flags & 2) != 0 };
            Check(tracker.IsExcluded(&name, frame) == frame.ExcludeNameplates &&
                  tracker.IsExcluded(&cursor, frame) == frame.ExcludeNameplates &&
                  tracker.IsExcluded(&fly, frame) == frame.ExcludeFlyText,
                "Independent exclusions contaminated one another");
        }
        lifecycle.Emit(AddonEvent.PreDraw, "_FlyText");
        lifecycle.Emit(AddonEvent.PreDraw, "NestedChild");
        var entry = new AtkUICommandEntry { Command = &nested };
        tracker.Record(&entry);
        entry.Command = &clip;
        tracker.Record(&entry);
        lifecycle.Emit(AddonEvent.PostDraw, "NestedChild");
        lifecycle.Emit(AddonEvent.PostDraw, "_FlyText");
        var enabled = PreUiFrameState.Create(false, 1);
        enabled = enabled with { ExcludeFlyText = true };
        Check(tracker.IsExcluded(&nested, enabled) && !tracker.IsExcluded(&clip, enabled), "Nested attribution or clip-state handling failed");
        tracker.Clear();
        Check(!tracker.IsExcluded(&fly, enabled) && !tracker.IsExcluded(&nested, enabled), "Stale command addresses survived Draw");
        tracker.Dispose();
        Check(lifecycle.ListenerCount == 0, "Addon callbacks leaked after disposal");
    }

    private static void Record(UiAddonCommandTracker tracker, TestLifecycle lifecycle, string addon, AtkUICommand* command)
    {
        lifecycle.Emit(AddonEvent.PreDraw, addon);
        var entry = new AtkUICommandEntry { Command = command };
        tracker.Record(&entry);
        lifecycle.Emit(AddonEvent.PostDraw, addon);
    }
}
