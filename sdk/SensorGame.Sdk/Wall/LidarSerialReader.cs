using System;
using System.Diagnostics;
using System.IO;
using System.IO.Ports;
using System.Runtime.Versioning;
using System.Text.Unicode;
using System.Threading;
using BringEngine.Core.Logging;
using BringEngine.Core.Memory;
using Microsoft.Win32;

namespace SensorGame.Sdk.Wall;

/// <summary>
/// USB-UART serial reader for Slamtec RPLIDAR A2M12 / A2M8 / A1M8 (CP2102).
/// Automatically probes 256000 bps (A2M12) first and falls back to 115200 bps (A2M8/A1M8) on both AUTO and manual COM*.
/// On Windows, prioritizes USB-UART devices (CP2102 Silabser -> VCP/USB -> other -> Bluetooth BthModem last)
/// via HKLM\HARDWARE\DEVICEMAP\SERIALCOMM.
/// Runs on a dedicated background thread with a zero-GC 16 KB ring buffer, graceful no-hardware auto-reconnect,
/// and clean STOP + SET_MOTOR_PWM(0) shutdown.
/// </summary>
public static unsafe class LidarSerialSystem
{
    private const int RingSize = 16384; // Power of 2
    private const int RingMask = RingSize - 1;
    private const int MaxCachedPorts = 16;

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

    private static readonly object s_lifecycleLock = new object();
    private static readonly object s_ringLock = new object();
    private static readonly byte[] s_ring = new byte[RingSize];
    private static int s_ringHead;
    private static int s_ringTail;
    private static int s_ringCount;
    private static int s_parserResetNeeded;

    private static readonly object s_ctrlLock = new object();
    private static readonly object s_logLock = new object();
    private static readonly string[] s_ports = new string[MaxCachedPorts];
    private static int s_portCount;
    private static int s_portsGeneration;

    private static string s_targetPort = "AUTO";
    private static int s_reconnectSeq;
    private static long s_sessionEpoch;
    private static SessionState? s_activeSession;

    private static int s_status = (int)LidarConnStatus.Disconnected;
    private static string s_activePort = string.Empty;

    private static Thread? s_thread;
    private static LogState* s_log;
    private static int s_started;

    public static bool IsSupportedPlatform =>
        OperatingSystem.IsWindows() || OperatingSystem.IsLinux() || OperatingSystem.IsMacOS();

    public static bool IsRunning => Volatile.Read(ref s_started) != 0;

    public static void Start(string preferredPort, LogState* log = null)
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
        {
            return;
        }

        lock (s_lifecycleLock)
        {
            if (Volatile.Read(ref s_started) != 0)
            {
                return;
            }

            long epoch = Interlocked.Increment(ref s_sessionEpoch);
            SessionState session = new SessionState(epoch);
            string targetPort = string.IsNullOrWhiteSpace(preferredPort) ? "AUTO" : preferredPort.Trim();

            lock (s_logLock)
            {
                s_log = log;
            }

            ClearRingBuffer(markParserReset: false);

            lock (s_ctrlLock)
            {
                s_targetPort = targetPort;
                s_reconnectSeq++;
                s_activeSession = session;
                Volatile.Write(ref s_status, (int)LidarConnStatus.Disconnected);
                Volatile.Write(ref s_activePort, string.Empty);
            }

            RefreshPorts();

            Thread thread = new Thread(() =>
            {
                if (OperatingSystem.IsWindows() || OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
                {
                    WorkerMain(session);
                }
            })
            {
                Name = "SensorHub.LidarSerial",
                IsBackground = true,
            };

            s_thread = thread;
            try
            {
                thread.Start();
            }
            catch
            {
                Interlocked.Increment(ref s_sessionEpoch);
                session.StopRequested = 1;
                lock (s_ctrlLock)
                {
                    if (ReferenceEquals(s_activeSession, session))
                    {
                        s_activeSession = null;
                    }
                }

                lock (s_logLock)
                {
                    s_log = null;
                }

                s_thread = null;
                session.Wake.Dispose();
                throw;
            }

            Volatile.Write(ref s_started, 1);

            LogInfo(session, $"LidarSerialSystem started (targetPort={targetPort}, autoBaud=256000->115200, detectedPorts={Volatile.Read(ref s_portCount)})");
        }
    }

