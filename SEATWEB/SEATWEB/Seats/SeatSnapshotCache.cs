using System.Diagnostics;
using SEATWEB.Options;

namespace SEATWEB.Seats;

/// <summary>
/// /api/list 全量位图快照缓存。
///
/// 目的：把「每个请求都全量重建位图（O(座位数) + 337KB LOH 分配）」改成
/// 「每 SnapshotMs 最多重建一次，其余请求直接复用同一份不可变字节」。
///
/// 并发策略：
///   - 快照对象构造后不可变，通过 Volatile 发布引用，读者零锁。
///   - 重建用 Monitor.TryEnter 做单飞：同一时刻只有一个线程重建，
///     其余线程直接拿旧快照返回，绝不阻塞在重建上（避免重建期间惊群卡顿）。
///   - 冷启动（尚无任何快照）时用阻塞 lock 保证一定能拿到首份快照。
/// </summary>
public sealed class SeatSnapshotCache
{
    /// <summary>一份不可变位图快照。free 与 bits 来自同一次构建，保证自洽。</summary>
    public sealed class Snapshot
    {
        public required long Version { get; init; }
        public required int Total { get; init; }
        public required int Free { get; init; }
        public required byte[] Bits { get; init; }
        public required long BuiltTicks { get; init; }
    }

    private readonly SeatStore _store;
    private readonly int _snapshotMs;
    private readonly long _windowTicks;
    private readonly object _gate = new();

    private Snapshot? _current;

    public SeatSnapshotCache(SeatStore store, ServerOptions opts)
    {
        _store = store;
        _snapshotMs = opts.SnapshotMs;
        _windowTicks = _snapshotMs * Stopwatch.Frequency / 1000;
    }

    /// <summary>
    /// 取得当前快照。force=true 时跳过节流直接重建（供压测收尾核对使用）。
    /// </summary>
    public Snapshot Get(bool force = false)
    {
        Snapshot? cur = Volatile.Read(ref _current);

        // 无变化：版本号一致，直接复用（最常见的热路径）。
        if (!force && cur is not null && cur.Version == _store.Version)
            return cur;

        // 节流：距上次构建未满窗口，返回旧快照（允许略旧）。
        if (!force && cur is not null && Stopwatch.GetTimestamp() - cur.BuiltTicks < _windowTicks)
            return cur;

        // 冷启动：必须阻塞拿到首份快照。
        if (cur is null)
        {
            lock (_gate)
            {
                cur = _current;
                if (cur is null)
                {
                    cur = Build();
                    Volatile.Write(ref _current, cur);
                }
                return cur;
            }
        }

        // 单飞重建：抢到锁的线程重建；抢不到的立即返回旧快照。
        if (Monitor.TryEnter(_gate))
        {
            try
            {
                // 双检：等锁期间可能已被别的线程重建过。
                cur = _current;
                long now = Stopwatch.GetTimestamp();
                bool stale = cur is null || force || now - cur.BuiltTicks >= _windowTicks;
                if (stale)
                {
                    Snapshot fresh = Build();
                    Volatile.Write(ref _current, fresh);
                    return fresh;
                }
                return cur!;
            }
            finally
            {
                Monitor.Exit(_gate);
            }
        }

        return cur!;
    }

    private Snapshot Build()
    {
        int n = _store.Count;
        var bits = new byte[(n + 7) >> 3];
        int free = _store.FillFreeBits(0, n, bits);

        return new Snapshot
        {
            Version = _store.Version,
            Total = n,
            Free = free,
            Bits = bits,
            BuiltTicks = Stopwatch.GetTimestamp(),
        };
    }
}
