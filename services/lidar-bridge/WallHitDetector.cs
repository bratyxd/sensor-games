using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace LidarBridge;

public enum WallHitSource : byte
{
    Mouse = 0,
    Lidar = 1,
    Synthetic = 2,
}

public enum LidarConnStatus : byte
{
    Disconnected = 0,
    Probing = 1,
    StartingMotor = 2,
    Streaming = 3,
    Error = 4,
}

[StructLayout(LayoutKind.Sequential)]
public struct WallHitInput
{
    public float U;
    public float V;
    public WallHitSource Source;
    public long TimestampMs;
}

[StructLayout(LayoutKind.Sequential)]
public struct LidarDetectorConfig
{
    public byte MinQuality;
    public float MinDistanceMm;
    public float MaxDistanceMm;
    public int BgCaptureRevolutions;
    public float BgMarginMm;
    public float MaxPointGapMm;
    public int MinClusterPoints;
    public float MinBlobDiameterMm;
    public float MaxBlobDiameterMm;
    public float DebounceRadiusMm;
    public float DebounceCooldownSec;
    public float FarSingleRayDistanceMm;
    public byte FarSingleRayMinQuality;

    public static LidarDetectorConfig Default() => new LidarDetectorConfig
    {
        MinQuality = 5,
        MinDistanceMm = 150f,
        MaxDistanceMm = 10000f,
        BgCaptureRevolutions = 20,
        BgMarginMm = 80f,
        MaxPointGapMm = 120f,
        MinClusterPoints = 2,
        MinBlobDiameterMm = 15f,
        MaxBlobDiameterMm = 400f,
        DebounceRadiusMm = 220f,
        DebounceCooldownSec = 0.28f,
        FarSingleRayDistanceMm = 2000f,
        FarSingleRayMinQuality = 30,
    };
}

[StructLayout(LayoutKind.Sequential)]
public struct ProjectedScanPoint
{
    public float SxMm;
    public float SyMm;
    public float LocalXMm;
    public float LocalYMm;
    public float U;
    public float V;
    public float DistanceMm;
    public byte Quality;
    public byte IsForeground;
    public byte InRoi;
}

[StructLayout(LayoutKind.Sequential)]
public struct RecentHitSlot
{
    public float XMm;
    public float YMm;
    public float AgeSec;
    public byte Active;
}

/// <summary>
/// Preallocated, zero-GC hot-path detector state for 720-bin background subtraction,
/// single-linkage Euclidean ball-blob clustering, raw unclipped 2-point target capture,
/// and 16-slot multi-ball spatial/temporal debounce.
/// </summary>
public sealed class LidarDetectorState
{
    public const int AngleBins = 720;
    public const int MaxScanPoints = 2048;
    public const int MaxRecentHits = 16;
    public const int MaxDebugPoints = 512;
    public const float DefaultBgDistanceMm = 12000f;

    public const int AlignSteadyTargetRevs = 10;
    public const float AlignSteadyMaxDriftMm = 120f;
    public const float AlignIdealBallDiameterMm = 90f;
    public const float AlignMaxBlobDiameterMm = 280f;

    public readonly float[] BgMinDistMm = new float[AngleBins];
    public readonly float[] BgCaptureAccumMinMm = new float[AngleBins];
    public readonly ushort[] BgCaptureHitCount = new ushort[AngleBins];
    public readonly float[] AlignBackupBgMinDistMm = new float[AngleBins];

    public byte BgCapturing;
    public byte BgCaptured;
    public byte AlignBackupBgCaptured;
    public int BgCaptureRevsDone;
    public int BgCaptureTargetRevs;

    public readonly ProjectedScanPoint[] RevPoints = new ProjectedScanPoint[MaxScanPoints];
    public int RevPointCount;

    public readonly int[] ClusterLabels = new int[MaxScanPoints];
    public readonly int[] ClusterQueue = new int[MaxScanPoints];

    public readonly ProjectedScanPoint[] DebugPoints = new ProjectedScanPoint[MaxDebugPoints];
    public int DebugPointCount;

