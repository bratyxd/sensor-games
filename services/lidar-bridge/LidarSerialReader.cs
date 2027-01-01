using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Ports;
using System.Runtime.Versioning;
using System.Threading;
using Microsoft.Win32;

namespace LidarBridge;

/// <summary>
/// USB-UART serial reader for Slamtec RPLIDAR A2M12 / A2M8 / A1M8 (CP2102).
/// Automatically probes 256000 bps (A2M12) first and falls back to 115200 bps (A2M8/A1M8) on both AUTO and manual COM*.
/// On Windows, prioritizes USB-UART devices (CP2102 Silabser -> VCP/USB -> other -> Bluetooth BthModem last)
/// via HKLM\HARDWARE\DEVICEMAP\SERIALCOMM.
/// Runs on a dedicated background thread with a zero-GC 16 KB ring buffer, epoch-guarded auto-reconnect,
/// and clean STOP + SET_MOTOR_PWM(0) motor teardown on stop/disconnect.
/// </summary>
public sealed class LidarSerialReader : IDisposable
{
    private const int RingSize = 16384; // Power of 2
    private const int RingMask = RingSize - 1;
    private const int MaxCachedPorts = 32;

    private static readonly int[] s_baudProbeOrder =
    {
        RplidarProtocol.DefaultBaudA2M12, // 256000 bps (RPLIDAR A2M12)
        RplidarProtocol.FallbackBaud,     // 115200 bps (RPLIDAR A2M8 / A1M8)
    };

    private sealed class SessionState
    {
        public readonly long Epoch;
        public readonly ManualResetEventSlim Wake;
        public volatile int StopRequested;

        public SessionState(long epoch)
        {
            Epoch = epoch;
            Wake = new ManualResetEventSlim(false);
        }
    }

    private readonly object _lifecycleLock = new object();
    private readonly object _ringLock = new object();
    private readonly byte[] _ring = new byte[RingSize];
    private int _ringHead;
    private int _ringTail;
    private int _ringCount;
    private int _parserResetNeeded;

    private readonly object _ctrlLock = new object();
    private readonly List<string> _ports = new List<string>(MaxCachedPorts);
    private int _portsGeneration;

    private string _targetPort = "AUTO";
    private int _reconnectSeq;
    private long _sessionEpoch;
    private SessionState? _activeSession;

    private int _status = (int)LidarConnStatus.Disconnected;
    private string _activePort = string.Empty;
    private int _activeBaud;
    private string _lastMessage = "Waiting for LiDAR";

    private Thread? _thread;
    private Action<string>? _log;
    private int _started;

    public static bool IsSupportedPlatform =>
        OperatingSystem.IsWindows() || OperatingSystem.IsLinux() || OperatingSystem.IsMacOS();

    public bool IsRunning => Volatile.Read(ref _started) != 0;

    public LidarSerialReader(Action<string>? log = null)
    {
        _log = log;
    }

