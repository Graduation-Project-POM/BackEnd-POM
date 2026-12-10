namespace MIO2.Tests.Infrastructure;

public sealed class TestClock : TimeProvider
{
    private TimeSpan _offset = TimeSpan.Zero;

    public override DateTimeOffset GetUtcNow() => System.GetUtcNow() + _offset;

    public DateTime UtcNow => GetUtcNow().UtcDateTime;

    public void Reset() => _offset = TimeSpan.Zero;

    public IDisposable Travel(TimeSpan by)
    {
        _offset += by;
        return new Restore(this);
    }

    private sealed class Restore(TestClock clock) : IDisposable
    {
        public void Dispose() => clock.Reset();
    }
}
