using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;

// ══════════════════════════════════════════════════════════════════
// SEATLOAD — 抢座压测控制台
//
// 每个用户的行为：
//   默认：GET /status → GET /api/list?free=1 → sleep(think-ms) → POST /api/lock
//   -light：GET /api/list?free=1 → GET /api/list?free=1 → sleep → POST /api/lock
//           （即把首步的 /status 换成第二次空座查询，全程不碰 450KB 的 /status）
//   --ultra-light：GET /api/list?free=1（读空丢弃）→ GET /api/list?free=1&pick=1 → sleep → POST /api/lock
//           （第一步仍让服务端输出全量位图，但客户端不解析、不保留，仅维持请求形态）
//   --ultra-light-max：GET /api/list?free=1&pick=1 → GET /api/list?free=1&pick=1 → sleep → POST /api/lock
//           （全程不调用非 pick 的 /api/list，服务端不再输出 337.5 KB 全量位图）
//   --skip-status：只做一次 GET /api/list?free=1 → sleep → POST /api/lock
//     200 → 抢到，退出
//     409 → 座位被抢，重新走整个流程
//     其它 → 记为错误，重新走
//   无空座 → 全局退出
//
// 用法：
//   SEATLOAD --url http://127.0.0.1:5214 --users 10000 --concurrency 500
//   SEATLOAD --url http://127.0.0.1:5214 --users 3000000 --concurrency 4000 -light
//   SEATLOAD --url http://127.0.0.1:5214 --users 3000000 --concurrency 4000 --ultra-light-max
// ══════════════════════════════════════════════════════════════════

// ── 参数 ─────────────────────────────────────────────────────────
var OutLock = new object();

try { Console.OutputEncoding = System.Text.Encoding.UTF8; } catch { }

string url = "http://127.0.0.1:5214";
int users = 10_000;
int concurrency = 500;
int thinkMs = 100;
int maxAttempts = 100;
int timeoutMs = 10_000;
int seed = 20261201;
bool skipStatus = false;
bool light = false;
bool ultraLight = false;
bool ultraLightMax = false;

for (int i = 0; i < args.Length; i++)
{
    string? next = i + 1 < args.Length ? args[i + 1] : null;
    switch (args[i])
    {
        case "--url": url = next ?? url; i++; break;
        case "--users": users = int.Parse(next!); i++; break;
        case "--concurrency": concurrency = int.Parse(next!); i++; break;
        case "--think-ms": thinkMs = int.Parse(next!); i++; break;
        case "--max-attempts": maxAttempts = int.Parse(next!); i++; break;
        case "--timeout-ms": timeoutMs = int.Parse(next!); i++; break;
        case "--seed": seed = int.Parse(next!); i++; break;
        case "--skip-status": skipStatus = true; break;
        case "-light":
        case "--light": light = true; break;
        case "--ultra-light": ultraLight = true; light = true; break;
        case "--ultra-light-max": ultraLightMax = true; ultraLight = true; light = true; break;
        case "--help":
        case "-h":
            Log("usage: SEATLOAD --url <base> --users <n> --concurrency <n> [--think-ms 100] [--max-attempts 100] [--timeout-ms 10000] [--seed 1] [-light] [--ultra-light] [--ultra-light-max] [--skip-status]");
            Log("  -light            replace GET /status with a second GET /api/list?free=1 (2 free-seat lookups per attempt)");
            Log("  --ultra-light     light flow, but the second lookup uses &pick=1 (server returns a single seat number)");
            Log("  --ultra-light-max ultra-light flow, but BOTH lookups use &pick=1 (never pulls the 337.5 KB bitmap)");
            Log("  --skip-status     omit GET /status entirely (1 free-seat lookup per attempt)");
            return 0;
        default:
            Log($"unknown argument: {args[i]} (try --help)");
            return 2;
    }
}

url = url.TrimEnd('/');

// ── 计数器 ───────────────────────────────────────────────────────
long statusReqs = 0, listReqs = 0, lockReqs = 0;
long lockOk = 0, conflicts = 0;
long success = 0, noSeat = 0, gaveUp = 0;
long completed = 0;

