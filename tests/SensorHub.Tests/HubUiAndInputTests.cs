using System;
using System.Collections.Generic;
using System.IO;
using BringEngine.Assets;
using BringEngine.Core.Handles;
using BringEngine.Core.Memory;
using BringEngine.Simulation.Input;
using SensorGame.Sdk.Wall;
using SensorHub.Core;
using SensorHub.View;
using StbImageWriteSharp;
using Xunit;

namespace SensorHub.Tests;

[Collection("NativeMemory")]
public sealed class HubUiAndInputTests : IDisposable
{
    private readonly string _tempRoot;

    public HubUiAndInputTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "SensorHubTests_UiInput_" + Guid.NewGuid().ToString("N"));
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
    public void HubVersion_Is020_AndKeeps010MinHubVersionCompatibility()
    {
        Assert.Equal("0.2.0", HubVersion.Current);
        Assert.True(HubVersion.IsVersionAtLeast(HubVersion.Current, "0.1.0"));
        Assert.True(HubVersion.IsVersionAtLeast(HubVersion.Current, "0.2.0"));
        Assert.False(HubVersion.IsVersionAtLeast(HubVersion.Current, "0.3.0"));
    }

    [Fact]
    public void Ui1_WallUiInputBridge_ClampsBackingPixelTouchCoords_ResetsOnCancelled_AndClearsWallClick()
    {
        var bridge = new WallUiInputBridge();
        const float winW = 1280f;
        const float winH = 720f;

        // Queue a LiDAR wall click first; active touch MUST supersede and clear _clickStage
        bridge.QueueWallHitClick(0.1f, 0.1f, winW, winH);

        // 1. Touch Began in backing pixels (420, 280) must NOT be multiplied by window dimensions!
        InputState rawBegan = default;
        rawBegan.TouchCount = 1;
        rawBegan.Touches[0] = new TouchPoint
        {
            Active = 1,
            Phase = TouchPhase.Began,
            X = 420f,
            Y = 280f,
        };

        InputState ui1 = bridge.BuildUiInput(in rawBegan, winW, winH);
        Assert.Equal(420f, ui1.MouseX, precision: 3);
        Assert.Equal(280f, ui1.MouseY, precision: 3);
        Assert.True(ui1.IsMouseDown(0));
        Assert.True(ui1.IsMousePressed(0));

        // 2. Touch Moved with out-of-bounds pixels clamps to [0, winW] x [0, winH]
        InputState rawMoved = default;
        rawMoved.TouchCount = 1;
        rawMoved.Touches[0] = new TouchPoint
        {
            Active = 1,
            Phase = TouchPhase.Moved,
            X = -25f,
            Y = 999f,
        };

        InputState ui2 = bridge.BuildUiInput(in rawMoved, winW, winH);
        Assert.Equal(0f, ui2.MouseX, precision: 3);
        Assert.Equal(720f, ui2.MouseY, precision: 3);
        Assert.True(ui2.IsMouseDown(0));
        Assert.False(ui2.IsMousePressed(0));

        // 3. Touch Cancelled MUST reset _wasTouchDown without firing a synthetic click release
        InputState rawCancel = default;
        rawCancel.TouchCount = 1;
        rawCancel.Touches[0] = new TouchPoint
        {
            Active = 1,
            Phase = TouchPhase.Cancelled,
            X = 420f,
            Y = 280f,
        };

        InputState ui3 = bridge.BuildUiInput(in rawCancel, winW, winH);
        Assert.False(ui3.IsMouseDown(0));
        Assert.False(ui3.IsMouseReleased(0));

        // 4. Next frame immediately has TouchPhase.Began (no idle frame!) -> MUST fire IsMousePressed(0) == true
        InputState rawBegan2 = default;
        rawBegan2.TouchCount = 1;
        rawBegan2.Touches[0] = new TouchPoint
        {
            Active = 1,
            Phase = TouchPhase.Began,
            X = 640f,
            Y = 360f,
        };

        InputState ui4 = bridge.BuildUiInput(in rawBegan2, winW, winH);
        Assert.Equal(640f, ui4.MouseX, precision: 3);
        Assert.Equal(360f, ui4.MouseY, precision: 3);
        Assert.True(ui4.IsMousePressed(0));

        // 5. Touch Ended fires clean release, and subsequent idle frame has NO ghost wall click from earlier QueueWallHitClick
        InputState rawEnded = default;
        rawEnded.TouchCount = 1;
        rawEnded.Touches[0] = new TouchPoint
        {
            Active = 1,
            Phase = TouchPhase.Ended,
            X = 640f,
            Y = 360f,
        };

        InputState ui5 = bridge.BuildUiInput(in rawEnded, winW, winH);
        Assert.False(ui5.IsMouseDown(0));
        Assert.True(ui5.IsMouseReleased(0));

        InputState idle = default;
        InputState ui6 = bridge.BuildUiInput(in idle, winW, winH);
        Assert.False(ui6.IsMouseDown(0));
        Assert.False(ui6.IsMousePressed(0));
        Assert.False(ui6.IsMouseReleased(0));
    }

    [Fact]
    public void Ui2_PendingGameplayHits_BuffersAcrossZeroSubstepHighHzFrames_AndClearsInputEdgesOnCatchUp()
    {
        string dataDir = Path.Combine(_tempRoot, "ui2_hits");
        using var refreshSvc = new CatalogRefreshService();
        using var feedbackSvc = new FeedbackClientService();
        using var pluginHost = new GamePluginHost(dataDir);

        var hub = new HubRuntimeState(
            dataDir,
            Path.Combine(dataDir, "Logs", "engine.log"),
            HubSettings.CreateDefault(),
            new HubStateData(),
            new StartupCheckReport(),
            HubVersion.DefaultCatalogUrl,
            HubVersion.DefaultFeedbackEndpointUrl,
            string.Empty,
            refreshSvc,
            feedbackSvc,
            pluginHost);

        // Simulate 144Hz render frames (dt = 1/144s < 1/60s): frames 0 & 1 execute 0 fixed substeps, frame 2 executes 1 substep
        const float fixedStep = 1f / 60f;
        const float highHzDt = 1f / 144f;
        float accum = 0f;
        var deliveredHits = new List<WallHitInput>();
        Span<WallHitInput> drainBuf = stackalloc WallHitInput[WallHitBuffer.Capacity];

        for (int renderFrame = 0; renderFrame < 3; renderFrame++)
        {
            if (renderFrame == 0)
            {
                hub.PendingGameplayHits.TryEnqueue(new WallHitInput { U = 0.25f, V = 0.30f, Source = WallHitSource.Lidar, TickOrTimestamp = 10 });
            }
            else if (renderFrame == 1)
            {
                hub.PendingGameplayHits.TryEnqueue(new WallHitInput { U = 0.75f, V = 0.60f, Source = WallHitSource.Mouse, TickOrTimestamp = 11 });
            }

            accum += highHzDt;
            int substeps = 0;
            while (accum >= fixedStep && substeps < 4)
            {
                if (substeps == 0 && !hub.PendingGameplayHits.IsEmpty)
                {
                    int n = hub.PendingGameplayHits.DrainTo(drainBuf);
                    for (int i = 0; i < n; i++)
                    {
                        deliveredHits.Add(drainBuf[i]);
                    }
                }

                accum -= fixedStep;
                substeps++;
            }

            if (renderFrame < 2)
            {
                Assert.Equal(0, substeps);
                Assert.Equal(renderFrame + 1, hub.PendingGameplayHits.Count);
            }
            else
            {
                Assert.Equal(1, substeps);
                Assert.True(hub.PendingGameplayHits.IsEmpty);
            }
        }

        // Both hits from 0-substep frames survived and drained in exact FIFO order!
        Assert.Equal(2, deliveredHits.Count);
        Assert.Equal(0.25f, deliveredHits[0].U, precision: 4);
        Assert.Equal(WallHitSource.Lidar, deliveredHits[0].Source);
        Assert.Equal(0.75f, deliveredHits[1].U, precision: 4);
        Assert.Equal(WallHitSource.Mouse, deliveredHits[1].Source);

        // Verify ClearPendingGameplayHits clears buffer on overlay/game transition
        hub.PendingGameplayHits.TryEnqueue(new WallHitInput { U = 0.5f, V = 0.5f, Source = WallHitSource.Lidar });
        Assert.Equal(1, hub.PendingGameplayHits.Count);
        hub.ClearPendingGameplayHits();
        Assert.True(hub.PendingGameplayHits.IsEmpty);

        // Verify multi-substep edge clearing preserves held keys while clearing one-shot press/release edges
        InputState substepInput = default;
        substepInput.SetKey(KeyCode.Space, true);
        substepInput.MouseButtonsDown = 1u;
        Assert.True(substepInput.IsKeyPressed(KeyCode.Space));
        Assert.True(substepInput.IsMousePressed(0));

        substepInput.BeginFrame();
        Assert.True(substepInput.IsKeyDown(KeyCode.Space));
        Assert.False(substepInput.IsKeyPressed(KeyCode.Space));
        Assert.True(substepInput.IsMouseDown(0));
        Assert.False(substepInput.IsMousePressed(0));
    }

    [Fact]
    public void Ui3_CornerMenuPreHitTest_DetectsCornerPillAndExcludesGameplayCenter()
    {
        var overlay = new CommonOverlayController();

        // InGame at 1280x720: button is TopRight offset (-20, -18), size 104x36 -> X in [1156, 1260], top-down Y in [18, 54]
        Assert.True(overlay.IsPointInCornerMenuButton(1200f, 36f, 1280f, 720f, HubScreenMode.InGame));
        Assert.False(overlay.IsPointInCornerMenuButton(640f, 360f, 1280f, 720f, HubScreenMode.InGame));
        Assert.False(overlay.IsPointInCornerMenuButton(1100f, 36f, 1280f, 720f, HubScreenMode.InGame));

        // Same button scaled proportionally on 1920x1080 (1.5x scale)
        Assert.True(overlay.IsPointInCornerMenuButton(1200f * 1.5f, 36f * 1.5f, 1920f, 1080f, HubScreenMode.InGame));
        Assert.False(overlay.IsPointInCornerMenuButton(960f, 540f, 1920f, 1080f, HubScreenMode.InGame));
    }

    [Fact]
    public unsafe void Ui6_HubThumbnailCache_Downsamples1280x720To640x360_AndFits36GamesInDefault32MiBArena()
    {
        NativeMemoryTracker.ResetStatsForTest();

        string dataDir = Path.Combine(_tempRoot, "ui6_thumbs");
        string bigThumbPath = HubStateStorage.GetThumbnailPath(dataDir, "hd-game");
        WriteSolidPng(bigThumbPath, 1280, 720, r: 40, g: 160, b: 240, a: 255);

        var testArena = LinearArena.Create(4 * 1024 * 1024, StringId.Hash("Ui6ThumbTest").Value);
        AssetRegistry assets = AssetRegistry.Create(ref testArena);
        var cache = new HubThumbnailCache();

        try
        {
            Assert.Equal((nuint)(32 * 1024 * 1024), cache.ArenaCapacityBytes);

            TextureHandle hdHandle = cache.GetOrLoad(dataDir, "hd-game", ref assets);
            Assert.True(hdHandle.IsValid);
            Assert.True(cache.TryGetCached("hd-game", out HubThumbnailInfo hdInfo));
            Assert.Equal(640, hdInfo.Width);
            Assert.Equal(360, hdInfo.Height);

            // Verify 36 games at 640x360 all fit cleanly inside default 32 MiB arena!
            var games = new List<InstalledGameRecord>(36);
            string protoPath = Path.Combine(_tempRoot, "proto_640x360.png");
            WriteSolidPng(protoPath, 640, 360, r: 100, g: 200, b: 120, a: 255);
            byte[] protoPng = File.ReadAllBytes(protoPath);

            Directory.CreateDirectory(HubStateStorage.GetThumbnailsDir(dataDir));
            for (int i = 0; i < 36; i++)
            {
                string id = $"game-{i:D2}";
                File.WriteAllBytes(HubStateStorage.GetThumbnailPath(dataDir, id), protoPng);
                games.Add(new InstalledGameRecord { Id = id, Name = $"Game {i}", Version = "1.0.0" });
            }

            cache.Invalidate();
            cache.SyncOnMainThread(dataDir, games, ref assets);

            Assert.Equal(36, cache.CachedEntryCount);
            Assert.Equal(36, assets.LiveTextureCount);
            for (int i = 0; i < 36; i++)
            {
                Assert.True(cache.TryGetCached($"game-{i:D2}", out HubThumbnailInfo info));
                Assert.True(info.IsValid);
                Assert.Equal(640, info.Width);
                Assert.Equal(360, info.Height);
            }
        }
        finally
        {
            cache.Dispose(ref assets);
            testArena.Dispose();
        }

        Assert.Equal(0UL, (ulong)NativeMemoryTracker.LiveBytes);
        Assert.Equal(0, NativeMemoryTracker.LiveBlocks);
    }

    [Fact]
    public void Ui8_HubUiController_PaginationPreventsClippedRowsAndReachesAllGames()
    {
        // At 1280x720 with 7 games -> 3 columns, 1 full row/page (3 cards/page), 3 pages covering indices [0..3), [3..6), [6..7)
        HubUiController.ComputeGridPagination(
            1280f, 720f, hasNoticeBanner: false, totalGames: 7, requestedPage: 0,
            out int cols, out _, out _, out int rowsPerPage, out int pageSize, out int pageCount, out int clampedPage, out int start0, out int end0);

        Assert.Equal(3, cols);
        Assert.Equal(1, rowsPerPage);
        Assert.Equal(3, pageSize);
        Assert.Equal(3, pageCount);
        Assert.Equal(0, clampedPage);
        Assert.Equal(0, start0);
        Assert.Equal(3, end0);

        HubUiController.ComputeGridPagination(
            1280f, 720f, hasNoticeBanner: true, totalGames: 7, requestedPage: 2,
            out _, out _, out _, out _, out _, out int pageCount2, out int clamped2, out int start2, out int end2);
        Assert.Equal(3, pageCount2);
        Assert.Equal(2, clamped2);
        Assert.Equal(6, start2);
        Assert.Equal(7, end2);

        // Out-of-range page request clamps cleanly to last page
        HubUiController.ComputeGridPagination(
            1280f, 720f, hasNoticeBanner: false, totalGames: 7, requestedPage: 99,
            out _, out _, out _, out _, out _, out _, out int clampedMax, out _, out _);
        Assert.Equal(2, clampedMax);

        // With 3 games at 1280x720 -> single page, no pagination bar needed
        HubUiController.ComputeGridPagination(
            1280f, 720f, hasNoticeBanner: false, totalGames: 3, requestedPage: 0,
            out _, out _, out _, out _, out _, out int singlePageCount, out _, out int sSingle, out int eSingle);
        Assert.Equal(1, singlePageCount);
        Assert.Equal(0, sSingle);
        Assert.Equal(3, eSingle);
    }

    [Fact]
    public void Ui14_ResolveInstalledGameDirectory_PrefersVerifiedDataDirOverSameNamedCwdFolder()
    {
        string dataDir = Path.Combine(_tempRoot, "ui14_data");
        string fakeCwd = Path.Combine(_tempRoot, "ui14_cwd");
        string slug = "target-pop";

        string installedDir = HubStateStorage.GetGameDir(dataDir, slug);
        string cwdDecoyDir = Path.Combine(fakeCwd, slug);
        Directory.CreateDirectory(installedDir);
        Directory.CreateDirectory(cwdDecoyDir);

        string originalCwd = Directory.GetCurrentDirectory();
        try
        {
            Directory.SetCurrentDirectory(fakeCwd);

            // Launcher card click MUST resolve verified <dataDir>\games\<slug>, NEVER the decoy CWD folder!
            string? resolvedLauncher = Program.ResolveInstalledGameDirectory(dataDir, slug);
            Assert.Equal(Path.GetFullPath(installedDir), resolvedLauncher);

            // Explicit CLI directory resolution still honors CWD path lookup
            string? resolvedCli = Program.ResolveGameDirectory(dataDir, slug);
            Assert.Equal(Path.GetFullPath(cwdDecoyDir), resolvedCli);
        }
        finally
        {
            Directory.SetCurrentDirectory(originalCwd);
        }
    }

    [Fact]
    public void Ui15_FeedbackModalController_ResetTransientStatus_ClearsWhenIdleAndSkipsWhileSubmitting()
    {
        var modal = new FeedbackModalController();
        var fakeResult = new FeedbackSubmitResult
        {
            Ok = true,
            FeedbackId = 42,
            HttpStatusCode = 201,
            UserMessage = "Feedback #42 sent!",
        };

        // 1. When idle: ResetTransientStatus clears both validation error and previous submit result
        modal.SetTransientStatusForTest("Title too short", fakeResult, isSubmitting: false);
        Assert.Equal("Title too short", modal.ClientValidationError);
        Assert.NotNull(modal.LastResult);

        modal.ResetTransientStatus();
        Assert.Equal(string.Empty, modal.ClientValidationError);
        Assert.Null(modal.LastResult);

        // 2. While submitting: ResetTransientStatus MUST skip without clobbering in-flight state
        modal.SetTransientStatusForTest("Pending", fakeResult, isSubmitting: true);
        modal.ResetTransientStatus();
        Assert.True(modal.IsSubmitting);
        Assert.Equal("Pending", modal.ClientValidationError);
        Assert.NotNull(modal.LastResult);

        // Reset clean
        modal.SetTransientStatusForTest(string.Empty, null, isSubmitting: false);
        modal.ResetTransientStatus();
        Assert.False(modal.IsSubmitting);
        Assert.Null(modal.LastResult);
    }

    private static void WriteSolidPng(string path, int width, int height, byte r, byte g, byte b, byte a)
    {
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        byte[] rgba = new byte[width * height * 4];
        for (int i = 0; i < width * height; i++)
        {
            rgba[i * 4 + 0] = r;
            rgba[i * 4 + 1] = g;
            rgba[i * 4 + 2] = b;
            rgba[i * 4 + 3] = a;
        }

        using var fs = File.Create(path);
        var writer = new ImageWriter();
        writer.WritePng(rgba, width, height, ColorComponents.RedGreenBlueAlpha, fs);
    }
}