    public void Start(string preferredPort)
    {
        if (!IsSupportedPlatform)
        {
            return;
        }

        lock (_lifecycleLock)
        {
            if (Volatile.Read(ref _started) != 0)
            {
                return;
            }

            long epoch = Interlocked.Increment(ref _sessionEpoch);
            var session = new SessionState(epoch);
            string targetPort = string.IsNullOrWhiteSpace(preferredPort) ? "AUTO" : preferredPort.Trim();

            ClearRingBuffer(markParserReset: false);

            lock (_ctrlLock)
            {
                _targetPort = targetPort;
                _reconnectSeq++;
                _activeSession = session;
                Volatile.Write(ref _status, (int)LidarConnStatus.Disconnected);
                Volatile.Write(ref _activePort, string.Empty);
                Volatile.Write(ref _activeBaud, 0);
                Volatile.Write(ref _lastMessage, "Searching for LiDAR");
            }

            RefreshPorts();

            var thread = new Thread(() =>
            {
                if (OperatingSystem.IsWindows() || OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
                {
                    WorkerMain(session);
                }
            })
            {
                Name = "LidarBridge.Serial",
                IsBackground = true,
            };

            _thread = thread;
            try
            {
                thread.Start();
            }
            catch
            {
                Interlocked.Increment(ref _sessionEpoch);
                session.StopRequested = 1;
                lock (_ctrlLock)
                {
                    if (ReferenceEquals(_activeSession, session))
                    {
                        _activeSession = null;
                    }
                }

                _thread = null;
                session.Wake.Dispose();
                throw;
            }

            Volatile.Write(ref _started, 1);
            Log(session, $"[info] LidarSerialReader started (targetPort={targetPort}, autoBaud=256000->115200, ports={GetPortCount()})");
        }
    }

    public void Stop()
    {
        lock (_lifecycleLock)
        {
            if (Volatile.Read(ref _started) == 0)
            {
                return;
            }

            // Invalidate session epoch BEFORE signaling stop so any stalling worker cannot mutate shared state.
            Interlocked.Increment(ref _sessionEpoch);

            SessionState? session;
            lock (_ctrlLock)
            {
                session = _activeSession;
                _activeSession = null;
                if (session != null)
                {
                    session.StopRequested = 1;
                    try
                    {
                        session.Wake.Set();
                    }
                    catch (ObjectDisposedException)
                    {
                    }
                }
            }

            Thread? t = _thread;
            _thread = null;
            bool joined = true;
            if (t != null && t.IsAlive)
            {
                joined = t.Join(millisecondsTimeout: 1500);
            }

            if (joined && session != null)
            {
                try
                {
                    session.Wake.Dispose();
                }
                catch (ObjectDisposedException)
                {
                }
            }

            lock (_ctrlLock)
            {
                Volatile.Write(ref _status, (int)LidarConnStatus.Disconnected);
                Volatile.Write(ref _activePort, string.Empty);
                Volatile.Write(ref _activeBaud, 0);
                Volatile.Write(ref _lastMessage, "LiDAR stopped");
            }

            ClearRingBuffer(markParserReset: false);
            Volatile.Write(ref _started, 0);
        }
    }

    public void Dispose()
    {
        Stop();
    }

    public void RefreshPorts()
    {
        if (!IsSupportedPlatform)
        {
            return;
        }

        try
        {
            string[] raw = SerialPort.GetPortNames();
            List<(string Port, string DeviceName)> regEntries = OperatingSystem.IsWindows()
                ? ReadSerialCommRegistry()
                : new List<(string, string)>(0);

            List<string> sorted = SortPorts(raw, regEntries);

            lock (_ctrlLock)
            {
                bool changed = sorted.Count != _ports.Count;
                if (!changed)
                {
                    for (int i = 0; i < sorted.Count; i++)
                    {
                        if (!string.Equals(_ports[i], sorted[i], StringComparison.OrdinalIgnoreCase))
                        {
                            changed = true;
                            break;
                        }
                    }
                }

                if (changed)
                {
                    _ports.Clear();
                    _ports.AddRange(sorted);
                    _portsGeneration++;
                }
            }
        }
        catch
        {
            lock (_ctrlLock)
            {
                if (_ports.Count != 0)
                {
                    _ports.Clear();
                    _portsGeneration++;
                }
            }
        }
    }

    public string[] GetPortsWithAuto()
    {
        lock (_ctrlLock)
        {
            var result = new string[_ports.Count + 1];
            result[0] = "AUTO";
            for (int i = 0; i < _ports.Count; i++)
            {
                result[i + 1] = _ports[i];
            }

            return result;
        }
    }

    public int GetPortCount()
    {
        lock (_ctrlLock)
        {
            return _ports.Count;
        }
    }

    public int GetPortsGeneration()
    {
        lock (_ctrlLock)
        {
            return _portsGeneration;
        }
    }

    public void RequestReconnect(string preferredPort)
    {
        RefreshPorts();
        lock (_ctrlLock)
        {
            _targetPort = string.IsNullOrWhiteSpace(preferredPort) ? "AUTO" : preferredPort.Trim();
            _reconnectSeq++;
            SessionState? session = _activeSession;
            if (session != null)
            {
                try
                {
                    session.Wake.Set();
                }
                catch (ObjectDisposedException)
                {
                }
            }
        }
    }

    public void CopyStatusSnapshot(
        out LidarConnStatus status,
        out string targetPort,
        out string? resolvedPort,
        out int baud,
        out string lastMessage,
        out int portsGeneration)
    {
        status = (LidarConnStatus)Volatile.Read(ref _status);
        string active = Volatile.Read(ref _activePort);
        resolvedPort = string.IsNullOrEmpty(active) ? null : active;
        baud = Volatile.Read(ref _activeBaud);
        lastMessage = Volatile.Read(ref _lastMessage);
        lock (_ctrlLock)
        {
            targetPort = _targetPort;
            portsGeneration = _portsGeneration;
        }
    }

    /// <summary>
    /// Zero-GC ring consumer draining raw RPLIDAR SCAN bytes.
    /// Sets <paramref name="sessionReset"/> to true once after a reconnect or ring overflow flush.
    /// </summary>
    public int DrainRawBytes(Span<byte> dst, out bool sessionReset)
    {
        sessionReset = false;
        if (dst.IsEmpty)
        {
            return 0;
        }

        lock (_ringLock)
        {
            if (_parserResetNeeded != 0)
            {
                sessionReset = true;
                _parserResetNeeded = 0;
            }

            int avail = _ringCount;
            if (avail <= 0)
            {
                return 0;
            }

            int toRead = avail < dst.Length ? avail : dst.Length;
            int head = _ringHead;
            for (int i = 0; i < toRead; i++)
            {
                dst[i] = _ring[(head + i) & RingMask];
            }

            _ringHead = (head + toRead) & RingMask;
            _ringCount = avail - toRead;
            return toRead;
        }
    }

    internal static List<string> SortPorts(
        IReadOnlyList<string> rawPorts,
        IReadOnlyList<(string Port, string DeviceName)> serialCommEntries)
    {
        var entries = new List<(string Port, int Prio)>(Math.Min(rawPorts.Count, MaxCachedPorts));

        for (int i = 0; i < rawPorts.Count && entries.Count < MaxCachedPorts; i++)
        {
            string p = rawPorts[i];
            if (string.IsNullOrWhiteSpace(p))
            {
                continue;
            }

            p = p.Trim();
            bool dup = false;
            for (int j = 0; j < entries.Count; j++)
            {
                if (string.Equals(entries[j].Port, p, StringComparison.OrdinalIgnoreCase))
                {
                    dup = true;
                    break;
                }
            }

            if (!dup)
            {
                int prio = LookupPriority(p, serialCommEntries);
                entries.Add((p, prio));
            }
        }

        entries.Sort((a, b) => ComparePortEntries(a.Port, a.Prio, b.Port, b.Prio));

        var result = new List<string>(entries.Count);
        for (int i = 0; i < entries.Count; i++)
        {
            result.Add(entries[i].Port);
        }

        return result;
    }

    internal static int ClassifyDevicePriority(string? deviceName)
    {
        if (string.IsNullOrEmpty(deviceName))
        {
            return 2;
        }

        if (deviceName.Contains("Silabser", StringComparison.OrdinalIgnoreCase))
        {
            return 0; // Silicon Labs CP2102 (Slamtec RPLIDAR A2M12 native USB-UART bridge)
        }

        if (deviceName.Contains("VCP", StringComparison.OrdinalIgnoreCase) ||
            deviceName.Contains("USB", StringComparison.OrdinalIgnoreCase))
        {
            return 1; // Other USB-UART bridges (FTDI / CH340 / CDC-ACM)
        }

        if (deviceName.Contains("BthModem", StringComparison.OrdinalIgnoreCase) ||
            deviceName.Contains("Bth", StringComparison.OrdinalIgnoreCase))
        {
            return 3; // Bluetooth SPP virtual COM port (can block CreateFile 5-10s; probe LAST)
        }

        return 2;
    }

    [SupportedOSPlatform("windows")]
    private static List<(string Port, string DeviceName)> ReadSerialCommRegistry()
    {
        var result = new List<(string, string)>(16);
        try
        {
            using RegistryKey? key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DEVICEMAP\SERIALCOMM", writable: false);
            if (key == null)
            {
                return result;
            }

            string[] valueNames = key.GetValueNames();
            for (int i = 0; i < valueNames.Length; i++)
            {
                string devName = valueNames[i];
                if (key.GetValue(devName) is string comName && !string.IsNullOrWhiteSpace(comName))
                {
                    result.Add((comName.Trim(), devName));
                }
            }
        }
        catch
        {
            // Gracefully ignore missing permissions or registry errors
        }

        return result;
    }

    private static int LookupPriority(string portName, IReadOnlyList<(string Port, string DeviceName)> entries)
    {
        for (int i = 0; i < entries.Count; i++)
        {
            if (string.Equals(entries[i].Port, portName, StringComparison.OrdinalIgnoreCase))
            {
                return ClassifyDevicePriority(entries[i].DeviceName);
            }
        }

        return 2;
    }

    private static int ComparePortEntries(string aPort, int aPrio, string bPort, int bPrio)
    {
        if (aPrio != bPrio)
        {
            return aPrio.CompareTo(bPrio);
        }

        int aNum = ParseComNumber(aPort);
        int bNum = ParseComNumber(bPort);
        if (aNum >= 0 && bNum >= 0 && aNum != bNum)
        {
            return aNum.CompareTo(bNum);
        }

        return StringComparer.OrdinalIgnoreCase.Compare(aPort, bPort);
    }

    private static int ParseComNumber(string port)
    {
        if (port.Length > 3 && port.StartsWith("COM", StringComparison.OrdinalIgnoreCase) &&
            int.TryParse(port.AsSpan(3), out int num))
        {
            return num;
        }

        return -1;
    }

    private bool IsSessionActive(SessionState session)
        => session.StopRequested == 0 && Volatile.Read(ref _sessionEpoch) == session.Epoch;

    private void SetSessionStatus(SessionState session, LidarConnStatus status, string activePort, int baud, string message)
    {
        lock (_ctrlLock)
        {
            if (!IsSessionActive(session))
            {
                return;
            }

            Volatile.Write(ref _status, (int)status);
            Volatile.Write(ref _activePort, activePort);
            Volatile.Write(ref _activeBaud, baud);
            Volatile.Write(ref _lastMessage, message);
        }
    }

    private void ClearRingBuffer(bool markParserReset)
    {
        lock (_ringLock)
        {
            _ringHead = 0;
            _ringTail = 0;
            _ringCount = 0;
            _parserResetNeeded = markParserReset ? 1 : 0;
        }
    }

    private void ClearRingBufferForSession(SessionState session, bool markParserReset)
    {
        lock (_ringLock)
        {
            if (!IsSessionActive(session))
            {
                return;
            }

            _ringHead = 0;
            _ringTail = 0;
            _ringCount = 0;
            _parserResetNeeded = markParserReset ? 1 : 0;
        }
    }

    private void PushRingBytes(SessionState session, ReadOnlySpan<byte> src)
    {
        if (src.IsEmpty)
        {
            return;
        }

        lock (_ringLock)
        {
            if (!IsSessionActive(session))
            {
                return;
            }

            PushRingBytesLocked(src);
        }
    }

    private void PushRingBytesLocked(ReadOnlySpan<byte> src)
    {
        int free = RingSize - _ringCount;
        if (src.Length > free)
        {
            _ringHead = 0;
            _ringTail = 0;
            _ringCount = 0;
            _parserResetNeeded = 1;

            if (src.Length > RingSize)
            {
                src = src.Slice(src.Length - RingSize);
            }
        }

        int tail = _ringTail;
        for (int i = 0; i < src.Length; i++)
        {
            _ring[(tail + i) & RingMask] = src[i];
        }

        _ringTail = (tail + src.Length) & RingMask;
        _ringCount += src.Length;
    }

    internal long GetSessionEpochForTest() => Volatile.Read(ref _sessionEpoch);

    internal void ClearRingBufferForTest(bool markParserReset = false) => ClearRingBuffer(markParserReset);

    internal void PushRingBytesForTest(ReadOnlySpan<byte> src)
    {
        if (src.IsEmpty)
        {
            return;
        }

        lock (_ringLock)
        {
            PushRingBytesLocked(src);
        }
    }

    internal void SimulateStaleSessionWriteForTest(long staleEpoch, ReadOnlySpan<byte> bytes, LidarConnStatus status, string activePort)
    {
        var stale = new SessionState(staleEpoch);
        PushRingBytes(stale, bytes);
        SetSessionStatus(stale, status, activePort, 256000, "stale");
    }

    private void Log(SessionState session, string message)
    {
        if (IsSessionActive(session))
        {
            _log?.Invoke(message);
        }
    }

    [SupportedOSPlatform("windows")]
    [SupportedOSPlatform("linux")]
    [SupportedOSPlatform("macos")]
    private void WorkerMain(SessionState session)
    {
        byte[] readBuf = new byte[1024];
        string[] candidates = new string[MaxCachedPorts];
        bool[] openFailed = new bool[MaxCachedPorts];

        while (IsSessionActive(session))
        {
            string targetPort;
            int seq;
            lock (_ctrlLock)
            {
                if (!IsSessionActive(session))
                {
                    break;
                }

                targetPort = _targetPort;
                seq = _reconnectSeq;
                try
                {
                    session.Wake.Reset();
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
            }

            if (!IsSessionActive(session))
            {
                break;
            }

            RefreshPorts();

            if (!IsSessionActive(session))
            {
                break;
            }

            int candCount = 0;
            if (!string.Equals(targetPort, "AUTO", StringComparison.OrdinalIgnoreCase))
            {
                candidates[candCount++] = targetPort;
            }
            else
            {
                lock (_ctrlLock)
                {
                    for (int i = 0; i < _ports.Count && candCount < MaxCachedPorts; i++)
                    {
                        candidates[candCount++] = _ports[i];
                    }
                }
            }

            if (candCount == 0)
            {
                SetSessionStatus(session, LidarConnStatus.Disconnected, string.Empty, 0, "No COM ports detected");
                WaitCancellable(session, 1500, seq);
                continue;
            }

            Array.Clear(openFailed, 0, candCount);

            // Auto-baud probe: ALWAYS try 256000 (A2M12) first, then 115200 (A2M8/A1M8) for both AUTO and manual COM*
            bool connectedAny = false;
            bool streamTimedOut = false;
            for (int bPass = 0; bPass < s_baudProbeOrder.Length && !connectedAny && !streamTimedOut && !ShouldAbort(session, seq); bPass++)
            {
                int baud = s_baudProbeOrder[bPass];
                for (int c = 0; c < candCount && !connectedAny && !streamTimedOut && !ShouldAbort(session, seq); c++)
                {
                    if (openFailed[c])
                    {
                        continue;
                    }

                    string portName = candidates[c];
                    SetSessionStatus(session, LidarConnStatus.Probing, portName, baud, $"Probing {portName} @ {baud}bps");

                    if (TryRunSession(session, portName, baud, seq, readBuf, out bool failedToOpen, out bool timedOut))
                    {
                        connectedAny = true;
                    }
                    else
                    {
                        if (failedToOpen)
                        {
                            openFailed[c] = true;
                        }

                        if (timedOut)
                        {
                            streamTimedOut = true;
                        }
                    }
                }
            }

            if (!connectedAny && IsSessionActive(session))
            {
                SetSessionStatus(session, LidarConnStatus.Disconnected, string.Empty, 0, "Waiting for LiDAR");
                WaitCancellable(session, 1500, seq);
            }
        }
    }

    [SupportedOSPlatform("windows")]
    [SupportedOSPlatform("linux")]
    [SupportedOSPlatform("macos")]
    private bool TryRunSession(
        SessionState session,
        string portName,
        int baudRate,
        int expectedSeq,
        byte[] readBuf,
        out bool portOpenFailed,
        out bool streamTimedOut)
    {
        SerialPort? port = null;
        bool motorStarted = false;
        portOpenFailed = false;
        streamTimedOut = false;

        try
        {
            if (ShouldAbort(session, expectedSeq))
            {
                return false;
            }

            port = new SerialPort(portName, baudRate, Parity.None, 8, StopBits.One)
            {
                Handshake = Handshake.None,
                RtsEnable = false,
                DtrEnable = false, // Clearing DTR enables motor on plain CP2102/A1M8 without interfering with A2M12
                ReadTimeout = 150,
                WriteTimeout = 150,
                ReadBufferSize = 16384,
            };

            try
            {
                port.Open();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TimeoutException or InvalidOperationException or ArgumentException)
            {
                portOpenFailed = true;
                return false;
            }

            if (ShouldAbort(session, expectedSeq))
            {
                return false;
            }

            // 1. STOP any previous scan + flush RX buffer
            byte[] cmdBuf = new byte[8];
            int stopLen = RplidarProtocol.WriteStop(cmdBuf);
            port.Write(cmdBuf, 0, stopLen);
            if (WaitCancellable(session, 25, expectedSeq))
            {
                return false;
            }

            port.DiscardInBuffer();

            // 2. GET_INFO (0x50) probe: 7B descriptor + 20B info
            int infoLen = RplidarProtocol.WriteGetInfo(cmdBuf);
            port.Write(cmdBuf, 0, infoLen);

            byte[] descBuf = new byte[7];
            if (!ReadDescriptor(session, port, descBuf, 500, expectedSeq) ||
                !RplidarProtocol.TryParseDescriptor(descBuf, out RplidarDescriptor infoDesc) ||
                !RplidarProtocol.IsGetInfoDescriptor(in infoDesc))
            {
                return false;
            }

            byte[] infoPayload = new byte[20];
            if (!ReadExactOffset(session, port, infoPayload, 0, 20, expectedSeq))
            {
                return false;
            }

            byte model = infoPayload[0];
            byte fwMinor = infoPayload[1];
            byte fwMajor = infoPayload[2];
            byte hwVer = infoPayload[3];

            Log(session, $"[info] RPLIDAR detected on {portName} @ {baudRate}bps (model=0x{model:X2}, fw={fwMajor}.{fwMinor}, hw={hwVer})");

            // 3. GET_HEALTH (0x52): if ProtectionStop (status == 2), send RESET (0x40) + wait 800ms
            int healthLen = RplidarProtocol.WriteGetHealth(cmdBuf);
            port.Write(cmdBuf, 0, healthLen);
            if (ReadDescriptor(session, port, descBuf, 500, expectedSeq) &&
                RplidarProtocol.TryParseDescriptor(descBuf, out RplidarDescriptor healthDesc) &&
                RplidarProtocol.IsGetHealthDescriptor(in healthDesc))
            {
                byte[] healthPayload = new byte[3];
                if (ReadExactOffset(session, port, healthPayload, 0, 3, expectedSeq) && healthPayload[0] == 2)
                {
                    Log(session, $"[warn] RPLIDAR {portName} reported ProtectionStop; sending RESET");

                    int resetLen = RplidarProtocol.WriteReset(cmdBuf);
                    port.Write(cmdBuf, 0, resetLen);
                    if (WaitCancellable(session, 800, expectedSeq))
                    {
                        return false;
                    }

                    port.DiscardInBuffer();
                }
            }

            // 4. Spin up motor via SET_MOTOR_PWM(660) = [A5 F0 02 94 02 C1] + stabilize 500ms
            if (ShouldAbort(session, expectedSeq))
            {
                return false;
            }

            SetSessionStatus(session, LidarConnStatus.StartingMotor, portName, baudRate, $"Starting motor on {portName}");
            int pwmLen = RplidarProtocol.BuildSetMotorPwm(RplidarProtocol.DefaultMotorPwm, cmdBuf);
            port.Write(cmdBuf, 0, pwmLen);
            motorStarted = true;

            if (WaitCancellable(session, 500, expectedSeq))
            {
                return true;
            }

            port.DiscardInBuffer();

            // 5. Start standard 5B SCAN (0x20) & verify continuous descriptor [A5 5A 05 00 00 40 81]
            int scanLen = RplidarProtocol.WriteScan(cmdBuf);
            port.Write(cmdBuf, 0, scanLen);

            if (!ReadDescriptor(session, port, descBuf, 500, expectedSeq) ||
                !RplidarProtocol.TryParseDescriptor(descBuf, out RplidarDescriptor scanDesc) ||
                !RplidarProtocol.IsScanDescriptor(in scanDesc))
            {
                return false;
            }

            ClearRingBufferForSession(session, markParserReset: true);
            SetSessionStatus(session, LidarConnStatus.Streaming, portName, baudRate, $"Streaming {portName} @ {baudRate}bps");
            port.ReadTimeout = 250;
            int consecutiveTimeouts = 0;

            Log(session, $"[info] RPLIDAR streaming 5B SCAN on {portName} @ {baudRate}bps");

            // 6. Continuous streaming loop into ring buffer
            while (!ShouldAbort(session, expectedSeq))
            {
                try
                {
                    int n = port.Read(readBuf, 0, readBuf.Length);
                    if (n > 0)
                    {
                        consecutiveTimeouts = 0;
                        PushRingBytes(session, new ReadOnlySpan<byte>(readBuf, 0, n));
                    }
                }
                catch (TimeoutException)
                {
                    consecutiveTimeouts++;
                    if (consecutiveTimeouts >= 8) // ~2 seconds of silence -> disconnect & backoff
                    {
                        Log(session, $"[warn] RPLIDAR stream timed out on {portName}; reconnecting");
                        streamTimedOut = true;
                        return false;
                    }
                }
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TimeoutException or InvalidOperationException or ArgumentException)
        {
            return false;
        }
        finally
        {
            if (port != null)
            {
                try
                {
                    if (port.IsOpen)
                    {
                        if (motorStarted || IsSessionActive(session))
                        {
                            byte[] stopBuf = new byte[8];
                            int sLen = RplidarProtocol.WriteStop(stopBuf);
                            port.Write(stopBuf, 0, sLen);

                            if (motorStarted)
                            {
                                Thread.Sleep(10);
                                int pwm0Len = RplidarProtocol.BuildSetMotorPwm(0, stopBuf);
                                port.Write(stopBuf, 0, pwm0Len);
                                port.DtrEnable = true;
                            }
                        }

                        port.Close();
                    }
                }
                catch
                {
                    // Ignore serial errors during disconnect/shutdown
                }

                port.Dispose();
            }
        }
    }

    [SupportedOSPlatform("windows")]
    [SupportedOSPlatform("linux")]
    [SupportedOSPlatform("macos")]
    private bool ReadDescriptor(SessionState session, SerialPort port, byte[] desc7, int timeoutMs, int expectedSeq)
    {
        const int MaxStaleBytes = 256;
        long startTs = Stopwatch.GetTimestamp();
        double freq = Stopwatch.Frequency;
        int prevTimeout = port.ReadTimeout;
        byte[] single = new byte[1];
        int stale = 0;
        bool sawA5 = false;

        try
        {
            port.ReadTimeout = Math.Clamp(timeoutMs, 50, 200);
            while (stale <= MaxStaleBytes)
            {
                if (ShouldAbort(session, expectedSeq))
                {
                    return false;
                }

                double elapsedMs = (Stopwatch.GetTimestamp() - startTs) * 1000.0 / freq;
                if (elapsedMs >= timeoutMs)
                {
                    return false;
                }

                int n;
                try
                {
                    n = port.Read(single, 0, 1);
                }
                catch (TimeoutException)
                {
                    continue;
                }

                if (n <= 0)
                {
                    return false;
                }

                byte b = single[0];
                if (!sawA5)
                {
                    if (b == RplidarProtocol.SyncByte1)
                    {
                        sawA5 = true;
                    }
                    else
                    {
                        stale++;
                    }
                }
                else
                {
                    if (b == RplidarProtocol.SyncByte2)
                    {
                        desc7[0] = RplidarProtocol.SyncByte1;
                        desc7[1] = RplidarProtocol.SyncByte2;
                        int remMs = Math.Max(100, timeoutMs - (int)((Stopwatch.GetTimestamp() - startTs) * 1000.0 / freq));
                        port.ReadTimeout = remMs;
                        return ReadExactOffset(session, port, desc7, 2, 5, expectedSeq);
                    }
                    else if (b == RplidarProtocol.SyncByte1)
                    {
                        stale++;
                    }
                    else
                    {
                        sawA5 = false;
                        stale += 2;
                    }
                }
            }

            return false;
        }
        finally
        {
            try
            {
                port.ReadTimeout = prevTimeout;
            }
            catch
            {
            }
        }
    }

    [SupportedOSPlatform("windows")]
    [SupportedOSPlatform("linux")]
    [SupportedOSPlatform("macos")]
    private bool ReadExactOffset(SessionState session, SerialPort port, byte[] dst, int offset, int count, int expectedSeq)
    {
        int read = 0;
        while (read < count)
        {
            if (ShouldAbort(session, expectedSeq))
            {
                return false;
            }

            try
            {
                int n = port.Read(dst, offset + read, count - read);
                if (n <= 0)
                {
                    return false;
                }

                read += n;
            }
            catch (TimeoutException)
            {
                return false;
            }
        }

        return true;
    }

    private bool ShouldAbort(SessionState session, int expectedSeq)
    {
        if (!IsSessionActive(session))
        {
            return true;
        }

        lock (_ctrlLock)
        {
            return !IsSessionActive(session) || _reconnectSeq != expectedSeq;
        }
    }

    private bool WaitCancellable(SessionState session, int delayMs, int expectedSeq)
    {
        if (ShouldAbort(session, expectedSeq))
        {
            return true;
        }

        try
        {
            session.Wake.Wait(delayMs);
        }
        catch (ObjectDisposedException)
        {
            return true;
        }

        return ShouldAbort(session, expectedSeq);
    }
}
