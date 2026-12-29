using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using BringEngine.Core.Math;
using BringEngine.Core.Memory;
using BringEngine.Rendering.Platform;
using BringEngine.Simulation.Input;
using SensorGame.Sdk.Contracts;
using SensorGame.Sdk.Wall;
using SensorHub.Core;

namespace SensorHub.View;

public enum HubScreenMode : byte
{
    Launcher = 0,
    InGame = 1,
}

[StructLayout(LayoutKind.Sequential)]
public struct DebugHitRing
{
    public float U;
    public float V;
    public float AgeSec;
    public float LifetimeSec;
    public WallHitSource Source;
    public byte Active;
}

/// <summary>
/// Bridges unified <see cref="WallHitInput"/> impacts (from LiDAR or Synthetic) and SDL3 multi-touch contacts
/// into synthetic pointer clicks on a copy of <see cref="InputState"/> for Bring Engine's <c>UiSystem.BeginFrame</c>
/// (which natively reads only MouseX/MouseY/MouseButtonsDown + Keyboard/Gamepad).
/// </summary>
public struct WallUiInputBridge
{
    private float _pendingClickX;
    private float _pendingClickY;
    private byte _clickStage; // 0 = idle, 1 = press frame, 2 = release frame
    private byte _wasTouchDown;

    public void QueueWallHitClick(float u, float v, float windowWidth, float windowHeight)
    {
        float safeW = windowWidth > 1f ? windowWidth : 1280f;
        float safeH = windowHeight > 1f ? windowHeight : 720f;
        _pendingClickX = DetMath.Clamp01(u) * safeW;
        _pendingClickY = DetMath.Clamp01(v) * safeH;
        _clickStage = 1;
    }

    public InputState BuildUiInput(in InputState rawInput, float windowWidth, float windowHeight)
    {
        InputState uiInput = rawInput;

        // 1. Bridge SDL multi-touch primary finger if mouse isn't already held
        if (rawInput.TouchCount > 0 && !rawInput.IsMouseDown(0))
        {
            TouchPoint tp = rawInput.Touches[0];
            bool down = tp.Active != 0 && tp.Phase is TouchPhase.Began or TouchPhase.Moved or TouchPhase.Stationary;
            bool ended = tp.Active != 0 && tp.Phase == TouchPhase.Ended;
            bool cancelled = tp.Active != 0 && tp.Phase == TouchPhase.Cancelled;

            if (down || ended)
            {
                float safeW = windowWidth > 1f ? windowWidth : 1280f;
                float safeH = windowHeight > 1f ? windowHeight : 720f;
                // SDL3 touch coordinates are already in backing-pixel space (matching MouseX / MouseY)
                uiInput.MouseX = DetMath.Clamp(tp.X, 0f, safeW);
                uiInput.MouseY = DetMath.Clamp(tp.Y, 0f, safeH);
                _clickStage = 0;

                if (down)
                {
                    uiInput.MouseButtonsDown |= 1u;
                    if (_wasTouchDown == 0)
                    {
                        uiInput.MouseButtonsPrev &= ~1u;
                    }
                    else
                    {
                        uiInput.MouseButtonsPrev |= 1u;
                    }

                    _wasTouchDown = 1;
                }
                else
                {
                    uiInput.MouseButtonsDown &= ~1u;
                    uiInput.MouseButtonsPrev |= 1u;
                    _wasTouchDown = 0;
                }

                return uiInput;
            }

            // Cancelled or inactive touch: always clear touch-down state so next Began is never suppressed
            _wasTouchDown = 0;
            if (cancelled)
            {
                _clickStage = 0;
                uiInput.MouseButtonsDown &= ~1u;
                uiInput.MouseButtonsPrev &= ~1u;
                return uiInput;
            }
        }
        else if (_wasTouchDown != 0)
        {
            _wasTouchDown = 0;
        }

        // 2. Bridge queued WallHitInput (LiDAR / Synthetic) as a crisp 2-frame click (press -> release)
        if (_clickStage == 1)
        {
            uiInput.MouseX = _pendingClickX;
            uiInput.MouseY = _pendingClickY;
            uiInput.MouseButtonsDown |= 1u;
            uiInput.MouseButtonsPrev &= ~1u;
            _clickStage = 2;
        }
        else if (_clickStage == 2)
        {
            uiInput.MouseX = _pendingClickX;
            uiInput.MouseY = _pendingClickY;
            uiInput.MouseButtonsDown &= ~1u;
            uiInput.MouseButtonsPrev |= 1u;
            _clickStage = 0;
        }

        return uiInput;
    }
}

/// <summary>
/// Central Hub runtime coordinator holding persistent settings, installed state, LiDAR calibration/detector state,
/// Main-Thread command requests, and modal/overlay UI flags.
/// </summary>
public sealed unsafe class HubRuntimeState
{
    public const int MaxDebugHitRings = 24;
    public const int MaxDisplays = 8;

    private readonly object _cmdLock = new();

