using System;
using System.Buffers;
using System.IO;
using System.Text;
using System.Text.Json;

namespace LidarBridge;

public enum AlignStep : byte
{
    None = 0,
    ChooseMount = 1,
    BgCapture = 2,
    TouchPoint1 = 3,
    TouchPoint2 = 4,
    FineTune = 5,
}

/// <summary>
/// Single-threaded headless sidecar session owning WallCalibration, LidarDetectorState,
/// WallPulse's 4-mount guided alignment wizard, and the NDJSON stdin/stdout protocol.
/// Designed to be driven both by Program.cs and deterministically in-process by unit tests.
/// </summary>
public sealed class BridgeSession
{
    public const string ProtocolVersion = "1.0.0";
    public const float BgNoRevTimeoutSec = 8.0f;
    public const int MaxDebugDotsWire = 128;

    private const float StatusIntervalSec = 0.15f;    // ~6.7 Hz heartbeat (within 5-10 Hz)
    private const float DebugDotsIntervalSec = 0.055f; // ~18 Hz when enabled (within 15-20 Hz)

    private readonly Stream _stdoutStream;
    private readonly Action<string>? _stderrLog;
    private readonly LidarSerialReader? _serial;
    private readonly string _calibrationPath;
    private readonly bool _noSerial;

    private readonly ArrayBufferWriter<byte> _writeBuf = new ArrayBufferWriter<byte>(4096);
    private readonly byte[] _drainBuf = new byte[4096];
    private readonly WallHitInput[] _hitScratch = new WallHitInput[32];

    private WallCalibration _calibration;
    private WallCalibration _alignBackupCalibration;
    private LidarDetectorConfig _config;
    private readonly LidarDetectorState _detector;
    private string _comPort = "AUTO";

    private AlignStep _alignStep = AlignStep.None;
    private float _alignAspect = 16f / 9f;
    private float _alignPt1SxMm;
    private float _alignPt1SyMm;
    private float _alignPt2SxMm;
    private float _alignPt2SyMm;

    private bool _standaloneBgActive;
    private float _bgNoRevTimerSec;
    private int _bgLastObservedRevsDone;

    private bool _debugDotsEnabled;
    private bool _debugDotsDirty;
    private float _debugDotsTimerSec;
    private ulong _lastDebugRevSent;

    private float _statusTimerSec;
    private bool _statusDirty;
    private string _lastStatusDigest = string.Empty;
    private string _overrideMessage = string.Empty;
    private LidarConnStatus _lastSerialStatus = LidarConnStatus.Disconnected;
    private int _lastPortsGeneration = -1;

    private float _scanHz;
    private float _revWindowSec;
    private int _revWindowCount;
    private float _timeSinceLastRevSec = 999f;

    private int _nextHitId = 1;
    private bool _shutdownRequested;
    private bool _started;

    public BridgeSession(
        Stream stdoutStream,
        string calibrationPath,
        LidarSerialReader? serial = null,
        bool noSerial = false,
        string? portOverride = null,
        Action<string>? stderrLog = null)
    {
        _stdoutStream = stdoutStream;
        _calibrationPath = string.IsNullOrWhiteSpace(calibrationPath)
            ? CalibrationStorage.GetDefaultCalibrationPath()
            : calibrationPath;
        _serial = serial;
        _noSerial = noSerial || serial == null;
        _stderrLog = stderrLog;

        _calibration = WallCalibration.Default();
        _alignBackupCalibration = _calibration;
        _config = LidarDetectorConfig.Default();
        _detector = new LidarDetectorState();

        bool loaded = CalibrationStorage.Load(_calibrationPath, ref _calibration, ref _comPort, _detector, _stderrLog);
        if (!loaded)
        {
            _stderrLog?.Invoke($"[info] No existing calibration at {_calibrationPath}; using default Top mount calibration.");
        }

        if (!string.IsNullOrWhiteSpace(portOverride))
        {
            _comPort = portOverride.Trim();
        }

        _alignBackupCalibration = _calibration;
        WallHitDetector.BackupBackground(_detector);
    }

    public bool ShutdownRequested => _shutdownRequested;
    public WallCalibration Calibration => _calibration;
    public LidarDetectorState Detector => _detector;
    public AlignStep CurrentAlignStep => _alignStep;
    public string ComPort => _comPort;
    public bool DebugDotsEnabled => _debugDotsEnabled;

    public void Start()
    {
        if (_started)
        {
            return;
        }

        _started = true;
        if (!_noSerial && _serial != null)
        {
            _serial.Start(_comPort);
            _lastPortsGeneration = _serial.GetPortsGeneration();
        }

        EmitReady();
        EmitStatus(force: true);
    }

    public void Stop()
    {
        if (!_noSerial && _serial != null)
        {
            _serial.Stop();
        }
    }

