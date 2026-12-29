using System;
using System.Runtime.CompilerServices;
using BringEngine.Core.Math;
using BringEngine.Simulation.Input;
using SensorGame.Sdk.Contracts;
using SensorGame.Sdk.Debug;
using SensorGame.Sdk.Wall;

namespace GameTemplate.Simulation;

/// <summary>
/// Pure deterministic simulation systems for the canonical Sensor Game Template.
/// Strictly isolated from presentation, rendering, audio, and hardware I/O.
/// </summary>
public static unsafe class TemplateSimSystems
{
    public const string GameId = "sensor-game-template";
    public const string GameVersion = "0.1.0";

    // Wall aspect ratio used to keep circular physical hitboxes round on a 3.0m x 2.0m wall (3:2)
    private static readonly Fix32 WallAspect = Fix32.FromFloat(1.5f);

    // Replay button normalized rect on RoundOver (lower center of wall)
    public static readonly Fix32 ReplayBtnCenterU = Fix32.Half;
    public static readonly Fix32 ReplayBtnCenterV = Fix32.FromFloat(0.72f);
    public static readonly Fix32 ReplayBtnHalfW = Fix32.FromFloat(0.18f);
    public static readonly Fix32 ReplayBtnHalfH = Fix32.FromFloat(0.10f);

    public static void StartRound(ref TemplateSimState sim, bool kindergartenMode)
    {
        sim.Mode = TemplateMode.Playing;
        sim.KindergartenActive = (byte)(kindergartenMode ? 1 : 0);
        sim.TimeRemainingSec = sim.Tuning.RoundDurationSec;
        sim.Score = 0;
        sim.Hits = 0;
        sim.Misses = 0;
        sim.TargetActive = 1;
        sim.TargetU = Fix32.Half;
        sim.TargetV = kindergartenMode ? Fix32.FromFloat(0.62f) : Fix32.FromFloat(0.55f);
        sim.TargetRadiusU = ComputeEffectiveRadius(in sim.Tuning, kindergartenMode);
        PushEvent(ref sim, TemplateSimEventKind.RoundStarted, 0.5f, 0.5f, 0);
    }

    public static void StepFixed(ref TemplateSimState sim, in SensorGameFrameInput input, Fix32 dt)
    {
        // Always pause simulation and suppress wall hits when Hub's common overlay is open
        if (input.RuntimeFlags.IsOverlayOpen)
        {
            return;
        }

        sim.SimTick++;
        bool kindergarten = input.RuntimeFlags.IsKindergartenMode;
        sim.KindergartenActive = (byte)(kindergarten ? 1 : 0);
        sim.TargetRadiusU = ComputeEffectiveRadius(in sim.Tuning, kindergarten);

        ReadOnlySpan<WallHitInput> hits = input.Hits;

        if (sim.Mode == TemplateMode.Playing)
        {
            if (sim.TimeRemainingSec > Fix32.Zero)
            {
                sim.TimeRemainingSec -= dt;
                if (sim.TimeRemainingSec <= Fix32.Zero)
                {
                    sim.TimeRemainingSec = Fix32.Zero;
                    sim.Mode = TemplateMode.RoundOver;
                    sim.TargetActive = 0;
                    PushEvent(ref sim, TemplateSimEventKind.RoundEnded, 0.5f, 0.5f, (int)sim.Score);
                    return;
                }
            }

            // Process every WallHitInput arriving on this tick in deterministic order
            for (int i = 0; i < hits.Length; i++)
            {
                ref readonly WallHitInput hit = ref hits[i];
                RecordHit(ref sim, in hit);
                ProcessPlayingHit(ref sim, in hit, kindergarten);
            }
        }
        else if (sim.Mode == TemplateMode.RoundOver)
        {
            bool restartRequested = input.Input.IsKeyPressed(KeyCode.Space) ||
                                    input.Input.IsKeyPressed(KeyCode.Return) ||
                                    input.Input.IsAnyGamepadButtonPressed(GamepadButton.South);

            for (int i = 0; i < hits.Length; i++)
            {
                ref readonly WallHitInput hit = ref hits[i];
                RecordHit(ref sim, in hit);
                if (IsInsideReplayButton(hit.U, hit.V))
                {
                    restartRequested = true;
                }
                else
                {
                    PushEvent(ref sim, TemplateSimEventKind.WallMiss, hit.U, hit.V, 0);
                }
            }

            if (restartRequested)
            {
                StartRound(ref sim, kindergarten);
            }
        }
    }

