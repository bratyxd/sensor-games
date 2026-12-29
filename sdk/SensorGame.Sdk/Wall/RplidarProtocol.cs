using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using BringEngine.Core.Math;

namespace SensorGame.Sdk.Wall;

/// <summary>
/// Parsed 7-byte RPLIDAR response descriptor (sl_lidar_ans_header_t).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct RplidarDescriptor
{
    public uint DataLength;
    public byte SendMode; // 0 = Single, 1 = Loop (continuous)
    public byte DataType; // 0x04 = GET_INFO, 0x06 = GET_HEALTH, 0x81 = SCAN
    public byte Valid;
}

/// <summary>
/// Parsed 5-byte standard SCAN (0x20) measurement node from Slamtec RPLIDAR A2M12 / A2M8 / A1M8.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct RplidarNode
{
    public float AngleDeg;
    public float DistanceMm;
    public byte Quality;
    public byte IsStartOfScan;
}

/// <summary>
/// Streaming auto-resync parser state for 5-byte standard SCAN measurement nodes (0 GC, unmanaged).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct RplidarNodeParser
{
    public fixed byte Buf[5];
    public int Pos;
    public ulong NodesParsed;
    public ulong ResyncCount;

    public void Reset()
    {
        Pos = 0;
        Buf[0] = 0;
        Buf[1] = 0;
        Buf[2] = 0;
        Buf[3] = 0;
        Buf[4] = 0;
    }
}

/// <summary>
/// Pure deterministic Slamtec RPLIDAR binary serial protocol codec (verified against Slamtec/rplidar_sdk
/// and ported directly from WallPulse). Zero managed allocations; 100% unit-testable headlessly.
/// </summary>
public static unsafe class RplidarProtocol
{
    public const byte SyncByte1 = 0xA5;
    public const byte SyncByte2 = 0x5A;

    public const byte CmdStop = 0x25;
    public const byte CmdReset = 0x40;
    public const byte CmdScan = 0x20;
    public const byte CmdGetInfo = 0x50;
    public const byte CmdGetHealth = 0x52;
    public const byte CmdSetMotorPwm = 0xF0;

    public const byte DataTypeInfo = 0x04;
    public const byte DataTypeHealth = 0x06;
    public const byte DataTypeScan = 0x81;

