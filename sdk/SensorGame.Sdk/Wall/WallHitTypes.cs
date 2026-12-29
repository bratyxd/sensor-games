using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace SensorGame.Sdk.Wall;

/// <summary>
/// Origin of a normalized wall impact event.
/// Matches WallPulse's WallHitSource wire values.
/// </summary>
public enum WallHitSource : byte
{
    Mouse = 0,
    Lidar = 1,
    Synthetic = 2,
}

/// <summary>
/// Hardware connection lifecycle state for the Slamtec RPLIDAR serial reader.
/// </summary>
public enum LidarConnStatus : byte
{
    Disconnected = 0,
    Probing = 1,
    StartingMotor = 2,
    Streaming = 3,
    Error = 4,
}

/// <summary>
/// Unified wall-impact input shared identically by LiDAR ball hits, mouse test clicks, and playtest/synthetic hits.
/// Normalized coordinates (U, V) are in [0, 1] x [0, 1] with (0, 0) = top-left and (1, 1) = bottom-right.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct WallHitInput
{
    public float U;
    public float V;
    public WallHitSource Source;
    public ulong TickOrTimestamp;
}

/// <summary>
/// Fixed-capacity, 100% unmanaged, zero-GC FIFO ring buffer for <see cref="WallHitInput"/> events.
/// Safe to embed directly in unmanaged simulation/view structs with no manual disposal required.
/// </summary>
public struct WallHitBuffer
{
    public const int Capacity = 64;

    [InlineArray(Capacity)]
    private struct Storage
    {
        private WallHitInput _element0;
    }

    private Storage _items;
    private int _head;
    private int _count;
    private ulong _totalEnqueued;
    private ulong _droppedCount;

    public readonly int Count => _count;

    public readonly bool IsEmpty => _count == 0;

    public readonly bool IsFull => _count >= Capacity;

    public readonly ulong TotalEnqueued => _totalEnqueued;

    public readonly ulong DroppedCount => _droppedCount;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Clear()
    {
        _head = 0;
        _count = 0;
    }

    /// <summary>
    /// Resets queued hits and lifetime counters.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void ResetAll()
    {
        _head = 0;
        _count = 0;
        _totalEnqueued = 0;
        _droppedCount = 0;
    }

    /// <summary>
    /// Enqueues a hit at the tail of the buffer if capacity allows; returns false and increments <see cref="DroppedCount"/> if full.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryEnqueue(in WallHitInput hit)
    {
        if (_count >= Capacity)
        {
            _droppedCount++;
            return false;
        }

        int tail = (_head + _count) % Capacity;
        _items[tail] = hit;
        _count++;
        _totalEnqueued++;
        return true;
    }

    /// <summary>
    /// Appends a hit, overwriting the oldest entry when at capacity. Ideal for fixed-size diagnostic recent-hit histories.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void PushOverwriteOldest(in WallHitInput hit)
    {
        if (_count >= Capacity)
        {
            _items[_head] = hit;
            _head = (_head + 1) % Capacity;
            _droppedCount++;
            _totalEnqueued++;
            return;
        }

        int tail = (_head + _count) % Capacity;
        _items[tail] = hit;
        _count++;
        _totalEnqueued++;
    }

    /// <summary>
    /// Dequeues the oldest hit in FIFO order.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryDequeue(out WallHitInput hit)
    {
        if (_count <= 0)
        {
            hit = default;
            return false;
        }

        hit = _items[_head];
        _head = (_head + 1) % Capacity;
        _count--;
        return true;
    }

    /// <summary>
    /// Drains up to <paramref name="destination"/>.Length hits in FIFO order with zero allocations.
    /// </summary>
    public int DrainTo(Span<WallHitInput> destination)
    {
        int toDrain = _count < destination.Length ? _count : destination.Length;
        for (int i = 0; i < toDrain; i++)
        {
            destination[i] = _items[_head];
            _head = (_head + 1) % Capacity;
        }

        _count -= toDrain;
        return toDrain;
    }

    /// <summary>
    /// Non-destructively copies up to <paramref name="destination"/>.Length most recent hits
    /// in chronological order (oldest-to-newest among the copied slice).
    /// </summary>
    public readonly int CopyRecent(Span<WallHitInput> destination)
    {
        if (_count <= 0 || destination.IsEmpty)
        {
            return 0;
        }

        int toCopy = _count < destination.Length ? _count : destination.Length;
        int skip = _count - toCopy;
        for (int i = 0; i < toCopy; i++)
        {
            int idx = (_head + skip + i) % Capacity;
            destination[i] = _items[idx];
        }

        return toCopy;
    }

    /// <summary>
    /// Peeks an element by 0-based index from the oldest queued entry.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly bool TryPeekAt(int indexFromOldest, out WallHitInput hit)
    {
        if ((uint)indexFromOldest >= (uint)_count)
        {
            hit = default;
            return false;
        }

        int idx = (_head + indexFromOldest) % Capacity;
        hit = _items[idx];
        return true;
    }
}
