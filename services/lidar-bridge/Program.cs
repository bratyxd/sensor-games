using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;

namespace LidarBridge;

public static class Program
{
    public static int Main(string[] args)
    {
        string calibrationPath = CalibrationStorage.GetDefaultCalibrationPath();
        string? portOverride = null;
        bool noSerial = false;

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (string.Equals(arg, "--calibration-path", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                calibrationPath = args[++i];
            }
            else if (string.Equals(arg, "--port", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                portOverride = args[++i];
            }
            else if (string.Equals(arg, "--no-serial", StringComparison.OrdinalIgnoreCase))
            {
                noSerial = true;
            }
            else if (string.Equals(arg, "--help", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(arg, "-h", StringComparison.OrdinalIgnoreCase))
            {
                Console.Error.WriteLine("LidarBridge — Headless RPLIDAR NDJSON Sidecar (v1.0.0)");
                Console.Error.WriteLine("Usage: LidarBridge [--calibration-path <path>] [--port <AUTO|COMx>] [--no-serial]");
                return 0;
            }
        }

        // Strict UTF-8 without BOM on both stdin and stdout
        var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        Console.InputEncoding = utf8NoBom;
        Console.OutputEncoding = utf8NoBom;

        object stderrLock = new object();
        void LogStderr(string msg)
        {
            lock (stderrLock)
            {
                try
                {
                    Console.Error.WriteLine(msg);
                    Console.Error.Flush();
                }
                catch
                {
                }
            }
        }

        using Stream stdoutStream = Console.OpenStandardOutput();
        using var serial = noSerial ? null : new LidarSerialReader(LogStderr);
        var session = new BridgeSession(stdoutStream, calibrationPath, serial, noSerial, portOverride, LogStderr);

        var cmdQueue = new ConcurrentQueue<string>();
        using var wake = new ManualResetEventSlim(false);
        int stdinClosed = 0;
        int cancelRequested = 0;

        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            Volatile.Write(ref cancelRequested, 1);
            try
            {
                wake.Set();
            }
            catch (ObjectDisposedException)
            {
            }
        };

        var stdinThread = new Thread(() =>
        {
            try
            {
                using Stream stdinStream = Console.OpenStandardInput();
                using var reader = new StreamReader(stdinStream, utf8NoBom, detectEncodingFromByteOrderMarks: true, bufferSize: 4096, leaveOpen: true);
                string? line;
                while ((line = reader.ReadLine()) != null)
                {
                    cmdQueue.Enqueue(line);
                    try
                    {
                        wake.Set();
                    }
                    catch (ObjectDisposedException)
                    {
                        break;
                    }
                }
            }
            catch (Exception ex)
            {
                LogStderr($"[warn] stdin reader stopped: {ex.Message}");
            }
            finally
            {
                Volatile.Write(ref stdinClosed, 1);
                try
                {
                    wake.Set();
                }
                catch (ObjectDisposedException)
                {
                }
            }
        })
        {
            Name = "LidarBridge.Stdin",
            IsBackground = true,
        };

        try
        {
            session.Start();
            stdinThread.Start();

            long lastTs = Stopwatch.GetTimestamp();
            double invFreq = 1.0 / Stopwatch.Frequency;

            while (Volatile.Read(ref cancelRequested) == 0 && !session.ShutdownRequested)
            {
                long nowTs = Stopwatch.GetTimestamp();
                float dtSec = (float)((nowTs - lastTs) * invFreq);
                lastTs = nowTs;
                long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

                while (cmdQueue.TryDequeue(out string? line))
                {
                    session.HandleCommandLine(line, nowMs);
                    if (session.ShutdownRequested)
                    {
                        break;
                    }
                }

                if (session.ShutdownRequested)
                {
                    break;
                }

                session.Tick(dtSec, nowMs);

                if (Volatile.Read(ref stdinClosed) != 0 && cmdQueue.IsEmpty)
                {
                    break;
                }

                wake.Reset();
                if (!cmdQueue.IsEmpty || Volatile.Read(ref stdinClosed) != 0 || Volatile.Read(ref cancelRequested) != 0)
                {
                    continue;
                }

                wake.Wait(8);
            }
        }
        finally
        {
            session.Stop();
            try
            {
                stdoutStream.Flush();
            }
            catch
            {
            }
        }

        return 0;
    }
}