    public readonly RecentHitSlot[] RecentHits = new RecentHitSlot[MaxRecentHits];
    public RplidarNodeParser Parser;

    // Raw unclipped foreground steady-cluster sampler for 2-Point Alignment Wizard
    public byte AlignCaptureActive;
    public byte AlignRequireBg;
    public int AlignSteadyRevs;
    public float AlignAnchorSxMm;
    public float AlignAnchorSyMm;
    public float AlignSumSxMm;
    public float AlignSumSyMm;
    public float AlignLockedSxMm;
    public float AlignLockedSyMm;
    public byte AlignPointLocked;
    public float AlignLiveCandidateSxMm;
    public float AlignLiveCandidateSyMm;
    public byte AlignHasLiveCandidate;
    public float AlignExcludeSxMm;
    public float AlignExcludeSyMm;
    public float AlignExcludeRadiusMm;

    public int LastRevolutionPointCount;
    public int LastRoiPointCount;
    public int LastForegroundCount;
    public int LastClusterCount;
    public ulong RevolutionsCompleted;

    public LidarDetectorState()
    {
        WallHitDetector.ResetAll(this);
    }
}

/// <summary>
/// Pure deterministic interactive-wall LiDAR ball-hit detector (0 GC on hot path, zero GPU/BringEngine deps).
/// </summary>
public static class WallHitDetector
{
    private const float Deg2Rad = MathF.PI / 180f;

    public static void ResetAll(LidarDetectorState d)
    {
        ResetBackground(d);
        BackupBackground(d);
        EndAlignPointCapture(d);
        d.RevPointCount = 0;
        d.DebugPointCount = 0;
        d.LastRevolutionPointCount = 0;
        d.LastRoiPointCount = 0;
        d.LastForegroundCount = 0;
        d.LastClusterCount = 0;
        d.RevolutionsCompleted = 0;
        d.Parser = default;
        Array.Clear(d.RecentHits, 0, LidarDetectorState.MaxRecentHits);
    }

    public static void ResetBackground(LidarDetectorState d)
    {
        for (int i = 0; i < LidarDetectorState.AngleBins; i++)
        {
            d.BgMinDistMm[i] = LidarDetectorState.DefaultBgDistanceMm;
            d.BgCaptureAccumMinMm[i] = LidarDetectorState.DefaultBgDistanceMm;
            d.BgCaptureHitCount[i] = 0;
        }

        d.BgCapturing = 0;
        d.BgCaptured = 0;
        d.BgCaptureRevsDone = 0;
        d.BgCaptureTargetRevs = 0;
    }

    public static void BackupBackground(LidarDetectorState d)
    {
        Array.Copy(d.BgMinDistMm, d.AlignBackupBgMinDistMm, LidarDetectorState.AngleBins);
        d.AlignBackupBgCaptured = d.BgCaptured;
    }

    public static void RestoreBackground(LidarDetectorState d)
    {
        Array.Copy(d.AlignBackupBgMinDistMm, d.BgMinDistMm, LidarDetectorState.AngleBins);
        d.BgCaptured = d.AlignBackupBgCaptured;
        d.BgCapturing = 0;
        d.BgCaptureRevsDone = 0;
        d.BgCaptureTargetRevs = 0;
    }

    public static void BeginBackgroundCapture(LidarDetectorState d, int targetRevolutions)
    {
        int target = targetRevolutions > 0 ? targetRevolutions : 20;
        for (int i = 0; i < LidarDetectorState.AngleBins; i++)
        {
            d.BgCaptureAccumMinMm[i] = LidarDetectorState.DefaultBgDistanceMm;
            d.BgCaptureHitCount[i] = 0;
        }

        d.RevPointCount = 0;
        d.BgCapturing = 1;
        d.BgCaptureRevsDone = 0;
        d.BgCaptureTargetRevs = target;
    }

