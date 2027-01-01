using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace LidarBridge;

/// <summary>
/// Pure rigid orthonormal wall-plane rectangle basis in raw sensor Cartesian space (millimeters).
/// Adopts WallPulse's full 4-mount (Top=0, Bottom=1, Left=2, Right=3) calibration math:
/// eliminates trapezoid skew and handles arbitrary sensor rotation, flipped CW/CCW housings, and off-center mounts.
/// 100% compatible with %LOCALAPPDATA%\InteractiveWall\lidar_calibration.json (schemaVersion 1).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct WallCalibration
{
    public const int SchemaVersion = 1;
    public const byte MountTop = 0;
    public const byte MountBottom = 1;
    public const byte MountLeft = 2;
    public const byte MountRight = 3;
    public const float MinTwoPointSpanMm = 250f;
    public const float DefaultTargetInset = 0.20f;
    public const float DefaultTargetCenter = 0.50f;
    private const float Deg2Rad = MathF.PI / 180f;

    public byte MountSide; // 0 = Top, 1 = Bottom, 2 = Left, 3 = Right
    public float CenterXMm;
    public float CenterYMm;
    public float RightX;
    public float RightY;
    public float DownX;
    public float DownY;
    public float WallWidthMm;
    public float WallHeightMm;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static byte SanitizeMountSide(byte mountSide) => mountSide <= MountRight ? mountSide : MountTop;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static byte SanitizeMountSide(int mountSide) => (uint)mountSide <= MountRight ? (byte)mountSide : MountTop;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsSideMount(byte mountSide) => mountSide == MountLeft || mountSide == MountRight;

    public static string MountSideLabel(byte mountSide) => mountSide switch
    {
        MountBottom => "Bottom",
        MountLeft => "Left",
        MountRight => "Right",
        _ => "Top",
    };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void GetAlignTarget1(byte mountSide, out float u, out float v)
    {
        if (IsSideMount(mountSide))
        {
            u = DefaultTargetCenter;
            v = DefaultTargetInset; // (0.50, 0.20) - Top target
        }
        else
        {
            u = DefaultTargetInset;
            v = DefaultTargetCenter; // (0.20, 0.50) - Left target
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void GetAlignTarget2(byte mountSide, out float u, out float v)
    {
        if (IsSideMount(mountSide))
        {
            u = DefaultTargetCenter;
            v = 1f - DefaultTargetInset; // (0.50, 0.80) - Bottom target
        }
        else
        {
            u = 1f - DefaultTargetInset;
            v = DefaultTargetCenter; // (0.80, 0.50) - Right target
        }
    }

    public static WallCalibration Default() => new WallCalibration
    {
        MountSide = MountTop,
        WallWidthMm = 3000f,
        WallHeightMm = 2000f,
        CenterXMm = 0f,
        CenterYMm = -1050f,
        RightX = -1f,
        RightY = 0f,
        DownX = 0f,
        DownY = -1f,
    };

    /// <summary>
    /// Returns a clean aspect-locked orthonormal default wall frame for any of the 4 mounting sides:
    /// Top (0), Bottom (1), Left (2), or Right (3).
    /// </summary>
    public static WallCalibration DefaultForMount(byte mountSide, float screenAspect = 1.5f)
    {
        byte side = SanitizeMountSide(mountSide);
        float safeAspect = Math.Clamp(float.IsFinite(screenAspect) ? screenAspect : 1.5f, 0.5f, 3.0f);
        float widthMm = 3000f;
        float heightMm = Math.Clamp(widthMm / safeAspect, 400f, 8000f);

        return side switch
        {
            MountBottom => new WallCalibration
            {
                MountSide = MountBottom,
                WallWidthMm = widthMm,
                WallHeightMm = heightMm,
                CenterXMm = 0f,
                CenterYMm = 1050f,
                RightX = 1f,
                RightY = 0f,
                DownX = 0f,
                DownY = -1f,
            },
            MountLeft => new WallCalibration
            {
                MountSide = MountLeft,
                WallWidthMm = widthMm,
                WallHeightMm = heightMm,
                CenterXMm = 1550f,
                CenterYMm = 0f,
                RightX = 1f,
                RightY = 0f,
                DownX = 0f,
                DownY = -1f,
            },
            MountRight => new WallCalibration
            {
                MountSide = MountRight,
                WallWidthMm = widthMm,
                WallHeightMm = heightMm,
                CenterXMm = -1550f,
                CenterYMm = 0f,
                RightX = 1f,
                RightY = 0f,
                DownX = 0f,
                DownY = -1f,
            },
            _ => new WallCalibration
            {
                MountSide = MountTop,
                WallWidthMm = widthMm,
                WallHeightMm = heightMm,
                CenterXMm = 0f,
                CenterYMm = -1050f,
                RightX = -1f,
                RightY = 0f,
                DownX = 0f,
                DownY = -1f,
            },
        };
    }

    /// <summary>
    /// Solves an exact rigid orthonormal wall basis from two opposite target points in raw sensor space:
    /// - Top (0) / Bottom (1): horizontal targets (inset, 0.5) -> (1 - inset, 0.5); handedness resolved by Center · Down.
    /// - Left (2) / Right (3): vertical targets (0.5, inset) -> (0.5, 1 - inset); handedness resolved by Center · Right.
    /// </summary>
    public static WallCalibration SolveFromTwoPoints(
        float p1Sx,
        float p1Sy,
        float p2Sx,
        float p2Sy,
        byte mountSide,
        float screenAspect,
        float targetInset = DefaultTargetInset)
    {
        byte side = SanitizeMountSide(mountSide);
        float safeAspect = Math.Clamp(float.IsFinite(screenAspect) ? screenAspect : 1.5f, 0.5f, 3.0f);
        float safeInset = Math.Clamp(float.IsFinite(targetInset) ? targetInset : DefaultTargetInset, 0.05f, 0.45f);
        float denom = 1f - 2f * safeInset;

        float cx = (p1Sx + p2Sx) * 0.5f;
        float cy = (p1Sy + p2Sy) * 0.5f;

        float vx = p2Sx - p1Sx;
        float vy = p2Sy - p1Sy;
        float span = MathF.Sqrt(vx * vx + vy * vy);
        if (!float.IsFinite(cx) || !float.IsFinite(cy) || !float.IsFinite(span) || span < MinTwoPointSpanMm)
        {
            return DefaultForMount(side, safeAspect);
        }

        float invSpan = 1f / span;
        float ux = vx * invSpan;
        float uy = vy * invSpan;

        // Two unit perpendiculars to u = (ux, uy)
        float perp1X = -uy;
        float perp1Y = ux;
        float perp2X = uy;
        float perp2Y = -ux;

        float dot1 = cx * perp1X + cy * perp1Y;
        float dot2 = cx * perp2X + cy * perp2Y;

        float rx;
        float ry;
        float dx;
        float dy;
        float widthMm;
        float heightMm;

        if (!IsSideMount(side))
        {
            // Top / Bottom mount: horizontal targets (inset, 0.5) -> (1 - inset, 0.5) => u is Right, perpendicular is Down
            rx = ux;
            ry = uy;

            if (side == MountTop)
            {
                // Top mount: sensor at origin is above wall center, so Center · Down > 0
                if (dot1 > 0f)
                {
                    dx = perp1X;
                    dy = perp1Y;
                }
                else if (dot2 > 0f)
                {
                    dx = perp2X;
                    dy = perp2Y;
                }
                else
                {
                    dx = perp2X;
                    dy = perp2Y;
                }
            }
            else
            {
                // Bottom mount: sensor at origin is below wall center, so Center · Down < 0
                if (dot1 < 0f)
                {
                    dx = perp1X;
                    dy = perp1Y;
                }
                else if (dot2 < 0f)
                {
                    dx = perp2X;
                    dy = perp2Y;
                }
                else
                {
                    dx = perp2X;
                    dy = perp2Y;
                }
            }

            widthMm = Math.Clamp(span / denom, 500f, 10000f);
            heightMm = Math.Clamp(widthMm / safeAspect, 400f, 8000f);
        }
        else
        {
            // Left / Right mount: vertical targets (0.5, inset) -> (0.5, 1 - inset) => u is Down, perpendicular is Right
            dx = ux;
            dy = uy;

            if (side == MountLeft)
            {
                // Left mount: sensor at origin is to the left of wall center, so Center · Right > 0
                if (dot1 > 0f)
                {
                    rx = perp1X;
                    ry = perp1Y;
                }
                else if (dot2 > 0f)
                {
                    rx = perp2X;
                    ry = perp2Y;
                }
                else
                {
                    rx = perp1X;
                    ry = perp1Y;
                }
            }
            else
            {
                // Right mount: sensor at origin is to the right of wall center, so Center · Right < 0
                if (dot1 < 0f)
                {
                    rx = perp1X;
                    ry = perp1Y;
                }
                else if (dot2 < 0f)
                {
                    rx = perp2X;
                    ry = perp2Y;
                }
                else
                {
                    rx = perp1X;
                    ry = perp1Y;
                }
            }

            heightMm = Math.Clamp(span / denom, 400f, 8000f);
            widthMm = Math.Clamp(heightMm * safeAspect, 500f, 10000f);
        }

        return new WallCalibration
        {
            MountSide = side,
            CenterXMm = cx,
            CenterYMm = cy,
            RightX = rx,
            RightY = ry,
            DownX = dx,
            DownY = dy,
            WallWidthMm = widthMm,
            WallHeightMm = heightMm,
        };
    }

    /// <summary>
    /// Shifts the wall center in local wall coordinates along Right and Down (millimeters).
    /// </summary>
    public static void NudgeOffset(ref WallCalibration cal, float dLocalXMm, float dLocalYMm)
    {
        if (!float.IsFinite(dLocalXMm) || !float.IsFinite(dLocalYMm))
        {
            return;
        }

        cal.CenterXMm += dLocalXMm * cal.RightX + dLocalYMm * cal.DownX;
        cal.CenterYMm += dLocalXMm * cal.RightY + dLocalYMm * cal.DownY;
    }

    /// <summary>
    /// Scales wall width by factor and locks wall height to the current screen aspect ratio.
    /// </summary>
    public static void NudgeScale(ref WallCalibration cal, float factor, float screenAspect)
    {
        if (!float.IsFinite(factor) || factor <= 0f)
        {
            return;
        }

        float safeFactor = Math.Clamp(factor, 0.5f, 2.0f);
        float safeAspect = Math.Clamp(float.IsFinite(screenAspect) ? screenAspect : 1.5f, 0.5f, 3.0f);
        cal.WallWidthMm = Math.Clamp(cal.WallWidthMm * safeFactor, 500f, 10000f);
        cal.WallHeightMm = Math.Clamp(cal.WallWidthMm / safeAspect, 400f, 8000f);
    }

    /// <summary>
    /// Rotates the orthonormal (Right, Down) basis by deltaDeg while strictly maintaining unit length and orthogonality.
    /// </summary>
    public static void NudgeTilt(ref WallCalibration cal, float deltaDeg)
    {
        if (!float.IsFinite(deltaDeg))
        {
            return;
        }

        float rad = deltaDeg * Deg2Rad;
        float c = MathF.Cos(rad);
        float s = MathF.Sin(rad);

        float rx = cal.RightX * c - cal.RightY * s;
        float ry = cal.RightX * s + cal.RightY * c;
        float dx = cal.DownX * c - cal.DownY * s;
        float dy = cal.DownX * s + cal.DownY * c;

        float rLen = MathF.Sqrt(rx * rx + ry * ry);
        if (rLen > 1e-5f)
        {
            float inv = 1f / rLen;
            rx *= inv;
            ry *= inv;
        }
        else
        {
            rx = -1f;
            ry = 0f;
        }

        // Reconstruct exact unit perpendicular preserving handedness
        float cross = rx * dy - ry * dx;
        if (cross >= 0f)
        {
            dx = -ry;
            dy = rx;
        }
        else
        {
            dx = ry;
            dy = -rx;
        }

        cal.RightX = rx;
        cal.RightY = ry;
        cal.DownX = dx;
        cal.DownY = dy;
    }

    /// <summary>
    /// Updates MountSide (0 = Top, 1 = Bottom, 2 = Left, 3 = Right) and aligns the corresponding axis sign with Center.
    /// </summary>
    public static void SetMountSide(ref WallCalibration cal, byte mountSide)
    {
        byte side = SanitizeMountSide(mountSide);
        cal.MountSide = side;

        if (!IsSideMount(side))
        {
            float dot = cal.CenterXMm * cal.DownX + cal.CenterYMm * cal.DownY;
            if ((side == MountTop && dot < 0f) || (side == MountBottom && dot > 0f))
            {
                cal.DownX = -cal.DownX;
                cal.DownY = -cal.DownY;
            }
        }
        else
        {
            float dot = cal.CenterXMm * cal.RightX + cal.CenterYMm * cal.RightY;
            if ((side == MountLeft && dot < 0f) || (side == MountRight && dot > 0f))
            {
                cal.RightX = -cal.RightX;
                cal.RightY = -cal.RightY;
            }
        }
    }

    /// <summary>
    /// Validates and re-orthonormalizes a loaded calibration so malformed disk values never produce NaN/degenerate frames.
    /// </summary>
    public static void EnsureOrthonormal(ref WallCalibration cal)
    {
        if (!float.IsFinite(cal.CenterXMm) || !float.IsFinite(cal.CenterYMm) ||
            !float.IsFinite(cal.RightX) || !float.IsFinite(cal.RightY) ||
            !float.IsFinite(cal.DownX) || !float.IsFinite(cal.DownY) ||
            !float.IsFinite(cal.WallWidthMm) || !float.IsFinite(cal.WallHeightMm))
        {
            cal = Default();
            return;
        }

        cal.MountSide = SanitizeMountSide(cal.MountSide);
        cal.WallWidthMm = Math.Clamp(cal.WallWidthMm, 500f, 10000f);
        cal.WallHeightMm = Math.Clamp(cal.WallHeightMm, 400f, 8000f);

        float rLen = MathF.Sqrt(cal.RightX * cal.RightX + cal.RightY * cal.RightY);
        if (rLen < 1e-4f)
        {
            float dLen = MathF.Sqrt(cal.DownX * cal.DownX + cal.DownY * cal.DownY);
            if (dLen >= 1e-4f)
            {
                float invD = 1f / dLen;
                cal.DownX *= invD;
                cal.DownY *= invD;
                float p1x = -cal.DownY;
                float p1y = cal.DownX;
                float p2x = cal.DownY;
                float p2y = -cal.DownX;
                float dot1 = cal.CenterXMm * p1x + cal.CenterYMm * p1y;
                bool useP1 = cal.MountSide == MountRight ? dot1 < 0f : dot1 > 0f;
                cal.RightX = useP1 ? p1x : p2x;
                cal.RightY = useP1 ? p1y : p2y;
                return;
            }

            cal = DefaultForMount(cal.MountSide, 1.5f);
            return;
        }

        float invR = 1f / rLen;
        cal.RightX *= invR;
        cal.RightY *= invR;

        float cross = cal.RightX * cal.DownY - cal.RightY * cal.DownX;
        if (MathF.Abs(cross) < 1e-4f)
        {
            // Recover perpendicular from mount side if Down was collinear or zero
            float p1x = -cal.RightY;
            float p1y = cal.RightX;
            float p2x = cal.RightY;
            float p2y = -cal.RightX;
            float dot1 = cal.CenterXMm * p1x + cal.CenterYMm * p1y;
            bool useP1 = cal.MountSide == MountBottom ? dot1 < 0f : dot1 > 0f;
            cal.DownX = useP1 ? p1x : p2x;
            cal.DownY = useP1 ? p1y : p2y;
        }
        else if (cross > 0f)
        {
            cal.DownX = -cal.RightY;
            cal.DownY = cal.RightX;
        }
        else
        {
            cal.DownX = cal.RightY;
            cal.DownY = -cal.RightX;
        }
    }

    /// <summary>
    /// Projects raw sensor Cartesian coordinates (sx, sy) in mm into local wall millimeters and normalized wall (u, v)
    /// in [0, 1] x [0, 1] with (0, 0) = top-left and (1, 1) = bottom-right.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ProjectSensorToWall(
        in WallCalibration cal,
        float sx,
        float sy,
        out float localX,
        out float localY,
        out float u,
        out float v)
    {
        float dx = sx - cal.CenterXMm;
        float dy = sy - cal.CenterYMm;
        localX = dx * cal.RightX + dy * cal.RightY;
        localY = dx * cal.DownX + dy * cal.DownY;

        float safeW = cal.WallWidthMm > 100f ? cal.WallWidthMm : 100f;
        float safeH = cal.WallHeightMm > 100f ? cal.WallHeightMm : 100f;
        u = localX / safeW + 0.5f;
        v = localY / safeH + 0.5f;
    }

    /// <summary>
    /// Inverse of ProjectSensorToWall: maps normalized wall coordinates (u, v) back to raw sensor Cartesian space (sx, sy) in mm.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void UnprojectWallToSensor(in WallCalibration cal, float u, float v, out float sx, out float sy)
    {
        float localX = (u - 0.5f) * cal.WallWidthMm;
        float localY = (v - 0.5f) * cal.WallHeightMm;
        sx = cal.CenterXMm + localX * cal.RightX + localY * cal.DownX;
        sy = cal.CenterYMm + localX * cal.RightY + localY * cal.DownY;
    }
}
