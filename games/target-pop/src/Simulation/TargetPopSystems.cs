using System;
using System.Runtime.CompilerServices;
using BringEngine.Core.Math;
using BringEngine.Simulation.Input;
using SensorGame.Sdk.Contracts;
using SensorGame.Sdk.Debug;
using SensorGame.Sdk.Wall;

namespace TargetPop.Simulation;

/// <summary>
/// Pure deterministic simulation systems for Target Pop!
/// Consumes unified <see cref="WallHitInput"/> impacts (LiDAR / Mouse / Synthetic) identically,
/// enforces lower-75% Kindergarten spawn rules, tracks combos &amp; golden bonus targets,
/// and exposes zero-GC <see cref="TryGetMetric"/> + <see cref="WriteDiagnostics"/>.
/// </summary>
public static unsafe class TargetPopSystems
{
    public const string GameId = "target-pop";
    public const string GameVersion = "0.1.0";

    // Physical wall aspect ratio (3.0m x 2.0m = 1.5) so circular hitboxes match round targets physically
    private static readonly Fix32 WallAspect = Fix32.FromFloat(1.5f);

    // Wall-hittable Title buttons (huge, generous, comfortably inside lower 75% of wall)
    public static readonly Fix32 PlayBtnU = Fix32.Half;
    public static readonly Fix32 PlayBtnV = Fix32.FromFloat(0.58f);
    public static readonly Fix32 PlayBtnHalfW = Fix32.FromFloat(0.20f);
    public static readonly Fix32 PlayBtnHalfH = Fix32.FromFloat(0.11f);

    public static readonly Fix32 KidsBtnU = Fix32.Half;
    public static readonly Fix32 KidsBtnV = Fix32.FromFloat(0.80f);
    public static readonly Fix32 KidsBtnHalfW = Fix32.FromFloat(0.19f);
    public static readonly Fix32 KidsBtnHalfH = Fix32.FromFloat(0.08f);

    // Wall-hittable RoundOver replay button
    public static readonly Fix32 ReplayBtnU = Fix32.Half;
    public static readonly Fix32 ReplayBtnV = Fix32.FromFloat(0.74f);
    public static readonly Fix32 ReplayBtnHalfW = Fix32.FromFloat(0.21f);
    public static readonly Fix32 ReplayBtnHalfH = Fix32.FromFloat(0.11f);

    public static void StartRound(ref TargetPopState sim, bool kindergarten)
    {
        sim.Mode = TargetPopMode.Playing;
        sim.EffectiveKindergarten = (byte)(kindergarten ? 1 : 0);
        sim.TimeRemainingSec = sim.Tuning.RoundDurationSec;
        sim.SpawnTimerSec = sim.Tuning.SpawnIntervalSec;
        sim.ComboTimerSec = Fix32.Zero;
        sim.LastCountdownSec = 6;
        sim.Score = 0;
        sim.Combo = 0;
        sim.BestCombo = 0;
        sim.Multiplier = 1;
        sim.Hits = 0;
        sim.Misses = 0;
        sim.ActiveTargets = 0;

        for (int i = 0; i < TargetPopState.MaxTargetSlots; i++)
        {
            sim.Targets[i] = default;
        }

        PushEvent(ref sim, TargetPopEventKind.RoundStarted, TargetKind.Coral, 0.5f, 0.5f, 0, 0, 1, 0);

        int initialCount = sim.Tuning.InitialTargetCount;
        if (initialCount < 1)
        {
            initialCount = 1;
        }

        int maxSlots = Math.Min(sim.Tuning.MaxActiveTargets, TargetPopState.MaxTargetSlots);
        if (initialCount > maxSlots)
        {
            initialCount = maxSlots;
        }

        for (int i = 0; i < initialCount; i++)
        {
            TrySpawnTarget(ref sim, kindergarten, forceKind: i == 0 ? TargetKind.Coral : (TargetKind?)null);
        }
    }

