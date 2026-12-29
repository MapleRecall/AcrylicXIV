using AcrylicXIV.Graphics;
using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Hooking;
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
            TestWindowFadeRegions();
            TestCoverageDrawHooks();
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
        first = first with { ExcludeNameplates = true, SceneUsesToneAdjust = true };
        Check(injector.QueuePreUiMarker(first), "First pre marker was rejected");
        first = first with { ExcludeNameplates = false, SceneUsesToneAdjust = false }; // Must not change the value already queued for the render thread.
        var second = PreUiFrameState.Create(true, 2);
        second = second with { ExcludeFlyText = true, SceneUsesToneAdjust = false };
        Check(injector.QueuePreUiMarker(second), "Second pre marker was rejected");
        Check(injector.TryTakePreUiFrameState(out var a) && a.ExcludeNameplates && !a.ExcludeFlyText &&
            a.EffectOpacity == 0 && a.SceneUsesToneAdjust,
            "First frame was overwritten by a later snapshot");
        Check(injector.TryTakePreUiFrameState(out var b) && b.SkipEffect && b.ExcludeFlyText &&
            b.EffectOpacity == 1 && !b.SceneUsesToneAdjust,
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

    private static void TestWindowFadeRegions()
    {
        static byte OpacityAt(WindowFadeRegions regions, float x, float y)
        {
            var alpha = byte.MaxValue;
            foreach (var region in regions.Entries)
            {
                var rect = region.Rect;
                if (x >= rect.X && x < rect.Z && y >= rect.Y && y < rect.W)
                    alpha = region.Alpha;
            }
            return alpha;
        }

        var regions = new List<WindowFadeRegion>
        {
            new(new(0, 0, 12, 12), 185),
            new(new(4, 0, 20, 12), 40),
        };
        Check(WindowFadeRegions.TryAddProtection(regions, 2, new(8, 5, 14, 14)),
            "Overlapping steady window was not protected");
        Check(!WindowFadeRegions.TryAddProtection(regions, 2, new(20, 0, 24, 12)),
            "Touching windows should not require an overlap protection write");
        var snapshot = new WindowFadeRegions(regions);
        regions.Clear();
        Check(OpacityAt(snapshot, 7, 3) == 185, "Low-alpha fade overwrote a stronger fade");
        Check(OpacityAt(snapshot, 10, 8) == 255, "Fade punched through a steady window");
        Check(OpacityAt(snapshot, 16, 8) == 40, "Fade-only region did not retain its own opacity");
        Check(OpacityAt(snapshot, 20, 8) == 255, "Adjacent pixels were dimmed");
        for (var i = 0; i < 65; i++)
            regions.Add(new WindowFadeRegion(new(i * 2, 0, i * 2 + 1, 1), 40));
        Check(OpacityAt(new WindowFadeRegions(regions), 128, 0) == 40, "Fade beyond the old cap was truncated");
        Console.WriteLine("PASS: independent fade snapshot, max-opacity overlap, steady-window preservation, no padding, no 64-region truncation.");
    }

    private static void TestCoverageDrawHooks()
    {
        var hooks = new List<Hook<Action>>();
        Hook<Action> Create(nint entry)
        {
            var hook = new Hook<Action>(entry == 11 ? 10 : entry) { FailEnable = entry == 12 };
            hooks.Add(hook);
            return hook;
        }

        using (var slot = new CoverageDrawHook<Action>(10, Create))
        {
            slot.Update(false, 20);
            Check(hooks.Count == 1 && !hooks[0].Enabled, "Disabled slot installed another entry");
            slot.Update(true, 10);
            slot.Update(true, 0);
            Check(hooks.Count == 1 && hooks[0].Enabled, "Initial entry was lost");
            slot.Update(true, 11);
            Check(hooks[1].Disposed && hooks[0].Enabled, "Resolved alias was hooked twice");
            var failed = false;
            try { slot.Update(true, 12); }
            catch (InvalidOperationException) { failed = true; }
            slot.Update(true, 12);
            Check(failed && hooks.Count == 3 && hooks[2].Disposed && hooks[0].Enabled, "Failed hook leaked or retried");
            for (var i = 0; i < 1000; ++i)
                slot.Update(true, i % 2 == 0 ? 20 : 10);
            slot.Update(true, 30);
            Check(hooks.Count == 4 && hooks[0].Enabled && hooks[3].Enabled, "Switching entries lost coverage or created duplicate hooks");
            slot.Update(false, 0);
            Check(hooks.All(h => !h.Enabled), "A coverage hook stayed enabled");
            slot.Update(true, 20);
            Check(hooks.Count == 4 && hooks[0].Enabled && hooks[3].Enabled, "Re-enable missed a draw entry");
        }
        Check(hooks.All(h => h.Disposed), "A coverage hook leaked after disposal");
        Console.WriteLine("PASS: D3D11 draw entry changes, alias handling, failed activation and hook lifetime.");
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
