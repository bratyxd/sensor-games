using System;
using System.Buffers;
using System.Buffers.Text;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Unicode;
using BringEngine.Core.Memory;
using SensorGame.Sdk.Wall;

namespace SensorGame.Sdk.Debug;

/// <summary>
/// Zero-GC UTF-16 <see cref="Span{T}"/> diagnostics builder for <c>ISensorGamePlugin.WriteDiagnostics(Span&lt;char&gt;)</c>.
/// Safely truncates without throwing when the destination buffer fills.
/// </summary>
public ref struct DiagnosticsWriter
{
    private readonly Span<char> _dst;
    private int _pos;
    private bool _truncated;

    public DiagnosticsWriter(Span<char> destination)
    {
        _dst = destination;
        _pos = 0;
        _truncated = false;
    }

    public readonly int Written => _pos;

    public readonly int Remaining => _dst.Length - _pos;

    public readonly bool Truncated => _truncated;

    public readonly ReadOnlySpan<char> WrittenSpan => _dst.Slice(0, _pos);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool AppendChar(char c)
    {
        if (_pos >= _dst.Length)
        {
            _truncated = true;
            return false;
        }

        _dst[_pos++] = c;
        return true;
    }

    public bool Append(ReadOnlySpan<char> text)
    {
        if (text.IsEmpty)
        {
            return true;
        }

        int rem = _dst.Length - _pos;
        if (rem <= 0)
        {
            _truncated = true;
            return false;
        }

        if (text.Length <= rem)
        {
            text.CopyTo(_dst.Slice(_pos));
            _pos += text.Length;
            return true;
        }

        text.Slice(0, rem).CopyTo(_dst.Slice(_pos));
        _pos += rem;
        _truncated = true;
        return false;
    }

    public bool AppendLine() => AppendChar('\n');

    public bool AppendLine(ReadOnlySpan<char> text)
    {
        bool ok = Append(text);
        return AppendChar('\n') && ok;
    }

    public bool AppendUtf8(ReadOnlySpan<byte> utf8)
    {
        if (utf8.IsEmpty)
        {
            return true;
        }

        if (_pos >= _dst.Length)
        {
            _truncated = true;
            return false;
        }

        OperationStatus status = Utf8.ToUtf16(
            utf8,
            _dst.Slice(_pos),
            out _,
            out int charsWritten,
            replaceInvalidSequences: true,
            isFinalBlock: true);

        _pos += charsWritten;
        if (status == OperationStatus.DestinationTooSmall)
        {
            _truncated = true;
            return false;
        }

        return true;
    }

    public unsafe bool AppendFixedString(in FixedString64 text)
    {
        int len = Math.Clamp((int)text.Length, 0, FixedString64.MaxBytes);
        if (len <= 0)
        {
            return true;
        }

        fixed (byte* ptr = text.Data)
        {
            return AppendUtf8(new ReadOnlySpan<byte>(ptr, len));
        }
    }

    public unsafe bool AppendFixedString(in FixedString256 text)
    {
        int len = Math.Clamp((int)text.Length, 0, FixedString256.MaxBytes);
        if (len <= 0)
        {
            return true;
        }

        fixed (byte* ptr = text.Data)
        {
            return AppendUtf8(new ReadOnlySpan<byte>(ptr, len));
        }
    }

    public bool AppendInt(long value)
    {
        if (_pos >= _dst.Length)
        {
            _truncated = true;
            return false;
        }

        if (value.TryFormat(_dst.Slice(_pos), out int written, default, CultureInfo.InvariantCulture))
        {
            _pos += written;
            return true;
        }

        _truncated = true;
        return false;
    }

    public bool AppendUInt(ulong value)
    {
        if (_pos >= _dst.Length)
        {
            _truncated = true;
            return false;
        }

        if (value.TryFormat(_dst.Slice(_pos), out int written, default, CultureInfo.InvariantCulture))
        {
            _pos += written;
            return true;
        }

        _truncated = true;
        return false;
    }

    public bool AppendHex64(ulong value)
    {
        if (!Append("0x"))
        {
            return false;
        }

        if (value.TryFormat(_dst.Slice(_pos), out int written, "X16", CultureInfo.InvariantCulture))
        {
            _pos += written;
            return true;
        }

        _truncated = true;
        return false;
    }

    public bool AppendFloat(float value, int decimals = 3)
    {
        if (_pos >= _dst.Length)
        {
            _truncated = true;
            return false;
        }

        if (!float.IsFinite(value))
        {
            return Append("NaN");
        }

        ReadOnlySpan<char> fmt = decimals switch
        {
            0 => "F0",
            1 => "F1",
            2 => "F2",
            3 => "F3",
            4 => "F4",
            _ => "G6",
        };

        if (value.TryFormat(_dst.Slice(_pos), out int written, fmt, CultureInfo.InvariantCulture))
        {
            _pos += written;
            return true;
        }

        _truncated = true;
        return false;
    }

    public bool AppendDouble(double value, int decimals = 3)
    {
        if (_pos >= _dst.Length)
        {
            _truncated = true;
            return false;
        }

        if (!double.IsFinite(value))
        {
            return Append("NaN");
        }

        ReadOnlySpan<char> fmt = decimals switch
        {
            0 => "F0",
            1 => "F1",
            2 => "F2",
            3 => "F3",
            4 => "F4",
            _ => "G6",
        };

        if (value.TryFormat(_dst.Slice(_pos), out int written, fmt, CultureInfo.InvariantCulture))
        {
            _pos += written;
            return true;
        }

        _truncated = true;
        return false;
    }

    public bool AppendKeyValue(ReadOnlySpan<char> key, ReadOnlySpan<char> value)
    {
        bool ok = Append(key);
        ok &= AppendChar('=');
        ok &= Append(value);
        ok &= AppendChar('\n');
        return ok;
    }

    public bool AppendKeyValue(ReadOnlySpan<char> key, long value)
    {
        bool ok = Append(key);
        ok &= AppendChar('=');
        ok &= AppendInt(value);
        ok &= AppendChar('\n');
        return ok;
    }

    public bool AppendKeyValue(ReadOnlySpan<char> key, ulong value)
    {
        bool ok = Append(key);
        ok &= AppendChar('=');
        ok &= AppendUInt(value);
        ok &= AppendChar('\n');
        return ok;
    }

    public bool AppendKeyValue(ReadOnlySpan<char> key, float value, int decimals = 3)
    {
        bool ok = Append(key);
        ok &= AppendChar('=');
        ok &= AppendFloat(value, decimals);
        ok &= AppendChar('\n');
        return ok;
    }

    public bool AppendKeyValue(ReadOnlySpan<char> key, bool value)
    {
        bool ok = Append(key);
        ok &= AppendChar('=');
        ok &= Append(value ? "true" : "false");
        ok &= AppendChar('\n');
        return ok;
    }

    /// <summary>
    /// Writes the standard sensor-game diagnostic header fields (game, version, seed, tick, phase, score, entities).
    /// </summary>
    public bool AppendStandardHeader(
        ReadOnlySpan<char> gameId,
        ReadOnlySpan<char> version,
        ulong seed,
        ulong tick,
        ReadOnlySpan<char> phase,
        long score,
        int entityCount)
    {
        bool ok = AppendKeyValue("game_id", gameId);
        ok &= AppendKeyValue("game_version", version);
        ok &= Append("seed=");
        ok &= AppendHex64(seed);
        ok &= AppendChar('\n');
        ok &= AppendKeyValue("tick", tick);
        ok &= AppendKeyValue("phase", phase);
        ok &= AppendKeyValue("score", score);
        ok &= AppendKeyValue("entities", entityCount);
        return ok;
    }

    /// <summary>
    /// Writes up to <paramref name="maxCount"/> recent wall hits as a compact single line:
    /// <c>recent_hits=[(0.500,0.500,Lidar@120), ...]</c> with zero GC allocations.
    /// </summary>
    public bool AppendRecentHits(ReadOnlySpan<WallHitInput> recentHits, int maxCount = 8)
    {
        bool ok = Append("recent_hits=[");
        int start = recentHits.Length > maxCount && maxCount > 0 ? recentHits.Length - maxCount : 0;
        int end = maxCount > 0 ? recentHits.Length : 0;
        for (int i = start; i < end; i++)
        {
            if (i > start)
            {
                ok &= Append(", ");
            }

            ref readonly WallHitInput h = ref recentHits[i];
            ok &= AppendChar('(');
            ok &= AppendFloat(h.U, 3);
            ok &= AppendChar(',');
            ok &= AppendFloat(h.V, 3);
            ok &= AppendChar(',');
            ok &= Append(SourceLabel(h.Source));
            ok &= AppendChar('@');
            ok &= AppendUInt(h.TickOrTimestamp);
            ok &= AppendChar(')');
        }

        ok &= Append("]\n");
        return ok;
    }

    private static ReadOnlySpan<char> SourceLabel(WallHitSource source) => source switch
    {
        WallHitSource.Mouse => "Mouse",
        WallHitSource.Lidar => "Lidar",
        WallHitSource.Synthetic => "Synthetic",
        _ => "Unknown",
    };
}