    public static void StepFixed(ref TargetPopState sim, in SensorGameFrameInput input, Fix32 dt)
    {
        // Freeze gameplay and suppress all wall hits while SensorHub's common overlay is open
        if (input.RuntimeFlags.IsOverlayOpen)
        {
            return;
        }

        sim.SimTick++;
        bool kindergarten = input.RuntimeFlags.IsKindergartenMode || sim.KindergartenOverride != 0;
        sim.EffectiveKindergarten = (byte)(kindergarten ? 1 : 0);

        ReadOnlySpan<WallHitInput> hits = input.Hits;

        if (sim.Mode == TargetPopMode.Title)
        {
            StepTitle(ref sim, in input, hits, kindergarten);
            return;
        }

        if (sim.Mode == TargetPopMode.RoundOver)
        {
            StepRoundOver(ref sim, in input, hits, kindergarten);
            return;
        }

        StepPlaying(ref sim, hits, dt, kindergarten);
    }

    private static void StepTitle(
        ref TargetPopState sim,
        in SensorGameFrameInput input,
        ReadOnlySpan<WallHitInput> hits,
        bool kindergarten)
    {
        bool start = input.Input.IsKeyPressed(KeyCode.Space) ||
                     input.Input.IsKeyPressed(KeyCode.Return) ||
                     input.Input.IsAnyGamepadButtonPressed(GamepadButton.South);

        for (int i = 0; i < hits.Length; i++)
        {
            ref readonly WallHitInput hit = ref hits[i];
            RecordHit(ref sim, in hit);

            if (IsInsideRect(hit.U, hit.V, PlayBtnU, PlayBtnV, PlayBtnHalfW, PlayBtnHalfH))
            {
                start = true;
            }
            else if (IsInsideRect(hit.U, hit.V, KidsBtnU, KidsBtnV, KidsBtnHalfW, KidsBtnHalfH))
            {
                sim.KindergartenOverride = (byte)(sim.KindergartenOverride == 0 ? 1 : 0);
                kindergarten = input.RuntimeFlags.IsKindergartenMode || sim.KindergartenOverride != 0;
                sim.EffectiveKindergarten = (byte)(kindergarten ? 1 : 0);
                PushEvent(ref sim, TargetPopEventKind.KindergartenToggled, TargetKind.Cyan, hit.U, hit.V, sim.EffectiveKindergarten, 0, 1, 0);
            }
            else
            {
                PushEvent(ref sim, TargetPopEventKind.WallMiss, TargetKind.Coral, hit.U, hit.V, 0, 0, 1, 0);
            }
        }

        if (start)
        {
            StartRound(ref sim, kindergarten);
        }
    }

    private static void StepRoundOver(
        ref TargetPopState sim,
        in SensorGameFrameInput input,
        ReadOnlySpan<WallHitInput> hits,
        bool kindergarten)
    {
        bool restart = input.Input.IsKeyPressed(KeyCode.Space) ||
                       input.Input.IsKeyPressed(KeyCode.Return) ||
                       input.Input.IsAnyGamepadButtonPressed(GamepadButton.South);

        for (int i = 0; i < hits.Length; i++)
        {
            ref readonly WallHitInput hit = ref hits[i];
            RecordHit(ref sim, in hit);

            if (IsInsideRect(hit.U, hit.V, ReplayBtnU, ReplayBtnV, ReplayBtnHalfW, ReplayBtnHalfH))
            {
                restart = true;
            }
            else
            {
                PushEvent(ref sim, TargetPopEventKind.WallMiss, TargetKind.Coral, hit.U, hit.V, 0, 0, 1, 0);
            }
        }

        if (restart)
        {
            StartRound(ref sim, kindergarten);
        }
    }

