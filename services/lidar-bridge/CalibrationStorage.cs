using System;
using System.Buffers;
using System.Buffers.Text;
using System.IO;
using System.Text.Json;

namespace LidarBridge;

/// <summary>
/// Byte-for-byte WallPulse-compatible loader and crash-safe atomic writer for the shared machine-level calibration file:
/// %LOCALAPPDATA%\InteractiveWall\lidar_calibration.json (strictly schemaVersion: 1, integer mountSide: 0..3,
/// 720-bin bgMinDistMm, atomic .tmp WriteThrough -> File.Replace + .bak fallback).
/// </summary>
public static class CalibrationStorage
{
    public const string SharedFolderName = "InteractiveWall";
    public const string SharedCalibrationFileName = "lidar_calibration.json";

    public static string GetDefaultCalibrationPath()
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string root = !string.IsNullOrWhiteSpace(localAppData) ? localAppData : AppContext.BaseDirectory;
        return Path.Combine(root, SharedFolderName, SharedCalibrationFileName);
    }

    public static bool Load(
        string path,
        ref WallCalibration cal,
        ref string comPort,
        LidarDetectorState? lidar = null,
        Action<string>? log = null)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        if (TryLoadFile(path, ref cal, ref comPort, lidar, log))
        {
            return true;
        }

        string bakPath = path + ".bak";
        if (File.Exists(bakPath))
        {
            log?.Invoke($"[warn] Primary calibration missing or corrupt ({path}); falling back to {bakPath}");
            return TryLoadFile(bakPath, ref cal, ref comPort, lidar, log);
        }

        return false;
    }

    private static bool TryLoadFile(
        string path,
        ref WallCalibration cal,
        ref string comPort,
        LidarDetectorState? lidar,
        Action<string>? log)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return false;
        }

        try
        {
            byte[] bytes = File.ReadAllBytes(path);
            return TryParse(bytes, ref cal, ref comPort, lidar, path, log);
        }
        catch (Exception ex)
        {
            log?.Invoke($"[warn] Ignoring malformed calibration ({path}): {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Parses schemaVersion 1 UTF-8 JSON bytes into 4-mount calibration (0..3), COM port, and optional 720-bin background mask.
    /// </summary>
    public static bool TryParse(
        ReadOnlySpan<byte> utf8Bytes,
        ref WallCalibration cal,
        ref string comPort,
        LidarDetectorState? lidar = null,
        string sourceLabel = "<memory>",
        Action<string>? log = null)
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
            string loadedPort = string.IsNullOrWhiteSpace(comPort) ? "AUTO" : comPort.Trim();
            bool parsedBgCaptured = false;
            bool bgBinsValid = false;
            bool sawAnyField = false;
            Span<float> tempBins = stackalloc float[LidarDetectorState.AngleBins];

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
                        log?.Invoke($"[warn] Unsupported calibration schemaVersion in {sourceLabel}; expected {WallCalibration.SchemaVersion}.");
                        return false;
                    }
                }
                else if (reader.ValueTextEquals("mountSide"u8))
                {
                    if (!reader.Read() || reader.TokenType != JsonTokenType.Number || !reader.TryGetInt32(out int sideVal))
                    {
                        return false;
                    }

                    loaded.MountSide = WallCalibration.SanitizeMountSide(sideVal);
                    sawAnyField = true;
                }
                else if (reader.ValueTextEquals("centerXMm"u8))
                {
                    if (!reader.Read() || !reader.TryGetSingle(out float v))
                    {
                        return false;
                    }

                    loaded.CenterXMm = v;
                    sawAnyField = true;
                }
                else if (reader.ValueTextEquals("centerYMm"u8))
                {
                    if (!reader.Read() || !reader.TryGetSingle(out float v))
                    {
                        return false;
                    }

                    loaded.CenterYMm = v;
                    sawAnyField = true;
                }
                else if (reader.ValueTextEquals("rightX"u8))
                {
                    if (!reader.Read() || !reader.TryGetSingle(out float v))
                    {
                        return false;
                    }

                    loaded.RightX = v;
                    sawAnyField = true;
                }
                else if (reader.ValueTextEquals("rightY"u8))
                {
                    if (!reader.Read() || !reader.TryGetSingle(out float v))
                    {
                        return false;
                    }

                    loaded.RightY = v;
                    sawAnyField = true;
                }
                else if (reader.ValueTextEquals("downX"u8))
                {
                    if (!reader.Read() || !reader.TryGetSingle(out float v))
                    {
                        return false;
                    }

                    loaded.DownX = v;
                    sawAnyField = true;
                }
                else if (reader.ValueTextEquals("downY"u8))
                {
                    if (!reader.Read() || !reader.TryGetSingle(out float v))
                    {
                        return false;
                    }

                    loaded.DownY = v;
                    sawAnyField = true;
                }
                else if (reader.ValueTextEquals("wallWidthMm"u8))
                {
                    if (!reader.Read() || !reader.TryGetSingle(out float v))
                    {
                        return false;
                    }

                    loaded.WallWidthMm = v;
                    sawAnyField = true;
                }
                else if (reader.ValueTextEquals("wallHeightMm"u8))
                {
                    if (!reader.Read() || !reader.TryGetSingle(out float v))
                    {
                        return false;
                    }

                    loaded.WallHeightMm = v;
                    sawAnyField = true;
                }
                else if (reader.ValueTextEquals("comPort"u8))
                {
                    if (!reader.Read())
                    {
                        return false;
                    }

                    if (reader.TokenType == JsonTokenType.String)
                    {
                        string? p = reader.GetString();
                        if (!string.IsNullOrWhiteSpace(p))
                        {
                            loadedPort = p.Trim();
                        }

                        sawAnyField = true;
                    }
                    else
                    {
                        reader.Skip();
                    }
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

            if (lidar != null)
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
                    WallHitDetector.ResetBackground(lidar);
                    if (parsedBgCaptured)
                    {
                        log?.Invoke($"[warn] Ignoring invalid bgMinDistMm in calibration ({sourceLabel}); using default 12000mm background mask.");
                    }
                }
            }

            log?.Invoke($"[info] Loaded calibration from {sourceLabel} ({(int)cal.WallWidthMm}x{(int)cal.WallHeightMm}mm, mount={WallCalibration.MountSideLabel(cal.MountSide)}, port={comPort}, bg={(lidar != null && lidar.BgCaptured != 0 ? "READY" : "DEFAULT")})");
            return true;
        }
        catch (Exception ex)
        {
            log?.Invoke($"[warn] Ignoring malformed calibration ({sourceLabel}): {ex.Message}");
            return false;
        }
    }

    public static bool SaveAtomic(
        string path,
        in WallCalibration cal,
        string comPort,
        LidarDetectorState? lidar = null,
        Action<string>? log = null)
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

            string safePort = string.IsNullOrWhiteSpace(comPort) ? "AUTO" : comPort.Trim();
            bool bgCaptured = lidar != null && lidar.BgCaptured != 0;
            var buf = new ArrayBufferWriter<byte>(bgCaptured ? 8192 : 512);
            using (var w = new Utf8JsonWriter(buf, new JsonWriterOptions { Indented = true }))
            {
                w.WriteStartObject();
                w.WriteNumber("schemaVersion"u8, WallCalibration.SchemaVersion);
                w.WriteNumber("mountSide"u8, WallCalibration.SanitizeMountSide(safeCal.MountSide));
                w.WriteNumber("centerXMm"u8, safeCal.CenterXMm);
                w.WriteNumber("centerYMm"u8, safeCal.CenterYMm);
                w.WriteNumber("rightX"u8, safeCal.RightX);
                w.WriteNumber("rightY"u8, safeCal.RightY);
                w.WriteNumber("downX"u8, safeCal.DownX);
                w.WriteNumber("downY"u8, safeCal.DownY);
                w.WriteNumber("wallWidthMm"u8, safeCal.WallWidthMm);
                w.WriteNumber("wallHeightMm"u8, safeCal.WallHeightMm);
                w.WriteString("comPort"u8, safePort);
                w.WriteBoolean("bgCaptured"u8, bgCaptured);

                if (bgCaptured && lidar != null)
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

            log?.Invoke($"[info] Saved calibration to {path} ({(int)safeCal.WallWidthMm}x{(int)safeCal.WallHeightMm}mm, mount={WallCalibration.MountSideLabel(safeCal.MountSide)}, port={safePort}, bg={(bgCaptured ? "READY" : "DEFAULT")})");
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

            log?.Invoke($"[warn] Failed to save calibration ({path}): {ex.Message}");
            return false;
        }
    }
}
