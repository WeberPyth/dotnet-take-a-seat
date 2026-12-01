namespace SEATWEB.Seats;

/// <summary>
/// 启动自检：合成位图后再逐座反查，验证位序、填充位与统计值三者一致。
/// 用 --verify 启用。全量 270 万座的检查约几十毫秒。
/// </summary>
public static class SeatSelfCheck
{
    public static void Run(SeatStore store)
    {
        int n = store.Count;
        var buf = new byte[(n + 7) >> 3];

        int free = store.FillFreeBits(0, n, buf);

        // 1) 逐座反查位图，统计空闲数
        int expectFree = 0;
        for (int i = 0; i < n; i++)
        {
            if (((buf[i >> 3] >> (i & 7)) & 1) == 1) expectFree++;
        }

        if (expectFree != free)
            throw new InvalidOperationException($"自检失败：位图空闲数 {expectFree} != 统计值 {free}");

        // 2) 尾部填充位必须为 0
        for (int b = n; b < buf.Length * 8; b++)
        {
            if (((buf[b >> 3] >> (b & 7)) & 1) != 0)
                throw new InvalidOperationException($"自检失败：填充位 {b} 非 0");
        }

        // 3) 交叉验证：位图判定与状态字直接判定必须一致
        for (int i = 0; i < n; i++)
        {
            bool freeByBitmap = ((buf[i >> 3] >> (i & 7)) & 1) == 1;
            bool freeByProbe = store.ProbeIsFree(i);
            if (freeByBitmap != freeByProbe)
                throw new InvalidOperationException($"自检失败：座位 {i} 位图={freeByBitmap} 状态字={freeByProbe}");
        }

        Console.WriteLine($"[verify] OK  seats={n} free={free} occupied={n - free} bytes={buf.Length}");
    }
}