    private static void StepPlaying(
        ref TargetPopState sim,
        ReadOnlySpan<WallHitInput> hits,
        Fix32 dt,
        bool kindergarten)
    {
        // 1. Advance round countdown timer
        if (sim.TimeRemainingSec > Fix32.Zero)
        {
            sim.TimeRemainingSec -= dt;
            if (sim.TimeRemainingSec <= Fix32.Zero)
            {
                sim.TimeRemainingSec = Fix32.Zero;
                sim.Mode = TargetPopMode.RoundOver;
                if (sim.Score > sim.BestScore)
                {
                    sim.BestScore = sim.Score;
                }

                for (int i = 0; i < TargetPopState.MaxTargetSlots; i++)
                {
                    sim.Targets[i].Active = 0;
                }

                sim.ActiveTargets = 0;
                PushEvent(ref sim, TargetPopEventKind.RoundEnded, TargetKind.Gold, 0.5f, 0.5f, (int)sim.Score, sim.BestCombo, sim.Multiplier, 0);
                return;
            }

            // Final 5-second audible countdown pulse
            int wholeCeil = (sim.TimeRemainingSec.Raw + Fix32.OneRaw - 1) >> Fix32.Shift;
            if (wholeCeil <= 5 && wholeCeil >= 1 && wholeCeil < sim.LastCountdownSec)
            {
                sim.LastCountdownSec = wholeCeil;
                PushEvent(ref sim, TargetPopEventKind.CountdownTick, TargetKind.Coral, 0.5f, 0.10f, 0, sim.Combo, sim.Multiplier, wholeCeil);
            }
        }

        // 2. Combo timeout decay
        if (sim.Combo > 0)
        {
            sim.ComboTimerSec -= dt;
            if (sim.ComboTimerSec <= Fix32.Zero)
            {
                sim.Combo = 0;
                sim.Multiplier = 1;
                sim.ComboTimerSec = Fix32.Zero;
            }
        }

        // 3. Update active targets (movement + expiration)
        Fix32 minU = sim.Tuning.SpawnMinU;
        Fix32 maxU = sim.Tuning.SpawnMaxU;
        int aliveCount = 0;
        for (int i = 0; i < TargetPopState.MaxTargetSlots; i++)
        {
            ref TargetSlot slot = ref sim.Targets[i];
            if (slot.Active == 0)
            {
                continue;
            }

            slot.AgeSec += dt;
            if (slot.AgeSec >= slot.LifetimeSec)
            {
                float exU = slot.U.ToFloat();
                float exV = slot.V.ToFloat();
                TargetKind exKind = slot.Kind;
                slot.Active = 0;
                PushEvent(ref sim, TargetPopEventKind.TargetExpired, exKind, exU, exV, 0, sim.Combo, sim.Multiplier, 0);
                continue;
            }

            if (slot.VelU != Fix32.Zero)
            {
                slot.U += slot.VelU * dt;
                if (slot.U < minU)
                {
                    slot.U = minU;
                    slot.VelU = -slot.VelU;
                }
                else if (slot.U > maxU)
                {
                    slot.U = maxU;
                    slot.VelU = -slot.VelU;
                }
            }

            // Re-evaluate generous hitbox radius cleanly if Kindergarten mode toggled mid-round
            slot.RadiusU = ComputeTargetRadius(in sim.Tuning, slot.Kind, kindergarten);
            aliveCount++;
        }

        sim.ActiveTargets = aliveCount;

        // 4. Consume ALL WallHitInput impacts on this tick (supports multi-player simultaneous throws!)
        for (int hIdx = 0; hIdx < hits.Length; hIdx++)
        {
            ref readonly WallHitInput hit = ref hits[hIdx];
            RecordHit(ref sim, in hit);
            ProcessWallImpact(ref sim, in hit, kindergarten);
        }

        // 5. Maintain lively arcade target density
        int maxTargets = Math.Min(sim.Tuning.MaxActiveTargets, TargetPopState.MaxTargetSlots);
        sim.SpawnTimerSec -= dt;
        if (sim.ActiveTargets < 2)
        {
            TrySpawnTarget(ref sim, kindergarten, null);
            sim.SpawnTimerSec = sim.Tuning.SpawnIntervalSec;
        }
        else if (sim.SpawnTimerSec <= Fix32.Zero && sim.ActiveTargets < maxTargets)
        {
            TrySpawnTarget(ref sim, kindergarten, null);
            sim.SpawnTimerSec = sim.Tuning.SpawnIntervalSec;
        }
    }

