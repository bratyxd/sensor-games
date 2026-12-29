using System;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using BringEngine;
using BringEngine.Assets;
using BringEngine.Audio;
using BringEngine.Core.Logging;
using BringEngine.Core.Math;
using BringEngine.Core.Memory;
using BringEngine.Core.Profiling;
using BringEngine.Core.Threading;
using BringEngine.Rendering;
using BringEngine.Rendering.Gpu;
using BringEngine.Rendering.Platform;
using BringEngine.Rendering.Profiling;
using BringEngine.Rendering.Shaders;
using BringEngine.Simulation.Input;
using BringEngine.Simulation.World;
using SensorGame.Sdk.Contracts;
using SensorGame.Sdk.Debug;
using SensorGame.Sdk.Wall;
using SensorHub.Core;
using SensorHub.View;

namespace SensorHub;

internal sealed class HubCliOptions
{
    public bool Windowed;
    public bool Headless;
    public bool Hidden;
    public bool VerifyStartup;
    public bool OpenSettings;
    public bool OpenFeedback;
    public bool DemoRefresh;
    public string? DataDir;
    public string? CatalogUrl;
    public string? FeedbackUrl;
    public string? PlaytestGame;
    public string? PlaytestScriptOverride;
    public string? LaunchGame;
    public int MaxFrames = -1;
    public string? ScreenshotPath;
    public string? CaptureThumbnailPath;
    public int ThumbWidth = 640;
    public int ThumbHeight = 360;

    public static HubCliOptions Parse(string[] args)
    {
        var opts = new HubCliOptions();
        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            if (a == "--windowed") { opts.Windowed = true; }
            else if (a == "--headless") { opts.Headless = true; }
            else if (a == "--hidden") { opts.Hidden = true; }
            else if (a == "--verify-startup") { opts.VerifyStartup = true; }
            else if (a == "--open-settings") { opts.OpenSettings = true; }
            else if (a == "--open-feedback") { opts.OpenFeedback = true; }
            else if (a == "--demo-refresh") { opts.DemoRefresh = true; }
            else if (a == "--data-dir" && i + 1 < args.Length) { opts.DataDir = args[++i]; }
            else if (a == "--catalog-url" && i + 1 < args.Length) { opts.CatalogUrl = args[++i]; }
            else if (a == "--feedback-url" && i + 1 < args.Length) { opts.FeedbackUrl = args[++i]; }
            else if (a == "--playtest-game" && i + 1 < args.Length) { opts.PlaytestGame = args[++i]; }
            else if (a == "--playtest" && i + 1 < args.Length) { opts.PlaytestScriptOverride = args[++i]; }
            else if (a == "--launch-game" && i + 1 < args.Length) { opts.LaunchGame = args[++i]; }
            else if (a == "--frames" && i + 1 < args.Length) { int.TryParse(args[++i], out opts.MaxFrames); }
            else if (a == "--screenshot" && i + 1 < args.Length) { opts.ScreenshotPath = args[++i]; }
            else if (a == "--capture-thumbnail" && i + 1 < args.Length) { opts.CaptureThumbnailPath = args[++i]; }
            else if (a == "--thumb-width" && i + 1 < args.Length && int.TryParse(args[++i], out int tw)) { opts.ThumbWidth = Math.Clamp(tw, 64, 3840); }
            else if (a == "--thumb-height" && i + 1 < args.Length && int.TryParse(args[++i], out int th)) { opts.ThumbHeight = Math.Clamp(th, 36, 2160); }
        }

        return opts;
    }
}

internal sealed class ManagedHubControllers
{
    public required HubRuntimeState Hub;
    public required HubUiController LauncherUi;
    public required CommonOverlayController OverlayUi;
    public required FeedbackModalController FeedbackModal;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct HubLogicContext
{
    public EngineAllocators* EngAlloc;
    public EngineWorld* World;
    public EngineContext* EngineCtx;
    public WindowState* WindowState;
    public FrameProfiler* Profiler;
    public FramePacer* Pacer;
    public ProfilerOverlay* ProfOverlay;
    public LogState* Log;
    public HubAssets* Assets;
    public SceneLighting ActiveLighting;
    public PostFxSettings ActivePostFx;
    public ColorF ActiveClearColor;
    public nint ManagedControllersHandle;
    public float FixedAccumulator;
    public byte SingleStepPlaytestMode;
    public byte LidarEnabled;
    public byte PlaytestHasInjectedHits;
    public int PlaytestInjectedHitCount;
    public WallHitInput* PlaytestInjectedHits;
}

public static unsafe class Program
{
    private const float FixedStepSec = 1f / 60f;
    private const int DefaultWindowWidth = 1280;
    private const int DefaultWindowHeight = 720;

    public static int Main(string[] args)
    {
        HubCliOptions opts = HubCliOptions.Parse(args);

        string dataDir = !string.IsNullOrWhiteSpace(opts.DataDir)
            ? Path.GetFullPath(opts.DataDir)
            : HubSettingsStorage.GetDefaultDataDir();

        // 1. Always run fast, offline, sub-10ms startup consistency check FIRST (zero network, zero auto-refresh!)
        StartupCheckReport startupReport = HubStateStorage.RunFastStartupCheck(dataDir, out HubStateData hubState);

        if (opts.VerifyStartup)
        {
            Console.WriteLine($"[SensorHub v{HubVersion.Current}] Fast startup check completed in {startupReport.ElapsedMs:F3} ms");
            Console.WriteLine(startupReport.ToJson());
            return 0;
        }

        HubSettings settings = HubSettingsStorage.LoadOrDefault(dataDir);
        string effectiveCatalogUrl = settings.ResolveCatalogUrl(opts.CatalogUrl);
        string effectiveFeedbackUrl = settings.ResolveFeedbackEndpointUrl(opts.FeedbackUrl);
        string effectiveFeedbackAppId = settings.ResolveFeedbackAppId();

        if (!string.IsNullOrWhiteSpace(opts.PlaytestGame))
        {
            return RunPlaytestGameMode(
                opts,
                dataDir,
                settings,
                hubState,
                startupReport,
                effectiveCatalogUrl,
                effectiveFeedbackUrl,
                effectiveFeedbackAppId);
        }

        if (opts.Headless)
        {
            return RunHeadlessSmoke(
                opts,
                dataDir,
                settings,
                hubState,
                startupReport,
                effectiveCatalogUrl,
                effectiveFeedbackUrl,
                effectiveFeedbackAppId);
        }

        return RunPipelinedHub(
            opts,
            dataDir,
            settings,
            hubState,
            startupReport,
            effectiveCatalogUrl,
            effectiveFeedbackUrl,
            effectiveFeedbackAppId);
    }

