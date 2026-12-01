namespace SEATWEB.Seats;

/// <summary>
/// 进程内唯一权威座位状态。
///
/// 【单进程约束】Singleton 只是进程内单例。若以多进程（IIS 多 worker、--workers N、
/// 多实例部署）承载本服务，就会产生 N 份互不知情的权威位图，直接导致超卖。
/// 权威层必须且只能有一个进程。
///
/// 因为 user id 是完整 64 位，无法塞进状态字，故拆成两个等长数组：
///   _state[n] : [ seq : 62 ][ state : 2 ]   state: 0 = 空闲, 1 = 已占
///   _owner[n] : 完整 64 位用户 id（0 表示尚未发布）
/// 空闲当且仅当 _state[n] == 0。
///
/// 竞态说明：CAS 只能原子改一个实体，故「CAS _state」与「写 _owner」之间存在
/// 极短窗口。由于本设计没有释放路径，_owner[n] 只会被写入一次、永不改写，
/// 因此不存在 ABA；读到 0 时短暂自旋重读即可闭合窗口。
/// </summary>
public sealed class SeatStore
{
    private const long SeqMask = (1L << 62) - 1;

    private readonly long[] _state;
    private readonly long[] _owner;
    private long _seq;
    private long _version;
    private long _taken;        // 已占座位数，用于 O(1) 判断「是否还有空座」
    private long _pickCursor;   // 取空座游标

    public SeatStore(int count)
    {
        if (count <= 0) throw new ArgumentOutOfRangeException(nameof(count), "座位数必须为正");
        // new long[] 零初始化 = 全部空闲
        _state = new long[count];
        _owner = new long[count];
    }

    /// <summary>座位总数。</summary>
    public int Count => _state.Length;

    /// <summary>单调递增的变更版本号，供 ETag / 缓存判定使用。</summary>
    public long Version => Volatile.Read(ref _version);

    /// <summary>已占座位数。O(1) 读取，用于快速判断「是否还有空座」。</summary>
    public long Taken => Volatile.Read(ref _taken);

    /// <summary>空闲座位数。</summary>
    public int FreeCount => _state.Length - (int)Volatile.Read(ref _taken);

    /// <summary>
    /// 原子占座。同一 owner 重复提交返回 true（幂等），不重复占用。
    /// </summary>
    /// <param name="number">座位号，0..Count-1。</param>
    /// <param name="owner">用户 id，不得为 0（0 保留为「归属尚未发布」）。</param>
    /// <param name="lockId">成功时返回本次占用的代次，用于落库对账 / 防 ABA。</param>
    /// <param name="fresh">true = 本次真正抢到；false = 同一 owner 重复提交（幂等命中）。</param>
    public bool TryClaim(int number, long owner, out long lockId, out bool fresh)
    {
        lockId = 0;
        fresh = false;

        // 一次无符号比较同时拦住负数和越界
        if ((uint)number >= (uint)_state.Length) return false;
        if (owner == 0L) throw new ArgumentOutOfRangeException(nameof(owner), "owner 不能为 0");

        ref long cell = ref _state[number];

        for (;;)
        {
            long old = Volatile.Read(ref cell);

            if (old != 0L)
            {
                // 已占：判定归属以决定是幂等命中还是冲突
                long who = Volatile.Read(ref _owner[number]);

                // 闭合「CAS 成功但 owner 尚未发布」的瞬时窗口
                if (who == 0L)
                {
                    var sp = new SpinWait();
                    for (int i = 0; i < 8 && who == 0L; i++)
                    {
                        sp.SpinOnce();
                        who = Volatile.Read(ref _owner[number]);
                    }
                }

                if (who == owner)
                {
                    lockId = old >> 2;
                    return true;                    // 幂等命中，fresh 保持 false
                }
                return false;                       // 他人已占
            }

            long s = Interlocked.Increment(ref _seq) & SeqMask;
            long next = (s << 2) | 1L;

            if (Interlocked.CompareExchange(ref cell, next, old) == old)
            {
                Volatile.Write(ref _owner[number], owner);   // 赢家发布归属，仅此一次
                Interlocked.Increment(ref _taken);
                Interlocked.Increment(ref _version);
                lockId = s;
                fresh = true;
                return true;
            }
            // CAS 失败：座位已被他人置为占用，下一轮必走 old != 0 分支
        }
    }

    /// <summary>便捷重载：不关心 fresh 的调用点（SeatSeed 等）。</summary>
    public bool TryClaim(int number, long owner, out long seq)
        => TryClaim(number, owner, out seq, out _);