    public const byte ModelA2M12 = 0x2C;
    public const ushort DefaultMotorPwm = 660;
    public const int DefaultBaudA2M12 = 256000;
    public const int FallbackBaud = 115200;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int WriteStop(Span<byte> dst)
    {
        if (dst.Length < 2)
        {
            return 0;
        }

        dst[0] = SyncByte1;
        dst[1] = CmdStop;
        return 2;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int WriteReset(Span<byte> dst)
    {
        if (dst.Length < 2)
        {
            return 0;
        }

        dst[0] = SyncByte1;
        dst[1] = CmdReset;
        return 2;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int WriteGetInfo(Span<byte> dst)
    {
        if (dst.Length < 2)
        {
            return 0;
        }

        dst[0] = SyncByte1;
        dst[1] = CmdGetInfo;
        return 2;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int WriteGetHealth(Span<byte> dst)
    {
        if (dst.Length < 2)
        {
            return 0;
        }

        dst[0] = SyncByte1;
        dst[1] = CmdGetHealth;
        return 2;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int WriteScan(Span<byte> dst)
    {
        if (dst.Length < 2)
        {
            return 0;
        }

        dst[0] = SyncByte1;
        dst[1] = CmdScan;
        return 2;
    }

    /// <summary>
    /// Builds the 6-byte SET_MOTOR_PWM (0xF0) request packet with trailing XOR checksum.
    /// For pwm = 660 (0x0294): [0xA5, 0xF0, 0x02, 0x94, 0x02, 0xC1].
    /// For pwm = 0   (stop)  : [0xA5, 0xF0, 0x02, 0x00, 0x00, 0x57].
    /// </summary>
    public static int BuildSetMotorPwm(ushort pwm, Span<byte> dst)
    {
        if (dst.Length < 6)
        {
            return 0;
        }

        ushort clamped = pwm > 1023 ? (ushort)1023 : pwm;
        byte lo = (byte)(clamped & 0xFF);
        byte hi = (byte)(clamped >> 8);
        byte checksum = (byte)(SyncByte1 ^ CmdSetMotorPwm ^ 0x02 ^ lo ^ hi);

        dst[0] = SyncByte1;
        dst[1] = CmdSetMotorPwm;
        dst[2] = 0x02;
        dst[3] = lo;
        dst[4] = hi;
        dst[5] = checksum;
        return 6;
    }

    /// <summary>
    /// Parses a 7-byte RPLIDAR response descriptor (0xA5 0x5A [size30|mode2 LE] [dataType]).
    /// </summary>
    public static bool TryParseDescriptor(ReadOnlySpan<byte> bytes7, out RplidarDescriptor desc)
    {
        desc = default;
        if (bytes7.Length < 7 || bytes7[0] != SyncByte1 || bytes7[1] != SyncByte2)
        {
            return false;
        }

        uint sizeMode = (uint)(bytes7[2] | (bytes7[3] << 8) | (bytes7[4] << 16) | (bytes7[5] << 24));
        desc = new RplidarDescriptor
        {
            DataLength = sizeMode & 0x3FFFFFFFu,
            SendMode = (byte)(sizeMode >> 30),
            DataType = bytes7[6],
            Valid = 1,
        };
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsGetInfoDescriptor(in RplidarDescriptor desc)
        => desc.Valid != 0 && desc.DataLength == 20u && desc.SendMode == 0 && desc.DataType == DataTypeInfo;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsGetHealthDescriptor(in RplidarDescriptor desc)
        => desc.Valid != 0 && desc.DataLength == 3u && desc.SendMode == 0 && desc.DataType == DataTypeHealth;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsScanDescriptor(in RplidarDescriptor desc)
        => desc.Valid != 0 && desc.DataLength == 5u && desc.SendMode == 1 && desc.DataType == DataTypeScan;

    /// <summary>
    /// Feeds raw serial bytes into the 5-byte LSB-first standard SCAN node parser with auto-resync.
    /// Returns number of decoded nodes written into <paramref name="outNodes"/>.
    /// </summary>
    public static int FeedScanBytes(
        ref RplidarNodeParser parser,
        ReadOnlySpan<byte> rawBytes,
        Span<RplidarNode> outNodes)
    {
        return FeedScanBytes(ref parser, rawBytes, outNodes, out _);
    }

    /// <summary>
    /// Feeds raw serial bytes into the 5-byte LSB-first standard SCAN node parser with auto-resync,
    /// stopping early if <paramref name="outNodes"/> fills so callers can drain arbitrarily large chunks with 0 GC.
    /// </summary>
    public static int FeedScanBytes(
        ref RplidarNodeParser parser,
        ReadOnlySpan<byte> rawBytes,
        Span<RplidarNode> outNodes,
        out int bytesConsumed)
    {
        int written = 0;
        int i = 0;
        int len = rawBytes.Length;

        while (i < len && written < outNodes.Length)
        {
            byte b = rawBytes[i++];
            int pos = parser.Pos;

            if (pos == 0)
            {
                // Byte 0 sync check: S (bit 0) must be inverse of !S (bit 1)
                if ((((b >> 1) ^ b) & 0x01) != 1)
                {
                    parser.ResyncCount++;
                    continue;
                }

                parser.Buf[0] = b;
                parser.Pos = 1;
            }
            else if (pos == 1)
            {
                // Byte 1 check bit C (bit 0) MUST be 1
                if ((b & 0x01) != 1)
                {
                    parser.ResyncCount++;
                    // Re-test the SAME byte as byte 0 so valid packets immediately after garbage aren't skipped
                    if ((((b >> 1) ^ b) & 0x01) == 1)
                    {
                        parser.Buf[0] = b;
                        parser.Pos = 1;
                    }
                    else
                    {
                        parser.Pos = 0;
                    }

                    continue;
                }

                parser.Buf[1] = b;
                parser.Pos = 2;
            }
            else if (pos < 4)
            {
                parser.Buf[pos] = b;
                parser.Pos = pos + 1;
            }
            else
            {
                parser.Buf[4] = b;
                byte b0 = parser.Buf[0];
                byte b1 = parser.Buf[1];
                byte b2 = parser.Buf[2];
                byte b3 = parser.Buf[3];
                byte b4 = parser.Buf[4];

                byte isStart = (byte)(b0 & 0x01);
                byte quality = (byte)(b0 >> 2);
                ushort angleQ6 = (ushort)((b1 >> 1) | (b2 << 7));
                float angleDeg = angleQ6 * (1f / 64f);
                if (angleDeg >= 360.5f)
                {
                    parser.ResyncCount++;
                    int newPos = 0;

                    // Shift and re-scan Buf[1..4] for the earliest valid sync prefix so misaligned
                    // packets do not drop 5 bytes and lock into a mod-5 phase error.
                    for (int start = 1; start < 5; start++)
                    {
                        byte c0 = parser.Buf[start];
                        if ((((c0 >> 1) ^ c0) & 0x01) != 1)
                        {
                            continue;
                        }

                        int rem = 5 - start;
                        if (rem >= 2)
                        {
                            byte c1 = parser.Buf[start + 1];
                            if ((c1 & 0x01) != 1)
                            {
                                continue;
                            }

                            if (rem >= 3)
                            {
                                byte c2 = parser.Buf[start + 2];
                                ushort candAngleQ6 = (ushort)((c1 >> 1) | (c2 << 7));
                                if (candAngleQ6 * (1f / 64f) >= 360.5f)
                                {
                                    continue;
                                }
                            }
                        }

                        for (int k = 0; k < rem; k++)
                        {
                            parser.Buf[k] = parser.Buf[start + k];
                        }

                        newPos = rem;
                        break;
                    }

                    parser.Pos = newPos;
                    continue;
                }

                if (angleDeg >= 360f)
                {
                    angleDeg -= 360f;
                }

                ushort distQ2 = (ushort)(b3 | (b4 << 8));
                float distMm = distQ2 * 0.25f;

                outNodes[written++] = new RplidarNode
                {
                    AngleDeg = angleDeg,
                    DistanceMm = distMm,
                    Quality = quality,
                    IsStartOfScan = isStart,
                };
                parser.NodesParsed++;
                parser.Pos = 0;
            }
        }

        bytesConsumed = i;
        return written;
    }

    /// <summary>
    /// Deterministic encoder for 5-byte standard SCAN measurement nodes (used by headless tests for synthetic streams).
    /// </summary>
    public static void EncodeNode(float angleDeg, float distanceMm, byte quality, bool startOfScan, Span<byte> dst5)
    {
        if (dst5.Length < 5)
        {
            return;
        }

        float normAng = angleDeg;
        while (normAng < 0f)
        {
            normAng += 360f;
        }

        while (normAng >= 360f)
        {
            normAng -= 360f;
        }

        float clampedDist = DetMath.Clamp(distanceMm, 0f, 16383.75f);
        byte q = quality > 63 ? (byte)63 : quality;
        byte sBit = (byte)(startOfScan ? 1 : 0);
        byte invS = (byte)((sBit ^ 1) << 1);

        int aQ6 = (int)(normAng * 64f + 0.5f);
        if (aQ6 < 0)
        {
            aQ6 = 0;
        }
        else if (aQ6 > 23039)
        {
            aQ6 = 23039;
        }

        int dQ2 = (int)(clampedDist * 4f + 0.5f);
        if (dQ2 < 0)
        {
            dQ2 = 0;
        }
        else if (dQ2 > 65535)
        {
            dQ2 = 65535;
        }

        dst5[0] = (byte)((q << 2) | invS | sBit);
        dst5[1] = (byte)(((aQ6 & 0x7F) << 1) | 0x01);
        dst5[2] = (byte)((aQ6 >> 7) & 0xFF);
        dst5[3] = (byte)(dQ2 & 0xFF);
        dst5[4] = (byte)((dQ2 >> 8) & 0xFF);
    }
}
