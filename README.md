# 抢座系统（SEATWEB）

单场次大规模抢座系统 + 控制台压测器。内存位图作为锁的唯一权威，SQLite 负责持久化，其余数据异步落库。

- **目标场景**：单场次 270 万座位，300 万用户同时开抢，自选座位
- **正确性**：全程零超卖、零错误、退出码 0

---

## 技术亮点

整个系统只回答一个问题：**在高并发抢座下，如何既保证「一个座位只能卖一次」，又不让持久化成为吞吐瓶颈**。
答案是三件事的组合——写入攒批、权威留在内存、读路径只传位图而非数据。

### 1. 时间窗 + 计数窗的双窗口批提交：让 SQLite 写入从「每笔一事务」变成「每批一事务」

SQLite 的写入成本几乎全部来自**事务提交**（`fsync`），而不是 SQL 本身。因此落库不做逐笔提交，而是由单写线程、单连接、预编译语句攒批后一次性提交：

- **计数窗**：攒满 `--batch-size`（默认 10000）条立刻刷盘；
- **时间窗**：首条记录到达后最多等 `--batch-ms`（默认 50）毫秒，窗口内没有新数据则提前刷，避免低频时延迟堆积；
- 整批在一个 `BEGIN IMMEDIATE` 事务里提交，语句跨批复用，不重复解析 SQL。

SQL 本身带乐观条件，天然幂等，重放无害：

```sql
UPDATE seat SET status=2, occupy_at=$t, owner=$o
WHERE number=$n AND status=1;
```

返回 0 行表示这条记录已经落过库，属正常情况而非错误。落库队列的容量等于座位总数——因为没有释放路径，全程成功抢座次数上界就是座位总数，所以队列**可证明不溢出**，DB 落后只体现为延迟，不会丢记录。

> **实测**：单独对 SQLite 写线程施压，该方案的持续吞吐 **超过 10,000 条/秒**。相比逐笔提交，性能差距主要来自「10000 次 `fsync` 变成 1 次」。

### 2. 内存 `long[]` 位图作为唯一权威：冷启动之后，售卖过程零 DB 读取

服务端启动时从 SQLite 把已占座位一次性恢复到内存，此后**整个售卖过程不再读数据库**——所有判定都在内存里完成。

每个座位占一个 `long` 状态字，而不是 1 个 bit：

```csharp
long[] _state;   // [seq:62][state:2]，0 = 空闲
long[] _owner;   // 完整 64 位 user id，0 = 归属尚未发布
long[] _mirror;  // 空闲位图，64 座/long，1 = 空闲
```

「每座一个 `long`」而不是「1 bit/座」，是为了让**单个座位可以被原子读写**：`Interlocked.CompareExchange` 一次完成「检查空闲 + 置为占用」，无锁、无临界区、无跨座位伪共享；`Interlocked.And` 原子清掉镜像位图里的那一位。1 个 bit 装不下 owner 和防 ABA 的 `seq`，所以这层宽度换来的是幂等判定、归属校验和防 ABA 三件事，且全部是单字操作。

配套的两个细节：

- **权威只增不减**：本设计没有释放路径，`_owner[n]` 只写一次、永不改写，因此不存在 ABA；「CAS 成功但 owner 尚未发布」的瞬时窗口用 `SpinWait` 自旋重读闭合。
- **镜像位图纯派生**：`_mirror` 由占座路径增量维护、读取路径只读它，永不反向写回；`--verify` 会逐座交叉核对两套结构，防止悄悄分叉。

这套组合与亮点 1 是互补的：**读路径全在内存（O(1) 原子操作），写路径异步攒批**，所以正确性和并发吞吐不必二选一。

### 3. 位图二进制流式传输：把解析与渲染压力整体推给客户端

`GET /api/list?free=1` 不返回 JSON，也不做 base64，而是把 1-bit 位图作为 **`application/octet-stream` 原始字节流**直出，元数据全部放在响应头里（`X-Seat-Total` / `X-Seat-Free` / `X-Seat-Version` / `X-Seat-Bytes` …）。270 万座固定为 337,500 字节。

