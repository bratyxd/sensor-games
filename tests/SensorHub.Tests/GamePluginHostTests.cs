using System;
using System.IO;
using BringEngine.Assets.Bundles;
using BringEngine.Audio;
using BringEngine.Core.Handles;
using BringEngine.Core.Logging;
using BringEngine.Core.Math;
using BringEngine.Core.Memory;
using BringEngine.Rendering;
using BringEngine.Simulation.Scenes;
using BringEngine.Simulation.World;
using SensorGame.Sdk.Contracts;
using SensorGame.Sdk.Debug;
using SensorGame.Sdk.Wall;
using SensorHub.Core;
using Xunit;

namespace SensorHub.Tests;

/// <summary>
/// Minimal valid <see cref="ISensorGamePlugin"/> implementation used to test <see cref="GamePluginHost"/>
/// shadow-copying, collectible <see cref="System.Runtime.Loader.AssemblyLoadContext"/> loading/unloading,
/// zero native leaks, and fault isolation.
/// </summary>
public sealed class MockSensorGamePlugin : ISensorGamePlugin
{
    private ulong _tick;
    private long _score;
    private int _hitsTotal;
    private bool _shutdownCalled;

    public SensorGameManifest GetMetadata() => new SensorGameManifest
    {
        Id = "mock-wall-game",
        Name = "Mock Wall Game",
        Version = "0.1.0",
        Description = "Unit test plugin",
        EntryType = typeof(MockSensorGamePlugin).FullName + ", MockWallGame",
        MinHubVersion = "0.1.0",
    };

    public unsafe bool Initialize(in SensorGameHostContext host, string gameRootDir)
    {
        _tick = 0;
        _score = 0;
        _hitsTotal = 0;
        _shutdownCalled = false;
        return !string.IsNullOrEmpty(gameRootDir) && host.Allocators != null && host.Scenes != null && host.Bundles != null;
    }

    public void StepFixed(in SensorGameFrameInput input, float dt)
    {
        _tick++;
        ReadOnlySpan<WallHitInput> hits = input.Hits;
        for (int i = 0; i < hits.Length; i++)
        {
            _hitsTotal++;
            _score += 100;
        }
    }

    public void ViewSync(in SensorGameHostContext host, float alpha)
    {
    }

    public void ExtractRender(in SensorGameHostContext host, float alpha)
    {
    }

    public bool TryGetMetric(ReadOnlySpan<char> field, out double value)
    {
        if (field.SequenceEqual("tick")) { value = _tick; return true; }
        if (field.SequenceEqual("score")) { value = _score; return true; }
        if (field.SequenceEqual("hits_total")) { value = _hitsTotal; return true; }
        if (field.SequenceEqual("shutdown")) { value = _shutdownCalled ? 1.0 : 0.0; return true; }
        value = 0.0;
        return false;
    }

    public int WriteDiagnostics(Span<char> destination)
    {
        return DiagnosticsFormatter.FormatSnapshot(
            destination,
            "mock-wall-game",
            "0.1.0",
            seed: 42UL,
            tick: _tick,
            phase: "Playing",
            score: _score,
            entityCount: 1,
            ReadOnlySpan<WallHitInput>.Empty);
    }

    public void Shutdown(in SensorGameHostContext host)
    {
        _shutdownCalled = true;
    }
}

[CollectionDefinition("NativeMemory", DisableParallelization = true)]
public sealed class NativeMemoryTestCollection
{
}

public sealed class FaultingSensorGamePlugin : ISensorGamePlugin
{
    public SensorGameManifest GetMetadata() => new SensorGameManifest
    {
        Id = "faulting-wall-game",
        Name = "Faulting Wall Game",
        Version = "0.1.0",
        Description = "Throws on StepFixed to verify Hub fault isolation",
        EntryType = typeof(FaultingSensorGamePlugin).FullName + ", FaultingWallGame",
        MinHubVersion = "0.1.0",
    };

    public bool Initialize(in SensorGameHostContext host, string gameRootDir) => true;

    public void StepFixed(in SensorGameFrameInput input, float dt)
        => throw new InvalidOperationException("Simulated plugin gameplay crash.");

    public void ViewSync(in SensorGameHostContext host, float alpha) { }

    public void ExtractRender(in SensorGameHostContext host, float alpha) { }

    public bool TryGetMetric(ReadOnlySpan<char> field, out double value)
    {
        value = 0;
        return false;
    }

    public int WriteDiagnostics(Span<char> destination) => 0;

    public void Shutdown(in SensorGameHostContext host) { }
}

public sealed class AudioLeakingFailInitPlugin : ISensorGamePlugin
{
    public SensorGameManifest GetMetadata() => new SensorGameManifest
    {
        Id = "audio-fail-init",
        Name = "Audio Fail Init",
        Version = "0.1.0",
        Description = "Loads PCM audio clips then returns false from Initialize without unloading them",
        EntryType = typeof(AudioLeakingFailInitPlugin).FullName + ", AudioFailInit",
        MinHubVersion = "0.1.0",
    };

