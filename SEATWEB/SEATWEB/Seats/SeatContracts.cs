namespace SEATWEB.Seats;

/// <summary>
/// POST /api/lock 的请求体。
/// 字段用可空类型：既避免超大数值触发 JsonException，也能区分「字段缺失」与「值为 0」
/// （座位号 0 是合法的）。
/// </summary>
public sealed class LockRequest
{
    public long? Number { get; init; }
    public long? User { get; init; }
}