var errors = new ConcurrentDictionary<string, long>(StringComparer.Ordinal);
var stop = new CancellationTokenSource();

bool noSeats = false;

void RecordError(string kind) => errors.AddOrUpdate(kind, 1, static (_, v) => v + 1);

// ── HTTP ─────────────────────────────────────────────────────────
using var handler = new SocketsHttpHandler
{
    MaxConnectionsPerServer = 200_000,
    PooledConnectionLifetime = TimeSpan.FromMinutes(10),
    AutomaticDecompression = DecompressionMethods.All,
    ConnectTimeout = TimeSpan.FromSeconds(10),
    EnableMultipleHttp2Connections = true,
};

using var http = new HttpClient(handler)
{
    Timeout = TimeSpan.FromMilliseconds(timeoutMs),
    DefaultRequestVersion = HttpVersion.Version11,
};

// ── 启动信息 ─────────────────────────────────────────────────────
Log($"SEATLOAD  target={url}");
Log($"users={users} concurrency={concurrency} think={thinkMs}ms maxAttempts={maxAttempts} timeout={timeoutMs}ms");
Log($"flow={FlowName()}");

// 基线：记录压测前已占座位数，供超卖核对使用
int baselineOccupied = 0;
int totalSeats = 0;
{
    using var probe = await FetchFreeSeatAsync(CancellationToken.None, fresh: true);
    if (probe is null)
    {
        Log("FATAL: cannot reach /api/list?free=1, aborting");
        return 2;
    }
    baselineOccupied = probe.Occupied;
    totalSeats = probe.Total;
    Log($"baseline: total={totalSeats} occupied={baselineOccupied} free={probe.Free}");
}

// ── 进度报告状态 ─────────────────────────────────────────────────
int lastDecile = -1;
var progressLock = new object();
var sw = Stopwatch.StartNew();

// 独立节流器：按 decile 推进报告，避免突发完成时 10 行挤在同一毫秒
using var progressCts = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
var progressTask = Task.Run(async () =>
{
    while (!progressCts.IsCancellationRequested)
    {
        ReportProgress();
        try { await Task.Delay(100, progressCts.Token); }
        catch (OperationCanceledException) { break; }
    }
});

void ReportProgress()
{
    if (users <= 0) return;
    long done = Interlocked.Read(ref completed);
    int decile = (int)(done * 10 / users);
    if (decile <= 0) return;
    if (decile > 10) decile = 10;

    lock (progressLock)
    {
        if (decile <= lastDecile) return;
        lastDecile = decile;

        long q = Interlocked.Read(ref statusReqs) + Interlocked.Read(ref listReqs) + Interlocked.Read(ref lockReqs);
        double sec = sw.Elapsed.TotalSeconds;
        Log($"progress {decile * 10,3}%  completed={done}/{users}  pending={users - done}" +
            $"  elapsed={sec:F2}s  qps={R(q / Math.Max(sec, 1e-9))}" +
            $"  ok={Interlocked.Read(ref success)}  no-seat={Interlocked.Read(ref noSeat)}" +
            $"  err={TotalErrors()}");
    }
}

// ── 主循环 ───────────────────────────────────────────────────────
await Parallel.ForEachAsync(
    Enumerable.Range(0, users),
    new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, concurrency) },
    async (userId, _) => await RunUserAsync(userId));

sw.Stop();
progressCts.Cancel();

// 收尾：补齐最后一个档位（例如全部完成时还没报到 100%）
ReportProgress();

// ── 最终状态 ─────────────────────────────────────────────────────
var final = await FetchFreeSeatAsync(CancellationToken.None, fresh: true);
int finalOccupied = final?.Occupied ?? -1;
int finalFree = final?.Free ?? -1;
final?.Dispose();

long totalReqs = statusReqs + listReqs + lockReqs;
long totalErrors = TotalErrors();
long expectedOccupied = baselineOccupied + Interlocked.Read(ref success);