这样做的收益有三层：

1. **省带宽**：base64 会让体积膨胀 4/3，还要额外套一层 JSON 转义；二进制直出没有任何编码开销。
2. **省服务端 CPU**：服务端只负责把镜像位图展开成字节和写响应体，不做序列化、不做字符串拼接；配置了 `--snapshot-ms` 快照缓存后，这份字节在时间窗内被所有请求复用。
3. **把解析和渲染成本转移出去**：客户端拿到位图后自行解码、自己挑座、自己画 canvas，服务端不再承担任何「座位图」相关的计算。

需要说明一个测量口径上的限制：**本仓库的压测是服务端与客户端同机部署**，两侧争抢同一台机器的 CPU 和环回带宽。
在这种情况下，亮点 3 的收益只体现在环回带宽上，客户端解析位图的 CPU 开销反而成了压测器的负担（`--ultra-light` 与 `--ultra-light-max` 的差距即来源于此）。

而**落到真实场景时，这一项的表现会更好**：解析和绘制的开销由千万个用户浏览器各自承担，服务端只输出位图字节。也就是说，单机实测数字是这套方案在一个不利条件下的下界，而不是上限。

---

## 目录结构

```
takeAseat/
├─ .gitignore
└─ SEATWEB/
   ├─ SEATWEB.slnx               解决方案（含两个项目）
   ├─ SEATWEB/                   服务端（ASP.NET Core Minimal API）
   │  ├─ Program.cs              启动装配 + 全部 HTTP 端点
   │  ├─ Options/
   │  │  └─ ServerOptions.cs     --seats / --persist / --batch-* / --snapshot-ms 等启动参数
   │  ├─ Seats/
   │  │  ├─ SeatStore.cs         核心：位图 + CAS 占座 + 空座选取
   │  │  ├─ SeatSnapshotCache.cs /api/list?free=1 全量位图快照缓存（按版本 + 时间窗节流）
   │  │  ├─ SeatContracts.cs     POST /api/lock 请求体
   │  │  ├─ SeatRecord.cs        落库记录（readonly record struct）
   │  │  ├─ SeatSeed.cs          --fill 演示数据填充
   │  │  └─ SeatSelfCheck.cs     --verify 位图自检
   │  ├─ Data/
   │  │  ├─ SeatDatabase.cs      SQLite 建库 / 灌数 / 批量更新
   │  │  └─ SeatWriter.cs        双窗口批量落库后台服务
   │  └─ Views/
   │     └─ StatusPage.cs        座位图页面模板（内联字符串，无 .html 文件）
   └─ SEATLOAD/                  控制台压测器
      └─ Program.cs
```

---

## 快速开始

### 1. 构建

```powershell
cd D:\shouldBeDel\takeAseat
dotnet build SEATWEB\SEATWEB.slnx -c Release
```

### 2. 启动服务端

```powershell
cd SEATWEB\SEATWEB
$env:ASPNETCORE_URLS='http://127.0.0.1:5214'
$env:ASPNETCORE_ENVIRONMENT='Production'
dotnet bin\Release\net10.0\SEATWEB.dll --seats 2700000 --reseed --persist batched
```

看到以下日志即可开始压测：

```
seat table seeded: rows=2700000 elapsed=4033ms
restored from db: taken=0 file=seats.db persist=Batched
SeatStore ready: seats=2700000 seeded=0 fill=0 (single-process authority)
Now listening on: http://127.0.0.1:5214
```

### 3. 压测

```powershell
cd SEATWEB\SEATLOAD
dotnet bin\Release\net10.0\SEATLOAD.dll `
  --url http://127.0.0.1:5214 `
  --users 3000000 --concurrency 15000 --think-ms 20 --max-attempts 50 --ultra-light-max
