using System;
using System.IO;
using System.Net;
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