// 超卖核对：DB/位图侧占用必须严格等于「基线 + 本次成功数」，
// 且不能超过座位总数。任何不相等都说明有记录丢失或重复占用。
bool oversell = final is null
    || finalOccupied > totalSeats
    || finalOccupied != expectedOccupied;

// 用户账目必须闭合：抢到的 + 无座的 + 放弃的 == 总用户数
long accounted = Interlocked.Read(ref success) + Interlocked.Read(ref noSeat) + Interlocked.Read(ref gaveUp);
bool usersBalanced = accounted == users;

bool allGotSeat = Interlocked.Read(ref success) == users;

// ── 报告 ─────────────────────────────────────────────────────────
Log("");
Log("════════════════════ RESULT ════════════════");
Log($"total time        : {sw.Elapsed.TotalSeconds:F3} s");
Log($"seats             : total={totalSeats}  occupied={finalOccupied}  free={finalFree}"
    + $"  (baseline={baselineOccupied}  claimed={success})");
Log($"users             : {users}");
Log($"  got seat        : {success}");
Log($"  no seat left    : {noSeat}");
Log($"  gave up         : {gaveUp}   (exhausted max-attempts={maxAttempts})");
Log($"  accounted       : {accounted}/{users}  ({(usersBalanced ? "balanced" : "MISMATCH")})");
Log($"  all users seated: {(allGotSeat ? "YES" : "NO")}");
Log($"qps (all reqs)    : {R(totalReqs / Math.Max(sw.Elapsed.TotalSeconds, 1e-9))}"
    + $"   [status={statusReqs} list={listReqs} lock={lockReqs}]");
Log($"tps (lock ok)     : {R(lockOk / Math.Max(sw.Elapsed.TotalSeconds, 1e-9))}");
Log($"conflicts (409)   : {conflicts}  (not counted as errors)");
Log($"errors            : {totalErrors}");
if (!errors.IsEmpty)
{
    foreach (var kv in errors.OrderByDescending(k => k.Value))
        Log($"  - {kv.Key} x {kv.Value}");
}
Log($"oversell check    : {(oversell ? "FAIL" : "PASS")}"
    + $"  (expected={expectedOccupied} actual={finalOccupied} totalSeats={totalSeats})");
Log($"users balanced    : {(usersBalanced ? "PASS" : "FAIL")}");

int exitCode = (!oversell && totalErrors == 0 && usersBalanced) ? 0 : 1;
Log($"exit code         : {exitCode}");
Log("════════════════════════════════════════════");

return exitCode;

