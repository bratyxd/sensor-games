using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using BringEngine.Assets;
using BringEngine.Assets.Bundles;
using BringEngine.Audio;
using BringEngine.Core.Logging;
using BringEngine.Core.Math;
using BringEngine.Core.Memory;
using BringEngine.Core.Profiling;
using BringEngine.Rendering;
using BringEngine.Rendering.Gpu;
using BringEngine.Rendering.Platform;
using BringEngine.Simulation.Input;
using BringEngine.Simulation.Scenes;
using BringEngine.Simulation.World;
using SensorGame.Sdk.Wall;

namespace SensorGame.Sdk.Contracts;

/// <summary>
/// Per-game explicit native allocators allocated by SensorHub (or standalone SimTests) for an active game plugin.
/// - Persistent: lifetime game tables & config (lives until plugin Shutdown).
/// - Level: reset in O(1) via ResetLevel() on round/level restart.
/// - Frame: reset in O(1) via BeginFrame() every frame.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct GameAllocators
{
    public LinearArena Persistent;
    public LinearArena Level;
    public LinearArena Frame;

    public static GameAllocators Create(
        nuint persistentBytes = 2 * 1024 * 1024,
        nuint levelBytes = 4 * 1024 * 1024,
        nuint frameBytes = 1024 * 1024)
    {
        return new GameAllocators
        {
            Persistent = LinearArena.Create(persistentBytes, StringId.Hash("GamePersistent").Value),
            Level = LinearArena.Create(levelBytes, StringId.Hash("GameLevel").Value),
            Frame = LinearArena.Create(frameBytes, StringId.Hash("GameFrame").Value),
        };
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void BeginFrame() => Frame.Reset();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void ResetLevel() => Level.Reset();

    public void Dispose()
    {
        Frame.Dispose();
        Level.Dispose();
        Persistent.Dispose();
    }
}

/// <summary>
/// Live Hub-owned runtime flags mirrored to the active game plugin every tick/frame with zero GC.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct HubRuntimeFlags
{
    public byte OverlayOpen;
    public byte DebugOverlayEnabled;
    public byte SoundEnabled;
    public byte MouseTestEnabled;
    public byte ReducedMotion;
    public byte KindergartenMode;
    public LidarConnStatus LidarStatus;
    public float MasterVolume;

    public readonly bool IsOverlayOpen => OverlayOpen != 0;

    public readonly bool IsDebugOverlayEnabled => DebugOverlayEnabled != 0;

    public readonly bool IsSoundEnabled => SoundEnabled != 0;

    public readonly bool IsMouseTestEnabled => MouseTestEnabled != 0;

    public readonly bool IsReducedMotion => ReducedMotion != 0;

    public readonly bool IsKindergartenMode => KindergartenMode != 0;

    public static HubRuntimeFlags Default() => new HubRuntimeFlags
    {
        OverlayOpen = 0,
        DebugOverlayEnabled = 0,
        SoundEnabled = 1,
        MouseTestEnabled = 1,
        ReducedMotion = 0,
        KindergartenMode = 0,
        LidarStatus = LidarConnStatus.Disconnected,
        MasterVolume = 1.0f,
    };
}

/// <summary>
/// Thread-safe read-only snapshot of the Hub window dimensions/state plus Main-Thread <see cref="PlatformWindow"/> pointer.
/// Never dereference <see cref="Platform"/> from the Logic Thread.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct WindowState
{
    public PlatformWindow* Platform;
    public int PixelWidth;
    public int PixelHeight;
    public int LogicalWidth;
    public int LogicalHeight;
    public int DisplayIndex;
    public WindowMode Mode;
    public byte Focused;
    public byte Minimized;
    public byte CursorHidden;

    public readonly float AspectRatio => PixelHeight > 0 ? (float)PixelWidth / PixelHeight : (16f / 9f);

    public static WindowState FromPlatform(PlatformWindow* platform)
    {
        if (platform == null)
        {
            return FromHeadless();
        }

        return new WindowState
        {
            Platform = platform,
            PixelWidth = platform->PixelWidth > 0 ? platform->PixelWidth : platform->Width,
            PixelHeight = platform->PixelHeight > 0 ? platform->PixelHeight : platform->Height,
            LogicalWidth = platform->LogicalWidth > 0 ? platform->LogicalWidth : platform->Width,
            LogicalHeight = platform->LogicalHeight > 0 ? platform->LogicalHeight : platform->Height,
            DisplayIndex = platform->DisplayIndex,
            Mode = platform->Mode,
            Focused = platform->Focused,
            Minimized = platform->Minimized,
            CursorHidden = platform->CursorHidden,
        };
    }

    public static WindowState FromHeadless(int width = 1280, int height = 720) => new WindowState
    {
        Platform = null,
        PixelWidth = width > 0 ? width : 1280,
        PixelHeight = height > 0 ? height : 720,
        LogicalWidth = width > 0 ? width : 1280,
        LogicalHeight = height > 0 ? height : 720,
        DisplayIndex = 0,
        Mode = WindowMode.Windowed,
        Focused = 1,
        Minimized = 0,
        CursorHidden = 1,
    };
}

/// <summary>
/// Shared Bring Engine rendering configuration and reserved Hub overlay layer/depth contracts.
/// Hub reserves LayerMask <c>1u &lt;&lt; 29</c> (DepthOrder 110) for the permanent Settings/Feedback/Back-to-Hub overlay
/// and LayerMask <c>1u &lt;&lt; 30</c> (DepthOrder 1000) for Bring Engine's ProfilerOverlay.
/// Games should use standard world layers (<c>0..28</c>) and HUD LayerMask <c>1u &lt;&lt; 31</c> (DepthOrder 100).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct RenderConfig
{
    public const uint DefaultGameHudLayerMask = 1u << 31;
    public const int DefaultGameHudDepthOrder = 100;
    public const uint DefaultHubOverlayLayerMask = 1u << 29;
    public const int DefaultHubOverlayDepthOrder = 110;
    public const uint DefaultProfilerLayerMask = 1u << 30;
    public const int DefaultProfilerDepthOrder = 1000;

    public float ViewportWidth;
    public float ViewportHeight;
    public float VirtualHeight;
    public float AspectRatio;
    public float VirtualWidth;
    public ColorF ClearColor;
    public SceneLighting Lighting;
    public PostFxSettings PostFx;
    public RenderShaderDefaults BuiltinShaders;
    public uint GameHudLayerMask;
    public uint HubOverlayLayerMask;
    public uint ProfilerLayerMask;
    public byte IsHeadless;

    public static RenderConfig Default(
        float viewportWidth = 1280f,
        float viewportHeight = 720f,
        bool headless = false)
    {
        float w = viewportWidth > 1f ? viewportWidth : 1280f;
        float h = viewportHeight > 1f ? viewportHeight : 720f;
        float aspect = w / h;
        float vh = WallCalibration.DefaultVirtualHeight;
        return new RenderConfig
        {
            ViewportWidth = w,
            ViewportHeight = h,
            VirtualHeight = vh,
            AspectRatio = aspect,
            VirtualWidth = vh * aspect,
            ClearColor = new ColorF(0.05f, 0.07f, 0.11f, 1.0f),
            Lighting = SceneLighting.Default,
            PostFx = PostFxSettings.Disabled,
            BuiltinShaders = default,
            GameHudLayerMask = DefaultGameHudLayerMask,
            HubOverlayLayerMask = DefaultHubOverlayLayerMask,
            ProfilerLayerMask = DefaultProfilerLayerMask,
            IsHeadless = (byte)(headless ? 1 : 0),
        };
    }
}

/// <summary>
/// Aggregates Hub-owned Bring Engine v0.26.0 native pointers so game plugins share one live engine instance.
/// <see cref="Gpu"/> and <see cref="Window"/> are null in headless mode and MUST only be touched on the Main Thread.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct EngineContext
{
    public EngineWorld* World;
    public EngineAllocators* Allocators;
    public GpuContext* Gpu;
    public PlatformWindow* Window;
    public AssetRegistry* Assets;
    public AudioState* Audio;
    public LogState* Log;
    public FrameProfiler* Profiler;
    public byte IsHeadless;
}

/// <summary>
/// Zero-GC unmanaged span view over <see cref="WallHitInput"/> impacts generated for the current fixed tick.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public readonly unsafe struct WallHitSpan
{
    public readonly WallHitInput* Data;
    public readonly int Length;

    public WallHitSpan(WallHitInput* data, int length)
    {
        Data = data;
        Length = data != null && length > 0 ? length : 0;
    }

    public static WallHitSpan Empty => default;

    public bool IsEmpty => Data == null || Length <= 0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ReadOnlySpan<WallHitInput> AsSpan() =>
        Data != null && Length > 0
            ? new ReadOnlySpan<WallHitInput>(Data, Length)
            : ReadOnlySpan<WallHitInput>.Empty;

    public ref readonly WallHitInput this[int index]
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            if ((uint)index >= (uint)Length || Data == null)
            {
                throw new IndexOutOfRangeException();
            }

            return ref Data[index];
        }
    }
}

