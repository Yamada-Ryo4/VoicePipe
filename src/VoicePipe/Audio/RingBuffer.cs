namespace VoicePipe.Audio;

/// <summary>
/// 高性能线程安全环形缓冲区。
///
/// 性能优化：
/// - 容量强制 2 的幂，用位运算 (&amp; _mask) 替代取模 (% Length)
/// - Write/Read 用 Array.Copy 批量拷贝替代逐样本循环
/// - Read 接受外部缓冲区，避免每次分配新数组
/// </summary>
public class RingBuffer
{
    private readonly float[] _buffer;
    private readonly int _mask; // capacity - 1，用于位运算取模
    private int _writePos;
    private int _readPos;
    private int _available;
    private int _epoch;
    private bool _hadEmergencyDrop;
    private bool _hadDriftDrop;
    private readonly object _lock = new();

    public int Available => Volatile.Read(ref _available);
    public int Capacity => _buffer.Length;
    public int Epoch => Volatile.Read(ref _epoch);

    public RingBuffer(int minCapacity)
    {
        if (minCapacity <= 0 || minCapacity > (1 << 24))
            throw new ArgumentOutOfRangeException(nameof(minCapacity), "Capacity must be in range [1, 16777216].");
        // 向上取到 2 的幂（例如 9600 → 16384，48 kHz 立体声约 170.7 ms）
        int capacity = 2;
        while (capacity < minCapacity) capacity <<= 1;
        _buffer = new float[capacity];
        _mask = capacity - 1;
    }

    public void Write(float[] data)
    {
        Write(data, 0, data.Length);
    }

    private static void ValidateBufferRange(float[] buffer, int offset, int count)
    {
        if (buffer == null) throw new ArgumentNullException(nameof(buffer));
        if (offset < 0 || count < 0 || offset > buffer.Length - count)
            throw new ArgumentOutOfRangeException(nameof(count), "Buffer slice exceeds array bounds.");
    }

    public void Write(float[] data, int offset, int count)
    {
        ValidateBufferRange(data, offset, count);
        lock (_lock)
        {
            if (WriteLocked(data, offset, count, frameAlignment: 2) > 0)
                _hadEmergencyDrop = true;
        }
    }

    /// <summary>
    /// 原子写入并在同一临界区内执行应急水位裁剪（防止写入与裁剪之间被消费者抢读）。
    /// 返回本次操作丢弃的总样本数（含容量溢出与水位裁剪，按 <paramref name="frameAlignment"/> 对齐）。
    /// </summary>
    public int WriteAndTrimToLatest(
        float[] data,
        int offset,
        int count,
        int maxSamples,
        int keepSamples,
        int frameAlignment = 2)
    {
        ValidateBufferRange(data, offset, count);
        if (maxSamples < 0)
            throw new ArgumentOutOfRangeException(nameof(maxSamples), "maxSamples must be non-negative.");
        lock (_lock)
        {
            int dropped = WriteLocked(data, offset, count, frameAlignment);
            dropped += TrimToLatestLocked(maxSamples, keepSamples, frameAlignment);
            if (dropped > 0) _hadEmergencyDrop = true;
            return dropped;
        }
    }

    /// <summary>
    /// 仅当缓冲代次仍匹配 <paramref name="expectedEpoch"/> 时，在同一临界区内原子写入并裁剪；
    /// 若代次已变更（如 Clear() 已调用），直接拒绝写入并返回 -1，杜绝旧代次 PCM 写回。
    /// </summary>
    public int WriteAndTrimIfEpoch(
        int expectedEpoch,
        float[] data,
        int offset,
        int count,
        int maxSamples,
        int keepSamples,
        int frameAlignment = 2)
    {
        ValidateBufferRange(data, offset, count);
        if (maxSamples < 0)
            throw new ArgumentOutOfRangeException(nameof(maxSamples), "maxSamples must be non-negative.");
        lock (_lock)
        {
            if (_epoch != expectedEpoch) return -1;
            int dropped = WriteLocked(data, offset, count, frameAlignment);
            dropped += TrimToLatestLocked(maxSamples, keepSamples, frameAlignment);
            if (dropped > 0) _hadEmergencyDrop = true;
            return dropped;
        }
    }

    private int WriteLocked(float[] data, int offset, int count, int frameAlignment)
    {
        if (count <= 0) return 0;
        int capacity = _buffer.Length;
        int dropped = 0;

        // 如果单次写入超出容量，只保留最后 capacity 个样本（保持帧对齐）
        if (count > capacity)
        {
            int excess = count - capacity;
            if (frameAlignment > 1)
            {
                int rem = excess % frameAlignment;
                if (rem != 0) excess += frameAlignment - rem;
            }
            if (excess >= count) return count;
            offset += excess;
            count -= excess;
            dropped += excess;
        }

        // 批量拷贝：可能需要分两段（环绕点）
        int firstChunk = Math.Min(count, capacity - _writePos);
        Array.Copy(data, offset, _buffer, _writePos, firstChunk);
        if (firstChunk < count)
            Array.Copy(data, offset + firstChunk, _buffer, 0, count - firstChunk);

        // 更新写位置
        _writePos = (_writePos + count) & _mask;

        // 更新可用量（覆盖旧数据时推进读位置，保持帧对齐）
        _available += count;
        if (_available > capacity)
        {
            int overflow = _available - capacity;
            if (frameAlignment > 1)
            {
                int rem = overflow % frameAlignment;
                if (rem != 0) overflow += frameAlignment - rem;
            }
            overflow = Math.Min(overflow, _available);
            _readPos = (_readPos + overflow) & _mask;
            _available -= overflow;
            dropped += overflow;
        }
        return dropped;
    }