// ══════════════════════════════════════════════════════════════════
// 单个用户：status → list → think → lock，失败重来
// ══════════════════════════════════════════════════════════════════
async Task RunUserAsync(int userId)
{
    var rng = new Random(unchecked(seed * 31 + userId));
    long userValue = 1_000_000L + userId;   // 避开 --fill 演示数据的 owner 区间

    try
    {
        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            if (noSeats || stop.IsCancellationRequested)
            {
                Interlocked.Increment(ref noSeat);
                Interlocked.Increment(ref completed);
                ReportProgress();
                return;
            }

            // ① 首步：默认 GET /status；light 换成一次空座查询；ultra-light 换成「全量读空 + pick」；
            //    ultra-light-max 换成「pick + pick」；--skip-status 则整步跳过。
            //    位图响应持有池化缓冲，本轮结束必须归还（见 finally）。
            FreeSeatResponse? firstLookup = null;
            FreeSeatResponse? freeSeat = null;
            PickSeatResponse? pickSeat = null;
            try
            {

            if (ultraLight)
            {
                // ultra-light / ultra-light-max 的第一跳。
                //   ultra-light    ：拉一次全量位图但「不保存」——直接读进 Stream.Null 丢弃。
                //                    目的：保持与 light 相同的请求形态（服务端仍要输出全量位图），
                //                    但客户端不分配/不解析/不保留任何缓冲，从而把内存开销降到最低。
                //   ultra-light-max：改走 &pick=1，服务端只回一个座号（放在响应头），
                //                    不再输出 337.5 KB 全量位图，环回带宽因此降两个数量级。
                if (ultraLightMax)
                {
                    PickSeatResponse? firstPick = null;
                    try
                    {
                        firstPick = await FetchPickSeatAsync(stop.Token);
                        Interlocked.Increment(ref listReqs);
                    }
                    catch (OperationCanceledException) when (noSeats)
                    {
                        Interlocked.Increment(ref noSeat);
                        Interlocked.Increment(ref completed);
                        ReportProgress();
                        return;
                    }
                    catch (Exception ex)
                    {
                        Interlocked.Increment(ref listReqs);
                        RecordError($"list {ex.GetType().Name}");
                        continue;
                    }

                    if (firstPick is null)
                    {
                        RecordError("list null");
                        continue;
                    }

                    // 首跳已无空座：不必再发第二跳
                    if (firstPick.Pick < 0)
                    {
                        noSeats = true;
                        try { stop.Cancel(); } catch { }
                        Interlocked.Increment(ref noSeat);
                        Interlocked.Increment(ref completed);
                        ReportProgress();
                        return;
                    }
                }
                else
                {
                    try
                    {
                        using var bulk = await http.GetAsync($"{url}/api/list?free=1",
                            HttpCompletionOption.ResponseHeadersRead, stop.Token);
                        Interlocked.Increment(ref listReqs);

                        if (!bulk.IsSuccessStatusCode)
                        {
                            RecordError($"list HTTP {(int)bulk.StatusCode}");
                            continue;
                        }

                        // 读空丢弃：必须读完，否则连接无法复用
                        await bulk.Content.CopyToAsync(Stream.Null, stop.Token);
                    }
                    catch (OperationCanceledException) when (noSeats)
                    {
                        Interlocked.Increment(ref noSeat);
                        Interlocked.Increment(ref completed);
                        ReportProgress();
                        return;
                    }
                    catch (Exception ex)
                    {
                        Interlocked.Increment(ref listReqs);
                        RecordError($"list {ex.GetType().Name}");
                        continue;
                    }
                }

                // 第二跳始终是真正的 pick，取到的座号用于 ⑤ 的 /api/lock
                try
                {
                    pickSeat = await FetchPickSeatAsync(stop.Token);
                    Interlocked.Increment(ref listReqs);
                }
                catch (OperationCanceledException) when (noSeats)
                {
                    Interlocked.Increment(ref noSeat);
                    Interlocked.Increment(ref completed);
                    ReportProgress();
                    return;
                }
                catch (Exception ex)
                {
                    Interlocked.Increment(ref listReqs);
                    RecordError($"list {ex.GetType().Name}");
                    continue;
                }

                if (pickSeat is null)
                {
                    RecordError("list null");
                    continue;
                }

                if (pickSeat.Pick < 0)
                {
                    noSeats = true;
                    try { stop.Cancel(); } catch { }
                    Interlocked.Increment(ref noSeat);
                    Interlocked.Increment(ref completed);
                    ReportProgress();
                    return;
                }
            }
            else if (light)
            {
                // -light：原本的 /status 换成 GET /api/list?free=1
                try
                {
                    firstLookup = await FetchFreeSeatAsync(stop.Token);
                    Interlocked.Increment(ref listReqs);
                }
                catch (OperationCanceledException) when (noSeats)
                {
                    Interlocked.Increment(ref noSeat);
                    Interlocked.Increment(ref completed);
                    ReportProgress();
                    return;
                }
                catch (Exception ex)
                {
                    Interlocked.Increment(ref listReqs);
                    RecordError($"list {ex.GetType().Name}");
                    continue;
                }

                if (firstLookup is null)
                {
                    RecordError("list null");
                    continue;
                }

                if (firstLookup.Number < 0)
                {
                    noSeats = true;
                    try { stop.Cancel(); } catch { }
                    Interlocked.Increment(ref noSeat);
                    Interlocked.Increment(ref completed);
                    ReportProgress();
                    return;
                }
            }
            else if (!skipStatus)
            {
                try
                {
                    using var statusResp = await http.GetAsync($"{url}/status",
                        HttpCompletionOption.ResponseHeadersRead, stop.Token);
                    Interlocked.Increment(ref statusReqs);
                    if (!statusResp.IsSuccessStatusCode)
                    {
                        RecordError($"status HTTP {(int)statusResp.StatusCode}");
                    }
                    else
                    {
                        await statusResp.Content.CopyToAsync(Stream.Null, stop.Token);
                    }
                }
                catch (OperationCanceledException) when (noSeats)
                {
                    // 被全局"无座"信号中断：属于无座退出，不是放弃
                    Interlocked.Increment(ref noSeat);
                    Interlocked.Increment(ref completed);
                    ReportProgress();
                    return;
                }
                catch (Exception ex)
                {
                    Interlocked.Increment(ref statusReqs);
                    RecordError($"status {ex.GetType().Name}");
                    continue;
                }
            }

            // ② GET /api/list?free=1 —— 返回所有空座位位图，本地随机挑一个
            //    ultra-light 下改走 &pick=1，服务端直接回一个座号。
            if (!ultraLight)
            {
                try
                {
                    freeSeat = await FetchFreeSeatAsync(stop.Token);
                    Interlocked.Increment(ref listReqs);
                }
                catch (OperationCanceledException) when (noSeats)
                {
                    Interlocked.Increment(ref noSeat);
                    Interlocked.Increment(ref completed);
                    ReportProgress();
                    return;
                }
                catch (Exception ex)
                {
                    Interlocked.Increment(ref listReqs);
                    RecordError($"list {ex.GetType().Name}");
                    continue;
                }

                if (freeSeat is null)
                {
                    RecordError("list null");
                    continue;
                }

                if (freeSeat.Free <= 0 || freeSeat.Number < 0)
                {
                    // 从所有空座中随机挑一个（-1 表示没有空座）
                    noSeats = true;
                    try { stop.Cancel(); } catch { }
                    Interlocked.Increment(ref noSeat);
                    Interlocked.Increment(ref completed);
                    ReportProgress();
                    return;
                }
            }

            // ③ 模拟用户思考 100ms（这一步是制造真实争用的关键）
            if (thinkMs > 0)
            {
                try { await Task.Delay(thinkMs, stop.Token); }
                catch (OperationCanceledException) when (noSeats)
                {
                    Interlocked.Increment(ref noSeat);
                    Interlocked.Increment(ref completed);
                    ReportProgress();
                    return;
                }
            }

            // ④ 选定座位：ultra-light 用服务端给的座号，其余从位图里随机挑
            int seat;
            if (ultraLight)
            {
                seat = pickSeat!.Pick;
            }
            else
            {
                seat = PickRandomFreeSeat(freeSeat!, rng);
                if (seat < 0)
                {
                    // 位图解码失败或已被抢空，重来
                    continue;
                }
            }

            // ⑤ POST /api/lock
            HttpStatusCode code;
            try
            {
                using var body = new StringContent(
                    $"{{\"number\":{seat},\"user\":{userValue}}}",
                    System.Text.Encoding.UTF8, "application/json");
                using var lockResp = await http.PostAsync($"{url}/api/lock", body, stop.Token);
                Interlocked.Increment(ref lockReqs);
                code = lockResp.StatusCode;
                await lockResp.Content.CopyToAsync(Stream.Null, stop.Token);
            }
            catch (OperationCanceledException) when (noSeats)
            {
                // 关键：请求可能已经在服务端生效，只是本地取消。
                // 绝不能记作 no-seat（那会让 claimed 少算、超卖核对误报 FAIL）。
                // 用同一 (seat,user) 重发一次：服务端有幂等，成功则返回 200 且 reused=true。
                if (await ResolveCancelledLockAsync(seat, userValue))
                {
                    Interlocked.Increment(ref lockOk);
                    Interlocked.Increment(ref success);
                    Interlocked.Increment(ref completed);
                    ReportProgress();
                    return;
                }

                // 确认没抢到（座位被别人拿走），按无座退出
                Interlocked.Increment(ref noSeat);
                Interlocked.Increment(ref completed);
                ReportProgress();
                return;
            }
            catch (Exception ex)
            {
                Interlocked.Increment(ref lockReqs);
                RecordError($"lock {ex.GetType().Name}");
                continue;
            }

            if (code == HttpStatusCode.OK)
            {
                Interlocked.Increment(ref lockOk);
                Interlocked.Increment(ref success);
                Interlocked.Increment(ref completed);
                ReportProgress();
                return;
            }

            if (code == HttpStatusCode.Conflict)   // 409：座位被抢，重来，不算错误
            {
                Interlocked.Increment(ref conflicts);
                continue;
            }

            RecordError($"lock HTTP {(int)code}");
            }
            finally
            {
                // 归还池化缓冲：无论正常结束、continue 还是 return（return 也会经过 finally）。
                firstLookup?.Dispose();
                freeSeat?.Dispose();
            }
        }

        // 超过 maxAttempts 仍未抢到
        Interlocked.Increment(ref gaveUp);
        Interlocked.Increment(ref completed);
        ReportProgress();
    }
    catch (Exception ex)
    {
        RecordError($"user {ex.GetType().Name}");
        Interlocked.Increment(ref completed);
        ReportProgress();
    }
}

