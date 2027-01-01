using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using Xunit;

namespace LidarBridge.Tests;

public sealed class CalibrationStorageAndProtocolTests : IDisposable
{
    private readonly string _tempDir;

    public CalibrationStorageAndProtocolTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "LidarBridgeTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
        }
    }

    private static List<JsonDocument> ParseNdjsonLines(MemoryStream ms)
    {
        string text = Encoding.UTF8.GetString(ms.ToArray());
        string[] lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var docs = new List<JsonDocument>(lines.Length);
        foreach (string line in lines)
        {
            docs.Add(JsonDocument.Parse(line));
        }

        return docs;
    }

    private static void DisposeAll(List<JsonDocument> docs)
    {
        foreach (var d in docs)
        {
            d.Dispose();
        }
    }

    [Fact]
    public void CalibrationStorage_AtomicRoundTripAll4Mounts_SchemaV1_IntegerMountSide_AndBakFallback()
    {
        var saveDet = new LidarDetectorState();
        for (int b = 0; b < LidarDetectorState.AngleBins; b++)
        {
            saveDet.BgMinDistMm[b] = 1500f + (b % 300);
        }

        saveDet.BgCaptured = 1;
        float aspect = 16f / 9f;

        for (byte m = 0; m <= 3; m++)
        {
            string filePath = Path.Combine(_tempDir, $"cal_mount_{m}.json");
            WallCalibration orig = WallCalibration.DefaultForMount(m, aspect);
            WallCalibration.NudgeTilt(ref orig, 11.5f);
            WallCalibration.NudgeOffset(ref orig, 65f, -35f);
            string origPort = $"COM{m + 3}";

            Assert.True(CalibrationStorage.SaveAtomic(filePath, in orig, origPort, saveDet));
            Assert.True(File.Exists(filePath));
            Assert.False(File.Exists(filePath + ".tmp"));

            // Verify schemaVersion == 1 (Number) and mountSide == m (Number, NEVER string!)
            byte[] rawJson = File.ReadAllBytes(filePath);
            using (JsonDocument doc = JsonDocument.Parse(rawJson))
            {
                JsonElement root = doc.RootElement;
                Assert.Equal(JsonValueKind.Number, root.GetProperty("schemaVersion").ValueKind);
                Assert.Equal(1, root.GetProperty("schemaVersion").GetInt32());
                Assert.Equal(JsonValueKind.Number, root.GetProperty("mountSide").ValueKind);
                Assert.Equal((int)m, root.GetProperty("mountSide").GetInt32());
                Assert.Equal(origPort, root.GetProperty("comPort").GetString());
                Assert.True(root.GetProperty("bgCaptured").GetBoolean());
                Assert.Equal(LidarDetectorState.AngleBins, root.GetProperty("bgMinDistMm").GetArrayLength());
            }

            WallCalibration loaded = WallCalibration.Default();
            string loadedPort = "AUTO";
            var loadDet = new LidarDetectorState();

            Assert.True(CalibrationStorage.Load(filePath, ref loaded, ref loadedPort, loadDet));
            Assert.Equal(m, loaded.MountSide);
            Assert.Equal(origPort, loadedPort);
            Assert.InRange(loaded.CenterXMm, orig.CenterXMm - 0.2f, orig.CenterXMm + 0.2f);
            Assert.InRange(loaded.CenterYMm, orig.CenterYMm - 0.2f, orig.CenterYMm + 0.2f);
            Assert.InRange(loaded.RightX, orig.RightX - 0.001f, orig.RightX + 0.001f);
            Assert.InRange(loaded.DownY, orig.DownY - 0.001f, orig.DownY + 0.001f);
            Assert.InRange(loaded.WallWidthMm, orig.WallWidthMm - 0.5f, orig.WallWidthMm + 0.5f);
            Assert.InRange(loaded.WallHeightMm, orig.WallHeightMm - 0.5f, orig.WallHeightMm + 0.5f);
            Assert.Equal((byte)1, loadDet.BgCaptured);
            Assert.InRange(loadDet.BgMinDistMm[123], saveDet.BgMinDistMm[123] - 0.2f, saveDet.BgMinDistMm[123] + 0.2f);
        }

        // Verify .bak fallback on corrupted primary
        string bakTestPath = Path.Combine(_tempDir, "bak_fallback.json");
        WallCalibration cal1 = WallCalibration.DefaultForMount(WallCalibration.MountRight, aspect);
        cal1.WallWidthMm = 2750f;
        Assert.True(CalibrationStorage.SaveAtomic(bakTestPath, in cal1, "COM7", saveDet));

        WallCalibration cal2 = cal1;
        cal2.WallWidthMm = 3200f;
        Assert.True(CalibrationStorage.SaveAtomic(bakTestPath, in cal2, "COM7", saveDet));
        Assert.True(File.Exists(bakTestPath + ".bak"));

        File.WriteAllText(bakTestPath, "{ \"schemaVersion\": 2, \"corrupt\": true");

        WallCalibration recovered = WallCalibration.Default();
        string recPort = "AUTO";
        var recDet = new LidarDetectorState();
        Assert.True(CalibrationStorage.Load(bakTestPath, ref recovered, ref recPort, recDet));
        Assert.Equal(WallCalibration.MountRight, recovered.MountSide);
        Assert.InRange(recovered.WallWidthMm, 2749f, 2751f);
        Assert.Equal("COM7", recPort);
        Assert.Equal((byte)1, recDet.BgCaptured);
    }

    [Fact]
    public void NdjsonProtocol_FullOfflineAlignmentFlow_SyntheticHits_DebugDots_AndCancelRollback()
    {
        string calPath = Path.Combine(_tempDir, "protocol_cal.json");
        using var stdout = new MemoryStream();
        var session = new BridgeSession(stdout, calPath, serial: null, noSerial: true);
        session.Start();

        long nowMs = 1700000000000L;

        // 1. list_ports, inject_synthetic_hit, set_debug_dots
        session.HandleCommandLine("""{"cmd":"list_ports"}""", nowMs++);
        session.HandleCommandLine("""{"cmd":"inject_synthetic_hit","u":0.25,"v":0.75}""", nowMs++);
        session.HandleCommandLine("""{"cmd":"set_debug_dots","enabled":true}""", nowMs++);
        session.HandleCommandLine("""{"cmd":"set_debug_dots","enabled":false}""", nowMs++);

        // 2. Full 4-step offline alignment wizard for Left mount (mountSide=2)
        session.HandleCommandLine("""{"cmd":"align_begin","aspect":1.7777778}""", nowMs++);
        session.HandleCommandLine("""{"cmd":"align_choose_mount","mountSide":2,"aspect":1.7777778}""", nowMs++);
        session.HandleCommandLine("""{"cmd":"align_skip_bg"}""", nowMs++);
        session.HandleCommandLine("""{"cmd":"align_offline_click","u":0.50,"v":0.20,"aspect":1.7777778}""", nowMs++);
        // Duplicate click < 250mm from Pt1 must be rejected and stay in touch2
        session.HandleCommandLine("""{"cmd":"align_offline_click","u":0.50,"v":0.21,"aspect":1.7777778}""", nowMs++);
        Assert.Equal(AlignStep.TouchPoint2, session.CurrentAlignStep);

        // Retry Pt1 then complete Pt1 -> Pt2 -> FineTune
        session.HandleCommandLine("""{"cmd":"align_retry_pt1"}""", nowMs++);
        Assert.Equal(AlignStep.TouchPoint1, session.CurrentAlignStep);

        session.HandleCommandLine("""{"cmd":"align_offline_click","u":0.50,"v":0.20,"aspect":1.7777778}""", nowMs++);
        session.HandleCommandLine("""{"cmd":"align_offline_click","u":0.50,"v":0.80,"aspect":1.7777778}""", nowMs++);
        Assert.Equal(AlignStep.FineTune, session.CurrentAlignStep);

        // Fine-tune nudge, reset, retouch, then save
        float beforeNudgeX = session.Calibration.CenterXMm;
        session.HandleCommandLine("""{"cmd":"align_nudge","dxMm":40,"dyMm":-20,"scaleMul":1.05,"tiltDeg":1.5}""", nowMs++);
        Assert.NotEqual(beforeNudgeX, session.Calibration.CenterXMm);

        session.HandleCommandLine("""{"cmd":"align_reset_mount","aspect":1.7777778}""", nowMs++);
        Assert.Equal(WallCalibration.MountLeft, session.Calibration.MountSide);
        Assert.InRange(session.Calibration.WallWidthMm, 2999f, 3001f);

        session.HandleCommandLine("""{"cmd":"align_retouch"}""", nowMs++);
        Assert.Equal(AlignStep.TouchPoint1, session.CurrentAlignStep);

        session.HandleCommandLine("""{"cmd":"align_offline_click","u":0.50,"v":0.20,"aspect":1.7777778}""", nowMs++);
        session.HandleCommandLine("""{"cmd":"align_offline_click","u":0.50,"v":0.80,"aspect":1.7777778}""", nowMs++);
        session.HandleCommandLine("""{"cmd":"align_nudge","dxMm":25,"dyMm":0,"scaleMul":1.0,"tiltDeg":0}""", nowMs++);
        float savedCenterX = session.Calibration.CenterXMm;
        session.HandleCommandLine("""{"cmd":"align_save"}""", nowMs++);

        Assert.Equal(AlignStep.None, session.CurrentAlignStep);
        Assert.True(File.Exists(calPath));

        // 3. Start a second wizard, switch to Right mount, nudge, then cancel -> MUST revert strictly in memory!
        session.HandleCommandLine("""{"cmd":"align_begin","aspect":1.7777778}""", nowMs++);
        session.HandleCommandLine("""{"cmd":"align_choose_mount","mountSide":3,"aspect":1.7777778}""", nowMs++);
        session.HandleCommandLine("""{"cmd":"align_cancel"}""", nowMs++);
        Assert.Equal(AlignStep.None, session.CurrentAlignStep);
        Assert.Equal(WallCalibration.MountLeft, session.Calibration.MountSide);
        Assert.InRange(session.Calibration.CenterXMm, savedCenterX - 0.1f, savedCenterX + 0.1f);

        // 4. Reload calibration + set_mount_side + set_port + malformed JSON ignored + shutdown
        session.HandleCommandLine("""{"cmd":"reload_calibration"}""", nowMs++);
        session.HandleCommandLine("""{"cmd":"set_port","port":"COM4"}""", nowMs++);
        session.HandleCommandLine("""{"cmd":"set_mount_side","mountSide":1,"aspect":1.7777778}""", nowMs++);
        session.HandleCommandLine("""{ invalid json !!! """, nowMs++);
        session.HandleCommandLine("""{"cmd":"shutdown"}""", nowMs++);
        Assert.True(session.ShutdownRequested);

        // Inspect all emitted NDJSON messages
        List<JsonDocument> msgs = ParseNdjsonLines(stdout);
        try
        {
            Assert.True(msgs.Count >= 10);

            // First message must be ready with version 1.0.0 and ports
            JsonElement ready = msgs[0].RootElement;
            Assert.Equal("ready", ready.GetProperty("type").GetString());
            Assert.Equal("1.0.0", ready.GetProperty("version").GetString());
            Assert.Equal("AUTO", ready.GetProperty("ports")[0].GetString());
            Assert.Equal(1, ready.GetProperty("calibration").GetProperty("schemaVersion").GetInt32());

            bool sawHits = false;
            bool sawDebugDots = false;
            bool sawPorts = false;
            bool sawPt1Locked = false;
            bool sawPt2Solved = false;
            bool sawSaved = false;
            bool sawCancelled = false;
            bool sawStatusSchema = false;

            foreach (JsonDocument d in msgs)
            {
                JsonElement r = d.RootElement;
                string? type = r.GetProperty("type").GetString();
                switch (type)
                {
                    case "status":
                        sawStatusSchema = true;
                        Assert.True(r.TryGetProperty("connected", out _));
                        Assert.True(r.TryGetProperty("port", out _));
                        Assert.True(r.TryGetProperty("resolvedPort", out _));
                        Assert.True(r.TryGetProperty("baud", out _));
                        Assert.True(r.TryGetProperty("scanHz", out _));
                        Assert.True(r.TryGetProperty("bgCaptured", out _));
                        Assert.True(r.TryGetProperty("bgProgress", out _));
                        Assert.True(r.TryGetProperty("bgCapturing", out _));
                        Assert.True(r.TryGetProperty("mountSide", out _));
                        Assert.True(r.TryGetProperty("wallWidthMm", out _));
                        Assert.True(r.TryGetProperty("wallHeightMm", out _));
                        Assert.True(r.TryGetProperty("alignStep", out _));
                        Assert.True(r.TryGetProperty("alignLockProgress", out _));
                        Assert.True(r.TryGetProperty("lastMessage", out _));
                        break;

                    case "hits":
                        sawHits = true;
                        JsonElement hit = r.GetProperty("hits")[0];
                        Assert.Equal(1, hit.GetProperty("id").GetInt32());
                        Assert.InRange(hit.GetProperty("u").GetSingle(), 0.249f, 0.251f);
                        Assert.InRange(hit.GetProperty("v").GetSingle(), 0.749f, 0.751f);
                        Assert.Equal("lidar", hit.GetProperty("source").GetString());
                        Assert.True(hit.GetProperty("timestampMs").GetInt64() > 0);
                        break;

                    case "debug_dots":
                        sawDebugDots = true;
                        Assert.True(r.GetProperty("dots").GetArrayLength() <= BridgeSession.MaxDebugDotsWire);
                        break;

                    case "ports":
                        sawPorts = true;
                        Assert.Equal("AUTO", r.GetProperty("ports")[0].GetString());
                        break;

                    case "align_event":
                        string? ev = r.GetProperty("event").GetString();
                        if (ev == "pt1_locked") { sawPt1Locked = true; }
                        if (ev == "pt2_solved") { sawPt2Solved = true; }
                        if (ev == "saved") { sawSaved = true; }
                        if (ev == "cancelled") { sawCancelled = true; }
                        break;
                }
            }

            Assert.True(sawStatusSchema);
            Assert.True(sawHits);
            Assert.True(sawDebugDots);
            Assert.True(sawPorts);
            Assert.True(sawPt1Locked);
            Assert.True(sawPt2Solved);
            Assert.True(sawSaved);
            Assert.True(sawCancelled);
        }
        finally
        {
            DisposeAll(msgs);
        }
    }

    [Fact]
    public void NdjsonProtocol_LiveBgCapture_Timeout_Cancel_AndWizardBgRollback()
    {
        string calPath = Path.Combine(_tempDir, "bg_protocol_cal.json");
        using var stdout = new MemoryStream();
        var session = new BridgeSession(stdout, calPath, serial: null, noSerial: true);
        session.Start();

        long nowMs = 1700000100000L;

        void FeedEmptyRev(float dist170, float dist180)
        {
            Span<byte> rev = stackalloc byte[32];
            int pos = 0;
            RplidarProtocol.EncodeNode(170.0f, dist170, 42, startOfScan: true, rev.Slice(pos, 5));
            pos += 5;
            RplidarProtocol.EncodeNode(180.0f, dist180, 42, startOfScan: false, rev.Slice(pos, 5));
            pos += 5;
            session.FeedRawScanBytes(rev.Slice(0, pos), nowMs++);
        }

        // Prime streaming with 2 revolutions so start_bg_capture is accepted
        FeedEmptyRev(1400f, 2000f);
        FeedEmptyRev(1400f, 2000f);

        // Standalone BG capture completes after 20 finalized revolutions and auto-saves!
        session.HandleCommandLine("""{"cmd":"start_bg_capture"}""", nowMs++);
        Assert.Equal((byte)1, session.Detector.BgCapturing);
        for (int r = 0; r < 21; r++)
        {
            FeedEmptyRev(1400f, 2000f);
        }

        Assert.Equal((byte)1, session.Detector.BgCaptured);
        Assert.Equal((byte)0, session.Detector.BgCapturing);
        Assert.True(File.Exists(calPath));
        Assert.InRange(session.Detector.BgMinDistMm[340], 1399f, 1401f);

        // Wizard BG capture captures NEW background (1800mm) then align_cancel restores 1400mm!
        session.HandleCommandLine("""{"cmd":"align_begin","aspect":1.7777778}""", nowMs++);
        session.HandleCommandLine("""{"cmd":"align_choose_mount","mountSide":0,"aspect":1.7777778}""", nowMs++);
        session.HandleCommandLine("""{"cmd":"align_start_bg"}""", nowMs++);
        for (int r = 0; r < 21; r++)
        {
            FeedEmptyRev(1800f, 2400f);
        }

        Assert.Equal(AlignStep.TouchPoint1, session.CurrentAlignStep);
        Assert.InRange(session.Detector.BgMinDistMm[340], 1799f, 1801f);

        session.HandleCommandLine("""{"cmd":"align_cancel"}""", nowMs++);
        Assert.Equal(AlignStep.None, session.CurrentAlignStep);
        Assert.InRange(session.Detector.BgMinDistMm[340], 1399f, 1401f);

        // BG capture 8.0s timeout emits bg_timeout and restores previous BG
        session.HandleCommandLine("""{"cmd":"align_begin","aspect":1.7777778}""", nowMs++);
        session.HandleCommandLine("""{"cmd":"align_choose_mount","mountSide":0,"aspect":1.7777778}""", nowMs++);
        session.HandleCommandLine("""{"cmd":"align_start_bg"}""", nowMs++);
        Assert.Equal((byte)1, session.Detector.BgCapturing);

        for (int i = 0; i < 85; i++)
        {
            session.Tick(0.1f, nowMs += 100);
        }

        Assert.Equal((byte)0, session.Detector.BgCapturing);
        Assert.Equal((byte)1, session.Detector.BgCaptured);
        Assert.InRange(session.Detector.BgMinDistMm[340], 1399f, 1401f);

        // Standalone cancel_bg_capture restores BG cleanly
        session.HandleCommandLine("""{"cmd":"align_cancel"}""", nowMs++);
        FeedEmptyRev(1400f, 2000f);
        FeedEmptyRev(1400f, 2000f);
        session.HandleCommandLine("""{"cmd":"start_bg_capture"}""", nowMs++);
        Assert.Equal((byte)1, session.Detector.BgCapturing);
        session.HandleCommandLine("""{"cmd":"cancel_bg_capture"}""", nowMs++);
        Assert.Equal((byte)0, session.Detector.BgCapturing);

        List<JsonDocument> msgs = ParseNdjsonLines(stdout);
        try
        {
            bool sawBgComplete = false;
            bool sawBgTimeout = false;
            foreach (JsonDocument d in msgs)
            {
                JsonElement r = d.RootElement;
                if (r.GetProperty("type").GetString() == "align_event")
                {
                    string? ev = r.GetProperty("event").GetString();
                    if (ev == "bg_complete") { sawBgComplete = true; }
                    if (ev == "bg_timeout") { sawBgTimeout = true; }
                }
            }

            Assert.True(sawBgComplete);
            Assert.True(sawBgTimeout);
        }
        finally
        {
            DisposeAll(msgs);
        }
    }

    [Fact]
    public void NdjsonProtocol_LiveLidarTwoPointAutoLock_FineTuneHit_AndDebugDots128Cap()
    {
        string calPath = Path.Combine(_tempDir, "live_align_cal.json");
        using var stdout = new MemoryStream();
        var session = new BridgeSession(stdout, calPath, serial: null, noSerial: true);
        session.Start();

        long nowMs = 1700000200000L;

        // Ground-truth Bottom-mount wall: Center=(0, +1050), Right=(1,0), Down=(0,-1), 3000x1687.5mm
        WallCalibration truth = WallCalibration.DefaultForMount(WallCalibration.MountBottom, 16f / 9f);
        WallCalibration.GetAlignTarget1(WallCalibration.MountBottom, out float t1u, out float t1v);
        WallCalibration.GetAlignTarget2(WallCalibration.MountBottom, out float t2u, out float t2v);
        WallCalibration.UnprojectWallToSensor(in truth, t1u, t1v, out float pt1Sx, out float pt1Sy);
        WallCalibration.UnprojectWallToSensor(in truth, t2u, t2v, out float pt2Sx, out float pt2Sy);

        static void AppendBlobPolar(List<byte> buf, float cx, float cy, bool startOfScan)
        {
            ReadOnlySpan<float> dxs = stackalloc float[] { -30f, 0f, 30f };
            Span<byte> node = stackalloc byte[5];
            for (int i = 0; i < dxs.Length; i++)
            {
                float sx = cx + dxs[i];
                float sy = cy;
                float dist = MathF.Sqrt(sx * sx + sy * sy);
                float ang = MathF.Atan2(sx, sy) * (180f / MathF.PI);
                if (ang < 0f) { ang += 360f; }

                RplidarProtocol.EncodeNode(ang, dist, 48, startOfScan && i == 0, node);
                for (int k = 0; k < 5; k++) { buf.Add(node[k]); }
            }
        }

        // Start wizard -> Choose Bottom mount -> Start BG capture -> Feed 21 empty revolutions (300 pts/rev -> tests 128-dot cap too!)
        session.HandleCommandLine("""{"cmd":"align_begin","aspect":1.7777778}""", nowMs++);
        session.HandleCommandLine("""{"cmd":"align_choose_mount","mountSide":1,"aspect":1.7777778}""", nowMs++);
        session.HandleCommandLine("""{"cmd":"align_start_bg"}""", nowMs++);

        var emptyRev = new List<byte>(300 * 5);
        Span<byte> nodeBuf = stackalloc byte[5];
        for (int k = 0; k < 300; k++)
        {
            RplidarProtocol.EncodeNode(k * (360f / 300f), 4500f, 40, k == 0, nodeBuf);
            for (int b = 0; b < 5; b++) { emptyRev.Add(nodeBuf[b]); }
        }

        byte[] emptyRevArr = emptyRev.ToArray();
        for (int r = 0; r < 21; r++)
        {
            session.FeedRawScanBytes(emptyRevArr, nowMs += 100);
        }

        Assert.Equal((byte)1, session.Detector.BgCaptured);
        Assert.Equal(AlignStep.TouchPoint1, session.CurrentAlignStep);

        // Hold ball steady at Pt1 for 11 revolutions -> auto-locks Pt1 -> TouchPoint2
        var pt1Rev = new List<byte>(64);
        AppendBlobPolar(pt1Rev, pt1Sx, pt1Sy, startOfScan: true);
        byte[] pt1Arr = pt1Rev.ToArray();
        for (int r = 0; r < 11; r++)
        {
            session.FeedRawScanBytes(pt1Arr, nowMs += 100);
        }

        Assert.Equal(AlignStep.TouchPoint2, session.CurrentAlignStep);

        // Hold ball steady at Pt2 for 11 revolutions -> auto-locks Pt2 -> solves -> FineTune
        var pt2Rev = new List<byte>(64);
        AppendBlobPolar(pt2Rev, pt2Sx, pt2Sy, startOfScan: true);
        byte[] pt2Arr = pt2Rev.ToArray();
        for (int r = 0; r < 11; r++)
        {
            session.FeedRawScanBytes(pt2Arr, nowMs += 100);
        }

        Assert.Equal(AlignStep.FineTune, session.CurrentAlignStep);
        Assert.Equal(WallCalibration.MountBottom, session.Calibration.MountSide);
        Assert.InRange(session.Calibration.WallWidthMm, 2950f, 3050f);

        // Enable debug_dots and verify cap <= 128 on a 300-point revolution, plus live LiDAR hit inside FineTune!
        session.HandleCommandLine("""{"cmd":"set_debug_dots","enabled":true}""", nowMs++);
        var hitRev = new List<byte>(2000);
        WallCalibration.UnprojectWallToSensor(in truth, 0.50f, 0.50f, out float centerSx, out float centerSy);
        AppendBlobPolar(hitRev, centerSx, centerSy, startOfScan: true);
        for (int k = 0; k < 250; k++)
        {
            RplidarProtocol.EncodeNode(k * (360f / 250f), 4500f, 40, false, nodeBuf);
            for (int b = 0; b < 5; b++) { hitRev.Add(nodeBuf[b]); }
        }

        Span<byte> flushNode = stackalloc byte[5];
        RplidarProtocol.EncodeNode(10f, 4500f, 40, true, flushNode);
        for (int b = 0; b < 5; b++) { hitRev.Add(flushNode[b]); }

        session.FeedRawScanBytes(hitRev.ToArray(), nowMs += 100);
        session.Tick(0.1f, nowMs += 100);

        session.HandleCommandLine("""{"cmd":"align_save"}""", nowMs++);
        Assert.Equal(AlignStep.None, session.CurrentAlignStep);

        List<JsonDocument> msgs = ParseNdjsonLines(stdout);
        try
        {
            bool sawLiveHit = false;
            bool sawCappedDots = false;
            foreach (JsonDocument d in msgs)
            {
                JsonElement r = d.RootElement;
                string? type = r.GetProperty("type").GetString();
                if (type == "hits")
                {
                    foreach (JsonElement hit in r.GetProperty("hits").EnumerateArray())
                    {
                        if (hit.GetProperty("u").GetSingle() is >= 0.45f and <= 0.55f &&
                            hit.GetProperty("v").GetSingle() is >= 0.45f and <= 0.55f &&
                            hit.GetProperty("source").GetString() == "lidar")
                        {
                            sawLiveHit = true;
                        }
                    }
                }
                else if (type == "debug_dots")
                {
                    int len = r.GetProperty("dots").GetArrayLength();
                    Assert.True(len <= BridgeSession.MaxDebugDotsWire);
                    if (len == BridgeSession.MaxDebugDotsWire)
                    {
                        sawCappedDots = true;
                    }
                }
            }

            Assert.True(sawLiveHit);
            Assert.True(sawCappedDots);
        }
        finally
        {
            DisposeAll(msgs);
        }
    }

    [Theory]
    [InlineData("[{\"schemaVersion\":1,\"wallWidthMm\":2400}]")]
    [InlineData("\"not-an-object\"")]
    [InlineData("{\"schemaVersion\":2,\"wallWidthMm\":2400}")]
    [InlineData("{\"schemaVersion\":\"1\",\"wallWidthMm\":2400}")]
    [InlineData("{\"schemaVersion\":1,\"mountSide\":\"Top\"}")]
    [InlineData("{\"schemaVersion\":1,\"wallWidthMm\":2400} {\"trailing\":1}")]
    public void CalibrationStorage_InvalidSchemaOrNonIntegerMountSide_RejectedCleanly(string badJson)
    {
        WallCalibration cal = WallCalibration.Default();
        string port = "AUTO";
        Assert.False(CalibrationStorage.TryParse(Encoding.UTF8.GetBytes(badJson), ref cal, ref port));
    }
}
