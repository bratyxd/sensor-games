using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using BringEngine.Core.Math;
using SensorGame.Sdk.Wall;

namespace GameTemplate.Simulation;

public enum TemplateMode : byte
{
    Playing = 0,
    RoundOver = 1,
}

public enum TemplateSimEventKind : byte
{
    None = 0,
    TargetHit = 1,
    WallMiss = 2,
    RoundStarted = 3,
    RoundEnded = 4,
}

[StructLayout(LayoutKind.Sequential)]
public struct TemplateSimEvent
{
    public TemplateSimEventKind Kind;
    public float U;
    public float V;
    public int Points;
    public ulong Tick;
}

/// <summary>
/// Pure deterministic simulation state (zero View / SDL / GPU / COM dependencies).
/// Uses Q16.16 <see cref="Fix32"/> and <see cref="DetRng"/> for bit-exact cross-platform determinism.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct TemplateSimState
{
    public const int EventRingCapacity = 32;
    public const ulong DefaultSeed = 0x54454D504C415445UL;

    [InlineArray(EventRingCapacity)]
    public struct EventRing
    {
        private TemplateSimEvent _element0;
    }

    public TemplateTuning Tuning;
    public DetRng Rng;
    public ulong Seed;
    public ulong SimTick;

    public TemplateMode Mode;
    public byte KindergartenActive;
    public byte TargetActive;

    public Fix32 TimeRemainingSec;
    public Fix32 TargetU;
    public Fix32 TargetV;
    public Fix32 TargetRadiusU;

    public long Score;
    public int Hits;
    public int Misses;
    public int HitsTotal;

    public WallHitBuffer RecentHits;

    public EventRing Events;
    public ulong EventWriteSeq;

    public static TemplateSimState Create(in TemplateTuning tuning, ulong seed = DefaultSeed)
    {
        var state = new TemplateSimState
        {
            Tuning = tuning,
            Seed = seed,
            Rng = DetRng.Create(seed),
            SimTick = 0,
            Mode = TemplateMode.Playing,
            KindergartenActive = 0,
            TargetActive = 1,
            TimeRemainingSec = tuning.RoundDurationSec,
            TargetU = Fix32.Half,
            TargetV = Fix32.FromFloat(0.55f),
            TargetRadiusU = tuning.TargetRadiusU,
            Score = 0,
            Hits = 0,
            Misses = 0,
            HitsTotal = 0,
            RecentHits = default,
            EventWriteSeq = 0,
        };
        return state;
    }
}