    public static void BeginAlignPointCapture(
        LidarDetectorState d,
        float excludeSxMm = 0f,
        float excludeSyMm = 0f,
        float excludeRadiusMm = 0f,
        bool requireBg = false)
    {
        d.RevPointCount = 0;
        d.AlignCaptureActive = 1;
        d.AlignRequireBg = (byte)(requireBg ? 1 : 0);
        d.AlignSteadyRevs = 0;
        d.AlignAnchorSxMm = 0f;
        d.AlignAnchorSyMm = 0f;
        d.AlignSumSxMm = 0f;
        d.AlignSumSyMm = 0f;
        d.AlignLockedSxMm = 0f;
        d.AlignLockedSyMm = 0f;
        d.AlignPointLocked = 0;
        d.AlignLiveCandidateSxMm = 0f;
        d.AlignLiveCandidateSyMm = 0f;
        d.AlignHasLiveCandidate = 0;
        d.AlignExcludeSxMm = excludeSxMm;
        d.AlignExcludeSyMm = excludeSyMm;
        d.AlignExcludeRadiusMm = excludeRadiusMm > 0f ? excludeRadiusMm : 0f;
    }

    public static void EndAlignPointCapture(LidarDetectorState d)
    {
        d.AlignCaptureActive = 0;
        d.AlignRequireBg = 0;
        d.AlignSteadyRevs = 0;
        d.AlignSumSxMm = 0f;
        d.AlignSumSyMm = 0f;
        d.AlignPointLocked = 0;
        d.AlignHasLiveCandidate = 0;
        d.AlignExcludeSxMm = 0f;
        d.AlignExcludeSyMm = 0f;
        d.AlignExcludeRadiusMm = 0f;
    }