```

> `--concurrency` 超过 ~5000 前请先扩展 Windows 动态端口（见文末「压测注意事项」），否则会出现大量 `SocketException`。

---

## 服务端

### 启动参数

| 参数 | 默认值 | 说明 |
|---|---|---|
| `--seats` | `2700000` | 座位总数 |
| `--db` | `seats.db` | SQLite 文件路径 |
| `--persist` | `batched` | 落库模式：`batched` / `sync` / `none` |
| `--batch-ms` | `50` | 时间窗：首条记录到达后最多等这么久 |
| `--batch-size` | `10000` | 计数窗：攒够这么多条立即刷盘 |
| `--snapshot-ms` | `50` | `/api/list?free=1` 位图快照的最小重建间隔；调大吞吐更高但快照更旧 |
| `--reseed` | `false` | 强制清空并重建座位表 |
| `--fill` | `0` | 启动时随机占用比例（0..1），**仅占内存不入库** |
| `--seed` | `20261201` | `--fill` 的随机种子 |
| `--verify` | `false` | 启动时执行位图自检 |

### 端点

| 方法 | 路径 | 说明 |
|---|---|---|
| `GET` | `/api/list` | 按 `offset`/`limit` 返回 1-bit 空闲位图（JSON + base64），默认全量。270 万座约 **450 KB** |
| `GET` | `/api/list?free=1` | 全量位图的**原始二进制**直出（`application/octet-stream`），270 万座 **337,500 B**，元数据走 `X-Seat-*` 响应头 |
| `GET` | `/api/list?free=1&pick=1` | 只返回一个空座号，响应体为空，座号放在 `X-Seat-Pick` 头。约 **几十字节** |
| `GET` | `/api/list?free=1&fresh=1` | 跳过快照节流，强制重建后返回最新位图（压测收尾/基线核对用） |
| `POST` | `/api/lock` | 抢座 |
| `GET` | `/api/stats` | 落库统计（flushed / batches / queueDepth 等） |
| `GET` | `/status` | 静态座位图快照页（HTML） |
| `GET` | `/statusDynamic?hz=2` | 动态座位图，按 Hz 轮询 `/api/list` |

> `/api/list?free=1` 是压测热路径：不再走 JSON/base64，而是直接输出原始字节，元数据全部放在响应头里。
> 全量位图由 `SeatSnapshotCache` 按「版本号 + `--snapshot-ms` 时间窗」缓存，避免每请求全量重建 —— 这是 270 万座 QPS 塌陷的根因修复。

#### `POST /api/lock`

```http
POST /api/lock
Content-Type: application/json

