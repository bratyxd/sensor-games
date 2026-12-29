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

    private static readonly object s_ringLock = new object();
    private static readonly byte[] s_ring = new byte[RingSize];
    private static int s_writePos;
    private static int s_readPos;
    private static int s_parserResetNeeded;

    private static readonly object s_ctrlLock = new object();
    private static readonly object s_logLock = new object();
    private static readonly string[] s_ports = new string[MaxCachedPorts];
    private static int s_portCount;
    private static int s_portsGeneration;

    private static string s_targetPort = "AUTO";
    private static int s_reconnectSeq;
    private static int s_stopRequested;

    private static int s_status = (int)LidarConnStatus.Disconnected;
    private static string s_activePort = string.Empty;

    private static ManualResetEventSlim? s_wakeEvent;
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

        if (Interlocked.Exchange(ref s_started, 1) != 0)
        {
            return;
        }

        lock (s_logLock)
        {
            s_log = log;
        }

        Volatile.Write(ref s_stopRequested, 0);
        ClearRingBuffer(markParserReset: false);
        Volatile.Write(ref s_status, (int)LidarConnStatus.Disconnected);
        Volatile.Write(ref s_activePort, string.Empty);

        ManualResetEventSlim wake = new ManualResetEventSlim(false);
        lock (s_ctrlLock)
        {
            s_targetPort = string.IsNullOrWhiteSpace(preferredPort) ? "AUTO" : preferredPort.Trim();
            s_reconnectSeq = 0;
            s_wakeEvent = wake;
        }

        RefreshPorts();

        s_thread = new Thread(() =>
        {
            if (OperatingSystem.IsWindows() || OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            {
                WorkerMain(wake);
            }
        })
        {
            Name = "SensorHub.LidarSerial",
            IsBackground = true,
        };
        s_thread.Start();

        LogInfo($"LidarSerialSystem started (targetPort={s_targetPort}, autoBaud=256000->115200, detectedPorts={Volatile.Read(ref s_portCount)})");
    }

    public static void Stop()
    {
        if (Interlocked.Exchange(ref s_started, 0) == 0)
        {
            return;
        }

        // Clear s_log under lock BEFORE signaling stop / joining so worker can never dereference freed LogState*
        lock (s_logLock)
        {
            s_log = null;
        }

        ManualResetEventSlim? wake;
        lock (s_ctrlLock)
        {
            Volatile.Write(ref s_stopRequested, 1);
            wake = s_wakeEvent;
            try
            {
                wake?.Set();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        Thread? t = s_thread;
        s_thread = null;
        bool joined = true;
        if (t != null && t.IsAlive)
        {
            joined = t.Join(millisecondsTimeout: 1200);
        }

        // Only dispose s_wakeEvent if worker thread actually exited (avoids ObjectDisposedException if CreateFile stalled)
        lock (s_ctrlLock)
        {
            if (joined)
            {
                try
                {
                    s_wakeEvent?.Dispose();
                }
                catch (ObjectDisposedException)
                {
                }
            }

            s_wakeEvent = null;
        }

        Volatile.Write(ref s_status, (int)LidarConnStatus.Disconnected);
        Volatile.Write(ref s_activePort, string.Empty);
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
            try
            {
                s_wakeEvent?.Set();
            }
            catch (ObjectDisposedException)
            {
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

            int avail = s_writePos - s_readPos;
            if (avail <= 0)
            {
                return 0;
            }

            int toRead = avail < dst.Length ? avail : dst.Length;
            for (int i = 0; i < toRead; i++)
            {
                dst[i] = s_ring[(s_readPos + i) & RingMask];
            }

            s_readPos += toRead;
            return toRead;
        }
    }

    private static void ClearRingBuffer(bool markParserReset)
    {
        lock (s_ringLock)
        {
            s_writePos = 0;
            s_readPos = 0;
            s_parserResetNeeded = markParserReset ? 1 : 0;
        }
    }

    private static void PushRingBytes(ReadOnlySpan<byte> src)
    {
        lock (s_ringLock)
        {
            int free = RingSize - (s_writePos - s_readPos);
            if (free <= 0)
            {
                return;
            }

            int count = src.Length < free ? src.Length : free;
            for (int i = 0; i < count; i++)
            {
                s_ring[(s_writePos + i) & RingMask] = src[i];
            }

            s_writePos += count;
        }
    }

    private static void LogInfo(string message)
    {
        lock (s_logLock)
        {
            if (s_log != null && Volatile.Read(ref s_stopRequested) == 0)
            {
                LogSystem.Info(s_log, message);
            }
        }
    }

    private static void LogWarn(string message)
    {
        lock (s_logLock)
        {
            if (s_log != null && Volatile.Read(ref s_stopRequested) == 0)
            {
                LogSystem.Warn(s_log, message);
            }
        }
    }

    [SupportedOSPlatform("windows")]
    [SupportedOSPlatform("linux")]
    [SupportedOSPlatform("macos")]
    private static void WorkerMain(ManualResetEventSlim wake)
    {
        byte[] readBuf = new byte[1024];
        string[] candidates = new string[MaxCachedPorts];
        bool[] openFailed = new bool[MaxCachedPorts];

        while (Volatile.Read(ref s_stopRequested) == 0)
        {
            string targetPort;
            int seq;
            lock (s_ctrlLock)
            {
                if (Volatile.Read(ref s_stopRequested) != 0)
                {
                    break;
                }

                targetPort = s_targetPort;
                seq = s_reconnectSeq;
                try
                {
                    wake.Reset();
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
            }

            RefreshPorts();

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
                Volatile.Write(ref s_status, (int)LidarConnStatus.Disconnected);
                Volatile.Write(ref s_activePort, string.Empty);
                WaitCancellable(1500, seq, wake);
                continue;
            }

            Array.Clear(openFailed, 0, candCount);

            // Auto-baud probe: ALWAYS try 256000 (A2M12) first, then 115200 (A2M8/A1M8) for both AUTO and manual COM*
            bool connectedAny = false;
            bool streamTimedOut = false;
            for (int bPass = 0; bPass < s_baudProbeOrder.Length && !connectedAny && !streamTimedOut && !ShouldAbort(seq); bPass++)
            {
                int baud = s_baudProbeOrder[bPass];
                for (int c = 0; c < candCount && !connectedAny && !streamTimedOut && !ShouldAbort(seq); c++)
                {
                    if (openFailed[c])
                    {
                        continue;
                    }

                    string portName = candidates[c];
                    Volatile.Write(ref s_status, (int)LidarConnStatus.Probing);
                    Volatile.Write(ref s_activePort, portName);

                    if (TryRunSession(portName, baud, seq, readBuf, wake, out bool failedToOpen, out bool timedOut))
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

            if (!connectedAny && Volatile.Read(ref s_stopRequested) == 0)
            {
                Volatile.Write(ref s_status, (int)LidarConnStatus.Disconnected);
                Volatile.Write(ref s_activePort, string.Empty);
                WaitCancellable(1500, seq, wake);
            }
        }
    }

    [SupportedOSPlatform("windows")]
    [SupportedOSPlatform("linux")]
    [SupportedOSPlatform("macos")]
    private static bool TryRunSession(
        string portName,
        int baudRate,
        int expectedSeq,
        byte[] readBuf,
        ManualResetEventSlim wake,
        out bool portOpenFailed,
        out bool streamTimedOut)
    {
        SerialPort? port = null;
        bool motorStarted = false;
        portOpenFailed = false;
        streamTimedOut = false;

        try
        {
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

            // 1. STOP any previous scan + flush RX buffer
            byte[] cmdBuf = new byte[8];
            int stopLen = RplidarProtocol.WriteStop(cmdBuf);
            port.Write(cmdBuf, 0, stopLen);
            if (WaitCancellable(25, expectedSeq, wake))
            {
                return false;
            }

            port.DiscardInBuffer();

            // 2. GET_INFO (0x50) probe: scans byte-by-byte for 0xA5 0x5A + exact 7B descriptor + 20B info
            int infoLen = RplidarProtocol.WriteGetInfo(cmdBuf);
            port.Write(cmdBuf, 0, infoLen);

            byte[] descBuf = new byte[7];
            if (!ReadDescriptor(port, descBuf, 500, expectedSeq) ||
                !RplidarProtocol.TryParseDescriptor(descBuf, out RplidarDescriptor infoDesc) ||
                !RplidarProtocol.IsGetInfoDescriptor(in infoDesc))
            {
                return false;
            }

            byte[] infoPayload = new byte[20];
            if (!ReadExactOffset(port, infoPayload, 0, 20, expectedSeq))
            {
                return false;
            }

            byte model = infoPayload[0];
            byte fwMinor = infoPayload[1];
            byte fwMajor = infoPayload[2];
            byte hwVer = infoPayload[3];

            LogInfo($"RPLIDAR detected on {portName} @ {baudRate}bps (model=0x{model:X2}, fw={fwMajor}.{fwMinor}, hw={hwVer})");

            // 3. GET_HEALTH (0x52): if ProtectionStop (status == 2), send RESET (0x40) + wait 800ms
            int healthLen = RplidarProtocol.WriteGetHealth(cmdBuf);
            port.Write(cmdBuf, 0, healthLen);
            if (ReadDescriptor(port, descBuf, 500, expectedSeq) &&
                RplidarProtocol.TryParseDescriptor(descBuf, out RplidarDescriptor healthDesc) &&
                RplidarProtocol.IsGetHealthDescriptor(in healthDesc))
            {
                byte[] healthPayload = new byte[3];
                if (ReadExactOffset(port, healthPayload, 0, 3, expectedSeq) && healthPayload[0] == 2)
                {
                    LogWarn($"RPLIDAR {portName} reported ProtectionStop; sending RESET");

                    int resetLen = RplidarProtocol.WriteReset(cmdBuf);
                    port.Write(cmdBuf, 0, resetLen);
                    if (WaitCancellable(800, expectedSeq, wake))
                    {
                        return false;
                    }

                    port.DiscardInBuffer();
                }
            }

            // 4. Spin up motor via SET_MOTOR_PWM(660) = [A5 F0 02 94 02 C1] + stabilize 500ms
            Volatile.Write(ref s_status, (int)LidarConnStatus.StartingMotor);
            int pwmLen = RplidarProtocol.BuildSetMotorPwm(RplidarProtocol.DefaultMotorPwm, cmdBuf);
            port.Write(cmdBuf, 0, pwmLen);
            motorStarted = true;

            if (WaitCancellable(500, expectedSeq, wake))
            {
                return true;
            }

            port.DiscardInBuffer();

            // 5. Start standard 5B SCAN (0x20) & verify continuous descriptor [A5 5A 05 00 00 40 81] with 500ms timeout
            int scanLen = RplidarProtocol.WriteScan(cmdBuf);
            port.Write(cmdBuf, 0, scanLen);

            if (!ReadDescriptor(port, descBuf, 500, expectedSeq) ||
                !RplidarProtocol.TryParseDescriptor(descBuf, out RplidarDescriptor scanDesc) ||
                !RplidarProtocol.IsScanDescriptor(in scanDesc))
            {
                return false;
            }

            // Flush any residual bytes from a prior disconnected session before streaming new SCAN nodes
            ClearRingBuffer(markParserReset: true);

            Volatile.Write(ref s_status, (int)LidarConnStatus.Streaming);
            port.ReadTimeout = 250;
            int consecutiveTimeouts = 0;

            LogInfo($"RPLIDAR streaming 5B SCAN on {portName} @ {baudRate}bps");

            // 6. Continuous streaming loop into ring buffer
            while (!ShouldAbort(expectedSeq))
            {
                try
                {
                    int n = port.Read(readBuf, 0, readBuf.Length);
                    if (n > 0)
                    {
                        consecutiveTimeouts = 0;
                        PushRingBytes(new ReadOnlySpan<byte>(readBuf, 0, n));
                    }
                }
                catch (TimeoutException)
                {
                    consecutiveTimeouts++;
                    if (consecutiveTimeouts >= 8) // ~2 seconds of silence -> disconnect & backoff
                    {
                        LogWarn($"RPLIDAR stream timed out on {portName}; reconnecting");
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
    private static bool ReadDescriptor(SerialPort port, byte[] desc7, int timeoutMs, int expectedSeq)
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
                if (ShouldAbort(expectedSeq))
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
                        return ReadExactOffset(port, desc7, 2, 5, expectedSeq);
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
    private static bool ReadExactOffset(SerialPort port, byte[] dst, int offset, int count, int expectedSeq)
    {
        int read = 0;
        while (read < count)
        {
            if (ShouldAbort(expectedSeq))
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

    private static bool ShouldAbort(int expectedSeq)
    {
        if (Volatile.Read(ref s_stopRequested) != 0)
        {
            return true;
        }

        lock (s_ctrlLock)
        {
            return s_reconnectSeq != expectedSeq;
        }
    }

    private static bool WaitCancellable(int delayMs, int expectedSeq, ManualResetEventSlim wake)
    {
        if (ShouldAbort(expectedSeq))
        {
            return true;
        }

        try
        {
            wake.Wait(delayMs);
        }
        catch (ObjectDisposedException)
        {
            return true;
        }

        return ShouldAbort(expectedSeq);
    }
}
