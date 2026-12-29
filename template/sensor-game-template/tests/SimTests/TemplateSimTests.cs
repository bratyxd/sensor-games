using System;
using System.IO;
using System.Text;
using BringEngine.Core.Math;
using BringEngine.Core.Memory;
using BringEngine.Rendering.Gpu;
using GameTemplate.Simulation;
using GameTemplate.View;
using SensorGame.Sdk.Contracts;
using SensorGame.Sdk.Debug;
using SensorGame.Sdk.Wall;
using Xunit;

namespace GameTemplate.Tests;

public sealed unsafe class TemplateSimTests
{
    public static int Main()
    {
        var suite = new TemplateSimTests();
        int passed = 0;
        int failed = 0;

        Run(nameof(InitialState_AndMetrics), suite.InitialState_AndMetrics, ref passed, ref failed);
        Run(nameof(WallHit_ScoresAndRespawnsTarget), suite.WallHit_ScoresAndRespawnsTarget, ref passed, ref failed);
        Run(nameof(OverlayOpen_PausesSimulationAndSuppressesHits), suite.OverlayOpen_PausesSimulationAndSuppressesHits, ref passed, ref failed);
        Run(nameof(KindergartenMode_KeepsSpawnsInLower75Percent), suite.KindergartenMode_KeepsSpawnsInLower75Percent, ref passed, ref failed);
        Run(nameof(RoundOver_AndWallReplayButton_RestartsCleanly), suite.RoundOver_AndWallReplayButton_RestartsCleanly, ref passed, ref failed);
        Run(nameof(Determinism_ZeroGc_AndZeroNativeLeaks), suite.Determinism_ZeroGc_AndZeroNativeLeaks, ref passed, ref failed);
        Run(nameof(PlaytestRoundJson_ExecutesAndPassesAllAssertions), suite.PlaytestRoundJson_ExecutesAndPassesAllAssertions, ref passed, ref failed);
        Run(nameof(VisualRadiusEdges_RegisterAsHits_Across16x9_3x2_And_4x3), suite.VisualRadiusEdges_RegisterAsHits_Across16x9_3x2_And_4x3, ref passed, ref failed);
        Run(nameof(ConfigLoader_SkipsNestedObjectsArrays_AndClampsExtremeValues), suite.ConfigLoader_SkipsNestedObjectsArrays_AndClampsExtremeValues, ref passed, ref failed);

        Console.WriteLine($"GameTemplate.SimTests: {passed} passed, {failed} failed.");
        return failed == 0 ? 0 : 1;
    }

    private static void Run(string name, Action test, ref int passed, ref int failed)
    {
        try
        {
            test();
            passed++;
        }
        catch (Exception ex)
        {
            failed++;
            Console.Error.WriteLine($"[FAIL] {name}: {ex.Message}");
        }
    }

    [Fact]
    public void InitialState_AndMetrics()
    {
        TemplateTuning tuning = TemplateTuning.Default();
        TemplateSimState sim = TemplateSimState.Create(in tuning, seed: 42UL);

        Assert.Equal(0UL, sim.SimTick);
        Assert.Equal(TemplateMode.Playing, sim.Mode);
        Assert.Equal(0L, sim.Score);
        Assert.Equal((byte)1, sim.TargetActive);

        Assert.True(TemplateSimSystems.TryGetMetric(in sim, "sim:score", out double score));
        Assert.Equal(0.0, score);
        Assert.True(TemplateSimSystems.TryGetMetric(in sim, "active_targets", out double active));
        Assert.Equal(1.0, active);
        Assert.True(TemplateSimSystems.TryGetMetric(in sim, "time_remaining", out double timeRem));
        Assert.Equal(60.0, timeRem, 2);
    }