    public static void Stop()
    {
        lock (s_lifecycleLock)
        {
            if (Volatile.Read(ref s_started) == 0)
            {
                return;
            }

            // Invalidate session epoch and clear s_log BEFORE signaling stop / joining so any
            // stalling worker can never dereference freed LogState* or mutate shared ring/status.
            Interlocked.Increment(ref s_sessionEpoch);

            lock (s_logLock)
            {
                s_log = null;
            }

            SessionState? session;
            lock (s_ctrlLock)
            {
                session = s_activeSession;
                s_activeSession = null;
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

            Thread? t = s_thread;
            s_thread = null;
            bool joined = true;
            if (t != null && t.IsAlive)
            {
                joined = t.Join(millisecondsTimeout: 1200);
            }

            // Only dispose this session's local Wake if its worker thread actually exited
            // (avoids ObjectDisposedException if a slow BT SPP CreateFile stalled past Join timeout).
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

            lock (s_ctrlLock)
            {
                Volatile.Write(ref s_status, (int)LidarConnStatus.Disconnected);
                Volatile.Write(ref s_activePort, string.Empty);
            }

            ClearRingBuffer(markParserReset: false);
            Volatile.Write(ref s_started, 0);
        }
    }

    public static void RefreshPorts()
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
        {
            return;
        }

        try
        {
            string[] raw = SerialPort.GetPortNames();
            string[] sortedPorts = new string[MaxCachedPorts];
            int[] sortedPrios = new int[MaxCachedPorts];
            int count = 0;

            string[] regPorts = new string[32];
            int[] regPrios = new int[32];
            int regCount = OperatingSystem.IsWindows() ? ReadSerialCommPriorities(regPorts, regPrios) : 0;

            for (int i = 0; i < raw.Length && count < MaxCachedPorts; i++)
            {
                string p = raw[i];
                if (string.IsNullOrWhiteSpace(p))
                {
                    continue;
                }

                p = p.Trim();
                bool dup = false;
                for (int j = 0; j < count; j++)
                {
                    if (string.Equals(sortedPorts[j], p, StringComparison.OrdinalIgnoreCase))
                    {
                        dup = true;
                        break;
                    }
                }

                if (!dup)
                {
                    int prio = LookupPriority(p, regPorts, regPrios, regCount);
                    sortedPorts[count] = p;
                    sortedPrios[count] = prio;
                    count++;
                }
            }

            // Insertion sort by (USB-UART priority tier ascending, natural COM port order ascending)
            for (int i = 1; i < count; i++)
            {
                string keyPort = sortedPorts[i];
                int keyPrio = sortedPrios[i];
                int j = i - 1;
                while (j >= 0 && ComparePortEntries(sortedPorts[j], sortedPrios[j], keyPort, keyPrio) > 0)
                {
                    sortedPorts[j + 1] = sortedPorts[j];
                    sortedPrios[j + 1] = sortedPrios[j];
                    j--;
                }

                sortedPorts[j + 1] = keyPort;
                sortedPrios[j + 1] = keyPrio;
            }

            lock (s_ctrlLock)
            {
                bool changed = count != s_portCount;
                if (!changed)
                {
                    for (int i = 0; i < count; i++)
                    {
                        if (!string.Equals(s_ports[i], sortedPorts[i], StringComparison.OrdinalIgnoreCase))
                        {
                            changed = true;
                            break;
                        }
                    }
                }

                if (changed)
                {
                    for (int i = 0; i < count; i++)
                    {
                        s_ports[i] = sortedPorts[i];
                    }

                    s_portCount = count;
                    s_portsGeneration++;
                }
            }
        }
        catch
        {
            lock (s_ctrlLock)
            {
                if (s_portCount != 0)
                {
                    s_portCount = 0;
                    s_portsGeneration++;
                }
            }
        }
    }

    [SupportedOSPlatform("windows")]
    private static int ReadSerialCommPriorities(string[] outPorts, int[] outPrios)
    {
        int count = 0;
        try
        {
            using RegistryKey? key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DEVICEMAP\SERIALCOMM", writable: false);
            if (key == null)
            {
                return 0;
            }

            string[] valueNames = key.GetValueNames();
            for (int i = 0; i < valueNames.Length && count < outPorts.Length; i++)
            {
                string devName = valueNames[i];
                if (key.GetValue(devName) is string comName && !string.IsNullOrWhiteSpace(comName))
                {
                    outPorts[count] = comName.Trim();
                    outPrios[count] = ClassifyDevicePriority(devName);
                    count++;
                }
            }
        }
        catch
        {
            // Gracefully ignore missing permissions or registry errors
        }

        return count;
    }

    private static int ClassifyDevicePriority(string? deviceName)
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

