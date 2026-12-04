using System.Globalization;
using System.IO.Compression;
using Microsoft.AspNetCore.ResponseCompression;
using SEATWEB.Data;
using SEATWEB.Options;
using SEATWEB.Seats;
using SEATWEB.Views;

var options = ServerOptions.Parse(args);

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddSingleton(options);
// SeatStore：进程内唯一权威。注意单例只是"进程内"——权威层只能有一个进程。
builder.Services.AddSingleton(sp => new SeatStore(sp.GetRequiredService<ServerOptions>().Seats));
// /api/list?free=1 全量位图快照缓存：按 version + 时间窗节流，避免每请求全量重建。
builder.Services.AddSingleton<SeatSnapshotCache>();

// 持久化：--persist none 时完全不建库、不注册写入器
SeatDatabase? db = null;
if (options.Persist != PersistMode.None)
{
    db = new SeatDatabase(options.DbPath);
    builder.Services.AddSingleton(db);
    builder.Services.AddSingleton<SeatWriter>();
    builder.Services.AddHostedService(sp => sp.GetRequiredService<SeatWriter>());
}

builder.Services.AddResponseCompression(o =>
{
    o.EnableForHttps = true;
    o.Providers.Add<BrotliCompressionProvider>();
    o.Providers.Add<GzipCompressionProvider>();
});

var app = builder.Build();

// 注意：模板的 app.UseHttpsRedirection() 已移除。
// 它会把所有 HTTP 压测请求 307 重定向到 HTTPS，导致压测结果完全失真。

app.UseResponseCompression();

var store = app.Services.GetRequiredService<SeatStore>();

// ── 冷启动：先建库 / 校验行数，再回填位图，最后才允许演示填充 ──
if (db is not null)
{
    bool seededNow = db.EnsureSeeded(options.Seats, options.Reseed, out long seedMs);
    if (seededNow)
        app.Logger.LogInformation("seat table seeded: rows={Seats} elapsed={Ms}ms", options.Seats, seedMs);

    var taken = db.LoadTaken();
    foreach (var (number, owner, _) in taken)
        store.RestoreOccupied(number, owner, out _);

    app.Logger.LogInformation(
        "restored from db: taken={Taken} file={File} persist={Mode}",
        taken.Count, options.DbPath, options.Persist);
}

int seeded = SeatSeed.Fill(store, options.Fill, options.Seed);

app.Logger.LogInformation(
    "SeatStore ready: seats={Seats} seeded={Seeded} fill={Fill} (single-process authority)",
    store.Count, seeded, options.Fill);

if (options.Verify) SeatSelfCheck.Run(store);