    private static void ProcessWallImpact(ref TargetPopState sim, in WallHitInput hit, bool kindergarten)
    {
        Fix32 hu = Fix32.Clamp(Fix32.FromFloat(hit.U), Fix32.Zero, Fix32.One);
        Fix32 hv = Fix32.Clamp(Fix32.FromFloat(hit.V), Fix32.Zero, Fix32.One);

        int bestSlot = -1;
        long bestDistSq = long.MaxValue;

        for (int i = 0; i < TargetPopState.MaxTargetSlots; i++)
        {
            ref readonly TargetSlot slot = ref sim.Targets[i];
            if (slot.Active == 0)
            {
                continue;
            }

            if (TryCircleDistanceSq(hu, hv, slot.U, slot.V, slot.RadiusU, out long distSq) && distSq < bestDistSq)
            {
                bestDistSq = distSq;
                bestSlot = i;
            }
        }

        if (bestSlot >= 0)
        {
            ref TargetSlot target = ref sim.Targets[bestSlot];
            TargetKind kind = target.Kind;
            target.Active = 0;
            sim.ActiveTargets = Math.Max(0, sim.ActiveTargets - 1);

            sim.Hits++;
            int comboGain = kind == TargetKind.Gold ? 2 : 1;
            int prevMult = sim.Multiplier;
            sim.Combo += comboGain;
            if (sim.Combo > sim.BestCombo)
            {
                sim.BestCombo = sim.Combo;
            }

            sim.Multiplier = ComputeMultiplier(sim.Combo);
            sim.ComboTimerSec = sim.Tuning.ComboTimeoutSec;

            int basePts = kind switch
            {
                TargetKind.Gold => sim.Tuning.GoldPoints,
                TargetKind.Cyan => sim.Tuning.CyanPoints,
                _ => sim.Tuning.CoralPoints,
            };

            int awarded = basePts * sim.Multiplier;
            sim.Score += awarded;
            if (sim.Score > sim.BestScore)
            {
                sim.BestScore = sim.Score;
            }

            PushEvent(ref sim, TargetPopEventKind.TargetHit, kind, hit.U, hit.V, awarded, sim.Combo, sim.Multiplier, 0);
            if (sim.Multiplier > prevMult)
            {
                PushEvent(ref sim, TargetPopEventKind.ComboMilestone, kind, hit.U, hit.V, awarded, sim.Combo, sim.Multiplier, 0);
            }

            if (sim.ActiveTargets < 2)
            {
                TrySpawnTarget(ref sim, kindergarten, null);
            }
        }
        else
        {
            sim.Misses++;
            sim.Combo = 0;
            sim.Multiplier = 1;
            sim.ComboTimerSec = Fix32.Zero;
            PushEvent(ref sim, TargetPopEventKind.WallMiss, TargetKind.Coral, hit.U, hit.V, 0, 0, 1, 0);
        }
    }