    private static int LookupPriority(string portName, string[] regPorts, int[] regPrios, int regCount)
    {
        for (int i = 0; i < regCount; i++)
        {
            if (string.Equals(regPorts[i], portName, StringComparison.OrdinalIgnoreCase))
            {
                return regPrios[i];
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

    public static int GetAvailablePortCount() => Volatile.Read(ref s_portCount);

    public static int GetPortsGeneration()
    {
        lock (s_ctrlLock)
        {
            return s_portsGeneration;
        }
    }

    /// <summary>
    /// Returns 0 for AUTO, 1..N for a connected COM port, or -1 if a pinned COMx port is currently offline/missing.
    /// </summary>
    public static int FindPortIndex(string portName)
    {
        if (string.IsNullOrWhiteSpace(portName) || string.Equals(portName, "AUTO", StringComparison.OrdinalIgnoreCase))
        {
            return 0;
        }

        string trimmed = portName.Trim();
        lock (s_ctrlLock)
        {
            for (int i = 0; i < s_portCount; i++)
            {
                if (string.Equals(s_ports[i], trimmed, StringComparison.OrdinalIgnoreCase))
                {
                    return i + 1;
                }
            }
        }

        return -1;
    }

    public static FixedString64 GetPortLabelForIndex(int selectedIndex)
    {
        if (selectedIndex <= 0)
        {
            return FixedString64.From("AUTO");
        }

        lock (s_ctrlLock)
        {
            int idx = selectedIndex - 1;
            if (idx >= 0 && idx < s_portCount)
            {
                return FixedString64.From(s_ports[idx]);
            }
        }

        return FixedString64.From("AUTO");
    }

    /// <summary>
    /// Zero-GC display label: shows AUTO, COMx, or COMx (OFFLINE) when pinned port is absent.
    /// </summary>
    public static FixedString64 GetPortDisplayLabel(int selectedIndex, in FixedString64 preferredPort)
    {
        if (selectedIndex == 0)
        {
            return FixedString64.From("AUTO");
        }

        if (selectedIndex > 0)
        {
            lock (s_ctrlLock)
            {
                int idx = selectedIndex - 1;
                if (idx >= 0 && idx < s_portCount)
                {
                    return FixedString64.From(s_ports[idx]);
                }
            }
        }

        Span<char> buf = stackalloc char[64];
        int prefLen = DecodeFixedString64(in preferredPort, buf);
        ReadOnlySpan<char> prefSpan = buf.Slice(0, prefLen).Trim();
        if (prefSpan.Length > 0 && !prefSpan.Equals("AUTO", StringComparison.OrdinalIgnoreCase))
        {
            Span<char> outBuf = stackalloc char[64];
            if (outBuf.TryWrite($"{prefSpan} (OFFLINE)", out int written))
            {
                return FixedString64.From(outBuf.Slice(0, written));
            }
        }

        return FixedString64.From("AUTO");
    }

    private static int DecodeFixedString64(in FixedString64 fs, Span<char> dst)
    {
        int len = Math.Clamp((int)fs.Length, 0, FixedString64.MaxBytes);
        if (len <= 0)
        {
            return 0;
        }

        fixed (byte* p = fs.Data)
        {
            Utf8.ToUtf16(new ReadOnlySpan<byte>(p, len), dst, out _, out int written, replaceInvalidSequences: true, isFinalBlock: true);
            return written;
        }
    }

    public static string GetPortNameForIndex(int selectedIndex)
    {
        if (selectedIndex <= 0)
        {
            return "AUTO";
        }

        lock (s_ctrlLock)
        {
            int idx = selectedIndex - 1;
            if (idx >= 0 && idx < s_portCount)
            {
                return s_ports[idx];
            }
        }

        return "AUTO";
    }

    public static void RequestReconnect(string preferredPort)
    {
        RefreshPorts();
        lock (s_ctrlLock)
        {
            s_targetPort = string.IsNullOrWhiteSpace(preferredPort) ? "AUTO" : preferredPort.Trim();
            s_reconnectSeq++;
            SessionState? session = s_activeSession;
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

    /// <summary>
    /// Zero-GC status snapshot mirrored to View once per Main Thread frame.
    /// </summary>
    public static void CopyStatusSnapshot(
        out LidarConnStatus status,
        out FixedString64 activePort,
        out int portCount,
        out int portsGeneration)
    {
        status = (LidarConnStatus)Volatile.Read(ref s_status);
        string p = Volatile.Read(ref s_activePort);
        activePort = p.Length > 0 ? FixedString64.From(p) : default;
        lock (s_ctrlLock)
        {
            portCount = s_portCount;
            portsGeneration = s_portsGeneration;
        }
    }

    /// <summary>
    /// Zero-GC ring consumer called on Logic Thread to drain raw RPLIDAR SCAN stream bytes.
    /// Sets <paramref name="sessionReset"/> to true once when a fresh streaming session started and residual bytes were flushed.
    /// </summary>
    public static int DrainRawBytes(Span<byte> dst, out bool sessionReset)
    {
        sessionReset = false;
        if (dst.IsEmpty)
        {
            return 0;
        }

        lock (s_ringLock)
        {
            if (s_parserResetNeeded != 0)
            {
                sessionReset = true;
                s_parserResetNeeded = 0;
            }

            int avail = s_ringCount;
            if (avail <= 0)
            {
                return 0;
            }

            int toRead = avail < dst.Length ? avail : dst.Length;
            int head = s_ringHead;
            for (int i = 0; i < toRead; i++)
            {
                dst[i] = s_ring[(head + i) & RingMask];
            }

            s_ringHead = (head + toRead) & RingMask;
            s_ringCount = avail - toRead;
            return toRead;
        }
    }

    private static bool IsSessionActive(SessionState session)
        => session.StopRequested == 0 && Volatile.Read(ref s_sessionEpoch) == session.Epoch;

    private static void SetSessionStatus(SessionState session, LidarConnStatus status, string activePort)
    {
        lock (s_ctrlLock)
        {
            if (!IsSessionActive(session))
            {
                return;
            }

            Volatile.Write(ref s_status, (int)status);
            Volatile.Write(ref s_activePort, activePort);
        }
    }

    private static void SetSessionStatusOnly(SessionState session, LidarConnStatus status)
    {
        lock (s_ctrlLock)
        {
            if (!IsSessionActive(session))
            {
                return;
            }

            Volatile.Write(ref s_status, (int)status);
        }
    }

    private static void ClearRingBuffer(bool markParserReset)
    {
        lock (s_ringLock)
        {
            s_ringHead = 0;
            s_ringTail = 0;
            s_ringCount = 0;
            s_parserResetNeeded = markParserReset ? 1 : 0;
        }
    }

    private static void ClearRingBufferForSession(SessionState session, bool markParserReset)
    {
        lock (s_ringLock)
        {
            if (!IsSessionActive(session))
            {
                return;
            }

            s_ringHead = 0;
            s_ringTail = 0;
            s_ringCount = 0;
            s_parserResetNeeded = markParserReset ? 1 : 0;
        }
    }

    private static void PushRingBytes(SessionState session, ReadOnlySpan<byte> src)
    {
        if (src.IsEmpty)
        {
            return;
        }

        lock (s_ringLock)
        {
            if (!IsSessionActive(session))
            {
                return;
            }

            PushRingBytesLocked(src);
        }
    }

    private static void PushRingBytesLocked(ReadOnlySpan<byte> src)
    {
        int free = RingSize - s_ringCount;
        if (src.Length > free)
        {
            // Ring overflow: flush stale/partial bytes up to a clean boundary and signal
            // WallHitDetectorSystem to reset Parser & RevPointCount before consuming fresh bytes.
            s_ringHead = 0;
            s_ringTail = 0;
            s_ringCount = 0;
            s_parserResetNeeded = 1;

            if (src.Length > RingSize)
            {
                src = src.Slice(src.Length - RingSize);
            }
        }

        int tail = s_ringTail;
        for (int i = 0; i < src.Length; i++)
        {
            s_ring[(tail + i) & RingMask] = src[i];
        }

        s_ringTail = (tail + src.Length) & RingMask;
        s_ringCount += src.Length;
    }

    internal static long GetSessionEpochForTest() => Volatile.Read(ref s_sessionEpoch);

    internal static void ClearRingBufferForTest(bool markParserReset = false)
        => ClearRingBuffer(markParserReset);

    internal static void PushRingBytesForTest(ReadOnlySpan<byte> src)
    {
        if (src.IsEmpty)
        {
            return;
        }

        lock (s_ringLock)
        {
            PushRingBytesLocked(src);
        }
    }

    internal static void SimulateStaleSessionWriteForTest(
        long staleEpoch,
        ReadOnlySpan<byte> bytes,
        LidarConnStatus status,
        string activePort)
    {
        var stale = new SessionState(staleEpoch);
        PushRingBytes(stale, bytes);
        SetSessionStatus(stale, status, activePort);
    }

    private static void LogInfo(SessionState session, string message)
    {
        lock (s_logLock)
        {
            if (s_log != null && IsSessionActive(session))
            {
                LogSystem.Info(s_log, message);
            }
        }
    }

    private static void LogWarn(SessionState session, string message)
    {
        lock (s_logLock)
        {
            if (s_log != null && IsSessionActive(session))
            {
                LogSystem.Warn(s_log, message);
            }
        }
    }

    [SupportedOSPlatform("windows")]
    [SupportedOSPlatform("linux")]
    [SupportedOSPlatform("macos")]
    private static void WorkerMain(SessionState session)
    {
        byte[] readBuf = new byte[1024];
        string[] candidates = new string[MaxCachedPorts];
        bool[] openFailed = new bool[MaxCachedPorts];

        while (IsSessionActive(session))
        {
            string targetPort;
            int seq;
            lock (s_ctrlLock)
            {
                if (!IsSessionActive(session))
                {
                    break;
                }

                targetPort = s_targetPort;
                seq = s_reconnectSeq;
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
                lock (s_ctrlLock)
                {
                    for (int i = 0; i < s_portCount && candCount < MaxCachedPorts; i++)
                    {
                        candidates[candCount++] = s_ports[i];
                    }
                }
            }

            if (candCount == 0)
            {
                SetSessionStatus(session, LidarConnStatus.Disconnected, string.Empty);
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
                    SetSessionStatus(session, LidarConnStatus.Probing, portName);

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
                SetSessionStatus(session, LidarConnStatus.Disconnected, string.Empty);
                WaitCancellable(session, 1500, seq);
            }
        }
    }

    [SupportedOSPlatform("windows")]
    [SupportedOSPlatform("linux")]
    [SupportedOSPlatform("macos")]
    private static bool TryRunSession(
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

            // If Stop() timed out while CreateFile/Open was stalled, abort immediately without touching shared state.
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

            // 2. GET_INFO (0x50) probe: scans byte-by-byte for 0xA5 0x5A + exact 7B descriptor + 20B info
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

            LogInfo(session, $"RPLIDAR detected on {portName} @ {baudRate}bps (model=0x{model:X2}, fw={fwMajor}.{fwMinor}, hw={hwVer})");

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
                    LogWarn(session, $"RPLIDAR {portName} reported ProtectionStop; sending RESET");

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

            SetSessionStatusOnly(session, LidarConnStatus.StartingMotor);
            int pwmLen = RplidarProtocol.BuildSetMotorPwm(RplidarProtocol.DefaultMotorPwm, cmdBuf);
            port.Write(cmdBuf, 0, pwmLen);
            motorStarted = true;

            if (WaitCancellable(session, 500, expectedSeq))
            {
                return true;
            }

            port.DiscardInBuffer();

            // 5. Start standard 5B SCAN (0x20) & verify continuous descriptor [A5 5A 05 00 00 40 81] with 500ms timeout
            int scanLen = RplidarProtocol.WriteScan(cmdBuf);
            port.Write(cmdBuf, 0, scanLen);

            if (!ReadDescriptor(session, port, descBuf, 500, expectedSeq) ||
                !RplidarProtocol.TryParseDescriptor(descBuf, out RplidarDescriptor scanDesc) ||
                !RplidarProtocol.IsScanDescriptor(in scanDesc))
            {
                return false;
            }

            // Flush any residual bytes from a prior disconnected session before streaming new SCAN nodes
            ClearRingBufferForSession(session, markParserReset: true);

            SetSessionStatusOnly(session, LidarConnStatus.Streaming);
            port.ReadTimeout = 250;
            int consecutiveTimeouts = 0;

            LogInfo(session, $"RPLIDAR streaming 5B SCAN on {portName} @ {baudRate}bps");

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
                        LogWarn(session, $"RPLIDAR stream timed out on {portName}; reconnecting");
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
    private static bool ReadDescriptor(SessionState session, SerialPort port, byte[] desc7, int timeoutMs, int expectedSeq)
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
    private static bool ReadExactOffset(SessionState session, SerialPort port, byte[] dst, int offset, int count, int expectedSeq)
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

    private static bool ShouldAbort(SessionState session, int expectedSeq)
    {
        if (!IsSessionActive(session))
        {
            return true;
        }

        lock (s_ctrlLock)
        {
            return !IsSessionActive(session) || s_reconnectSeq != expectedSeq;
        }
    }

    private static bool WaitCancellable(SessionState session, int delayMs, int expectedSeq)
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
