# 抢座系统（SEATWEB）

单场次大规模抢座系统 + 控制台压测器。内存位图作为锁的唯一权威，SQLite 负责持久化，其余数据异步落库。

- **目标场景**：单场次 270 万座位，300 万用户同时开抢，自选座位
- **正确性**：全程零超卖、零错误、退出码 0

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
   │  │  └─ ServerOptions.cs     --seats / --persist / --batch-* 等启动参数
   │  ├─ Seats/
   │  │  ├─ SeatStore.cs         核心：位图 + CAS 占座 + 空座选取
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
  --users 3000000 --concurrency 15000 --think-ms 20 --max-attempts 50 -light
```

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
| `--reseed` | `false` | 强制清空并重建座位表 |
| `--fill` | `0` | 启动时随机占用比例（0..1），**仅占内存不入库** |
| `--seed` | `20261201` | `--fill` 的随机种子 |
| `--verify` | `false` | 启动时执行位图自检 |

### 端点

| 方法 | 路径 | 说明 |
|---|---|---|
| `GET` | `/api/list` | 全量 1-bit 空闲位图（base64）。270 万座约 **450 KB** |
| `GET` | `/api/list?free=1` | 只返回一个空座号，约 **66 B** |
| `POST` | `/api/lock` | 抢座 |
| `GET` | `/api/stats` | 落库统计（flushed / batches / queueDepth 等） |
| `GET` | `/status` | 静态座位图快照页（HTML） |
| `GET` | `/statusDynamic?hz=2` | 动态座位图，按 Hz 轮询 `/api/list` |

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

#### `GET /api/list?free=1`

```json
{ "number": 1234567, "free": 2698998, "occupied": 1002, "total": 2700000, "version": 1002 }
```

无空座时 `number` 为 `-1`。

#### `GET /api/list`（全量）

```json
{
  "total": 2700000, "offset": 0, "count": 2700000, "bytes": 337500,
  "free": 1890000, "occupied": 810000,
  "bitOrder": "lsb-first", "freeBit": 1, "version": 810000,
  "bits": "……base64……"
}
```

位图编码约定：**1 = 空闲**，LSB-first（第 i 座 → `bytes[i>>3]` 的 `i&7` 位），尾部不足 8 位补 0。

---

## 核心设计

### 数据结构：每座一个 `long`

```csharp
long[] _state;   // [seq:62][state:2]   0 = 空闲
long[] _owner;   // 完整 64 位 user id   0 = 归属尚未发布
```

270 万座共 **43.2 MB**。

之所以不用「1 bit/座」，是因为 1 个 bit 装不下 owner 和防 ABA 的 seq。用「每座一个 long」一次换取：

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

### 不维护第二份位图

`/api/list` 的 1-bit 位图每次请求**现场合成**，`/status` 与 `/statusDynamic` 也共用同一份 `FillFreeBits`。没有镜像位图，也就没有「两份真相不一致」这类 bug。

### 落库：双窗口批量写入

```
CAS 成功 → 立即 200 → 入队 → 后台按窗口批量提交
```

| 触发条件 | 参数 |
|---|---|
| 攒满计数窗 | `--batch-size 10000` |
| 时间窗到期 | `--batch-ms 50` |
| 窗口内无新数据 | 提前刷，降低延迟 |

**队列容量 = 座位总数**。因为没有释放路径，全程成功抢座次数上界就是座位总数，队列可证明不溢出；DB 落后只体现为延迟，不丢记录。

SQL 带乐观条件，天然幂等：

```sql
UPDATE seat SET status=2, occupy_at=$t, owner=$o
WHERE number=$n AND status=1;
```

返回 0 行表示已落过库（重放或重复），不是错误。

### ack 语义

因为没有支付、且已确认重启丢失可接受，`/api/lock` 在 **CAS 成功时立即返回 200**，不等 commit。

一致性依然自洽：重启后位图从 DB 重建，未落库的尾部自然消失——两侧都以 DB 为持久基线，不会出现「ack 了但 DB 说没有」的矛盾。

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
| `-light` / `--light` | 关 | 把首步 `/status` 换成第二次空座查询 |
| `--skip-status` | 关 | 完全跳过首步 |

### 三种流程

```
默认         GET /status          → GET /api/list?free=1 → sleep → POST /api/lock
-light       GET /api/list?free=1 → GET /api/list?free=1 → sleep → POST /api/lock
--skip-status                     → GET /api/list?free=1 → sleep → POST /api/lock
```

`-light` 的意义是避开 450 KB 的 `/status`——它是个给人看的可视化页面，压测时纯属浪费带宽。

### 统计口径

| 指标 | 含义 |
|---|---|
| **QPS** | 全请求（status + list + lock）除以总用时 |
| **TPS** | 成功 `lock` 数除以总用时 |
| **errors** | 真正的故障；**409 不计入**（属正常业务竞争） |
| **oversell check** | 核对「基线占用 + 本次成功数 == 最终占用」，不等即 FAIL |
| **users balanced** | 核对「抢到 + 无座 + 放弃 == 总用户数」 |

只有三者全 PASS 才返回退出码 `0`。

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

---

## 已知限制

压测吞吐受限于**环回带宽**和 **Windows 动态端口数量**。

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

清理残留进程：

```powershell
Get-Process dotnet -ErrorAction SilentlyContinue | Stop-Process -Force
```
