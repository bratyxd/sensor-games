using System.Runtime.InteropServices;
using BringEngine.Core.Math;

namespace TargetPop.Simulation;

/// <summary>
/// Data-driven gameplay tuning loaded from <c>assets/tuning.json</c>.
/// Hitbox radii are specified in normalized wall width units (<c>u</c>) for a 3.0m x 2.0m projected wall
/// (e.g. <c>0.044</c> radius ≈ 26 cm forgiving physical hit diameter for 8-10 cm soft PU sponge balls).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct TargetPopTuning
{
    public Fix32 RoundDurationSec;
    public int MaxActiveTargets;
    public int InitialTargetCount;
    public Fix32 SpawnIntervalSec;

    public Fix32 CoralRadiusU;
    public Fix32 CyanRadiusU;
    public Fix32 GoldRadiusU;
    public Fix32 KindergartenRadiusScale;
    public Fix32 KindergartenLifetimeScale;

    public Fix32 CoralLifetimeSec;
    public Fix32 CyanLifetimeSec;
    public Fix32 GoldLifetimeSec;
    public Fix32 CyanDriftSpeedU;

    public int CoralPoints;
    public int CyanPoints;
    public int GoldPoints;
    public Fix32 ComboTimeoutSec;

    public int GoldSpawnChancePct;
    public int CyanSpawnChancePct;

    public Fix32 SpawnMinU;
    public Fix32 SpawnMaxU;
    public Fix32 SpawnMinV;
    public Fix32 SpawnMaxV;
    public Fix32 KindergartenMinV;
    public Fix32 KindergartenMaxV;
    public Fix32 MinTargetSpacingU;

    public static TargetPopTuning Default() => new TargetPopTuning
    {
        RoundDurationSec = Fix32.FromInt(60),
        MaxActiveTargets = 5,
        InitialTargetCount = 3,
        SpawnIntervalSec = Fix32.FromFloat(0.85f),

        CoralRadiusU = Fix32.FromFloat(0.044f),
        CyanRadiusU = Fix32.FromFloat(0.040f),
        GoldRadiusU = Fix32.FromFloat(0.038f),
        KindergartenRadiusScale = Fix32.FromFloat(1.25f),
        KindergartenLifetimeScale = Fix32.FromFloat(1.35f),

        CoralLifetimeSec = Fix32.FromFloat(7.5f),
        CyanLifetimeSec = Fix32.FromFloat(6.5f),
        GoldLifetimeSec = Fix32.FromFloat(4.6f),
        CyanDriftSpeedU = Fix32.FromFloat(0.075f),

        CoralPoints = 100,
        CyanPoints = 150,
        GoldPoints = 300,
        ComboTimeoutSec = Fix32.FromFloat(4.0f),

        GoldSpawnChancePct = 18,
        CyanSpawnChancePct = 32,

        SpawnMinU = Fix32.FromFloat(0.13f),
        SpawnMaxU = Fix32.FromFloat(0.87f),
        SpawnMinV = Fix32.FromFloat(0.20f),
        SpawnMaxV = Fix32.FromFloat(0.86f),
        KindergartenMinV = Fix32.FromFloat(0.30f),
        KindergartenMaxV = Fix32.FromFloat(0.88f),
        MinTargetSpacingU = Fix32.FromFloat(0.14f),
    };
}