    [Fact]
    public void WallHit_ScoresAndRespawnsTarget()
    {
        TemplateTuning tuning = TemplateTuning.Default();
        TemplateSimState sim = TemplateSimState.Create(in tuning, seed: 1001UL);
        Fix32 dt = Fix32.FromRatio(1, 60);

        float hitU = sim.TargetU.ToFloat();
        float hitV = sim.TargetV.ToFloat();

        WallHitInput hit = new WallHitInput { U = hitU, V = hitV, Source = WallHitSource.Lidar, TickOrTimestamp = 1 };
        SensorGameFrameInput frame = MakeFrame(&hit, 1, overlayOpen: false, kindergarten: false);

        TemplateSimSystems.StepFixed(ref sim, in frame, dt);
        Assert.Equal(100L, sim.Score);
        Assert.Equal(1, sim.Hits);
        Assert.Equal(0, sim.Misses);
        Assert.Equal(1, sim.HitsTotal);

        // Fire a guaranteed miss far from the respawned target
        float missU = sim.TargetU.ToFloat() < 0.5f ? 0.96f : 0.04f;
        float missV = 0.04f;
        WallHitInput miss = new WallHitInput { U = missU, V = missV, Source = WallHitSource.Mouse, TickOrTimestamp = 2 };
        SensorGameFrameInput missFrame = MakeFrame(&miss, 1, overlayOpen: false, kindergarten: false);

        TemplateSimSystems.StepFixed(ref sim, in missFrame, dt);
        Assert.Equal(100L, sim.Score);
        Assert.Equal(1, sim.Hits);
        Assert.Equal(1, sim.Misses);
        Assert.Equal(2, sim.HitsTotal);
    }

    [Fact]
    public void OverlayOpen_PausesSimulationAndSuppressesHits()
    {
        TemplateTuning tuning = TemplateTuning.Default();
        TemplateSimState sim = TemplateSimState.Create(in tuning, seed: 2026UL);
        Fix32 dt = Fix32.FromRatio(1, 60);

        ulong hashBefore = TemplateSimSystems.ComputeStateHash(in sim);
        WallHitInput hit = new WallHitInput
        {
            U = sim.TargetU.ToFloat(),
            V = sim.TargetV.ToFloat(),
            Source = WallHitSource.Lidar,
            TickOrTimestamp = 1,
        };
        SensorGameFrameInput frame = MakeFrame(&hit, 1, overlayOpen: true, kindergarten: false);

        for (int i = 0; i < 30; i++)
        {
            TemplateSimSystems.StepFixed(ref sim, in frame, dt);
        }

        Assert.Equal(0UL, sim.SimTick);
        Assert.Equal(0L, sim.Score);
        Assert.Equal(0, sim.HitsTotal);
        Assert.Equal(hashBefore, TemplateSimSystems.ComputeStateHash(in sim));
    }

    [Fact]
    public void KindergartenMode_KeepsSpawnsInLower75Percent()
    {
        TemplateTuning tuning = TemplateTuning.Default();
        TemplateSimState sim = TemplateSimState.Create(in tuning, seed: 777UL);
        Fix32 dt = Fix32.FromRatio(1, 60);

        for (int i = 0; i < 25; i++)
        {
            WallHitInput hit = new WallHitInput
            {
                U = sim.TargetU.ToFloat(),
                V = sim.TargetV.ToFloat(),
                Source = WallHitSource.Synthetic,
                TickOrTimestamp = (ulong)(i + 1),
            };
            SensorGameFrameInput frame = MakeFrame(&hit, 1, overlayOpen: false, kindergarten: true);
            TemplateSimSystems.StepFixed(ref sim, in frame, dt);

            float spawnedV = sim.TargetV.ToFloat();
            Assert.True(spawnedV >= 0.25f && spawnedV <= 0.95f, $"Kindergarten spawn V={spawnedV:F3} outside lower 75%");
        }

        Assert.Equal(25, sim.Hits);
        Assert.Equal(2500L, sim.Score);
    }