    /// <summary>
    /// Converts polar sensor reading (angleDeg, distMm) to raw sensor Cartesian coordinates (sx, sy) in mm.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void PolarToSensorCartesian(float angleDeg, float distMm, out float sx, out float sy)
    {
        float rad = angleDeg * Deg2Rad;
        sx = distMm * MathF.Sin(rad);
        sy = distMm * MathF.Cos(rad);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ProjectCartesian(
        float sx,
        float sy,
        in WallCalibration cal,
        out float localX,
        out float localY,
        out float u,
        out float v)
    {
        WallCalibration.ProjectSensorToWall(in cal, sx, sy, out localX, out localY, out u, out v);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ProjectPoint(
        float angleDeg,
        float distMm,
        in WallCalibration cal,
        out float localX,
        out float localY,
        out float u,
        out float v)
    {
        PolarToSensorCartesian(angleDeg, distMm, out float sx, out float sy);
        WallCalibration.ProjectSensorToWall(in cal, sx, sy, out localX, out localY, out u, out v);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void UnprojectNormalized(
        float u,
        float v,
        in WallCalibration cal,
        out float sx,
        out float sy)
    {
        WallCalibration.UnprojectWallToSensor(in cal, u, v, out sx, out sy);
    }

    /// <summary>
    /// Advances age on active spatial debounce slots and expires entries past cooldown.
    /// </summary>
    public static void StepDebounce(LidarDetectorState d, float dtSec, float cooldownSec)
    {
        if (dtSec <= 0f)
        {
            return;
        }

        float safeCooldown = cooldownSec > 0.01f ? cooldownSec : 0.01f;
        for (int i = 0; i < LidarDetectorState.MaxRecentHits; i++)
        {
            if (d.RecentHits[i].Active == 0)
            {
                continue;
            }

            d.RecentHits[i].AgeSec += dtSec;
            if (d.RecentHits[i].AgeSec >= safeCooldown)
            {
                d.RecentHits[i].Active = 0;
            }
        }
    }

    /// <summary>
    /// Feeds raw RPLIDAR SCAN stream bytes through the parser, 720-bin background model,
    /// single-linkage ball clusterer, raw unclipped 2-point alignment sampler, and 16-slot multi-ball debounce table.
    /// </summary>
    public static int FeedRawBytes(
        LidarDetectorState d,
        ReadOnlySpan<byte> rawBytes,
        in WallCalibration cal,
        in LidarDetectorConfig cfg,
        Span<WallHitInput> outHits,
        out bool bgCaptureJustFinished,
        long timestampMs = 0)
    {
        return FeedRawBytes(d, rawBytes, in cal, in cfg, outHits, out bgCaptureJustFinished, out _, timestampMs);
    }

    public static int FeedRawBytes(
        LidarDetectorState d,
        ReadOnlySpan<byte> rawBytes,
        in WallCalibration cal,
        in LidarDetectorConfig cfg,
        Span<WallHitInput> outHits,
        out bool bgCaptureJustFinished,
        out bool alignPointJustLocked,
        long timestampMs = 0)
    {
        bgCaptureJustFinished = false;
        alignPointJustLocked = false;
        int hitsWritten = 0;

        if (rawBytes.IsEmpty)
        {
            return 0;
        }

        Span<RplidarNode> nodeChunk = stackalloc RplidarNode[128];
        int byteOffset = 0;

        while (byteOffset < rawBytes.Length)
        {
            int count = RplidarProtocol.FeedScanBytes(
                ref d.Parser,
                rawBytes.Slice(byteOffset),
                nodeChunk,
                out int consumed);
            byteOffset += consumed;

            for (int i = 0; i < count; i++)
            {
                ref readonly RplidarNode node = ref nodeChunk[i];

                if (node.IsStartOfScan != 0 && d.RevPointCount > 0)
                {
                    hitsWritten += FinalizeRevolution(
                        d,
                        in cfg,
                        outHits.Slice(hitsWritten),
                        ref bgCaptureJustFinished,
                        ref alignPointJustLocked,
                        timestampMs);
                }

                if (node.DistanceMm < cfg.MinDistanceMm ||
                    node.DistanceMm > cfg.MaxDistanceMm ||
                    node.Quality < cfg.MinQuality)
                {
                    continue;
                }

                int bin = (int)(node.AngleDeg * 2f);
                if (bin < 0)
                {
                    bin = 0;
                }
                else if (bin >= LidarDetectorState.AngleBins)
                {
                    bin %= LidarDetectorState.AngleBins;
                }

                if (d.BgCapturing != 0)
                {
                    if (node.DistanceMm < d.BgCaptureAccumMinMm[bin])
                    {
                        d.BgCaptureAccumMinMm[bin] = node.DistanceMm;
                    }

                    if (d.BgCaptureHitCount[bin] < ushort.MaxValue)
                    {
                        d.BgCaptureHitCount[bin]++;
                    }
                }

                int prevBin = bin == 0 ? LidarDetectorState.AngleBins - 1 : bin - 1;
                int nextBin = bin == LidarDetectorState.AngleBins - 1 ? 0 : bin + 1;
                float bgMin = MathF.Min(
                    d.BgMinDistMm[prevBin],
                    MathF.Min(d.BgMinDistMm[bin], d.BgMinDistMm[nextBin]));
                byte isFg = (byte)(node.DistanceMm < bgMin - cfg.BgMarginMm ? 1 : 0);

                PolarToSensorCartesian(node.AngleDeg, node.DistanceMm, out float sx, out float sy);
                WallCalibration.ProjectSensorToWall(in cal, sx, sy, out float localX, out float localY, out float u, out float v);
                byte inRoi = (byte)(u >= 0f && u <= 1f && v >= 0f && v <= 1f ? 1 : 0);

                if (d.RevPointCount < LidarDetectorState.MaxScanPoints)
                {
                    d.RevPoints[d.RevPointCount++] = new ProjectedScanPoint
                    {
                        SxMm = sx,
                        SyMm = sy,
                        LocalXMm = localX,
                        LocalYMm = localY,
                        U = u,
                        V = v,
                        DistanceMm = node.DistanceMm,
                        Quality = node.Quality,
                        IsForeground = isFg,
                        InRoi = inRoi,
                    };
                }
                // On overflow (> MaxScanPoints), drop extra points cleanly until next real IsStartOfScan
            }

            if (consumed == 0)
            {
                break;
            }
        }

        return hitsWritten;
    }

    private static int FinalizeRevolution(
        LidarDetectorState d,
        in LidarDetectorConfig cfg,
        Span<WallHitInput> outHits,
        ref bool bgCaptureJustFinished,
        ref bool alignPointJustLocked,
        long timestampMs)
    {
        int n = d.RevPointCount;
        d.LastRevolutionPointCount = n;
        d.RevolutionsCompleted++;

        int roiCount = 0;
        for (int i = 0; i < n; i++)
        {
            if (d.RevPoints[i].InRoi != 0)
            {
                roiCount++;
            }
        }

        d.LastRoiPointCount = roiCount;

        // Snapshot revolution for Debug & Crosshairs overlay (uniform decimation when n > MaxDebugPoints)
        if (n <= LidarDetectorState.MaxDebugPoints)
        {
            Array.Copy(d.RevPoints, d.DebugPoints, n);
            d.DebugPointCount = n;
        }
        else
        {
            for (int i = 0; i < LidarDetectorState.MaxDebugPoints; i++)
            {
                int srcIdx = (int)((long)i * n / LidarDetectorState.MaxDebugPoints);
                d.DebugPoints[i] = d.RevPoints[srcIdx];
            }

            d.DebugPointCount = LidarDetectorState.MaxDebugPoints;
        }

        if (d.BgCapturing != 0)
        {
            d.BgCaptureRevsDone++;
            if (d.BgCaptureRevsDone >= d.BgCaptureTargetRevs)
            {
                for (int b = 0; b < LidarDetectorState.AngleBins; b++)
                {
                    // Require >= 2 hits across capture revolutions to reject single-ray dust spikes
                    d.BgMinDistMm[b] = d.BgCaptureHitCount[b] >= 2
                        ? d.BgCaptureAccumMinMm[b]
                        : LidarDetectorState.DefaultBgDistanceMm;
                }

                d.BgCapturing = 0;
                d.BgCaptured = 1;
                bgCaptureJustFinished = true;
            }

            d.RevPointCount = 0;
            d.LastForegroundCount = 0;
            d.LastClusterCount = 0;
            return 0;
        }

        // Raw UNCLIPPED foreground target sampling for 2-Point Alignment Wizard
        if (d.AlignCaptureActive != 0)
        {
            ProcessUnclippedAlignRevolution(d, in cfg, n, ref alignPointJustLocked);
            d.RevPointCount = 0;
            return 0;
        }

        int fgCount = 0;
        for (int i = 0; i < n; i++)
        {
            d.ClusterLabels[i] = -1;
            if (d.RevPoints[i].InRoi != 0 && d.RevPoints[i].IsForeground != 0)
            {
                fgCount++;
            }
        }

        d.LastForegroundCount = fgCount;
        bool allowFarSingleRay = d.BgCaptured != 0 && cfg.FarSingleRayDistanceMm > 0f && cfg.FarSingleRayMinQuality > 0;
        int minNeededFg = allowFarSingleRay ? 1 : cfg.MinClusterPoints;
        if (fgCount < minNeededFg)
        {
            d.LastClusterCount = 0;
            d.RevPointCount = 0;
            return 0;
        }

        float maxGapSq = cfg.MaxPointGapMm * cfg.MaxPointGapMm;
        int clusterCount = 0;
        int hitsWritten = 0;

        for (int seed = 0; seed < n; seed++)
        {
            ref readonly ProjectedScanPoint spSeed = ref d.RevPoints[seed];
            if (spSeed.InRoi == 0 || spSeed.IsForeground == 0 || d.ClusterLabels[seed] >= 0)
            {
                continue;
            }

            int cid = clusterCount++;
            d.ClusterLabels[seed] = cid;
            int qHead = 0;
            int qTail = 0;
            d.ClusterQueue[qTail++] = seed;

            int ptCount = 0;
            float sumX = 0f;
            float sumY = 0f;
            float sumU = 0f;
            float sumV = 0f;
            float minX = spSeed.LocalXMm;
            float maxX = spSeed.LocalXMm;
            float minY = spSeed.LocalYMm;
            float maxY = spSeed.LocalYMm;

            while (qHead < qTail)
            {
                int curIdx = d.ClusterQueue[qHead++];
                ref readonly ProjectedScanPoint cur = ref d.RevPoints[curIdx];
                ptCount++;
                sumX += cur.LocalXMm;
                sumY += cur.LocalYMm;
                sumU += cur.U;
                sumV += cur.V;
                if (cur.LocalXMm < minX) { minX = cur.LocalXMm; }
                if (cur.LocalXMm > maxX) { maxX = cur.LocalXMm; }
                if (cur.LocalYMm < minY) { minY = cur.LocalYMm; }
                if (cur.LocalYMm > maxY) { maxY = cur.LocalYMm; }

                for (int j = 0; j < n; j++)
                {
                    if (d.ClusterLabels[j] >= 0)
                    {
                        continue;
                    }

                    ref readonly ProjectedScanPoint cand = ref d.RevPoints[j];
                    if (cand.InRoi == 0 || cand.IsForeground == 0)
                    {
                        continue;
                    }

                    float dx = cand.LocalXMm - cur.LocalXMm;
                    float dy = cand.LocalYMm - cur.LocalYMm;
                    if (dx * dx + dy * dy <= maxGapSq)
                    {
                        d.ClusterLabels[j] = cid;
                        if (qTail < LidarDetectorState.MaxScanPoints)
                        {
                            d.ClusterQueue[qTail++] = j;
                        }
                    }
                }
            }

            float spanX = maxX - minX;
            float spanY = maxY - minY;
            float diamMm = MathF.Sqrt(spanX * spanX + spanY * spanY);

            bool acceptedCluster =
                (ptCount >= cfg.MinClusterPoints &&
                 diamMm >= cfg.MinBlobDiameterMm &&
                 diamMm <= cfg.MaxBlobDiameterMm)
                ||
                (allowFarSingleRay &&
                 ptCount == 1 &&
                 spSeed.DistanceMm > cfg.FarSingleRayDistanceMm &&
                 spSeed.Quality >= cfg.FarSingleRayMinQuality);

            // Check output capacity BEFORE updating debounce so saturated batches never poison suppression!
            if (acceptedCluster && hitsWritten < outHits.Length)
            {
                float inv = 1f / ptCount;
                float meanX = sumX * inv;
                float meanY = sumY * inv;
                float meanU = sumU * inv;
                float meanV = sumV * inv;

                if (TryAcceptDebouncedHit(d, meanX, meanY, cfg.DebounceRadiusMm))
                {
                    outHits[hitsWritten++] = new WallHitInput
                    {
                        U = Math.Clamp(meanU, 0f, 1f),
                        V = Math.Clamp(meanV, 0f, 1f),
                        Source = WallHitSource.Lidar,
                        TimestampMs = timestampMs,
                    };
                }
            }
        }

        d.LastClusterCount = clusterCount;
        d.RevPointCount = 0;
        return hitsWritten;
    }

    private static void ProcessUnclippedAlignRevolution(
        LidarDetectorState d,
        in LidarDetectorConfig cfg,
        int n,
        ref bool alignPointJustLocked)
    {
        if (d.AlignRequireBg != 0 && d.BgCaptured == 0)
        {
            d.LastForegroundCount = 0;
            d.LastClusterCount = 0;
            d.AlignSteadyRevs = 0;
            d.AlignSumSxMm = 0f;
            d.AlignSumSyMm = 0f;
            d.AlignHasLiveCandidate = 0;
            d.AlignPointLocked = 0;
            return;
        }

        int fgCount = 0;
        for (int i = 0; i < n; i++)
        {
            d.ClusterLabels[i] = -1;
            if (d.RevPoints[i].IsForeground != 0)
            {
                fgCount++;
            }
        }

        d.LastForegroundCount = fgCount;
        if (fgCount < cfg.MinClusterPoints)
        {
            d.LastClusterCount = 0;
            d.AlignSteadyRevs = 0;
            d.AlignSumSxMm = 0f;
            d.AlignSumSyMm = 0f;
            d.AlignHasLiveCandidate = 0;
            return;
        }

        float maxGapSq = cfg.MaxPointGapMm * cfg.MaxPointGapMm;
        float driftLimitSq = LidarDetectorState.AlignSteadyMaxDriftMm * LidarDetectorState.AlignSteadyMaxDriftMm;
        float maxAlignDiamMm = MathF.Min(cfg.MaxBlobDiameterMm, LidarDetectorState.AlignMaxBlobDiameterMm);
        float excludeRadSq = d.AlignExcludeRadiusMm > 0f ? d.AlignExcludeRadiusMm * d.AlignExcludeRadiusMm : 0f;

        int clusterCount = 0;
        bool hasBest = false;
        float bestSx = 0f;
        float bestSy = 0f;
        bool bestNearAnchor = false;
        float bestAnchorDistSq = float.MaxValue;
        float bestDiamErr = float.MaxValue;
        int bestPtCount = -1;

        for (int seed = 0; seed < n; seed++)
        {
            ref readonly ProjectedScanPoint spSeed = ref d.RevPoints[seed];
            if (spSeed.IsForeground == 0 || d.ClusterLabels[seed] >= 0)
            {
                continue;
            }

            int cid = clusterCount++;
            d.ClusterLabels[seed] = cid;
            int qHead = 0;
            int qTail = 0;
            d.ClusterQueue[qTail++] = seed;

            int ptCount = 0;
            float sumSx = 0f;
            float sumSy = 0f;
            float minSx = spSeed.SxMm;
            float maxSx = spSeed.SxMm;
            float minSy = spSeed.SyMm;
            float maxSy = spSeed.SyMm;

            while (qHead < qTail)
            {
                int curIdx = d.ClusterQueue[qHead++];
                ref readonly ProjectedScanPoint cur = ref d.RevPoints[curIdx];
                ptCount++;
                sumSx += cur.SxMm;
                sumSy += cur.SyMm;
                if (cur.SxMm < minSx) { minSx = cur.SxMm; }
                if (cur.SxMm > maxSx) { maxSx = cur.SxMm; }
                if (cur.SyMm < minSy) { minSy = cur.SyMm; }
                if (cur.SyMm > maxSy) { maxSy = cur.SyMm; }

                for (int j = 0; j < n; j++)
                {
                    if (d.ClusterLabels[j] >= 0)
                    {
                        continue;
                    }

                    ref readonly ProjectedScanPoint cand = ref d.RevPoints[j];
                    if (cand.IsForeground == 0)
                    {
                        continue;
                    }

                    float dx = cand.SxMm - cur.SxMm;
                    float dy = cand.SyMm - cur.SyMm;
                    if (dx * dx + dy * dy <= maxGapSq)
                    {
                        d.ClusterLabels[j] = cid;
                        if (qTail < LidarDetectorState.MaxScanPoints)
                        {
                            d.ClusterQueue[qTail++] = j;
                        }
                    }
                }
            }

            float spanX = maxSx - minSx;
            float spanY = maxSy - minSy;
            float diamMm = MathF.Sqrt(spanX * spanX + spanY * spanY);

            if (ptCount < cfg.MinClusterPoints ||
                diamMm < cfg.MinBlobDiameterMm ||
                diamMm > maxAlignDiamMm)
            {
                continue;
            }

            float inv = 1f / ptCount;
            float meanSx = sumSx * inv;
            float meanSy = sumSy * inv;

            if (excludeRadSq > 0f)
            {
                float exDx = meanSx - d.AlignExcludeSxMm;
                float exDy = meanSy - d.AlignExcludeSyMm;
                if (exDx * exDx + exDy * exDy < excludeRadSq)
                {
                    continue;
                }
            }

            float diamErr = MathF.Abs(diamMm - LidarDetectorState.AlignIdealBallDiameterMm);
            bool nearAnchor = false;
            float anchorDistSq = float.MaxValue;
            if (d.AlignSteadyRevs > 0)
            {
                float adx = meanSx - d.AlignAnchorSxMm;
                float ady = meanSy - d.AlignAnchorSyMm;
                float distSq = adx * adx + ady * ady;
                if (distSq <= driftLimitSq)
                {
                    nearAnchor = true;
                    anchorDistSq = distSq;
                }
            }

            bool better;
            if (!hasBest)
            {
                better = true;
            }
            else if (nearAnchor != bestNearAnchor)
            {
                better = nearAnchor;
            }
            else if (nearAnchor)
            {
                better = anchorDistSq < bestAnchorDistSq;
            }
            else if (MathF.Abs(diamErr - bestDiamErr) > 1e-3f)
            {
                better = diamErr < bestDiamErr;
            }
            else
            {
                better = ptCount > bestPtCount;
            }

            if (better)
            {
                hasBest = true;
                bestSx = meanSx;
                bestSy = meanSy;
                bestNearAnchor = nearAnchor;
                bestAnchorDistSq = anchorDistSq;
                bestDiamErr = diamErr;
                bestPtCount = ptCount;
            }
        }

        d.LastClusterCount = clusterCount;

        if (!hasBest)
        {
            d.AlignSteadyRevs = 0;
            d.AlignSumSxMm = 0f;
            d.AlignSumSyMm = 0f;
            d.AlignHasLiveCandidate = 0;
            return;
        }

        d.AlignHasLiveCandidate = 1;
        d.AlignLiveCandidateSxMm = bestSx;
        d.AlignLiveCandidateSyMm = bestSy;

        if (d.AlignSteadyRevs == 0)
        {
            d.AlignAnchorSxMm = bestSx;
            d.AlignAnchorSyMm = bestSy;
            d.AlignSumSxMm = bestSx;
            d.AlignSumSyMm = bestSy;
            d.AlignSteadyRevs = 1;
        }
        else
        {
            float dx = bestSx - d.AlignAnchorSxMm;
            float dy = bestSy - d.AlignAnchorSyMm;
            if (dx * dx + dy * dy <= driftLimitSq)
            {
                d.AlignSumSxMm += bestSx;
                d.AlignSumSyMm += bestSy;
                d.AlignSteadyRevs++;
            }
            else
            {
                d.AlignAnchorSxMm = bestSx;
                d.AlignAnchorSyMm = bestSy;
                d.AlignSumSxMm = bestSx;
                d.AlignSumSyMm = bestSy;
                d.AlignSteadyRevs = 1;
            }
        }

        if (d.AlignSteadyRevs >= LidarDetectorState.AlignSteadyTargetRevs)
        {
            float invRevs = 1f / d.AlignSteadyRevs;
            d.AlignLockedSxMm = d.AlignSumSxMm * invRevs;
            d.AlignLockedSyMm = d.AlignSumSyMm * invRevs;
            d.AlignPointLocked = 1;
            d.AlignCaptureActive = 0;
            alignPointJustLocked = true;
        }
    }

    private static bool TryAcceptDebouncedHit(LidarDetectorState d, float xMm, float yMm, float debounceRadiusMm)
    {
        if (debounceRadiusMm <= 0f || !float.IsFinite(debounceRadiusMm))
        {
            return true;
        }

        float radSq = debounceRadiusMm * debounceRadiusMm;
        int freeSlot = -1;
        int oldestSlot = 0;
        float oldestAge = -1f;

        for (int i = 0; i < LidarDetectorState.MaxRecentHits; i++)
        {
            if (d.RecentHits[i].Active == 0)
            {
                if (freeSlot < 0)
                {
                    freeSlot = i;
                }

                continue;
            }

            float dx = xMm - d.RecentHits[i].XMm;
            float dy = yMm - d.RecentHits[i].YMm;
            if (dx * dx + dy * dy <= radSq)
            {
                // Refresh cooldown so bounce echoes and resting hands never double-fire
                d.RecentHits[i].AgeSec = 0f;
                return false;
            }

            if (d.RecentHits[i].AgeSec > oldestAge)
            {
                oldestAge = d.RecentHits[i].AgeSec;
                oldestSlot = i;
            }
        }

        int dst = freeSlot >= 0 ? freeSlot : oldestSlot;
        d.RecentHits[dst] = new RecentHitSlot
        {
            XMm = xMm,
            YMm = yMm,
            AgeSec = 0f,
            Active = 1,
        };
        return true;
    }
}
