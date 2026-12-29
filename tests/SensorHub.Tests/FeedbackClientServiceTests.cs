using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SensorGame.Sdk.Wall;
using SensorHub.Core;
using Xunit;

namespace SensorHub.Tests;

public sealed class FeedbackClientServiceTests : IDisposable
{
    private readonly string _tempRoot;

    public FeedbackClientServiceTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "SensorHubTests_Feedback_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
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

    [Fact]
    public async Task Submit_201Created_ParsesFeedbackId_AndContainsNoEmailAddress()
    {
        string capturedMethod = string.Empty;
        string capturedPath = string.Empty;
        string capturedContentType = string.Empty;
        string capturedAppId = string.Empty;
        string capturedBody = string.Empty;

        using var server = new FeedbackMockServer(async (req, resp) =>
        {
            capturedMethod = req.HttpMethod;
            capturedPath = req.Url?.AbsolutePath ?? string.Empty;
            capturedContentType = req.ContentType ?? string.Empty;
            capturedAppId = req.Headers["X-App-Id"] ?? string.Empty;
            using var sr = new StreamReader(req.InputStream, Encoding.UTF8);
            capturedBody = await sr.ReadToEndAsync().ConfigureAwait(false);

            byte[] outBytes = Encoding.UTF8.GetBytes("{\"ok\":true,\"feedbackId\":7}");
            resp.StatusCode = 201;
            resp.ContentType = "application/json; charset=utf-8";
            resp.ContentLength64 = outBytes.Length;
            await resp.OutputStream.WriteAsync(outBytes).ConfigureAwait(false);
        });

        using var client = new FeedbackClientService();
        var payload = new FeedbackSubmissionRequest
        {
            Title = "Ball bounce edge calibration drift",
            Description = "Top right corner occasionally triggers 3cm below target.",
            GameId = "balloon-pop",
            GameVersion = "1.0.0",
            HubVersion = HubVersion.Current,
            Diagnostics = "hub_version=0.1.0\nlidar_status=Streaming\n",
        };

        FeedbackSubmitResult res = await client.SubmitAsync(server.BaseUrl, payload, appId: "sensor-hub-test");

        Assert.True(res.Ok);
        Assert.Equal(7, res.FeedbackId);
        Assert.Equal(201, res.HttpStatusCode);
        Assert.Equal("Feedback #7 sent!", res.UserMessage);

        Assert.Equal("POST", capturedMethod);
        Assert.Equal("/v1/feedback", capturedPath);
        Assert.StartsWith("application/json", capturedContentType, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("sensor-hub-test", capturedAppId);

        // Strict privacy assertion: zero email addresses in outgoing payload or response message
        Assert.DoesNotContain("@", capturedBody, StringComparison.Ordinal);
        Assert.DoesNotContain("@", res.UserMessage, StringComparison.Ordinal);

        using JsonDocument doc = JsonDocument.Parse(capturedBody);
        JsonElement root = doc.RootElement;
        Assert.Equal("Ball bounce edge calibration drift", root.GetProperty("title").GetString());
        Assert.Equal("Top right corner occasionally triggers 3cm below target.", root.GetProperty("description").GetString());
        Assert.Equal("balloon-pop", root.GetProperty("gameId").GetString());
        Assert.Equal("1.0.0", root.GetProperty("gameVersion").GetString());
        Assert.Equal(HubVersion.Current, root.GetProperty("hubVersion").GetString());
        Assert.Contains("lidar_status=Streaming", root.GetProperty("diagnostics").GetString());
        Assert.False(root.TryGetProperty("logText", out _));
    }

    [Fact]
    public async Task Submit_400_429_502_ReturnActionableErrorsWithoutEmailLeaks()
    {
        int mode = 400;
        using var server = new FeedbackMockServer(async (_, resp) =>
        {
            if (mode == 400)
            {
                byte[] b = Encoding.UTF8.GetBytes("{\"ok\":false,\"error\":\"Validation failed.\",\"details\":[\"description must be at least 10 characters.\"]}");
                resp.StatusCode = 400;
                resp.ContentType = "application/json";
                await resp.OutputStream.WriteAsync(b).ConfigureAwait(false);
            }
            else if (mode == 429)
            {
                byte[] b = Encoding.UTF8.GetBytes("{\"ok\":false,\"error\":\"Too many feedback submissions.\"}");
                resp.StatusCode = 429;
                resp.AddHeader("Retry-After", "45");
                resp.ContentType = "application/json";
                await resp.OutputStream.WriteAsync(b).ConfigureAwait(false);
            }
            else
            {
                byte[] b = Encoding.UTF8.GetBytes("{\"ok\":false,\"error\":\"Unable to deliver feedback right now.\"}");
                resp.StatusCode = 502;
                resp.ContentType = "application/json";
                await resp.OutputStream.WriteAsync(b).ConfigureAwait(false);
            }
        });

        using var client = new FeedbackClientService();
        var req = new FeedbackSubmissionRequest
        {
            Title = "Test feedback issue",
            Description = "Detailed reproducible description of issue.",
        };

        mode = 400;
        FeedbackSubmitResult r400 = await client.SubmitAsync(server.BaseUrl, req);
        Assert.False(r400.Ok);
        Assert.Equal(400, r400.HttpStatusCode);
        Assert.Contains("description", r400.UserMessage, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("@", r400.UserMessage, StringComparison.Ordinal);

        mode = 429;
        FeedbackSubmitResult r429 = await client.SubmitAsync(server.BaseUrl, req);
        Assert.False(r429.Ok);
        Assert.Equal(429, r429.HttpStatusCode);
        Assert.Equal(45, r429.RetryAfterSeconds);
        Assert.Contains("45s", r429.UserMessage, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("@", r429.UserMessage, StringComparison.Ordinal);

        mode = 502;
        FeedbackSubmitResult r502 = await client.SubmitAsync(server.BaseUrl, req);
        Assert.False(r502.Ok);
        Assert.Equal(502, r502.HttpStatusCode);
        Assert.Contains("unavailable", r502.UserMessage, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("@", r502.UserMessage, StringComparison.Ordinal);
    }

    [Fact]
    public unsafe void BuildDiagnosticsBundle_AttachesGameSnapshotLidarAndLast40LogLinesWhileFileIsOpen()
    {
        string logPath = Path.Combine(_tempRoot, "engine.log");
        using var liveWriter = new FileStream(logPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        using (var sw = new StreamWriter(liveWriter, Encoding.UTF8, leaveOpen: true))
        {
            for (int i = 1; i <= 60; i++)
            {
                sw.WriteLine($"[INFO] LogLineNumber={i:D2}");
            }

            sw.Flush();
        }

        WallCalibration cal = WallCalibration.Default();
        string diag = FeedbackClientService.BuildDiagnosticsBundle(
            activeGameId: "test-wall-game",
            activeGameVersion: "0.2.0",
            gameDiagnostics: "game_id=test-wall-game\ntick=420\nscore=900",
            lidarStatus: LidarConnStatus.Streaming,
            lidarPort: "COM3",
            calibration: in cal,
            bgCaptured: true,
            logFilePath: logPath,
            activeLog: null,
            maxLogLines: 40);

        Assert.Contains($"hub_version={HubVersion.Current}", diag);
        Assert.Contains("lidar_status=Streaming", diag);
        Assert.Contains("lidar_port=COM3", diag);
        Assert.Contains("active_game=test-wall-game v0.2.0", diag);
        Assert.Contains("score=900", diag);
        Assert.Contains("LogLineNumber=60", diag);
        Assert.Contains("LogLineNumber=21", diag);
        Assert.DoesNotContain("LogLineNumber=10", diag);
        Assert.DoesNotContain("@", diag, StringComparison.Ordinal);

        // Default BuildDiagnosticsBundle (omitting logFilePath/maxLogLines) stays crisp & compact
        string compactDiag = FeedbackClientService.BuildDiagnosticsBundle(
            activeGameId: "test-wall-game",
            activeGameVersion: "0.2.0",
            gameDiagnostics: "game_id=test-wall-game\ntick=420\nscore=900",
            lidarStatus: LidarConnStatus.Streaming,
            lidarPort: "COM3",
            calibration: in cal,
            bgCaptured: true);

        Assert.Contains($"hub_version={HubVersion.Current}", compactDiag);
        Assert.Contains("active_game=test-wall-game v0.2.0", compactDiag);
        Assert.Contains("score=900", compactDiag);
        Assert.DoesNotContain("--- engine_log_tail ---", compactDiag);
        Assert.True(compactDiag.Length < 1024, $"Expected compact diagnostics < 1024 chars, got {compactDiag.Length}.");
    }

    [Fact]
    public unsafe void ReadSessionLogSafe_ReadsFullMultiHundredKbLog_AndTruncatesOver512KbOnCleanLineBoundaryWithRedaction()
    {
        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string userProfileForward = userProfile.Replace('\\', '/');

        // 1. Multi-hundred-KB log (~300 KB <= 512 KB) read completely while writer holds open FileShare.ReadWrite
        string mediumLogPath = Path.Combine(_tempRoot, "engine_medium.log");
        using (var liveWriter = new FileStream(mediumLogPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
        using (var sw = new StreamWriter(liveWriter, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true), leaveOpen: true))
        {
            sw.WriteLine($"[INFO] Line=00001 path={userProfile}\\AppData\\Local\\SensorHub\\Logs\\engine.log");
            for (int i = 2; i <= 3600; i++)
            {
                sw.WriteLine($"[INFO] Line={i:D5} wall_tick={i * 10} status=OK payload=abcdefghijklmnopqrstuvwxyz0123456789");
            }

            sw.WriteLine($"[WARN] Line=03601 forward_path={userProfileForward}/SensorHub/cache utf8=caf\u00E9-\u65E5\u672C\u8A9E");
            sw.Flush();

            long mediumSize = liveWriter.Length;
            Assert.True(mediumSize > 250 * 1024 && mediumSize < FeedbackClientService.MaxLogTextLength,
                $"Expected ~300 KB test log, got {mediumSize} bytes.");

            string fullLog = FeedbackClientService.ReadSessionLogSafe(mediumLogPath, activeLog: null);
            Assert.StartsWith("[INFO] Line=00001 ", fullLog, StringComparison.Ordinal);
            Assert.Contains("[WARN] Line=03601 ", fullLog, StringComparison.Ordinal);
            Assert.Contains("utf8=caf\u00E9-\u65E5\u672C\u8A9E", fullLog, StringComparison.Ordinal);
            if (!string.IsNullOrWhiteSpace(userProfile))
            {
                Assert.DoesNotContain(userProfile, fullLog, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain(userProfileForward, fullLog, StringComparison.OrdinalIgnoreCase);
                Assert.Contains("<USER_HOME>", fullLog, StringComparison.Ordinal);
            }
        }

        // 2. Oversized log (> 512 KB, ~680 KB with multi-byte UTF-8) crops cleanly with Head + truncation marker + Tail aligned to newline + UTF-8 boundaries
        string largeLogPath = Path.Combine(_tempRoot, "engine_large.log");
        const int totalLines = 6800;
        using (var liveWriter = new FileStream(largeLogPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
        using (var sw = new StreamWriter(liveWriter, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), leaveOpen: true))
        {
            for (int i = 1; i <= totalLines; i++)
            {
                if (i == totalLines - 2)
                {
                    sw.WriteLine($"[ERROR] Line={i:D5} profile={userProfile}\\SensorHub\\games\\target-pop marker=UTF8-\u65E5\u672C\u8A9E");
                }
                else
                {
                    sw.WriteLine($"[INFO] Line={i:D5} sensor_sample=\u65E5\u672C\u8A9E-caf\u00E9 padding=0123456789abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ");
                }
            }

            sw.Flush();

            Assert.True(liveWriter.Length > FeedbackClientService.MaxLogTextLength + 100 * 1024,
                $"Expected > 612 KB test log, got {liveWriter.Length} bytes.");

            string croppedLog = FeedbackClientService.ReadSessionLogSafe(largeLogPath, activeLog: null);

            Assert.True(croppedLog.Length <= FeedbackClientService.MaxLogTextLength,
                $"Expected length <= {FeedbackClientService.MaxLogTextLength}, got {croppedLog.Length}.");
            Assert.True(croppedLog.Length > 450 * 1024,
                $"Expected substantial > 450 KB head+tail log, got {croppedLog.Length} chars.");

            // Must preserve startup head, clean middle truncation marker, and newest tail with zero UTF-8 corruption
            Assert.StartsWith("[INFO] Line=00001 ", croppedLog, StringComparison.Ordinal);
            Assert.Contains("\n... [truncated ~", croppedLog, StringComparison.Ordinal);
            Assert.Contains("KB from middle of engine.log] ...\n", croppedLog, StringComparison.Ordinal);
            Assert.DoesNotContain("\uFFFD", croppedLog, StringComparison.Ordinal);

            // Middle line omitted while head and tail lines are preserved intact with home path redacted
            Assert.DoesNotContain("[INFO] Line=01000 ", croppedLog, StringComparison.Ordinal);
            Assert.Contains($"[ERROR] Line={totalLines - 2:D5} ", croppedLog, StringComparison.Ordinal);
            Assert.Contains($"[INFO] Line={totalLines:D5} ", croppedLog, StringComparison.Ordinal);
            if (!string.IsNullOrWhiteSpace(userProfile))
            {
                Assert.DoesNotContain(userProfile, croppedLog, StringComparison.OrdinalIgnoreCase);
                Assert.Contains("<USER_HOME>", croppedLog, StringComparison.Ordinal);
            }
        }
    }

    [Fact]
    public async Task HugeEngineLogOver1Mb_CropsHeadAndTailCleanly_AndSubmitsUnder768KbEvenWithHeavyJsonEscaping()
    {
        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string hugeLogPath = Path.Combine(_tempRoot, "engine_huge_1_5mb.log");

        // Write a >1.4 MB realistic engine.log (15,000 lines) with startup GPU/WallPulse/LiDAR lines + middle traffic + final bug lines
        const int totalLines = 15000;
        using (var fs = new FileStream(hugeLogPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
        using (var sw = new StreamWriter(fs, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), leaveOpen: true))
        {
            sw.WriteLine("[INFO] Line=00001 SensorHub v0.1.0 startup GPU=Vulkan WallPulse=3200x2000mm LiDAR=COM3");
            sw.WriteLine($"[INFO] Line=00002 DataDir={userProfile}\\AppData\\Local\\SensorHub\\Logs");
            for (int i = 3; i < totalLines; i++)
            {
                sw.WriteLine($"[INFO] Line={i:D5} frame_stats=60.0fps entities=128 wall_hits=3 payload=0123456789abcdefghijklmnopqrstuvwxyz");
            }

            sw.WriteLine($"[ERROR] Line={totalLines:D5} CrashNearEnd path={userProfile}\\SensorHub\\target-pop final_marker=BUG_HERE");
            sw.Flush();

            Assert.True(fs.Length > 1024 * 1024, $"Expected > 1 MB engine.log, got {fs.Length} bytes.");
        }

        string cropped = ReadSessionLogForTest(hugeLogPath);
        Assert.True(cropped.Length <= FeedbackClientService.MaxLogTextLength,
            $"Cropped log exceeded 512 KB: {cropped.Length} chars.");
        Assert.True(cropped.Length > 470 * 1024,
            $"Expected ~492 KB head+tail log, got {cropped.Length} chars.");
        Assert.StartsWith("[INFO] Line=00001 SensorHub v0.1.0 startup GPU=Vulkan", cropped, StringComparison.Ordinal);
        Assert.Contains("\n... [truncated ~", cropped, StringComparison.Ordinal);
        Assert.Contains("KB from middle of engine.log] ...\n[INFO] Line=", cropped, StringComparison.Ordinal);
        Assert.DoesNotContain("[INFO] Line=05000 ", cropped, StringComparison.Ordinal);
        Assert.Contains($"[ERROR] Line={totalLines:D5} CrashNearEnd", cropped, StringComparison.Ordinal);
        Assert.Contains("final_marker=BUG_HERE", cropped, StringComparison.Ordinal);
        Assert.DoesNotContain("\uFFFD", cropped, StringComparison.Ordinal);
        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            Assert.DoesNotContain(userProfile, cropped, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("<USER_HOME>", cropped, StringComparison.Ordinal);
        }

        // Submit the >1 MB cropped log to a mock server enforcing a strict 768 KB body cap (413 if exceeded)
        int lastCapturedBytes = 0;
        string lastCapturedBody = string.Empty;
        using var server = new FeedbackMockServer(async (req, resp) =>
        {
            using var ms = new MemoryStream();
            await req.InputStream.CopyToAsync(ms).ConfigureAwait(false);
            byte[] raw = ms.ToArray();
            lastCapturedBytes = raw.Length;
            if (raw.Length > FeedbackClientService.MaxPayloadUtf8Bytes)
            {
                byte[] errBytes = Encoding.UTF8.GetBytes("{\"ok\":false,\"error\":\"Payload too large\"}");
                resp.StatusCode = 413;
                resp.ContentType = "application/json";
                await resp.OutputStream.WriteAsync(errBytes).ConfigureAwait(false);
                return;
            }

            lastCapturedBody = Encoding.UTF8.GetString(raw);
            byte[] okBytes = Encoding.UTF8.GetBytes("{\"ok\":true,\"feedbackId\":777}");
            resp.StatusCode = 201;
            resp.ContentType = "application/json; charset=utf-8";
            await resp.OutputStream.WriteAsync(okBytes).ConfigureAwait(false);
        });

        using var client = new FeedbackClientService();
        WallCalibration cal = WallCalibration.Default();
        string diag = BuildCompactDiagnosticsForTest(
            "target-pop", "0.1.0", "score=550\nhits=3", LidarConnStatus.Streaming, "COM3", in cal, bgCaptured: true);

        FeedbackSubmitResult res1 = await client.SubmitAsync(server.BaseUrl, new FeedbackSubmissionRequest
        {
            Title = "Huge 1.5MB log submission test",
            Description = "Submitting cropped >1 MB engine.log must always succeed without 413.",
            GameId = "target-pop",
            GameVersion = "0.1.0",
            HubVersion = HubVersion.Current,
            Diagnostics = diag,
            LogText = cropped,
        });

        Assert.True(res1.Ok);
        Assert.Equal(201, res1.HttpStatusCode);
        Assert.Equal(777, res1.FeedbackId);
        Assert.True(lastCapturedBytes <= FeedbackClientService.MaxPayloadUtf8Bytes);
        using (JsonDocument d1 = JsonDocument.Parse(lastCapturedBody))
        {
            string? sentLog = d1.RootElement.GetProperty("logText").GetString();
            Assert.NotNull(sentLog);
            Assert.Contains("SensorHub v0.1.0 startup GPU=Vulkan", sentLog);
            Assert.Contains("KB from middle of engine.log] ...", sentLog);
            Assert.Contains("final_marker=BUG_HERE", sentLog);
        }

        // Now stress-test heavy JSON escaping (<, >, \, ") where 500 KB of chars would expand to >2 MB raw JSON
        var escapeHeavy = new StringBuilder(500 * 1024);
        escapeHeavy.Append("[INFO] EscapeHead start=OK\n");
        string heavyLine = "[WARN] <tag attr=\"val\\path\">&<node=\"x\\y\"><<>>\\\"\\\"<<>>\n";
        while (escapeHeavy.Length < 480 * 1024)
        {
            escapeHeavy.Append(heavyLine);
        }

        escapeHeavy.Append("[ERROR] EscapeTail end=OK");

        FeedbackSubmitResult res2 = await client.SubmitAsync(server.BaseUrl, new FeedbackSubmissionRequest
        {
            Title = "Heavy JSON escaping auto-shrink test",
            Description = "Even when JSON escaping expands a 500 KB log past 768 KB, SubmitAsync auto-shrinks cleanly.",
            Diagnostics = diag,
            LogText = escapeHeavy.ToString(),
        });

        Assert.True(res2.Ok);
        Assert.Equal(201, res2.HttpStatusCode);
        Assert.True(lastCapturedBytes <= FeedbackClientService.MaxPayloadUtf8Bytes,
            $"Auto-shrunk JSON payload must stay <= 768 KB, got {lastCapturedBytes} bytes.");
        using (JsonDocument d2 = JsonDocument.Parse(lastCapturedBody))
        {
            string? shrunkLog = d2.RootElement.GetProperty("logText").GetString();
            Assert.NotNull(shrunkLog);
            Assert.True(shrunkLog!.Length > 100 * 1024, $"Expected proportional shrink keeping >100 KB, got {shrunkLog.Length}.");
            Assert.Contains("[INFO] EscapeHead start=OK", shrunkLog);
            Assert.Contains("[ERROR] EscapeTail end=OK", shrunkLog);
        }
    }

    [Fact]
    public async Task SubmitAsync_SendsFullLogTextUpTo512KbAlongsideDiagnostics_AndParses201FeedbackId()
    {
        byte[] capturedRawBytes = Array.Empty<byte>();
        string capturedBody = string.Empty;

        using var server = new FeedbackMockServer(async (req, resp) =>
        {
            using var ms = new MemoryStream();
            await req.InputStream.CopyToAsync(ms).ConfigureAwait(false);
            capturedRawBytes = ms.ToArray();
            capturedBody = Encoding.UTF8.GetString(capturedRawBytes);

            byte[] outBytes = Encoding.UTF8.GetBytes("{\"ok\":true,\"feedbackId\":123}");
            resp.StatusCode = 201;
            resp.ContentType = "application/json; charset=utf-8";
            resp.ContentLength64 = outBytes.Length;
            await resp.OutputStream.WriteAsync(outBytes).ConfigureAwait(false);
        });

        // Build ~500 KB session log (just under 512 KB cap) using LF line endings
        var logBuilder = new StringBuilder(512 * 1024);
        logBuilder.Append("[INFO] SessionStart hub=0.1.0\n");
        int lineNum = 1;
        while (logBuilder.Length < 495 * 1024)
        {
            if (lineNum == 2500)
            {
                logBuilder.Append("[WARN] Lidar frame jitter spike delta_ms=19.4\n");
            }
            else if (lineNum == 5000)
            {
                logBuilder.Append("[ERROR] Shader fallback triggered on target-pop\n");
            }
            else
            {
                logBuilder.Append($"[INFO] Tick={lineNum:D6} hits=2 fps=60.0 payload=0123456789abcdef0123456789abcdef0123456789\n");
            }

            lineNum++;
        }

        logBuilder.Append("[INFO] SessionEnd final_tick=999999");
        string fullSessionLog = logBuilder.ToString();
        Assert.True(fullSessionLog.Length > 495 * 1024 && fullSessionLog.Length <= FeedbackClientService.MaxLogTextLength);

        WallCalibration cal = WallCalibration.Default();
        string compactDiagnostics = BuildCompactDiagnosticsForTest(
            activeGameId: "target-pop",
            activeGameVersion: "0.1.0",
            gameDiagnostics: "game_id=target-pop\ntick=999999\nscore=1200",
            lidarStatus: LidarConnStatus.Streaming,
            lidarPort: "COM4",
            calibration: in cal,
            bgCaptured: true);

        using var client = new FeedbackClientService();
        var req = new FeedbackSubmissionRequest
        {
            Title = "Full session log attachment verification",
            Description = "Sending crisp diagnostics alongside a ~500 KB engine.log payload.",
            GameId = "target-pop",
            GameVersion = "0.1.0",
            HubVersion = HubVersion.Current,
            Diagnostics = compactDiagnostics,
            LogText = fullSessionLog,
        };

        FeedbackSubmitResult res = await client.SubmitAsync(server.BaseUrl, req, appId: "sensor-hub-test");

        Assert.True(res.Ok);
        Assert.Equal(123, res.FeedbackId);
        Assert.Equal(201, res.HttpStatusCode);
        Assert.Equal("Feedback #123 sent!", res.UserMessage);

        Assert.True(capturedRawBytes.Length > 495 * 1024, $"Expected > 495 KB JSON payload, got {capturedRawBytes.Length} bytes.");
        Assert.True(capturedRawBytes.Length <= FeedbackClientService.MaxPayloadUtf8Bytes,
            $"Expected payload <= {FeedbackClientService.MaxPayloadUtf8Bytes} bytes, got {capturedRawBytes.Length} bytes.");
        Assert.DoesNotContain("@", capturedBody, StringComparison.Ordinal);

        using JsonDocument doc = JsonDocument.Parse(capturedBody);
        JsonElement root = doc.RootElement;
        string? receivedDiag = root.GetProperty("diagnostics").GetString();
        string? receivedLog = root.GetProperty("logText").GetString();

        Assert.NotNull(receivedDiag);
        Assert.NotNull(receivedLog);
        Assert.Contains("active_game=target-pop v0.1.0", receivedDiag);
        Assert.Contains("score=1200", receivedDiag);
        Assert.DoesNotContain("--- engine_log_tail ---", receivedDiag);

        Assert.Equal(fullSessionLog, receivedLog);
        Assert.Contains("[INFO] SessionStart hub=0.1.0", receivedLog);
        Assert.Contains("[WARN] Lidar frame jitter spike delta_ms=19.4", receivedLog);
        Assert.Contains("[ERROR] Shader fallback triggered on target-pop", receivedLog);
        Assert.Contains("[INFO] SessionEnd final_tick=999999", receivedLog);

        // Also confirm SerializePayloadBounded caps oversized >512 KB LogText cleanly on line boundary and within 768 KB
        string oversizedLog = fullSessionLog + "\n" + fullSessionLog;
        byte[] bounded = FeedbackClientService.SerializePayloadBounded(new FeedbackSubmissionRequest
        {
            Title = "Oversized log cap check",
            Description = "Ensuring oversized LogText is trimmed from the front on a newline boundary.",
            Diagnostics = compactDiagnostics,
            LogText = oversizedLog,
        });
        Assert.True(bounded.Length <= FeedbackClientService.MaxPayloadUtf8Bytes);
        using JsonDocument boundedDoc = JsonDocument.Parse(bounded);
        string? boundedLog = boundedDoc.RootElement.GetProperty("logText").GetString();
        Assert.NotNull(boundedLog);
        Assert.True(boundedLog!.Length <= FeedbackClientService.MaxLogTextLength);
        Assert.StartsWith("[", boundedLog, StringComparison.Ordinal);
        Assert.EndsWith("[INFO] SessionEnd final_tick=999999", boundedLog, StringComparison.Ordinal);
    }

    [Fact]
    public async Task BuildFeedbackPostUrl_NormalizesBaseAndFullUrls_AndDefaultSettingMatchesLiveWorker()
    {
        const string expectedDefault = "https://sensor-games-feedback.bratyxd.workers.dev/v1/feedback";

        HubSettings defaults = HubSettings.CreateDefault();
        Assert.Equal(expectedDefault, defaults.FeedbackEndpointUrl);
        Assert.Equal(expectedDefault, defaults.ResolveFeedbackEndpointUrl());

        Assert.Equal(expectedDefault, FeedbackClientService.BuildFeedbackPostUrl("https://sensor-games-feedback.bratyxd.workers.dev"));
        Assert.Equal(expectedDefault, FeedbackClientService.BuildFeedbackPostUrl("https://sensor-games-feedback.bratyxd.workers.dev/"));
        Assert.Equal(expectedDefault, FeedbackClientService.BuildFeedbackPostUrl("https://sensor-games-feedback.bratyxd.workers.dev/v1/feedback"));
        Assert.Equal(expectedDefault, FeedbackClientService.BuildFeedbackPostUrl("https://sensor-games-feedback.bratyxd.workers.dev/v1/feedback/"));
        Assert.Equal(expectedDefault, FeedbackClientService.BuildFeedbackPostUrl("https://sensor-games-feedback.bratyxd.workers.dev/v1/feedback/v1/feedback"));

        // Verify live HTTP POST hits exact /v1/feedback whether given base URL or full /v1/feedback URL
        string lastPath = string.Empty;
        using var server = new FeedbackMockServer(async (req, resp) =>
        {
            lastPath = req.Url?.AbsolutePath ?? string.Empty;
            byte[] okBytes = Encoding.UTF8.GetBytes("{\"ok\":true,\"feedbackId\":42}");
            resp.StatusCode = 201;
            resp.ContentType = "application/json";
            await resp.OutputStream.WriteAsync(okBytes).ConfigureAwait(false);
        });

        using var client = new FeedbackClientService();
        var req = new FeedbackSubmissionRequest
        {
            Title = "URL normalization test",
            Description = "Testing both base URL and full /v1/feedback URL.",
        };

        FeedbackSubmitResult rBase = await client.SubmitAsync(server.BaseUrl, req);
        Assert.True(rBase.Ok);
        Assert.Equal("/v1/feedback", lastPath);

        FeedbackSubmitResult rFull = await client.SubmitAsync(server.BaseUrl + "/v1/feedback", req);
        Assert.True(rFull.Ok);
        Assert.Equal("/v1/feedback", lastPath);
    }

    [Fact]
    public async Task Core7_HttpIoExceptionTimeoutCancellationDisposed_AndOversizedErrorBody_HandledSafely()
    {
        var req = new FeedbackSubmissionRequest
        {
            Title = "Resilience test title",
            Description = "Testing IOException, timeout, cancellation, disposed client, and >64KB error bodies.",
        };

        // 1. IOException (base of HttpIOException in .NET 8+)
        using (var ioHttp = new HttpClient(new FaultInjectingHttpHandler((_, _) => throw new IOException("Simulated stream reset"))))
        using (var client = new FeedbackClientService(ioHttp))
        {
            FeedbackSubmitResult res = await client.SubmitAsync("https://example.invalid", req);
            Assert.False(res.Ok);
            Assert.Equal(0, res.HttpStatusCode);
            Assert.Contains("Network I/O error", res.UserMessage, StringComparison.OrdinalIgnoreCase);
        }

        // 2. HttpIOException specifically
        using (var httpIoHttp = new HttpClient(new FaultInjectingHttpHandler((_, _) =>
            throw new System.Net.Http.HttpIOException(System.Net.Http.HttpRequestError.ResponseEnded, "Premature response end"))))
        using (var client = new FeedbackClientService(httpIoHttp))
        {
            FeedbackSubmitResult res = await client.SubmitAsync("https://example.invalid", req);
            Assert.False(res.Ok);
            Assert.Equal(0, res.HttpStatusCode);
            Assert.Contains("Network I/O error", res.UserMessage, StringComparison.OrdinalIgnoreCase);
        }

        // 3. Timeout (TaskCanceledException when caller token is NOT cancelled)
        using (var timeoutHttp = new HttpClient(new FaultInjectingHttpHandler((_, _) =>
            throw new TaskCanceledException("Simulated HTTP client timeout"))))
        using (var client = new FeedbackClientService(timeoutHttp))
        {
            FeedbackSubmitResult res = await client.SubmitAsync("https://example.invalid", req);
            Assert.False(res.Ok);
            Assert.Contains("timed out", res.UserMessage, StringComparison.OrdinalIgnoreCase);
        }

        // 4. Explicit caller cancellation
        using (var cancelHttp = new HttpClient(new FaultInjectingHttpHandler(async (_, ct) =>
        {
            await Task.Delay(5000, ct).ConfigureAwait(false);
            return new HttpResponseMessage(HttpStatusCode.OK);
        })))
        using (var client = new FeedbackClientService(cancelHttp))
        using (var cts = new CancellationTokenSource())
        {
            cts.Cancel();
            FeedbackSubmitResult res = await client.SubmitAsync("https://example.invalid", req, ct: cts.Token);
            Assert.False(res.Ok);
            Assert.Contains("cancelled", res.UserMessage, StringComparison.OrdinalIgnoreCase);
        }

        // 5. Disposed client returns retryable error cleanly without throwing ObjectDisposedException
        var disposedClient = new FeedbackClientService();
        disposedClient.Dispose();
        FeedbackSubmitResult disposedRes = await disposedClient.SubmitAsync("https://example.invalid", req);
        Assert.False(disposedRes.Ok);
        Assert.Contains("closed", disposedRes.UserMessage, StringComparison.OrdinalIgnoreCase);

        // 6. Oversized >64 KB error response body is capped strictly to MaxResponseBodyBytes
        int streamBytesRead = 0;
        using (var bigBodyHttp = new HttpClient(new FaultInjectingHttpHandler((_, _) =>
        {
            var resp = new HttpResponseMessage(HttpStatusCode.BadGateway)
            {
                Content = new StreamContent(new CountingZeroStream(512 * 1024, n => streamBytesRead += n)),
            };
            return Task.FromResult(resp);
        })))
        using (var client = new FeedbackClientService(bigBodyHttp))
        {
            FeedbackSubmitResult res = await client.SubmitAsync("https://example.invalid", req);
            Assert.False(res.Ok);
            Assert.Equal(502, res.HttpStatusCode);
            Assert.True(streamBytesRead <= FeedbackClientService.MaxResponseBodyBytes,
                $"Response read must be capped at {FeedbackClientService.MaxResponseBodyBytes}B, got {streamBytesRead}B.");
        }
    }

    [Fact]
    public unsafe void Core7_ReadLogTailSafeOver32Kb_EscapedPathRedaction_AndSingleGiganticLineWithoutNewlines()
    {
        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string escapedProfile = userProfile.Replace("\\", "\\\\");
        string forwardProfile = userProfile.Replace('\\', '/');

        // 1. JSON-escaped double-backslash path redaction
        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            string rawJson = $"{{\"p1\":\"{escapedProfile}\\\\SensorHub\\\\engine.log\",\"p2\":\"{userProfile}\\a\",\"p3\":\"{forwardProfile}/b\"}}";
            string redacted = FeedbackClientService.RedactUserHomePaths(rawJson);
            Assert.DoesNotContain(userProfile, redacted, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(escapedProfile, redacted, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(forwardProfile, redacted, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("<USER_HOME>", redacted, StringComparison.Ordinal);
        }

        // 2. ReadLogTailSafe on >48 KB multi-byte UTF-8 log discards leading partial line AND redacts paths
        string bigTailLog = Path.Combine(_tempRoot, "tail_over_32kb.log");
        using (var sw = new StreamWriter(bigTailLog, append: false, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)))
        {
            for (int i = 1; i <= 700; i++)
            {
                sw.WriteLine($"[INFO] TailLine={i:D4} utf8=\u65E5\u672C\u8A9E-caf\u00E9 jsonPath=\"{escapedProfile}\\\\SensorHub\" payload=0123456789abcdefghijklmnopqrstuvwxyz");
            }
        }

        Assert.True(new FileInfo(bigTailLog).Length > 48 * 1024);
        string tail = FeedbackClientService.ReadLogTailSafe(bigTailLog, maxLines: 5000);
        Assert.StartsWith("[INFO] TailLine=", tail, StringComparison.Ordinal);
        Assert.Contains("[INFO] TailLine=0700 ", tail, StringComparison.Ordinal);
        Assert.DoesNotContain("\uFFFD", tail, StringComparison.Ordinal);
        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            Assert.DoesNotContain(escapedProfile, tail, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("<USER_HOME>", tail, StringComparison.Ordinal);
        }

        // 3. Single gigantic line (>600 KB) with ZERO newlines + small maxChars (< 512)
        string singleLineLog = Path.Combine(_tempRoot, "single_gigantic_line.log");
        var sb = new StringBuilder(620 * 1024);
        sb.Append("HEAD_MARKER_");
        while (sb.Length < 600 * 1024)
        {
            sb.Append("ABC\u65E5\u672C\u8A9E0123456789");
        }

        sb.Append("_TAIL_MARKER");
        File.WriteAllText(singleLineLog, sb.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        string readFullCap = FeedbackClientService.ReadSessionLogSafe(singleLineLog, activeLog: null, maxChars: FeedbackClientService.MaxLogTextLength);
        Assert.True(readFullCap.Length <= FeedbackClientService.MaxLogTextLength);
        Assert.StartsWith("HEAD_MARKER_", readFullCap, StringComparison.Ordinal);
        Assert.EndsWith("_TAIL_MARKER", readFullCap, StringComparison.Ordinal);
        Assert.DoesNotContain("\uFFFD", readFullCap, StringComparison.Ordinal);

        string readSmallCap = FeedbackClientService.ReadSessionLogSafe(singleLineLog, activeLog: null, maxChars: 256);
        Assert.True(readSmallCap.Length > 0 && readSmallCap.Length <= 256);
        Assert.EndsWith("_TAIL_MARKER", readSmallCap, StringComparison.Ordinal);
        Assert.DoesNotContain("\uFFFD", readSmallCap, StringComparison.Ordinal);

        byte[] serialized = FeedbackClientService.SerializePayloadBounded(new FeedbackSubmissionRequest
        {
            Title = "Single line log test",
            Description = "Ensuring single gigantic line without newlines serializes within 768 KB.",
            LogText = readFullCap,
        });
        Assert.True(serialized.Length <= FeedbackClientService.MaxPayloadUtf8Bytes);
    }

    private static unsafe string ReadSessionLogForTest(string logFilePath)
        => FeedbackClientService.ReadSessionLogSafe(logFilePath, activeLog: null);

    private static unsafe string BuildCompactDiagnosticsForTest(
        string activeGameId,
        string activeGameVersion,
        string gameDiagnostics,
        LidarConnStatus lidarStatus,
        string lidarPort,
        in WallCalibration calibration,
        bool bgCaptured)
    {
        return FeedbackClientService.BuildDiagnosticsBundle(
            activeGameId: activeGameId,
            activeGameVersion: activeGameVersion,
            gameDiagnostics: gameDiagnostics,
            lidarStatus: lidarStatus,
            lidarPort: lidarPort,
            calibration: in calibration,
            bgCaptured: bgCaptured);
    }
}

internal sealed class FeedbackMockServer : IDisposable
{
    private readonly HttpListener _listener;
    private readonly Func<HttpListenerRequest, HttpListenerResponse, Task> _handler;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _task;

    public string BaseUrl { get; }

    public FeedbackMockServer(Func<HttpListenerRequest, HttpListenerResponse, Task> handler)
    {
        _handler = handler;
        int port = GetFreePort();
        BaseUrl = $"http://127.0.0.1:{port}";
        _listener = new HttpListener();
        _listener.Prefixes.Add(BaseUrl + "/");
        _listener.Start();
        _task = Task.Run(() => LoopAsync(_cts.Token));
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            HttpListenerContext ctx;
            try
            {
                ctx = await _listener.GetContextAsync().ConfigureAwait(false);
            }
            catch
            {
                break;
            }

            try
            {
                await _handler(ctx.Request, ctx.Response).ConfigureAwait(false);
            }
            finally
            {
                ctx.Response.Close();
            }
        }
    }

    private static int GetFreePort()
    {
        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        return ((IPEndPoint)l.LocalEndpoint).Port;
    }

    public void Dispose()
    {
        _cts.Cancel();
        try
        {
            _listener.Stop();
            _listener.Close();
        }
        catch
        {
        }

        try
        {
            _task.Wait(TimeSpan.FromSeconds(2));
        }
        catch
        {
        }

        _cts.Dispose();
    }
}

internal sealed class FaultInjectingHttpHandler : HttpMessageHandler
{
    private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _handler;

    public FaultInjectingHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
    {
        _handler = handler;
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        => _handler(request, cancellationToken);
}

internal sealed class CountingZeroStream : Stream
{
    private readonly int _totalLength;
    private readonly Action<int> _onRead;
    private int _position;

    public CountingZeroStream(int totalLength, Action<int> onRead)
    {
        _totalLength = totalLength;
        _onRead = onRead;
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => _totalLength;
    public override long Position { get => _position; set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override int Read(byte[] buffer, int offset, int count)
    {
        int remaining = _totalLength - _position;
        if (remaining <= 0)
        {
            return 0;
        }

        int n = Math.Min(count, remaining);
        Array.Fill(buffer, (byte)'X', offset, n);
        _position += n;
        _onRead(n);
        return n;
    }
}
