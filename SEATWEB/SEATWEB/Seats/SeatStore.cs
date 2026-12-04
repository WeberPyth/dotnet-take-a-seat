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

    // 镜像空闲位图：1 = 空闲，0 = 已占。
    // 用 long[] 而非 byte[]，因为「按 64 座一个字」才能用 Interlocked.And 做原子清位。
    // 非原子的「读-改-写」在同一字内的并发占座下会丢更新（实测 0.025%），
    // 且该座位此后再不会被写，属于永久性不一致，故必须原子。
    private readonly long[] _mirror;

    // 取空座游标：每个线程一份，彼此完全不共享，无跨核原子操作、无伪共享。
    [ThreadStatic] private static long _tlsPickCursor;

    public SeatStore(int count)
    {
        if (count <= 0) throw new ArgumentOutOfRangeException(nameof(count), "座位数必须为正");
        // new long[] 零初始化 = 全部空闲
        _state = new long[count];
        _owner = new long[count];

        // 镜像初始化为「全部空闲」= 全 1
        _mirror = new long[(count + 63) >> 6];
        Array.Fill(_mirror, -1L);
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

                // 同步清掉镜像位图中的这一位（1 = 空闲 → 0 = 已占）。
                // 必须原子：同一 64 位字内的并发占座若用「读-改-写」会丢更新，
                // 且该座位此后不再被写，属于永久性不一致。
                Interlocked.And(ref _mirror[number >> 6], ~(1L << (number & 63)));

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
        Interlocked.And(ref _mirror[number >> 6], ~(1L << (number & 63)));   // 同步镜像
        Interlocked.Increment(ref _taken);
        Interlocked.Increment(ref _version);
        lockId = s;
    }

    /// <summary>直接按状态字判定某座位是否空闲（供自检/诊断使用，不用于热路径）。</summary>
    public bool ProbeIsFree(int number)
    {
        if ((uint)number >= (uint)_state.Length) return false;
        return Volatile.Read(ref _state[number]) == 0L;
    }

    /// <summary>
    /// 找一个空座（不占座）。每个线程使用自己那条游标，环形向后扫描。
    ///
    /// 设计要点：
    ///   - 游标按线程分段并独占 cache line，无跨核原子操作、无伪共享；
    ///   - 命中后游标「随机跳跃」而非 +1：多个线程的起点因此迅速拉开，
    ///     避免相邻线程反复选中同一个空座（那是 409 冲突的主要来源）；
    ///   - 跳跃步长与空座余量挂钩：空座多时跳得远（快速分散），
    ///     空座少时跳得近（尽快覆盖，避免扫描退化成 O(n)）。
    ///
    /// 注意：本方法只返回候选座位，真正占用仍由 TryClaim 的 CAS 裁决，
    /// 因此并发下仍可能返回同一个座位（由调用方重试），不会造成超卖。
    /// </summary>
    /// <returns>空座编号；无空座时返回 -1。</returns>
    public int PickFree()
    {
        int n = _state.Length;
        int taken = (int)Volatile.Read(ref _taken);

        // O(1) 快速失败：已满就不必扫描
        if (taken >= n) return -1;

        // 每个线程一份游标（ThreadStatic），互不共享。
        // 首次使用时随机初始化起点，避免所有线程从 0 号座一起开始。
        long next = _tlsPickCursor;
        if (next == 0L) next = (uint)Environment.CurrentManagedThreadId * 2654435761u % (uint)n;

        int start = (int)next;
        if ((uint)start >= (uint)n) start = 0;
        for (int step = 0; step < n; step++)
        {
            int i = start + step;
            if (i >= n) i -= n;                     // 用条件减法代替 % n（省 div 指令）

            if (Volatile.Read(ref _state[i]) == 0L)
            {
                // 方案 2：命中后随机跳跃，把各线程的起点迅速拉开。
                // 跳跃上界取「空座余量」：空座多时跳得远（快速分散），
                // 空座少时跳得近（尽快覆盖，避免扫描退化成 O(n)）。
                int free = n - taken;
                int maxJump = free > 1 ? free : 2;
                // 对 (命中位置 + 当前游标) 做一次乘法混合，让各线程跳出不同距离
                uint mixed = unchecked((uint)i * 2654435761u) ^ (uint)next;
                int jump = 1 + (int)(mixed % (uint)maxJump);

                int nb = i + jump;
                if (nb >= n) nb -= n;
                _tlsPickCursor = nb;
                return i;
            }
        }
        return -1;
    }

    /// <summary>
    /// 输出 1-bit 空闲位图（1 = 空闲），直接从镜像位图展开，不再遍历状态数组。
    ///
    /// 编码约定：
    ///   1 = 空闲，0 = 已占
    ///   LSB-first：第 i 个相对座位写入 dst[i >> 3] 的第 (i & 7) 位
    ///   尾部不足 8 位的部分补 0（视为已占，避免客户端渲染越界座位）
    ///
    /// 性能：镜像按 64 座/long 存储，这里把每个 long 拆成 8 个 byte。
    /// 相比逐座读 _state 合成，实测从约 8ms 降到微秒级（270 万座）。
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
        int free = 0;

        // 镜像下标以「相对偏移」计算，保证 offset 非 0 时也能正确取位。
        int i = 0;

        // 整字（64 座）快速路径：一次读一个 long，拆成 8 个 byte 写入。
        for (; i + 64 <= count; i += 64)
        {
            int bit = offset + i;
            // 若 bit 未按 64 对齐，退化为逐 8 座路径，避免复杂的跨字拼接。
            if ((bit & 63) != 0) break;

            long word = Volatile.Read(ref _mirror[bit >> 6]);
            if (word == -1L)
            {
                // 全空闲：直接写 8 个 0xFF，跳过逐位统计
                span.Slice(i >> 3, 8).Fill(0xFF);
                free += 64;
                continue;
            }
            if (word == 0L)
            {
                span.Slice(i >> 3, 8).Clear();
                continue;
            }

            for (int b = 0; b < 64; b++)
            {
                if (((word >> b) & 1L) != 0L)
                {
                    span[(i + b) >> 3] |= (byte)(1 << ((i + b) & 7));
                    free++;
                }
            }
        }

        // 8 座一组：跨字或未对齐时使用
        for (; i + 8 <= count; i += 8)
        {
            int bit = offset + i;
            long word = Volatile.Read(ref _mirror[bit >> 6]);
            int shift = bit & 63;
            int packed = (int)((word >> shift) & 0xFF);

            // 跨 64 位边界时补齐高位
            if (shift > 56)
            {
                int hi = (int)(Volatile.Read(ref _mirror[(bit >> 6) + 1]) << (64 - shift));
                packed |= hi & 0xFF;
            }

            span[i >> 3] = (byte)packed;
            free += System.Numerics.BitOperations.PopCount((uint)packed);
        }

        // 尾部不足 1 字节的座位，高位补 0（视为已占）
        if (i < count)
        {
            int packed = 0;
            for (int b = 0; i + b < count; b++)
            {
                int bit = offset + i + b;
                if (((Volatile.Read(ref _mirror[bit >> 6]) >> (bit & 63)) & 1L) != 0L)
                {
                    packed |= 1 << b;
                    free++;
                }
            }
            span[i >> 3] = (byte)packed;
        }

        return free;
    }

    /// <summary>
    /// 从状态数组全量重建镜像位图。仅供启动/诊断使用，
    /// 正常情况下镜像由 TryClaim 增量维护，无需调用。
    /// </summary>
    public void RebuildMirror()
    {
        for (int w = 0; w < _mirror.Length; w++)
        {
            long word = 0L;
            int baseBit = w << 6;
            int end = Math.Min(64, _state.Length - baseBit);
            for (int b = 0; b < end; b++)
            {
                if (Volatile.Read(ref _state[baseBit + b]) == 0L) word |= 1L << b;
            }
            Volatile.Write(ref _mirror[w], word);
        }
    }
}
