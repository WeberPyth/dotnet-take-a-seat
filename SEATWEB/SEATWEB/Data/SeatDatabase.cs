using System.Diagnostics;
using Microsoft.Data.Sqlite;
using SEATWEB.Options;

namespace SEATWEB.Data;

/// <summary>
/// SQLite 持久化层。全部方法都必须在同一个线程上调用（写连接单线程专用）。
///
/// 表结构：
///   seat(id, number UNIQUE, status, occupy_at, owner)
///   status: 1 = 可抢, 2 = 已占
///
/// number 采用 0 基，与 /api/lock 的座号完全对齐；id = number + 1。
/// </summary>
public sealed class SeatDatabase : IDisposable
{
    private const int StatusFree = 1;
    private const int StatusTaken = 2;

    private readonly SqliteConnection _conn;
    private readonly SqliteCommand _updateCmd;

    public SeatDatabase(string dbPath)
    {
        _conn = new SqliteConnection($"Data Source={dbPath};Pooling=True");
        _conn.Open();

        Exec(@"
PRAGMA journal_mode=WAL;
PRAGMA synchronous=FULL;
PRAGMA busy_timeout=5000;
PRAGMA temp_store=MEMORY;
");
        // 单独设置，便于后续调整
        Exec("PRAGMA cache_size=-262144;");     // 256 MB
        Exec("PRAGMA mmap_size=1073741824;");   // 1 GB
        Exec("PRAGMA wal_autocheckpoint=10000;");

        Exec(@"
CREATE TABLE IF NOT EXISTS seat (
  id        INTEGER PRIMARY KEY,
  number    INTEGER NOT NULL UNIQUE,
  status    INTEGER NOT NULL DEFAULT 1,
  occupy_at INTEGER,
  owner     INTEGER
);");
        Exec("CREATE INDEX IF NOT EXISTS ix_seat_status ON seat(status);");

        // 预编译：跨批次复用，避免每次解析 SQL
        _updateCmd = _conn.CreateCommand();
        _updateCmd.CommandText = @"
UPDATE seat SET status=2, occupy_at=$t, owner=$o
WHERE number=$n AND status=1;";
        _updateCmd.Parameters.Add("$n", SqliteType.Integer);
        _updateCmd.Parameters.Add("$o", SqliteType.Integer);
        _updateCmd.Parameters.Add("$t", SqliteType.Integer);
        _updateCmd.Prepare();
    }

    /// <summary>已占座位数。</summary>
    public long CountTaken()
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM seat WHERE status=2";
        return (long)(cmd.ExecuteScalar() ?? 0L);
    }

    /// <summary>表内总行数。</summary>
    public long CountAll()
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM seat";
        return (long)(cmd.ExecuteScalar() ?? 0L);
    }

    /// <summary>
    /// 确保 seat 表有 seats 行且编号为 0..seats-1。
    /// reseed=true 时无条件清空重建。
    /// </summary>
    /// <returns>是否执行了灌数。</returns>
    public bool EnsureSeeded(int seats, bool reseed, out long elapsedMs)
    {
        elapsedMs = 0;

        long existing = CountAll();
        if (!reseed && existing == seats) return false;

        var sw = Stopwatch.StartNew();

        // 灌数走快速路径：关 WAL、关 fsync。2.7M 行可从数十秒降到数秒。
        // 抖动只影响首次建库，完成后立即恢复耐久设置。
        Exec("PRAGMA journal_mode=OFF;");
        Exec("PRAGMA synchronous=OFF;");

        using (var tx = _conn.BeginTransaction())
        {
            Exec("DELETE FROM seat;", tx);

            using var ins = _conn.CreateCommand();
            ins.Transaction = tx;
            ins.CommandText = "INSERT INTO seat(id, number, status) VALUES($id, $n, 1);";
            ins.Parameters.Add("$id", SqliteType.Integer);
            ins.Parameters.Add("$n", SqliteType.Integer);
            ins.Prepare();

            for (int i = 0; i < seats; i++)
            {
                ins.Parameters["$id"].Value = (long)i + 1;
                ins.Parameters["$n"].Value = (long)i;
                ins.ExecuteNonQuery();
            }

            tx.Commit();
        }

        // 恢复耐久设置
        Exec("PRAGMA journal_mode=WAL;");
        Exec("PRAGMA synchronous=FULL;");

        sw.Stop();
        elapsedMs = sw.ElapsedMilliseconds;
        return true;
    }

    /// <summary>
    /// 读取所有已占座位，用于冷启动重建内存位图。
    /// 返回 (number, owner, occupy_at) 列表。
    /// </summary>
    public List<(int Number, long Owner, long OccupyAtMs)> LoadTaken()
    {
        var list = new List<(int, long, long)>();
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT number, COALESCE(owner,0), COALESCE(occupy_at,0) FROM seat WHERE status=2 ORDER BY number";
        using var r = cmd.ExecuteReader();
        while (r.Read())
            list.Add(((int)r.GetInt64(0), r.GetInt64(1), r.GetInt64(2)));
        return list;
    }

    /// <summary>
    /// 批量提交一个事务。返回实际更新行数与提交耗时。
    /// updated &lt; batch.Count 表示其中有已落过库的行（重放/重复），属正常情况。
    /// </summary>
    public (int Updated, long ElapsedMs) FlushBatch(List<Seats.SeatRecord> batch)
    {
        if (batch.Count == 0) return (0, 0);

        var sw = Stopwatch.StartNew();
        int updated = 0;

        using (var tx = _conn.BeginTransaction(deferred: false))   // BEGIN IMMEDIATE
        {
            _updateCmd.Transaction = tx;
            foreach (var rec in batch)
            {
                _updateCmd.Parameters["$n"].Value = (long)rec.Number;
                _updateCmd.Parameters["$o"].Value = rec.Owner;
                _updateCmd.Parameters["$t"].Value = rec.OccupyAtMs;
                updated += _updateCmd.ExecuteNonQuery();
            }
            tx.Commit();
        }

        sw.Stop();
        return (updated, sw.ElapsedMilliseconds);
    }

    /// <summary>单行同步提交（--persist sync 用）。</summary>
    public void WriteOne(Seats.SeatRecord rec) => FlushBatch([rec]);

    /// <summary>清空所有占用状态（配合 /api/reset 使用）。</summary>
    public void ClearAll()
    {
        using var tx = _conn.BeginTransaction(deferred: false);
        Exec("UPDATE seat SET status=1, occupy_at=NULL, owner=NULL;", tx);
        tx.Commit();
    }

    private void Exec(string sql, SqliteTransaction? tx = null)
    {
        using var cmd = _conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    public void Dispose()
    {
        _updateCmd.Dispose();
        _conn.Dispose();
    }
}