    private static bool TrySpawnTarget(ref TargetPopState sim, bool kindergarten, TargetKind? forceKind)
    {
        int freeSlot = -1;
        for (int i = 0; i < TargetPopState.MaxTargetSlots; i++)
        {
            if (sim.Targets[i].Active == 0)
            {
                freeSlot = i;
                break;
            }
        }

        if (freeSlot < 0)
        {
            return false;
        }

        TargetKind kind;
        if (forceKind.HasValue)
        {
            kind = forceKind.Value;
        }
        else
        {
            int roll = sim.Rng.NextInt(0, 100);
            if (roll < sim.Tuning.GoldSpawnChancePct)
            {
                kind = TargetKind.Gold;
            }
            else if (roll < sim.Tuning.GoldSpawnChancePct + sim.Tuning.CyanSpawnChancePct)
            {
                kind = TargetKind.Cyan;
            }
            else
            {
                kind = TargetKind.Coral;
            }
        }

        Fix32 minU = sim.Tuning.SpawnMinU;
        Fix32 maxU = sim.Tuning.SpawnMaxU;
        Fix32 minV = kindergarten ? sim.Tuning.KindergartenMinV : sim.Tuning.SpawnMinV;
        Fix32 maxV = kindergarten ? sim.Tuning.KindergartenMaxV : sim.Tuning.SpawnMaxV;

        Fix32 chosenU = sim.Rng.NextFix32Range(minU, maxU);
        Fix32 chosenV = sim.Rng.NextFix32Range(minV, maxV);

        // Enforce generous inter-target spacing (>= MinTargetSpacingU) so balls & LiDAR debounce never collide
        for (int attempt = 0; attempt < 12; attempt++)
        {
            bool crowded = false;
            for (int i = 0; i < TargetPopState.MaxTargetSlots; i++)
            {
                if (sim.Targets[i].Active == 0)
                {
                    continue;
                }

                if (TryCircleDistanceSq(chosenU, chosenV, sim.Targets[i].U, sim.Targets[i].V, sim.Tuning.MinTargetSpacingU, out _))
                {
                    crowded = true;
                    break;
                }
            }

            if (!crowded)
            {
                break;
            }

            chosenU = sim.Rng.NextFix32Range(minU, maxU);
            chosenV = sim.Rng.NextFix32Range(minV, maxV);
        }

        Fix32 velU = Fix32.Zero;
        if (kind == TargetKind.Cyan)
        {
            int dir = (sim.Rng.NextUInt() & 1u) == 0 ? 1 : -1;
            velU = sim.Tuning.CyanDriftSpeedU * dir;
            if (kindergarten)
            {
                velU = velU * Fix32.FromFloat(0.65f);
            }
        }

        Fix32 baseLife = kind switch
        {
            TargetKind.Gold => sim.Tuning.GoldLifetimeSec,
            TargetKind.Cyan => sim.Tuning.CyanLifetimeSec,
            _ => sim.Tuning.CoralLifetimeSec,
        };
        Fix32 life = kindergarten ? baseLife * sim.Tuning.KindergartenLifetimeScale : baseLife;

        sim.Targets[freeSlot] = new TargetSlot
        {
            Active = 1,
            Kind = kind,
            Id = sim.NextTargetId++,
            U = chosenU,
            V = chosenV,
            VelU = velU,
            VelV = Fix32.Zero,
            RadiusU = ComputeTargetRadius(in sim.Tuning, kind, kindergarten),
            AgeSec = Fix32.Zero,
            LifetimeSec = life,
        };
        sim.ActiveTargets++;

        PushEvent(ref sim, TargetPopEventKind.TargetSpawned, kind, chosenU.ToFloat(), chosenV.ToFloat(), 0, sim.Combo, sim.Multiplier, 0);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int ComputeMultiplier(int combo) => combo switch
    {
        >= 15 => 5,
        >= 10 => 4,
        >= 6 => 3,
        >= 3 => 2,
        _ => 1,
    };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Fix32 ComputeTargetRadius(in TargetPopTuning t, TargetKind kind, bool kindergarten)
    {
        Fix32 baseR = kind switch
        {
            TargetKind.Gold => t.GoldRadiusU,
            TargetKind.Cyan => t.CyanRadiusU,
            _ => t.CoralRadiusU,
        };
        return kindergarten ? baseR * t.KindergartenRadiusScale : baseR;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool TryCircleDistanceSq(Fix32 hu, Fix32 hv, Fix32 cu, Fix32 cv, Fix32 radiusU, out long distSq)
    {
        Fix32 du = (hu - cu) * WallAspect;
        Fix32 dv = hv - cv;
        Fix32 rScaled = radiusU * WallAspect;
        distSq = (long)du.Raw * du.Raw + (long)dv.Raw * dv.Raw;
        long radSq = (long)rScaled.Raw * rScaled.Raw;
        return distSq <= radSq;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsInsideRect(float u, float v, Fix32 cu, Fix32 cv, Fix32 halfW, Fix32 halfH)
    {
        Fix32 fu = Fix32.FromFloat(u);
        Fix32 fv = Fix32.FromFloat(v);
        return Fix32.Abs(fu - cu) <= halfW && Fix32.Abs(fv - cv) <= halfH;
    }

    private static void RecordHit(ref TargetPopState sim, in WallHitInput hit)
    {
        sim.HitsTotal++;
        WallHitInput stamped = hit;
        if (stamped.TickOrTimestamp == 0)
        {
            stamped.TickOrTimestamp = sim.SimTick;
        }

        sim.RecentHits.PushOverwriteOldest(in stamped);
    }

    private static void PushEvent(
        ref TargetPopState sim,
        TargetPopEventKind kind,
        TargetKind targetKind,
        float u,
        float v,
        int points,
        int combo,
        int multiplier,
        int countdownSec)
    {
        int idx = (int)(sim.EventWriteSeq % TargetPopState.EventRingCapacity);
        sim.Events[idx] = new TargetPopEvent
        {
            Kind = kind,
            TargetKind = targetKind,
            U = u,
            V = v,
            Points = points,
            Combo = combo,
            Multiplier = multiplier,
            CountdownSec = countdownSec,
            Tick = sim.SimTick,
        };
        sim.EventWriteSeq++;
    }

    /// <summary>
    /// Bit-exact FNV-1a 64-bit state hash for deterministic replay &amp; regression verification.
    /// </summary>
    public static ulong ComputeStateHash(in TargetPopState sim)
    {
        ulong h = 14695981039346656037UL;
        MixU64(ref h, sim.Seed);
        MixU64(ref h, sim.SimTick);
        MixU64(ref h, (ulong)sim.Mode);
        MixU64(ref h, sim.KindergartenOverride);
        MixU64(ref h, sim.EffectiveKindergarten);
        MixU64(ref h, (uint)sim.TimeRemainingSec.Raw);
        MixU64(ref h, (uint)sim.SpawnTimerSec.Raw);
        MixU64(ref h, (uint)sim.ComboTimerSec.Raw);
        MixU64(ref h, (ulong)sim.Score);
        MixU64(ref h, (ulong)sim.BestScore);
        MixU64(ref h, (uint)sim.Combo);
        MixU64(ref h, (uint)sim.BestCombo);
        MixU64(ref h, (uint)sim.Multiplier);
        MixU64(ref h, (uint)sim.Hits);
        MixU64(ref h, (uint)sim.Misses);
        MixU64(ref h, (uint)sim.HitsTotal);
        MixU64(ref h, (uint)sim.ActiveTargets);
        MixU64(ref h, sim.NextTargetId);
        MixU64(ref h, sim.Rng.S0);
        MixU64(ref h, sim.Rng.S1);
        MixU64(ref h, sim.Rng.S2);
        MixU64(ref h, sim.Rng.S3);

        for (int i = 0; i < TargetPopState.MaxTargetSlots; i++)
        {
            ref readonly TargetSlot t = ref sim.Targets[i];
            MixU64(ref h, t.Active);
            if (t.Active != 0)
            {
                MixU64(ref h, (ulong)t.Kind);
                MixU64(ref h, t.Id);
                MixU64(ref h, (uint)t.U.Raw);
                MixU64(ref h, (uint)t.V.Raw);
                MixU64(ref h, (uint)t.VelU.Raw);
                MixU64(ref h, (uint)t.RadiusU.Raw);
                MixU64(ref h, (uint)t.AgeSec.Raw);
                MixU64(ref h, (uint)t.LifetimeSec.Raw);
            }
        }

        return h;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void MixU64(ref ulong hash, ulong value)
    {
        hash ^= value;
        hash *= 1099511628211UL;
    }

    /// <summary>
    /// Zero-reflection metric lookup accepting both bare names (<c>"score"</c>) and <c>"sim:score"</c>.
    /// </summary>
    public static bool TryGetMetric(in TargetPopState sim, ReadOnlySpan<char> field, out double value)
    {
        if (field.StartsWith("sim:", StringComparison.Ordinal))
        {
            field = field.Slice(4);
        }

        if (field.SequenceEqual("tick")) { value = sim.SimTick; return true; }
        if (field.SequenceEqual("mode") || field.SequenceEqual("phase")) { value = (int)sim.Mode; return true; }
        if (field.SequenceEqual("score")) { value = sim.Score; return true; }
        if (field.SequenceEqual("best_score")) { value = sim.BestScore; return true; }
        if (field.SequenceEqual("combo")) { value = sim.Combo; return true; }
        if (field.SequenceEqual("best_combo")) { value = sim.BestCombo; return true; }
        if (field.SequenceEqual("multiplier")) { value = sim.Multiplier; return true; }
        if (field.SequenceEqual("hits") || field.SequenceEqual("hits_landed")) { value = sim.Hits; return true; }
        if (field.SequenceEqual("misses")) { value = sim.Misses; return true; }
        if (field.SequenceEqual("hits_total")) { value = sim.HitsTotal; return true; }
        if (field.SequenceEqual("active_targets") || field.SequenceEqual("targets_active")) { value = sim.ActiveTargets; return true; }
        if (field.SequenceEqual("time_remaining")) { value = sim.TimeRemainingSec.ToDouble(); return true; }
        if (field.SequenceEqual("kindergarten")) { value = sim.EffectiveKindergarten; return true; }

        if (field.SequenceEqual("target0_u")) { value = sim.Targets[0].Active != 0 ? sim.Targets[0].U.ToDouble() : -1.0; return true; }
        if (field.SequenceEqual("target0_v")) { value = sim.Targets[0].Active != 0 ? sim.Targets[0].V.ToDouble() : -1.0; return true; }
        if (field.SequenceEqual("target1_u")) { value = sim.Targets[1].Active != 0 ? sim.Targets[1].U.ToDouble() : -1.0; return true; }
        if (field.SequenceEqual("target1_v")) { value = sim.Targets[1].Active != 0 ? sim.Targets[1].V.ToDouble() : -1.0; return true; }
        if (field.SequenceEqual("target2_u")) { value = sim.Targets[2].Active != 0 ? sim.Targets[2].U.ToDouble() : -1.0; return true; }
        if (field.SequenceEqual("target2_v")) { value = sim.Targets[2].Active != 0 ? sim.Targets[2].V.ToDouble() : -1.0; return true; }

        value = 0.0;
        return false;
    }

    /// <summary>
    /// Zero-GC structured diagnostics snapshot for SensorHub Feedback reports and debug inspection.
    /// </summary>
    public static int WriteDiagnostics(in TargetPopState sim, Span<char> destination)
    {
        WallHitInput* recentPtr = stackalloc WallHitInput[16];
        int recentCount = sim.RecentHits.CopyRecent(new Span<WallHitInput>(recentPtr, 16));

        ReadOnlySpan<char> phase = sim.Mode switch
        {
            TargetPopMode.Title => "Title",
            TargetPopMode.Playing => "Playing",
            _ => "RoundOver",
        };

        var w = new DiagnosticsWriter(destination);
        w.AppendStandardHeader(GameId, GameVersion, sim.Seed, sim.SimTick, phase, sim.Score, sim.ActiveTargets);
        w.AppendKeyValue("mode", (int)sim.Mode);
        w.AppendKeyValue("kindergarten", sim.EffectiveKindergarten != 0);
        w.AppendKeyValue("time_remaining", sim.TimeRemainingSec.ToFloat(), 2);
        w.AppendKeyValue("combo", sim.Combo);
        w.AppendKeyValue("best_combo", sim.BestCombo);
        w.AppendKeyValue("multiplier", sim.Multiplier);
        w.AppendKeyValue("hits", sim.Hits);
        w.AppendKeyValue("misses", sim.Misses);
        w.AppendKeyValue("best_score", sim.BestScore);
        w.Append("state_hash=");
        w.AppendHex64(ComputeStateHash(in sim));
        w.AppendChar('\n');
        w.AppendRecentHits(new ReadOnlySpan<WallHitInput>(recentPtr, recentCount), maxCount: 8);
        return w.Written;
    }
}