// ══════════════════════════════════════════════════════════════════
// 辅助
// ══════════════════════════════════════════════════════════════════

async Task<FreeSeatResponse?> FetchFreeSeatAsync(CancellationToken ct, bool fresh = false)
{
    // 热路径改为二进制协议：body 是原始 1-bit 位图，元数据在响应头。
    string q = fresh ? "/api/list?free=1&fresh=1" : "/api/list?free=1";
    using var resp = await http.GetAsync($"{url}{q}", HttpCompletionOption.ResponseHeadersRead, ct);
    if (!resp.IsSuccessStatusCode) return null;

    int total = (int)(resp.Headers.TryGetValues("X-Seat-Total", out var t) ? long.Parse(t.First()) : 0);
    int free = (int)(resp.Headers.TryGetValues("X-Seat-Free", out var f) ? long.Parse(f.First()) : 0);
    int occupied = (int)(resp.Headers.TryGetValues("X-Seat-Occupied", out var o) ? long.Parse(o.First()) : 0);
    long version = resp.Headers.TryGetValues("X-Seat-Version", out var v) ? long.Parse(v.First()) : 0;

    // 用池化缓冲读取，避免每次分配 337.5 KB 的 LOH 对象。
    int len = (int)(resp.Content.Headers.ContentLength ?? 0);
    byte[] bits = System.Buffers.ArrayPool<byte>.Shared.Rent(len > 0 ? len : 1);

    try
    {
        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        await stream.ReadExactlyAsync(bits.AsMemory(0, len), ct);
    }
    catch
    {
        System.Buffers.ArrayPool<byte>.Shared.Return(bits);
        throw;
    }

    return new FreeSeatResponse(total, free, occupied, len, version, bits) { Pooled = true };
}

