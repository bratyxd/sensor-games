using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using BringEngine.Core.Memory;
using SensorGame.Sdk.Wall;
using Xunit;

namespace SensorHub.Tests;

[Collection("NativeMemory")]
public sealed class SdkWallAndProtocolTests : IDisposable
{
    private readonly string _tempRoot;

    public SdkWallAndProtocolTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "SensorHubTests_SdkWall_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            LidarSerialSystem.Stop();
            LidarSerialSystem.ClearRingBufferForTest(markParserReset: false);
        }
        catch
        {
        }

        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
        }
    }

    // =========================================================================
    // Helpers
    // =========================================================================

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

    private static unsafe void StartLidar(string port) => LidarSerialSystem.Start(port);

    // =========================================================================
    // SDK-1: LidarSerialSystem lifecycle concurrency & stale-epoch isolation
    // =========================================================================

    [Fact]
    public async Task LidarSerialSystem_ConcurrentRapidStartStopStress_ZeroObjectDisposedAndCleanRestart()
    {
        if (!LidarSerialSystem.IsSupportedPlatform)
        {
            return;
        }

        LidarSerialSystem.Stop();
        long initialEpoch = LidarSerialSystem.GetSessionEpochForTest();
        var errors = new List<Exception>();
        object errLock = new object();

        // Use a non-existent COM port name so Open() fails fast without probing real/BT hardware.
        const string nonExistentPort = "COM254";

        Task[] workers = new Task[4];
        for (int w = 0; w < workers.Length; w++)
        {
            int workerId = w;
            workers[w] = Task.Run(() =>
            {
                try
                {
                    for (int iter = 0; iter < 15; iter++)
                    {
                        if (((workerId + iter) & 1) == 0)
                        {
                            StartLidar(nonExistentPort);
                            LidarSerialSystem.RequestReconnect(nonExistentPort);
                        }
                        else
                        {
                            LidarSerialSystem.Stop();
                        }

                        if ((iter & 3) == 0)
                        {
                            Thread.Yield();
                        }
                    }
                }
                catch (Exception ex)
                {
                    lock (errLock)
                    {
                        errors.Add(ex);
                    }
                }
            });
        }

        await Task.WhenAll(workers).WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Empty(errors);

        // Clean stop -> verify stopped state and clean restartability.
        LidarSerialSystem.Stop();
        Assert.False(LidarSerialSystem.IsRunning);

        long afterStressEpoch = LidarSerialSystem.GetSessionEpochForTest();
        Assert.True(afterStressEpoch > initialEpoch);

        StartLidar(nonExistentPort);
        Assert.True(LidarSerialSystem.IsRunning);
        long restartedEpoch = LidarSerialSystem.GetSessionEpochForTest();
        Assert.True(restartedEpoch > afterStressEpoch);

        LidarSerialSystem.Stop();
        Assert.False(LidarSerialSystem.IsRunning);
        Assert.True(LidarSerialSystem.GetSessionEpochForTest() > restartedEpoch);

        LidarSerialSystem.CopyStatusSnapshot(out LidarConnStatus status, out FixedString64 activePort, out _, out _);
        Assert.Equal(LidarConnStatus.Disconnected, status);
        Assert.Equal(0, activePort.Length);
    }

    [Fact]
    public unsafe void LidarSerialSystem_StaleEpochSession_CannotMutateRingOrStatus()
    {
        if (!LidarSerialSystem.IsSupportedPlatform)
        {
            return;
        }

        LidarSerialSystem.Stop();
        LidarSerialSystem.ClearRingBufferForTest(markParserReset: false);

        LidarSerialSystem.Start("COM254");
        long epoch1 = LidarSerialSystem.GetSessionEpochForTest();
        LidarSerialSystem.Stop();

        long stoppedEpoch = LidarSerialSystem.GetSessionEpochForTest();
        Assert.True(stoppedEpoch > epoch1);

        // Simulate a zombie worker from epoch1 waking up after Stop() timed out on a stalled Open().
        byte[] zombiePayload = { 0xAA, 0xBB, 0xCC, 0xDD, 0xEE };
        LidarSerialSystem.SimulateStaleSessionWriteForTest(epoch1, zombiePayload, LidarConnStatus.Streaming, "COM99");

        Span<byte> drained = stackalloc byte[32];
        int read = LidarSerialSystem.DrainRawBytes(drained, out bool reset);
        Assert.Equal(0, read);
        Assert.False(reset);

        LidarSerialSystem.CopyStatusSnapshot(out LidarConnStatus status, out FixedString64 activePort, out _, out _);
        Assert.Equal(LidarConnStatus.Disconnected, status);
        Assert.Equal(0, activePort.Length);
    }

    // =========================================================================
    // SDK-2: RplidarProtocol codec, misaligned angle >= 360.5f resync, ring overflow
    // =========================================================================

    [Fact]
    public void RplidarProtocol_CommandsMotorPwmAndDescriptors_MatchWireSpec()
    {
        Span<byte> buf = stackalloc byte[8];

        Assert.Equal(2, RplidarProtocol.WriteStop(buf));
        Assert.Equal((byte)0xA5, buf[0]);
        Assert.Equal((byte)0x25, buf[1]);

        Assert.Equal(2, RplidarProtocol.WriteReset(buf));
        Assert.Equal((byte)0x40, buf[1]);

        Assert.Equal(2, RplidarProtocol.WriteGetInfo(buf));
        Assert.Equal((byte)0x50, buf[1]);

        Assert.Equal(2, RplidarProtocol.WriteGetHealth(buf));
        Assert.Equal((byte)0x52, buf[1]);

        Assert.Equal(2, RplidarProtocol.WriteScan(buf));
        Assert.Equal((byte)0x20, buf[1]);

        // PWM = 660 (0x0294): [A5 F0 02 94 02 C1]
        Assert.Equal(6, RplidarProtocol.BuildSetMotorPwm(660, buf));
        Assert.Equal(new byte[] { 0xA5, 0xF0, 0x02, 0x94, 0x02, 0xC1 }, buf.Slice(0, 6).ToArray());

        // PWM = 0 (stop): [A5 F0 02 00 00 57]
        Assert.Equal(6, RplidarProtocol.BuildSetMotorPwm(0, buf));
        Assert.Equal(new byte[] { 0xA5, 0xF0, 0x02, 0x00, 0x00, 0x57 }, buf.Slice(0, 6).ToArray());

        // PWM > 1023 clamps to 1023 (0x03FF)
        Assert.Equal(6, RplidarProtocol.BuildSetMotorPwm(2000, buf));
        byte expectedClampedCsum = (byte)(0xA5 ^ 0xF0 ^ 0x02 ^ 0xFF ^ 0x03);
        Assert.Equal(new byte[] { 0xA5, 0xF0, 0x02, 0xFF, 0x03, expectedClampedCsum }, buf.Slice(0, 6).ToArray());

        // Descriptors
        ReadOnlySpan<byte> scanDescBytes = stackalloc byte[] { 0xA5, 0x5A, 0x05, 0x00, 0x00, 0x40, 0x81 };
        Assert.True(RplidarProtocol.TryParseDescriptor(scanDescBytes, out RplidarDescriptor scanDesc));
        Assert.True(RplidarProtocol.IsScanDescriptor(in scanDesc));
        Assert.False(RplidarProtocol.IsGetInfoDescriptor(in scanDesc));

        ReadOnlySpan<byte> infoDescBytes = stackalloc byte[] { 0xA5, 0x5A, 0x14, 0x00, 0x00, 0x00, 0x04 };
        Assert.True(RplidarProtocol.TryParseDescriptor(infoDescBytes, out RplidarDescriptor infoDesc));
        Assert.True(RplidarProtocol.IsGetInfoDescriptor(in infoDesc));

        ReadOnlySpan<byte> healthDescBytes = stackalloc byte[] { 0xA5, 0x5A, 0x03, 0x00, 0x00, 0x00, 0x06 };
        Assert.True(RplidarProtocol.TryParseDescriptor(healthDescBytes, out RplidarDescriptor healthDesc));
        Assert.True(RplidarProtocol.IsGetHealthDescriptor(in healthDesc));

        ReadOnlySpan<byte> badSync = stackalloc byte[] { 0x00, 0x5A, 0x05, 0x00, 0x00, 0x40, 0x81 };
        Assert.False(RplidarProtocol.TryParseDescriptor(badSync, out _));
    }

    [Fact]
    public void RplidarProtocol_FeedScanBytes_AngleOverflowMisalignment_ResyncsOnFirstValidNode()
    {
        // Construct a valid node whose byte0 has bit0=1 (startOfScan=true, so it also passes byte1 C==1)
        // and whose byte1 is 0xC1 (>= 181), so prepending 1 valid-byte0 garbage byte creates a false
        // 5-byte window [G0, V0, V1, V2, V3] whose angleQ6 = (V0>>1)|(V1<<7) >= 23072 (angleDeg >= 360.5f).
        Span<byte> valid1 = stackalloc byte[5];
        Span<byte> valid2 = stackalloc byte[5];
        RplidarProtocol.EncodeNode(angleDeg: 91.5f, distanceMm: 1500.25f, quality: 50, startOfScan: true, valid1);
        RplidarProtocol.EncodeNode(angleDeg: 180.0f, distanceMm: 2250.5f, quality: 40, startOfScan: false, valid2);

        // Verify test precondition: (valid1[0] & 1) == 1 and angle(valid1[0], valid1[1]) >= 360.5f
        Assert.Equal(1, valid1[0] & 0x01);
        ushort bogusAngleQ6 = (ushort)((valid1[0] >> 1) | (valid1[1] << 7));
        Assert.True(bogusAngleQ6 * (1f / 64f) >= 360.5f);

        // Case 1: 1-byte misaligned prefix (G0 passes byte0 check: S=0, !S=1 -> 0x02)
        byte[] stream1 = new byte[1 + 5 + 5];
        stream1[0] = 0x02;
        valid1.CopyTo(stream1.AsSpan(1, 5));
        valid2.CopyTo(stream1.AsSpan(6, 5));

        RplidarNodeParser parser = default;
        Span<RplidarNode> outNodes = stackalloc RplidarNode[8];
        int count = RplidarProtocol.FeedScanBytes(ref parser, stream1, outNodes);

        Assert.Equal(2, count);
        Assert.True(parser.ResyncCount >= 1);
        Assert.Equal(91.5f, outNodes[0].AngleDeg, precision: 2);
        Assert.Equal(1500.25f, outNodes[0].DistanceMm, precision: 2);
        Assert.Equal((byte)50, outNodes[0].Quality);
        Assert.Equal((byte)1, outNodes[0].IsStartOfScan);
        Assert.Equal(180.0f, outNodes[1].AngleDeg, precision: 2);
        Assert.Equal(2250.5f, outNodes[1].DistanceMm, precision: 2);

        // Case 2: 2-byte, 3-byte, and 4-byte misaligned prefixes whose window fails angleDeg >= 360.5f
        // Prefix bytes:
        //   2-byte: [0x02, 0xFF] -> angle(0xFF, valid1[0]=0xC9) = ((0xFF>>1)|(0xC9<<7))/64 = 403.98 >= 360.5
        //   3-byte: [0x02, 0xFF, 0xFF] -> angle(0xFF, 0xFF) = 511.98 >= 360.5; 0xFF fails byte0 (S==!S==1)
        //   4-byte: [0x02, 0xFF, 0xFF, 0x00] -> angle(0xFF, 0xFF) = 511.98 >= 360.5; 0xFF & 0x00 fail byte0
        byte[][] prefixes =
        {
            new byte[] { 0x02, 0xFF },
            new byte[] { 0x02, 0xFF, 0xFF },
            new byte[] { 0x02, 0xFF, 0xFF, 0x00 },
        };

        for (int p = 0; p < prefixes.Length; p++)
        {
            byte[] pref = prefixes[p];
            byte[] stream = new byte[pref.Length + 10];
            pref.CopyTo(stream, 0);
            valid1.CopyTo(stream.AsSpan(pref.Length, 5));
            valid2.CopyTo(stream.AsSpan(pref.Length + 5, 5));

            parser = default;
            int n = RplidarProtocol.FeedScanBytes(ref parser, stream, outNodes);
            Assert.Equal(2, n);
            Assert.True(parser.ResyncCount >= 1);
            Assert.Equal(91.5f, outNodes[0].AngleDeg, precision: 2);
            Assert.Equal(1500.25f, outNodes[0].DistanceMm, precision: 2);
            Assert.Equal(180.0f, outNodes[1].AngleDeg, precision: 2);
        }
    }

    [Fact]
    public void LidarSerialSystem_RingOverflow_FlushesStaleBytesAndTriggersParserReset()
    {
        LidarSerialSystem.Stop();
        LidarSerialSystem.ClearRingBufferForTest(markParserReset: false);

        // Fill ring to 16,000 bytes (free = 384) with stale partial node bytes (0x55).
        byte[] stale = new byte[16000];
        Array.Fill(stale, (byte)0x55);
        LidarSerialSystem.PushRingBytesForTest(stale);

        // Push 500 fresh valid encoded node bytes (> free 384) -> triggers overflow flush + s_parserResetNeeded = 1.
        byte[] fresh = new byte[500]; // 100 valid 5-byte nodes
        for (int i = 0; i < 100; i++)
        {
            RplidarProtocol.EncodeNode(
                angleDeg: (i * 3.5f) % 360f,
                distanceMm: 1200f + i,
                quality: 45,
                startOfScan: i == 0,
                fresh.AsSpan(i * 5, 5));
        }

        LidarSerialSystem.PushRingBytesForTest(fresh);

        byte[] drained = new byte[2048];
        int count = LidarSerialSystem.DrainRawBytes(drained, out bool sessionReset);

        Assert.True(sessionReset);
        Assert.Equal(fresh.Length, count);
        Assert.Equal(fresh, drained.AsSpan(0, count).ToArray());

        // Subsequent drain sees sessionReset == false and 0 bytes.
        int count2 = LidarSerialSystem.DrainRawBytes(drained, out bool sessionReset2);
        Assert.False(sessionReset2);
        Assert.Equal(0, count2);

        // Verify exact-capacity fill (16384 bytes) does NOT trigger sessionReset.
        byte[] exact = new byte[16384];
        for (int i = 0; i < exact.Length; i++)
        {
            exact[i] = (byte)(i & 0xFF);
        }

        LidarSerialSystem.PushRingBytesForTest(exact);
        byte[] drainAll = new byte[16384];
        int exactRead = LidarSerialSystem.DrainRawBytes(drainAll, out bool exactReset);
        Assert.False(exactReset);
        Assert.Equal(16384, exactRead);
        Assert.Equal(exact, drainAll);

        // Verify > RingSize single push retains newest 16384 bytes and sets sessionReset = true.
        byte[] huge = new byte[20000];
        for (int i = 0; i < huge.Length; i++)
        {
            huge[i] = (byte)((i * 7) & 0xFF);
        }

        LidarSerialSystem.PushRingBytesForTest(huge);
        int hugeRead = LidarSerialSystem.DrainRawBytes(drainAll, out bool hugeReset);
        Assert.True(hugeReset);
        Assert.Equal(16384, hugeRead);
        Assert.Equal(huge.AsSpan(20000 - 16384, 16384).ToArray(), drainAll);
    }

    [Fact]
    public unsafe void LidarSerialSystem_OverflowFollowedByParserReset_DetectsFreshClusterCleanly()
    {
        var arena = LinearArena.Create(512 * 1024, StringId.Hash("SdkOvfDet").Value);
        try
        {
            LidarSerialSystem.Stop();
            LidarSerialSystem.ClearRingBufferForTest(markParserReset: false);

            WallCalibration cal = WallCalibration.Default();
            LidarDetectorConfig cfg = LidarDetectorConfig.Default();
            LidarDetectorState det = LidarDetectorState.Create(ref arena);

            // Feed 3 bytes of an incomplete 5-byte node and 1 partial point into detector to dirty Parser & RevPointCount.
            Span<byte> partial = stackalloc byte[8];
            RplidarProtocol.EncodeNode(180f, 1050f, 50, true, partial.Slice(0, 5));
            partial[5] = 0x02; // valid byte0
            partial[6] = 0x01; // valid byte1
            partial[7] = 0x10; // byte2 (incomplete 5B node!)
            Span<WallHitInput> hits = stackalloc WallHitInput[4];
            WallHitDetectorSystem.FeedRawBytes(ref det, partial, in cal, in cfg, hits, out _);
            Assert.Equal(3, det.Parser.Pos);
            Assert.Equal(1, det.RevPointCount);

            // Overflow the serial ring with stale garbage, then push a clean revolution containing a ball at (0.60, 0.50).
            byte[] filler = new byte[16200];
            Array.Fill(filler, (byte)0x55);
            LidarSerialSystem.PushRingBytesForTest(filler);

            var freshRev = new List<byte>(64);
            AppendBlobAtNormalizedWall(freshRev, in cal, 0.60f, 0.50f, quality: 50, firstIsStartOfScan: true);
            AppendEncodedNode(freshRev, 0f, 100f, 1, startOfScan: true);
            // Push enough bytes to overflow remaining 184 free bytes (pad with clean revolution bytes)
            var overflowChunk = new List<byte>(256);
            overflowChunk.AddRange(freshRev);
            while (overflowChunk.Count < 250)
            {
                AppendEncodedNode(overflowChunk, 10f, 100f, 1, startOfScan: false);
            }

            LidarSerialSystem.PushRingBytesForTest(overflowChunk.ToArray());

            byte[] drainBuf = new byte[512];
            int drained = LidarSerialSystem.DrainRawBytes(drainBuf, out bool sessionReset);
            Assert.True(sessionReset);

            // Caller resets Parser & RevPointCount on sessionReset (same contract as SensorHub Program.cs).
            det.Parser.Reset();
            det.RevPointCount = 0;

            int detected = WallHitDetectorSystem.FeedRawBytes(
                ref det, drainBuf.AsSpan(0, drained), in cal, in cfg, hits, out _);
            Assert.Equal(1, detected);
            Assert.InRange(hits[0].U, 0.55f, 0.65f);
            Assert.InRange(hits[0].V, 0.45f, 0.55f);
        }
        finally
        {
            arena.Dispose();
        }
    }

    [Fact]
    public void RplidarProtocol_FeedScanBytes_ByteByByteAndSmallOutputBuffer_ExactBytesConsumed()
    {
        var raw = new List<byte>(25);
        for (int i = 0; i < 5; i++)
        {
            AppendEncodedNode(raw, 30f * i, 1000f + i * 100f, (byte)(20 + i), i == 0);
        }

        byte[] data = raw.ToArray();

        // Drain with output capacity 2 (partial chunking)
        RplidarNodeParser parser = default;
        var decoded = new List<RplidarNode>();
        Span<RplidarNode> smallOut = stackalloc RplidarNode[2];
        int offset = 0;
        while (offset < data.Length)
        {
            int n = RplidarProtocol.FeedScanBytes(ref parser, data.AsSpan(offset), smallOut, out int consumed);
            Assert.True(consumed > 0);
            offset += consumed;
            for (int i = 0; i < n; i++)
            {
                decoded.Add(smallOut[i]);
            }
        }

        Assert.Equal(5, decoded.Count);
        Assert.Equal(5UL, parser.NodesParsed);
        for (int i = 0; i < 5; i++)
        {
            Assert.Equal(30f * i, decoded[i].AngleDeg, precision: 2);
            Assert.Equal(1000f + i * 100f, decoded[i].DistanceMm, precision: 2);
        }

        // Feed byte-by-byte
        RplidarNodeParser byteParser = default;
        int byteTotal = 0;
        Span<RplidarNode> oneOut = stackalloc RplidarNode[1];
        for (int i = 0; i < data.Length; i++)
        {
            byteTotal += RplidarProtocol.FeedScanBytes(ref byteParser, data.AsSpan(i, 1), oneOut);
        }

        Assert.Equal(5, byteTotal);
    }

    // =========================================================================
    // SDK-3: WallHitDetectorSystem saturation, debounce <= 0, BG/clustering/far-ray, 0-GC
    // =========================================================================

    [Fact]
    public unsafe void WallHitDetector_OutHitsSaturation_DoesNotPoisonDebounceForSecondCluster()
    {
        var arena = LinearArena.Create(512 * 1024, StringId.Hash("SdkDetSat").Value);
        try
        {
            WallCalibration cal = WallCalibration.Default();
            LidarDetectorConfig cfg = LidarDetectorConfig.Default();
            cfg.DebounceRadiusMm = 220f;
            cfg.DebounceCooldownSec = 0.50f;
            LidarDetectorState det = LidarDetectorState.Create(ref arena);

            // Build Revolution 1 with 2 well-separated foreground clusters:
            // Cluster A at (u=0.25, v=0.50), Cluster B at (u=0.75, v=0.50) (~1500mm apart).
            var rev1 = new List<byte>(64);
            AppendBlobAtNormalizedWall(rev1, in cal, 0.25f, 0.50f, quality: 45, firstIsStartOfScan: true);
            AppendBlobAtNormalizedWall(rev1, in cal, 0.75f, 0.50f, quality: 45, firstIsStartOfScan: false);
            // Flush revolution 1 with a start-of-scan marker for revolution 2 (cluster A again)
            var rev2 = new List<byte>(64);
            AppendBlobAtNormalizedWall(rev2, in cal, 0.25f, 0.50f, quality: 45, firstIsStartOfScan: true);
            AppendBlobAtNormalizedWall(rev2, in cal, 0.75f, 0.50f, quality: 45, firstIsStartOfScan: false);

            // Feed rev1 + first byte-group of rev2 with outHits length == 1 (saturated!)
            Span<WallHitInput> cap1 = stackalloc WallHitInput[1];
            var chunk1 = new List<byte>(rev1.Count + 5);
            chunk1.AddRange(rev1);
            // Trigger FinalizeRevolution for rev1 using start-of-scan node of rev2
            chunk1.AddRange(rev2.GetRange(0, 5));

            int hits1 = WallHitDetectorSystem.FeedRawBytes(
                ref det, chunk1.ToArray(), in cal, in cfg, cap1, out _, tickOrTimestamp: 1);

            Assert.Equal(1, hits1);
            Assert.Equal(2, det.LastClusterCount);
            Assert.InRange(cap1[0].U, 0.20f, 0.30f);

            // Feed remainder of rev2 + flush node WITHOUT advancing debounce timer (dt = 0).
            // Cluster A must be debounced, while Cluster B (dropped by cap1) MUST NOT be poisoned!
            var chunk2 = new List<byte>(rev2.Count);
            chunk2.AddRange(rev2.GetRange(5, rev2.Count - 5));
            AppendEncodedNode(chunk2, 180f, 1050f, 1, startOfScan: true); // quality < MinQuality, flushes rev2

            Span<WallHitInput> cap4 = stackalloc WallHitInput[4];
            int hits2 = WallHitDetectorSystem.FeedRawBytes(
                ref det, chunk2.ToArray(), in cal, in cfg, cap4, out _, tickOrTimestamp: 2);

            Assert.Equal(1, hits2);
            Assert.InRange(cap4[0].U, 0.70f, 0.80f);
            Assert.Equal(WallHitSource.Lidar, cap4[0].Source);
        }
        finally
        {
            arena.Dispose();
        }
    }

    [Theory]
    [InlineData(0f)]
    [InlineData(-220f)]
    public unsafe void WallHitDetector_NonPositiveDebounceRadius_DisablesSpatialSuppression(float debounceRadiusMm)
    {
        var arena = LinearArena.Create(512 * 1024, StringId.Hash("SdkDetDeb0").Value);
        try
        {
            WallCalibration cal = WallCalibration.Default();
            LidarDetectorConfig cfg = LidarDetectorConfig.Default();
            cfg.DebounceRadiusMm = debounceRadiusMm;
            cfg.DebounceCooldownSec = 5.0f;
            LidarDetectorState det = LidarDetectorState.Create(ref arena);

            // Two consecutive revolutions with identical ball coordinates and zero StepDebounce time elapsed.
            var stream = new List<byte>(128);
            AppendBlobAtNormalizedWall(stream, in cal, 0.50f, 0.50f, quality: 50, firstIsStartOfScan: true);
            AppendBlobAtNormalizedWall(stream, in cal, 0.50f, 0.50f, quality: 50, firstIsStartOfScan: true);
            AppendEncodedNode(stream, 0f, 100f, 1, startOfScan: true); // flush 2nd rev

            Span<WallHitInput> hits = stackalloc WallHitInput[4];
            int count = WallHitDetectorSystem.FeedRawBytes(ref det, stream.ToArray(), in cal, in cfg, hits, out _);

            Assert.Equal(2, count);
            Assert.InRange(hits[0].U, 0.45f, 0.55f);
            Assert.InRange(hits[1].U, 0.45f, 0.55f);
        }
        finally
        {
            arena.Dispose();
        }
    }

    [Fact]
    public unsafe void WallHitDetector_BackgroundCapture_SingleLinkageClustering_FarSingleRay_AndDebounceExpiry()
    {
        var arena = LinearArena.Create(512 * 1024, StringId.Hash("SdkDetFull").Value);
        try
        {
            // Place wall center at (0, -2500mm) so center distance is 2500mm (> FarSingleRayDistanceMm = 2000mm)
            WallCalibration cal = WallCalibration.Default();
            cal.CenterYMm = -2500f;

            LidarDetectorConfig cfg = LidarDetectorConfig.Default();
            cfg.BgCaptureRevolutions = 3;
            cfg.BgMarginMm = 80f;
            cfg.FarSingleRayDistanceMm = 2000f;
            cfg.FarSingleRayMinQuality = 30;
            cfg.DebounceRadiusMm = 220f;
            cfg.DebounceCooldownSec = 0.25f;

            LidarDetectorState det = LidarDetectorState.Create(ref arena);
            WallHitDetectorSystem.BeginBackgroundCapture(ref det, targetRevolutions: 3);

            // Capture 3 revolutions of background at 4000mm around 150..210 deg, plus a 1-hit dust spike at 180 deg.
            var bgStream = new List<byte>(4096);
            for (int rev = 0; rev < 3; rev++)
            {
                bool first = true;
                for (float deg = 140f; deg <= 220f; deg += 0.5f)
                {
                    // For dust-spike test, put dust on a bin (170.0 deg) that only appears on rev 0
                    if (MathF.Abs(deg - 170f) < 0.01f)
                    {
                        if (rev == 0)
                        {
                            AppendEncodedNode(bgStream, deg, 1200f, 40, first);
                            first = false;
                        }

                        continue;
                    }

                    AppendEncodedNode(bgStream, deg, 4000f, 40, first);
                    first = false;
                }
            }

            // Add start-of-scan marker to finalize 3rd capture revolution
            AppendEncodedNode(bgStream, 0f, 100f, 1, startOfScan: true);

            Span<WallHitInput> hits = stackalloc WallHitInput[8];
            int bgHits = WallHitDetectorSystem.FeedRawBytes(
                ref det, bgStream.ToArray(), in cal, in cfg, hits, out byte bgJustFinished);

            Assert.Equal(0, bgHits);
            Assert.Equal((byte)1, bgJustFinished);
            Assert.Equal((byte)1, det.BgCaptured);
            Assert.Equal((byte)0, det.BgCapturing);

            // Verify bin for 180 deg (bin 360) captured ~4000mm, while single-hit dust bin 170 deg (bin 340) stayed default 12000mm.
            Assert.InRange(det.BgMinDistMm[360], 3995f, 4005f);
            Assert.Equal(LidarDetectorState.DefaultBgDistanceMm, det.BgMinDistMm[340]);

            // Test 1: Background points at 3980mm (within 80mm margin) produce 0 foreground hits,
            // while a 3-point foreground cluster at (u=0.30, v=0.50) produces 1 hit.
            var clusterStream = new List<byte>(256);
            AppendEncodedNode(clusterStream, 180f, 3980f, 45, startOfScan: true);
            AppendBlobAtNormalizedWall(clusterStream, in cal, 0.30f, 0.50f, quality: 45, firstIsStartOfScan: false);
            AppendEncodedNode(clusterStream, 0f, 100f, 1, startOfScan: true);

            int clusterHits = WallHitDetectorSystem.FeedRawBytes(ref det, clusterStream.ToArray(), in cal, in cfg, hits, out _);
            Assert.Equal(1, clusterHits);
            Assert.InRange(hits[0].U, 0.25f, 0.35f);
            Assert.InRange(hits[0].V, 0.45f, 0.55f);

            // Repeating the same cluster before cooldown expires is debounced (0 hits).
            int suppressedHits = WallHitDetectorSystem.FeedRawBytes(ref det, clusterStream.ToArray(), in cal, in cfg, hits, out _);
            Assert.Equal(0, suppressedHits);

            // Advance debounce past cooldown -> same cluster accepted again.
            WallHitDetectorSystem.StepDebounce(ref det, 0.30f, cfg.DebounceCooldownSec);
            int afterCooldownHits = WallHitDetectorSystem.FeedRawBytes(ref det, clusterStream.ToArray(), in cal, in cfg, hits, out _);
            Assert.Equal(1, afterCooldownHits);

            // Test 2: Far-single-ray detection at (u=0.50, v=0.50) -> dist = 2500mm > 2000mm.
            // Low quality (20 < 30) is rejected; high quality (45 >= 30) is accepted!
            var lowQFar = new List<byte>(16);
            AppendEncodedNode(lowQFar, 180f, 2500f, quality: 20, startOfScan: true);
            AppendEncodedNode(lowQFar, 0f, 100f, 1, startOfScan: true);
            Assert.Equal(0, WallHitDetectorSystem.FeedRawBytes(ref det, lowQFar.ToArray(), in cal, in cfg, hits, out _));

            var highQFar = new List<byte>(16);
            AppendEncodedNode(highQFar, 180f, 2500f, quality: 45, startOfScan: true);
            AppendEncodedNode(highQFar, 0f, 100f, 1, startOfScan: true);
            int farHits = WallHitDetectorSystem.FeedRawBytes(ref det, highQFar.ToArray(), in cal, in cfg, hits, out _);
            Assert.Equal(1, farHits);
            Assert.InRange(hits[0].U, 0.48f, 0.52f);
            Assert.InRange(hits[0].V, 0.48f, 0.52f);
        }
        finally
        {
            arena.Dispose();
        }
    }

    [Fact]
    public unsafe void HotPath_DrainFeedStepDebounce_AllocatesZeroManagedBytes()
    {
        var arena = LinearArena.Create(512 * 1024, StringId.Hash("SdkZeroGc").Value);
        try
        {
            LidarSerialSystem.Stop();
            LidarSerialSystem.ClearRingBufferForTest(markParserReset: false);

            WallCalibration cal = WallCalibration.Default();
            LidarDetectorConfig cfg = LidarDetectorConfig.Default();
            LidarDetectorState det = LidarDetectorState.Create(ref arena);

            var streamList = new List<byte>(256);
            AppendBlobAtNormalizedWall(streamList, in cal, 0.35f, 0.45f, quality: 50, firstIsStartOfScan: true);
            AppendBlobAtNormalizedWall(streamList, in cal, 0.65f, 0.55f, quality: 50, firstIsStartOfScan: false);
            AppendEncodedNode(streamList, 0f, 100f, 1, startOfScan: true);
            byte[] payload = streamList.ToArray();

            byte[] drainBuf = new byte[512];
            Span<WallHitInput> hits = stackalloc WallHitInput[16];

            // Warm up JIT for all hot-path methods before measuring allocations.
            LidarSerialSystem.PushRingBytesForTest(payload);
            int warmDrain = LidarSerialSystem.DrainRawBytes(drainBuf, out _);
            WallHitDetectorSystem.FeedRawBytes(ref det, drainBuf.AsSpan(0, warmDrain), in cal, in cfg, hits, out _);
            WallHitDetectorSystem.StepDebounce(ref det, 0.5f, cfg.DebounceCooldownSec);

            LidarSerialSystem.PushRingBytesForTest(payload);

            long allocBefore = GC.GetAllocatedBytesForCurrentThread();
            int drained = LidarSerialSystem.DrainRawBytes(drainBuf, out bool reset);
            int detected = WallHitDetectorSystem.FeedRawBytes(
                ref det, drainBuf.AsSpan(0, drained), in cal, in cfg, hits, out _, tickOrTimestamp: 42);
            WallHitDetectorSystem.StepDebounce(ref det, 0.016f, cfg.DebounceCooldownSec);
            long allocAfter = GC.GetAllocatedBytesForCurrentThread();

            Assert.False(reset);
            Assert.Equal(payload.Length, drained);
            Assert.Equal(2, detected);
            Assert.Equal(0L, allocAfter - allocBefore);
        }
        finally
        {
            arena.Dispose();
        }
    }

    // =========================================================================
    // SDK-4: WallCalibrationStorage strict schema/root validation, .tmp cleanup, orthonormal math
    // =========================================================================

    [Theory]
    [InlineData("[{\"schemaVersion\":1,\"wallWidthMm\":2400,\"wallHeightMm\":1350}]")]
    [InlineData("\"not-an-object\"")]
    [InlineData("12345")]
    [InlineData("true")]
    [InlineData("null")]
    [InlineData("{\"schemaVersion\":2,\"wallWidthMm\":2400,\"wallHeightMm\":1350}")]
    [InlineData("{\"schemaVersion\":0,\"wallWidthMm\":2400,\"wallHeightMm\":1350}")]
    [InlineData("{\"schemaVersion\":\"1\",\"wallWidthMm\":2400,\"wallHeightMm\":1350}")]
    [InlineData("{\"schemaVersion\":1,\"wallWidthMm\":2400} {\"extra\":1}")]
    public unsafe void WallCalibrationStorage_InvalidRootOrSchemaVersion_RejectedAndTriggersBakFallback(string badPrimaryJson)
    {
        string calPath = Path.Combine(_tempRoot, "cal_" + Guid.NewGuid().ToString("N") + ".json");
        string bakPath = calPath + ".bak";

        // Valid .bak with schemaVersion 1 and distinct width 2750mm.
        string goodBakJson = """
            {
              "schemaVersion": 1,
              "mountSide": 1,
              "centerXMm": 50.0,
              "centerYMm": 900.0,
              "rightX": 1.0,
              "rightY": 0.0,
              "downX": 0.0,
              "downY": -1.0,
              "wallWidthMm": 2750.0,
              "wallHeightMm": 1546.0,
              "comPort": "COM7",
              "bgCaptured": false
            }
            """;

        File.WriteAllText(calPath, badPrimaryJson, Encoding.UTF8);
        File.WriteAllText(bakPath, goodBakJson, Encoding.UTF8);

        // Direct parse of bad primary MUST fail.
        WallCalibration directCal = WallCalibration.Default();
        FixedString64 directPort = FixedString64.From("AUTO");
        LidarDetectorState dummy = default;
        Assert.False(WallCalibrationStorage.TryParseSharedCalibration(
            Encoding.UTF8.GetBytes(badPrimaryJson), ref directCal, ref directPort, ref dummy));

        // LoadSharedCalibrationFromPath MUST fall back to .bak!
        WallCalibration loadedCal = WallCalibration.Default();
        FixedString64 loadedPort = FixedString64.From("AUTO");
        bool ok = WallCalibrationStorage.LoadSharedCalibrationFromPath(calPath, ref loadedCal, ref loadedPort);

        Assert.True(ok);
        Assert.Equal(2750f, loadedCal.WallWidthMm, precision: 2);
        Assert.Equal(WallCalibration.MountBottom, loadedCal.MountSide);
        Assert.Equal("COM7", loadedPort.ToString());
    }

    [Fact]
    public unsafe void WallCalibrationStorage_OmittingSchemaVersionAndUtf8Bom_LoadsCleanly()
    {
        // Legacy/minimal object without schemaVersion + leading UTF-8 BOM must still load.
        const string json = "{\"wallWidthMm\":2600,\"wallHeightMm\":1500,\"comPort\":\"COM5\"}";
        byte[] payload = Encoding.UTF8.GetPreamble();
        byte[] body = Encoding.UTF8.GetBytes(json);
        byte[] withBom = new byte[payload.Length + body.Length];
        payload.CopyTo(withBom, 0);
        body.CopyTo(withBom, payload.Length);

        WallCalibration cal = WallCalibration.Default();
        FixedString64 port = FixedString64.From("AUTO");
        LidarDetectorState dummy = default;

        Assert.True(WallCalibrationStorage.TryParseSharedCalibration(withBom, ref cal, ref port, ref dummy));
        Assert.Equal(2600f, cal.WallWidthMm, precision: 2);
        Assert.Equal(1500f, cal.WallHeightMm, precision: 2);
        Assert.Equal("COM5", port.ToString());
    }

    [Fact]
    public unsafe void WallCalibrationStorage_SaveAtomic_SanitizesNonFiniteAndDeletesTmpOnFailure()
    {
        // 1. Non-finite calibration input is normalized cleanly via EnsureOrthonormal and leaves no .tmp behind.
        string calPath = Path.Combine(_tempRoot, "nonfinite_cal.json");
        string tmpPath = calPath + ".tmp";

        WallCalibration badCal = WallCalibration.Default();
        badCal.CenterXMm = float.NaN;
        badCal.RightX = float.PositiveInfinity;
        badCal.WallWidthMm = float.NegativeInfinity;

        FixedString64 port = FixedString64.From("COM4");
        LidarDetectorState dummy = default;

        Assert.True(WallCalibrationStorage.SaveSharedCalibrationAtomicToPath(calPath, in badCal, in port, in dummy));
        Assert.True(File.Exists(calPath));
        Assert.False(File.Exists(tmpPath));

        WallCalibration reloaded = default;
        FixedString64 reloadedPort = default;
        Assert.True(WallCalibrationStorage.LoadSharedCalibrationFromPath(calPath, ref reloaded, ref reloadedPort));
        Assert.True(float.IsFinite(reloaded.CenterXMm));
        Assert.True(float.IsFinite(reloaded.RightX));
        Assert.True(float.IsFinite(reloaded.WallWidthMm));
        Assert.Equal(WallCalibration.Default().WallWidthMm, reloaded.WallWidthMm, precision: 2);
        Assert.Equal("COM4", reloadedPort.ToString());

        // 2. When replacing/moving fails AFTER tmpPath is written (e.g., destination path is an existing directory),
        //    SaveSharedCalibrationAtomicToPath returns false and deletes tmpPath cleanly!
        string dirCollisionPath = Path.Combine(_tempRoot, "collision_target");
        Directory.CreateDirectory(dirCollisionPath);
        string collisionTmp = dirCollisionPath + ".tmp";

        WallCalibration validCal = WallCalibration.Default();
        bool failedSave = WallCalibrationStorage.SaveSharedCalibrationAtomicToPath(
            dirCollisionPath, in validCal, in port, in dummy);

        Assert.False(failedSave);
        Assert.False(File.Exists(collisionTmp));
    }

    [Fact]
    public void WallCalibration_OrthonormalBasis_ProjectUnproject_AndWallCanvasRoundTrip()
    {
        // Solve tilted wall from two chest-height targets (top mount & bottom mount)
        WallCalibration topCal = WallCalibration.SolveFromTwoPoints(
            leftSx: 900f, leftSy: -1100f,
            rightSx: -900f, rightSy: -1300f,
            mountSide: WallCalibration.MountTop,
            screenAspect: 16f / 9f,
            targetInsetU: 0.20f);

        AssertOrthonormal(in topCal);
        // Top mount requires Center · Down > 0
        Assert.True(topCal.CenterXMm * topCal.DownX + topCal.CenterYMm * topCal.DownY > 0f);

        // The two alignment targets must project back to (0.20, 0.50) and (0.80, 0.50)
        topCal.ProjectSensorToWall(900f, -1100f, out float lu, out float lv);
        topCal.ProjectSensorToWall(-900f, -1300f, out float ru, out float rv);
        Assert.Equal(0.20f, lu, precision: 3);
        Assert.Equal(0.50f, lv, precision: 3);
        Assert.Equal(0.80f, ru, precision: 3);
        Assert.Equal(0.50f, rv, precision: 3);

        // Apply NudgeTilt, NudgeOffset, NudgeScale, SetMountSide and verify orthonormal invariants hold
        WallCalibration.NudgeTilt(ref topCal, 13.5f);
        WallCalibration.NudgeOffset(ref topCal, 120f, -80f);
        WallCalibration.NudgeScale(ref topCal, 1.15f, 16f / 9f);
        AssertOrthonormal(in topCal);

        // Round-trip ProjectSensorToWall <-> UnprojectWallToSensor across corners & interior
        (float u, float v)[] testUvs =
        {
            (0f, 0f), (1f, 0f), (0f, 1f), (1f, 1f), (0.5f, 0.5f), (0.17f, 0.83f), (0.91f, 0.12f),
        };

        for (int i = 0; i < testUvs.Length; i++)
        {
            (float u, float v) = testUvs[i];
            topCal.UnprojectWallToSensor(u, v, out float sx, out float sy);
            topCal.ProjectSensorToWall(sx, sy, out float u2, out float v2);
            Assert.Equal(u, u2, precision: 4);
            Assert.Equal(v, v2, precision: 4);
        }

        // Bottom mount orientation flips Down so Center · Down < 0
        WallCalibration.SetMountSide(ref topCal, WallCalibration.MountBottom);
        AssertOrthonormal(in topCal);
        Assert.True(topCal.CenterXMm * topCal.DownX + topCal.CenterYMm * topCal.DownY < 0f);

        // EnsureOrthonormal repairs skewed / non-unit vectors
        WallCalibration skewed = topCal;
        skewed.RightX *= 3.5f;
        skewed.RightY *= 3.5f;
        skewed.DownX = skewed.RightX; // collinear!
        skewed.DownY = skewed.RightY;
        WallCalibration.EnsureOrthonormal(ref skewed);
        AssertOrthonormal(in skewed);

        // WallToCanvas <-> CanvasToWall round-trip (16:9 & 4:3)
        float[] aspects = { 16f / 9f, 4f / 3f };
        for (int a = 0; a < aspects.Length; a++)
        {
            float aspect = aspects[a];
            for (int i = 0; i < testUvs.Length; i++)
            {
                (float u, float v) = testUvs[i];
                WallCalibration.WallToCanvas(u, v, aspect, out float cx, out float cy);
                WallCalibration.CanvasToWall(cx, cy, aspect, out float u2, out float v2);
                Assert.Equal(u, u2, precision: 4);
                Assert.Equal(v, v2, precision: 4);
            }

            // Verify top-left (0,0) -> (0, 720) and bottom-right (1,1) -> (720*aspect, 0)
            WallCalibration.WallToCanvas(0f, 0f, aspect, out float tlX, out float tlY);
            Assert.Equal(0f, tlX, precision: 3);
            Assert.Equal(WallCalibration.DefaultVirtualHeight, tlY, precision: 3);

            WallCalibration.WallToCanvas(1f, 1f, aspect, out float brX, out float brY);
            Assert.Equal(WallCalibration.DefaultVirtualHeight * aspect, brX, precision: 3);
            Assert.Equal(0f, brY, precision: 3);
        }

        // ViewportToWall clamping
        WallCalibration.ViewportToWall(-50f, 9999f, 1920f, 1080f, out float clampU, out float clampV);
        Assert.Equal(0f, clampU);
        Assert.Equal(1f, clampV);
    }

    private static void AssertOrthonormal(in WallCalibration cal)
    {
        float rLen = MathF.Sqrt(cal.RightX * cal.RightX + cal.RightY * cal.RightY);
        float dLen = MathF.Sqrt(cal.DownX * cal.DownX + cal.DownY * cal.DownY);
        float dot = cal.RightX * cal.DownX + cal.RightY * cal.DownY;

        Assert.Equal(1f, rLen, precision: 4);
        Assert.Equal(1f, dLen, precision: 4);
        Assert.Equal(0f, dot, precision: 4);
    }

    // =========================================================================
    // WallHitBuffer: enqueue, drain, overwrite-oldest, copy-recent, 0-GC
    // =========================================================================

    [Fact]
    public void WallHitBuffer_EnqueueDrainOverwriteOldestAndCopyRecent_PreserveInvariants()
    {
        WallHitBuffer buf = default;
        Assert.True(buf.IsEmpty);
        Assert.False(buf.IsFull);
        Assert.Equal(0, buf.Count);

        // Fill to Capacity (64); 65th TryEnqueue returns false and increments DroppedCount.
        for (int i = 0; i < WallHitBuffer.Capacity; i++)
        {
            var hit = new WallHitInput { U = i / 100f, V = 0.5f, Source = WallHitSource.Lidar, TickOrTimestamp = (ulong)i };
            Assert.True(buf.TryEnqueue(in hit));
        }

        Assert.True(buf.IsFull);
        Assert.Equal(WallHitBuffer.Capacity, buf.Count);
        Assert.Equal((ulong)WallHitBuffer.Capacity, buf.TotalEnqueued);
        Assert.Equal(0UL, buf.DroppedCount);

        var droppedHit = new WallHitInput { U = 0.99f, V = 0.99f, Source = WallHitSource.Mouse, TickOrTimestamp = 999 };
        Assert.False(buf.TryEnqueue(in droppedHit));
        Assert.Equal(1UL, buf.DroppedCount);
        Assert.Equal((ulong)WallHitBuffer.Capacity, buf.TotalEnqueued);

        // Partial DrainTo in FIFO order (first 10 items: ticks 0..9), then enqueue 10 more to wrap ring around.
        Span<WallHitInput> drained10 = stackalloc WallHitInput[10];
        Assert.Equal(10, buf.DrainTo(drained10));
        for (int i = 0; i < 10; i++)
        {
            Assert.Equal((ulong)i, drained10[i].TickOrTimestamp);
        }

        Assert.Equal(WallHitBuffer.Capacity - 10, buf.Count);

        for (int i = 0; i < 10; i++)
        {
            var wrapped = new WallHitInput { U = 0.5f, V = 0.5f, Source = WallHitSource.Synthetic, TickOrTimestamp = (ulong)(100 + i) };
            Assert.True(buf.TryEnqueue(in wrapped));
        }

        Assert.True(buf.IsFull);

        // PushOverwriteOldest 5 more items (ticks 200..204) -> drops oldest 5 (ticks 10..14), keeps 15..63, 100..109, 200..204.
        for (int i = 0; i < 5; i++)
        {
            var newer = new WallHitInput { U = 0.25f, V = 0.75f, Source = WallHitSource.Lidar, TickOrTimestamp = (ulong)(200 + i) };
            buf.PushOverwriteOldest(in newer);
        }

        Assert.Equal(WallHitBuffer.Capacity, buf.Count);
        Assert.Equal(6UL, buf.DroppedCount); // 1 from TryEnqueue + 5 from PushOverwriteOldest

        // TryPeekAt oldest & newest & out-of-range
        Assert.True(buf.TryPeekAt(0, out WallHitInput oldest));
        Assert.Equal(15UL, oldest.TickOrTimestamp);
        Assert.True(buf.TryPeekAt(WallHitBuffer.Capacity - 1, out WallHitInput newest));
        Assert.Equal(204UL, newest.TickOrTimestamp);
        Assert.False(buf.TryPeekAt(-1, out _));
        Assert.False(buf.TryPeekAt(WallHitBuffer.Capacity, out _));

        // CopyRecent is non-destructive and returns chronological oldest-to-newest among the copied tail.
        Span<WallHitInput> recent8 = stackalloc WallHitInput[8];
        int copied = buf.CopyRecent(recent8);
        Assert.Equal(8, copied);
        Assert.Equal(WallHitBuffer.Capacity, buf.Count); // non-destructive
        ulong[] expectedRecent = { 107, 108, 109, 200, 201, 202, 203, 204 };
        for (int i = 0; i < expectedRecent.Length; i++)
        {
            Assert.Equal(expectedRecent[i], recent8[i].TickOrTimestamp);
        }

        // Clear preserves lifetime counters; ResetAll zeros everything.
        buf.Clear();
        Assert.True(buf.IsEmpty);
        Assert.True(buf.TotalEnqueued > 0);
        Assert.True(buf.DroppedCount > 0);

        buf.ResetAll();
        Assert.True(buf.IsEmpty);
        Assert.Equal(0UL, buf.TotalEnqueued);
        Assert.Equal(0UL, buf.DroppedCount);

        // Zero-GC check on WallHitBuffer operations
        Span<WallHitInput> outBuf = stackalloc WallHitInput[8];
        var sample = new WallHitInput { U = 0.5f, V = 0.5f, Source = WallHitSource.Lidar, TickOrTimestamp = 1 };
        buf.PushOverwriteOldest(in sample);
        buf.CopyRecent(outBuf);
        buf.DrainTo(outBuf);

        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 80; i++)
        {
            var h = new WallHitInput { U = 0.5f, V = 0.5f, Source = WallHitSource.Lidar, TickOrTimestamp = (ulong)i };
            buf.PushOverwriteOldest(in h);
        }

        int c = buf.CopyRecent(outBuf);
        int d = buf.DrainTo(outBuf);
        long allocAfter = GC.GetAllocatedBytesForCurrentThread();

        Assert.Equal(8, c);
        Assert.Equal(8, d);
        Assert.Equal(0L, allocAfter - allocBefore);
    }
}