    [Fact]
    public void RoundOver_AndWallReplayButton_RestartsCleanly()
    {
        TemplateTuning tuning = TemplateTuning.Default();
        tuning.RoundDurationSec = Fix32.FromInt(2);
        TemplateSimState sim = TemplateSimState.Create(in tuning, seed: 999UL);
        Fix32 dt = Fix32.FromRatio(1, 60);

        SensorGameFrameInput empty = MakeFrame(null, 0, overlayOpen: false, kindergarten: false);
        for (int t = 0; t < 130; t++)
        {
            TemplateSimSystems.StepFixed(ref sim, in empty, dt);
        }

        Assert.Equal(TemplateMode.RoundOver, sim.Mode);
        Assert.Equal((byte)0, sim.TargetActive);

        WallHitInput replayHit = new WallHitInput
        {
            U = TemplateSimSystems.ReplayBtnCenterU.ToFloat(),
            V = TemplateSimSystems.ReplayBtnCenterV.ToFloat(),
            Source = WallHitSource.Lidar,
            TickOrTimestamp = 200,
        };
        SensorGameFrameInput replayFrame = MakeFrame(&replayHit, 1, overlayOpen: false, kindergarten: false);
        TemplateSimSystems.StepFixed(ref sim, in replayFrame, dt);

        Assert.Equal(TemplateMode.Playing, sim.Mode);
        Assert.Equal((byte)1, sim.TargetActive);
        Assert.Equal(0L, sim.Score);
    }

    [Fact]
    public void Determinism_ZeroGc_AndZeroNativeLeaks()
    {
        NativeMemoryTracker.ResetStatsForTest();
        ulong hashA = RunDeterministicPass(measureGc: true, out long gcBytes, out int diagChars);
        ulong hashB = RunDeterministicPass(measureGc: false, out _, out _);

        Assert.Equal(hashA, hashB);
        Assert.Equal(0L, gcBytes);
        Assert.True(diagChars > 40);
        Assert.Equal(0L, NativeMemoryTracker.LiveBytes);
    }

    [Fact]
    public void PlaytestRoundJson_ExecutesAndPassesAllAssertions()
    {
        string scriptPath = ResolvePlaytestScriptPath();
        Assert.True(File.Exists(scriptPath), $"Missing playtest script at {scriptPath}");

        NativeMemoryTracker.ResetStatsForTest();
        LinearArena arena = LinearArena.Create(256 * 1024, StringId.Hash("TemplatePlaytest").Value);
        try
        {
            bool loaded = PlaytestScriptSystem.LoadFromFile(scriptPath, ref arena, out PlaytestScriptData script, out string err);
            Assert.True(loaded, err);
            Assert.True(script.StepCount > 0);

            TemplateTuning tuning = TemplateTuning.Default();
            ulong seed = script.HasSeed != 0 ? script.Seed : TemplateSimState.DefaultSeed;
            TemplateSimState sim = TemplateSimState.Create(in tuning, seed);
            Fix32 dt = Fix32.FromRatio(1, 60);
            RenderStats stats = default;
            var adapter = new SimOnlyPluginAdapter(&sim);

            for (int i = 0; i < script.StepCount; i++)
            {
                PlaytestStep step = script.Steps[i];
                if (step.Kind == PlaytestCmdKind.WaitTicks)
                {
                    SensorGameFrameInput empty = MakeFrame(null, 0, overlayOpen: false, kindergarten: false);
                    for (int t = 0; t < step.Ticks; t++)
                    {
                        TemplateSimSystems.StepFixed(ref sim, in empty, dt);
                    }
                }
                else if (step.Kind == PlaytestCmdKind.WallHit)
                {
                    WallHitInput hit = PlaytestScriptSystem.ToWallHit(in step, sim.SimTick + 1);
                    SensorGameFrameInput frame = MakeFrame(&hit, 1, overlayOpen: false, kindergarten: false);
                    TemplateSimSystems.StepFixed(ref sim, in frame, dt);
                }
                else if (step.Kind == PlaytestCmdKind.AssertMetric)
                {
                    bool ok = PlaytestScriptSystem.EvaluateAssertion(in step, adapter, in stats, headless: true, out string msg);
                    Assert.True(ok, msg);
                }
            }
        }
        finally
        {
            arena.Dispose();
        }

        Assert.Equal(0L, NativeMemoryTracker.LiveBytes);
    }