/// <summary>
/// Zero-GC UTF-8 <see cref="Span{T}"/> diagnostics builder suitable for Bring Engine's UTF-8 <c>LogSystem</c>
/// and feedback HTTP payloads.
/// </summary>
public ref struct Utf8DiagnosticsWriter
{
    private readonly Span<byte> _dst;
    private int _pos;
    private bool _truncated;

    public Utf8DiagnosticsWriter(Span<byte> destination)
    {
        _dst = destination;
        _pos = 0;
        _truncated = false;
    }

    public readonly int Written => _pos;

    public readonly int Remaining => _dst.Length - _pos;

    public readonly bool Truncated => _truncated;

    public readonly ReadOnlySpan<byte> WrittenSpan => _dst.Slice(0, _pos);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool AppendByte(byte b)
    {
        if (_pos >= _dst.Length)
        {
            _truncated = true;
            return false;
        }

        _dst[_pos++] = b;
        return true;
    }

    public bool Append(ReadOnlySpan<byte> utf8)
    {
        if (utf8.IsEmpty)
        {
            return true;
        }

        int rem = _dst.Length - _pos;
        if (rem <= 0)
        {
            _truncated = true;
            return false;
        }

        if (utf8.Length <= rem)
        {
            utf8.CopyTo(_dst.Slice(_pos));
            _pos += utf8.Length;
            return true;
        }

        utf8.Slice(0, rem).CopyTo(_dst.Slice(_pos));
        _pos += rem;
        _truncated = true;
        return false;
    }

    public bool AppendUtf16(ReadOnlySpan<char> utf16)
    {
        if (utf16.IsEmpty)
        {
            return true;
        }

        if (_pos >= _dst.Length)
        {
            _truncated = true;
            return false;
        }

        OperationStatus status = Utf8.FromUtf16(
            utf16,
            _dst.Slice(_pos),
            out _,
            out int bytesWritten,
            replaceInvalidSequences: true,
            isFinalBlock: true);

        _pos += bytesWritten;
        if (status == OperationStatus.DestinationTooSmall)
        {
            _truncated = true;
            return false;
        }

        return true;
    }

    public bool AppendInt(long value)
    {
        if (_pos >= _dst.Length)
        {
            _truncated = true;
            return false;
        }

        if (Utf8Formatter.TryFormat(value, _dst.Slice(_pos), out int written))
        {
            _pos += written;
            return true;
        }

        _truncated = true;
        return false;
    }

    public bool AppendUInt(ulong value)
    {
        if (_pos >= _dst.Length)
        {
            _truncated = true;
            return false;
        }

        if (Utf8Formatter.TryFormat(value, _dst.Slice(_pos), out int written))
        {
            _pos += written;
            return true;
        }

        _truncated = true;
        return false;
    }

    public bool AppendHex64(ulong value)
    {
        if (!Append("0x"u8))
        {
            return false;
        }

        if (Utf8Formatter.TryFormat(value, _dst.Slice(_pos), out int written, new StandardFormat('X', 16)))
        {
            _pos += written;
            return true;
        }

        _truncated = true;
        return false;
    }

    public bool AppendFloat(float value, byte decimals = 3)
    {
        if (_pos >= _dst.Length)
        {
            _truncated = true;
            return false;
        }

        if (!float.IsFinite(value))
        {
            return Append("NaN"u8);
        }

        var fmt = new StandardFormat('F', decimals);
        if (Utf8Formatter.TryFormat(value, _dst.Slice(_pos), out int written, fmt))
        {
            _pos += written;
            return true;
        }

        _truncated = true;
        return false;
    }

    public bool AppendKeyValue(ReadOnlySpan<byte> key, ReadOnlySpan<byte> value)
    {
        bool ok = Append(key);
        ok &= AppendByte((byte)'=');
        ok &= Append(value);
        ok &= AppendByte((byte)'\n');
        return ok;
    }

    public bool AppendKeyValue(ReadOnlySpan<byte> key, long value)
    {
        bool ok = Append(key);
        ok &= AppendByte((byte)'=');
        ok &= AppendInt(value);
        ok &= AppendByte((byte)'\n');
        return ok;
    }

    public bool AppendKeyValue(ReadOnlySpan<byte> key, ulong value)
    {
        bool ok = Append(key);
        ok &= AppendByte((byte)'=');
        ok &= AppendUInt(value);
        ok &= AppendByte((byte)'\n');
        return ok;
    }

    public bool AppendKeyValue(ReadOnlySpan<byte> key, float value, byte decimals = 3)
    {
        bool ok = Append(key);
        ok &= AppendByte((byte)'=');
        ok &= AppendFloat(value, decimals);
        ok &= AppendByte((byte)'\n');
        return ok;
    }
}