    private static void ProcessPlayingHit(ref TemplateSimState sim, in WallHitInput hit, bool kindergarten)
    {
        Fix32 hu = Fix32.Clamp(Fix32.FromFloat(hit.U), Fix32.Zero, Fix32.One);
        Fix32 hv = Fix32.Clamp(Fix32.FromFloat(hit.V), Fix32.Zero, Fix32.One);

        if (sim.TargetActive != 0 && IsHitInsideCircle(hu, hv, sim.TargetU, sim.TargetV, sim.TargetRadiusU))
        {
            sim.Hits++;
            sim.Score += sim.Tuning.HitPoints;
            PushEvent(ref sim, TemplateSimEventKind.TargetHit, hit.U, hit.V, sim.Tuning.HitPoints);
            SpawnNextTarget(ref sim, kindergarten);
        }
        else
        {
            sim.Misses++;
            PushEvent(ref sim, TemplateSimEventKind.WallMiss, hit.U, hit.V, 0);
        }
    }

    private static void SpawnNextTarget(ref TemplateSimState sim, bool kindergarten)
    {
        Fix32 minU = sim.Tuning.SpawnMinU;
        Fix32 maxU = sim.Tuning.SpawnMaxU;
        Fix32 minV = kindergarten ? sim.Tuning.KindergartenMinV : sim.Tuning.SpawnMinV;
        Fix32 maxV = kindergarten ? sim.Tuning.KindergartenMaxV : sim.Tuning.SpawnMaxV;

        Fix32 prevU = sim.TargetU;
        Fix32 prevV = sim.TargetV;
        Fix32 minSep = Fix32.FromFloat(0.18f);

        Fix32 chosenU = sim.Rng.NextFix32Range(minU, maxU);
        Fix32 chosenV = sim.Rng.NextFix32Range(minV, maxV);
        for (int attempt = 0; attempt < 6; attempt++)
        {
            if (!IsHitInsideCircle(chosenU, chosenV, prevU, prevV, minSep))
            {
                break;
            }

            chosenU = sim.Rng.NextFix32Range(minU, maxU);
            chosenV = sim.Rng.NextFix32Range(minV, maxV);
        }

        sim.TargetU = chosenU;
        sim.TargetV = chosenV;
        sim.TargetActive = 1;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsHitInsideCircle(Fix32 hu, Fix32 hv, Fix32 cu, Fix32 cv, Fix32 radiusU)
    {
        Fix32 du = (hu - cu) * WallAspect;
        Fix32 dv = hv - cv;
        Fix32 rScaled = radiusU * WallAspect;
        long distSq = (long)du.Raw * du.Raw + (long)dv.Raw * dv.Raw;
        long radSq = (long)rScaled.Raw * rScaled.Raw;
        return distSq <= radSq;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsInsideReplayButton(float u, float v)
    {
        Fix32 fu = Fix32.FromFloat(u);
        Fix32 fv = Fix32.FromFloat(v);
        return Fix32.Abs(fu - ReplayBtnCenterU) <= ReplayBtnHalfW &&
               Fix32.Abs(fv - ReplayBtnCenterV) <= ReplayBtnHalfH;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Fix32 ComputeEffectiveRadius(in TemplateTuning tuning, bool kindergarten) =>
        kindergarten ? tuning.TargetRadiusU * tuning.KindergartenRadiusScale : tuning.TargetRadiusU;

    private static void RecordHit(ref TemplateSimState sim, in WallHitInput hit)
    {
        sim.HitsTotal++;
        WallHitInput stamped = hit;
        if (stamped.TickOrTimestamp == 0)
        {
            stamped.TickOrTimestamp = sim.SimTick;
        }

        sim.RecentHits.PushOverwriteOldest(in stamped);
    }

    private static void PushEvent(ref TemplateSimState sim, TemplateSimEventKind kind, float u, float v, int points)
    {
        int idx = (int)(sim.EventWriteSeq % TemplateSimState.EventRingCapacity);
        sim.Events[idx] = new TemplateSimEvent
        {
            Kind = kind,
            U = u,
            V = v,
            Points = points,
            Tick = sim.SimTick,
        };
        sim.EventWriteSeq++;
    }

    /// <summary>
    /// Bit-exact FNV-1a 64-bit hash over all deterministic simulation fields for SimTests regression verification.
    /// </summary>
    public static ulong ComputeStateHash(in TemplateSimState sim)
    {
        ulong h = 14695981039346656037UL;
        MixU64(ref h, sim.Seed);
        MixU64(ref h, sim.SimTick);
        MixU64(ref h, (ulong)sim.Mode);
        MixU64(ref h, sim.KindergartenActive);
        MixU64(ref h, sim.TargetActive);
        MixU64(ref h, (uint)sim.TimeRemainingSec.Raw);
        MixU64(ref h, (uint)sim.TargetU.Raw);
        MixU64(ref h, (uint)sim.TargetV.Raw);
        MixU64(ref h, (uint)sim.TargetRadiusU.Raw);
        MixU64(ref h, (ulong)sim.Score);
        MixU64(ref h, (uint)sim.Hits);
        MixU64(ref h, (uint)sim.Misses);
        MixU64(ref h, (uint)sim.HitsTotal);
        MixU64(ref h, sim.Rng.S0);
        MixU64(ref h, sim.Rng.S1);
        MixU64(ref h, sim.Rng.S2);
        MixU64(ref h, sim.Rng.S3);
        return h;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void MixU64(ref ulong hash, ulong value)
    {
        hash ^= value;
        hash *= 1099511628211UL;
    }

    /// <summary>
    /// Zero-reflection metric lookup accepting both bare keys (<c>"score"</c>) and <c>"sim:score"</c> prefixed keys.
    /// </summary>
    public static bool TryGetMetric(in TemplateSimState sim, ReadOnlySpan<char> field, out double value)
    {
        if (field.StartsWith("sim:", StringComparison.Ordinal))
        {
            field = field.Slice(4);
        }

        if (field.SequenceEqual("tick")) { value = sim.SimTick; return true; }
        if (field.SequenceEqual("mode") || field.SequenceEqual("phase")) { value = (int)sim.Mode; return true; }
        if (field.SequenceEqual("score")) { value = sim.Score; return true; }
        if (field.SequenceEqual("hits") || field.SequenceEqual("hits_landed")) { value = sim.Hits; return true; }
        if (field.SequenceEqual("misses")) { value = sim.Misses; return true; }
        if (field.SequenceEqual("hits_total")) { value = sim.HitsTotal; return true; }
        if (field.SequenceEqual("active_targets") || field.SequenceEqual("targets_active")) { value = sim.TargetActive; return true; }
        if (field.SequenceEqual("time_remaining")) { value = sim.TimeRemainingSec.ToDouble(); return true; }
        if (field.SequenceEqual("kindergarten")) { value = sim.KindergartenActive; return true; }
        if (field.SequenceEqual("target_u")) { value = sim.TargetU.ToDouble(); return true; }
        if (field.SequenceEqual("target_v")) { value = sim.TargetV.ToDouble(); return true; }

        value = 0.0;
        return false;
    }

    /// <summary>
    /// Zero-GC structured diagnostic snapshot using <see cref="DiagnosticsWriter"/>.
    /// </summary>
    public static int WriteDiagnostics(in TemplateSimState sim, Span<char> destination)
    {
        WallHitInput* recentPtr = stackalloc WallHitInput[16];
        int recentCount = sim.RecentHits.CopyRecent(new Span<WallHitInput>(recentPtr, 16));

        ReadOnlySpan<char> phase = sim.Mode == TemplateMode.Playing ? "Playing" : "RoundOver";
        var w = new DiagnosticsWriter(destination);
        w.AppendStandardHeader(GameId, GameVersion, sim.Seed, sim.SimTick, phase, sim.Score, sim.TargetActive);
        w.AppendKeyValue("kindergarten", sim.KindergartenActive != 0);
        w.AppendKeyValue("time_remaining", sim.TimeRemainingSec.ToFloat(), 2);
        w.AppendKeyValue("hits", sim.Hits);
        w.AppendKeyValue("misses", sim.Misses);
        w.AppendKeyValue("target_u", sim.TargetU.ToFloat(), 3);
        w.AppendKeyValue("target_v", sim.TargetV.ToFloat(), 3);
        w.Append("state_hash=");
        w.AppendHex64(ComputeStateHash(in sim));
        w.AppendChar('\n');
        w.AppendRecentHits(new ReadOnlySpan<WallHitInput>(recentPtr, recentCount), maxCount: 8);
        return w.Written;
    }
}