    /// <summary>
    /// 冷启动恢复：直接把某个座位写成已占状态，不走 CAS，也不产生落库记录。
    /// 仅允许在服务开始接受请求之前调用。
    /// </summary>
    public void RestoreOccupied(int number, long owner, out long lockId)
    {
        lockId = 0;
        if ((uint)number >= (uint)_state.Length) return;
        if (owner == 0L || Volatile.Read(ref _state[number]) != 0L) return;

        long s = Interlocked.Increment(ref _seq) & SeqMask;
        Volatile.Write(ref _state[number], (s << 2) | 1L);
        Volatile.Write(ref _owner[number], owner);
        Interlocked.Increment(ref _taken);
        Interlocked.Increment(ref _version);
        lockId = s;
    }

    /// <summary>
    /// 快速取一个空座（不占座）。从游标位置向后环形扫描，找到第一个空闲座位返回其编号。
    /// 复杂度 O(1) 均摊：游标只会单调向前推进，已占座位不会被重复扫描。
    /// </summary>
    /// <returns>空座编号；无空座时返回 -1。</returns>
    public int PickFree()
    {
        long taken = Volatile.Read(ref _taken);
        if (taken >= _state.Length) return -1;   // 已满，快速失败

        int n = _state.Length;
        long start = Interlocked.Increment(ref _pickCursor);

        // 从游标处开始向后找；游标每轮都前进，均摊 O(1)。
        for (int step = 0; step < n; step++)
        {
            long idx = (start + step) % n;
            int i = (int)idx;
            if (Volatile.Read(ref _state[i]) == 0L)
            {
                // 让下一轮从命中位置之后开始，避免每次都从同一处扫
                Interlocked.Exchange(ref _pickCursor, idx);
                return i;
            }
        }
        return -1;   // 全满（与 taken 一致，仅并发临界时可能走到）
    }

    /// <summary>直接按状态字判定某座位是否空闲（供自检/诊断使用，不用于热路径）。</summary>
    public bool ProbeIsFree(int number)
    {
        if ((uint)number >= (uint)_state.Length) return false;
        return Volatile.Read(ref _state[number]) == 0L;
    }

    /// <summary>
    /// 从完整状态数组现场合成 1-bit 空闲位图（不维护第二份位图）。
    ///
    /// 编码约定：
    ///   1 = 空闲，0 = 已占
    ///   LSB-first：第 i 个相对座位写入 dst[i >> 3] 的第 (i & 7) 位
    ///   尾部不足 8 位的部分补 0（视为已占，避免客户端渲染越界座位）
    ///
    /// 每个状态字只读一次，保证同一次响应内不自相矛盾（快照本身允许是撕裂的）。
    /// </summary>
    /// <param name="offset">起始座位号。</param>
    /// <param name="count">座位数量。</param>
    /// <param name="dst">输出缓冲，长度必须 &gt;= (count + 7) >> 3。</param>
    /// <returns>空闲座位数。</returns>
    public int FillFreeBits(int offset, int count, Span<byte> dst)
    {
        if (offset < 0 || count < 0 || (long)offset + count > _state.Length)
            throw new ArgumentOutOfRangeException(nameof(count));

        int bytes = (count + 7) >> 3;
        if (dst.Length < bytes) throw new ArgumentException("目标缓冲区过小", nameof(dst));

        Span<byte> span = dst[..bytes];
        // 不调用 span.Clear()：下面每个字节都会被赋值，清零纯属浪费（337KB memset）。

        int free = 0;

        // 注意：方案 B 是「每座一个 long」，不是「64 座共享一个 long」。
        // 因此必须逐座判定，不能按字批量填充——这里按 8 座一组打包成 1 字节。
        int i = 0;
        for (; i + 8 <= count; i += 8)
        {
            int seat = offset + i;
            int packed = 0;

            for (int b = 0; b < 8; b++)
            {
                if (Volatile.Read(ref _state[seat + b]) == 0L)   // 每座只读一次
                {
                    packed |= 1 << b;
                    free++;
                }
            }

            span[i >> 3] = (byte)packed;
        }

        // 尾部不足 1 字节的座位，高位补 0（视为已占）
        if (i < count)
        {
            int packed = 0;
            for (int b = 0; i + b < count; b++)
            {
                if (Volatile.Read(ref _state[offset + i + b]) == 0L)
                {
                    packed |= 1 << b;
                    free++;
                }
            }
            span[i >> 3] = (byte)packed;
        }

        return free;
    }
}