    public unsafe bool Initialize(in SensorGameHostContext host, string gameRootDir)
    {
        if (host.Audio != null)
        {
            float[] samples = new float[2048 * 2];
            fixed (float* ptr = samples)
            {
                AudioSystem.CreateClipFromPcm(host.Audio, ptr, 2048, 2, 48000, StringId.Hash("leak_clip_1"));
                AudioSystem.CreateClipFromPcm(host.Audio, ptr, 2048, 2, 48000, StringId.Hash("leak_clip_2"));
                AudioSystem.CreateClipFromPcm(host.Audio, ptr, 2048, 2, 48000, StringId.Hash("leak_clip_3"));
            }
        }

        // Simulate failure after loading clips (like TargetPop failing SceneSystem.LoadScene after loading 7 SFX)
        return false;
    }

    public void StepFixed(in SensorGameFrameInput input, float dt) { }
    public void ViewSync(in SensorGameHostContext host, float alpha) { }
    public void ExtractRender(in SensorGameHostContext host, float alpha) { }
    public bool TryGetMetric(ReadOnlySpan<char> field, out double value) { value = 0; return false; }
    public int WriteDiagnostics(Span<char> destination) => 0;
    public void Shutdown(in SensorGameHostContext host) { /* Intentionally does NOT unload clips */ }
}

public sealed unsafe class ThrowingMultiScenePlugin : ISensorGamePlugin
{
    public SensorGameManifest GetMetadata() => new SensorGameManifest
    {
        Id = "throwing-multi-scene",
        Name = "Throwing Multi Scene",
        Version = "0.1.0",
        Description = "Loads 2 additive scenes + bundle where scene 2 OnUnload throws",
        EntryType = typeof(ThrowingMultiScenePlugin).FullName + ", ThrowingMultiScene",
        MinHubVersion = "0.1.0",
    };

    private static void LoadBundle(ref BundleLoadContext ctx)
    {
        _ = ctx.BundleArena->Alloc<byte>(4096, 16);
    }

    private static void LoadSceneNormal(ref SceneContext ctx)
    {
        _ = ctx.SceneArena->Alloc<byte>(8192, 16);
        EntitySystem.Spawn(ref ctx.WorldRef.Entities, ctx.Scene);
    }

    private static void UnloadSceneThrows(ref SceneContext ctx)
    {
        throw new InvalidOperationException("Simulated throwing scene OnUnload.");
    }

    public bool Initialize(in SensorGameHostContext host, string gameRootDir)
    {
        if (host.Scenes == null || host.Bundles == null || host.Allocators == null ||
            host.World == null || host.EngineAllocators == null)
        {
            return false;
        }

        BundleId bundle = BundleSystem.Register(
            ref *host.Bundles,
            "shared_test_bundle",
            arenaCapacityBytes: 64 * 1024,
            loaderFunc: &LoadBundle);

        ReadOnlySpan<BundleId> reqBundles = stackalloc BundleId[] { bundle };

        SceneSystem.RegisterScene(
            ref *host.Scenes,
            ref host.Allocators->Persistent,
            "scene_one",
            reqBundles,
            sceneArenaBytes: 64 * 1024,
            onLoad: &LoadSceneNormal,
            onUnload: null);

        SceneSystem.RegisterScene(
            ref *host.Scenes,
            ref host.Allocators->Persistent,
            "scene_two_throws",
            reqBundles,
            sceneArenaBytes: 64 * 1024,
            onLoad: &LoadSceneNormal,
            onUnload: &UnloadSceneThrows);

        SceneSystem.LoadScene(ref *host.Scenes, ref *host.World, ref *host.EngineAllocators, ref *host.Bundles, StringId.Hash("scene_one"), SceneLoadMode.Single);
        SceneSystem.LoadScene(ref *host.Scenes, ref *host.World, ref *host.EngineAllocators, ref *host.Bundles, StringId.Hash("scene_two_throws"), SceneLoadMode.Additive);
        return true;
    }

    public void StepFixed(in SensorGameFrameInput input, float dt) { }
    public void ViewSync(in SensorGameHostContext host, float alpha) { }
    public void ExtractRender(in SensorGameHostContext host, float alpha) { }
    public bool TryGetMetric(ReadOnlySpan<char> field, out double value) { value = 0; return false; }
    public int WriteDiagnostics(Span<char> destination) => 0;
    public void Shutdown(in SensorGameHostContext host) { }
}

[Collection("NativeMemory")]
public sealed class GamePluginHostTests : IDisposable
{
    private readonly string _tempRoot;