    public string DataDir { get; }

    public string LogFilePath { get; }

    public string EffectiveCatalogUrl { get; set; }

    public string EffectiveFeedbackUrl { get; set; }

    public string EffectiveFeedbackAppId { get; set; }

    public HubSettings Settings { get; }

    public HubStateData State { get; set; }

    public StartupCheckReport StartupReport { get; }

    public CatalogRefreshService RefreshService { get; }

    public FeedbackClientService FeedbackService { get; }

    public GamePluginHost PluginHost { get; }

    public HubThumbnailCache? ThumbnailCache { get; set; }

    public HubScreenMode ScreenMode { get; set; } = HubScreenMode.Launcher;

    public bool HideHubChrome { get; set; }

    public bool OverlayOpen { get; set; }

    public bool FeedbackModalOpen { get; set; }

    public bool ProfilerVisible { get; set; }

    public string NoticeBannerText { get; set; } = string.Empty;

    public bool NoticeBannerIsError { get; set; }

    public ulong HubTick { get; set; }

    public float ViewportWidth { get; set; } = 1280f;

    public float ViewportHeight { get; set; } = 720f;

    public bool WantsOsTextInput { get; set; }

    // Interactive Wall / LiDAR state
    public WallCalibration Calibration = WallCalibration.Default();
    public FixedString64 PreferredComPort = FixedString64.From("AUTO");
    public LidarDetectorConfig LidarConfig = LidarDetectorConfig.Default();
    public LidarDetectorState LidarDetector;
    public LidarConnStatus LidarStatus = LidarConnStatus.Disconnected;
    public FixedString64 LidarActivePort;
    public bool HasCalibrationFile;
    public bool LidarStarted;

    // Debug overlay visual hit rings, persistent gameplay hit queue (0-substep safe), & recent wall hit history
    public readonly DebugHitRing[] DebugRings = new DebugHitRing[MaxDebugHitRings];
    public int DebugRingCursor;
    public WallHitBuffer RecentHits;
    public WallHitBuffer PendingGameplayHits;
    public WallUiInputBridge UiInputBridge;

    public void ClearPendingGameplayHits() => PendingGameplayHits.Clear();

    // Connected display snapshot (refreshed on Main Thread)
    public readonly DisplayInfo[] Displays = new DisplayInfo[MaxDisplays];
    public int DisplayCount;
    public int CurrentDisplayIndex;

    // Main-Thread pending commands posted by Logic-Thread UI controllers
    private string? _pendingLaunchGameId;
    private string? _pendingLaunchGameDir;
    private bool _pendingReturnToHub;
    private bool _pendingStartRefresh;
    private bool _pendingCancelRefresh;
    private bool _pendingDismissRefreshModal;
    private bool _pendingReloadWallPulse;
    private bool _pendingToggleFullscreen;
    private int _pendingMoveDisplayIndex = int.MinValue;
    private bool _pendingSettingsSave;
    private bool _pendingQuit;

    public HubRuntimeState(
        string dataDir,
        string logFilePath,
        HubSettings settings,
        HubStateData state,
        StartupCheckReport startupReport,
        string effectiveCatalogUrl,
        string effectiveFeedbackUrl,
        string effectiveFeedbackAppId,
        CatalogRefreshService refreshService,
        FeedbackClientService feedbackService,
        GamePluginHost pluginHost)
    {
        DataDir = dataDir;
        LogFilePath = logFilePath;
        Settings = settings;
        State = state;
        StartupReport = startupReport;
        EffectiveCatalogUrl = effectiveCatalogUrl;
        EffectiveFeedbackUrl = effectiveFeedbackUrl;
        EffectiveFeedbackAppId = effectiveFeedbackAppId;
        RefreshService = refreshService;
        FeedbackService = feedbackService;
        PluginHost = pluginHost;

        if (startupReport.HasBanner)
        {
            NoticeBannerText = startupReport.SummaryBanner;
            NoticeBannerIsError = startupReport.GamesNeedingRefresh.Length > 0;
        }
    }

    public bool IsAnyBlockingOverlayOpen
        => OverlayOpen || FeedbackModalOpen || RefreshService.GetSnapshot().HasModalVisible;

    public bool ShouldShowOsCursor
        => OverlayOpen || FeedbackModalOpen || RefreshService.GetSnapshot().HasModalVisible ||
           ScreenMode == HubScreenMode.Launcher || Settings.MouseCursorVisible;

    public HubRuntimeFlags BuildRuntimeFlags() => new HubRuntimeFlags
    {
        OverlayOpen = (byte)(IsAnyBlockingOverlayOpen ? 1 : 0),
        DebugOverlayEnabled = (byte)((Settings.DebugOverlayEnabled || Settings.ShowCrosshairs) ? 1 : 0),
        SoundEnabled = (byte)(Settings.SoundEnabled ? 1 : 0),
        MouseTestEnabled = (byte)(Settings.MouseTestClickEnabled ? 1 : 0),
        ReducedMotion = 0,
        KindergartenMode = 0,
        LidarStatus = LidarStatus,
        MasterVolume = Settings.MasterVolume,
    };

