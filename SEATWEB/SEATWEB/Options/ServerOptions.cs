using System.Globalization;

namespace SEATWEB.Options;

/// <summary>落库模式。</summary>
public enum PersistMode
{
    /// <summary>双窗口批量写入（默认）。</summary>
    Batched,

    /// <summary>每笔立即单行事务，仅作对照，不适合高 QPS。</summary>
    Sync,

    /// <summary>完全不落库，只跑内存位图，用于性能基准。</summary>
    None,
}

/// <summary>
/// 启动参数。通过 --key value 形式传入，例如：
///   SEATWEB.exe --seats 2700000 --persist batched --batch-ms 50 --batch-size 10000
/// </summary>
public sealed class ServerOptions
{
    /// <summary>座位总数。</summary>
    public int Seats { get; init; } = 2_700_000;

    /// <summary>0..1：启动时随机占用比例。仅占内存，不写库，避免污染恢复基线。</summary>
    public double Fill { get; init; }

    /// <summary>--fill 使用的随机种子，保证可复现。</summary>
    public int Seed { get; init; } = 20261201;

    /// <summary>启动时执行位图自检。</summary>
    public bool Verify { get; init; }

    /// <summary>SQLite 数据库路径。</summary>
    public string DbPath { get; init; } = "seats.db";

    /// <summary>落库模式。</summary>
    public PersistMode Persist { get; init; } = PersistMode.Batched;

    /// <summary>时间窗（毫秒）：首条记录到达后最多等这么久就刷盘。</summary>
    public int BatchMs { get; init; } = 50;

    /// <summary>计数窗：攒够这么多条立即刷盘。</summary>
    public int BatchSize { get; init; } = 10000;

    /// <summary>
    /// /api/list 位图快照的最小重建间隔（毫秒）。
    /// 距上次构建不足该值时直接返回旧快照，避免每请求全量重建位图。
    /// 调大 = 吞吐更高但快照更旧；调小 = 更实时但重建更频繁。
    /// </summary>
    public int SnapshotMs { get; init; } = 50;

    /// <summary>强制清空并重灌座位表。</summary>
    public bool Reseed { get; init; }

    public static ServerOptions Parse(string[] args)
    {
        int seats = 2_700_000;
        int seed = 20261201;
        double fill = 0;
        bool verify = false;
        string dbPath = "seats.db";
        var persist = PersistMode.Batched;
        int batchMs = 50;
        int batchSize = 10000;
        int snapshotMs = 50;
        bool reseed = false;

        for (int i = 0; i < args.Length; i++)
        {
            string? next = i + 1 < args.Length ? args[i + 1] : null;

            switch (args[i])
            {
                case "--seats":
                    if (!int.TryParse(next, NumberStyles.Integer, CultureInfo.InvariantCulture, out seats) || seats <= 0)
                        throw new ArgumentException("--seats 必须是正整数");
                    i++;
                    break;

                case "--fill":
                    if (!double.TryParse(next, NumberStyles.Float, CultureInfo.InvariantCulture, out fill) || fill < 0 || fill > 1)
                        throw new ArgumentException("--fill 必须是 0..1 之间的小数");
                    i++;
                    break;

                case "--seed":
                    if (!int.TryParse(next, NumberStyles.Integer, CultureInfo.InvariantCulture, out seed))
                        throw new ArgumentException("--seed 必须是整数");
                    i++;
                    break;

                case "--verify":
                    verify = true;
                    break;

                case "--db":
                    if (string.IsNullOrWhiteSpace(next))
                        throw new ArgumentException("--db 需要文件路径");
                    dbPath = next!;
                    i++;
                    break;

                case "--persist":
                    persist = next?.ToLowerInvariant() switch
                    {
                        "batched" => PersistMode.Batched,
                        "sync" => PersistMode.Sync,
                        "none" => PersistMode.None,
                        _ => throw new ArgumentException("--persist 只接受 batched / sync / none"),
                    };
                    i++;
                    break;

                case "--batch-ms":
                    if (!int.TryParse(next, NumberStyles.Integer, CultureInfo.InvariantCulture, out batchMs) || batchMs <= 0)
                        throw new ArgumentException("--batch-ms 必须是正整数");
                    i++;
                    break;

                case "--batch-size":
                    if (!int.TryParse(next, NumberStyles.Integer, CultureInfo.InvariantCulture, out batchSize) || batchSize <= 0)
                        throw new ArgumentException("--batch-size 必须是正整数");
                    i++;
                    break;

                case "--snapshot-ms":
                    if (!int.TryParse(next, NumberStyles.Integer, CultureInfo.InvariantCulture, out snapshotMs) || snapshotMs <= 0)
                        throw new ArgumentException("--snapshot-ms 必须是正整数");
                    i++;
                    break;

                case "--reseed":
                    reseed = true;
                    break;
            }
        }

        return new ServerOptions
        {
            Seats = seats,
            Fill = fill,
            Seed = seed,
            Verify = verify,
            DbPath = dbPath,
            Persist = persist,
            BatchMs = batchMs,
            BatchSize = batchSize,
            SnapshotMs = snapshotMs,
            Reseed = reseed,
        };
    }
}