{ "number": 5, "user": 1000001 }
```

| 情况 | 状态码 | 响应体 |
|---|---|---|
| 首次抢到 | `200` | `{ok:true, number, user, reused:false, lockId, version}` |
| 同一 user 重复提交 | `200` | `{ok:true, ..., reused:true}`，`lockId` 不变 |
| 他人已占 | `409` | `{ok:false, reason:"seat_taken"}`（不泄露占用者） |
| `number` 越界/缺失 | `400` | `number_out_of_range` / `number_required` |
| `user` 为 0/缺失 | `400` | `user_invalid` / `user_required` |

`user` 为**完整 64 位 id**，唯一约束是不能为 `0`（0 保留为"归属尚未发布"）。

#### `GET /api/list?free=1`（二进制位图）

响应体就是原始 1-bit 位图，**无 body 解析、无 base64**，所有元数据在响应头：

| 响应头 | 含义 |
|---|---|
| `X-Seat-Total` | 座位总数 |
| `X-Seat-Free` | 空闲座位数 |
| `X-Seat-Occupied` | 已占座位数 |
| `X-Seat-Version` | 快照对应的变更版本号 |
| `X-Seat-Bytes` | 位图字节数，= `(Total+7)/8` |
| `X-Seat-BitOrder` | 固定 `lsb-first` |
| `X-Seat-FreeBit` | 固定 `1`（1 = 空闲） |

加 `&pick=1` 时响应体为空（`Content-Length: 0`），只多一个 `X-Seat-Pick` 头，值为一个空座号；无空座时为 `-1`。
注意 `pick` 只「找」不「占」，并发下可能返回同一座位，最终仍由 `/api/lock` 的 CAS 裁决 —— 不会超卖。

#### `GET /api/list`（JSON + base64）

```json
{
  "total": 2700000, "offset": 0, "count": 2700000, "bytes": 337500,
  "free": 1890000, "occupied": 810000,
  "bitOrder": "lsb-first", "freeBit": 1, "version": 810000,
  "bits": "……base64……"
}
```

位图编码约定：**1 = 空闲**，LSB-first（第 i 座 → `bytes[i>>3]` 的 `i&7` 位），尾部不足 8 位补 0。
`/status` 与 `/statusDynamic` 也复用这一约定，前端 canvas 用同一套解码逻辑。

---

## 核心设计

### 数据结构：每座一个 `long`

`_state` + `_owner` 共 **43.2 MB**，`_mirror` 再加 **0.34 MB**。设计动机见上文「技术亮点 2」，这里给出完整的字段语义：

```csharp
long[] _state;   // [seq:62][state:2]   0 = 空闲
long[] _owner;   // 完整 64 位 user id   0 = 归属尚未发布
long[] _mirror;  // 空闲位图，64 座/long，1 = 空闲（输出的唯一来源）
```

状态字用 1 bit/座不够，是因为装不下 owner 和防 ABA 的 seq。用「每座一个 long」一次换取：

- **幂等**：同一 owner 重复提交直接返回成功，无需查询
- **归属校验**：`_owner[seat] == user` 即判定，无需额外映射表
- **防 ABA**：`seq` 编进状态字，释放不可能误伤新持有者

### 并发：单字 CAS

```csharp
public bool TryClaim(int number, long owner, out long lockId, out bool fresh)
{
    if ((uint)number >= (uint)_state.Length) return false;   // 一次拦住负数与越界
    if (owner == 0L) throw new ArgumentOutOfRangeException(nameof(owner));

    ref long cell = ref _state[number];

    for (;;)
    {
        long old = Volatile.Read(ref cell);

        if (old != 0L)   // 已占
        {
            long who = Volatile.Read(ref _owner[number]);
            if (who == 0L) { /* SpinWait 闭合发布窗口 */ }
            if (who == owner) { lockId = old >> 2; return true; }   // 幂等命中
            return false;
        }

        long s = Interlocked.Increment(ref _seq) & SeqMask;
        long next = (s << 2) | 1L;

        if (Interlocked.CompareExchange(ref cell, next, old) == old)
        {
            Volatile.Write(ref _owner[number], owner);
            Interlocked.And(ref _mirror[number >> 6], ~(1L << (number & 63)));  // 同步镜像
            Interlocked.Increment(ref _taken);
            Interlocked.Increment(ref _version);
            lockId = s; fresh = true;
            return true;
        }
        // CAS 失败：座位已被他人置为占用，下一轮必走 old != 0 分支
    }
}
```

**CAS 循环最多执行 2 次**：本设计没有释放路径，CAS 失败即意味着座位已非 0，下一轮立即返回。

`_state` 与 `_owner` 是两个数组，CAS 只能原子改一个，因此存在「CAS 成功但 owner 尚未发布」的瞬时窗口——用 `SpinWait` 自旋重读闭合。因为**没有释放路径**，`_owner[n]` 只写一次、永不改写，所以不存在 ABA。

### 镜像位图：只维护一份，但必须原子更新

`_state`/`_owner` 是权威，但在上面逐座合成 1-bit 位图是 O(座位数) 且要反复读 `_state`。
因此额外维护一份 `_mirror`（`long[]`，每字 64 座，1 = 空闲），输出路径只读它：

- 写入侧：CAS 成功后立刻 `Interlocked.And(ref _mirror[n >> 6], ~(1L << (n & 63)))` 清掉这一位。
  **必须原子**：同一 64 位字内的并发占座若用「读-改-写」会丢更新（实测 0.025%），
  且该座位此后不会再被写，属于永久性不一致。
- 读取侧：`FillFreeBits` 把每个 `long` 拆成 8 个 byte，全 0 / 全 1 时直接批量填充，
  270 万座从约 **8 ms** 降到微秒级。
- 一致性：`_mirror` 是 `_state` 的纯派生视图，永不反向写回；`--verify` 会逐座交叉核对两者。

`/api/list`、`/status`、`/statusDynamic` 共用同一份 `FillFreeBits`，因此不存在「两份真相不一致」这类 bug。

### 快照缓存：把 O(座位数) 从热路径里拿掉

即使 `FillFreeBits` 只要微秒级，每个请求都分配 337.5 KB 并遍历一遍仍是无谓开销。
`SeatSnapshotCache` 把结果按「版本号 + `--snapshot-ms` 时间窗」缓存：

- 快照对象不可变，用 `Volatile` 发布引用，读者零锁；
- 重建用 `Monitor.TryEnter` 做单飞，抢不到锁的线程直接拿旧快照返回，绝不阻塞在重建上；
- 冷启动（还没有任何快照）时用阻塞 `lock` 保证一定拿到首份；
- `&fresh=1` 强制跳过节流，供压测收尾/基线核对。

### 空座选取：每线程游标 + 随机跳跃

`--ultra-light` / `--ultra-light-max` 走 `GET /api/list?free=1&pick=1`，服务端调 `SeatStore.PickFree()` 找一个空座（**只找不占**）：

- 游标是 `[ThreadStatic]` 的，每个线程独占一条，无跨核原子操作、无伪共享；
- 命中后游标**随机跳跃**而非 `+1`，跳跃上界与当前空座余量挂钩 —— 空座多时跳得远（快速分散各线程起点），空座少时跳得近（避免扫描退化成 O(n)）；
- 已满时 `taken >= n` 直接 O(1) 返回 `-1`。

因为只找不占，并发下多个线程可能拿到同一个座号，`/api/lock` 返回 409 后重试即可 —— 正确性仍由 CAS 保证，不会超卖。409 率随空座减少而上升，这是设计内的行为。

### 落库链路与 ack 语义

批量提交的窗口参数、幂等 SQL 见上文「技术亮点 1」。这里只补链路时序：

```
CAS 成功 → 立即 200 → 入队 → 后台按窗口批量提交
```

| 触发条件 | 参数 |
|---|---|
| 攒满计数窗 | `--batch-size 10000` |
| 时间窗到期 | `--batch-ms 50` |
| 窗口内无新数据 | 提前刷，降低延迟 |

因为没有支付、且已确认重启丢失可接受，`/api/lock` 在 **CAS 成功时立即返回 200**，不等 commit。

一致性依然自洽：`SeatStore` 内存是运行期权威，SQLite 是持久基线。重启后位图从 DB 重建，未落库的尾部自然消失——两侧都收敛到同一个基线，不会出现「ack 了但 DB 说没有」的矛盾。

### 单进程约束

> `SeatStore` 是**进程内**单例。多进程（IIS 多 worker、多实例部署）会产生 N 份互不知情的权威位图，**直接超卖**。
>
> 权威层必须且只能有一个进程。

启动日志会打印 `(single-process authority)` 作为提醒。

---

## 座位图可视化

| 端点 | 行为 |
|---|---|
| `/status` | 静态快照，位图内联进 HTML，页面不再发起请求 |
| `/statusDynamic?hz=2` | 动态，JS 按 Hz 轮询 `/api/list` 重绘（0.1~20 Hz，非法值回退 1） |

点径/间距按座位总数分档：

| 座位总数 | 点径 | 间距 | 单元格 |
|---|---|---|---|
| n < 500 | 4 px | 4 px | 8 px |
| 500 ≤ n < 5000 | 2 px | 2 px | 4 px |
| 5000 ≤ n < 50000 | 1 px | 1 px | 2 px |
| n ≥ 50000 | 1 px | 0 | 1 px |

绿色 = 空闲，红色 = 使用中。渲染统一走 canvas（2.7M 个 `<div>` 会卡死浏览器），`CELL==1` 时用 `ImageData` 一次写入。

---

## 压测器 SEATLOAD

### 参数

| 参数 | 默认值 | 说明 |
|---|---|---|
| `--url` | `http://127.0.0.1:5214` | 目标地址 |
| `--users` | `10000` | 模拟用户数 |
| `--concurrency` | `500` | 最大并发 |
| `--think-ms` | `100` | 选座前思考时间（制造真实争用） |
| `--max-attempts` | `100` | 单用户最大重试 |
| `--timeout-ms` | `10000` | 单请求超时 |
| `--seed` | `20261201` | 随机种子 |
| `--skip-status` | 关 | 完全跳过首步，只做一次空座查询 |
| `-light` / `--light` | 关 | 把首步 `/status` 换成第二次空座查询 |
| `--ultra-light` | 关 | 首步改为「拉全量位图但读空丢弃」，第二跳用 `&pick=1` |
| `--ultra-light-max` | 关 | 两跳都走 `&pick=1`，全程不拉全量位图 |

