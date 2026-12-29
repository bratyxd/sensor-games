using System.Runtime.InteropServices;
using BringEngine.Core.Math;

namespace GameTemplate.Simulation;

/// <summary>
/// Pure unmanaged gameplay tuning loaded from <c>assets/tuning.json</c>.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct TemplateTuning
{
    public Fix32 RoundDurationSec;
    public Fix32 TargetRadiusU;
    public Fix32 KindergartenRadiusScale;
    public Fix32 SpawnMinU;
    public Fix32 SpawnMaxU;
    public Fix32 SpawnMinV;
    public Fix32 SpawnMaxV;
    public Fix32 KindergartenMinV;
    public Fix32 KindergartenMaxV;
    public int HitPoints;
    public float RippleLifetimeSec;

    public static TemplateTuning Default() => new TemplateTuning
    {
        RoundDurationSec = Fix32.FromInt(60),
        TargetRadiusU = Fix32.FromFloat(0.055f),
        KindergartenRadiusScale = Fix32.FromFloat(1.25f),
        SpawnMinU = Fix32.FromFloat(0.16f),
        SpawnMaxU = Fix32.FromFloat(0.84f),
        SpawnMinV = Fix32.FromFloat(0.22f),
        SpawnMaxV = Fix32.FromFloat(0.86f),
        KindergartenMinV = Fix32.FromFloat(0.32f),
        KindergartenMaxV = Fix32.FromFloat(0.88f),
        HitPoints = 100,
        RippleLifetimeSec = 0.45f,
    };
}