    /// <summary>
    /// Processes one inbound NDJSON line from stdin.
    /// </summary>
    public void HandleCommandLine(string line, long nowMs)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(line);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("cmd", out JsonElement cmdEl) ||
                cmdEl.ValueKind != JsonValueKind.String)
            {
                _stderrLog?.Invoke("[warn] Ignoring malformed command without string 'cmd' property.");
                return;
            }

            string cmd = cmdEl.GetString() ?? string.Empty;
            DispatchCommand(cmd, root, nowMs);
        }
        catch (JsonException ex)
        {
            _stderrLog?.Invoke($"[warn] Failed to parse inbound JSON command: {ex.Message}");
        }
    }

    /// <summary>
    /// Advances serial drain, detector revolutions, debounce, 8s BG timeout, debug_dots, and status heartbeats.
    /// </summary>
    public void Tick(float dtSec, long nowMs)
    {
        if (dtSec < 0f || !float.IsFinite(dtSec))
        {
            dtSec = 0f;
        }

        WallHitDetector.StepDebounce(_detector, dtSec, _config.DebounceCooldownSec);

        if (_timeSinceLastRevSec < 999f)
        {
            _timeSinceLastRevSec = MathF.Min(999f, _timeSinceLastRevSec + dtSec);
        }

        if (!_noSerial && _serial != null)
        {
            _serial.CopyStatusSnapshot(out LidarConnStatus connNow, out _, out _, out _, out _, out int portsGen);
            if (connNow != _lastSerialStatus)
            {
                _lastSerialStatus = connNow;
                if (_alignStep == AlignStep.None && !_standaloneBgActive)
                {
                    _overrideMessage = string.Empty;
                }

                _statusDirty = true;
            }

            if (portsGen != _lastPortsGeneration)
            {
                _lastPortsGeneration = portsGen;
                EmitPorts();
            }

            int drained = _serial.DrainRawBytes(_drainBuf, out bool sessionReset);
            if (sessionReset)
            {
                _detector.Parser.Reset();
                _detector.RevPointCount = 0;
            }

            if (drained > 0)
            {
                FeedRawScanBytes(_drainBuf.AsSpan(0, drained), nowMs);
            }
        }

        // Scan Hz sliding window (~0.5s refresh)
        _revWindowSec += dtSec;
        if (_revWindowSec >= 0.5f)
        {
            _scanHz = _revWindowCount > 0 ? (_revWindowCount / _revWindowSec) : 0f;
            _revWindowCount = 0;
            _revWindowSec = 0f;
        }

        if (_timeSinceLastRevSec > 2.0f)
        {
            _scanHz = 0f;
            if (!IsSerialStreaming())
            {
                _detector.LastRevolutionPointCount = 0;
                _detector.LastRoiPointCount = 0;
            }
        }

        // Monitor 8s no-revolution timeout during active BG capture (standalone or wizard)
        if (_detector.BgCapturing != 0)
        {
            if (_detector.BgCaptureRevsDone != _bgLastObservedRevsDone)
            {
                _bgLastObservedRevsDone = _detector.BgCaptureRevsDone;
                _bgNoRevTimerSec = 0f;
                _statusDirty = true;
            }
            else
            {
                _bgNoRevTimerSec += dtSec;
                if (_bgNoRevTimerSec >= BgNoRevTimeoutSec)
                {
                    WallHitDetector.RestoreBackground(_detector);
                    _standaloneBgActive = false;
                    _bgNoRevTimerSec = 0f;
                    _overrideMessage = "Background capture timed out (no LiDAR scans)";
                    EmitAlignEvent("bg_timeout", _overrideMessage);
                    EmitStatus(force: true);
                }
            }
        }

        // Throttled debug_dots (~18 Hz) ONLY when explicitly enabled
        if (_debugDotsEnabled)
        {
            _debugDotsTimerSec += dtSec;
            bool hasNewRev = _detector.RevolutionsCompleted != _lastDebugRevSent;
            if (_debugDotsDirty || (hasNewRev && _debugDotsTimerSec >= DebugDotsIntervalSec))
            {
                _debugDotsDirty = false;
                _debugDotsTimerSec = 0f;
                _lastDebugRevSent = _detector.RevolutionsCompleted;
                EmitDebugDots();
            }
        }

        // Throttled status heartbeat (~6.7 Hz) OR immediate on state change
        _statusTimerSec += dtSec;
        if (_statusDirty || _statusTimerSec >= StatusIntervalSec)
        {
            EmitStatus(force: _statusTimerSec >= StatusIntervalSec);
        }
    }

    /// <summary>
    /// Feeds raw RPLIDAR SCAN stream bytes directly into the detector (used by serial drain and unit tests).
    /// </summary>
    public void FeedRawScanBytes(ReadOnlySpan<byte> rawBytes, long nowMs)
    {
        if (rawBytes.IsEmpty)
        {
            return;
        }

        ulong prevRevs = _detector.RevolutionsCompleted;
        int prevSteady = _detector.AlignSteadyRevs;

        int hitCount = WallHitDetector.FeedRawBytes(
            _detector,
            rawBytes,
            in _calibration,
            in _config,
            _hitScratch,
            out bool bgJustFinished,
            out bool alignPointJustLocked,
            nowMs);

        ulong revDelta = _detector.RevolutionsCompleted - prevRevs;
        if (revDelta > 0)
        {
            _revWindowCount += (int)Math.Min(revDelta, 1000UL);
            _timeSinceLastRevSec = 0f;
        }

        if (_detector.AlignSteadyRevs != prevSteady)
        {
            _statusDirty = true;
        }

        if (bgJustFinished)
        {
            HandleBgCaptureCompleted();
        }

        if (alignPointJustLocked)
        {
            HandleLiveAlignPointLocked();
        }

        // Emit wall hits immediately when in normal play OR FineTune live verification
        if (hitCount > 0 && (_alignStep == AlignStep.None || _alignStep == AlignStep.FineTune))
        {
            EmitHits(_hitScratch.AsSpan(0, hitCount));
        }
    }

    private void DispatchCommand(string cmd, JsonElement root, long nowMs)
    {
        switch (cmd)
        {
            case "set_debug_dots":
            {
                bool enabled = GetBool(root, "enabled", false);
                bool wasEnabled = _debugDotsEnabled;
                _debugDotsEnabled = enabled;
                if (enabled)
                {
                    _debugDotsDirty = true;
                    _debugDotsTimerSec = DebugDotsIntervalSec;
                    if (!wasEnabled)
                    {
                        EmitDebugDots();
                        _debugDotsDirty = false;
                        _debugDotsTimerSec = 0f;
                        _lastDebugRevSent = _detector.RevolutionsCompleted;
                    }
                }

                break;
            }

            case "set_port":
            {
                string requested = GetString(root, "port", "AUTO");
                _comPort = string.IsNullOrWhiteSpace(requested) ? "AUTO" : requested.Trim();
                if (!_noSerial && _serial != null)
                {
                    _serial.RequestReconnect(_comPort);
                }

                if (_alignStep == AlignStep.None)
                {
                    bool saved = CalibrationStorage.SaveAtomic(_calibrationPath, in _calibration, _comPort, _detector, _stderrLog);
                    _overrideMessage = $"Port set to {_comPort}";
                    EmitCalibration(saved, _overrideMessage);
                }
                else
                {
                    _overrideMessage = $"Port set to {_comPort}";
                }

                EmitStatus(force: true);
                break;
            }

            case "list_ports":
            {
                if (!_noSerial && _serial != null)
                {
                    _serial.RefreshPorts();
                }

                EmitPorts();
                break;
            }

            case "reload_calibration":
            {
                string prevPort = _comPort;
                bool ok = CalibrationStorage.Load(_calibrationPath, ref _calibration, ref _comPort, _detector, _stderrLog);
                if (ok)
                {
                    _alignBackupCalibration = _calibration;
                    WallHitDetector.BackupBackground(_detector);
                    if (!_noSerial && _serial != null && !string.Equals(prevPort, _comPort, StringComparison.OrdinalIgnoreCase))
                    {
                        _serial.RequestReconnect(_comPort);
                    }

                    _overrideMessage = "Calibration reloaded";
                }
                else
                {
                    _overrideMessage = "Calibration file missing or invalid; kept active settings";
                }

                EmitCalibration(saved: false, _overrideMessage);
                EmitStatus(force: true);
                break;
            }

            case "set_mount_side":
            {
                int rawMount = GetInt(root, "mountSide", _calibration.MountSide);
                float aspect = GetFloat(root, "aspect", _alignAspect);
                if (float.IsFinite(aspect) && aspect > 0.1f)
                {
                    _alignAspect = Math.Clamp(aspect, 0.5f, 3.0f);
                }

                byte side = WallCalibration.SanitizeMountSide(rawMount);
                ApplyMountSelection(side, _alignAspect);

                bool saved = false;
                if (_alignStep == AlignStep.None)
                {
                    saved = CalibrationStorage.SaveAtomic(_calibrationPath, in _calibration, _comPort, _detector, _stderrLog);
                }

                _overrideMessage = $"Mount side set to {WallCalibration.MountSideLabel(side)}";
                EmitCalibration(saved, _overrideMessage);
                EmitStatus(force: true);
                break;
            }

            case "start_bg_capture":
            {
                if (_alignStep == AlignStep.BgCapture)
                {
                    StartWizardBgCapture();
                    break;
                }

                if (!IsLidarStreaming())
                {
                    _overrideMessage = "No LiDAR connected for background capture";
                    EmitStatus(force: true);
                    break;
                }

                WallHitDetector.BackupBackground(_detector);
                WallHitDetector.BeginBackgroundCapture(_detector, _config.BgCaptureRevolutions);
                _standaloneBgActive = true;
                _bgNoRevTimerSec = 0f;
                _bgLastObservedRevsDone = 0;
                _overrideMessage = "Capturing empty-wall background";
                EmitStatus(force: true);
                break;
            }

            case "cancel_bg_capture":
            {
                if (_detector.BgCapturing != 0 || _standaloneBgActive)
                {
                    WallHitDetector.RestoreBackground(_detector);
                    _standaloneBgActive = false;
                    _bgNoRevTimerSec = 0f;
                    _overrideMessage = "Background capture cancelled";
                    EmitAlignEvent("cancelled", _overrideMessage);
                    EmitStatus(force: true);
                }

                break;
            }

            case "align_begin":
            {
                float aspect = GetFloat(root, "aspect", _alignAspect);
                if (float.IsFinite(aspect) && aspect > 0.1f)
                {
                    _alignAspect = Math.Clamp(aspect, 0.5f, 3.0f);
                }

                if (_alignStep == AlignStep.None)
                {
                    _alignBackupCalibration = _calibration;
                    WallHitDetector.BackupBackground(_detector);
                }

                _standaloneBgActive = false;
                _detector.BgCapturing = 0;
                _bgNoRevTimerSec = 0f;
                _alignPt1SxMm = 0f;
                _alignPt1SyMm = 0f;
                _alignPt2SxMm = 0f;
                _alignPt2SyMm = 0f;
                WallHitDetector.EndAlignPointCapture(_detector);
                _alignStep = AlignStep.ChooseMount;
                _overrideMessage = "Alignment started: choose mount side";
                EmitStatus(force: true);
                break;
            }

            case "align_choose_mount":
            {
                if (_alignStep == AlignStep.None)
                {
                    _alignBackupCalibration = _calibration;
                    WallHitDetector.BackupBackground(_detector);
                }

                int rawMount = GetInt(root, "mountSide", _calibration.MountSide);
                float aspect = GetFloat(root, "aspect", _alignAspect);
                if (float.IsFinite(aspect) && aspect > 0.1f)
                {
                    _alignAspect = Math.Clamp(aspect, 0.5f, 3.0f);
                }

                byte side = WallCalibration.SanitizeMountSide(rawMount);
                ApplyMountSelection(side, _alignAspect);

                _detector.BgCapturing = 0;
                _bgNoRevTimerSec = 0f;
                _bgLastObservedRevsDone = 0;
                WallHitDetector.EndAlignPointCapture(_detector);
                _alignStep = AlignStep.BgCapture;
                _overrideMessage = $"Mount set to {WallCalibration.MountSideLabel(side)}; ready for background capture";
                EmitCalibration(saved: false, _overrideMessage);
                EmitStatus(force: true);
                break;
            }

            case "align_start_bg":
            {
                StartWizardBgCapture();
                break;
            }

            case "align_skip_bg":
            {
                if (_detector.BgCapturing != 0)
                {
                    WallHitDetector.RestoreBackground(_detector);
                }

                _bgNoRevTimerSec = 0f;
                EnterTouchPoint1();
                break;
            }

            case "align_retry_pt1":
            {
                if (_alignStep == AlignStep.TouchPoint1 || _alignStep == AlignStep.TouchPoint2)
                {
                    EnterTouchPoint1();
                }

                break;
            }

            case "align_offline_click":
            {
                float u = Math.Clamp(GetFloat(root, "u", 0.5f), 0f, 1f);
                float v = Math.Clamp(GetFloat(root, "v", 0.5f), 0f, 1f);
                float aspect = GetFloat(root, "aspect", _alignAspect);
                if (float.IsFinite(aspect) && aspect > 0.1f)
                {
                    _alignAspect = Math.Clamp(aspect, 0.5f, 3.0f);
                }

                HandleOfflineAlignClick(u, v);
                break;
            }

            case "align_nudge":
            {
                float dxMm = GetFloat(root, "dxMm", 0f);
                float dyMm = GetFloat(root, "dyMm", 0f);
                float scaleMul = GetFloat(root, "scaleMul", 1f);
                float tiltDeg = GetFloat(root, "tiltDeg", 0f);
                float aspect = GetFloat(root, "aspect", _alignAspect);
                if (float.IsFinite(aspect) && aspect > 0.1f)
                {
                    _alignAspect = Math.Clamp(aspect, 0.5f, 3.0f);
                }

                if (dxMm != 0f || dyMm != 0f)
                {
                    WallCalibration.NudgeOffset(ref _calibration, dxMm, dyMm);
                }

                if (float.IsFinite(scaleMul) && scaleMul > 0f && MathF.Abs(scaleMul - 1f) > 1e-6f)
                {
                    WallCalibration.NudgeScale(ref _calibration, scaleMul, _alignAspect);
                }

                if (tiltDeg != 0f)
                {
                    WallCalibration.NudgeTilt(ref _calibration, tiltDeg);
                }

                WallCalibration.EnsureOrthonormal(ref _calibration);
                _overrideMessage = "Calibration nudged";
                EmitCalibration(saved: false, _overrideMessage);
                EmitStatus(force: true);
                break;
            }

            case "align_reset_mount":
            {
                float aspect = GetFloat(root, "aspect", _alignAspect);
                if (float.IsFinite(aspect) && aspect > 0.1f)
                {
                    _alignAspect = Math.Clamp(aspect, 0.5f, 3.0f);
                }

                _calibration = WallCalibration.DefaultForMount(_calibration.MountSide, _alignAspect);
                _overrideMessage = $"Reset to default {WallCalibration.MountSideLabel(_calibration.MountSide)} calibration";
                EmitCalibration(saved: false, _overrideMessage);
                EmitStatus(force: true);
                break;
            }

            case "align_retouch":
            {
                if (_alignStep != AlignStep.None)
                {
                    EnterTouchPoint1();
                }

                break;
            }

            case "align_save":
            {
                WallHitDetector.EndAlignPointCapture(_detector);
                _detector.BgCapturing = 0;
                _standaloneBgActive = false;
                WallCalibration.EnsureOrthonormal(ref _calibration);

                bool saved = CalibrationStorage.SaveAtomic(_calibrationPath, in _calibration, _comPort, _detector, _stderrLog);
                _alignBackupCalibration = _calibration;
                WallHitDetector.BackupBackground(_detector);
                _alignStep = AlignStep.None;
                _overrideMessage = saved ? "Calibration saved" : "Failed to save calibration";

                EmitCalibration(saved, _overrideMessage);
                EmitAlignEvent("saved", _overrideMessage);
                EmitStatus(force: true);
                break;
            }

            case "align_cancel":
            {
                if (_alignStep != AlignStep.None)
                {
                    _calibration = _alignBackupCalibration;
                    WallHitDetector.RestoreBackground(_detector);
                    WallHitDetector.EndAlignPointCapture(_detector);
                    _standaloneBgActive = false;
                    _bgNoRevTimerSec = 0f;
                    _alignStep = AlignStep.None;
                    _overrideMessage = "Alignment cancelled";

                    EmitCalibration(saved: false, _overrideMessage);
                    EmitAlignEvent("cancelled", _overrideMessage);
                    EmitStatus(force: true);
                }
                else if (_standaloneBgActive || _detector.BgCapturing != 0)
                {
                    WallHitDetector.RestoreBackground(_detector);
                    _standaloneBgActive = false;
                    _bgNoRevTimerSec = 0f;
                    _overrideMessage = "Background capture cancelled";
                    EmitAlignEvent("cancelled", _overrideMessage);
                    EmitStatus(force: true);
                }

                break;
            }

            case "inject_synthetic_hit":
            {
                float u = Math.Clamp(GetFloat(root, "u", 0.5f), 0f, 1f);
                float v = Math.Clamp(GetFloat(root, "v", 0.5f), 0f, 1f);
                string srcStr = GetString(root, "source", "lidar");
                WallHitSource src = srcStr.Equals("synthetic", StringComparison.OrdinalIgnoreCase)
                    ? WallHitSource.Synthetic
                    : srcStr.Equals("mouse", StringComparison.OrdinalIgnoreCase)
                        ? WallHitSource.Mouse
                        : WallHitSource.Lidar;

                Span<WallHitInput> single = stackalloc WallHitInput[1];
                single[0] = new WallHitInput
                {
                    U = u,
                    V = v,
                    Source = src,
                    TimestampMs = nowMs,
                };
                EmitHits(single);
                break;
            }

            case "shutdown":
            {
                _shutdownRequested = true;
                break;
            }

            default:
            {
                _stderrLog?.Invoke($"[warn] Unknown command '{cmd}'.");
                break;
            }
        }
    }

    private void ApplyMountSelection(byte side, float aspect)
    {
        bool switchingFamily = WallCalibration.IsSideMount(side) != WallCalibration.IsSideMount(_calibration.MountSide);
        bool offlineSideChange = !IsLidarStreaming() && side != _calibration.MountSide;
        float orientDot = WallCalibration.IsSideMount(side)
            ? (_calibration.CenterXMm * _calibration.RightX + _calibration.CenterYMm * _calibration.RightY)
            : (_calibration.CenterXMm * _calibration.DownX + _calibration.CenterYMm * _calibration.DownY);
        bool degenerateOrient = MathF.Abs(orientDot) < 50f;

        if (switchingFamily || offlineSideChange || degenerateOrient)
        {
            _calibration = WallCalibration.DefaultForMount(side, aspect);
        }
        else
        {
            WallCalibration.SetMountSide(ref _calibration, side);
        }
    }

    private void StartWizardBgCapture()
    {
        if (_alignStep == AlignStep.None)
        {
            _alignBackupCalibration = _calibration;
            WallHitDetector.BackupBackground(_detector);
        }

        _alignStep = AlignStep.BgCapture;
        WallHitDetector.EndAlignPointCapture(_detector);
        WallHitDetector.BeginBackgroundCapture(_detector, _config.BgCaptureRevolutions);
        _bgNoRevTimerSec = 0f;
        _bgLastObservedRevsDone = 0;
        _overrideMessage = "Capturing empty-wall background";
        EmitStatus(force: true);
    }

    private void EnterTouchPoint1()
    {
        _alignStep = AlignStep.TouchPoint1;
        _alignPt1SxMm = 0f;
        _alignPt1SyMm = 0f;
        _alignPt2SxMm = 0f;
        _alignPt2SyMm = 0f;
        WallHitDetector.BeginAlignPointCapture(_detector, requireBg: true);
        _overrideMessage = "Touch target point 1";
        EmitStatus(force: true);
    }

    private void HandleBgCaptureCompleted()
    {
        _bgNoRevTimerSec = 0f;
        if (_alignStep == AlignStep.None)
        {
            _standaloneBgActive = false;
            bool saved = CalibrationStorage.SaveAtomic(_calibrationPath, in _calibration, _comPort, _detector, _stderrLog);
            WallHitDetector.BackupBackground(_detector);
            _overrideMessage = saved ? "Background captured and saved" : "Background captured (save failed)";
            EmitCalibration(saved, _overrideMessage);
            EmitAlignEvent("bg_complete", _overrideMessage);
            EmitStatus(force: true);
        }
        else if (_alignStep == AlignStep.BgCapture)
        {
            // Keep in memory until align_save so align_cancel can revert cleanly!
            _alignStep = AlignStep.TouchPoint1;
            _alignPt1SxMm = 0f;
            _alignPt1SyMm = 0f;
            _alignPt2SxMm = 0f;
            _alignPt2SyMm = 0f;
            WallHitDetector.BeginAlignPointCapture(_detector, requireBg: true);
            _overrideMessage = "Background captured; touch target point 1";
            EmitAlignEvent("bg_complete", _overrideMessage);
            EmitStatus(force: true);
        }
    }

    private void HandleLiveAlignPointLocked()
    {
        if (_alignStep == AlignStep.TouchPoint1)
        {
            float sx = _detector.AlignLockedSxMm;
            float sy = _detector.AlignLockedSyMm;
            _detector.AlignPointLocked = 0;
            LockPoint1(sx, sy);
        }
        else if (_alignStep == AlignStep.TouchPoint2)
        {
            float candSx = _detector.AlignLockedSxMm;
            float candSy = _detector.AlignLockedSyMm;
            _detector.AlignPointLocked = 0;

            float d1x = candSx - _alignPt1SxMm;
            float d1y = candSy - _alignPt1SyMm;
            float minSpanSq = WallCalibration.MinTwoPointSpanMm * WallCalibration.MinTwoPointSpanMm;
            if (d1x * d1x + d1y * d1y < minSpanSq)
            {
                WallHitDetector.BeginAlignPointCapture(
                    _detector,
                    _alignPt1SxMm,
                    _alignPt1SyMm,
                    WallCalibration.MinTwoPointSpanMm,
                    requireBg: true);
                return;
            }

            LockPoint2AndSolve(candSx, candSy);
        }
    }

    private void HandleOfflineAlignClick(float u, float v)
    {
        if (_alignStep == AlignStep.TouchPoint1)
        {
            WallCalibration.UnprojectWallToSensor(in _calibration, u, v, out float sx, out float sy);
            LockPoint1(sx, sy);
        }
        else if (_alignStep == AlignStep.TouchPoint2)
        {
            WallCalibration.UnprojectWallToSensor(in _calibration, u, v, out float candSx, out float candSy);
            float d1x = candSx - _alignPt1SxMm;
            float d1y = candSy - _alignPt1SyMm;
            float minSpanSq = WallCalibration.MinTwoPointSpanMm * WallCalibration.MinTwoPointSpanMm;
            if (d1x * d1x + d1y * d1y < minSpanSq)
            {
                _overrideMessage = "Point 2 must be at least 250mm from Point 1";
                EmitStatus(force: true);
                return;
            }

            LockPoint2AndSolve(candSx, candSy);
        }
    }

    private void LockPoint1(float sx, float sy)
    {
        _alignPt1SxMm = sx;
        _alignPt1SyMm = sy;
        _alignStep = AlignStep.TouchPoint2;
        WallHitDetector.BeginAlignPointCapture(
            _detector,
            _alignPt1SxMm,
            _alignPt1SyMm,
            WallCalibration.MinTwoPointSpanMm,
            requireBg: true);
        _overrideMessage = "Point 1 locked; touch target point 2";
        EmitAlignEvent("pt1_locked", _overrideMessage);
        EmitStatus(force: true);
    }

    private void LockPoint2AndSolve(float sx, float sy)
    {
        _alignPt2SxMm = sx;
        _alignPt2SyMm = sy;
        WallHitDetector.EndAlignPointCapture(_detector);
        _calibration = WallCalibration.SolveFromTwoPoints(
            _alignPt1SxMm,
            _alignPt1SyMm,
            _alignPt2SxMm,
            _alignPt2SyMm,
            _calibration.MountSide,
            _alignAspect,
            WallCalibration.DefaultTargetInset);
        _alignStep = AlignStep.FineTune;
        _overrideMessage = "2-point alignment solved; fine-tune or save";
        EmitCalibration(saved: false, _overrideMessage);
        EmitAlignEvent("pt2_solved", _overrideMessage);
        EmitStatus(force: true);
    }

    private bool IsSerialStreaming()
    {
        if (_noSerial || _serial == null)
        {
            return false;
        }

        _serial.CopyStatusSnapshot(out LidarConnStatus st, out _, out _, out _, out _, out _);
        return st == LidarConnStatus.Streaming;
    }

    private bool IsLidarStreaming()
        => IsSerialStreaming() || (_detector.LastRevolutionPointCount > 0 && _timeSinceLastRevSec <= 2.5f);

    private string[] GetCurrentPorts()
    {
        if (!_noSerial && _serial != null)
        {
            return _serial.GetPortsWithAuto();
        }

        return new[] { "AUTO" };
    }

    private static string AlignStepToWire(AlignStep step) => step switch
    {
        AlignStep.ChooseMount => "choose_mount",
        AlignStep.BgCapture => "bg_capture",
        AlignStep.TouchPoint1 => "touch1",
        AlignStep.TouchPoint2 => "touch2",
        AlignStep.FineTune => "fine_tune",
        _ => "none",
    };

    private static string HitSourceToWire(WallHitSource source) => source switch
    {
        WallHitSource.Synthetic => "synthetic",
        WallHitSource.Mouse => "mouse",
        _ => "lidar",
    };

    private static float SafeFloat(float value) => float.IsFinite(value) ? value : 0f;

    private void WriteCalibrationObject(Utf8JsonWriter w)
    {
        w.WriteStartObject();
        w.WriteNumber("schemaVersion"u8, WallCalibration.SchemaVersion);
        w.WriteNumber("mountSide"u8, WallCalibration.SanitizeMountSide(_calibration.MountSide));
        w.WriteNumber("centerXMm"u8, SafeFloat(_calibration.CenterXMm));
        w.WriteNumber("centerYMm"u8, SafeFloat(_calibration.CenterYMm));
        w.WriteNumber("rightX"u8, SafeFloat(_calibration.RightX));
        w.WriteNumber("rightY"u8, SafeFloat(_calibration.RightY));
        w.WriteNumber("downX"u8, SafeFloat(_calibration.DownX));
        w.WriteNumber("downY"u8, SafeFloat(_calibration.DownY));
        w.WriteNumber("wallWidthMm"u8, SafeFloat(_calibration.WallWidthMm));
        w.WriteNumber("wallHeightMm"u8, SafeFloat(_calibration.WallHeightMm));
        w.WriteString("comPort"u8, _comPort);
        w.WriteBoolean("bgCaptured"u8, _detector.BgCaptured != 0);
        w.WriteEndObject();
    }

    private void EmitReady()
    {
        string[] ports = GetCurrentPorts();
        _writeBuf.Clear();
        using (var w = new Utf8JsonWriter(_writeBuf))
        {
            w.WriteStartObject();
            w.WriteString("type"u8, "ready"u8);
            w.WriteString("version"u8, ProtocolVersion);
            w.WritePropertyName("calibration"u8);
            WriteCalibrationObject(w);
            w.WriteStartArray("ports"u8);
            for (int i = 0; i < ports.Length; i++)
            {
                w.WriteStringValue(ports[i]);
            }

            w.WriteEndArray();
            w.WriteEndObject();
        }

        FlushJsonLine();
    }

    private void EmitPorts()
    {
        string[] ports = GetCurrentPorts();
        _writeBuf.Clear();
        using (var w = new Utf8JsonWriter(_writeBuf))
        {
            w.WriteStartObject();
            w.WriteString("type"u8, "ports"u8);
            w.WriteStartArray("ports"u8);
            for (int i = 0; i < ports.Length; i++)
            {
                w.WriteStringValue(ports[i]);
            }

            w.WriteEndArray();
            w.WriteEndObject();
        }

        FlushJsonLine();
    }

    private void EmitStatus(bool force)
    {
        bool connected = false;
        string port = _comPort;
        string? resolvedPort = null;
        int baud = 0;
        string serialMessage = _noSerial ? "Offline test mode (--no-serial)" : "Waiting for LiDAR";

        if (!_noSerial && _serial != null)
        {
            _serial.CopyStatusSnapshot(
                out LidarConnStatus connSt,
                out string targetPort,
                out resolvedPort,
                out baud,
                out serialMessage,
                out _);
            connected = connSt == LidarConnStatus.Streaming;
            port = targetPort;
        }

        bool bgCapturing = _detector.BgCapturing != 0;
        bool bgCaptured = _detector.BgCaptured != 0;
        float bgProgress = bgCapturing
            ? (_detector.BgCaptureTargetRevs > 0
                ? Math.Clamp((float)_detector.BgCaptureRevsDone / _detector.BgCaptureTargetRevs, 0f, 1f)
                : 0f)
            : (bgCaptured ? 1f : 0f);

        float alignLockProgress = (_alignStep == AlignStep.TouchPoint1 || _alignStep == AlignStep.TouchPoint2)
            ? Math.Clamp((float)_detector.AlignSteadyRevs / LidarDetectorState.AlignSteadyTargetRevs, 0f, 1f)
            : 0f;

        string stepWire = AlignStepToWire(_alignStep);
        string message = !string.IsNullOrEmpty(_overrideMessage) ? _overrideMessage : serialMessage;

        if (!force)
        {
            string digest = $"{connected}|{port}|{resolvedPort}|{baud}|{bgCaptured}|{bgCapturing}|{bgProgress:F2}|{_calibration.MountSide}|{_calibration.WallWidthMm:F0}|{_calibration.WallHeightMm:F0}|{stepWire}|{alignLockProgress:F2}|{message}";
            if (string.Equals(digest, _lastStatusDigest, StringComparison.Ordinal))
            {
                _statusDirty = false;
                return;
            }

            _lastStatusDigest = digest;
        }
        else
        {
            _lastStatusDigest = $"{connected}|{port}|{resolvedPort}|{baud}|{bgCaptured}|{bgCapturing}|{bgProgress:F2}|{_calibration.MountSide}|{_calibration.WallWidthMm:F0}|{_calibration.WallHeightMm:F0}|{stepWire}|{alignLockProgress:F2}|{message}";
        }

        _statusDirty = false;
        _statusTimerSec = 0f;

        _writeBuf.Clear();
        using (var w = new Utf8JsonWriter(_writeBuf))
        {
            w.WriteStartObject();
            w.WriteString("type"u8, "status"u8);
            w.WriteBoolean("connected"u8, connected);
            w.WriteString("port"u8, port);
            if (resolvedPort != null)
            {
                w.WriteString("resolvedPort"u8, resolvedPort);
            }
            else
            {
                w.WriteNull("resolvedPort"u8);
            }

            w.WriteNumber("baud"u8, baud);
            w.WriteNumber("scanHz"u8, MathF.Round(SafeFloat(_scanHz), 2));
            w.WriteBoolean("bgCaptured"u8, bgCaptured);
            w.WriteNumber("bgProgress"u8, MathF.Round(SafeFloat(bgProgress), 3));
            w.WriteBoolean("bgCapturing"u8, bgCapturing);
            w.WriteNumber("mountSide"u8, WallCalibration.SanitizeMountSide(_calibration.MountSide));
            w.WriteNumber("wallWidthMm"u8, MathF.Round(SafeFloat(_calibration.WallWidthMm), 1));
            w.WriteNumber("wallHeightMm"u8, MathF.Round(SafeFloat(_calibration.WallHeightMm), 1));
            w.WriteString("alignStep"u8, stepWire);
            w.WriteNumber("alignLockProgress"u8, MathF.Round(SafeFloat(alignLockProgress), 3));
            w.WriteString("lastMessage"u8, message);
            w.WriteEndObject();
        }

        FlushJsonLine();
    }

    private void EmitHits(ReadOnlySpan<WallHitInput> hits)
    {
        if (hits.IsEmpty)
        {
            return;
        }

        _writeBuf.Clear();
        using (var w = new Utf8JsonWriter(_writeBuf))
        {
            w.WriteStartObject();
            w.WriteString("type"u8, "hits"u8);
            w.WriteStartArray("hits"u8);
            for (int i = 0; i < hits.Length; i++)
            {
                ref readonly WallHitInput h = ref hits[i];
                w.WriteStartObject();
                w.WriteNumber("id"u8, _nextHitId++);
                w.WriteNumber("u"u8, Math.Clamp(SafeFloat(h.U), 0f, 1f));
                w.WriteNumber("v"u8, Math.Clamp(SafeFloat(h.V), 0f, 1f));
                w.WriteString("source"u8, HitSourceToWire(h.Source));
                w.WriteNumber("timestampMs"u8, h.TimestampMs);
                w.WriteEndObject();
            }

            w.WriteEndArray();
            w.WriteEndObject();
        }

        FlushJsonLine();
    }

    private void EmitDebugDots()
    {
        int total = _detector.DebugPointCount;
        int emitCount = Math.Min(total, MaxDebugDotsWire);

        _writeBuf.Clear();
        using (var w = new Utf8JsonWriter(_writeBuf))
        {
            w.WriteStartObject();
            w.WriteString("type"u8, "debug_dots"u8);
            w.WriteStartArray("dots"u8);
            for (int i = 0; i < emitCount; i++)
            {
                int idx = total <= MaxDebugDotsWire ? i : (int)((long)i * total / MaxDebugDotsWire);
                ref readonly ProjectedScanPoint pt = ref _detector.DebugPoints[idx];
                w.WriteStartObject();
                w.WriteNumber("u"u8, MathF.Round(SafeFloat(pt.U), 4));
                w.WriteNumber("v"u8, MathF.Round(SafeFloat(pt.V), 4));
                w.WriteBoolean("fg"u8, pt.IsForeground != 0);
                w.WriteEndObject();
            }

            w.WriteEndArray();
            w.WriteEndObject();
        }

        FlushJsonLine();
    }

    private void EmitCalibration(bool saved, string message)
    {
        _writeBuf.Clear();
        using (var w = new Utf8JsonWriter(_writeBuf))
        {
            w.WriteStartObject();
            w.WriteString("type"u8, "calibration"u8);
            w.WritePropertyName("calibration"u8);
            WriteCalibrationObject(w);
            w.WriteBoolean("saved"u8, saved);
            w.WriteString("message"u8, message);
            w.WriteEndObject();
        }

        FlushJsonLine();
    }

    private void EmitAlignEvent(string eventName, string message)
    {
        _writeBuf.Clear();
        using (var w = new Utf8JsonWriter(_writeBuf))
        {
            w.WriteStartObject();
            w.WriteString("type"u8, "align_event"u8);
            w.WriteString("event"u8, eventName);
            w.WriteString("step"u8, AlignStepToWire(_alignStep));
            w.WritePropertyName("calibration"u8);
            WriteCalibrationObject(w);
            w.WriteString("message"u8, message);
            w.WriteEndObject();
        }

        FlushJsonLine();
    }

    private void FlushJsonLine()
    {
        Span<byte> nl = _writeBuf.GetSpan(1);
        nl[0] = (byte)'\n';
        _writeBuf.Advance(1);

        _stdoutStream.Write(_writeBuf.WrittenSpan);
        _stdoutStream.Flush();
    }

    private static bool GetBool(JsonElement obj, string prop, bool fallback)
    {
        if (obj.TryGetProperty(prop, out JsonElement el))
        {
            if (el.ValueKind == JsonValueKind.True)
            {
                return true;
            }

            if (el.ValueKind == JsonValueKind.False)
            {
                return false;
            }
        }

        return fallback;
    }

    private static int GetInt(JsonElement obj, string prop, int fallback)
    {
        if (obj.TryGetProperty(prop, out JsonElement el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out int v))
        {
            return v;
        }

        return fallback;
    }

    private static float GetFloat(JsonElement obj, string prop, float fallback)
    {
        if (obj.TryGetProperty(prop, out JsonElement el) && el.ValueKind == JsonValueKind.Number && el.TryGetSingle(out float v) && float.IsFinite(v))
        {
            return v;
        }

        return fallback;
    }

    private static string GetString(JsonElement obj, string prop, string fallback)
    {
        if (obj.TryGetProperty(prop, out JsonElement el) && el.ValueKind == JsonValueKind.String)
        {
            return el.GetString() ?? fallback;
        }

        return fallback;
    }
}