/// <summary>
/// Static zero-GC span formatting and UTF-8/UTF-16 transcoding helpers for sensor-game diagnostics.
/// </summary>
public static unsafe class DiagnosticsFormatter
{
    /// <summary>
    /// Formats a complete standard diagnostics snapshot into <paramref name="destination"/> with zero GC allocations.
    /// Returns the number of characters written.
    /// </summary>
    public static int FormatSnapshot(
        Span<char> destination,
        ReadOnlySpan<char> gameId,
        ReadOnlySpan<char> version,
        ulong seed,
        ulong tick,
        ReadOnlySpan<char> phase,
        long score,
        int entityCount,
        ReadOnlySpan<WallHitInput> recentHits)
    {
        var writer = new DiagnosticsWriter(destination);
        writer.AppendStandardHeader(gameId, version, seed, tick, phase, score, entityCount);
        writer.AppendRecentHits(recentHits);
        return writer.Written;
    }

    /// <summary>
    /// Encodes UTF-16 text into a UTF-8 byte span with zero GC allocations. Returns bytes written.
    /// </summary>
    public static int EncodeUtf8(ReadOnlySpan<char> utf16, Span<byte> utf8Destination)
    {
        if (utf16.IsEmpty || utf8Destination.IsEmpty)
        {
            return 0;
        }

        Utf8.FromUtf16(utf16, utf8Destination, out _, out int bytesWritten, replaceInvalidSequences: true, isFinalBlock: true);
        return bytesWritten;
    }

