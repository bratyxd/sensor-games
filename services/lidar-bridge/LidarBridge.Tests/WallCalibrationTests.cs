using System;
using Xunit;

namespace LidarBridge.Tests;

public sealed class WallCalibrationTests
{
    private static void AssertOrthonormal(in WallCalibration cal)
    {
        float lenR = MathF.Sqrt(cal.RightX * cal.RightX + cal.RightY * cal.RightY);
        float lenD = MathF.Sqrt(cal.DownX * cal.DownX + cal.DownY * cal.DownY);
        float dot = cal.RightX * cal.DownX + cal.RightY * cal.DownY;
        Assert.InRange(lenR, 0.9999f, 1.0001f);
        Assert.InRange(lenD, 0.9999f, 1.0001f);
        Assert.InRange(dot, -0.0001f, 0.0001f);
    }

    [Fact]
    public void SolveFromTwoPoints_All4Mounts_BothHandednesses_ArbitraryRotations_AndOffCenter()
    {
        float aspect = 16f / 9f;
        float wallW = 3200f;
        float wallH = wallW / aspect; // 1800mm
        float halfSpanW = wallW * (0.5f - 0.20f); // 960mm
        float halfSpanH = wallH * (0.5f - 0.20f); // 540mm

        float[] rotationsDeg = { 0f, 90f, 180f, 270f, 37.5f, 143.25f };
        int[] handednessList = { +1, -1 };
        byte[] mounts =
        {
            WallCalibration.MountTop,
            WallCalibration.MountBottom,
            WallCalibration.MountLeft,
            WallCalibration.MountRight,
        };

        foreach (byte mount in mounts)
        {
            bool sideMount = WallCalibration.IsSideMount(mount);
            foreach (int hand in handednessList)
            {
                foreach (float rotDeg in rotationsDeg)
                {
                    float rad = rotDeg * (MathF.PI / 180f);
                    float c = MathF.Cos(rad);
                    float s = MathF.Sin(rad);

                    float trueRightX = c;
                    float trueRightY = s;
                    float trueDownX = hand * (-s);
                    float trueDownY = hand * c;

                    float trueCx;
                    float trueCy;
                    float p1Sx;
                    float p1Sy;
                    float p2Sx;
                    float p2Sy;

                    if (!sideMount)
                    {
                        float downDist = mount == WallCalibration.MountTop ? 1100f : -1100f;
                        float offCenterRight = 320f;
                        trueCx = offCenterRight * trueRightX + downDist * trueDownX;
                        trueCy = offCenterRight * trueRightY + downDist * trueDownY;

                        p1Sx = trueCx - halfSpanW * trueRightX;
                        p1Sy = trueCy - halfSpanW * trueRightY;
                        p2Sx = trueCx + halfSpanW * trueRightX;
                        p2Sy = trueCy + halfSpanW * trueRightY;
                    }
                    else
                    {
                        float rightDist = mount == WallCalibration.MountLeft ? 1650f : -1650f;
                        float offCenterDown = 280f;
                        trueCx = rightDist * trueRightX + offCenterDown * trueDownX;
                        trueCy = rightDist * trueRightY + offCenterDown * trueDownY;

                        p1Sx = trueCx - halfSpanH * trueDownX;
                        p1Sy = trueCy - halfSpanH * trueDownY;
                        p2Sx = trueCx + halfSpanH * trueDownX;
                        p2Sy = trueCy + halfSpanH * trueDownY;
                    }

                    WallCalibration solved = WallCalibration.SolveFromTwoPoints(
                        p1Sx, p1Sy, p2Sx, p2Sy, mount, aspect, targetInset: 0.20f);

                    Assert.Equal(mount, solved.MountSide);
                    AssertOrthonormal(in solved);
                    Assert.InRange(solved.WallWidthMm, wallW - 1.5f, wallW + 1.5f);
                    Assert.InRange(solved.WallHeightMm, wallH - 1.5f, wallH + 1.5f);

                    WallCalibration.ProjectSensorToWall(in solved, p1Sx, p1Sy, out _, out _, out float u1, out float v1);
                    WallCalibration.ProjectSensorToWall(in solved, p2Sx, p2Sy, out _, out _, out float u2, out float v2);

                    if (!sideMount)
                    {
                        Assert.InRange(u1, 0.198f, 0.202f);
                        Assert.InRange(v1, 0.498f, 0.502f);
                        Assert.InRange(u2, 0.798f, 0.802f);
                        Assert.InRange(v2, 0.498f, 0.502f);

                        float topSx = trueCx - (wallH * 0.5f) * trueDownX;
                        float topSy = trueCy - (wallH * 0.5f) * trueDownY;
                        float botSx = trueCx + (wallH * 0.5f) * trueDownX;
                        float botSy = trueCy + (wallH * 0.5f) * trueDownY;
                        WallCalibration.ProjectSensorToWall(in solved, topSx, topSy, out _, out _, out float tu, out float tv);
                        WallCalibration.ProjectSensorToWall(in solved, botSx, botSy, out _, out _, out float bu, out float bv);
                        Assert.InRange(tu, 0.498f, 0.502f);
                        Assert.InRange(tv, -0.002f, 0.002f);
                        Assert.InRange(bu, 0.498f, 0.502f);
                        Assert.InRange(bv, 0.998f, 1.002f);
                    }
                    else
                    {
                        Assert.InRange(u1, 0.498f, 0.502f);
                        Assert.InRange(v1, 0.198f, 0.202f);
                        Assert.InRange(u2, 0.498f, 0.502f);
                        Assert.InRange(v2, 0.798f, 0.802f);

                        float leftEdgeSx = trueCx - (wallW * 0.5f) * trueRightX;
                        float leftEdgeSy = trueCy - (wallW * 0.5f) * trueRightY;
                        float rightEdgeSx = trueCx + (wallW * 0.5f) * trueRightX;
                        float rightEdgeSy = trueCy + (wallW * 0.5f) * trueRightY;
                        WallCalibration.ProjectSensorToWall(in solved, leftEdgeSx, leftEdgeSy, out _, out _, out float lu, out float lv);
                        WallCalibration.ProjectSensorToWall(in solved, rightEdgeSx, rightEdgeSy, out _, out _, out float ru, out float rv);
                        Assert.InRange(lu, -0.002f, 0.002f);
                        Assert.InRange(lv, 0.498f, 0.502f);
                        Assert.InRange(ru, 0.998f, 1.002f);
                        Assert.InRange(rv, 0.498f, 0.502f);
                    }
                }
            }
        }
    }

