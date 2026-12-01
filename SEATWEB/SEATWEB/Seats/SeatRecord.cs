namespace SEATWEB.Seats;

/// <summary>
/// 一条待落库的占座记录。
/// 使用 readonly record struct：入队不产生堆分配，500k/s 下这对 GC 很关键。
/// </summary>
public readonly record struct SeatRecord(int Number, long Owner, long OccupyAtMs);