    [Fact]
    public void VisualRadiusEdges_RegisterAsHits_Across16x9_3x2_And_4x3()
    {
        const float virtualH = WallCalibration.DefaultVirtualHeight; // 720f
        TemplateTuning tuning = TemplateTuning.Default();
        Fix32 centerU = Fix32.Half;
        Fix32 centerV = Fix32.Half;

        ReadOnlySpan<float> aspects = stackalloc float[] { 16f / 9f, 1.5f, 4f / 3f };
        ReadOnlySpan<Fix32> radii = stackalloc Fix32[]
        {
            tuning.TargetRadiusU,
            tuning.TargetRadiusU * tuning.KindergartenRadiusScale,
        };

        for (int a = 0; a < aspects.Length; a++)
        {
            float aspect = aspects[a];
            float virtualW = virtualH * aspect;
            float targetScaleW = MathF.Min(virtualW, virtualH * 1.5f);

            for (int r = 0; r < radii.Length; r++)
            {
                Fix32 radiusU = radii[r];
                // Matches TemplateViewSystems.SyncView visual diameter at peak pulse (1.04x)
                float visualRadiusPx = radiusU.ToFloat() * targetScaleW * 0.92f * 1.04f;
                float duEdge = visualRadiusPx / virtualW;
                float dvEdge = visualRadiusPx / virtualH;
                float diag = 0.70710678f;

                Assert.True(TemplateSimSystems.IsHitInsideCircle(Fix32.FromFloat(0.5f - duEdge), centerV, centerU, centerV, radiusU), $"Left rim missed (aspect={aspect:F3}, rIdx={r})");
                Assert.True(TemplateSimSystems.IsHitInsideCircle(Fix32.FromFloat(0.5f + duEdge), centerV, centerU, centerV, radiusU), $"Right rim missed (aspect={aspect:F3}, rIdx={r})");
                Assert.True(TemplateSimSystems.IsHitInsideCircle(centerU, Fix32.FromFloat(0.5f - dvEdge), centerU, centerV, radiusU), $"Top rim missed (aspect={aspect:F3}, rIdx={r})");
                Assert.True(TemplateSimSystems.IsHitInsideCircle(centerU, Fix32.FromFloat(0.5f + dvEdge), centerU, centerV, radiusU), $"Bottom rim missed (aspect={aspect:F3}, rIdx={r})");
                Assert.True(TemplateSimSystems.IsHitInsideCircle(Fix32.FromFloat(0.5f + duEdge * diag), Fix32.FromFloat(0.5f + dvEdge * diag), centerU, centerV, radiusU), $"Diagonal rim missed (aspect={aspect:F3}, rIdx={r})");
                Assert.True(TemplateSimSystems.IsHitInsideCircle(Fix32.FromFloat(0.5f - duEdge * diag), Fix32.FromFloat(0.5f - dvEdge * diag), centerU, centerV, radiusU), $"Diagonal rim missed (aspect={aspect:F3}, rIdx={r})");

                // Point clearly outside the circular hitbox must miss
                Assert.False(TemplateSimSystems.IsHitInsideCircle(Fix32.FromFloat(0.5f + radiusU.ToFloat() + 0.01f), centerV, centerU, centerV, radiusU));
                Assert.False(TemplateSimSystems.IsHitInsideCircle(centerU, Fix32.FromFloat(0.5f + radiusU.ToFloat() * 1.5f + 0.01f), centerU, centerV, radiusU));
            }

            // Replay button visual extents stay strictly inside normalized hitbox on 16:9, 3:2, and 4:3
            float hitW = TemplateSimSystems.ReplayBtnHalfW.ToFloat() * 2f * virtualW;
            float hitH = TemplateSimSystems.ReplayBtnHalfH.ToFloat() * 2f * virtualH;
            float visW = DetMath.Clamp(hitW * 0.92f, DetMath.Min(160f, hitW * 0.92f), 380f);
            float visH = DetMath.Clamp(hitH * 0.92f, DetMath.Min(64f, hitH * 0.92f), 120f);
            float duBtn = (visW * 0.5f) / virtualW;
            float dvBtn = (visH * 0.5f) / virtualH;
            float rcu = TemplateSimSystems.ReplayBtnCenterU.ToFloat();
            float rcv = TemplateSimSystems.ReplayBtnCenterV.ToFloat();

            Assert.True(TemplateSimSystems.IsInsideReplayButton(rcu - duBtn, rcv));
            Assert.True(TemplateSimSystems.IsInsideReplayButton(rcu + duBtn, rcv));
            Assert.True(TemplateSimSystems.IsInsideReplayButton(rcu, rcv - dvBtn));
            Assert.True(TemplateSimSystems.IsInsideReplayButton(rcu, rcv + dvBtn));
        }
    }

