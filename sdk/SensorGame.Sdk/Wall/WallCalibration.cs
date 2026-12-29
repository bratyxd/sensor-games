using System;
using System.Buffers;
using System.Buffers.Text;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using BringEngine.Core.Logging;
using BringEngine.Core.Math;
using BringEngine.Core.Memory;

namespace SensorGame.Sdk.Wall;

/// <summary>
/// Pure rigid orthonormal wall-plane rectangle basis in raw sensor Cartesian space (millimeters).
/// 100% compatible with WallPulse's shared machine-level schemaVersion 1 calibration at
/// %LOCALAPPDATA%\InteractiveWall\lidar_calibration.json.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct WallCalibration
{
    public const int SchemaVersion = 1;
    public const byte MountTop = 0;
    public const byte MountBottom = 1;
    public const float DefaultVirtualHeight = 720f;

    public byte MountSide; // 0 = Top, 1 = Bottom
    public float CenterXMm;
    public float CenterYMm;
    public float RightX;
    public float RightY;
    public float DownX;
    public float DownY;
    public float WallWidthMm;
    public float WallHeightMm;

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
    /// Solves an exact rigid orthonormal wall basis from two chest-height target points in raw sensor space:
    /// left target at (targetInsetU, 0.5) and right target at (1 - targetInsetU, 0.5).
    /// </summary>
    public static WallCalibration SolveFromTwoPoints(
        float leftSx,
        float leftSy,
        float rightSx,
        float rightSy,
        byte mountSide,
        float screenAspect,
        float targetInsetU = 0.20f)
    {
        byte side = mountSide == MountTop ? MountTop : MountBottom;
        float cx = (leftSx + rightSx) * 0.5f;
        float cy = (leftSy + rightSy) * 0.5f;

        float vx = rightSx - leftSx;
        float vy = rightSy - leftSy;
        float span = DetMath.Sqrt(vx * vx + vy * vy);
        if (span < 10f)
        {
            WallCalibration fallback = Default();
            SetMountSide(ref fallback, side);
            return fallback;
        }

        float invSpan = 1f / span;
        float rx = vx * invSpan;
        float ry = vy * invSpan;

        // Two unit perpendiculars to Right
        float p1x = -ry;
        float p1y = rx;
        float p2x = ry;
        float p2y = -rx;

        float dot1 = cx * p1x + cy * p1y;
        float dot2 = cx * p2x + cy * p2y;

        float dx;
        float dy;
        if (side == MountTop)
        {
            // Top mount: sensor at origin is above wall center, so Center · Down > 0
            if (dot1 > 0f)
            {
                dx = p1x;
                dy = p1y;
            }
            else if (dot2 > 0f)
            {
                dx = p2x;
                dy = p2y;
            }
            else
            {
                dx = p2x;
                dy = p2y;
            }
        }
        else
        {
            // Bottom mount: sensor at origin is below wall center, so Center · Down < 0
            if (dot1 < 0f)
            {
                dx = p1x;
                dy = p1y;
            }
            else if (dot2 < 0f)
            {
                dx = p2x;
                dy = p2y;
            }
            else
            {
                dx = p2x;
                dy = p2y;
            }
        }

        float safeInset = DetMath.Clamp(targetInsetU, 0.05f, 0.45f);
        float denom = 1f - 2f * safeInset;
        float safeAspect = DetMath.Clamp(screenAspect, 0.5f, 3.0f);
        float widthMm = DetMath.Clamp(span / denom, 500f, 10000f);
        float heightMm = DetMath.Clamp(widthMm / safeAspect, 400f, 8000f);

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
        cal.CenterXMm += dLocalXMm * cal.RightX + dLocalYMm * cal.DownX;
        cal.CenterYMm += dLocalXMm * cal.RightY + dLocalYMm * cal.DownY;
    }

    /// <summary>
    /// Scales wall width by factor and locks wall height to the current screen aspect ratio.
    /// </summary>
    public static void NudgeScale(ref WallCalibration cal, float factor, float screenAspect)
    {
        float safeFactor = DetMath.Clamp(factor, 0.5f, 2.0f);
        float safeAspect = DetMath.Clamp(screenAspect, 0.5f, 3.0f);
        cal.WallWidthMm = DetMath.Clamp(cal.WallWidthMm * safeFactor, 500f, 10000f);
        cal.WallHeightMm = DetMath.Clamp(cal.WallWidthMm / safeAspect, 400f, 8000f);
    }

    /// <summary>
    /// Rotates the orthonormal (Right, Down) basis by deltaDeg while strictly maintaining unit length and orthogonality.
    /// </summary>
    public static void NudgeTilt(ref WallCalibration cal, float deltaDeg)
    {
        float rad = deltaDeg * DetMath.Deg2Rad;
        float c = DetMath.Cos(rad);
        float s = DetMath.Sin(rad);

        float rx = cal.RightX * c - cal.RightY * s;
        float ry = cal.RightX * s + cal.RightY * c;
        float dx = cal.DownX * c - cal.DownY * s;
        float dy = cal.DownX * s + cal.DownY * c;

        float rLen = DetMath.Sqrt(rx * rx + ry * ry);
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
    /// Updates MountSide (0 = Top, 1 = Bottom) and aligns Down sign with Center · Down orientation.
    /// </summary>
    public static void SetMountSide(ref WallCalibration cal, byte mountSide)
    {
        byte side = mountSide == MountTop ? MountTop : MountBottom;
        cal.MountSide = side;

        float dot = cal.CenterXMm * cal.DownX + cal.CenterYMm * cal.DownY;
        if ((side == MountTop && dot < 0f) || (side == MountBottom && dot > 0f))
        {
            cal.DownX = -cal.DownX;
            cal.DownY = -cal.DownY;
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

        cal.MountSide = cal.MountSide == MountTop ? MountTop : MountBottom;
        cal.WallWidthMm = DetMath.Clamp(cal.WallWidthMm, 500f, 10000f);
        cal.WallHeightMm = DetMath.Clamp(cal.WallHeightMm, 400f, 8000f);

        float rLen = DetMath.Sqrt(cal.RightX * cal.RightX + cal.RightY * cal.RightY);
        if (rLen < 1e-4f)
        {
            cal = Default();
            return;
        }

        float invR = 1f / rLen;
        cal.RightX *= invR;
        cal.RightY *= invR;

        float cross = cal.RightX * cal.DownY - cal.RightY * cal.DownX;
        if (DetMath.Abs(cross) < 1e-4f)
        {
            // Recover perpendicular from mount side if Down was collinear or zero
            float p1x = -cal.RightY;
            float p1y = cal.RightX;
            float p2x = cal.RightY;
            float p2y = -cal.RightX;
            float dot1 = cal.CenterXMm * p1x + cal.CenterYMm * p1y;
            bool useP1 = cal.MountSide == MountTop ? dot1 > 0f : dot1 < 0f;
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
    /// Projects raw sensor Cartesian coordinates (sx, sy) in mm into normalized wall coordinates (u, v) in [0, 1] x [0, 1]
    /// with (0, 0) = top-left and (1, 1) = bottom-right.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly void ProjectSensorToWall(float sx, float sy, out float u, out float v)
    {
        ProjectSensorToWall(in this, sx, sy, out _, out _, out u, out v);
    }

    /// <summary>
    /// Projects raw sensor Cartesian coordinates (sx, sy) in mm into local wall millimeters and normalized wall (u, v).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly void ProjectSensorToWall(
        float sx,
        float sy,
        out float localX,
        out float localY,
        out float u,
        out float v)
    {
        ProjectSensorToWall(in this, sx, sy, out localX, out localY, out u, out v);
    }

    /// <summary>
    /// Projects raw sensor Cartesian coordinates (sx, sy) in mm into normalized wall coordinates (u, v).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ProjectSensorToWall(in WallCalibration cal, float sx, float sy, out float u, out float v)
    {
        ProjectSensorToWall(in cal, sx, sy, out _, out _, out u, out v);
    }

    /// <summary>
    /// Projects raw sensor Cartesian coordinates (sx, sy) in mm into local wall millimeters and normalized wall (u, v).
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
    /// Inverse of <see cref="ProjectSensorToWall(in WallCalibration, float, float, out float, out float)"/>:
    /// maps normalized wall coordinates (u, v) back to raw sensor Cartesian space (sx, sy) in mm.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly void UnprojectWallToSensor(float u, float v, out float sx, out float sy)
    {
        UnprojectWallToSensor(in this, u, v, out sx, out sy);
    }

    /// <summary>
    /// Inverse of <see cref="ProjectSensorToWall(in WallCalibration, float, float, out float, out float)"/>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void UnprojectWallToSensor(in WallCalibration cal, float u, float v, out float sx, out float sy)
    {
        float localX = (u - 0.5f) * cal.WallWidthMm;
        float localY = (v - 0.5f) * cal.WallHeightMm;
        sx = cal.CenterXMm + localX * cal.RightX + localY * cal.DownX;
        sy = cal.CenterYMm + localX * cal.RightY + localY * cal.DownY;
    }

    /// <summary>
    /// Maps normalized wall coordinates (u, v) with top-left (0, 0) into Bring Engine 2D 720p ortho canvas coordinates
    /// where (0, 0) is bottom-left and virtual height is 720:
    /// <c>canvasX = u * (720f * aspect)</c>, <c>canvasY = (1f - v) * 720f</c>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void WallToCanvas(
        float u,
        float v,
        float aspect,
        out float canvasX,
        out float canvasY,
        float virtualHeight = DefaultVirtualHeight)
    {
        float safeAspect = aspect > 0.01f ? aspect : (16f / 9f);
        float safeH = virtualHeight > 1f ? virtualHeight : DefaultVirtualHeight;
        canvasX = u * (safeH * safeAspect);
        canvasY = (1f - v) * safeH;
    }

    /// <summary>
    /// Inverse of <see cref="WallToCanvas"/>: converts Bring Engine 2D ortho canvas coordinates back to normalized (u, v).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void CanvasToWall(
        float canvasX,
        float canvasY,
        float aspect,
        out float u,
        out float v,
        float virtualHeight = DefaultVirtualHeight)
    {
        float safeAspect = aspect > 0.01f ? aspect : (16f / 9f);
        float safeH = virtualHeight > 1f ? virtualHeight : DefaultVirtualHeight;
        float virtualW = safeH * safeAspect;
        u = canvasX / virtualW;
        v = 1f - (canvasY / safeH);
    }

    /// <summary>
    /// Converts viewport pixel coordinates (e.g. MouseX, MouseY with top-left origin) into clamped normalized wall (u, v).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ViewportToWall(
        float pixelX,
        float pixelY,
        float viewportWidth,
        float viewportHeight,
        out float u,
        out float v)
    {
        u = viewportWidth > 0f ? DetMath.Clamp01(pixelX / viewportWidth) : 0.5f;
        v = viewportHeight > 0f ? DetMath.Clamp01(pixelY / viewportHeight) : 0.5f;
    }
}

