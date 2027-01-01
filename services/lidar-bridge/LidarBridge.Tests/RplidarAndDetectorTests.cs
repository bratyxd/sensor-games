using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace LidarBridge.Tests;

public sealed class RplidarAndDetectorTests
{
    private static void SensorCartesianToPolar(float sx, float sy, out float angleDeg, out float distMm)
    {
        distMm = MathF.Sqrt(sx * sx + sy * sy);
        float deg = MathF.Atan2(sx, sy) * (180f / MathF.PI);
        while (deg < 0f)
        {
            deg += 360f;
        }

        while (deg >= 360f)
        {
            deg -= 360f;
        }

        angleDeg = deg;
    }

    private static void AppendEncodedNode(List<byte> stream, float angleDeg, float distMm, byte quality, bool startOfScan)
    {
        Span<byte> buf = stackalloc byte[5];
        RplidarProtocol.EncodeNode(angleDeg, distMm, quality, startOfScan, buf);
        for (int i = 0; i < 5; i++)
        {
            stream.Add(buf[i]);
        }
    }

    private static void AppendBlobAtNormalizedWall(
        List<byte> stream,
        in WallCalibration cal,
        float u,
        float v,
        byte quality,
        bool firstIsStartOfScan,
        float halfSpanMm = 25f)
    {
        WallCalibration.UnprojectWallToSensor(in cal, u, v, out float cx, out float cy);
        ReadOnlySpan<float> offsets = stackalloc float[] { -halfSpanMm, 0f, halfSpanMm };
        for (int i = 0; i < offsets.Length; i++)
        {
            float sx = cx + offsets[i] * cal.RightX;
            float sy = cy + offsets[i] * cal.RightY;
            SensorCartesianToPolar(sx, sy, out float ang, out float dist);
            AppendEncodedNode(stream, ang, dist, quality, startOfScan: firstIsStartOfScan && i == 0);
        }
    }

    [Fact]
    public void RplidarProtocol_CommandsDescriptorsAndAutoResync_MatchSpec()
    {
        Span<byte> buf = stackalloc byte[8];
        Assert.Equal(2, RplidarProtocol.WriteStop(buf));
        Assert.Equal(new byte[] { 0xA5, 0x25 }, buf.Slice(0, 2).ToArray());

        Assert.Equal(2, RplidarProtocol.WriteReset(buf));
        Assert.Equal((byte)0x40, buf[1]);

        Assert.Equal(2, RplidarProtocol.WriteGetInfo(buf));
        Assert.Equal((byte)0x50, buf[1]);

        Assert.Equal(2, RplidarProtocol.WriteGetHealth(buf));
        Assert.Equal((byte)0x52, buf[1]);

        Assert.Equal(2, RplidarProtocol.WriteScan(buf));
        Assert.Equal((byte)0x20, buf[1]);

        Assert.Equal(6, RplidarProtocol.BuildSetMotorPwm(660, buf));
        Assert.Equal(new byte[] { 0xA5, 0xF0, 0x02, 0x94, 0x02, 0xC1 }, buf.Slice(0, 6).ToArray());

        Assert.Equal(6, RplidarProtocol.BuildSetMotorPwm(0, buf));
        Assert.Equal(new byte[] { 0xA5, 0xF0, 0x02, 0x00, 0x00, 0x57 }, buf.Slice(0, 6).ToArray());

        ReadOnlySpan<byte> infoDesc = stackalloc byte[] { 0xA5, 0x5A, 0x14, 0x00, 0x00, 0x00, 0x04 };
        Assert.True(RplidarProtocol.TryParseDescriptor(infoDesc, out RplidarDescriptor dInfo) && RplidarProtocol.IsGetInfoDescriptor(in dInfo));

        ReadOnlySpan<byte> healthDesc = stackalloc byte[] { 0xA5, 0x5A, 0x03, 0x00, 0x00, 0x00, 0x06 };
        Assert.True(RplidarProtocol.TryParseDescriptor(healthDesc, out RplidarDescriptor dHealth) && RplidarProtocol.IsGetHealthDescriptor(in dHealth));

        ReadOnlySpan<byte> scanDesc = stackalloc byte[] { 0xA5, 0x5A, 0x05, 0x00, 0x00, 0x40, 0x81 };
        Assert.True(RplidarProtocol.TryParseDescriptor(scanDesc, out RplidarDescriptor dScan) && RplidarProtocol.IsScanDescriptor(in dScan));

        // Encode/decode round-trip + misaligned angle >= 360.5 deg Buf[1..4] resync recovery
        Span<byte> valid1 = stackalloc byte[5];
        Span<byte> valid2 = stackalloc byte[5];
        RplidarProtocol.EncodeNode(91.5f, 1500.25f, 50, startOfScan: true, valid1);
        RplidarProtocol.EncodeNode(180.0f, 2250.5f, 40, startOfScan: false, valid2);

        byte[][] prefixes =
        {
            new byte[] { 0x02 },
            new byte[] { 0x02, 0xFF },
            new byte[] { 0x02, 0xFF, 0xFF },
            new byte[] { 0x02, 0xFF, 0xFF, 0x00 },
        };

        Span<RplidarNode> decoded = stackalloc RplidarNode[8];
        foreach (byte[] pref in prefixes)
        {
            byte[] stream = new byte[pref.Length + 10];
            pref.CopyTo(stream, 0);
            valid1.CopyTo(stream.AsSpan(pref.Length, 5));
            valid2.CopyTo(stream.AsSpan(pref.Length + 5, 5));

            RplidarNodeParser parser = default;
            int n = RplidarProtocol.FeedScanBytes(ref parser, stream, decoded);
            Assert.Equal(2, n);
            Assert.True(parser.ResyncCount >= 1);
            Assert.Equal(91.5f, decoded[0].AngleDeg, precision: 2);
            Assert.Equal(1500.25f, decoded[0].DistanceMm, precision: 2);
            Assert.Equal(180.0f, decoded[1].AngleDeg, precision: 2);
        }
    }

