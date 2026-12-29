using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using BringEngine.Core.Math;
using SensorGame.Sdk.Wall;

namespace TargetPop.Simulation;

public enum TargetPopMode : byte
{
    Title = 0,
    Playing = 1,
    RoundOver = 2,
}

public enum TargetKind : byte
{
    Coral = 0,
    Cyan = 1,
    Gold = 2,
}

public enum TargetPopEventKind : byte
{
    None = 0,
    TargetSpawned = 1,
    TargetHit = 2,
    TargetExpired = 3,
    WallMiss = 4,
    ComboMilestone = 5,
    RoundStarted = 6,
    CountdownTick = 7,
    RoundEnded = 8,
    KindergartenToggled = 9,
}

[StructLayout(LayoutKind.Sequential)]
public struct TargetSlot
{
    public byte Active;
    public TargetKind Kind;
    public ushort Id;
    public Fix32 U;
    public Fix32 V;
    public Fix32 VelU;
    public Fix32 VelV;
    public Fix32 RadiusU;
    public Fix32 AgeSec;
    public Fix32 LifetimeSec;
}

[StructLayout(LayoutKind.Sequential)]
public struct TargetPopEvent
{
    public TargetPopEventKind Kind;
    public TargetKind TargetKind;
    public float U;
    public float V;
    public int Points;
    public int Combo;
    public int Multiplier;
    public int CountdownSec;
    public ulong Tick;
}

/// <summary>
/// Pure unmanaged, deterministic simulation state for Target Pop!
/// Strictly isolated from presentation, rendering, audio, and hardware I/O.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct TargetPopState
{
    public const int MaxTargetSlots = 8;
    public const int EventRingCapacity = 64;
    public const ulong DefaultSeed = 0x544152474554504FUL; // "TARGETPO"

    [InlineArray(MaxTargetSlots)]
    public struct TargetArray
    {
        private TargetSlot _element0;
    }

    [InlineArray(EventRingCapacity)]
    public struct EventRing
    {
        private TargetPopEvent _element0;
    }

    public TargetPopTuning Tuning;
    public DetRng Rng;
    public ulong Seed;
    public ulong SimTick;

    public TargetPopMode Mode;
    public byte KindergartenOverride;
    public byte EffectiveKindergarten;
    public int LastCountdownSec;

    public Fix32 TimeRemainingSec;
    public Fix32 SpawnTimerSec;
    public Fix32 ComboTimerSec;

    public long Score;
    public long BestScore;
    public int Combo;
    public int BestCombo;
    public int Multiplier;
    public int Hits;
    public int Misses;
    public int HitsTotal;
    public int ActiveTargets;
    public ushort NextTargetId;

    public TargetArray Targets;
    public WallHitBuffer RecentHits;

    public EventRing Events;
    public ulong EventWriteSeq;

    public static TargetPopState Create(in TargetPopTuning tuning, ulong seed = DefaultSeed)
    {
        return new TargetPopState
        {
            Tuning = tuning,
            Seed = seed,
            Rng = DetRng.Create(seed),
            SimTick = 0,
            Mode = TargetPopMode.Title,
            KindergartenOverride = 0,
            EffectiveKindergarten = 0,
            LastCountdownSec = 6,
            TimeRemainingSec = tuning.RoundDurationSec,
            SpawnTimerSec = Fix32.Zero,
            ComboTimerSec = Fix32.Zero,
            Score = 0,
            BestScore = 0,
            Combo = 0,
            BestCombo = 0,
            Multiplier = 1,
            Hits = 0,
            Misses = 0,
            HitsTotal = 0,
            ActiveTargets = 0,
            NextTargetId = 1,
            RecentHits = default,
            EventWriteSeq = 0,
        };
    }
}
