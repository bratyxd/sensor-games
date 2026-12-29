using System;
using System.Globalization;
using System.IO;
using System.Text;
using BringEngine.Core.Math;
using BringEngine.Core.Memory;
using BringEngine.Rendering.Gpu;
using SensorGame.Sdk.Contracts;
using SensorGame.Sdk.Debug;
using SensorGame.Sdk.Wall;
using TargetPop.Simulation;
using TargetPop.View;
using Xunit;

namespace TargetPop.Tests;

public sealed unsafe class TargetPopSimTests
{
    public static int Main()
    {
        var suite = new TargetPopSimTests();
        int passed = 0;
        int failed = 0;

        Run(nameof(TitleStart_HitMissCombo_AndMultiplier), suite.TitleStart_HitMissCombo_AndMultiplier, ref passed, ref failed);
        Run(nameof(GoldenTarget_AwardsBonusPointsAndDoubleCombo), suite.GoldenTarget_AwardsBonusPointsAndDoubleCombo, ref passed, ref failed);
        Run(nameof(OverlayOpen_FreezesRoundAndSuppressesHits), suite.OverlayOpen_FreezesRoundAndSuppressesHits, ref passed, ref failed);
        Run(nameof(KindergartenMode_RestrictsSpawnsToLower75PercentAndEnlargesHitboxes), suite.KindergartenMode_RestrictsSpawnsToLower75PercentAndEnlargesHitboxes, ref passed, ref failed);
        Run(nameof(RoundOver_UpdatesBestScoreAndWallReplayRestarts), suite.RoundOver_UpdatesBestScoreAndWallReplayRestarts, ref passed, ref failed);
        Run(nameof(MultiHitSameTick_ProcessesAllSimultaneousBalls), suite.MultiHitSameTick_ProcessesAllSimultaneousBalls, ref passed, ref failed);
        Run(nameof(Determinism_ZeroGc_Diagnostics_AndZeroNativeLeaks), suite.Determinism_ZeroGc_Diagnostics_AndZeroNativeLeaks, ref passed, ref failed);
        Run(nameof(PlaytestRoundJson_ExecutesAndPassesAllAssertions), suite.PlaytestRoundJson_ExecutesAndPassesAllAssertions, ref passed, ref failed);
        Run(nameof(VisualRadiusEdges_RegisterAsHits_Across16x9_3x2_And_4x3), suite.VisualRadiusEdges_RegisterAsHits_Across16x9_3x2_And_4x3, ref passed, ref failed);
        Run(nameof(TitleKindergartenButton_TogglesModeAndEnforcesBounds), suite.TitleKindergartenButton_TogglesModeAndEnforcesBounds, ref passed, ref failed);
        Run(nameof(ConfigLoader_SkipsNestedObjectsArrays_AndClampsExtremeValues), suite.ConfigLoader_SkipsNestedObjectsArrays_AndClampsExtremeValues, ref passed, ref failed);

        Console.WriteLine($"TargetPop.SimTests: {passed} passed, {failed} failed.");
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
    public void TitleStart_HitMissCombo_AndMultiplier()
    {
        TargetPopTuning tuning = TargetPopTuning.Default();
        TargetPopState sim = TargetPopState.Create(in tuning, TargetPopState.DefaultSeed);
        Fix32 dt = Fix32.FromRatio(1, 60);

        Assert.Equal(TargetPopMode.Title, sim.Mode);
        Assert.Equal(0, sim.ActiveTargets);

        // Throw at wall PLAY button (0.50, 0.58)
        WallHitInput startHit = new WallHitInput
        {
            U = TargetPopSystems.PlayBtnU.ToFloat(),
            V = TargetPopSystems.PlayBtnV.ToFloat(),
            Source = WallHitSource.Lidar,
            TickOrTimestamp = 1,
        };
        SensorGameFrameInput startFrame = MakeFrame(&startHit, 1, overlayOpen: false, kindergarten: false);
        TargetPopSystems.StepFixed(ref sim, in startFrame, dt);

        Assert.Equal(TargetPopMode.Playing, sim.Mode);
        Assert.True(sim.ActiveTargets >= 3, "Initial wave should spawn at least 3 targets");

        // Land 3 consecutive hits to trigger 2x combo multiplier
        long prevScore = 0;
        for (int i = 0; i < 3; i++)
        {
            int slot = FindFirstActiveSlot(in sim);
            Assert.True(slot >= 0);

            WallHitInput hit = new WallHitInput
            {
                U = sim.Targets[slot].U.ToFloat(),
                V = sim.Targets[slot].V.ToFloat(),
                Source = WallHitSource.Lidar,
                TickOrTimestamp = (ulong)(i + 2),
            };
            SensorGameFrameInput frame = MakeFrame(&hit, 1, overlayOpen: false, kindergarten: false);
            TargetPopSystems.StepFixed(ref sim, in frame, dt);

            Assert.True(sim.Score > prevScore);
            prevScore = sim.Score;
        }

        Assert.Equal(3, sim.Hits);
        Assert.True(sim.Combo >= 3);
        Assert.True(sim.Multiplier >= 2);
        Assert.True(TargetPopSystems.TryGetMetric(in sim, "sim:score", out double metricScore));
        Assert.Equal(sim.Score, metricScore);
        Assert.True(TargetPopSystems.TryGetMetric(in sim, "sim:combo", out double metricCombo));
        Assert.Equal(sim.Combo, metricCombo);

        // Guaranteed miss in top-left corner resets combo & increments misses
        WallHitInput miss = new WallHitInput { U = 0.02f, V = 0.02f, Source = WallHitSource.Mouse, TickOrTimestamp = 10 };
        SensorGameFrameInput missFrame = MakeFrame(&miss, 1, overlayOpen: false, kindergarten: false);
        TargetPopSystems.StepFixed(ref sim, in missFrame, dt);

        Assert.Equal(1, sim.Misses);
        Assert.Equal(0, sim.Combo);
        Assert.Equal(1, sim.Multiplier);
    }

    [Fact]
    public void GoldenTarget_AwardsBonusPointsAndDoubleCombo()
    {
        TargetPopTuning tuning = TargetPopTuning.Default();
        TargetPopState sim = TargetPopState.Create(in tuning, 12345UL);
        TargetPopSystems.StartRound(ref sim, kindergarten: false);

        // Place a deterministic golden target in slot 0 and hit it directly
        sim.Targets[0] = new TargetSlot
        {
            Active = 1,
            Kind = TargetKind.Gold,
            Id = 99,
            U = Fix32.Half,
            V = Fix32.Half,
            VelU = Fix32.Zero,
            VelV = Fix32.Zero,
            RadiusU = tuning.GoldRadiusU,
            AgeSec = Fix32.Zero,
            LifetimeSec = tuning.GoldLifetimeSec,
        };

        WallHitInput hit = new WallHitInput { U = 0.50f, V = 0.50f, Source = WallHitSource.Lidar, TickOrTimestamp = 1 };
        SensorGameFrameInput frame = MakeFrame(&hit, 1, overlayOpen: false, kindergarten: false);
        TargetPopSystems.StepFixed(ref sim, in frame, Fix32.FromRatio(1, 60));

        Assert.Equal(300L, sim.Score);
        Assert.Equal(2, sim.Combo);
        Assert.Equal(1, sim.Hits);
    }

    [Fact]
    public void OverlayOpen_FreezesRoundAndSuppressesHits()
    {
        TargetPopTuning tuning = TargetPopTuning.Default();
        TargetPopState sim = TargetPopState.Create(in tuning, TargetPopState.DefaultSeed);
        TargetPopSystems.StartRound(ref sim, kindergarten: false);

        int slot = FindFirstActiveSlot(in sim);
        Assert.True(slot >= 0);

        ulong hashBefore = TargetPopSystems.ComputeStateHash(in sim);
        Fix32 timeBefore = sim.TimeRemainingSec;

        WallHitInput hit = new WallHitInput
        {
            U = sim.Targets[slot].U.ToFloat(),
            V = sim.Targets[slot].V.ToFloat(),
            Source = WallHitSource.Lidar,
            TickOrTimestamp = 5,
        };
        SensorGameFrameInput frame = MakeFrame(&hit, 1, overlayOpen: true, kindergarten: false);
        Fix32 dt = Fix32.FromRatio(1, 60);

        for (int i = 0; i < 60; i++)
        {
            TargetPopSystems.StepFixed(ref sim, in frame, dt);
        }

        Assert.Equal(0UL, sim.SimTick);
        Assert.Equal(0, sim.Hits);
        Assert.Equal(0, sim.HitsTotal);
        Assert.Equal(timeBefore, sim.TimeRemainingSec);
        Assert.Equal(hashBefore, TargetPopSystems.ComputeStateHash(in sim));
    }

    [Fact]
    public void KindergartenMode_RestrictsSpawnsToLower75PercentAndEnlargesHitboxes()
    {
        TargetPopTuning tuning = TargetPopTuning.Default();
        TargetPopState sim = TargetPopState.Create(in tuning, 77777UL);
        TargetPopSystems.StartRound(ref sim, kindergarten: true);
        Fix32 dt = Fix32.FromRatio(1, 60);

        // Pop 30 targets in Kindergarten mode and verify EVERY spawned target stays strictly inside lower 75% (v >= 0.25)
        for (int roundHit = 0; roundHit < 30; roundHit++)
        {
            for (int i = 0; i < TargetPopState.MaxTargetSlots; i++)
            {
                if (sim.Targets[i].Active == 0)
                {
                    continue;
                }

                float tv = sim.Targets[i].V.ToFloat();
                Assert.True(tv >= 0.25f && tv <= 0.94f, $"Kindergarten target V={tv:F3} outside lower 75% bounds");
                Fix32 expectedMinR = tuning.GoldRadiusU * tuning.KindergartenRadiusScale;
                Assert.True(sim.Targets[i].RadiusU >= expectedMinR, "Kindergarten hitbox radius should be enlarged");
            }

            int slot = FindFirstActiveSlot(in sim);
            Assert.True(slot >= 0);

            WallHitInput hit = new WallHitInput
            {
                U = sim.Targets[slot].U.ToFloat(),
                V = sim.Targets[slot].V.ToFloat(),
                Source = WallHitSource.Synthetic,
                TickOrTimestamp = (ulong)(roundHit + 1),
            };
            SensorGameFrameInput frame = MakeFrame(&hit, 1, overlayOpen: false, kindergarten: true);
            TargetPopSystems.StepFixed(ref sim, in frame, dt);
        }

        Assert.Equal(30, sim.Hits);
        Assert.Equal((byte)1, sim.EffectiveKindergarten);
    }

    [Fact]
    public void RoundOver_UpdatesBestScoreAndWallReplayRestarts()
    {
        TargetPopTuning tuning = TargetPopTuning.Default();
        tuning.RoundDurationSec = Fix32.FromInt(2);
        TargetPopState sim = TargetPopState.Create(in tuning, 55555UL);
        TargetPopSystems.StartRound(ref sim, kindergarten: false);
        Fix32 dt = Fix32.FromRatio(1, 60);

        // Score one hit before time expires
        int slot = FindFirstActiveSlot(in sim);
        WallHitInput hit = new WallHitInput
        {
            U = sim.Targets[slot].U.ToFloat(),
            V = sim.Targets[slot].V.ToFloat(),
            Source = WallHitSource.Lidar,
            TickOrTimestamp = 1,
        };
        SensorGameFrameInput hitFrame = MakeFrame(&hit, 1, overlayOpen: false, kindergarten: false);
        TargetPopSystems.StepFixed(ref sim, in hitFrame, dt);
        long scored = sim.Score;
        Assert.True(scored > 0);

        // Advance until 2-second round ends
        SensorGameFrameInput empty = MakeFrame(null, 0, overlayOpen: false, kindergarten: false);
        for (int t = 0; t < 130; t++)
        {
            TargetPopSystems.StepFixed(ref sim, in empty, dt);
        }

        Assert.Equal(TargetPopMode.RoundOver, sim.Mode);
        Assert.Equal(0, sim.ActiveTargets);
        Assert.Equal(scored, sim.BestScore);

        // Throw a ball at PLAY AGAIN on the wall
        WallHitInput replayHit = new WallHitInput
        {
            U = TargetPopSystems.ReplayBtnU.ToFloat(),
            V = TargetPopSystems.ReplayBtnV.ToFloat(),
            Source = WallHitSource.Lidar,
            TickOrTimestamp = 200,
        };
        SensorGameFrameInput replayFrame = MakeFrame(&replayHit, 1, overlayOpen: false, kindergarten: false);
        TargetPopSystems.StepFixed(ref sim, in replayFrame, dt);

        Assert.Equal(TargetPopMode.Playing, sim.Mode);
        Assert.Equal(0L, sim.Score);
        Assert.Equal(scored, sim.BestScore);
        Assert.True(sim.ActiveTargets >= 3);
    }

    [Fact]
    public void MultiHitSameTick_ProcessesAllSimultaneousBalls()
    {
        TargetPopTuning tuning = TargetPopTuning.Default();
        TargetPopState sim = TargetPopState.Create(in tuning, 88888UL);
        TargetPopSystems.StartRound(ref sim, kindergarten: false);

        int slotA = -1;
        int slotB = -1;
        for (int i = 0; i < TargetPopState.MaxTargetSlots; i++)
        {
            if (sim.Targets[i].Active != 0)
            {
                if (slotA < 0)
                {
                    slotA = i;
                }
                else
                {
                    slotB = i;
                    break;
                }
            }
        }

        Assert.True(slotA >= 0 && slotB >= 0);

        WallHitInput* dual = stackalloc WallHitInput[2];
        dual[0] = new WallHitInput { U = sim.Targets[slotA].U.ToFloat(), V = sim.Targets[slotA].V.ToFloat(), Source = WallHitSource.Lidar, TickOrTimestamp = 1 };
        dual[1] = new WallHitInput { U = sim.Targets[slotB].U.ToFloat(), V = sim.Targets[slotB].V.ToFloat(), Source = WallHitSource.Lidar, TickOrTimestamp = 1 };

        SensorGameFrameInput frame = MakeFrame(dual, 2, overlayOpen: false, kindergarten: false);
        TargetPopSystems.StepFixed(ref sim, in frame, Fix32.FromRatio(1, 60));

        Assert.Equal(2, sim.Hits);
        Assert.Equal(2, sim.HitsTotal);
        Assert.True(sim.Score >= 200);
    }

    [Fact]
    public void Determinism_ZeroGc_Diagnostics_AndZeroNativeLeaks()
    {
        NativeMemoryTracker.ResetStatsForTest();
        ulong hashA = RunDeterministicPass(measureGc: true, out long gcBytes, out string diagSnippet);
        ulong hashB = RunDeterministicPass(measureGc: false, out _, out _);

        Assert.Equal(hashA, hashB);
        Assert.Equal(0L, gcBytes);
        Assert.Contains("game_id=target-pop", diagSnippet, StringComparison.Ordinal);
        Assert.Contains("recent_hits=[", diagSnippet, StringComparison.Ordinal);
        Assert.Contains("state_hash=0x", diagSnippet, StringComparison.Ordinal);
        Assert.Equal(0L, NativeMemoryTracker.LiveBytes);
    }

    [Fact]
    public void PlaytestRoundJson_ExecutesAndPassesAllAssertions()
    {
        string scriptPath = ResolvePlaytestScriptPath();
        Assert.True(File.Exists(scriptPath), $"Missing playtest script at {scriptPath}");

        NativeMemoryTracker.ResetStatsForTest();
        LinearArena arena = LinearArena.Create(256 * 1024, StringId.Hash("PlaytestVerify").Value);
        try
        {
            bool loaded = PlaytestScriptSystem.LoadFromFile(scriptPath, ref arena, out PlaytestScriptData script, out string err);
            Assert.True(loaded, err);
            Assert.True(script.StepCount > 0);

            TargetPopTuning tuning = TargetPopTuning.Default();
            ulong seed = script.HasSeed != 0 ? script.Seed : TargetPopState.DefaultSeed;
            TargetPopState sim = TargetPopState.Create(in tuning, seed);
            Fix32 dt = Fix32.FromRatio(1, 60);
            RenderStats emptyStats = default;

            var adapter = new SimOnlyPluginAdapter(&sim);

            for (int i = 0; i < script.StepCount; i++)
            {
                PlaytestStep step = script.Steps[i];
                switch (step.Kind)
                {
                    case PlaytestCmdKind.WaitTicks:
                    {
                        SensorGameFrameInput empty = MakeFrame(null, 0, overlayOpen: false, kindergarten: false);
                        for (int t = 0; t < step.Ticks; t++)
                        {
                            TargetPopSystems.StepFixed(ref sim, in empty, dt);
                        }
                        break;
                    }
                    case PlaytestCmdKind.WallHit:
                    {
                        WallHitInput hit = PlaytestScriptSystem.ToWallHit(in step, sim.SimTick + 1);
                        SensorGameFrameInput frame = MakeFrame(&hit, 1, overlayOpen: false, kindergarten: false);
                        TargetPopSystems.StepFixed(ref sim, in frame, dt);
                        break;
                    }
                    case PlaytestCmdKind.AssertMetric:
                    {
                        bool ok = PlaytestScriptSystem.EvaluateAssertion(in step, adapter, in emptyStats, headless: true, out string msg);
                        Assert.True(ok, msg);
                        break;
                    }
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
        TargetPopTuning tuning = TargetPopTuning.Default();
        Fix32 centerU = Fix32.Half;
        Fix32 centerV = Fix32.Half;

        ReadOnlySpan<float> aspects = stackalloc float[] { 16f / 9f, 1.5f, 4f / 3f };
        ReadOnlySpan<Fix32> radii = stackalloc Fix32[] { tuning.CoralRadiusU, tuning.CyanRadiusU, tuning.GoldRadiusU };
        ReadOnlySpan<float> maxPulses = stackalloc float[] { 1.035f, 1.035f, 1.065f };

        for (int a = 0; a < aspects.Length; a++)
        {
            float aspect = aspects[a];
            float virtualW = virtualH * aspect;
            float targetScaleW = MathF.Min(virtualW, virtualH * 1.5f);

            for (int r = 0; r < radii.Length; r++)
            {
                Fix32 radiusU = radii[r];
                // Matches TargetPopViewSystems.SyncTargets visual diameter at full pop-in & peak pulse
                float visualRadiusPx = radiusU.ToFloat() * targetScaleW * 0.92f * maxPulses[r];
                float duEdge = visualRadiusPx / virtualW;
                float dvEdge = visualRadiusPx / virtualH;
                float diag = 0.70710678f;

                // Top, bottom, left, right, and 4 diagonal visual rims must ALL register inside circular hitbox
                Assert.True(TargetPopSystems.TryCircleDistanceSq(Fix32.FromFloat(0.5f - duEdge), centerV, centerU, centerV, radiusU, out _), $"Left rim missed (aspect={aspect:F3}, rIdx={r})");
                Assert.True(TargetPopSystems.TryCircleDistanceSq(Fix32.FromFloat(0.5f + duEdge), centerV, centerU, centerV, radiusU, out _), $"Right rim missed (aspect={aspect:F3}, rIdx={r})");
                Assert.True(TargetPopSystems.TryCircleDistanceSq(centerU, Fix32.FromFloat(0.5f - dvEdge), centerU, centerV, radiusU, out _), $"Top rim missed (aspect={aspect:F3}, rIdx={r})");
                Assert.True(TargetPopSystems.TryCircleDistanceSq(centerU, Fix32.FromFloat(0.5f + dvEdge), centerU, centerV, radiusU, out _), $"Bottom rim missed (aspect={aspect:F3}, rIdx={r})");
                Assert.True(TargetPopSystems.TryCircleDistanceSq(Fix32.FromFloat(0.5f + duEdge * diag), Fix32.FromFloat(0.5f + dvEdge * diag), centerU, centerV, radiusU, out _), $"Diagonal rim missed (aspect={aspect:F3}, rIdx={r})");
                Assert.True(TargetPopSystems.TryCircleDistanceSq(Fix32.FromFloat(0.5f - duEdge * diag), Fix32.FromFloat(0.5f - dvEdge * diag), centerU, centerV, radiusU, out _), $"Diagonal rim missed (aspect={aspect:F3}, rIdx={r})");

                // Point clearly outside the circular hitbox must miss
                Assert.False(TargetPopSystems.TryCircleDistanceSq(Fix32.FromFloat(0.5f + radiusU.ToFloat() + 0.01f), centerV, centerU, centerV, radiusU, out _));
                Assert.False(TargetPopSystems.TryCircleDistanceSq(centerU, Fix32.FromFloat(0.5f + radiusU.ToFloat() * 1.5f + 0.01f), centerU, centerV, radiusU, out _));
            }

            // Wall-hittable buttons sized proportionally at 0.92x (up to 1.025x pulse) must stay strictly inside normalized hitboxes on 16:9, 3:2, and 4:3
            AssertButtonEdgesInsideRect(TargetPopSystems.PlayBtnU, TargetPopSystems.PlayBtnV, TargetPopSystems.PlayBtnHalfW, TargetPopSystems.PlayBtnHalfH, virtualW, virtualH, maxW: 440f, maxH: 136f, pulse: 1.025f);
            AssertButtonEdgesInsideRect(TargetPopSystems.KidsBtnU, TargetPopSystems.KidsBtnV, TargetPopSystems.KidsBtnHalfW, TargetPopSystems.KidsBtnHalfH, virtualW, virtualH, maxW: 400f, maxH: 92f, pulse: 1.0f);
            AssertButtonEdgesInsideRect(TargetPopSystems.ReplayBtnU, TargetPopSystems.ReplayBtnV, TargetPopSystems.ReplayBtnHalfW, TargetPopSystems.ReplayBtnHalfH, virtualW, virtualH, maxW: 450f, maxH: 136f, pulse: 1.025f);
        }
    }

    private static void AssertButtonEdgesInsideRect(
        Fix32 cu,
        Fix32 cv,
        Fix32 halfW,
        Fix32 halfH,
        float virtualW,
        float virtualH,
        float maxW,
        float maxH,
        float pulse)
    {
        float hitW = halfW.ToFloat() * 2f * virtualW;
        float hitH = halfH.ToFloat() * 2f * virtualH;
        float visW = DetMath.Clamp(hitW * 0.92f, DetMath.Min(160f, hitW * 0.92f), maxW) * pulse;
        float visH = DetMath.Clamp(hitH * 0.92f, DetMath.Min(64f, hitH * 0.92f), maxH) * pulse;
        float du = (visW * 0.5f) / virtualW;
        float dv = (visH * 0.5f) / virtualH;
        float fcu = cu.ToFloat();
        float fcv = cv.ToFloat();

        Assert.True(TargetPopSystems.IsInsideRect(fcu - du, fcv, cu, cv, halfW, halfH));
        Assert.True(TargetPopSystems.IsInsideRect(fcu + du, fcv, cu, cv, halfW, halfH));
        Assert.True(TargetPopSystems.IsInsideRect(fcu, fcv - dv, cu, cv, halfW, halfH));
        Assert.True(TargetPopSystems.IsInsideRect(fcu, fcv + dv, cu, cv, halfW, halfH));
    }

    [Fact]
    public void TitleKindergartenButton_TogglesModeAndEnforcesBounds()
    {
        TargetPopTuning tuning = TargetPopTuning.Default();
        TargetPopState sim = TargetPopState.Create(in tuning, 424242UL);
        Fix32 dt = Fix32.FromRatio(1, 60);

        Assert.Equal(TargetPopMode.Title, sim.Mode);
        Assert.Equal((byte)0, sim.EffectiveKindergarten);

        // Hit wall KIDS MODE button -> turns Kindergarten override ON
        WallHitInput toggleHit = new WallHitInput
        {
            U = TargetPopSystems.KidsBtnU.ToFloat(),
            V = TargetPopSystems.KidsBtnV.ToFloat(),
            Source = WallHitSource.Lidar,
            TickOrTimestamp = 1,
        };
        SensorGameFrameInput toggleFrame = MakeFrame(&toggleHit, 1, overlayOpen: false, kindergarten: false);
        TargetPopSystems.StepFixed(ref sim, in toggleFrame, dt);
        Assert.Equal((byte)1, sim.KindergartenOverride);
        Assert.Equal((byte)1, sim.EffectiveKindergarten);

        // Start round via PLAY button with override active -> every target strictly inside Kindergarten bounds
        WallHitInput startHit = new WallHitInput
        {
            U = TargetPopSystems.PlayBtnU.ToFloat(),
            V = TargetPopSystems.PlayBtnV.ToFloat(),
            Source = WallHitSource.Lidar,
            TickOrTimestamp = 2,
        };
        SensorGameFrameInput startFrame = MakeFrame(&startHit, 1, overlayOpen: false, kindergarten: false);
        TargetPopSystems.StepFixed(ref sim, in startFrame, dt);
        Assert.Equal(TargetPopMode.Playing, sim.Mode);
        Assert.Equal((byte)1, sim.EffectiveKindergarten);

        for (int i = 0; i < TargetPopState.MaxTargetSlots; i++)
        {
            if (sim.Targets[i].Active == 0)
            {
                continue;
            }

            float tv = sim.Targets[i].V.ToFloat();
            Assert.True(tv >= tuning.KindergartenMinV.ToFloat() - 0.001f && tv <= tuning.KindergartenMaxV.ToFloat() + 0.001f);
        }
    }

    [Fact]
    public void ConfigLoader_SkipsNestedObjectsArrays_AndClampsExtremeValues()
    {
        TargetPopTuning def = TargetPopTuning.Default();

        // Nested objects & arrays under known keys must be skipped without leaking inner keys to top-level tuning
        const string spoofJson = """
        {
          "round_duration_sec": { "coral_points": 9999, "gold_points": 8888 },
          "max_active_targets": [1, { "cyan_points": 7777 }],
          "unknown_nested": { "coral_points": 6666, "round_duration_sec": 10 },
          "coral_points": 250
        }
        """;
        TargetPopTuning parsedSpoof = TargetPopConfigLoader.ParseOrDefault(Encoding.UTF8.GetBytes(spoofJson));
        Assert.Equal(def.RoundDurationSec, parsedSpoof.RoundDurationSec);
        Assert.Equal(def.MaxActiveTargets, parsedSpoof.MaxActiveTargets);
        Assert.Equal(def.GoldPoints, parsedSpoof.GoldPoints);
        Assert.Equal(def.CyanPoints, parsedSpoof.CyanPoints);
        Assert.Equal(250, parsedSpoof.CoralPoints);

        // Extreme out-of-range finite floats & ints must clamp cleanly without Fix32 overflow
        const string extremeJson = """
        {
          "round_duration_sec": 1e30,
          "spawn_interval_sec": -1e30,
          "coral_radius_u": 1e300,
          "cyan_drift_speed_u": -99999.5,
          "coral_points": 999999999,
          "gold_spawn_chance_pct": -50
        }
        """;
        TargetPopTuning parsedExtreme = TargetPopConfigLoader.ParseOrDefault(Encoding.UTF8.GetBytes(extremeJson));
        Assert.Equal(Fix32.FromFloat(600f), parsedExtreme.RoundDurationSec);
        Assert.Equal(Fix32.FromFloat(0.15f), parsedExtreme.SpawnIntervalSec);
        Assert.Equal(Fix32.FromFloat(0.15f), parsedExtreme.CoralRadiusU);
        Assert.Equal(Fix32.Zero, parsedExtreme.CyanDriftSpeedU);
        Assert.Equal(10000, parsedExtreme.CoralPoints);
        Assert.Equal(0, parsedExtreme.GoldSpawnChancePct);

        // Non-object root JSON safely returns defaults
        const string arrayRootJson = """[{"coral_points": 5000}]""";
        TargetPopTuning parsedArray = TargetPopConfigLoader.ParseOrDefault(Encoding.UTF8.GetBytes(arrayRootJson));
        Assert.Equal(def.CoralPoints, parsedArray.CoralPoints);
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

    private static ulong RunDeterministicPass(bool measureGc, out long gcBytes, out string diagSnippet)
    {
        GameAllocators alloc = GameAllocators.Create(persistentBytes: 256 * 1024, levelBytes: 256 * 1024, frameBytes: 128 * 1024);
        TargetPopTuning tuning = TargetPopTuning.Default();
        TargetPopState* sim = alloc.Persistent.Alloc<TargetPopState>(1, 64);
        *sim = TargetPopState.Create(in tuning, TargetPopState.DefaultSeed);

        Fix32 dt = Fix32.FromRatio(1, 60);
        Span<char> diagBuf = stackalloc char[1024];

        // Start round & warm up JIT before measuring hot-loop GC bytes
        WallHitInput startHit = new WallHitInput
        {
            U = TargetPopSystems.PlayBtnU.ToFloat(),
            V = TargetPopSystems.PlayBtnV.ToFloat(),
            Source = WallHitSource.Synthetic,
            TickOrTimestamp = 1,
        };
        SensorGameFrameInput startFrame = MakeFrame(&startHit, 1, overlayOpen: false, kindergarten: false);
        TargetPopSystems.StepFixed(ref *sim, in startFrame, dt);
        _ = TargetPopSystems.WriteDiagnostics(in *sim, diagBuf);

        long before = measureGc ? GC.GetAllocatedBytesForCurrentThread() : 0;
        int diagWritten = 0;

        for (int t = 0; t < 360; t++)
        {
            alloc.BeginFrame();
            if (t % 25 == 10)
            {
                int slot = FindFirstActiveSlot(in *sim);
                if (slot >= 0)
                {
                    WallHitInput hit = new WallHitInput
                    {
                        U = sim->Targets[slot].U.ToFloat(),
                        V = sim->Targets[slot].V.ToFloat(),
                        Source = WallHitSource.Synthetic,
                        TickOrTimestamp = (ulong)(t + 2),
                    };
                    SensorGameFrameInput frame = MakeFrame(&hit, 1, overlayOpen: false, kindergarten: false);
                    TargetPopSystems.StepFixed(ref *sim, in frame, dt);
                    continue;
                }
            }
            else if (t % 90 == 45)
            {
                WallHitInput miss = new WallHitInput { U = 0.02f, V = 0.02f, Source = WallHitSource.Mouse, TickOrTimestamp = (ulong)(t + 2) };
                SensorGameFrameInput frame = MakeFrame(&miss, 1, overlayOpen: false, kindergarten: false);
                TargetPopSystems.StepFixed(ref *sim, in frame, dt);
                continue;
            }

            SensorGameFrameInput empty = MakeFrame(null, 0, overlayOpen: false, kindergarten: false);
            TargetPopSystems.StepFixed(ref *sim, in empty, dt);

            if (t == 359)
            {
                diagWritten = TargetPopSystems.WriteDiagnostics(in *sim, diagBuf);
            }
        }

        long after = measureGc ? GC.GetAllocatedBytesForCurrentThread() : 0;
        gcBytes = after - before;
        diagSnippet = new string(diagBuf.Slice(0, diagWritten));
        ulong hash = TargetPopSystems.ComputeStateHash(in *sim);
        alloc.Dispose();
        return hash;
    }

    private static int FindFirstActiveSlot(in TargetPopState sim)
    {
        for (int i = 0; i < TargetPopState.MaxTargetSlots; i++)
        {
            if (sim.Targets[i].Active != 0)
            {
                return i;
            }
        }

        return -1;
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

    private sealed class SimOnlyPluginAdapter : ISensorGamePlugin
    {
        private readonly TargetPopState* _sim;

        public SimOnlyPluginAdapter(TargetPopState* sim) => _sim = sim;

        public SensorGameManifest GetMetadata() => new SensorGameManifest { Id = TargetPopSystems.GameId, Name = "Target Pop", Version = TargetPopSystems.GameVersion, EntryType = "TargetPop.View.TargetPopPlugin" };
        public bool Initialize(in SensorGameHostContext host, string gameRootDir) => true;
        public void StepFixed(in SensorGameFrameInput input, float dt) => TargetPopSystems.StepFixed(ref *_sim, in input, Fix32.FromRatio(1, 60));
        public void ViewSync(in SensorGameHostContext host, float alpha) { }
        public void ExtractRender(in SensorGameHostContext host, float alpha) { }
        public bool TryGetMetric(ReadOnlySpan<char> field, out double value) => TargetPopSystems.TryGetMetric(in *_sim, field, out value);
        public int WriteDiagnostics(Span<char> destination) => TargetPopSystems.WriteDiagnostics(in *_sim, destination);
        public void Shutdown(in SensorGameHostContext host) { }
    }
}