/// <summary>
/// ultra-light：GET /api/list?free=1&amp;pick=1
/// 服务端只返回一个空座号（放在 X-Seat-Pick 头里），响应体为空。
/// 拿到的可能是「已被别人抢走」的座位，lock 会返回 409，客户端重试即可。
/// </summary>
async Task<PickSeatResponse?> FetchPickSeatAsync(CancellationToken ct)
{
    using var resp = await http.GetAsync($"{url}/api/list?free=1&pick=1",
        HttpCompletionOption.ResponseHeadersRead, ct);
    if (!resp.IsSuccessStatusCode) return null;

    int total = (int)(resp.Headers.TryGetValues("X-Seat-Total", out var t) ? long.Parse(t.First()) : 0);
    int free = (int)(resp.Headers.TryGetValues("X-Seat-Free", out var f) ? long.Parse(f.First()) : 0);
    int occupied = (int)(resp.Headers.TryGetValues("X-Seat-Occupied", out var o) ? long.Parse(o.First()) : 0);
    long version = resp.Headers.TryGetValues("X-Seat-Version", out var v) ? long.Parse(v.First()) : 0;
    int pick = (int)(resp.Headers.TryGetValues("X-Seat-Pick", out var p) ? long.Parse(p.First()) : -1);

    // 服务端不返回 body，但必须读空才能复用连接
    await resp.Content.CopyToAsync(Stream.Null, ct);

    return new PickSeatResponse(total, free, occupied, version, pick);
}