    private static string? ResolveGameDirectory(string dataDir, string slugOrDir)
    {
        if (string.IsNullOrWhiteSpace(slugOrDir))
        {
            return null;
        }

        if (Directory.Exists(slugOrDir))
        {
            return Path.GetFullPath(slugOrDir);
        }

        string installed = HubStateStorage.GetGameDir(dataDir, slugOrDir);
        if (Directory.Exists(installed))
        {
            return Path.GetFullPath(installed);
        }

        string repoLocal = Path.Combine("games", slugOrDir);
        if (Directory.Exists(repoLocal))
        {
            return Path.GetFullPath(repoLocal);
        }

        if (string.Equals(slugOrDir, "template", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(slugOrDir, "sensor-game-template", StringComparison.OrdinalIgnoreCase))
        {
            string templateDir = Path.Combine("template", "sensor-game-template");
            if (Directory.Exists(templateDir))
            {
                return Path.GetFullPath(templateDir);
            }
        }

        return null;
    }

    private static int RunHeadlessSmoke(
        HubCliOptions opts,
        string dataDir,
        HubSettings settings,
        HubStateData hubState,
        StartupCheckReport startupReport,
        string catalogUrl,
        string feedbackUrl,
        string feedbackAppId)
    {
        NativeMemoryTracker.ResetStatsForTest();
        int exitCode = 0;

        string logsDir = HubStateStorage.GetLogsDir(dataDir);
        string logFilePath = Path.Combine(logsDir, HubStateStorage.ActiveLogFileName);

        var engAlloc = EngineAllocators.Create(
            persistentBytes: 16 * 1024 * 1024,
            frameBytes: 4 * 1024 * 1024,
            scratchBytes: 4 * 1024 * 1024,
            dynamicBytes: 4 * 1024 * 1024);

        LogState* log = engAlloc.Persistent.Alloc<LogState>(1, 64);
        LogSystem.Start(
            log,
            ref engAlloc.Persistent,
            appName: HubVersion.AppName,
            defaultFileName: "engine.log",
            minLevel: LogLevel.Info,
            mirrorToConsole: false,
            directoryOverride: logsDir,
            hookExceptions: true);

        AudioConfig audioCfg = AudioConfig.Headless;
        AudioState* audio = AudioSystem.Start(ref engAlloc.Persistent, in audioCfg, log);

        EngineWorld* world = engAlloc.Persistent.Alloc<EngineWorld>(1, 64);
        *world = EngineWorld.Create(ref engAlloc.Persistent, maxEntities: 4096, maxParticles: 4096);

        EngineContext* engCtx = engAlloc.Persistent.Alloc<EngineContext>(1, 64);
        *engCtx = new EngineContext
        {
            World = world,
            Allocators = &engAlloc,
            Gpu = null,
            Window = null,
            Assets = &world->Assets,
            Audio = audio,
            Log = log,
            Profiler = null,
            IsHeadless = 1,
        };

        WindowState* winState = engAlloc.Persistent.Alloc<WindowState>(1, 64);
        *winState = WindowState.FromHeadless(DefaultWindowWidth, DefaultWindowHeight);

        using var refreshSvc = new CatalogRefreshService();
        using var feedbackSvc = new FeedbackClientService();
        using var pluginHost = new GamePluginHost(dataDir);

        var hub = new HubRuntimeState(
            dataDir, logFilePath, settings, hubState, startupReport,
            catalogUrl, feedbackUrl, feedbackAppId, refreshSvc, feedbackSvc, pluginHost);
        hub.LidarDetector = LidarDetectorState.Create(ref engAlloc.Persistent);
        hub.HasCalibrationFile = WallCalibrationStorage.LoadSharedCalibration(
            ref hub.Calibration, ref hub.PreferredComPort, ref hub.LidarDetector, log);

        SceneLighting lighting = SceneLighting.Default;
        PostFxSettings postFx = PostFxSettings.Disabled;
        ColorF clearCol = new ColorF(0.05f, 0.07f, 0.13f, 1.0f);

        SensorGameHostContext hostTemplate = BuildBaseHostContext(
            engCtx, winState, &lighting, &postFx, &clearCol, hub, headless: true);

        try
        {
            if (!string.IsNullOrWhiteSpace(opts.LaunchGame))
            {
                string? gameDir = ResolveGameDirectory(dataDir, opts.LaunchGame);
                if (gameDir == null)
                {
                    Console.WriteLine($"[FAIL] Could not find game '{opts.LaunchGame}'.");
                    exitCode = 1;
                }
                else if (!pluginHost.LoadGame(gameDir, in hostTemplate, pipeline: null, out string loadErr))
                {
                    Console.WriteLine($"[FAIL] LoadGame failed: {loadErr}");
                    exitCode = 1;
                }
                else
                {
                    int frames = opts.MaxFrames > 0 ? opts.MaxFrames : 60;
                    InputState emptyInput = default;
                    for (int f = 0; f < frames; f++)
                    {
                        var frameIn = new SensorGameFrameInput
                        {
                            Input = emptyInput,
                            WallHits = WallHitSpan.Empty,
                            Calibration = hub.Calibration,
                            RuntimeFlags = hub.BuildRuntimeFlags(),
                            ViewportWidth = DefaultWindowWidth,
                            ViewportHeight = DefaultWindowHeight,
                            HubTick = (ulong)f,
                        };
                        pluginHost.StepFixed(in frameIn, FixedStepSec, log);
                        hostTemplate.HubTick = (ulong)f;
                        hostTemplate.DeltaTime = FixedStepSec;
                        pluginHost.ViewSync(in hostTemplate, 1f);
                        pluginHost.ExtractRender(in hostTemplate, 1f);
                    }

                    Span<char> diagBuf = stackalloc char[2048];
                    int written = pluginHost.WriteDiagnostics(diagBuf);
                    if (written > 0)
                    {
                        Console.WriteLine(new string(diagBuf.Slice(0, written)));
                    }

                    pluginHost.UnloadActiveGame(in hostTemplate, pipeline: null, waitForGcCollect: true);
                }
            }
            else
            {
                Console.WriteLine($"[SensorHub v{HubVersion.Current} Headless] Startup check {startupReport.ElapsedMs:F3} ms, games={hubState.Games.Count}, prunedLogs={startupReport.PrunedLogFiles}, calibration={(hub.HasCalibrationFile ? "LOADED" : "DEFAULT")}");
            }
        }
        finally
        {
            if (pluginHost.HasActiveGame)
            {
                pluginHost.UnloadActiveGame(in hostTemplate, pipeline: null, waitForGcCollect: true);
            }

            AudioSystem.Stop(audio);
            LogSystem.Stop(log);
            engAlloc.Dispose();
        }

        Console.WriteLine($"[Shutdown] Native leaks: {NativeMemoryTracker.LiveBytes} bytes ({NativeMemoryTracker.LiveBlocks} blocks)");
        if (NativeMemoryTracker.LiveBytes != 0)
        {
            exitCode = 1;
        }

        return exitCode;
    }

    private static int RunPlaytestGameMode(
        HubCliOptions opts,
        string dataDir,
        HubSettings settings,
        HubStateData hubState,
        StartupCheckReport startupReport,
        string catalogUrl,
        string feedbackUrl,
        string feedbackAppId)
    {
        string? gameDir = ResolveGameDirectory(dataDir, opts.PlaytestGame!);
        if (gameDir == null)
        {
            Console.WriteLine($"[Playtest FAIL] Game not found: '{opts.PlaytestGame}'.");
            return 1;
        }

        string scriptPath = !string.IsNullOrWhiteSpace(opts.PlaytestScriptOverride)
            ? Path.GetFullPath(opts.PlaytestScriptOverride)
            : Path.Combine(gameDir, "playtest", "round.json");

        if (!File.Exists(scriptPath))
        {
            Console.WriteLine($"[Playtest FAIL] Script not found: '{scriptPath}'.");
            return 1;
        }

        bool captureThumbnailMode = !string.IsNullOrWhiteSpace(opts.CaptureThumbnailPath);
        bool effectiveHeadless = opts.Headless && !captureThumbnailMode;
        bool effectiveHidden = opts.Hidden || captureThumbnailMode;

        Console.WriteLine(
            captureThumbnailMode
                ? $"[SensorHub CaptureThumbnail] game='{gameDir}', script='{scriptPath}', out='{opts.CaptureThumbnailPath}', size={opts.ThumbWidth}x{opts.ThumbHeight}"
                : $"[SensorHub Playtest] game='{gameDir}', script='{scriptPath}', headless={effectiveHeadless}");
        NativeMemoryTracker.ResetStatsForTest();

        int failures = 0;
        string logsDir = HubStateStorage.GetLogsDir(dataDir);
        string logFilePath = Path.Combine(logsDir, HubStateStorage.ActiveLogFileName);

        var engAlloc = EngineAllocators.Create(
            persistentBytes: 32 * 1024 * 1024,
            frameBytes: 8 * 1024 * 1024,
            scratchBytes: 8 * 1024 * 1024,
            dynamicBytes: 8 * 1024 * 1024);

        var scriptArena = LinearArena.Create(256 * 1024, StringId.Hash("HubPlaytestScript").Value);

        LogState* log = engAlloc.Persistent.Alloc<LogState>(1, 64);
        LogSystem.Start(
            log,
            ref engAlloc.Persistent,
            appName: HubVersion.AppName,
            defaultFileName: "engine.log",
            minLevel: LogLevel.Info,
            mirrorToConsole: false,
            directoryOverride: logsDir,
            hookExceptions: true);

        AudioConfig audioCfg = AudioConfig.Headless;
        AudioState* audio = AudioSystem.Start(ref engAlloc.Persistent, in audioCfg, log);

        EngineWorld* world = engAlloc.Persistent.Alloc<EngineWorld>(1, 64);
        *world = EngineWorld.Create(ref engAlloc.Persistent, maxEntities: 8192, maxParticles: 8192);

        FrameProfiler* profiler = engAlloc.Persistent.Alloc<FrameProfiler>(1, 64);
        *profiler = FrameProfiler.Create(ref engAlloc.Persistent, enabled: true, measureGpuWithFence: !effectiveHeadless);

        bool renderEnabled = !effectiveHeadless;
        PlatformWindow window = default;
        GpuContext* gpu = null;
        EnginePipelineState* pipeline = null;

        if (renderEnabled)
        {
            window = PlatformSystem.InitWindow(
                captureThumbnailMode ? "SensorHub Capture Thumbnail" : "SensorHub Playtest",
                DefaultWindowWidth,
                DefaultWindowHeight,
                hidden: effectiveHidden,
                mode: WindowMode.Windowed,
                log: log);

            gpu = engAlloc.Persistent.Alloc<GpuContext>(1, 64);
            GpuSystem.Init(gpu, window.Window, ref engAlloc.Persistent, ref world->Assets, debugMode: false, log: log);
            ShaderSystem.CompileBuiltinShaders(ref *gpu, log: log);
            ShaderSystem.RegisterBuiltInUiShaders(in *gpu, ref world->Assets);
            if (effectiveHidden)
            {
                GpuSystem.EnsureCaptureTarget(ref *gpu, (uint)window.PixelWidth, (uint)window.PixelHeight);
            }
        }

        EngineContext* engCtx = engAlloc.Persistent.Alloc<EngineContext>(1, 64);
        *engCtx = new EngineContext
        {
            World = world,
            Allocators = &engAlloc,
            Gpu = gpu,
            Window = renderEnabled ? &window : null,
            Assets = &world->Assets,
            Audio = audio,
            Log = log,
            Profiler = profiler,
            IsHeadless = (byte)(effectiveHeadless ? 1 : 0),
        };

        WindowState* winState = engAlloc.Persistent.Alloc<WindowState>(1, 64);
        *winState = renderEnabled ? WindowState.FromPlatform(&window) : WindowState.FromHeadless(DefaultWindowWidth, DefaultWindowHeight);

        using var refreshSvc = new CatalogRefreshService();
        using var feedbackSvc = new FeedbackClientService();
        using var pluginHost = new GamePluginHost(dataDir);

        var hub = new HubRuntimeState(
            dataDir, logFilePath, settings, hubState, startupReport,
            catalogUrl, feedbackUrl, feedbackAppId, refreshSvc, feedbackSvc, pluginHost);
        hub.HideHubChrome = captureThumbnailMode;
        hub.LidarDetector = LidarDetectorState.Create(ref engAlloc.Persistent);

        SceneLighting lighting = SceneLighting.Default;
        PostFxSettings postFx = PostFxSettings.Disabled;
        ColorF clearCol = new ColorF(0.05f, 0.07f, 0.13f, 1.0f);

        SensorGameHostContext hostTemplate = BuildBaseHostContext(
            engCtx, winState, &lighting, &postFx, &clearCol, hub, headless: effectiveHeadless);

        HubAssets hubAssets = default;
        var launcherUi = new HubUiController();
        var overlayUi = new CommonOverlayController();
        var feedbackModal = new FeedbackModalController();
        feedbackModal.BindLogger(log);
        GCHandle managedHandle = default;

        try
        {
            if (!PlaytestScriptSystem.LoadFromFile(scriptPath, ref scriptArena, out PlaytestScriptData script, out string scriptErr))
            {
                Console.WriteLine($"[Playtest FAIL] {scriptErr}");
                failures++;
            }
            else if (!pluginHost.LoadGame(gameDir, in hostTemplate, pipeline: null, out string loadErr))
            {
                Console.WriteLine($"[Playtest FAIL] LoadGame: {loadErr}");
                failures++;
            }
            else
            {
                hub.ScreenMode = HubScreenMode.InGame;

                RenderShaderDefaults builtinShaders = default;
                HubLogicContext* logicCtx = null;

                if (renderEnabled)
                {
                    hubAssets = HubAssets.CreateAndLoad(ref world->Assets, log);
                    overlayUi.Initialize(ref engAlloc.Persistent, ref *world, in hubAssets);
                    BatchRenderer.UploadPendingAssets(ref *gpu, ref *world);

                    var controllers = new ManagedHubControllers
                    {
                        Hub = hub,
                        LauncherUi = launcherUi,
                        OverlayUi = overlayUi,
                        FeedbackModal = feedbackModal,
                    };
                    managedHandle = GCHandle.Alloc(controllers);

                    FramePacer* pacer = engAlloc.Persistent.Alloc<FramePacer>(1, 64);
                    *pacer = FramePacer.Create(60, vsync: false);

                    ProfilerOverlay* profOverlay = engAlloc.Persistent.Alloc<ProfilerOverlay>(1, 64);
                    *profOverlay = default;

                    logicCtx = engAlloc.Persistent.Alloc<HubLogicContext>(1, 64);
                    *logicCtx = new HubLogicContext
                    {
                        EngAlloc = &engAlloc,
                        World = world,
                        EngineCtx = engCtx,
                        WindowState = winState,
                        Profiler = profiler,
                        Pacer = pacer,
                        ProfOverlay = profOverlay,
                        Log = log,
                        Assets = &hubAssets,
                        ActiveLighting = lighting,
                        ActivePostFx = postFx,
                        ActiveClearColor = clearCol,
                        ManagedControllersHandle = GCHandle.ToIntPtr(managedHandle),
                        SingleStepPlaytestMode = 1,
                        LidarEnabled = 0,
                        PlaytestInjectedHits = engAlloc.Persistent.Alloc<WallHitInput>(16, 64),
                    };

                    builtinShaders = GpuSystem.GetBuiltinShaders(in *gpu);
                    pipeline = engAlloc.Persistent.Alloc<EnginePipelineState>(1, 64);
                    *pipeline = default;
                    EnginePipelineSystem.Start(pipeline, logicCtx, &RunLogicFrame, in builtinShaders);
                }

                InputState held = default;
                InputState frameInput = default;
                InputState osDiscard = default;
                RenderStats emptyStats = default;
                ulong tick = 0;

                float vpW = winState->PixelWidth;
                float vpH = winState->PixelHeight;
                float scaleX = vpW / 1280f;
                float scaleY = vpH / 720f;

                bool hasExplicitThumbnailCue = false;
                if (captureThumbnailMode)
                {
                    for (int s = 0; s < script.StepCount; s++)
                    {
                        if (script.Steps[s].Kind == PlaytestCmdKind.Screenshot &&
                            IsThumbnailCuePath(script.Steps[s].Path.ToString()))
                        {
                            hasExplicitThumbnailCue = true;
                            break;
                        }
                    }
                }

                bool capturedThumbnail = false;
                bool stopAfterThumbnail = false;

                for (int i = 0; i < script.StepCount && !stopAfterThumbnail; i++)
                {
                    ref readonly PlaytestStep st = ref script.Steps[i];
                    switch (st.Kind)
                    {
                        case PlaytestCmdKind.KeyDown:
                            held.SetKey(st.Key, true);
                            break;
                        case PlaytestCmdKind.KeyUp:
                            held.SetKey(st.Key, false);
                            break;
                        case PlaytestCmdKind.KeyPress:
                            held.SetKey(st.Key, true);
                            for (int f = 0; f < st.Ticks; f++)
                            {
                                StepPlaytestTick(
                                    renderEnabled, effectiveHidden, ref window, gpu, ref engAlloc, pipeline,
                                    profiler, logicCtx, in builtinShaders, pluginHost, hub, ref hostTemplate,
                                    ref frameInput, in held, ref osDiscard, ReadOnlySpan<WallHitInput>.Empty, ref tick, log);
                            }

                            held.SetKey(st.Key, false);
                            StepPlaytestTick(
                                renderEnabled, effectiveHidden, ref window, gpu, ref engAlloc, pipeline,
                                profiler, logicCtx, in builtinShaders, pluginHost, hub, ref hostTemplate,
                                ref frameInput, in held, ref osDiscard, ReadOnlySpan<WallHitInput>.Empty, ref tick, log);
                            break;
                        case PlaytestCmdKind.MouseMove:
                            held.MouseX = st.X * scaleX;
                            held.MouseY = st.Y * scaleY;
                            break;
                        case PlaytestCmdKind.MouseDown:
                            if ((uint)st.Button < 8u) { held.MouseButtonsDown |= 1u << st.Button; }
                            break;
                        case PlaytestCmdKind.MouseUp:
                            if ((uint)st.Button < 8u) { held.MouseButtonsDown &= ~(1u << st.Button); }
                            break;
                        case PlaytestCmdKind.GamepadDown:
                            held.SetGamepadButton(st.Slot, st.PadButton, true);
                            break;
                        case PlaytestCmdKind.GamepadUp:
                            held.SetGamepadButton(st.Slot, st.PadButton, false);
                            break;
                        case PlaytestCmdKind.GamepadAxis:
                            held.SetGamepadAxis(st.Slot, st.PadAxis, (float)st.Value);
                            break;
                        case PlaytestCmdKind.WallHit:
                        {
                            Span<WallHitInput> oneHit = stackalloc WallHitInput[1];
                            oneHit[0] = PlaytestScriptSystem.ToWallHit(in st, tick);
                            StepPlaytestTick(
                                renderEnabled, effectiveHidden, ref window, gpu, ref engAlloc, pipeline,
                                profiler, logicCtx, in builtinShaders, pluginHost, hub, ref hostTemplate,
                                ref frameInput, in held, ref osDiscard, oneHit, ref tick, log);
                            break;
                        }

                        case PlaytestCmdKind.WaitTicks:
                            for (int f = 0; f < st.Ticks; f++)
                            {
                                StepPlaytestTick(
                                    renderEnabled, effectiveHidden, ref window, gpu, ref engAlloc, pipeline,
                                    profiler, logicCtx, in builtinShaders, pluginHost, hub, ref hostTemplate,
                                    ref frameInput, in held, ref osDiscard, ReadOnlySpan<WallHitInput>.Empty, ref tick, log);
                            }

                            break;
                        case PlaytestCmdKind.Screenshot:
                        {
                            string shotPath = st.Path.ToString();
                            if (captureThumbnailMode)
                            {
                                bool shouldCaptureHere = !capturedThumbnail && (!hasExplicitThumbnailCue || IsThumbnailCuePath(shotPath));
                                if (shouldCaptureHere && renderEnabled && gpu != null && pipeline != null)
                                {
                                    if (pipeline->HasRenderablePacket == 0)
                                    {
                                        StepPlaytestTick(
                                            renderEnabled, effectiveHidden, ref window, gpu, ref engAlloc, pipeline,
                                            profiler, logicCtx, in builtinShaders, pluginHost, hub, ref hostTemplate,
                                            ref frameInput, in held, ref osDiscard, ReadOnlySpan<WallHitInput>.Empty, ref tick, log);
                                    }

                                    if (CaptureLatestPacketToResizedPng(
                                            pipeline,
                                            gpu,
                                            (uint)window.PixelWidth,
                                            (uint)window.PixelHeight,
                                            opts.CaptureThumbnailPath!,
                                            opts.ThumbWidth,
                                            opts.ThumbHeight))
                                    {
                                        capturedThumbnail = true;
                                        stopAfterThumbnail = true;
                                        Console.WriteLine($"  [thumbnail] Captured {opts.ThumbWidth}x{opts.ThumbHeight} PNG -> {opts.CaptureThumbnailPath}");
                                    }
                                    else
                                    {
                                        Console.WriteLine($"  [CaptureThumbnail FAIL] Could not capture GPU framebuffer to '{opts.CaptureThumbnailPath}'.");
                                        failures++;
                                        stopAfterThumbnail = true;
                                    }
                                }
                            }
                            else if (renderEnabled && gpu != null && pipeline != null)
                            {
                                if (string.IsNullOrWhiteSpace(shotPath) ||
                                    string.Equals(shotPath.Trim(), "thumbnail", StringComparison.OrdinalIgnoreCase))
                                {
                                    Console.WriteLine($"  [skip cue] screenshot '{shotPath}' (pass --capture-thumbnail <output.png> to export)");
                                }
                                else
                                {
                                    CaptureLatestPacketToPng(pipeline, gpu, (uint)window.PixelWidth, (uint)window.PixelHeight, shotPath);
                                    Console.WriteLine($"  [screenshot] {shotPath}");
                                }
                            }
                            else
                            {
                                Console.WriteLine($"  [skip headless] screenshot {st.Path}");
                            }

                            break;
                        }

                        case PlaytestCmdKind.PrintMetric:
                        {
                            ISensorGamePlugin? p = pluginHost.UnsafeGetPluginForPlaytest();
                            if (p != null)
                            {
                                RenderStats stats = gpu != null ? gpu->LastFrameStats : emptyStats;
                                Console.WriteLine($"  {PlaytestScriptSystem.FormatMetric(in st.Field, p, in stats, effectiveHeadless)}");
                            }

                            break;
                        }

                        case PlaytestCmdKind.AssertMetric:
                        {
                            ISensorGamePlugin? p = pluginHost.UnsafeGetPluginForPlaytest();
                            if (p == null)
                            {
                                Console.WriteLine("  [FAIL] Plugin is not loaded.");
                                failures++;
                            }
                            else
                            {
                                RenderStats stats = gpu != null ? gpu->LastFrameStats : emptyStats;
                                bool ok = PlaytestScriptSystem.EvaluateAssertion(in st, p, in stats, effectiveHeadless, out string msg);
                                Console.WriteLine($"  {msg}");
                                if (!ok)
                                {
                                    failures++;
                                }
                            }

                            break;
                        }
                    }

                    if (pluginHost.IsFaulted)
                    {
                        Console.WriteLine($"  [FAIL] Plugin faulted: {pluginHost.LastError}");
                        failures++;
                        break;
                    }
                }

                // Fallback capture at end of script if --capture-thumbnail was requested and no screenshot step existed
                if (captureThumbnailMode && !capturedThumbnail && !pluginHost.IsFaulted && failures == 0)
                {
                    if (renderEnabled && gpu != null && pipeline != null)
                    {
                        if (pipeline->HasRenderablePacket == 0)
                        {
                            StepPlaytestTick(
                                renderEnabled, effectiveHidden, ref window, gpu, ref engAlloc, pipeline,
                                profiler, logicCtx, in builtinShaders, pluginHost, hub, ref hostTemplate,
                                ref frameInput, in held, ref osDiscard, ReadOnlySpan<WallHitInput>.Empty, ref tick, log);
                        }

                        if (CaptureLatestPacketToResizedPng(
                                pipeline,
                                gpu,
                                (uint)window.PixelWidth,
                                (uint)window.PixelHeight,
                                opts.CaptureThumbnailPath!,
                                opts.ThumbWidth,
                                opts.ThumbHeight))
                        {
                            capturedThumbnail = true;
                            Console.WriteLine($"  [thumbnail] Captured end-of-script {opts.ThumbWidth}x{opts.ThumbHeight} PNG -> {opts.CaptureThumbnailPath}");
                        }
                        else
                        {
                            Console.WriteLine($"  [CaptureThumbnail FAIL] Could not capture end-of-script GPU framebuffer to '{opts.CaptureThumbnailPath}'.");
                            failures++;
                        }
                    }
                    else
                    {
                        Console.WriteLine("  [CaptureThumbnail FAIL] Renderer was not active.");
                        failures++;
                    }
                }

                // Print final WriteDiagnostics snapshot
                Span<char> diagBuf = stackalloc char[2048];
                int written = pluginHost.WriteDiagnostics(diagBuf);
                if (written > 0)
                {
                    Console.WriteLine("--- Game Diagnostics ---");
                    Console.WriteLine(new string(diagBuf.Slice(0, written)));
                }

                // Unload active plugin cleanly at Main-Thread barrier
                pluginHost.UnloadActiveGame(in hostTemplate, pipeline, waitForGcCollect: true);
            }
        }
        finally
        {
            if (pluginHost.HasActiveGame)
            {
                pluginHost.UnloadActiveGame(in hostTemplate, pipeline, waitForGcCollect: true);
            }

            if (pipeline != null)
            {
                EnginePipelineSystem.Stop(pipeline);
            }

            if (managedHandle.IsAllocated)
            {
                managedHandle.Free();
            }

            if (renderEnabled)
            {
                EngineWorldSystem.DestroySceneObjects(ref *world, HubAssets.HubLauncherSceneId, ref engAlloc.Scratch);
                EngineWorldSystem.DestroySceneObjects(ref *world, HubAssets.HubOverlaySceneId, ref engAlloc.Scratch);
                EngineWorldSystem.DestroySceneObjects(ref *world, HubAssets.HubDebugSceneId, ref engAlloc.Scratch);
                hubAssets.Dispose(ref world->Assets);
                if (gpu != null)
                {
                    GpuSystem.Dispose(ref *gpu, ref world->Assets);
                }

                PlatformSystem.SetCursorVisible(ref window, true);
                PlatformSystem.Shutdown(ref window);
            }

            AudioSystem.Stop(audio);
            LogSystem.Stop(log);
            scriptArena.Dispose();
            engAlloc.Dispose();
        }

        Console.WriteLine($"[Playtest Shutdown] Native leaks: {NativeMemoryTracker.LiveBytes} bytes ({NativeMemoryTracker.LiveBlocks} blocks), Failures={failures}");
        if (NativeMemoryTracker.LiveBytes != 0)
        {
            failures++;
        }

        return failures == 0 ? 0 : 1;
    }

    private static void StepPlaytestTick(
        bool renderEnabled,
        bool hidden,
        ref PlatformWindow window,
        GpuContext* gpu,
        ref EngineAllocators engAlloc,
        EnginePipelineState* pipeline,
        FrameProfiler* profiler,
        HubLogicContext* logicCtx,
        in RenderShaderDefaults builtinShaders,
        GamePluginHost pluginHost,
        HubRuntimeState hub,
        ref SensorGameHostContext hostTemplate,
        ref InputState frameInput,
        in InputState held,
        ref InputState osDiscard,
        ReadOnlySpan<WallHitInput> injectedHits,
        ref ulong tick,
        LogState* log)
    {
        PlaytestScriptSystem.ApplyHeldToFrameInput(ref frameInput, in held);

        if (renderEnabled && gpu != null && pipeline != null && logicCtx != null)
        {
            if (!hidden)
            {
                PlatformSystem.PollEvents(ref window, ref osDiscard);
            }

            int copyCount = Math.Min(injectedHits.Length, 16);
            for (int h = 0; h < copyCount; h++)
            {
                logicCtx->PlaytestInjectedHits[h] = injectedHits[h];
            }

            logicCtx->PlaytestInjectedHitCount = copyCount;
            logicCtx->PlaytestHasInjectedHits = (byte)(copyCount > 0 ? 1 : 0);

            var fin = new PipelineFrameInput
            {
                Input = frameInput,
                DeltaTime = FixedStepSec,
                ViewportWidth = window.PixelWidth,
                ViewportHeight = window.PixelHeight,
                PrevRenderStats = gpu->LastFrameStats,
                PrevRenderCpuMs = pipeline->LastRenderCpuMs,
                PrevGpuMs = pipeline->LastGpuMs,
                BuiltinShaders = builtinShaders,
            };

            EnginePipelineSystem.StepPipelinedFrame(pipeline, ref *gpu, ref engAlloc, in fin, captureToOffscreen: hidden, profiler: profiler);
            pluginHost.OnMainThreadSync(in hostTemplate);
            BatchRenderer.UploadPendingAssets(ref *gpu, ref *logicCtx->World);
            tick++;
            return;
        }

        // Pure headless step
        WallHitInput* hitPtr = null;
        int hitLen = injectedHits.Length;
        fixed (WallHitInput* pHits = injectedHits)
        {
            hitPtr = hitLen > 0 ? pHits : null;
            var gameFrame = new SensorGameFrameInput
            {
                Input = frameInput,
                WallHits = new WallHitSpan(hitPtr, hitLen),
                Calibration = hub.Calibration,
                RuntimeFlags = hub.BuildRuntimeFlags(),
                ViewportWidth = DefaultWindowWidth,
                ViewportHeight = DefaultWindowHeight,
                HubTick = tick,
            };

            for (int h = 0; h < hitLen; h++)
            {
                hub.RecordDebugHit(in injectedHits[h]);
            }

            pluginHost.StepFixed(in gameFrame, FixedStepSec, log);

            hostTemplate.Calibration = hub.Calibration;
            hostTemplate.WallHits = new WallHitSpan(hitPtr, hitLen);
            hostTemplate.RuntimeFlags = hub.BuildRuntimeFlags();
            hostTemplate.DeltaTime = FixedStepSec;
            hostTemplate.HubTick = tick;

            pluginHost.ViewSync(in hostTemplate, 1f);
            pluginHost.ExtractRender(in hostTemplate, 1f);
            pluginHost.OnMainThreadSync(in hostTemplate);
        }

        tick++;
    }

    private static int RunPipelinedHub(
        HubCliOptions opts,
        string dataDir,
        HubSettings settings,
        HubStateData hubState,
        StartupCheckReport startupReport,
        string catalogUrl,
        string feedbackUrl,
        string feedbackAppId)
    {
        NativeMemoryTracker.ResetStatsForTest();
        int exitCode = 0;

        string logsDir = HubStateStorage.GetLogsDir(dataDir);
        string logFilePath = Path.Combine(logsDir, HubStateStorage.ActiveLogFileName);

        var engAlloc = EngineAllocators.Create(
            persistentBytes: 32 * 1024 * 1024,
            frameBytes: 8 * 1024 * 1024,
            scratchBytes: 8 * 1024 * 1024,
            dynamicBytes: 8 * 1024 * 1024);

        LogState* log = engAlloc.Persistent.Alloc<LogState>(1, 64);
        LogSystem.Start(
            log,
            ref engAlloc.Persistent,
            appName: HubVersion.AppName,
            defaultFileName: "engine.log",
            minLevel: LogLevel.Info,
            mirrorToConsole: false,
            directoryOverride: logsDir,
            hookExceptions: true);

        LogSystem.Info(log, $"SensorHub v{HubVersion.Current} starting (startupCheck={startupReport.ElapsedMs:F2}ms, games={hubState.Games.Count}, recoveredCrash={startupReport.RecoveredFromCrash}, prunedLogs={startupReport.PrunedLogFiles})");

        bool interactiveRun = opts.MaxFrames <= 0 && !opts.Hidden;
        AudioConfig audioCfg = interactiveRun ? AudioConfig.Default : AudioConfig.Headless;
        AudioState* audio = AudioSystem.Start(ref engAlloc.Persistent, in audioCfg, log);
        ApplyAudioSettings(audio, settings);

        EngineWorld* world = engAlloc.Persistent.Alloc<EngineWorld>(1, 64);
        *world = EngineWorld.Create(ref engAlloc.Persistent, maxEntities: 8192, maxParticles: 8192);

        FrameProfiler* profiler = engAlloc.Persistent.Alloc<FrameProfiler>(1, 64);
        *profiler = FrameProfiler.Create(ref engAlloc.Persistent, enabled: true, measureGpuWithFence: true);

        FramePacer* pacer = engAlloc.Persistent.Alloc<FramePacer>(1, 64);
        *pacer = FramePacer.Create(targetFps: 0, vsync: true);

        ProfilerOverlay* profOverlay = engAlloc.Persistent.Alloc<ProfilerOverlay>(1, 64);
        *profOverlay = default;

        WindowMode initialMode = (opts.Windowed || opts.Hidden || !settings.BorderlessFullscreen)
            ? WindowMode.Windowed
            : WindowMode.BorderlessFullscreen;

        PlatformWindow window = PlatformSystem.InitWindow(
            $"SensorHub v{HubVersion.Current}",
            DefaultWindowWidth,
            DefaultWindowHeight,
            hidden: opts.Hidden,
            mode: initialMode,
            log: log,
            displayIndex: settings.DisplayIndex);

        GpuContext* gpu = engAlloc.Persistent.Alloc<GpuContext>(1, 64);
        GpuSystem.Init(gpu, window.Window, ref engAlloc.Persistent, ref world->Assets, debugMode: false, log: log);
        FramePacerSystem.ApplyVSync(ref *pacer, ref *gpu, true);

        EngineContext* engCtx = engAlloc.Persistent.Alloc<EngineContext>(1, 64);
        *engCtx = new EngineContext
        {
            World = world,
            Allocators = &engAlloc,
            Gpu = gpu,
            Window = &window,
            Assets = &world->Assets,
            Audio = audio,
            Log = log,
            Profiler = profiler,
            IsHeadless = 0,
        };

        WindowState* winState = engAlloc.Persistent.Alloc<WindowState>(1, 64);
        *winState = WindowState.FromPlatform(&window);

        using var refreshSvc = new CatalogRefreshService();
        using var feedbackSvc = new FeedbackClientService();
        using var pluginHost = new GamePluginHost(dataDir);

        var hub = new HubRuntimeState(
            dataDir, logFilePath, settings, hubState, startupReport,
            catalogUrl, feedbackUrl, feedbackAppId, refreshSvc, feedbackSvc, pluginHost);
        hub.ViewportWidth = window.PixelWidth;
        hub.ViewportHeight = window.PixelHeight;
        hub.OverlayOpen = opts.OpenSettings;
        hub.FeedbackModalOpen = opts.OpenFeedback;
        hub.LidarDetector = LidarDetectorState.Create(ref engAlloc.Persistent);
        hub.HasCalibrationFile = WallCalibrationStorage.LoadSharedCalibration(
            ref hub.Calibration, ref hub.PreferredComPort, ref hub.LidarDetector, log);

        RefreshConnectedDisplays(ref window, hub);

        bool lidarStarted = false;
        if (interactiveRun && LidarSerialSystem.IsSupportedPlatform)
        {
            LidarSerialSystem.Start(hub.PreferredComPort.ToString(), log);
            lidarStarted = true;
            hub.LidarStarted = true;
        }

        EnginePipelineState* pipeline = engAlloc.Persistent.Alloc<EnginePipelineState>(1, 64);
        *pipeline = default;

        HubAssets hubAssets = default;
        var thumbnailCache = new HubThumbnailCache();
        hub.ThumbnailCache = thumbnailCache;
        var launcherUi = new HubUiController();
        var overlayUi = new CommonOverlayController();
        var feedbackModal = new FeedbackModalController();
        feedbackModal.BindLogger(log);

        var controllers = new ManagedHubControllers
        {
            Hub = hub,
            LauncherUi = launcherUi,
            OverlayUi = overlayUi,
            FeedbackModal = feedbackModal,
        };
        GCHandle managedHandle = GCHandle.Alloc(controllers);

        HubLogicContext* logicCtx = engAlloc.Persistent.Alloc<HubLogicContext>(1, 64);

        try
        {
            ShaderSystem.CompileBuiltinShaders(ref *gpu, log: log);
            ShaderSystem.RegisterBuiltInUiShaders(in *gpu, ref world->Assets);

            hubAssets = HubAssets.CreateAndLoad(ref world->Assets, log);
            thumbnailCache.SyncOnMainThread(dataDir, hub.State.Games, ref world->Assets, gpu, pipeline: null, world, log);
            launcherUi.Initialize(ref engAlloc.Persistent, ref *world, in hubAssets);
            overlayUi.Initialize(ref engAlloc.Persistent, ref *world, in hubAssets);

            *profOverlay = ProfilerOverlaySystem.Create(
                ref *world,
                hubAssets.MainFont,
                hubAssets.WhiteTexture,
                window.PixelWidth,
                window.PixelHeight,
                ProfilerAnchor.TopLeft,
                startVisible: false);

            BatchRenderer.UploadPendingAssets(ref *gpu, ref *world);

            *logicCtx = new HubLogicContext
            {
                EngAlloc = &engAlloc,
                World = world,
                EngineCtx = engCtx,
                WindowState = winState,
                Profiler = profiler,
                Pacer = pacer,
                ProfOverlay = profOverlay,
                Log = log,
                Assets = &hubAssets,
                ActiveLighting = SceneLighting.Default,
                ActivePostFx = PostFxSettings.Disabled,
                ActiveClearColor = new ColorF(0.05f, 0.07f, 0.13f, 1.0f),
                ManagedControllersHandle = GCHandle.ToIntPtr(managedHandle),
                SingleStepPlaytestMode = 0,
                LidarEnabled = (byte)(lidarStarted ? 1 : 0),
            };

            RenderShaderDefaults builtinShaders = GpuSystem.GetBuiltinShaders(in *gpu);
            EnginePipelineSystem.Start(pipeline, logicCtx, &RunLogicFrame, in builtinShaders);

            // Handle optional CLI initial triggers
            if (!string.IsNullOrWhiteSpace(opts.LaunchGame))
            {
                string? gameDir = ResolveGameDirectory(dataDir, opts.LaunchGame);
                if (gameDir != null)
                {
                    LaunchGameAtBarrier(gameDir, logicCtx, pipeline, hub, launcherUi, ref window, log);
                }
                else
                {
                    hub.SetNotice($"Could not find game '{opts.LaunchGame}'.", isError: true);
                }
            }
            else if (opts.DemoRefresh)
            {
                // Explicit CLI --demo-refresh trigger ONLY (normal startup NEVER auto-refreshes!)
                hub.RefreshService.StartRefreshInBackground(dataDir, hub.EffectiveCatalogUrl, hub.State);
            }

            // Apply initial OS cursor visibility (NEVER SetMouseLock!)
            bool lastCursorVisible = hub.ShouldShowOsCursor;
            PlatformSystem.SetCursorVisible(ref window, lastCursorVisible);
            bool lastTextInputActive = false;
            bool lastSoundEnabled = settings.SoundEnabled;
            float lastVolume = settings.MasterVolume;

            if (opts.Hidden)
            {
                GpuSystem.EnsureCaptureTarget(ref *gpu, (uint)window.PixelWidth, (uint)window.PixelHeight);
            }

            InputState mainInput = default;
            int frameCount = 0;
            float thumbSyncAccumulatorSec = 0f;

            while (window.Closed == 0 && mainInput.QuitRequested == 0)
            {
                if (opts.MaxFrames > 0 && frameCount >= opts.MaxFrames)
                {
                    break;
                }

                // 1. Poll LiDAR status snapshot on Main Thread
                if (lidarStarted)
                {
                    LidarSerialSystem.CopyStatusSnapshot(out LidarConnStatus connSt, out FixedString64 activePort, out _, out _);
                    hub.LidarStatus = connSt;
                    hub.LidarActivePort = activePort;
                }

                // 2. Consume completed catalog refresh state and reload fresh GPU thumbnails at Main-Thread quiescent barrier
                if (hub.RefreshService.TryConsumeUpdatedState(out HubStateData? updated) && updated != null)
                {
                    hub.State = updated;
                    thumbnailCache.Invalidate();
                    thumbnailCache.SyncOnMainThread(dataDir, hub.State.Games, ref world->Assets, gpu, pipeline, world, log);
                    thumbSyncAccumulatorSec = 0f;

                    RefreshProgressSnapshot snap = hub.RefreshService.GetSnapshot();
                    if (snap.Phase == RefreshPhase.Completed)
                    {
                        hub.ClearNotice();
                    }
                }
                else if (hub.ScreenMode == HubScreenMode.Launcher && (thumbnailCache.IsInvalidated || thumbSyncAccumulatorSec >= 2.0f))
                {
                    thumbnailCache.SyncOnMainThread(dataDir, hub.State.Games, ref world->Assets, gpu, pipeline, world, log);
                    thumbSyncAccumulatorSec = 0f;
                }

                // 3. Process pending Main-Thread quiescent barrier commands (game launch/unload, display move, refresh, WallPulse reload)
                bool wantQuit = ProcessMainThreadCommands(
                    logicCtx,
                    pipeline,
                    hub,
                    launcherUi,
                    ref window,
                    audio,
                    log,
                    ref lastCursorVisible);
                if (wantQuit)
                {
                    break;
                }

                // 4. Handle game-requested return to Hub or faulted plugin recovery
                if (hub.ScreenMode == HubScreenMode.InGame &&
                    (hub.PluginHost.IsReturnToHubRequested || hub.PluginHost.IsFaulted))
                {
                    string faultErr = hub.PluginHost.IsFaulted ? hub.PluginHost.LastError : string.Empty;
                    UnloadGameAtBarrier(logicCtx, pipeline, hub, launcherUi, ref window, log);
                    if (!string.IsNullOrEmpty(faultErr))
                    {
                        hub.SetNotice(faultErr, isError: true);
                    }
                }

                // 5. Sync audio volume / mute live
                if (settings.SoundEnabled != lastSoundEnabled || MathF.Abs(settings.MasterVolume - lastVolume) > 0.001f)
                {
                    ApplyAudioSettings(audio, settings);
                    lastSoundEnabled = settings.SoundEnabled;
                    lastVolume = settings.MasterVolume;
                }

                // 6. Sync OS text input (for Feedback modal UTF-8 TextInput)
                bool wantText = hub.WantsOsTextInput;
                if (wantText != lastTextInputActive)
                {
                    if (wantText)
                    {
                        PlatformSystem.StartTextInput(ref window);
                    }
                    else
                    {
                        PlatformSystem.StopTextInput(ref window);
                    }

                    lastTextInputActive = wantText;
                }

                // 7. Sync OS cursor visibility (auto-show on overlay/modal/launcher, restore in gameplay)
                bool wantCursor = hub.ShouldShowOsCursor;
                if (wantCursor != lastCursorVisible)
                {
                    PlatformSystem.SetCursorVisible(ref window, wantCursor);
                    lastCursorVisible = wantCursor;
                }

                FramePacerSystem.BeginFrame(ref *pacer);
                ProfilerSystem.BeginFrame(ref *profiler);

                float frameDt = opts.Hidden ? FixedStepSec : PlatformSystem.PollDeltaSeconds(ref window);
                if (!opts.Hidden)
                {
                    PlatformSystem.PollEvents(ref window, ref mainInput);
                }

                *winState = WindowState.FromPlatform(&window);
                hub.ViewportWidth = window.PixelWidth;
                hub.ViewportHeight = window.PixelHeight;

                if (mainInput.WasWindowFocusLost)
                {
                    AudioSystem.SetPaused(audio, true);
                }

                if (mainInput.WasWindowFocusGained)
                {
                    AudioSystem.SetPaused(audio, false);
                    PlatformSystem.SetCursorVisible(ref window, hub.ShouldShowOsCursor);
                    lastCursorVisible = hub.ShouldShowOsCursor;
                }

                // Function keys (F1-F3 Profiler, F11 Borderless Fullscreen)
                if (mainInput.IsKeyPressed(KeyCode.F1))
                {
                    hub.ProfilerVisible = !hub.ProfilerVisible;
                }

                if (mainInput.IsKeyPressed(KeyCode.F2))
                {
                    FramePacerSystem.ToggleVSync(ref *pacer, ref *gpu);
                }

                if (mainInput.IsKeyPressed(KeyCode.F3))
                {
                    FramePacerSystem.CycleFpsCapPreset(ref *pacer);
                }

                if (mainInput.IsKeyPressed(KeyCode.F11))
                {
                    ToggleFullscreenAndApplyCursor(ref window, hub, ref lastCursorVisible);
                }

                var fin = new PipelineFrameInput
                {
                    Input = mainInput,
                    DeltaTime = frameDt,
                    ViewportWidth = window.PixelWidth,
                    ViewportHeight = window.PixelHeight,
                    PrevRenderStats = gpu->LastFrameStats,
                    PrevRenderCpuMs = pipeline->LastRenderCpuMs,
                    PrevGpuMs = pipeline->LastGpuMs,
                    BuiltinShaders = builtinShaders,
                };

                EnginePipelineSystem.StepPipelinedFrame(
                    pipeline,
                    ref *gpu,
                    ref engAlloc,
                    in fin,
                    captureToOffscreen: opts.Hidden,
                    profiler: profiler);

                // Main-Thread per-frame sync for active game plugin (e.g. deferred GPU asset uploads)
                if (hub.ScreenMode == HubScreenMode.InGame && hub.PluginHost.HasActiveGame)
                {
                    SensorGameHostContext host = BuildBaseHostContext(
                        engCtx, winState, &logicCtx->ActiveLighting, &logicCtx->ActivePostFx, &logicCtx->ActiveClearColor, hub, headless: false);
                    hub.PluginHost.OnMainThreadSync(in host);
                    BatchRenderer.UploadPendingAssets(ref *gpu, ref *world);
                }

                FramePacerSystem.EndFrameAndPace(ref *pacer, useSdlPreciseDelay: !opts.Hidden);
                ProfilerSystem.EndFrame(ref *profiler);
                thumbSyncAccumulatorSec += Math.Clamp(frameDt, 0f, 0.25f);
                frameCount++;
            }

            if (!string.IsNullOrWhiteSpace(opts.ScreenshotPath))
            {
                CaptureLatestPacketToPng(pipeline, gpu, (uint)window.PixelWidth, (uint)window.PixelHeight, opts.ScreenshotPath);
                Console.WriteLine($"[Screenshot] Saved {opts.ScreenshotPath}");
            }
        }
        finally
        {
            if (hub.PluginHost.HasActiveGame)
            {
                SensorGameHostContext host = BuildBaseHostContext(
                    engCtx, winState, &logicCtx->ActiveLighting, &logicCtx->ActivePostFx, &logicCtx->ActiveClearColor, hub, headless: false);
                hub.PluginHost.UnloadActiveGame(in host, pipeline, waitForGcCollect: true);
            }

            EnginePipelineSystem.Stop(pipeline);

            if (lidarStarted)
            {
                LidarSerialSystem.Stop();
            }

            if (managedHandle.IsAllocated)
            {
                managedHandle.Free();
            }

            ProfilerOverlaySystem.Destroy(ref *profOverlay, ref *world);
            EngineWorldSystem.DestroySceneObjects(ref *world, HubAssets.HubLauncherSceneId, ref engAlloc.Scratch);
            EngineWorldSystem.DestroySceneObjects(ref *world, HubAssets.HubOverlaySceneId, ref engAlloc.Scratch);
            EngineWorldSystem.DestroySceneObjects(ref *world, HubAssets.HubDebugSceneId, ref engAlloc.Scratch);
            thumbnailCache.Dispose(ref world->Assets, gpu, pipeline: null);
            hubAssets.Dispose(ref world->Assets);

            GpuSystem.Dispose(ref *gpu, ref world->Assets);
            PlatformSystem.StopTextInput(ref window);
            PlatformSystem.SetCursorVisible(ref window, true);
            PlatformSystem.Shutdown(ref window);
            AudioSystem.Stop(audio);
            LogSystem.Stop(log);
            engAlloc.Dispose();
        }

        Console.WriteLine($"[SensorHub Shutdown] Native leaks: {NativeMemoryTracker.LiveBytes} bytes ({NativeMemoryTracker.LiveBlocks} blocks)");
        if (NativeMemoryTracker.LiveBytes != 0)
        {
            exitCode = 1;
        }

        return exitCode;
    }

    private static void RunLogicFrame(void* userCtx, ref PipelineFrameInput frameIn, ref RenderPacket outPacket)
    {
        HubLogicContext* ctx = (HubLogicContext*)userCtx;
        ref EngineAllocators engAlloc = ref *ctx->EngAlloc;
        ref EngineWorld world = ref *ctx->World;
        var controllers = (ManagedHubControllers)GCHandle.FromIntPtr(ctx->ManagedControllersHandle).Target!;
        HubRuntimeState hub = controllers.Hub;

        world.Input = frameIn.Input;
        float dt = Math.Clamp(frameIn.DeltaTime, 0f, 0.1f);
        float vpW = frameIn.ViewportWidth > 1f ? frameIn.ViewportWidth : DefaultWindowWidth;
        float vpH = frameIn.ViewportHeight > 1f ? frameIn.ViewportHeight : DefaultWindowHeight;

        // 1. Handle ESC / Gamepad Start toggle for Common Overlay / Feedback Modal
        bool escOrStart = frameIn.Input.IsKeyPressed(KeyCode.Escape) ||
                          frameIn.Input.IsGamepadButtonPressed(GamepadButton.Start);
        if (escOrStart && !hub.WantsOsTextInput)
        {
            if (hub.FeedbackModalOpen)
            {
                hub.FeedbackModalOpen = false;
            }
            else if (!hub.RefreshService.GetSnapshot().IsBlocking)
            {
                hub.OverlayOpen = !hub.OverlayOpen;
            }
        }

        // 2. Drain LiDAR serial bytes -> WallHitDetectorSystem -> WallHitInput[]
        Span<WallHitInput> tickHits = stackalloc WallHitInput[24];
        int hitCount = 0;

        if (ctx->SingleStepPlaytestMode != 0 && ctx->PlaytestHasInjectedHits != 0)
        {
            int inj = Math.Min(ctx->PlaytestInjectedHitCount, tickHits.Length);
            for (int i = 0; i < inj; i++)
            {
                tickHits[hitCount++] = ctx->PlaytestInjectedHits[i];
            }

            ctx->PlaytestHasInjectedHits = 0;
            ctx->PlaytestInjectedHitCount = 0;
        }
        else if (ctx->LidarEnabled != 0)
        {
            Span<byte> rawBuf = stackalloc byte[2048];
            int rawCount = LidarSerialSystem.DrainRawBytes(rawBuf, out bool sessionReset);
            if (sessionReset)
            {
                hub.LidarDetector.Parser.Reset();
                hub.LidarDetector.RevPointCount = 0;
            }

            if (rawCount > 0)
            {
                hitCount += WallHitDetectorSystem.FeedRawBytes(
                    ref hub.LidarDetector,
                    rawBuf.Slice(0, rawCount),
                    in hub.Calibration,
                    in hub.LidarConfig,
                    tickHits.Slice(hitCount),
                    out _,
                    hub.HubTick);
            }
        }

        // Mouse Test Click -> WallHitInput (Mouse) during active gameplay when no overlay is open
        bool uiOwnsInput = hub.ScreenMode == HubScreenMode.Launcher || hub.IsAnyBlockingOverlayOpen;
        if (!uiOwnsInput && hub.Settings.MouseTestClickEnabled && frameIn.Input.IsMousePressed(0) && hitCount < tickHits.Length)
        {
            WallCalibration.ViewportToWall(frameIn.Input.MouseX, frameIn.Input.MouseY, vpW, vpH, out float u, out float v);
            tickHits[hitCount++] = new WallHitInput
            {
                U = u,
                V = v,
                Source = WallHitSource.Mouse,
                TickOrTimestamp = hub.HubTick,
            };
        }

        // Record hits for Debug Overlay + bridge LiDAR/Synthetic hits into UI pointer clicks when Hub/Overlay is open
        for (int i = 0; i < hitCount; i++)
        {
            hub.RecordDebugHit(in tickHits[i]);
            if (uiOwnsInput && tickHits[i].Source != WallHitSource.Mouse)
            {
                hub.UiInputBridge.QueueWallHitClick(tickHits[i].U, tickHits[i].V, vpW, vpH);
            }
        }

        hub.StepDebugRings(dt);

        // 3. Step fixed simulation for active game plugin (and debounce LiDAR)
        if (ctx->SingleStepPlaytestMode != 0)
        {
            StepFixedTick(ctx, hub, in frameIn.Input, tickHits.Slice(0, hitCount), vpW, vpH);
        }
        else
        {
            ctx->FixedAccumulator += dt;
            bool consumedHits = false;
            int substeps = 0;
            while (ctx->FixedAccumulator >= FixedStepSec && substeps < 4)
            {
                ReadOnlySpan<WallHitInput> stepHits = consumedHits ? ReadOnlySpan<WallHitInput>.Empty : tickHits.Slice(0, hitCount);
                consumedHits = true;
                StepFixedTick(ctx, hub, in frameIn.Input, stepHits, vpW, vpH);
                ctx->FixedAccumulator -= FixedStepSec;
                substeps++;
            }

            if (substeps == 0)
            {
                WallHitDetectorSystem.StepDebounce(ref hub.LidarDetector, dt, hub.LidarConfig.DebounceCooldownSec);
            }
        }

        // 4. Sync active game view OR Hub Launcher UI
        InputState uiInput = hub.UiInputBridge.BuildUiInput(in frameIn.Input, vpW, vpH);

        if (hub.ScreenMode == HubScreenMode.InGame && hub.PluginHost.HasActiveGame && !hub.PluginHost.IsFaulted)
        {
            float alpha = Math.Clamp(ctx->FixedAccumulator / FixedStepSec, 0f, 1f);
            SensorGameHostContext host = BuildBaseHostContext(
                ctx->EngineCtx, ctx->WindowState, &ctx->ActiveLighting, &ctx->ActivePostFx, &ctx->ActiveClearColor, hub, headless: false);
            host.DeltaTime = dt;
            host.HubTick = hub.HubTick;

            hub.PluginHost.ViewSync(in host, alpha);
            hub.PluginHost.ExtractRender(in host, alpha);
        }
        else
        {
            controllers.LauncherUi.UpdateAndSync(ref world, hub, in *ctx->Assets, in uiInput, dt, vpW, vpH);
        }

        // 5. ALWAYS update permanent higher-DepthOrder Common Overlay & Feedback Modal & Debug Crosshairs
        controllers.OverlayUi.UpdateAndSync(
            ref world,
            hub,
            controllers.FeedbackModal,
            in *ctx->Assets,
            in uiInput,
            dt,
            vpW,
            vpH,
            hideHubChrome: hub.HideHubChrome);

        // 6. Update ProfilerOverlay (F1)
        if (!hub.HideHubChrome && ctx->ProfOverlay != null && ctx->ProfOverlay->Camera.IsValid)
        {
            bool desiredProf = hub.ProfilerVisible;
            if ((ctx->ProfOverlay->Visible != 0) != desiredProf)
            {
                ProfilerOverlaySystem.SetVisible(ref *ctx->ProfOverlay, ref world, desiredProf);
            }

            ProfilerOverlaySystem.Update(
                ref *ctx->ProfOverlay,
                ref world,
                in *ctx->Profiler,
                in frameIn.PrevRenderStats,
                in *ctx->Pacer,
                vpW,
                vpH);
        }

        // 7. Step core engine systems & extract combined RenderPacket
        EngineWorldSystem.StepCoreSystems(ref world, ref engAlloc, dt, vpW, vpH);

        SceneLighting lightingToUse = hub.ScreenMode == HubScreenMode.InGame ? ctx->ActiveLighting : SceneLighting.Default;
        PostFxSettings postFxToUse = hub.ScreenMode == HubScreenMode.InGame ? ctx->ActivePostFx : PostFxSettings.Disabled;

        BatchRenderer.ExtractRenderPacket(
            in frameIn.BuiltinShaders,
            in world,
            in lightingToUse,
            in postFxToUse,
            ref engAlloc.Frame,
            ref engAlloc.Scratch,
            out outPacket,
            ctx->Profiler,
            ctx->Log);
    }

    private static void StepFixedTick(
        HubLogicContext* ctx,
        HubRuntimeState hub,
        in InputState rawInput,
        ReadOnlySpan<WallHitInput> hits,
        float vpW,
        float vpH)
    {
        WallHitDetectorSystem.StepDebounce(ref hub.LidarDetector, FixedStepSec, hub.LidarConfig.DebounceCooldownSec);
        hub.HubTick++;

        if (hub.ScreenMode != HubScreenMode.InGame || !hub.PluginHost.HasActiveGame || hub.PluginHost.IsFaulted)
        {
            return;
        }

        bool overlayBlocks = hub.IsAnyBlockingOverlayOpen;
        InputState gameInput = overlayBlocks ? default : rawInput;
        ReadOnlySpan<WallHitInput> gameHits = overlayBlocks ? ReadOnlySpan<WallHitInput>.Empty : hits;

        fixed (WallHitInput* pHits = gameHits)
        {
            var frame = new SensorGameFrameInput
            {
                Input = gameInput,
                WallHits = gameHits.Length > 0 ? new WallHitSpan(pHits, gameHits.Length) : WallHitSpan.Empty,
                Calibration = hub.Calibration,
                RuntimeFlags = hub.BuildRuntimeFlags(),
                ViewportWidth = vpW,
                ViewportHeight = vpH,
                HubTick = hub.HubTick,
            };

            hub.PluginHost.StepFixed(in frame, FixedStepSec, ctx->Log);
        }
    }

    private static bool ProcessMainThreadCommands(
        HubLogicContext* ctx,
        EnginePipelineState* pipeline,
        HubRuntimeState hub,
        HubUiController launcherUi,
        ref PlatformWindow window,
        AudioState* audio,
        LogState* log,
        ref bool lastCursorVisible)
    {
        if (!hub.ConsumePendingCommands(
                out string? launchGameId,
                out string? launchGameDir,
                out bool returnToHub,
                out bool startRefresh,
                out bool cancelRefresh,
                out bool dismissRefreshModal,
                out bool reloadWallPulse,
                out bool toggleFullscreen,
                out int moveDisplayIndex,
                out bool saveSettings,
                out bool quit))
        {
            return false;
        }

        if (quit)
        {
            if (saveSettings)
            {
                HubSettingsStorage.SaveAtomic(hub.DataDir, hub.Settings);
            }

            return true;
        }

        if (startRefresh)
        {
            // Triggered strictly by explicit user "Refresh Games" button click!
            hub.RefreshService.StartRefreshInBackground(hub.DataDir, hub.EffectiveCatalogUrl, hub.State);
        }

        if (cancelRefresh)
        {
            hub.RefreshService.CancelActiveRefresh();
        }

        if (dismissRefreshModal)
        {
            hub.RefreshService.DismissModalIfIdle();
        }

        if (returnToHub && hub.ScreenMode == HubScreenMode.InGame)
        {
            UnloadGameAtBarrier(ctx, pipeline, hub, launcherUi, ref window, log);
        }

        // Block launching any game while a catalog refresh is actively running!
        if (!hub.RefreshService.GetSnapshot().IsBlocking)
        {
            string? resolvedDir = null;
            if (!string.IsNullOrEmpty(launchGameDir))
            {
                resolvedDir = ResolveGameDirectory(hub.DataDir, launchGameDir);
            }
            else if (!string.IsNullOrEmpty(launchGameId))
            {
                resolvedDir = ResolveGameDirectory(hub.DataDir, launchGameId);
            }

            if (resolvedDir != null)
            {
                LaunchGameAtBarrier(resolvedDir, ctx, pipeline, hub, launcherUi, ref window, log);
            }
            else if (launchGameId != null || launchGameDir != null)
            {
                hub.SetNotice($"Game directory not found for '{launchGameId ?? launchGameDir}'.", isError: true);
            }
        }

        if (reloadWallPulse)
        {
            FixedString64 prevPort = hub.PreferredComPort;
            hub.HasCalibrationFile = WallCalibrationStorage.LoadSharedCalibration(
                ref hub.Calibration, ref hub.PreferredComPort, ref hub.LidarDetector, log);

            if (hub.LidarStarted && !string.Equals(prevPort.ToString(), hub.PreferredComPort.ToString(), StringComparison.OrdinalIgnoreCase))
            {
                LidarSerialSystem.RequestReconnect(hub.PreferredComPort.ToString());
            }

            string msg = hub.HasCalibrationFile
                ? string.Create(CultureInfo.InvariantCulture, $"Reloaded WallPulse calibration ({(int)hub.Calibration.WallWidthMm}x{(int)hub.Calibration.WallHeightMm}mm, port={hub.PreferredComPort}).")
                : "No WallPulse calibration file found; using default calibration.";
            hub.SetNotice(msg, isError: !hub.HasCalibrationFile);
            LogSystem.Info(log, msg);
        }

        if (toggleFullscreen)
        {
            ToggleFullscreenAndApplyCursor(ref window, hub, ref lastCursorVisible);
            saveSettings = true;
        }

        if (moveDisplayIndex != int.MinValue)
        {
            if (PlatformSystem.MoveToDisplay(ref window, moveDisplayIndex, log))
            {
                hub.Settings.DisplayIndex = window.DisplayIndex;
                RefreshConnectedDisplays(ref window, hub);
                PlatformSystem.SetCursorVisible(ref window, hub.ShouldShowOsCursor);
                lastCursorVisible = hub.ShouldShowOsCursor;
                saveSettings = true;
            }
        }

        if (saveSettings)
        {
            ApplyAudioSettings(audio, hub.Settings);
            HubSettingsStorage.SaveAtomic(hub.DataDir, hub.Settings);
        }

        return false;
    }

    private static void LaunchGameAtBarrier(
        string gameDir,
        HubLogicContext* ctx,
        EnginePipelineState* pipeline,
        HubRuntimeState hub,
        HubUiController launcherUi,
        ref PlatformWindow window,
        LogState* log)
    {
        if (ctx->EngineCtx->Gpu != null)
        {
            EnginePipelineSystem.FlushBeforeSceneTransition(pipeline, ref *ctx->EngineCtx->Gpu);
        }

        ctx->ActiveLighting = SceneLighting.Default;
        ctx->ActivePostFx = PostFxSettings.Disabled;
        ctx->ActiveClearColor = new ColorF(0.05f, 0.07f, 0.13f, 1.0f);

        SensorGameHostContext host = BuildBaseHostContext(
            ctx->EngineCtx, ctx->WindowState, &ctx->ActiveLighting, &ctx->ActivePostFx, &ctx->ActiveClearColor, hub, headless: false);

        if (hub.PluginHost.LoadGame(gameDir, in host, pipeline, out string err))
        {
            hub.ScreenMode = HubScreenMode.InGame;
            hub.OverlayOpen = false;
            hub.FeedbackModalOpen = false;
            launcherUi.SetActive(ref *ctx->World, active: false);
            PlatformSystem.SetCursorVisible(ref window, hub.ShouldShowOsCursor);
            LogSystem.Info(log, $"Entered game '{hub.PluginHost.ActiveManifest?.Id}'.");
        }
        else
        {
            hub.ScreenMode = HubScreenMode.Launcher;
            launcherUi.SetActive(ref *ctx->World, active: true);
            hub.SetNotice(err, isError: true);
            LogSystem.Error(log, $"Failed to launch game '{gameDir}': {err}");
        }
    }

    private static void UnloadGameAtBarrier(
        HubLogicContext* ctx,
        EnginePipelineState* pipeline,
        HubRuntimeState hub,
        HubUiController launcherUi,
        ref PlatformWindow window,
        LogState* log)
    {
        SensorGameHostContext host = BuildBaseHostContext(
            ctx->EngineCtx, ctx->WindowState, &ctx->ActiveLighting, &ctx->ActivePostFx, &ctx->ActiveClearColor, hub, headless: false);

        hub.PluginHost.UnloadActiveGame(in host, pipeline, waitForGcCollect: false);
        hub.ScreenMode = HubScreenMode.Launcher;
        hub.OverlayOpen = false;
        launcherUi.SetActive(ref *ctx->World, active: true);
        PlatformSystem.SetCursorVisible(ref window, hub.ShouldShowOsCursor);
        LogSystem.Info(log, "Returned to SensorHub Launcher.");
    }

    private static void ToggleFullscreenAndApplyCursor(
        ref PlatformWindow window,
        HubRuntimeState hub,
        ref bool lastCursorVisible)
    {
        WindowMode next = window.Mode == WindowMode.BorderlessFullscreen
            ? WindowMode.Windowed
            : WindowMode.BorderlessFullscreen;
        PlatformSystem.SetWindowMode(ref window, next);
        hub.Settings.BorderlessFullscreen = next == WindowMode.BorderlessFullscreen;
        bool wantCursor = hub.ShouldShowOsCursor;
        PlatformSystem.SetCursorVisible(ref window, wantCursor);
        lastCursorVisible = wantCursor;
    }

    private static void RefreshConnectedDisplays(ref PlatformWindow window, HubRuntimeState hub)
    {
        int count = PlatformSystem.GetDisplays(hub.Displays);
        hub.DisplayCount = count;
        int cur = PlatformSystem.GetCurrentDisplayIndex(in window);
        hub.CurrentDisplayIndex = cur >= 0 ? cur : Math.Max(0, window.DisplayIndex);
    }

    private static void ApplyAudioSettings(AudioState* audio, HubSettings settings)
    {
        if (audio == null)
        {
            return;
        }

        AudioSystem.SetMasterMuted(audio, !settings.SoundEnabled);
        AudioSystem.SetMasterVolume(audio, Math.Clamp(settings.MasterVolume, 0f, 1f));
    }

    private static SensorGameHostContext BuildBaseHostContext(
        EngineContext* engCtx,
        WindowState* winState,
        SceneLighting* lighting,
        PostFxSettings* postFx,
        ColorF* clearColor,
        HubRuntimeState hub,
        bool headless)
    {
        RenderConfig rc = RenderConfig.Default(
            winState != null ? winState->PixelWidth : DefaultWindowWidth,
            winState != null ? winState->PixelHeight : DefaultWindowHeight,
            headless);

        if (!headless && engCtx != null && engCtx->Gpu != null)
        {
            rc.BuiltinShaders = GpuSystem.GetBuiltinShaders(in *engCtx->Gpu);
        }

        return new SensorGameHostContext
        {
            Engine = engCtx,
            Window = winState,
            Assets = engCtx != null ? engCtx->Assets : null,
            Audio = engCtx != null ? engCtx->Audio : null,
            Log = engCtx != null ? engCtx->Log : null,
            RenderConfig = rc,
            ActiveLighting = lighting,
            ActivePostFx = postFx,
            ActiveClearColor = clearColor,
            OutputRenderPacket = null,
            Calibration = hub.Calibration,
            WallHits = WallHitSpan.Empty,
            RuntimeFlags = hub.BuildRuntimeFlags(),
            DeltaTime = FixedStepSec,
            HubTick = hub.HubTick,
        };
    }

    private static bool IsThumbnailCuePath(string? rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            return false;
        }

        string trimmed = rawPath.Trim();
        return string.Equals(trimmed, "thumbnail", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(Path.GetFileName(trimmed), "thumbnail.png", StringComparison.OrdinalIgnoreCase);
    }

    private static bool CaptureLatestPacketToResizedPng(
        EnginePipelineState* pipeline,
        GpuContext* gpu,
        uint srcWidth,
        uint srcHeight,
        string outputPath,
        int dstWidth,
        int dstHeight)
    {
        if (pipeline == null || gpu == null || pipeline->HasRenderablePacket == 0 || srcWidth == 0 || srcHeight == 0)
        {
            return false;
        }

        int latestSlot = pipeline->WriteSlot ^ 1;
        ref readonly RenderPacket latestPacket = ref (latestSlot == 0 ? ref pipeline->Packet0 : ref pipeline->Packet1);
        if (latestPacket.Valid == 0)
        {
            return false;
        }

        GpuSystem.EnsureCaptureTarget(ref *gpu, srcWidth, srcHeight);
        BatchRenderer.SubmitRenderPacket(ref *gpu, in latestPacket, captureToOffscreen: true, measureGpuWithFence: false);

        int capW = (int)gpu->CaptureWidth;
        int capH = (int)gpu->CaptureHeight;
        if (capW <= 0 || capH <= 0)
        {
            return false;
        }

        byte[] rawRgba = new byte[checked(capW * capH * 4)];
        if (!GpuSystem.ReadCaptureTextureRgba(ref *gpu, rawRgba))
        {
            return false;
        }

        int outW = dstWidth > 0 ? dstWidth : capW;
        int outH = dstHeight > 0 ? dstHeight : capH;
        byte[] outRgba = HubThumbnailCache.ResampleRgba(rawRgba, capW, capH, outW, outH);

        string fullOut = Path.GetFullPath(outputPath);
        string? dir = Path.GetDirectoryName(fullOut);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        string tmpPath = fullOut + ".tmp";
        try
        {
            using (var fs = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None, 32768))
            {
                var writer = new StbImageWriteSharp.ImageWriter();
                writer.WritePng(outRgba, outW, outH, StbImageWriteSharp.ColorComponents.RedGreenBlueAlpha, fs);
                fs.Flush();
            }

            File.Move(tmpPath, fullOut, overwrite: true);
            return true;
        }
        catch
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

            return false;
        }
    }

    private static void CaptureLatestPacketToPng(
        EnginePipelineState* pipeline,
        GpuContext* gpu,
        uint width,
        uint height,
        string path)
    {
        if (pipeline == null || gpu == null || pipeline->HasRenderablePacket == 0)
        {
            return;
        }

        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        int latestSlot = pipeline->WriteSlot ^ 1;
        ref readonly RenderPacket latestPacket = ref (latestSlot == 0 ? ref pipeline->Packet0 : ref pipeline->Packet1);
        GpuSystem.EnsureCaptureTarget(ref *gpu, width, height);
        BatchRenderer.SubmitRenderPacket(ref *gpu, in latestPacket, captureToOffscreen: true, measureGpuWithFence: false);
        GpuSystem.SaveCaptureTextureToPng(ref *gpu, path);
    }
}
