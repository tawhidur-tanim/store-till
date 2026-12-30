using StoreTill.Core;

namespace StoreTill;

public static class Make
{
    // A sale of one item. Tests change anything unusual with "with".
    public static Sale Sale(string store = "0116", int quantity = 1, decimal price = 8m, string barcode = "1", string name = "T-shirt",
        PaymentMethod payment = PaymentMethod.Cash, int till = 1, DateTimeOffset? at = null, DateOnly? day = null)
    {
        var soldAt = at ?? DateTimeOffset.UtcNow;
        return new(Guid.NewGuid(), store, till, day ?? DateOnly.FromDateTime(soldAt.UtcDateTime), soldAt, payment, quantity * price,
            [new SaleLine(barcode, name, quantity, price)]);
    }
}

public class Clock : TimeProvider
{
    private long _timestamp;

    public DateTimeOffset Now { get; set; } = new(2026, 6, 30, 12, 0, 0, TimeSpan.Zero);
    public override DateTimeOffset GetUtcNow() => Now;
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() => _timestamp;

    public void Pass(TimeSpan time)
    {
        Now += time;
        _timestamp += time.Ticks;
    }
}