app.MapGet("/api/list", async (SeatStore st, SeatSnapshotCache cache, HttpRequest req, HttpResponse res, int? offset, int? limit) =>
{
    // ?free=1：热路径。返回「所有可用空座位」的原始 1-bit 位图（1 = 空闲）。
    // 压测端拿到后从所有空座中随机挑一个，避免所有用户撞同一个座位。
    //
    // 该路径改用 application/octet-stream 直出原始字节（无 base64 / 无 JSON 序列化），
    // 元数据走 HTTP 头。全量位图由 SeatSnapshotCache 按 version + 时间窗缓存，
    // 避免每请求 O(座位数) 重建 —— 这是 270 万座 QPS 塌陷的根因。
    // 注意：不能用 bool? 绑定——参数名必须与查询键完全一致，这里键是 free，
    // 故从 HttpRequest 手工解析。
    string? freeFlag = req.Query["free"];
    if (freeFlag is not null && (freeFlag == "1" || freeFlag.Equals("true", StringComparison.OrdinalIgnoreCase)))
    {
        // pick=1：只返回一个可用座位号。响应体极小（几十字节），
        // 用于 ultra-light 压测——彻底避免「每次拉全量位图」的搬运成本。
        // 注意：这里只「找」不「占」，真正占用仍由 /api/lock 的 CAS 裁决，
        // 并发下可能返回同一座位（由客户端重试），不会超卖。
        if (req.Query["pick"] == "1")
        {
            int seat = st.PickFree();

            res.ContentType = "application/octet-stream";
            res.Headers["X-Seat-Total"] = st.Count.ToString(CultureInfo.InvariantCulture);
            res.Headers["X-Seat-Free"] = st.FreeCount.ToString(CultureInfo.InvariantCulture);
            res.Headers["X-Seat-Occupied"] = st.Taken.ToString(CultureInfo.InvariantCulture);
            res.Headers["X-Seat-Version"] = st.Version.ToString(CultureInfo.InvariantCulture);
            res.Headers["X-Seat-Pick"] = seat.ToString(CultureInfo.InvariantCulture);   // -1 = 无空座
            res.ContentLength = 0;
            return Results.Empty;
        }

        // fresh=1：跳过节流强制重建，供压测收尾/基线核对拿到最新位图。
        bool force = req.Query["fresh"] == "1";
        SeatSnapshotCache.Snapshot snap = cache.Get(force);

        res.ContentType = "application/octet-stream";
        res.Headers["X-Seat-Total"] = snap.Total.ToString(CultureInfo.InvariantCulture);
        res.Headers["X-Seat-Free"] = snap.Free.ToString(CultureInfo.InvariantCulture);
        res.Headers["X-Seat-Occupied"] = (snap.Total - snap.Free).ToString(CultureInfo.InvariantCulture);
        res.Headers["X-Seat-Version"] = snap.Version.ToString(CultureInfo.InvariantCulture);
        res.Headers["X-Seat-Bytes"] = snap.Bits.Length.ToString(CultureInfo.InvariantCulture);
        res.Headers["X-Seat-BitOrder"] = "lsb-first";
        res.Headers["X-Seat-FreeBit"] = "1";
        res.ContentLength = snap.Bits.Length;
        await res.Body.WriteAsync(snap.Bits, 0, snap.Bits.Length);
        return Results.Empty;
    }

    int off = Math.Clamp(offset ?? 0, 0, st.Count - 1);
    int cnt = Math.Clamp(limit ?? (st.Count - off), 1, st.Count - off);

    int bytes = (cnt + 7) >> 3;
    var buf = new byte[bytes];

    int free = st.FillFreeBits(off, cnt, buf);

    return Results.Ok(new
    {
        total = st.Count,
        offset = off,
        count = cnt,
        bytes,
        free,
        occupied = cnt - free,
        bitOrder = "lsb-first",
        freeBit = 1,
        version = st.Version,
        bits = Convert.ToBase64String(buf)
    });
});