    [Theory]
    [InlineData(WallCalibration.MountTop)]
    [InlineData(WallCalibration.MountBottom)]
    [InlineData(WallCalibration.MountLeft)]
    [InlineData(WallCalibration.MountRight)]
    public void DefaultForMount_RoundTripsAndMinSpanGuardFallsBackCleanly(byte mount)
    {
        float aspect = 16f / 9f;

        WallCalibration guarded = WallCalibration.SolveFromTwoPoints(100f, 100f, 200f, 150f, mount, aspect, 0.20f);
        Assert.Equal(mount, guarded.MountSide);
        Assert.InRange(guarded.WallWidthMm, 2999f, 3001f);
        Assert.InRange(guarded.WallHeightMm, 3000f / aspect - 1f, 3000f / aspect + 1f);
        AssertOrthonormal(in guarded);

        WallCalibration def = WallCalibration.DefaultForMount(mount, aspect);
        WallCalibration.GetAlignTarget1(mount, out float t1u, out float t1v);
        WallCalibration.GetAlignTarget2(mount, out float t2u, out float t2v);
        WallCalibration.UnprojectWallToSensor(in def, t1u, t1v, out float x1, out float y1);
        WallCalibration.UnprojectWallToSensor(in def, t2u, t2v, out float x2, out float y2);
        WallCalibration rt = WallCalibration.SolveFromTwoPoints(x1, y1, x2, y2, mount, aspect, 0.20f);

        Assert.Equal(mount, rt.MountSide);
        Assert.InRange(rt.CenterXMm, def.CenterXMm - 1f, def.CenterXMm + 1f);
        Assert.InRange(rt.CenterYMm, def.CenterYMm - 1f, def.CenterYMm + 1f);
        Assert.InRange(rt.RightX, def.RightX - 0.002f, def.RightX + 0.002f);
        Assert.InRange(rt.RightY, def.RightY - 0.002f, def.RightY + 0.002f);
        Assert.InRange(rt.DownX, def.DownX - 0.002f, def.DownX + 0.002f);
        Assert.InRange(rt.DownY, def.DownY - 0.002f, def.DownY + 0.002f);
        Assert.InRange(rt.WallWidthMm, def.WallWidthMm - 1.5f, def.WallWidthMm + 1.5f);
        Assert.InRange(rt.WallHeightMm, def.WallHeightMm - 1.5f, def.WallHeightMm + 1.5f);
    }