/// <summary>
/// 压测结束时本地已取消请求，但服务端可能已经生效。
/// 用同一个 (seat, user) 重发一次确认：服务端按 owner 幂等，若当初成功则返回 200。
/// 这一次复核不计入 qps（它是收尾对账，不是压测流量）。
/// </summary>
async Task<bool> ResolveCancelledLockAsync(int seat, long user)
{
    try
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var body = new StringContent(
            $"{{\"number\":{seat},\"user\":{user}}}",
            System.Text.Encoding.UTF8, "application/json");
        using var resp = await http.PostAsync($"{url}/api/lock", body, cts.Token);
        return resp.StatusCode == HttpStatusCode.OK;
    }
    catch
    {
        return false;
    }
}

/// <summary>
/// 从返回的空座位位图中随机挑一个空座。
/// 位图约定：1 = 空闲，LSB-first（第 i 座 → bits[i>>3] 的 i&7 位）。
/// </summary>
static int PickRandomFreeSeat(FreeSeatResponse resp, Random rng)
{
    if (resp.Free <= 0) return -1;

    byte[] bits = resp.Bits;
    int total = resp.Total;
    if (total <= 0 || bits.Length < (total + 7) >> 3) return -1;

    // 位图里 1 的个数应等于 free；若明显不符，说明读到撕裂快照，重来即可
    // 随机起点环形扫描：避免所有用户都从第 0 座开始抢
    int start = rng.Next(total);
    for (int i = 0; i < total; i++)
    {
        int idx = start + i;
        if (idx >= total) idx -= total;
        if (((bits[idx >> 3] >> (idx & 7)) & 1) == 1) return idx;
    }
    return -1;
}

long TotalErrors()
{
    long sum = 0;
    foreach (var kv in errors) sum += kv.Value;
    return sum;
}

static string R(double v) => v.ToString("N2");

// 供启动日志使用的流量形态标签。必须按「最具体 → 最宽泛」的顺序判断：
// ultraLight / ultraLightMax 都会把 light 置为 true，先判 light 会误报。
string FlowName() =>
    ultraLightMax ? "ultra-light-max (list?free=1&pick=1 x2)"
    : ultraLight ? "ultra-light (list?free=1 discard + list?free=1&pick=1)"
    : light ? "light (list?free=1 x2)"
    : skipStatus ? "no-status (list?free=1 x1)"
    : "status + list?free=1";

void Log(string message)
{
    lock (OutLock) Console.WriteLine($"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}  {message}");
}

// ══════════════════════════════════════════════════════════════════

sealed record PickSeatResponse(int Total, int Free, int Occupied, long Version, int Pick);

sealed record FreeSeatResponse(
    int Total,
    int Free,
    int Occupied,
    int Bytes,
    long Version,
    byte[] Bits) : IDisposable
{
    /// <summary>
    /// 位图里没有座位时为 -1，用于兼容旧版「只返回一个座号」的语义。
    /// </summary>
    public int Number => Free > 0 ? 0 : -1;

    /// <summary>池化缓冲是否由本实例持有，需在 Dispose 时归还。</summary>
    public bool Pooled { get; init; }

    public void Dispose()
    {
        if (Pooled && Bits is not null)
            System.Buffers.ArrayPool<byte>.Shared.Return(Bits);
    }
}
