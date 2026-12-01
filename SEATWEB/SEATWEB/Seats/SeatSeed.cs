namespace SEATWEB.Seats;

/// <summary>
/// 演示 / 校验用的数据填充器：按比例随机占座，让 /api/list 返回非全空闲的位图。
/// 正式业务中座位的占用来自用户抢座，这个类只在 --fill 时使用。
/// </summary>
public static class SeatSeed
{
    /// <summary>
    /// 随机占用 ratio 比例的座位，结果由 seed 决定（可复现）。
    ///
    /// 实现用部分 Fisher-Yates 洗牌，而不是"随机挑座位直到凑满"的拒绝采样：
    /// 后者在 ratio 接近 1.0 时会退化成 coupon collector（期望尝试 n·ln n 次），
    /// 270 万座且 fill=1.0 时要跑上千万次；洗牌则是严格的 O(n)，且占用集合互不重复。
    /// </summary>
    /// <returns>实际占用的座位数。</returns>
    public static int Fill(SeatStore store, double ratio, int seed)
    {
        if (ratio <= 0) return 0;

        int n = store.Count;
        int target = Math.Min(n, (int)Math.Round(n * ratio));
        if (target <= 0) return 0;

        var order = new int[n];
        for (int i = 0; i < n; i++) order[i] = i;

        var rng = new Random(seed);
        int placed = 0;

        for (int i = 0; i < target; i++)
        {
            // 只在剩余区间内交换，命中率恒为 1，不会重复
            int j = i + rng.Next(n - i);
            (order[i], order[j]) = (order[j], order[i]);

            if (store.TryClaim(order[i], rng.Next(1, 1_000_000), out _)) placed++;
        }

        return placed;
    }
}