app.MapPost("/api/lock", (SeatStore st, ServerOptions opt, IServiceProvider sp, LockRequest? req) =>
{
    if (req is null)
        return Results.BadRequest(new { ok = false, reason = "empty_body" });

    if (req.Number is not long number)
        return Results.BadRequest(new { ok = false, reason = "number_required" });

    if (req.User is not long user)
        return Results.BadRequest(new { ok = false, reason = "user_required" });

    // 座位号 0 合法，故用显式区间判断而不是真值判断
    if (number < 0 || number >= st.Count)
        return Results.BadRequest(new { ok = false, reason = "number_out_of_range", number, total = st.Count });

    // user 为完整 64 位 id，唯一约束是「不能为 0」——0 被保留为"归属尚未发布"
    if (user == 0L)
        return Results.BadRequest(new { ok = false, reason = "user_invalid", message = "user 不能为 0" });

    bool claimed = st.TryClaim((int)number, user, out long lockId, out bool fresh);

    if (!claimed)
        return Results.Conflict(new { ok = false, reason = "seat_taken" });   // 不泄露占用者

    if (fresh)   // 幂等命中不重复落库
    {
        var rec = new SeatRecord((int)number, user, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

        if (opt.Persist == PersistMode.Sync)
        {
            sp.GetRequiredService<SeatDatabase>().WriteOne(rec);
        }
        else if (opt.Persist == PersistMode.Batched)
        {
            // 注意：--persist none 时不注册 SeatWriter，这里必须按模式分支，
            // 否则 GetRequiredService 会抛异常导致 /api/lock 返回 500。
            sp.GetRequiredService<SeatWriter>().TryEnqueue(rec);
        }
        // PersistMode.None：只占内存，不落库
    }

    return Results.Ok(new
    {
        ok = true,
        number,
        user,
        reused = !fresh,
        lockId,
        version = st.Version
    });
});

app.MapGet("/api/stats", (SeatStore st, ServerOptions opt, IServiceProvider sp) =>
{
    if (opt.Persist == PersistMode.None)
        return Results.Ok(new { persist = "none", seats = st.Count, version = st.Version });

    var w = sp.GetRequiredService<SeatWriter>();
    return Results.Ok(new
    {
        persist = opt.Persist.ToString().ToLowerInvariant(),
        seats = st.Count,
        version = st.Version,
        flushed = w.Flushed,
        batches = w.Batches,
        dropped = w.Dropped,
        queueDepth = w.QueueDepth,
        avgBatch = w.Batches == 0 ? 0 : Math.Round((double)w.Flushed / w.Batches, 2),
        maxBatch = w.MaxBatch,
        lastFlushMs = w.LastFlushMs,
        batchMs = opt.BatchMs,
        batchSize = opt.BatchSize,
    });
});

// 座位图渲染参数：点径 / 间距按总量分档（上界归入下一档）
static (int Dot, int Gap) PickDotGap(int total) => total switch
{
    < 500 => (4, 4),
    < 5000 => (2, 2),
    < 50000 => (1, 1),
    _ => (1, 0),
};

static (int Cols, int Rows) PickGrid(int total)
{
    int cols = (int)Math.Ceiling(Math.Sqrt(total));
    if (cols <= 0) cols = 1;
    int rows = (int)Math.Ceiling((double)total / cols);
    return (cols, Math.Max(1, rows));
}

app.MapGet("/status", (SeatStore st) =>
{
    int n = st.Count;

    // 服务端合成一次 1-bit 位图并转 base64，直接插入模板；
    // 内联 JS 拿到字符串后解析并绘制 canvas。页面自身不再发起任何请求。
    var buf = new byte[(n + 7) >> 3];
    int free = st.FillFreeBits(0, n, buf);

    (int dot, int gap) = PickDotGap(n);
    (int cols, _) = PickGrid(n);

    string html = StatusPage.SnapshotTemplate
        .Replace("__TOTAL__", n.ToString(CultureInfo.InvariantCulture))
        .Replace("__FREE__", free.ToString(CultureInfo.InvariantCulture))
        .Replace("__USED__", (n - free).ToString(CultureInfo.InvariantCulture))
        .Replace("__COLS__", cols.ToString(CultureInfo.InvariantCulture))
        .Replace("__DOT__", dot.ToString(CultureInfo.InvariantCulture))
        .Replace("__GAP__", gap.ToString(CultureInfo.InvariantCulture))
        .Replace("__BITS__", "\"" + Convert.ToBase64String(buf) + "\"");

    return Results.Content(html, "text/html; charset=utf-8");
});

app.MapGet("/statusDynamic", (SeatStore st, string? hz) =>
{
    int n = st.Count;

    // 用 string 接收而非 double?：非法输入（如 hz=abc）也要能出页面，回退到默认 1 Hz
    double rate = 1.0;
    if (double.TryParse(hz, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed)
        && !double.IsNaN(parsed) && !double.IsInfinity(parsed) && parsed > 0)
    {
        rate = parsed;
    }
    rate = Math.Clamp(rate, 0.1, 20.0);

    (int dot, int gap) = PickDotGap(n);
    (int cols, _) = PickGrid(n);

    // 动态页不内联位图，首屏由 JS 自行拉取 /api/list
    string html = StatusPage.DynamicTemplate
        .Replace("__TOTAL__", n.ToString(CultureInfo.InvariantCulture))
        .Replace("__COLS__", cols.ToString(CultureInfo.InvariantCulture))
        .Replace("__DOT__", dot.ToString(CultureInfo.InvariantCulture))
        .Replace("__GAP__", gap.ToString(CultureInfo.InvariantCulture))
        .Replace("__HZ__", rate.ToString("0.##", CultureInfo.InvariantCulture));

    return Results.Content(html, "text/html; charset=utf-8");
});

app.Run();