启动模式是**逐层继承**的：`--ultra-light-max` ⊃ `--ultra-light` ⊃ `-light`。三个 Light 变体都隐式跳过 `/status`。

### 五种流程

```
默认              GET /status          → GET /api/list?free=1          → sleep → POST /api/lock
-light            GET /api/list?free=1 → GET /api/list?free=1          → sleep → POST /api/lock
--skip-status     —                   → GET /api/list?free=1          → sleep → POST /api/lock
--ultra-light     GET /api/list?free=1 → GET /api/list?free=1&pick=1   → sleep → POST /api/lock
                  （第一个请求读完即丢，服务端仍输出 337.5 KB）
--ultra-light-max GET /api/list?free=1&pick=1 → GET /api/list?free=1&pick=1 → sleep → POST /api/lock
                  （两个请求都只回一个座号，响应体为空）
```

各模式存在的意义，本质是**逐步剥离与抢座无关的流量**：

| 模式 | 每轮请求数 | 每轮下行字节 | 压的是什么 |
|---|---|---|---|
| 默认 | 3 | `/status` 全量 HTML + 337.5 KB 位图 | 最接近"用户真的在看座位图"，但带宽严重失真 |
| `-light` | 3 | 337.5 KB × 2 | 避开给人看的 HTML，仍保留全量位图 |
| `--skip-status` | 2 | 337.5 KB | 单次空座查询，最省请求数 |
| `--ultra-light` | 3 | 337.5 KB | 保持 light 的请求形态，但客户端不分配/不解析位图缓冲 |
| `--ultra-light-max` | 3 | **数十字节** | 只压服务端"挑空座 + CAS 占座"的真实能力 |