    public GamePluginHostTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "SensorHubTests_PluginHost_" + Guid.NewGuid().ToString("N"));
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
    public unsafe void LoadRunUnload_ShadowCopiesPlugin_NoSourceFileLock_ZeroNativeLeaks()
    {
        NativeMemoryTracker.ResetStatsForTest();

        string dataDir = Path.Combine(_tempRoot, "data");
        string gameDir = Path.Combine(dataDir, "games", "mock-wall-game");
        Directory.CreateDirectory(gameDir);

        // Copy this test assembly as the plugin DLL so GamePluginHost genuinely loads it via collectible ALC
        string srcDll = Path.Combine(gameDir, "MockWallGame.dll");
        File.Copy(typeof(MockSensorGamePlugin).Assembly.Location, srcDll, overwrite: true);

        var manifest = new SensorGameManifest
        {
            Id = "mock-wall-game",
            Name = "Mock Wall Game",
            Version = "0.1.0",
            Description = "Unit test plugin",
            EntryType = $"{typeof(MockSensorGamePlugin).FullName}, MockWallGame",
            MinHubVersion = "0.1.0",
        };
        SensorGameManifest.SaveToFile(Path.Combine(gameDir, "game.json"), manifest);

        var engAlloc = EngineAllocators.Create(
            persistentBytes: 8 * 1024 * 1024,
            frameBytes: 2 * 1024 * 1024,
            scratchBytes: 2 * 1024 * 1024,
            dynamicBytes: 2 * 1024 * 1024);

        AudioConfig audioCfg = AudioConfig.Headless;
        AudioState* audio = AudioSystem.Start(ref engAlloc.Persistent, in audioCfg);

        EngineWorld* world = engAlloc.Persistent.Alloc<EngineWorld>(1, 64);
        *world = EngineWorld.Create(ref engAlloc.Persistent, maxEntities: 512, maxParticles: 512);

        EngineContext* engCtx = engAlloc.Persistent.Alloc<EngineContext>(1, 64);
        *engCtx = new EngineContext
        {
            World = world,
            Allocators = &engAlloc,
            Gpu = null,
            Window = null,
            Assets = &world->Assets,
            Audio = audio,
            Log = null,
            Profiler = null,
            IsHeadless = 1,
        };

        WindowState* winState = engAlloc.Persistent.Alloc<WindowState>(1, 64);
        *winState = WindowState.FromHeadless(1280, 720);

        SceneLighting lighting = SceneLighting.Default;
        PostFxSettings postFx = PostFxSettings.Disabled;
        ColorF clearColor = ColorF.Black;

        var hostTemplate = new SensorGameHostContext
        {
            Engine = engCtx,
            Window = winState,
            Assets = &world->Assets,
            Audio = audio,
            Log = null,
            RenderConfig = RenderConfig.Default(1280, 720, headless: true),
            ActiveLighting = &lighting,
            ActivePostFx = &postFx,
            ActiveClearColor = &clearColor,
            Calibration = WallCalibration.Default(),
            RuntimeFlags = HubRuntimeFlags.Default(),
        };

        try
        {
            using var pluginHost = new GamePluginHost(dataDir);
            bool loaded = pluginHost.LoadGame(gameDir, in hostTemplate, pipeline: null, out string err);
            Assert.True(loaded, err);
            Assert.True(pluginHost.HasActiveGame);

            // Prove shadow-copy avoids Windows file locks: source DLL can be overwritten while plugin is live!
            using (var lockProbe = new FileStream(srcDll, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                Assert.True(lockProbe.Length > 0);
            }

            // Step 5 fixed ticks with 2 wall hits
            WallHitInput hit = new WallHitInput
            {
                U = 0.5f,
                V = 0.5f,
                Source = WallHitSource.Synthetic,
                TickOrTimestamp = 1,
            };

            for (int t = 0; t < 5; t++)
            {
                var frame = new SensorGameFrameInput
                {
                    WallHits = t < 2 ? new WallHitSpan(&hit, 1) : WallHitSpan.Empty,
                    Calibration = WallCalibration.Default(),
                    RuntimeFlags = HubRuntimeFlags.Default(),
                    ViewportWidth = 1280,
                    ViewportHeight = 720,
                    HubTick = (ulong)t,
                };
                pluginHost.StepFixed(in frame, 1f / 60f);
            }

            Assert.True(pluginHost.TryGetMetric("tick", out double tickVal));
            Assert.Equal(5.0, tickVal);
            Assert.True(pluginHost.TryGetMetric("score", out double scoreVal));
            Assert.Equal(200.0, scoreVal);

            Span<char> diagBuf = stackalloc char[512];
            int diagLen = pluginHost.WriteDiagnostics(diagBuf);
            string diagStr = new string(diagBuf.Slice(0, diagLen));
            Assert.Contains("game_id=mock-wall-game", diagStr);
            Assert.Contains("score=200", diagStr);

            // Clean unload at quiescent barrier
            pluginHost.UnloadActiveGame(in hostTemplate, pipeline: null, waitForGcCollect: true);
            Assert.False(pluginHost.HasActiveGame);
        }
        finally
        {
            AudioSystem.Stop(audio);
            engAlloc.Dispose();
        }

        Assert.Equal(0UL, (ulong)NativeMemoryTracker.LiveBytes);
        Assert.Equal(0, NativeMemoryTracker.LiveBlocks);
    }

    [Fact]
    public unsafe void FaultingPlugin_IsCaughtCleanly_RequestsReturnToHub_AndUnloadsWithZeroLeaks()
    {
        NativeMemoryTracker.ResetStatsForTest();

        string dataDir = Path.Combine(_tempRoot, "data_fault");
        string gameDir = Path.Combine(dataDir, "games", "faulting-wall-game");
        Directory.CreateDirectory(gameDir);

        string srcDll = Path.Combine(gameDir, "FaultingWallGame.dll");
        File.Copy(typeof(FaultingSensorGamePlugin).Assembly.Location, srcDll, overwrite: true);

        var manifest = new SensorGameManifest
        {
            Id = "faulting-wall-game",
            Name = "Faulting Wall Game",
            Version = "0.1.0",
            Description = "Throws on StepFixed",
            EntryType = $"{typeof(FaultingSensorGamePlugin).FullName}, FaultingWallGame",
            MinHubVersion = "0.1.0",
        };
        SensorGameManifest.SaveToFile(Path.Combine(gameDir, "game.json"), manifest);

        var engAlloc = EngineAllocators.Create(
            persistentBytes: 8 * 1024 * 1024,
            frameBytes: 2 * 1024 * 1024,
            scratchBytes: 2 * 1024 * 1024,
            dynamicBytes: 2 * 1024 * 1024);

        AudioConfig audioCfg = AudioConfig.Headless;
        AudioState* audio = AudioSystem.Start(ref engAlloc.Persistent, in audioCfg);

        EngineWorld* world = engAlloc.Persistent.Alloc<EngineWorld>(1, 64);
        *world = EngineWorld.Create(ref engAlloc.Persistent, maxEntities: 256, maxParticles: 256);

        EngineContext* engCtx = engAlloc.Persistent.Alloc<EngineContext>(1, 64);
        *engCtx = new EngineContext
        {
            World = world,
            Allocators = &engAlloc,
            Assets = &world->Assets,
            Audio = audio,
            IsHeadless = 1,
        };

        WindowState* winState = engAlloc.Persistent.Alloc<WindowState>(1, 64);
        *winState = WindowState.FromHeadless(1280, 720);

        var hostTemplate = new SensorGameHostContext
        {
            Engine = engCtx,
            Window = winState,
            Assets = &world->Assets,
            Audio = audio,
            RenderConfig = RenderConfig.Default(1280, 720, headless: true),
            Calibration = WallCalibration.Default(),
            RuntimeFlags = HubRuntimeFlags.Default(),
        };

        try
        {
            using var pluginHost = new GamePluginHost(dataDir);
            Assert.True(pluginHost.LoadGame(gameDir, in hostTemplate, pipeline: null, out string err), err);

            var frame = new SensorGameFrameInput
            {
                WallHits = WallHitSpan.Empty,
                Calibration = WallCalibration.Default(),
                RuntimeFlags = HubRuntimeFlags.Default(),
                ViewportWidth = 1280,
                ViewportHeight = 720,
                HubTick = 1,
            };

            // Must NOT throw out of StepFixed — must catch, fault cleanly, and request return to Hub!
            pluginHost.StepFixed(in frame, 1f / 60f);

            Assert.True(pluginHost.IsFaulted);
            Assert.True(pluginHost.IsReturnToHubRequested);
            Assert.Contains("Simulated plugin gameplay crash", pluginHost.LastError);

            pluginHost.UnloadActiveGame(in hostTemplate, pipeline: null, waitForGcCollect: true);
            Assert.False(pluginHost.HasActiveGame);
        }
        finally
        {
            AudioSystem.Stop(audio);
            engAlloc.Dispose();
        }

        Assert.Equal(0UL, (ulong)NativeMemoryTracker.LiveBytes);
        Assert.Equal(0, NativeMemoryTracker.LiveBlocks);
    }

    [Fact]
    public unsafe void LoadGame_ResolvesEntryDllFromBinReleaseNet10Fallback_WhileCatalogRefreshStaysStrict()
    {
        NativeMemoryTracker.ResetStatsForTest();

        string dataDir = Path.Combine(_tempRoot, "data_dev_fallback");
        string repoGameDir = Path.Combine(_tempRoot, "dev_repo_game");
        string binReleaseDir = Path.Combine(repoGameDir, "bin", "Release", "net10.0");
        Directory.CreateDirectory(binReleaseDir);

        string srcDll = Path.Combine(binReleaseDir, "MockWallGame.dll");
        File.Copy(typeof(MockSensorGamePlugin).Assembly.Location, srcDll, overwrite: true);

        var manifest = new SensorGameManifest
        {
            Id = "mock-wall-game",
            Name = "Mock Wall Game",
            Version = "0.1.0",
            Description = "Dev repo layout test",
            EntryType = typeof(MockSensorGamePlugin).FullName!,
            MinHubVersion = "0.1.0",
        };
        SensorGameManifest.SaveToFile(Path.Combine(repoGameDir, "game.json"), manifest);

        // Strict catalog zip validation must NOT fall back to bin/Release/net10.0
        Assert.False(CatalogRefreshService.TryResolveEntryDllRelativePath(
            repoGameDir, manifest, out _, out _, allowBuildOutputFallback: false));

        // GamePluginHost dev fallback MUST locate bin/Release/net10.0/MockWallGame.dll
        Assert.True(CatalogRefreshService.TryResolveEntryDllRelativePath(
            repoGameDir, manifest, out string relDll, out long dllBytes, allowBuildOutputFallback: true));
        Assert.Equal("bin/Release/net10.0/MockWallGame.dll", relDll);
        Assert.True(dllBytes > 0);

        var engAlloc = EngineAllocators.Create(
            persistentBytes: 8 * 1024 * 1024,
            frameBytes: 2 * 1024 * 1024,
            scratchBytes: 2 * 1024 * 1024,
            dynamicBytes: 2 * 1024 * 1024);

        AudioConfig audioCfg = AudioConfig.Headless;
        AudioState* audio = AudioSystem.Start(ref engAlloc.Persistent, in audioCfg);

        EngineWorld* world = engAlloc.Persistent.Alloc<EngineWorld>(1, 64);
        *world = EngineWorld.Create(ref engAlloc.Persistent, maxEntities: 256, maxParticles: 256);

        EngineContext* engCtx = engAlloc.Persistent.Alloc<EngineContext>(1, 64);
        *engCtx = new EngineContext
        {
            World = world,
            Allocators = &engAlloc,
            Assets = &world->Assets,
            Audio = audio,
            IsHeadless = 1,
        };

        WindowState* winState = engAlloc.Persistent.Alloc<WindowState>(1, 64);
        *winState = WindowState.FromHeadless(1280, 720);

        var hostTemplate = new SensorGameHostContext
        {
            Engine = engCtx,
            Window = winState,
            Assets = &world->Assets,
            Audio = audio,
            RenderConfig = RenderConfig.Default(1280, 720, headless: true),
            Calibration = WallCalibration.Default(),
            RuntimeFlags = HubRuntimeFlags.Default(),
        };

        try
        {
            using var pluginHost = new GamePluginHost(dataDir);
            Assert.True(pluginHost.LoadGame(repoGameDir, in hostTemplate, pipeline: null, out string err), err);
            Assert.True(pluginHost.HasActiveGame);

            var frame = new SensorGameFrameInput
            {
                WallHits = WallHitSpan.Empty,
                Calibration = WallCalibration.Default(),
                RuntimeFlags = HubRuntimeFlags.Default(),
                ViewportWidth = 1280,
                ViewportHeight = 720,
                HubTick = 1,
            };
            pluginHost.StepFixed(in frame, 1f / 60f);
            Assert.True(pluginHost.TryGetMetric("tick", out double tickVal));
            Assert.Equal(1.0, tickVal);

            pluginHost.UnloadActiveGame(in hostTemplate, pipeline: null, waitForGcCollect: true);
            Assert.False(pluginHost.HasActiveGame);
        }
        finally
        {
            AudioSystem.Stop(audio);
            engAlloc.Dispose();
        }

        Assert.Equal(0UL, (ulong)NativeMemoryTracker.LiveBytes);
        Assert.Equal(0, NativeMemoryTracker.LiveBlocks);
    }

    [Fact]
    public unsafe void Core3_FailedInitializeWithAudioClips_UnloadsGameClipsAndLeaksZeroBytesBeforeAudioStop()
    {
        NativeMemoryTracker.ResetStatsForTest();

        string dataDir = Path.Combine(_tempRoot, "core3_audio_fail");
        string gameDir = CreateTestPluginDir(dataDir, "audio-fail-init", typeof(AudioLeakingFailInitPlugin), "AudioFailInit.dll");

        var engAlloc = EngineAllocators.Create(8 * 1024 * 1024, 2 * 1024 * 1024, 2 * 1024 * 1024, 2 * 1024 * 1024);
        AudioConfig audioCfg = AudioConfig.Headless;
        AudioState* audio = AudioSystem.Start(ref engAlloc.Persistent, in audioCfg);
        EngineWorld* world = engAlloc.Persistent.Alloc<EngineWorld>(1, 64);
        *world = EngineWorld.Create(ref engAlloc.Persistent, maxEntities: 256, maxParticles: 256);
        EngineContext* engCtx = engAlloc.Persistent.Alloc<EngineContext>(1, 64);
        *engCtx = new EngineContext { World = world, Allocators = &engAlloc, Assets = &world->Assets, Audio = audio, IsHeadless = 1 };
        WindowState* winState = engAlloc.Persistent.Alloc<WindowState>(1, 64);
        *winState = WindowState.FromHeadless(1280, 720);

        var hostTemplate = new SensorGameHostContext
        {
            Engine = engCtx,
            Window = winState,
            Assets = &world->Assets,
            Audio = audio,
            RenderConfig = RenderConfig.Default(1280, 720, headless: true),
            Calibration = WallCalibration.Default(),
            RuntimeFlags = HubRuntimeFlags.Default(),
        };

        try
        {
            Assert.Equal(0, audio->LoadedClipCount);
            ulong liveBytesBeforeLoad = (ulong)NativeMemoryTracker.LiveBytes;

            using var pluginHost = new GamePluginHost(dataDir);
            bool loaded = pluginHost.LoadGame(gameDir, in hostTemplate, pipeline: null, out string err);
            Assert.False(loaded);
            Assert.NotEmpty(err);
            Assert.False(pluginHost.HasActiveGame);

            // CRITICAL CORE-3 ASSERTION: BEFORE AudioSystem.Stop, LoadedClipCount MUST be 0 and LiveBytes delta MUST be 0!
            Assert.Equal(0, audio->LoadedClipCount);
            Assert.Equal(liveBytesBeforeLoad, (ulong)NativeMemoryTracker.LiveBytes);

            // Pre-existing Hub clip is PRESERVED while game's leaked clips are still unloaded!
            float[] hubPcm = new float[512 * 2];
            AudioClipHandle hubClip;
            fixed (float* p = hubPcm)
            {
                hubClip = AudioSystem.CreateClipFromPcm(audio, p, 512, 2, 48000, StringId.Hash("hub_ui_click"));
            }

            Assert.True(hubClip.IsValid);
            Assert.Equal(1, audio->LoadedClipCount);
            ulong bytesWithHubClip = (ulong)NativeMemoryTracker.LiveBytes;

            Assert.False(pluginHost.LoadGame(gameDir, in hostTemplate, pipeline: null, out _));
            Assert.Equal(1, audio->LoadedClipCount);
            Assert.Equal(bytesWithHubClip, (ulong)NativeMemoryTracker.LiveBytes);

            Assert.True(AudioSystem.UnloadClip(audio, hubClip));
            Assert.Equal(0, audio->LoadedClipCount);
        }
        finally
        {
            AudioSystem.Stop(audio);
            engAlloc.Dispose();
        }

        Assert.Equal(0UL, (ulong)NativeMemoryTracker.LiveBytes);
        Assert.Equal(0, NativeMemoryTracker.LiveBlocks);
    }

    [Fact]
    public unsafe void Core4_MultiSceneThrowingOnUnload_LeaksZeroNativeBytes()
    {
        NativeMemoryTracker.ResetStatsForTest();

        string dataDir = Path.Combine(_tempRoot, "core4_throwing_scenes");
        string gameDir = CreateTestPluginDir(dataDir, "throwing-multi-scene", typeof(ThrowingMultiScenePlugin), "ThrowingMultiScene.dll");

        var engAlloc = EngineAllocators.Create(8 * 1024 * 1024, 2 * 1024 * 1024, 2 * 1024 * 1024, 2 * 1024 * 1024);
        AudioConfig audioCfg = AudioConfig.Headless;
        AudioState* audio = AudioSystem.Start(ref engAlloc.Persistent, in audioCfg);
        EngineWorld* world = engAlloc.Persistent.Alloc<EngineWorld>(1, 64);
        *world = EngineWorld.Create(ref engAlloc.Persistent, maxEntities: 256, maxParticles: 256);
        EngineContext* engCtx = engAlloc.Persistent.Alloc<EngineContext>(1, 64);
        *engCtx = new EngineContext { World = world, Allocators = &engAlloc, Assets = &world->Assets, Audio = audio, IsHeadless = 1 };
        WindowState* winState = engAlloc.Persistent.Alloc<WindowState>(1, 64);
        *winState = WindowState.FromHeadless(1280, 720);

        var hostTemplate = new SensorGameHostContext
        {
            Engine = engCtx,
            Window = winState,
            Assets = &world->Assets,
            Audio = audio,
            RenderConfig = RenderConfig.Default(1280, 720, headless: true),
            Calibration = WallCalibration.Default(),
            RuntimeFlags = HubRuntimeFlags.Default(),
        };

        try
        {
            using var pluginHost = new GamePluginHost(dataDir);
            Assert.True(pluginHost.LoadGame(gameDir, in hostTemplate, pipeline: null, out string err), err);
            Assert.Equal(2, pluginHost.ActiveScenes->ActiveCount);
            Assert.Equal(2, world->Entities.AliveCount);

            // Scene 2 OnUnload throws, yet Scene 1 + Bundle MUST still be unloaded with 0 orphaned entities and 0 native leaks!
            bool reclaimed = pluginHost.UnloadActiveGame(in hostTemplate, pipeline: null, waitForGcCollect: true);
            Assert.True(reclaimed);
            Assert.Equal(0, pluginHost.LiveUnloadingContextCount);
            Assert.Equal(0, world->Entities.AliveCount);
        }
        finally
        {
            AudioSystem.Stop(audio);
            engAlloc.Dispose();
        }

        Assert.Equal(0UL, (ulong)NativeMemoryTracker.LiveBytes);
        Assert.Equal(0, NativeMemoryTracker.LiveBlocks);
    }

    [Fact]
    public unsafe void Core4_DisposeWhileGameActiveAfterEngineAllocatorsDisposed_NoUafAndZeroNativeLeaks()
    {
        NativeMemoryTracker.ResetStatsForTest();

        string dataDir = Path.Combine(_tempRoot, "core4_dispose_active");
        string gameDir = CreateTestPluginDir(dataDir, "throwing-multi-scene", typeof(ThrowingMultiScenePlugin), "ThrowingMultiScene.dll");

        var engAlloc = EngineAllocators.Create(8 * 1024 * 1024, 2 * 1024 * 1024, 2 * 1024 * 1024, 2 * 1024 * 1024);
        AudioConfig audioCfg = AudioConfig.Headless;
        AudioState* audio = AudioSystem.Start(ref engAlloc.Persistent, in audioCfg);
        EngineWorld* world = engAlloc.Persistent.Alloc<EngineWorld>(1, 64);
        *world = EngineWorld.Create(ref engAlloc.Persistent, maxEntities: 256, maxParticles: 256);
        EngineContext* engCtx = engAlloc.Persistent.Alloc<EngineContext>(1, 64);
        *engCtx = new EngineContext { World = world, Allocators = &engAlloc, Assets = &world->Assets, Audio = audio, IsHeadless = 1 };
        WindowState* winState = engAlloc.Persistent.Alloc<WindowState>(1, 64);
        *winState = WindowState.FromHeadless(1280, 720);

        var hostTemplate = new SensorGameHostContext
        {
            Engine = engCtx,
            Window = winState,
            Assets = &world->Assets,
            Audio = audio,
            RenderConfig = RenderConfig.Default(1280, 720, headless: true),
            Calibration = WallCalibration.Default(),
            RuntimeFlags = HubRuntimeFlags.Default(),
        };

        var pluginHost = new GamePluginHost(dataDir);
        try
        {
            Assert.True(pluginHost.LoadGame(gameDir, in hostTemplate, pipeline: null, out string err), err);
            Assert.True(pluginHost.HasActiveGame);
        }
        finally
        {
            // Intentionally tear down audio & engAlloc BEFORE pluginHost.Dispose() to prove zero World*/EngineAllocators* UAF!
            AudioSystem.Stop(audio);
            engAlloc.Dispose();
            pluginHost.Dispose();
        }

        Assert.Equal(0UL, (ulong)NativeMemoryTracker.LiveBytes);
        Assert.Equal(0, NativeMemoryTracker.LiveBlocks);
    }

    [Fact]
    public unsafe void Core4AndCore8_TwoCycleCollectibleAlcLoadUnload_ReclaimsAllAlcsAndBeginGameFrameResetsOnce()
    {
        NativeMemoryTracker.ResetStatsForTest();

        string dataDir = Path.Combine(_tempRoot, "core4_two_cycle_alc");
        string gameDir = CreateTestPluginDir(dataDir, "mock-wall-game", typeof(MockSensorGamePlugin), "MockWallGame.dll");

        var engAlloc = EngineAllocators.Create(8 * 1024 * 1024, 2 * 1024 * 1024, 2 * 1024 * 1024, 2 * 1024 * 1024);
        AudioConfig audioCfg = AudioConfig.Headless;
        AudioState* audio = AudioSystem.Start(ref engAlloc.Persistent, in audioCfg);
        EngineWorld* world = engAlloc.Persistent.Alloc<EngineWorld>(1, 64);
        *world = EngineWorld.Create(ref engAlloc.Persistent, maxEntities: 256, maxParticles: 256);
        EngineContext* engCtx = engAlloc.Persistent.Alloc<EngineContext>(1, 64);
        *engCtx = new EngineContext { World = world, Allocators = &engAlloc, Assets = &world->Assets, Audio = audio, IsHeadless = 1 };
        WindowState* winState = engAlloc.Persistent.Alloc<WindowState>(1, 64);
        *winState = WindowState.FromHeadless(1280, 720);

        var hostTemplate = new SensorGameHostContext
        {
            Engine = engCtx,
            Window = winState,
            Assets = &world->Assets,
            Audio = audio,
            RenderConfig = RenderConfig.Default(1280, 720, headless: true),
            Calibration = WallCalibration.Default(),
            RuntimeFlags = HubRuntimeFlags.Default(),
        };

        try
        {
            using var pluginHost = new GamePluginHost(dataDir);
            for (int cycle = 0; cycle < 2; cycle++)
            {
                Assert.True(pluginHost.LoadGame(gameDir, in hostTemplate, pipeline: null, out string err), err);

                // Allocate from game frame arena; verify StepFixed does NOT reset it, while BeginGameFrame DOES!
                pluginHost.BeginGameFrame();
                _ = pluginHost.ActiveAllocators->Frame.Alloc<byte>(1024, 16);
                nuint offsetAfterAlloc = pluginHost.ActiveAllocators->Frame.Offset;
                Assert.True(offsetAfterAlloc >= 1024);

                var frame = new SensorGameFrameInput
                {
                    WallHits = WallHitSpan.Empty,
                    Calibration = WallCalibration.Default(),
                    RuntimeFlags = HubRuntimeFlags.Default(),
                    ViewportWidth = 1280,
                    ViewportHeight = 720,
                    HubTick = (ulong)cycle,
                };
                pluginHost.StepFixed(in frame, 1f / 60f);
                Assert.Equal(offsetAfterAlloc, pluginHost.ActiveAllocators->Frame.Offset);

                pluginHost.BeginGameFrame();
                Assert.Equal((nuint)0, pluginHost.ActiveAllocators->Frame.Offset);

                bool unloaded = pluginHost.UnloadActiveGame(in hostTemplate, pipeline: null, waitForGcCollect: true);
                Assert.True(unloaded, $"Collectible ALC failed to unload on cycle {cycle}.");
                Assert.Equal(0, pluginHost.LiveUnloadingContextCount);
            }
        }
        finally
        {
            AudioSystem.Stop(audio);
            engAlloc.Dispose();
        }

        Assert.Equal(0UL, (ulong)NativeMemoryTracker.LiveBytes);
        Assert.Equal(0, NativeMemoryTracker.LiveBlocks);
    }

    [Fact]
    public unsafe void Core1_LoadGame_RejectsTraversalEntryTypeAndThumbnail()
    {
        NativeMemoryTracker.ResetStatsForTest();

        string dataDir = Path.Combine(_tempRoot, "core1_plugin_host");
        string badEntryDir = Path.Combine(dataDir, "games", "bad-entry");
        Directory.CreateDirectory(badEntryDir);
        File.Copy(typeof(MockSensorGamePlugin).Assembly.Location, Path.Combine(badEntryDir, "MockWallGame.dll"), overwrite: true);
        SensorGameManifest.SaveToFile(Path.Combine(badEntryDir, "game.json"), new SensorGameManifest
        {
            Id = "bad-entry",
            Name = "Bad Entry",
            Version = "0.1.0",
            EntryType = "Mock.Plugin, ..\\..\\evil",
            MinHubVersion = "0.1.0",
        });

        string badThumbDir = Path.Combine(dataDir, "games", "bad-thumb");
        Directory.CreateDirectory(badThumbDir);
        File.Copy(typeof(MockSensorGamePlugin).Assembly.Location, Path.Combine(badThumbDir, "MockWallGame.dll"), overwrite: true);
        SensorGameManifest.SaveToFile(Path.Combine(badThumbDir, "game.json"), new SensorGameManifest
        {
            Id = "bad-thumb",
            Name = "Bad Thumb",
            Version = "0.1.0",
            EntryType = $"{typeof(MockSensorGamePlugin).FullName}, MockWallGame",
            Thumbnail = "../outside.png",
            MinHubVersion = "0.1.0",
        });

        var hostTemplate = default(SensorGameHostContext);
        using var pluginHost = new GamePluginHost(dataDir);

        Assert.False(pluginHost.LoadGame(badEntryDir, in hostTemplate, pipeline: null, out string err1));
        Assert.Contains("entryType", err1, StringComparison.OrdinalIgnoreCase);

        Assert.False(pluginHost.LoadGame(badThumbDir, in hostTemplate, pipeline: null, out string err2));
        Assert.Contains("thumbnail", err2, StringComparison.OrdinalIgnoreCase);

        Assert.Equal(0UL, (ulong)NativeMemoryTracker.LiveBytes);
    }

    private static string CreateTestPluginDir(string dataDir, string gameId, Type pluginType, string dllFileName)
    {
        string gameDir = Path.Combine(dataDir, "games", gameId);
        Directory.CreateDirectory(gameDir);
        File.Copy(pluginType.Assembly.Location, Path.Combine(gameDir, dllFileName), overwrite: true);

        string asmStem = Path.GetFileNameWithoutExtension(dllFileName);
        SensorGameManifest.SaveToFile(Path.Combine(gameDir, "game.json"), new SensorGameManifest
        {
            Id = gameId,
            Name = gameId,
            Version = "0.1.0",
            Description = "Regression test plugin",
            EntryType = $"{pluginType.FullName}, {asmStem}",
            MinHubVersion = "0.1.0",
        });

        return gameDir;
    }
}
