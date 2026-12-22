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
            TestWindowFadeRegions();
            TestDrawEnvelope(&context);
            TestAllocationFailure(&context);
            TestTransientFrameFailure(&tls);
            TestImmediateConsumption(&context);
            TestConcurrentDrain();
            TestAddonFiltering();
            TestSceneCaptureBoundary();
            Console.WriteLine("PASS: frame snapshots, allocation recovery, typed post-frame failures, immediate consumption, concurrent drain, shutdown rejection, independent addon attribution, scene capture placement.");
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

    private static void TestSceneCaptureBoundary()
    {
        const uint depth = 0x100;
        var lifecycle = new TestLifecycle();
        using var tracker = new UiAddonCommandTracker(lifecycle);
        AtkUICommand Draw(uint priority) => new() { Type = AtkUICommandType.DrawTriangleList, PriorityFlags = priority };
        var beacon = Draw(depth);
        var plainBeacon = Draw(0);
        var sentinel = new AtkUICommand { Type = AtkUICommandType.ClipMask };
        var mask = sentinel;
        var clip = new AtkUICommand { Type = AtkUICommandType.ClipRect };
        var plate = Draw(depth);
        var plate2 = Draw(depth);
        var targetPlate = Draw(0);
        var cursor = Draw(depth);
        var fly = Draw(depth);
        var window = Draw(0);
        var bubble = Draw(depth);
        var unknown = Draw(0x200);
        Record(tracker, lifecycle, "NamePlate", &plate);
        Record(tracker, lifecycle, "NamePlate", &plate2);
        Record(tracker, lifecycle, "NamePlate", &targetPlate);
        Record(tracker, lifecycle, "NamePlate", &unknown);
        Record(tracker, lifecycle, "_TargetCursor", &cursor);
        Record(tracker, lifecycle, "_FlyText", &fly);
        var frame = PreUiFrameState.Create(false, 1) with { ExcludeNameplates = true };

        void Expect(string message, int expected, in PreUiFrameState state, params nint[] commands)
        {
            var entries = new AtkUICommandEntry[commands.Length];
            for (var i = 0; i < commands.Length; i++) entries[i].Command = (AtkUICommand*)commands[i];
            var actual = SceneCaptureBoundary.Find(entries, 1, tracker, state);
            Check(actual == expected, $"{message}: expected {expected}, got {actual}");
        }

        nint b = (nint)(&beacon), s = (nint)(&sentinel), p = (nint)(&plate), p2 = (nint)(&plate2), w = (nint)(&window);
        Expect("Nameplates stayed out of the captured scene", 3, frame, b, s, p, p2, w);
        Expect("Clip state between nameplates stopped the capture", 5, frame, b, s, (nint)(&clip), p, 0, p2, (nint)(&clip), w);
        Expect("Target cursor was not treated like nameplates", 3, frame, b, s, p, (nint)(&cursor), w);
        // Ordinary UI executes after every depth-priority draw, so being earlier in the list does not matter.
        Expect("Ordinary UI ahead of the nameplates stopped the capture", 3, frame, b, s, w, p, w);
        // The sentinel must keep the depth band: behind the target's plate it would run after later depth UI.
        Expect("Capture followed an ordinary-priority nameplate", 2, frame, b, s, p, (nint)(&targetPlate), w);
        Expect("Capture moved for an ordinary-priority nameplate alone", 1, frame, b, s, (nint)(&targetPlate), w);
        Expect("Capture passed depth UI that needs coverage", 2, frame, b, s, p, (nint)(&bubble), p2);
        Expect("Capture passed leading depth UI that needs coverage", 1, frame, b, s, (nint)(&bubble), p);
        Expect("Capture passed a ClipMask", 2, frame, b, s, p, (nint)(&mask), p2);
        Expect("Capture passed a leading ClipMask", 1, frame, b, s, (nint)(&mask), p);
        Expect("Capture passed an unknown priority band", 2, frame, b, s, p, (nint)(&unknown), p2);
        Expect("Capture moved without a depth-priority beacon", 1, frame, (nint)(&plainBeacon), s, p, w);
        Expect("Capture moved without any excluded draw", 1, frame, b, s, (nint)(&clip), w);
        Expect("Capture moved past the end", 1, frame, b, s);
        Expect("Floating text setting was ignored", 2, frame, b, s, p, (nint)(&fly), p2);
        Expect("Excluded floating text stopped the capture", 4, frame with { ExcludeFlyText = true }, b, s, p, (nint)(&fly), p2, w);
        Expect("Nameplates moved the capture while allowed to blur", 1, PreUiFrameState.Create(false, 1), b, s, p, w);
    }

    private static void Record(UiAddonCommandTracker tracker, TestLifecycle lifecycle, string addon, AtkUICommand* command)
    {
        lifecycle.Emit(AddonEvent.PreDraw, addon);
        var entry = new AtkUICommandEntry { Command = command };
        tracker.Record(&entry);
        lifecycle.Emit(AddonEvent.PostDraw, addon);
    }
}