    [Fact]
    public void ConfigLoader_SkipsNestedObjectsArrays_AndClampsExtremeValues()
    {
        TemplateTuning def = TemplateTuning.Default();

        // Nested objects & arrays under known keys must be skipped without leaking inner keys
        const string spoofJson = """
        {
          "round_duration_sec": { "hit_points": 9999, "ripple_lifetime_sec": 3.5 },
          "target_radius_u": [0.1, { "hit_points": 8888 }],
          "unknown_nested": { "round_duration_sec": 12, "hit_points": 7777 },
          "hit_points": 250
        }
        """;
        TemplateTuning parsedSpoof = TemplateConfigLoader.ParseOrDefault(Encoding.UTF8.GetBytes(spoofJson));
        Assert.Equal(def.RoundDurationSec, parsedSpoof.RoundDurationSec);
        Assert.Equal(def.TargetRadiusU, parsedSpoof.TargetRadiusU);
        Assert.Equal(def.RippleLifetimeSec, parsedSpoof.RippleLifetimeSec);
        Assert.Equal(250, parsedSpoof.HitPoints);

        // Extreme out-of-range floats & ints must clamp cleanly without Fix32 overflow
        const string extremeJson = """
        {
          "round_duration_sec": 1e30,
          "target_radius_u": 1e300,
          "kindergarten_radius_scale": -1e20,
          "hit_points": 999999999,
          "ripple_lifetime_sec": 1e30
        }
        """;
        TemplateTuning parsedExtreme = TemplateConfigLoader.ParseOrDefault(Encoding.UTF8.GetBytes(extremeJson));
        Assert.Equal(Fix32.FromFloat(600f), parsedExtreme.RoundDurationSec);
        Assert.Equal(Fix32.FromFloat(0.30f), parsedExtreme.TargetRadiusU);
        Assert.Equal(Fix32.FromFloat(1.0f), parsedExtreme.KindergartenRadiusScale);
        Assert.Equal(10000, parsedExtreme.HitPoints);
        Assert.Equal(5.0f, parsedExtreme.RippleLifetimeSec);

        // Non-object root JSON safely returns defaults
        const string arrayRootJson = """[{"hit_points": 5000}]""";
        TemplateTuning parsedArray = TemplateConfigLoader.ParseOrDefault(Encoding.UTF8.GetBytes(arrayRootJson));
        Assert.Equal(def.HitPoints, parsedArray.HitPoints);
    }

    private static string ResolvePlaytestScriptPath()
    {
        string dir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        for (int i = 0; i < 8; i++)
        {
            string candidate = Path.Combine(dir, "playtest", "round.json");
            if (File.Exists(candidate))
            {
                return candidate;
            }

            DirectoryInfo? parent = Directory.GetParent(dir);
            if (parent == null)
            {
                break;
            }

            dir = parent.FullName;
        }

        return Path.Combine(AppContext.BaseDirectory, "playtest", "round.json");
    }

    private sealed class SimOnlyPluginAdapter : ISensorGamePlugin
    {
        private readonly TemplateSimState* _sim;

        public SimOnlyPluginAdapter(TemplateSimState* sim) => _sim = sim;