    [Fact]
    public void NudgeHelpers_SetMountSide_AndEnsureOrthonormal_PreserveRigidFrame()
    {
        WallCalibration cal = WallCalibration.Default();
        float aspect = 16f / 9f;

        WallCalibration.NudgeOffset(ref cal, +100f, -50f);
        Assert.InRange(cal.CenterXMm, -100.01f, -99.99f);
        Assert.InRange(cal.CenterYMm, -1000.01f, -999.99f);

        WallCalibration.NudgeScale(ref cal, 1.10f, aspect);
        Assert.InRange(cal.WallWidthMm, 3299.5f, 3300.5f);
        Assert.InRange(cal.WallHeightMm, 3300f / aspect - 0.5f, 3300f / aspect + 0.5f);

        float origRx = cal.RightX;
        float origRy = cal.RightY;
        for (int i = 0; i < 36; i++)
        {
            WallCalibration.NudgeTilt(ref cal, 2.5f);
        }

        AssertOrthonormal(in cal);
        Assert.InRange(origRx * cal.RightX + origRy * cal.RightY, -0.01f, 0.01f);

        // Unproject is exact inverse of Project
        WallCalibration.UnprojectWallToSensor(in cal, 0.27f, 0.63f, out float sx, out float sy);
        WallCalibration.ProjectSensorToWall(in cal, sx, sy, out _, out _, out float u, out float v);
        Assert.InRange(u, 0.269f, 0.271f);
        Assert.InRange(v, 0.629f, 0.631f);

        // SetMountSide flips axis sign cleanly for Left/Right and Top/Bottom
        WallCalibration sm = WallCalibration.DefaultForMount(WallCalibration.MountLeft, aspect);
        WallCalibration.SetMountSide(ref sm, WallCalibration.MountRight);
        Assert.Equal(WallCalibration.MountRight, sm.MountSide);
        Assert.True(sm.CenterXMm * sm.RightX + sm.CenterYMm * sm.RightY < 0f);
        WallCalibration.SetMountSide(ref sm, WallCalibration.MountLeft);
        Assert.Equal(WallCalibration.MountLeft, sm.MountSide);
        Assert.True(sm.CenterXMm * sm.RightX + sm.CenterYMm * sm.RightY > 0f);

        // EnsureOrthonormal sanitizes invalid mountSide and recovers degenerate Right from Down
        WallCalibration badMount = WallCalibration.DefaultForMount(WallCalibration.MountLeft, aspect);
        badMount.MountSide = 99;
        WallCalibration.EnsureOrthonormal(ref badMount);
        Assert.Equal(WallCalibration.MountTop, badMount.MountSide);
        AssertOrthonormal(in badMount);

        WallCalibration zeroRightLeft = WallCalibration.DefaultForMount(WallCalibration.MountLeft, aspect);
        zeroRightLeft.RightX = 0f;
        zeroRightLeft.RightY = 0f;
        WallCalibration.EnsureOrthonormal(ref zeroRightLeft);
        Assert.Equal(WallCalibration.MountLeft, zeroRightLeft.MountSide);
        Assert.True(zeroRightLeft.CenterXMm * zeroRightLeft.RightX + zeroRightLeft.CenterYMm * zeroRightLeft.RightY > 0f);
        AssertOrthonormal(in zeroRightLeft);

        WallCalibration nanCal = WallCalibration.Default();
        nanCal.CenterXMm = float.NaN;
        WallCalibration.EnsureOrthonormal(ref nanCal);
        Assert.Equal(WallCalibration.MountTop, nanCal.MountSide);
        AssertOrthonormal(in nanCal);
    }
}