/// <summary>
/// Zero-GC per-fixed-tick input packet handed to <see cref="ISensorGamePlugin.StepFixed"/>.
/// When <see cref="RuntimeFlags"/>.<see cref="HubRuntimeFlags.IsOverlayOpen"/> is true, Hub suppresses gameplay wall hits
/// and masks gameplay mouse/keyboard inputs so the common overlay owns input exclusively.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct SensorGameFrameInput
{
    public InputState Input;
    public WallHitSpan WallHits;
    public WallCalibration Calibration;
    public HubRuntimeFlags RuntimeFlags;
    public float ViewportWidth;
    public float ViewportHeight;
    public ulong HubTick;

    public readonly ReadOnlySpan<WallHitInput> Hits => WallHits.AsSpan();

    public readonly float AspectRatio => ViewportHeight > 0f ? ViewportWidth / ViewportHeight : (16f / 9f);
}

/// <summary>
/// Complete unmanaged host context handed by SensorHub to a loaded <see cref="ISensorGamePlugin"/>.
/// Exposes Hub-owned Bring Engine pointers, per-game isolated <see cref="SceneManager"/>/<see cref="BundleManager"/>/<see cref="GameAllocators"/>,
/// live <see cref="WallCalibration"/>, zero-GC <see cref="WallHits"/>, <see cref="HubRuntimeFlags"/>, and the game's root directory path.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct SensorGameHostContext
{
    // Hub-owned Bring Engine context
    public EngineContext* Engine;
    public WindowState* Window;
    public AssetRegistry* Assets;
    public AudioState* Audio;
    public LogState* Log;
    public RenderConfig RenderConfig;

    // Optional mutable pointers for game plugins to customize lighting, Post-FX, clear color, or direct packet extraction
    public SceneLighting* ActiveLighting;
    public PostFxSettings* ActivePostFx;
    public ColorF* ActiveClearColor;
    public RenderPacket* OutputRenderPacket;

    // Per-game isolated runtime containers owned by Hub's per-game LinearArena
    public SceneManager* Scenes;
    public BundleManager* Bundles;
    public GameAllocators* Allocators;

    // Interactive wall state & runtime flags
    public WallCalibration Calibration;
    public WallHitSpan WallHits;
    public HubRuntimeFlags RuntimeFlags;

    // Game asset root directory & Hub signaling
    public FixedString256 GameRootDir;
    public byte* ReturnToHubRequested;

    public float DeltaTime;
    public ulong HubTick;

    public readonly EngineWorld* World => Engine != null ? Engine->World : null;

    public readonly EngineAllocators* EngineAllocators => Engine != null ? Engine->Allocators : null;

    public readonly GpuContext* Gpu => Engine != null ? Engine->Gpu : null;

    public readonly FrameProfiler* Profiler => Engine != null ? Engine->Profiler : null;

    public readonly bool IsHeadless => RenderConfig.IsHeadless != 0 || (Engine != null && Engine->IsHeadless != 0);

    public readonly ReadOnlySpan<WallHitInput> Hits => WallHits.AsSpan();

    /// <summary>
    /// Cold-path helper returning the game plugin's root directory string (do not call inside hot loops).
    /// </summary>
    public readonly string GetGameRootDir() => GameRootDir.ToString();

    /// <summary>
    /// Cold-path helper resolving a relative path inside the game's root directory (e.g. <c>"assets/tuning.json"</c>).
    /// </summary>
    public readonly string ResolveGamePath(string relativePath)
    {
        if (string.IsNullOrEmpty(relativePath))
        {
            return GetGameRootDir();
        }

        if (Path.IsPathRooted(relativePath))
        {
            return relativePath;
        }

        string root = GetGameRootDir();
        return string.IsNullOrEmpty(root) ? relativePath : Path.Combine(root, relativePath);
    }

    /// <summary>
    /// Zero-GC signal asking SensorHub to cleanly exit the active game and return to the Hub launcher at the next Main-Thread barrier.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly void RequestReturnToHub()
    {
        if (ReturnToHubRequested != null)
        {
            *ReturnToHubRequested = 1;
        }
    }

    public readonly void LogInfo(string message)
    {
        if (Log != null)
        {
            LogSystem.Info(Log, message);
        }
    }

    public readonly void LogWarn(string message)
    {
        if (Log != null)
        {
            LogSystem.Warn(Log, message);
        }
    }

    public readonly void LogError(string message)
    {
        if (Log != null)
        {
            LogSystem.Error(Log, message);
        }
    }
}

/// <summary>
/// Safe managed convenience interface for cold-path host queries (e.g. metadata, logging, Hub navigation)
/// when a caller or test harness prefers managed wrappers over raw pointers.
/// </summary>
public interface ISensorGameHostServices
{
    string GameRootDir { get; }

    string HubVersion { get; }

    bool IsHeadless { get; }

    HubRuntimeFlags RuntimeFlags { get; }

    WallCalibration Calibration { get; }

    void RequestReturnToHub();

    void LogInfo(string message);

    void LogWarn(string message);

    void LogError(string message);
}