/// <summary>
/// Byte-for-byte WallPulse-compatible loader & atomic writer for the shared machine-level calibration file:
/// <c>%LOCALAPPDATA%\InteractiveWall\lidar_calibration.json</c> (with automatic <c>.bak</c> fallback).
/// Uses zero-reflection <see cref="Utf8JsonReader"/> and <see cref="Utf8JsonWriter"/>.
/// </summary>
public static unsafe class WallCalibrationStorage
{
    public const string SharedFolderName = "InteractiveWall";
    public const string SharedCalibrationFileName = "lidar_calibration.json";

    public static string GetSharedCalibrationPath()
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string root = !string.IsNullOrWhiteSpace(localAppData) ? localAppData : AppContext.BaseDirectory;
        return Path.Combine(root, SharedFolderName, SharedCalibrationFileName);
    }

    /// <summary>
    /// Loads calibration, preferred COM port, and optional 720-bin background mask from
    /// <c>%LOCALAPPDATA%\InteractiveWall\lidar_calibration.json</c> (falling back to <c>.bak</c>).
    /// </summary>
    public static bool LoadSharedCalibration(
        ref WallCalibration cal,
        ref FixedString64 comPort,
        ref LidarDetectorState lidar,
        LogState* log = null)
    {
        return LoadSharedCalibrationFromPath(GetSharedCalibrationPath(), ref cal, ref comPort, ref lidar, log);
    }

    /// <summary>
    /// Loads calibration and preferred COM port without populating a <see cref="LidarDetectorState"/>.
    /// </summary>
    public static bool LoadSharedCalibration(
        ref WallCalibration cal,
        ref FixedString64 comPort,
        LogState* log = null)
    {
        LidarDetectorState dummy = default;
        return LoadSharedCalibrationFromPath(GetSharedCalibrationPath(), ref cal, ref comPort, ref dummy, log);
    }

    public static bool LoadSharedCalibrationFromPath(
        string path,
        ref WallCalibration cal,
        ref FixedString64 comPort,
        LogState* log = null)
    {
        LidarDetectorState dummy = default;
        return LoadSharedCalibrationFromPath(path, ref cal, ref comPort, ref dummy, log);
    }

    public static bool LoadSharedCalibrationFromPath(
        string path,
        ref WallCalibration cal,
        ref FixedString64 comPort,
        ref LidarDetectorState lidar,
        LogState* log = null)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        if (TryLoadSharedCalibrationFile(path, ref cal, ref comPort, ref lidar, log))
        {
            return true;
        }

        string bakPath = path + ".bak";
        if (File.Exists(bakPath))
        {
            if (log != null)
            {
                LogSystem.Warn(log, $"Primary shared calibration missing or corrupt ({path}); falling back to {bakPath}");
            }

            return TryLoadSharedCalibrationFile(bakPath, ref cal, ref comPort, ref lidar, log);
        }

        return false;
    }

    private static bool TryLoadSharedCalibrationFile(
        string path,
        ref WallCalibration cal,
        ref FixedString64 comPort,
        ref LidarDetectorState lidar,
        LogState* log)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return false;
        }

        try
        {
            byte[] bytes = File.ReadAllBytes(path);
            return TryParseSharedCalibration(bytes, ref cal, ref comPort, ref lidar, path, log);
        }
        catch (Exception ex)
        {
            if (log != null)
            {
                LogSystem.Warn(log, $"Ignoring malformed shared calibration ({path}): {ex.Message}");
            }

            return false;
        }
    }

    /// <summary>
    /// Parses WallPulse schemaVersion 1 UTF-8 JSON bytes into calibration, COM port, and optional background bins.
    /// </summary>
    public static bool TryParseSharedCalibration(
        ReadOnlySpan<byte> utf8Bytes,
        ref WallCalibration cal,
        ref FixedString64 comPort,
        ref LidarDetectorState lidar,
        string sourceLabel = "<memory>",
        LogState* log = null)
    {
        ReadOnlySpan<byte> jsonSpan = utf8Bytes;
        if (jsonSpan.Length >= 3 && jsonSpan[0] == 0xEF && jsonSpan[1] == 0xBB && jsonSpan[2] == 0xBF)
        {
            jsonSpan = jsonSpan.Slice(3);
        }

        if (jsonSpan.IsEmpty)
        {
            return false;
        }

        try
        {
            WallCalibration loaded = cal;
            FixedString64 loadedPort = comPort;
            bool parsedBgCaptured = false;
            bool bgBinsValid = false;
            bool sawAnyField = false;
            float* tempBins = stackalloc float[LidarDetectorState.AngleBins];

            var reader = new Utf8JsonReader(jsonSpan, isFinalBlock: true, state: default);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            {
                return false;
            }

            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndObject)
                {
                    break;
                }

                if (reader.TokenType != JsonTokenType.PropertyName)
                {
                    return false;
                }

                if (reader.ValueTextEquals("schemaVersion"u8))
                {
                    if (!reader.Read() ||
                        reader.TokenType != JsonTokenType.Number ||
                        !reader.TryGetInt32(out int schemaVersion) ||
                        schemaVersion != WallCalibration.SchemaVersion)
                    {
                        if (log != null)
                        {
                            LogSystem.Warn(log, $"Unsupported shared calibration schemaVersion in {sourceLabel}; expected {WallCalibration.SchemaVersion}.");
                        }

                        return false;
                    }
                }
                else if (reader.ValueTextEquals("mountSide"u8))
                {
                    if (!reader.Read())
                    {
                        return false;
                    }

                    loaded.MountSide = (byte)(reader.GetInt32() == 0 ? WallCalibration.MountTop : WallCalibration.MountBottom);
                    sawAnyField = true;
                }
                else if (reader.ValueTextEquals("centerXMm"u8))
                {
                    if (!reader.Read())
                    {
                        return false;
                    }

                    loaded.CenterXMm = reader.GetSingle();
                    sawAnyField = true;
                }
                else if (reader.ValueTextEquals("centerYMm"u8))
                {
                    if (!reader.Read())
                    {
                        return false;
                    }

                    loaded.CenterYMm = reader.GetSingle();
                    sawAnyField = true;
                }
                else if (reader.ValueTextEquals("rightX"u8))
                {
                    if (!reader.Read())
                    {
                        return false;
                    }

                    loaded.RightX = reader.GetSingle();
                    sawAnyField = true;
                }
                else if (reader.ValueTextEquals("rightY"u8))
                {
                    if (!reader.Read())
                    {
                        return false;
                    }

                    loaded.RightY = reader.GetSingle();
                    sawAnyField = true;
                }
                else if (reader.ValueTextEquals("downX"u8))
                {
                    if (!reader.Read())
                    {
                        return false;
                    }

                    loaded.DownX = reader.GetSingle();
                    sawAnyField = true;
                }
                else if (reader.ValueTextEquals("downY"u8))
                {
                    if (!reader.Read())
                    {
                        return false;
                    }

                    loaded.DownY = reader.GetSingle();
                    sawAnyField = true;
                }
                else if (reader.ValueTextEquals("wallWidthMm"u8))
                {
                    if (!reader.Read())
                    {
                        return false;
                    }

                    loaded.WallWidthMm = reader.GetSingle();
                    sawAnyField = true;
                }
                else if (reader.ValueTextEquals("wallHeightMm"u8))
                {
                    if (!reader.Read())
                    {
                        return false;
                    }

                    loaded.WallHeightMm = reader.GetSingle();
                    sawAnyField = true;
                }
                else if (reader.ValueTextEquals("comPort"u8))
                {
                    if (!reader.Read())
                    {
                        return false;
                    }

                    string? p = reader.GetString();
                    if (!string.IsNullOrWhiteSpace(p))
                    {
                        loadedPort = FixedString64.From(p.Trim());
                    }

                    sawAnyField = true;
                }
                else if (reader.ValueTextEquals("bgCaptured"u8))
                {
                    if (!reader.Read())
                    {
                        return false;
                    }

                    if (reader.TokenType == JsonTokenType.True || reader.TokenType == JsonTokenType.False)
                    {
                        parsedBgCaptured = reader.GetBoolean();
                        sawAnyField = true;
                    }
                    else
                    {
                        reader.Skip();
                    }
                }
                else if (reader.ValueTextEquals("bgMinDistMm"u8))
                {
                    if (!reader.Read())
                    {
                        return false;
                    }

                    if (reader.TokenType == JsonTokenType.StartArray)
                    {
                        int idx = 0;
                        bool allValid = true;
                        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                        {
                            if (reader.TokenType != JsonTokenType.Number ||
                                !reader.TryGetSingle(out float dist) ||
                                !float.IsFinite(dist) ||
                                dist <= 0f)
                            {
                                allValid = false;
                                if (reader.TokenType == JsonTokenType.StartObject || reader.TokenType == JsonTokenType.StartArray)
                                {
                                    reader.Skip();
                                }
                            }
                            else if (idx < LidarDetectorState.AngleBins)
                            {
                                tempBins[idx] = dist;
                            }

                            idx++;
                        }

                        bgBinsValid = allValid && idx == LidarDetectorState.AngleBins;
                        sawAnyField = true;
                    }
                    else
                    {
                        reader.Skip();
                    }
                }
                else
                {
                    if (!reader.Read())
                    {
                        return false;
                    }

                    reader.Skip();
                }
            }

            if (reader.TokenType != JsonTokenType.EndObject || reader.Read() || !sawAnyField)
            {
                return false;
            }

            WallCalibration.EnsureOrthonormal(ref loaded);
            cal = loaded;
            comPort = loadedPort;

            if (lidar.BgMinDistMm != null)
            {
                if (parsedBgCaptured && bgBinsValid)
                {
                    for (int i = 0; i < LidarDetectorState.AngleBins; i++)
                    {
                        lidar.BgMinDistMm[i] = tempBins[i];
                    }

                    lidar.BgCaptured = 1;
                    lidar.BgCapturing = 0;
                    lidar.BgCaptureRevsDone = 0;
                    lidar.BgCaptureTargetRevs = 0;
                }
                else
                {
                    WallHitDetectorSystem.ResetBackground(ref lidar);
                    if (parsedBgCaptured && log != null)
                    {
                        LogSystem.Warn(log, $"Ignoring invalid bgMinDistMm in shared calibration ({sourceLabel}); using default 12000mm background mask.");
                    }
                }
            }

            if (log != null)
            {
                LogSystem.Info(log, $"Loaded shared calibration from {sourceLabel} ({(int)cal.WallWidthMm}x{(int)cal.WallHeightMm}mm, mount={(cal.MountSide == 0 ? "Top" : "Bottom")}, port={comPort}, bg={(lidar.BgCaptured != 0 ? "READY" : "DEFAULT")})");
            }

            return true;
        }
        catch (Exception ex)
        {
            if (log != null)
            {
                LogSystem.Warn(log, $"Ignoring malformed shared calibration ({sourceLabel}): {ex.Message}");
            }

            return false;
        }
    }

    public static bool SaveSharedCalibrationAtomic(
        in WallCalibration cal,
        in FixedString64 comPort,
        in LidarDetectorState lidar,
        LogState* log = null)
    {
        return SaveSharedCalibrationAtomicToPath(GetSharedCalibrationPath(), in cal, in comPort, in lidar, log);
    }

    public static bool SaveSharedCalibrationAtomicToPath(
        string path,
        in WallCalibration cal,
        in FixedString64 comPort,
        in LidarDetectorState lidar,
        LogState* log = null)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        string? dir = Path.GetDirectoryName(path);
        string tmpPath = path + ".tmp";
        string bakPath = path + ".bak";

        try
        {
            WallCalibration safeCal = cal;
            WallCalibration.EnsureOrthonormal(ref safeCal);

            if (!float.IsFinite(safeCal.CenterXMm) || !float.IsFinite(safeCal.CenterYMm) ||
                !float.IsFinite(safeCal.RightX) || !float.IsFinite(safeCal.RightY) ||
                !float.IsFinite(safeCal.DownX) || !float.IsFinite(safeCal.DownY) ||
                !float.IsFinite(safeCal.WallWidthMm) || !float.IsFinite(safeCal.WallHeightMm))
            {
                safeCal = WallCalibration.Default();
            }

            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            bool bgCaptured = lidar.BgCaptured != 0 && lidar.BgMinDistMm != null;
            var buf = new ArrayBufferWriter<byte>(bgCaptured ? 8192 : 512);
            using (var w = new Utf8JsonWriter(buf, new JsonWriterOptions { Indented = true }))
            {
                w.WriteStartObject();
                w.WriteNumber("schemaVersion"u8, WallCalibration.SchemaVersion);
                w.WriteNumber("mountSide"u8, safeCal.MountSide);
                w.WriteNumber("centerXMm"u8, safeCal.CenterXMm);
                w.WriteNumber("centerYMm"u8, safeCal.CenterYMm);
                w.WriteNumber("rightX"u8, safeCal.RightX);
                w.WriteNumber("rightY"u8, safeCal.RightY);
                w.WriteNumber("downX"u8, safeCal.DownX);
                w.WriteNumber("downY"u8, safeCal.DownY);
                w.WriteNumber("wallWidthMm"u8, safeCal.WallWidthMm);
                w.WriteNumber("wallHeightMm"u8, safeCal.WallHeightMm);
                w.WriteString("comPort"u8, comPort.Length > 0 ? comPort.ToString() : "AUTO");
                w.WriteBoolean("bgCaptured"u8, bgCaptured);

                if (bgCaptured)
                {
                    Span<byte> arrBuf = stackalloc byte[LidarDetectorState.AngleBins * 11 + 8];
                    int pos = 0;
                    arrBuf[pos++] = (byte)'[';
                    var fmt = new StandardFormat('F', 1);

                    for (int i = 0; i < LidarDetectorState.AngleBins; i++)
                    {
                        if (i > 0)
                        {
                            arrBuf[pos++] = (byte)',';
                        }

                        float raw = lidar.BgMinDistMm[i];
                        float val = (float.IsFinite(raw) && raw > 0f && raw <= 1000000f)
                            ? raw
                            : LidarDetectorState.DefaultBgDistanceMm;
                        if (!Utf8Formatter.TryFormat(val, arrBuf.Slice(pos), out int written, fmt))
                        {
                            Utf8Formatter.TryFormat(LidarDetectorState.DefaultBgDistanceMm, arrBuf.Slice(pos), out written, fmt);
                        }

                        pos += written;
                    }

                    arrBuf[pos++] = (byte)']';
                    w.WritePropertyName("bgMinDistMm"u8);
                    w.WriteRawValue(arrBuf.Slice(0, pos), skipInputValidation: false);
                }

                w.WriteEndObject();
            }

            using (var fs = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                fs.Write(buf.WrittenSpan);
                fs.Flush(flushToDisk: true);
            }

            if (File.Exists(path))
            {
                File.Replace(tmpPath, path, bakPath, ignoreMetadataErrors: true);
            }
            else
            {
                File.Move(tmpPath, path, overwrite: true);
            }

            if (log != null)
            {
                LogSystem.Info(log, $"Saved shared calibration to {path} ({(int)safeCal.WallWidthMm}x{(int)safeCal.WallHeightMm}mm, mount={(safeCal.MountSide == 0 ? "Top" : "Bottom")}, bg={(bgCaptured ? "READY" : "DEFAULT")})");
            }

            return true;
        }
        catch (Exception ex)
        {
            try
            {
                if (File.Exists(tmpPath))
                {
                    File.Delete(tmpPath);
                }
            }
            catch
            {
            }

            if (log != null)
            {
                LogSystem.Warn(log, $"Failed to save shared calibration ({path}): {ex.Message}");
            }

            return false;
        }
    }
}
