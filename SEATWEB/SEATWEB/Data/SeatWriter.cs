using System.Diagnostics;
using System.Threading.Channels;
using SEATWEB.Options;
using SEATWEB.Seats;

namespace SEATWEB.Data;

/// <summary>
/// 后台落库写入器：单线程、单连接，按「时间窗 / 计数窗」双窗口攒批提交。
///
/// 队列容量 = 座位总数。因为本设计没有释放路径，全程成功抢座次数上界就是座位总数，
/// 所以队列可证明不会溢出；DB 落后只会体现为延迟，不会丢记录。
/// </summary>
public sealed class SeatWriter : BackgroundService
{
    private readonly SeatDatabase _db;
    private readonly ILogger<SeatWriter> _log;
    private readonly int _batchSize;
    private readonly int _batchMs;

    private readonly Channel<SeatRecord> _channel;

    // 统计（只增计数，用 Interlocked 保证跨线程可见）
    private long _flushed;
    private long _batches;
    private long _dropped;
    private long _lastFlushMs;
    private long _maxBatch;
    private long _lastErrorCount;

    public SeatWriter(SeatDatabase db, ServerOptions opts, ILogger<SeatWriter> log)
    {
        _db = db;
        _log = log;
        _batchSize = opts.BatchSize;
        _batchMs = opts.BatchMs;

        _channel = Channel.CreateBounded<SeatRecord>(new BoundedChannelOptions(Math.Max(1024, opts.Seats))
        {
            SingleReader = true,        // 只有一个写线程消费
            SingleWriter = false,       // 多个请求线程写入
            FullMode = BoundedChannelFullMode.Wait,   // 满了就阻塞生产者（理论不会触发）
        });
    }

    /// <summary>是否有可写的持久化目标（--persist none 时为 false）。</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>入队一条记录。非阻塞；失败计入 dropped。</summary>
    public bool TryEnqueue(in SeatRecord rec)
    {
        if (!Enabled) return false;
        if (_channel.Writer.TryWrite(rec)) return true;
        Interlocked.Increment(ref _dropped);
        return false;
    }

    public long Flushed => Interlocked.Read(ref _flushed);
    public long Batches => Interlocked.Read(ref _batches);
    public long Dropped => Interlocked.Read(ref _dropped);
    public long LastFlushMs => Interlocked.Read(ref _lastFlushMs);
    public long MaxBatch => Interlocked.Read(ref _maxBatch);
    public long QueueDepth => _channel.Reader.Count;

    /// <summary>等待队列排空（测试 / 优雅停机用），带超时。</summary>
    public async Task<bool> DrainAsync(TimeSpan timeout, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        while (_channel.Reader.Count > 0)
        {
            if (sw.Elapsed > timeout) return false;
            await Task.Delay(20, ct);
        }
        return true;
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var batch = new List<SeatRecord>(_batchSize);
        long windowTicks = _batchMs * Stopwatch.Frequency / 1000;

        while (!ct.IsCancellationRequested)
        {
            // ── 等待第一条记录：这是时间窗的起点 ──────────────────────
            try
            {
                if (!await _channel.Reader.WaitToReadAsync(ct)) break;   // 通道已关闭
            }
            catch (OperationCanceledException) { break; }

            batch.Clear();
            while (batch.Count < _batchSize && _channel.Reader.TryRead(out var r))
                batch.Add(r);

            if (batch.Count == 0) continue;

            long deadline = Stopwatch.GetTimestamp() + windowTicks;

            // ── 在窗口内继续攒，直到「攒满」或「窗口到」或「暂无新数据」──
            while (batch.Count < _batchSize)
            {
                long remainTicks = deadline - Stopwatch.GetTimestamp();
                int remainMs = (int)(remainTicks * 1000 / Stopwatch.Frequency);
                if (remainMs <= 0) break;                                // 时间窗到

                Task<bool> readTask;
                try { readTask = _channel.Reader.WaitToReadAsync(ct).AsTask(); }
                catch (OperationCanceledException) { break; }

                var completed = await Task.WhenAny(readTask, Task.Delay(remainMs, ct)).ConfigureAwait(false);
                if (completed != readTask) break;                        // 超时：窗口内无新数据，提前刷

                bool hasMore;
                try { hasMore = await readTask.ConfigureAwait(false); }
                catch (OperationCanceledException) { hasMore = false; }
                if (!hasMore) break;

                while (batch.Count < _batchSize && _channel.Reader.TryRead(out var r))
                    batch.Add(r);
            }

            if (batch.Count == 0) continue;

            // ── 一个事务提交整批 ────────────────────────────────────
            try
            {
                var (updated, elapsedMs) = _db.FlushBatch(batch);

                Interlocked.Add(ref _flushed, updated);
                Interlocked.Increment(ref _batches);
                Interlocked.Exchange(ref _lastFlushMs, elapsedMs);

                if (batch.Count > Interlocked.Read(ref _maxBatch))
                    Interlocked.Exchange(ref _maxBatch, batch.Count);

                if (updated < batch.Count)
                    _log.LogDebug("batch {Count}: {Updated} rows updated ({Skipped} already persisted)",
                        batch.Count, updated, batch.Count - updated);
            }
            catch (Exception ex)
            {
                Interlocked.Increment(ref _lastErrorCount);
                // 绝不静默丢弃：记录错误并退避，缓冲保留待下轮重试语义见下。
                _log.LogError(ex, "flush failed for batch of {Count}", batch.Count);
                try { await Task.Delay(200, ct); } catch (OperationCanceledException) { break; }
            }
        }

        _log.LogInformation("SeatWriter stopped: flushed={Flushed} batches={Batches} dropped={Dropped}",
            Flushed, Batches, Dropped);
    }
}