    [Fact]
    public void LidarSerialReader_PortPrioritySorting_PrefersSilabserThenUsbThenOtherThenBluetoothLast()
    {
        string[] rawPorts = { "COM12", "COM3", "COM10", "COM7", "COM5", "COM4", "COM3" };
        var serialComm = new List<(string Port, string DeviceName)>
        {
            ("COM12", @"\Device\BthModem0"),
            ("COM4", @"\Device\BthSerial1"),
            ("COM7", @"\Device\VCP0"),
            ("COM10", @"\Device\Silabser0"),
            ("COM5", @"\Device\USBSER000"),
            ("COM3", @"\Device\Serial0"),
        };

        List<string> sorted = LidarSerialReader.SortPorts(rawPorts, serialComm);

        // Expected order:
        // Prio 0 (Silabser): COM10
        // Prio 1 (VCP/USB, natural COM order): COM5, COM7
        // Prio 2 (other): COM3
        // Prio 3 (BthModem/Bth, natural COM order): COM4, COM12
        Assert.Equal(new[] { "COM10", "COM5", "COM7", "COM3", "COM4", "COM12" }, sorted);
    }

    [Fact]
    public async Task LidarSerialReader_EpochGuard_RingOverflow_AndConcurrentStartStop()
    {
        using var reader = new LidarSerialReader();
        long initialEpoch = reader.GetSessionEpochForTest();

        // Ring overflow flushes stale bytes and flags sessionReset
        byte[] stale = new byte[16000];
        Array.Fill(stale, (byte)0x55);
        reader.PushRingBytesForTest(stale);

        byte[] fresh = new byte[500];
        for (int i = 0; i < fresh.Length; i++)
        {
            fresh[i] = (byte)(i & 0xFF);
        }

        reader.PushRingBytesForTest(fresh);
        byte[] drained = new byte[1024];
        int count = reader.DrainRawBytes(drained, out bool reset);
        Assert.True(reset);
        Assert.Equal(fresh.Length, count);
        Assert.Equal(fresh, drained.AsSpan(0, count).ToArray());

        // Stale epoch cannot mutate ring or status after Stop
        reader.Start("COM254");
        long epoch1 = reader.GetSessionEpochForTest();
        reader.Stop();
        Assert.True(reader.GetSessionEpochForTest() > epoch1);

        reader.SimulateStaleSessionWriteForTest(epoch1, new byte[] { 1, 2, 3, 4 }, LidarConnStatus.Streaming, "COM99");
        Assert.Equal(0, reader.DrainRawBytes(drained, out _));
        reader.CopyStatusSnapshot(out LidarConnStatus status, out _, out string? resolvedPort, out int baud, out _, out _);
        Assert.Equal(LidarConnStatus.Disconnected, status);
        Assert.Null(resolvedPort);
        Assert.Equal(0, baud);

        // Concurrent Start/Stop stress
        var tasks = new Task[4];
        for (int w = 0; w < tasks.Length; w++)
        {
            int workerId = w;
            tasks[w] = Task.Run(() =>
            {
                for (int iter = 0; iter < 12; iter++)
                {
                    if (((workerId + iter) & 1) == 0)
                    {
                        reader.Start("COM254");
                        reader.RequestReconnect("COM254");
                    }
                    else
                    {
                        reader.Stop();
                    }

                    Thread.Yield();
                }
            });
        }

        await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(15));
        reader.Stop();
        Assert.False(reader.IsRunning);
        Assert.True(reader.GetSessionEpochForTest() > initialEpoch);
    }

    [Fact]
    public void WallHitDetector_720BinBgCapture_Clustering_SeamWrap_FarSingleRay_MultiBallDebounce_AndZeroGc()
    {
        var det = new LidarDetectorState();
        WallCalibration cal = WallCalibration.Default();
        LidarDetectorConfig cfg = LidarDetectorConfig.Default();
        Span<WallHitInput> hits = stackalloc WallHitInput[16];
        Span<byte> revBytes = stackalloc byte[256];

        // 1. 20-rev BG capture with a single-hit dust spike at 165 deg (must be ignored by >=2 hits/bin)
        WallHitDetector.BeginBackgroundCapture(det, targetRevolutions: 20);
        bool bgFinished = false;
        for (int r = 0; r < 21; r++)
        {
            int pos = 0;
            RplidarProtocol.EncodeNode(170.0f, 1400f, 40, startOfScan: true, revBytes.Slice(pos, 5));
            pos += 5;
            RplidarProtocol.EncodeNode(171.0f, 1400f, 40, startOfScan: false, revBytes.Slice(pos, 5));
            pos += 5;
            RplidarProtocol.EncodeNode(180.0f, 2000f, 40, startOfScan: false, revBytes.Slice(pos, 5));
            pos += 5;
            if (r == 0)
            {
                RplidarProtocol.EncodeNode(165.0f, 900f, 40, startOfScan: false, revBytes.Slice(pos, 5));
                pos += 5;
            }

            int hc = WallHitDetector.FeedRawBytes(det, revBytes.Slice(0, pos), in cal, in cfg, hits, out bool finished);
            Assert.Equal(0, hc);
            if (finished)
            {
                bgFinished = true;
            }
        }

        Assert.True(bgFinished);
        Assert.Equal((byte)1, det.BgCaptured);
        Assert.Equal((byte)0, det.BgCapturing);
        Assert.InRange(det.BgMinDistMm[340], 1399f, 1401f); // 170 deg
        Assert.Equal(LidarDetectorState.DefaultBgDistanceMm, det.BgMinDistMm[330]); // 165 deg single-hit dust ignored

        // Static background within 80mm margin produces 0 hits
        {
            int pos = 0;
            RplidarProtocol.EncodeNode(170.0f, 1380f, 40, startOfScan: true, revBytes.Slice(pos, 5));
            pos += 5;
            RplidarProtocol.EncodeNode(171.0f, 1385f, 40, startOfScan: false, revBytes.Slice(pos, 5));
            pos += 5;
            RplidarProtocol.EncodeNode(10.0f, 3000f, 40, startOfScan: true, revBytes.Slice(pos, 5));
            pos += 5;
            Assert.Equal(0, WallHitDetector.FeedRawBytes(det, revBytes.Slice(0, pos), in cal, in cfg, hits, out _));
        }

        // 2. Simultaneous multi-ball detection + debounce refresh + cooldown expiry + saturated outHits guard
        var twoBall = new List<byte>(128);
        AppendBlobAtNormalizedWall(twoBall, in cal, 0.25f, 0.50f, quality: 45, firstIsStartOfScan: true);
        AppendBlobAtNormalizedWall(twoBall, in cal, 0.75f, 0.50f, quality: 45, firstIsStartOfScan: false);
        AppendEncodedNode(twoBall, 10f, 4000f, 1, startOfScan: true);

        // Saturated outHits (len=1) must NOT poison debounce for the 2nd cluster!
        Span<WallHitInput> cap1 = stackalloc WallHitInput[1];
        Assert.Equal(1, WallHitDetector.FeedRawBytes(det, twoBall.ToArray(), in cal, in cfg, cap1, out _));
        Assert.InRange(cap1[0].U, 0.20f, 0.30f);

        // Immediate retry with full capacity emits ONLY the 2nd cluster (1st is debounced, 2nd was NOT poisoned)
        int secondPass = WallHitDetector.FeedRawBytes(det, twoBall.ToArray(), in cal, in cfg, hits, out _);
        Assert.Equal(1, secondPass);
        Assert.InRange(hits[0].U, 0.70f, 0.80f);

        // Resting object refreshes debounce timer and stays suppressed
        WallHitDetector.StepDebounce(det, 0.15f, cfg.DebounceCooldownSec);
        Assert.Equal(0, WallHitDetector.FeedRawBytes(det, twoBall.ToArray(), in cal, in cfg, hits, out _));
        WallHitDetector.StepDebounce(det, 0.20f, cfg.DebounceCooldownSec);
        Assert.Equal(0, WallHitDetector.FeedRawBytes(det, twoBall.ToArray(), in cal, in cfg, hits, out _));

        // After full cooldown expires, both balls fire cleanly
        WallHitDetector.StepDebounce(det, 0.35f, cfg.DebounceCooldownSec);
        Assert.Equal(2, WallHitDetector.FeedRawBytes(det, twoBall.ToArray(), in cal, in cfg, hits, out _));

        // 3. 359 deg -> 0 deg seam wrap merges into 1 cluster
        WallHitDetector.ResetAll(det);
        WallCalibration seamCal = new WallCalibration
        {
            MountSide = WallCalibration.MountTop,
            CenterXMm = 0f,
            CenterYMm = 1050f,
            RightX = 1f,
            RightY = 0f,
            DownX = 0f,
            DownY = 1f,
            WallWidthMm = 3000f,
            WallHeightMm = 2000f,
        };
        {
            int pos = 0;
            RplidarProtocol.EncodeNode(358.5f, 1050f, 45, startOfScan: true, revBytes.Slice(pos, 5));
            pos += 5;
            RplidarProtocol.EncodeNode(0.0f, 1048f, 45, startOfScan: false, revBytes.Slice(pos, 5));
            pos += 5;
            RplidarProtocol.EncodeNode(1.5f, 1050f, 45, startOfScan: false, revBytes.Slice(pos, 5));
            pos += 5;
            RplidarProtocol.EncodeNode(120.0f, 5000f, 40, startOfScan: true, revBytes.Slice(pos, 5));
            pos += 5;
            int seamHits = WallHitDetector.FeedRawBytes(det, revBytes.Slice(0, pos), in seamCal, in cfg, hits, out _);
            Assert.Equal(1, seamHits);
            Assert.InRange(hits[0].U, 0.46f, 0.54f);
        }

        // 4. Zero GC on detector hot loop
        byte[] payload = twoBall.ToArray();
        WallHitDetector.ResetAll(det);
        WallHitDetector.StepDebounce(det, 0.5f, cfg.DebounceCooldownSec);
        WallHitDetector.FeedRawBytes(det, payload, in cal, in cfg, hits, out _);

        long gcBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 60; i++)
        {
            WallHitDetector.StepDebounce(det, 1f / 60f, cfg.DebounceCooldownSec);
            WallHitDetector.FeedRawBytes(det, payload, in cal, in cfg, hits, out _);
        }

        long gcAfter = GC.GetAllocatedBytesForCurrentThread();
        Assert.Equal(0L, gcAfter - gcBefore);
    }

    [Fact]
    public void WallHitDetector_UnclippedSteadyAlignmentSampler_Locks10Revs_RespectsExclusionAndRequireBg()
    {
        var det = new LidarDetectorState();
        WallCalibration oldCal = WallCalibration.Default();
        LidarDetectorConfig cfg = LidarDetectorConfig.Default();
        Span<WallHitInput> hits = stackalloc WallHitInput[16];
        Span<byte> rev = stackalloc byte[256];

        // 1. requireBg = true blocks lock when BgCaptured == 0
        WallHitDetector.BeginAlignPointCapture(det, requireBg: true);
        for (int r = 0; r < 12; r++)
        {
            int pos = 0;
            RplidarProtocol.EncodeNode(43.5f, 1800f, 45, startOfScan: true, rev.Slice(pos, 5));
            pos += 5;
            RplidarProtocol.EncodeNode(45.0f, 1795f, 48, startOfScan: false, rev.Slice(pos, 5));
            pos += 5;
            RplidarProtocol.EncodeNode(46.5f, 1800f, 45, startOfScan: false, rev.Slice(pos, 5));
            pos += 5;
            WallHitDetector.FeedRawBytes(det, rev.Slice(0, pos), in oldCal, in cfg, hits, out _, out bool locked);
            Assert.False(locked);
        }

        Assert.Equal(0, det.AlignSteadyRevs);
        Assert.Equal((byte)0, det.AlignPointLocked);

        // 2. With BgCaptured == 1, unclipped cluster outside old ROI locks after 10 steady revs
        det.BgCaptured = 1;
        WallHitDetector.BeginAlignPointCapture(det, requireBg: true);
        bool lockedPt1 = false;
        for (int r = 0; r < 11; r++)
        {
            int pos = 0;
            float jitter = (r % 2 == 0) ? 4f : -4f;
            RplidarProtocol.EncodeNode(43.5f, 1800f + jitter, 45, startOfScan: true, rev.Slice(pos, 5));
            pos += 5;
            RplidarProtocol.EncodeNode(45.0f, 1795f + jitter, 48, startOfScan: false, rev.Slice(pos, 5));
            pos += 5;
            RplidarProtocol.EncodeNode(46.5f, 1800f + jitter, 45, startOfScan: false, rev.Slice(pos, 5));
            pos += 5;
            int hc = WallHitDetector.FeedRawBytes(det, rev.Slice(0, pos), in oldCal, in cfg, hits, out _, out bool justLocked);
            Assert.Equal(0, hc);
            if (justLocked)
            {
                lockedPt1 = true;
            }
        }

        Assert.True(lockedPt1);
        Assert.Equal((byte)1, det.AlignPointLocked);
        WallHitDetector.PolarToSensorCartesian(45f, 1798f, out float pt1Sx, out float pt1Sy);
        Assert.InRange(det.AlignLockedSxMm, pt1Sx - 35f, pt1Sx + 35f);
        Assert.InRange(det.AlignLockedSyMm, pt1Sy - 35f, pt1Sy + 35f);

        // 3. 250mm exclusion zone around Pt1 skips lingering object at 45 deg and locks Pt2 at 120 deg
        WallHitDetector.BeginAlignPointCapture(det, det.AlignLockedSxMm, det.AlignLockedSyMm, 250f, requireBg: true);
        bool lockedPt2 = false;
        for (int r = 0; r < 11; r++)
        {
            int pos = 0;
            RplidarProtocol.EncodeNode(43.5f, 1800f, 45, startOfScan: true, rev.Slice(pos, 5));
            pos += 5;
            RplidarProtocol.EncodeNode(45.0f, 1795f, 48, startOfScan: false, rev.Slice(pos, 5));
            pos += 5;
            RplidarProtocol.EncodeNode(46.5f, 1800f, 45, startOfScan: false, rev.Slice(pos, 5));
            pos += 5;
            RplidarProtocol.EncodeNode(118.5f, 1800f, 45, startOfScan: false, rev.Slice(pos, 5));
            pos += 5;
            RplidarProtocol.EncodeNode(120.0f, 1795f, 48, startOfScan: false, rev.Slice(pos, 5));
            pos += 5;
            RplidarProtocol.EncodeNode(121.5f, 1800f, 45, startOfScan: false, rev.Slice(pos, 5));
            pos += 5;
            WallHitDetector.FeedRawBytes(det, rev.Slice(0, pos), in oldCal, in cfg, hits, out _, out bool justLocked);
            if (justLocked)
            {
                lockedPt2 = true;
            }
        }

        Assert.True(lockedPt2);
        WallHitDetector.PolarToSensorCartesian(120f, 1798f, out float pt2Sx, out float pt2Sy);
        Assert.InRange(det.AlignLockedSxMm, pt2Sx - 35f, pt2Sx + 35f);
        Assert.InRange(det.AlignLockedSyMm, pt2Sy - 35f, pt2Sy + 35f);
    }
}