    public void RecordDebugHit(in WallHitInput hit)
    {
        RecentHits.PushOverwriteOldest(in hit);
        int slot = DebugRingCursor % MaxDebugHitRings;
        DebugRingCursor = (slot + 1) % MaxDebugHitRings;
        DebugRings[slot] = new DebugHitRing
        {
            U = hit.U,
            V = hit.V,
            AgeSec = 0f,
            LifetimeSec = 0.65f,
            Source = hit.Source,
            Active = 1,
        };
    }

    public void StepDebugRings(float dt)
    {
        if (dt <= 0f)
        {
            return;
        }

        for (int i = 0; i < DebugRings.Length; i++)
        {
            if (DebugRings[i].Active == 0)
            {
                continue;
            }

            DebugRings[i].AgeSec += dt;
            if (DebugRings[i].AgeSec >= DebugRings[i].LifetimeSec)
            {
                DebugRings[i].Active = 0;
            }
        }
    }

    public void SetNotice(string message, bool isError)
    {
        lock (_cmdLock)
        {
            NoticeBannerText = message ?? string.Empty;
            NoticeBannerIsError = isError;
        }
    }

    public void ClearNotice()
    {
        lock (_cmdLock)
        {
            NoticeBannerText = string.Empty;
            NoticeBannerIsError = false;
        }
    }

    public void RequestLaunchGameById(string gameId)
    {
        lock (_cmdLock)
        {
            _pendingLaunchGameId = gameId;
            _pendingLaunchGameDir = null;
        }
    }

    public void RequestLaunchGameFromDir(string gameDir)
    {
        lock (_cmdLock)
        {
            _pendingLaunchGameDir = gameDir;
            _pendingLaunchGameId = null;
        }
    }

    public void RequestReturnToHub()
    {
        lock (_cmdLock)
        {
            _pendingReturnToHub = true;
        }
    }

    public void RequestStartRefresh()
    {
        lock (_cmdLock)
        {
            _pendingStartRefresh = true;
        }
    }

    public void RequestCancelRefresh()
    {
        lock (_cmdLock)
        {
            _pendingCancelRefresh = true;
        }
    }

    public void RequestDismissRefreshModal()
    {
        lock (_cmdLock)
        {
            _pendingDismissRefreshModal = true;
        }
    }

    public void RequestReloadWallPulse()
    {
        lock (_cmdLock)
        {
            _pendingReloadWallPulse = true;
        }
    }

    public void RequestToggleFullscreen()
    {
        lock (_cmdLock)
        {
            _pendingToggleFullscreen = true;
        }
    }

    public void RequestMoveDisplay(int displayIndex)
    {
        lock (_cmdLock)
        {
            _pendingMoveDisplayIndex = displayIndex;
        }
    }

    public void MarkSettingsDirty()
    {
        lock (_cmdLock)
        {
            _pendingSettingsSave = true;
        }
    }

    public void RequestQuit()
    {
        lock (_cmdLock)
        {
            _pendingQuit = true;
        }
    }

    public bool ConsumePendingCommands(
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
        out bool quit)
    {
        lock (_cmdLock)
        {
            launchGameId = _pendingLaunchGameId;
            launchGameDir = _pendingLaunchGameDir;
            returnToHub = _pendingReturnToHub;
            startRefresh = _pendingStartRefresh;
            cancelRefresh = _pendingCancelRefresh;
            dismissRefreshModal = _pendingDismissRefreshModal;
            reloadWallPulse = _pendingReloadWallPulse;
            toggleFullscreen = _pendingToggleFullscreen;
            moveDisplayIndex = _pendingMoveDisplayIndex;
            saveSettings = _pendingSettingsSave;
            quit = _pendingQuit;

            _pendingLaunchGameId = null;
            _pendingLaunchGameDir = null;
            _pendingReturnToHub = false;
            _pendingStartRefresh = false;
            _pendingCancelRefresh = false;
            _pendingDismissRefreshModal = false;
            _pendingReloadWallPulse = false;
            _pendingToggleFullscreen = false;
            _pendingMoveDisplayIndex = int.MinValue;
            _pendingSettingsSave = false;
            _pendingQuit = false;

            return launchGameId != null ||
                   launchGameDir != null ||
                   returnToHub ||
                   startRefresh ||
                   cancelRefresh ||
                   dismissRefreshModal ||
                   reloadWallPulse ||
                   toggleFullscreen ||
                   moveDisplayIndex != int.MinValue ||
                   saveSettings ||
                   quit;
        }
    }

    public List<InstalledGameRecord> GetGamesSnapshot()
    {
        HubStateData s = State;
        var list = new List<InstalledGameRecord>(s.Games.Count);
        for (int i = 0; i < s.Games.Count; i++)
        {
            list.Add(s.Games[i]);
        }

        return list;
    }
}