        public SensorGameManifest GetMetadata() => new SensorGameManifest { Id = TemplateSimSystems.GameId, Name = "Sensor Game Template", Version = TemplateSimSystems.GameVersion, EntryType = "GameTemplate.View.GameTemplatePlugin" };
        public bool Initialize(in SensorGameHostContext host, string gameRootDir) => true;
        public void StepFixed(in SensorGameFrameInput input, float dt) => TemplateSimSystems.StepFixed(ref *_sim, in input, Fix32.FromRatio(1, 60));
        public void ViewSync(in SensorGameHostContext host, float alpha) { }
        public void ExtractRender(in SensorGameHostContext host, float alpha) { }
        public bool TryGetMetric(ReadOnlySpan<char> field, out double value) => TemplateSimSystems.TryGetMetric(in *_sim, field, out value);
        public int WriteDiagnostics(Span<char> destination) => TemplateSimSystems.WriteDiagnostics(in *_sim, destination);
        public void Shutdown(in SensorGameHostContext host) { }
    }

    private static ulong RunDeterministicPass(bool measureGc, out long gcBytes, out int diagChars)
    {
        GameAllocators alloc = GameAllocators.Create(persistentBytes: 256 * 1024, levelBytes: 256 * 1024, frameBytes: 128 * 1024);
        TemplateTuning tuning = TemplateTuning.Default();
        TemplateSimState* sim = alloc.Persistent.Alloc<TemplateSimState>(1, 64);
        *sim = TemplateSimState.Create(in tuning, seed: TemplateSimState.DefaultSeed);

        Fix32 dt = Fix32.FromRatio(1, 60);
        Span<char> diagBuf = stackalloc char[512];

        // Warmup 1 tick + diagnostics call so JIT / static init are excluded from hot-loop measurement
        SensorGameFrameInput warmup = MakeFrame(null, 0, overlayOpen: false, kindergarten: false);
        TemplateSimSystems.StepFixed(ref *sim, in warmup, dt);
        _ = TemplateSimSystems.WriteDiagnostics(in *sim, diagBuf);

        long before = measureGc ? GC.GetAllocatedBytesForCurrentThread() : 0;
        diagChars = 0;

        for (int t = 0; t < 240; t++)
        {
            alloc.BeginFrame();
            if (t % 30 == 10)
            {
                WallHitInput hit = new WallHitInput
                {
                    U = sim->TargetU.ToFloat(),
                    V = sim->TargetV.ToFloat(),
                    Source = WallHitSource.Synthetic,
                    TickOrTimestamp = (ulong)t,
                };
                SensorGameFrameInput frame = MakeFrame(&hit, 1, overlayOpen: false, kindergarten: false);
                TemplateSimSystems.StepFixed(ref *sim, in frame, dt);
            }
            else if (t % 45 == 20)
            {
                WallHitInput miss = new WallHitInput { U = 0.03f, V = 0.03f, Source = WallHitSource.Mouse, TickOrTimestamp = (ulong)t };
                SensorGameFrameInput frame = MakeFrame(&miss, 1, overlayOpen: false, kindergarten: false);
                TemplateSimSystems.StepFixed(ref *sim, in frame, dt);
            }
            else
            {
                SensorGameFrameInput empty = MakeFrame(null, 0, overlayOpen: false, kindergarten: false);
                TemplateSimSystems.StepFixed(ref *sim, in empty, dt);
            }

            if (t == 239)
            {
                diagChars = TemplateSimSystems.WriteDiagnostics(in *sim, diagBuf);
            }
        }

        long after = measureGc ? GC.GetAllocatedBytesForCurrentThread() : 0;
        gcBytes = after - before;
        ulong hash = TemplateSimSystems.ComputeStateHash(in *sim);
        alloc.Dispose();
        return hash;
    }

    private static SensorGameFrameInput MakeFrame(WallHitInput* hits, int count, bool overlayOpen, bool kindergarten)
    {
        HubRuntimeFlags flags = HubRuntimeFlags.Default();
        flags.OverlayOpen = (byte)(overlayOpen ? 1 : 0);
        flags.KindergartenMode = (byte)(kindergarten ? 1 : 0);

        return new SensorGameFrameInput
        {
            Input = default,
            WallHits = new WallHitSpan(hits, count),
            Calibration = WallCalibration.Default(),
            RuntimeFlags = flags,
            ViewportWidth = 1280f,
            ViewportHeight = 720f,
            HubTick = 0,
        };
    }
}