    /// <summary>
    /// Decodes UTF-8 bytes into a UTF-16 char span with zero GC allocations. Returns chars written.
    /// </summary>
    public static int DecodeUtf8(ReadOnlySpan<byte> utf8, Span<char> utf16Destination)
    {
        if (utf8.IsEmpty || utf16Destination.IsEmpty)
        {
            return 0;
        }

        Utf8.ToUtf16(utf8, utf16Destination, out _, out int charsWritten, replaceInvalidSequences: true, isFinalBlock: true);
        return charsWritten;
    }

    public static int DecodeFixedString64(in FixedString64 text, Span<char> utf16Destination)
    {
        int len = Math.Clamp((int)text.Length, 0, FixedString64.MaxBytes);
        if (len <= 0 || utf16Destination.IsEmpty)
        {
            return 0;
        }

        fixed (byte* ptr = text.Data)
        {
            return DecodeUtf8(new ReadOnlySpan<byte>(ptr, len), utf16Destination);
        }
    }

    public static int DecodeFixedString256(in FixedString256 text, Span<char> utf16Destination)
    {
        int len = Math.Clamp((int)text.Length, 0, FixedString256.MaxBytes);
        if (len <= 0 || utf16Destination.IsEmpty)
        {
            return 0;
        }

        fixed (byte* ptr = text.Data)
        {
            return DecodeUtf8(new ReadOnlySpan<byte>(ptr, len), utf16Destination);
        }
    }
}