`-light` 的意义是避开 450 KB 的 `/status` —— 它是个给人看的可视化页面，压测时纯属浪费带宽。
`--ultra-light` 的意义是让客户端内存开销最低（位图直接进 `Stream.Null`），但服务端仍要合成并发送全量位图。
`--ultra-light-max` 则把最后这部分也去掉：服务端只回一个座号，环回带宽下降两个数量级，因此才能真正压到**服务端自身**的瓶颈。

> 注意：`pick` 只「找」不「占」，并发下多个用户可能拿到同一个座号，`/api/lock` 返回 409 后重试即可，不会超卖。空座越少，409 越高。

### 统计口径

| 指标 | 含义 |
|---|---|
| **QPS** | 全请求（status + list + lock）除以总用时 |
| **TPS** | 成功 `lock` 数除以总用时 |
| **errors** | 真正的故障；**409 不计入**（属正常业务竞争） |
| **oversell check** | 核对「基线占用 + 本次成功数 == 最终占用」，不等即 FAIL |
| **users balanced** | 核对「抢到 + 无座 + 放弃 == 总用户数」 |

QPS、oversell、users balanced 三者全 PASS 才返回退出码 `0`。

> 收尾核对走 `/api/list?free=1&fresh=1`，强制跳过快照节流，保证读到最新位图。

---

## 实测数据

### 2.7 万座 / 3 万用户

| 指标 | 值 |
|---|---|
| QPS | 38,232 |
| TPS | 10,176 |
| 用时 | 2.65 s |
| 409 冲突率 | 19.1% |
| 服务端 CPU | 6.9 / 16 核 |

座位越少，`PickFree` 返回同一座位号的概率越高，冲突率显著上升。

### 270 万座 / 10 万用户（同机，16 核 / 31.8 GB）

两组都直接命中目标规模的一半：座位数用满 270 万，用户 10 万，并发 3000，`--persist batched`。