    /// <summary>
    /// 读取数据到外部缓冲区，避免每次分配新数组。
    /// 返回实际读取的样本数。
    /// </summary>
    public int Read(float[] dest, int offset, int count)
        => Read(dest, offset, count, out _);

    /// <summary>
    /// 在同一临界区内原子读取样本并领取断层/裁剪标志，确保消费者精确在发生裁剪的边界执行平滑过渡。
    /// </summary>
    public int Read(float[] dest, int offset, int count, out bool hadDiscontinuity)
    {
        int read = Read(dest, offset, count, out bool hadEmergencyDrop, out bool hadDriftDrop);
        hadDiscontinuity = hadEmergencyDrop || hadDriftDrop;
        return read;
    }

    /// <summary>
    /// 在同一临界区内原子读取样本，并区分应急大裁剪/溢出断层与 1 帧慢漂移吸收。
    /// 当实际可读样本为 0 时返回 0 且两个标志均为 false（不提前消费待处理的断层标志）。
    /// </summary>
    public int Read(float[] dest, int offset, int count, out bool hadEmergencyDrop, out bool hadDriftDrop)
    {
        ValidateBufferRange(dest, offset, count);
        lock (_lock)
        {
            count = Math.Min(count, _available);
            if (count == 0)
            {
                hadEmergencyDrop = false;
                hadDriftDrop = false;
                return 0;
            }

            hadEmergencyDrop = _hadEmergencyDrop;
            hadDriftDrop = _hadDriftDrop;
            _hadEmergencyDrop = false;
            _hadDriftDrop = false;

            int capacity = _buffer.Length;
            int firstChunk = Math.Min(count, capacity - _readPos);
            Array.Copy(_buffer, _readPos, dest, offset, firstChunk);
            if (firstChunk < count)
                Array.Copy(_buffer, 0, dest, offset + firstChunk, count - firstChunk);

            _readPos = (_readPos + count) & _mask;
            _available -= count;
            return count;
        }
    }

    /// <summary>
    /// 兼容旧 API：分配新数组返回（仅用于不频繁的调用路径）。
    /// ⚠ 注意：返回数组长度可能小于参数 count（实际可读量不足时只返回可读部分）。
    /// 高频路径请用 <see cref="Read(float[], int, int)"/> 重载，零分配且明确返回读取数。
    /// </summary>
    public float[] Read(int count)
    {
        if (count < 0)
            throw new ArgumentOutOfRangeException(nameof(count), "Read count must be non-negative.");
        lock (_lock)
        {
            count = Math.Min(count, _available);
            var result = new float[count];
            if (count > 0)
            {
                _hadEmergencyDrop = false;
                _hadDriftDrop = false;
                int capacity = _buffer.Length;
                int firstChunk = Math.Min(count, capacity - _readPos);
                Array.Copy(_buffer, _readPos, result, 0, firstChunk);
                if (firstChunk < count)
                    Array.Copy(_buffer, 0, result, firstChunk, count - firstChunk);

                _readPos = (_readPos + count) & _mask;
                _available -= count;
            }
            return result;
        }
    }

    /// <summary>
    /// 若队列中积压样本超过 <paramref name="maxSamples"/>，丢弃最旧的多余样本，仅保留最新的 <paramref name="keepSamples"/> 个样本。
    /// 用于限制跨声卡时钟微漂移或冷启动突发导致的隐性延迟堆积。返回丢弃的样本数。
    /// </summary>
    public int TrimToLatest(int maxSamples, int keepSamples, int frameAlignment = 2)
    {
        if (maxSamples < 0)
            throw new ArgumentOutOfRangeException(nameof(maxSamples), "maxSamples must be non-negative.");
        lock (_lock)
        {
            int dropped = TrimToLatestLocked(maxSamples, keepSamples, frameAlignment);
            if (dropped > 0) _hadEmergencyDrop = true;
            return dropped;
        }
    }

    private int TrimToLatestLocked(int maxSamples, int keepSamples, int frameAlignment)
    {
        if (_available <= maxSamples) return 0;
        int target = Math.Clamp(keepSamples, 0, maxSamples);
        if (frameAlignment > 1) target -= target % frameAlignment;
        int drop = _available - target;
        if (frameAlignment > 1) drop -= drop % frameAlignment;
        if (drop <= 0) return 0;
        _readPos = (_readPos + drop) & _mask;
        _available -= drop;
        return drop;
    }

    /// <summary>丢弃最旧的少量完整帧，用于无感知慢速跨时钟漂移吸收。返回实际丢弃的样本数。</summary>
    public int DropOldest(int samplesToDrop, int frameAlignment = 2)
    {
        lock (_lock)
        {
            if (samplesToDrop <= 0 || _available == 0) return 0;
            int drop = Math.Min(samplesToDrop, _available);
            if (frameAlignment > 1) drop -= drop % frameAlignment;
            if (drop <= 0) return 0;
            _readPos = (_readPos + drop) & _mask;
            _available -= drop;
            _hadDriftDrop = true;
            return drop;
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            _writePos = _readPos = _available = 0;
            _hadEmergencyDrop = false;
            _hadDriftDrop = false;
            _epoch++;
        }
    }
}