| 指标 | `--ultra-light` | `--ultra-light-max` |
|---|---|---|
| 用时 | 11.254 s | **4.901 s** |
| QPS（全请求） | 26,682 | **61,302** |
| TPS（lock 成功） | 8,886 | **20,402** |
| 409 冲突 | 92（0.09%） | 157（0.16%） |
| errors | 0 | 0 |
| 超卖核对 | PASS | PASS |
| 退出码 | 0 | 0 |

两次最终都是 `occupied=100000 / free=2600000`，落库 `flushed=100000`、`dropped=0`、`queueDepth=0`，服务端日志无任何 error。
不带 `--reseed` 重启后 `restored from db: taken=100000`，持久化链路完整可恢复。

**单轮请求数的差异解释了全部差距**：`--ultra-light` 每轮仍要拉 337.5 KB 全量位图（10 万用户合计约 34 GB 环回流量），
瓶颈在客户端带宽；`--ultra-light-max` 每轮下行只有几个响应头，瓶颈才真正落到服务端挑座与 CAS 上，因此 QPS 提升 2.3 倍、TPS 提升 2.3 倍。

---

## 已知限制

压测吞吐受限于**环回带宽**和 **Windows 动态端口数量**。

- 默认动态端口只有 16384 个（`49152..65535`）。并发不超过 ~5000 时连接池复用通常够用；
  若要压到更高并发，需扩端口并重启：
  ```powershell
  netsh int ipv4 set dynamicport tcp start=10000 num=55535
  ```
- 服务端与压测器**同机运行**时，二者抢 CPU 和环回带宽，实测数字会低于分机部署。

---

## 开发说明

### 位图自检

```powershell
dotnet bin\Release\net10.0\SEATWEB.dll --seats 1000 --fill 0.3 --verify
```

会全量合成位图后逐座反查，验证位序、填充位、统计值三者一致：

```
[verify] OK  seats=1000 free=700 occupied=300 bytes=125
```

这个自检在开发期抓到过 `FillFreeBits` 的严重 bug（误用「64 座共享一个 long」的假设），建议保留。

### 数据库

```sql
CREATE TABLE seat (
  id        INTEGER PRIMARY KEY,   -- = number + 1
  number    INTEGER NOT NULL UNIQUE,   -- 0 基，与 /api/lock 对齐
  status    INTEGER NOT NULL DEFAULT 1, -- 1=可抢 2=已占
  occupy_at INTEGER,                   -- unix ms
  owner     INTEGER                    -- user id
);
```

PRAGMA：`WAL` + `synchronous=FULL` + `cache_size=256MB` + `mmap_size=1GB` + `wal_autocheckpoint=10000`。

灌数走快速路径（`journal_mode=OFF`、`synchronous=OFF`、单事务预编译 INSERT），270 万行约 **4 秒**。

### 强制重建座位表

```powershell
Remove-Item 'seats.db*'
dotnet bin\Release\net10.0\SEATWEB.dll --seats 27000 --reseed
```

### 环境要求

- .NET SDK **10.0**
- Windows（实测环境：i5-14400F，10 核 / 16 线程，31.8 GB 内存）
- `Microsoft.Data.Sqlite` 10.0.15（自带 `e_sqlite3` 原生库，无需系统 SQLite）

### 压测注意事项

Windows 默认临时端口只有 16384 个，高并发前建议扩展（**需管理员权限 + 重启**）：

```powershell
netsh int ipv4 set dynamicport tcp start=10000 num=55535
reg add HKLM\SYSTEM\CurrentControlSet\Services\Tcpip\Parameters /v TcpTimedWaitDelay /t REG_DWORD /d 30 /f
```

清理残留的**服务端**进程（不要直接 `Stop-Process dotnet`，那会连带杀掉 IDE / MSBuild 的节点复用进程）：

```powershell
Get-CimInstance Win32_Process -Filter "Name='dotnet.exe'" |
  Where-Object { $_.CommandLine -like '*SEATWEB.dll*' } |
  ForEach-Object { Stop-Process -Id $_.ProcessId -Force }
```
