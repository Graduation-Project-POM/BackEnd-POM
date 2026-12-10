namespace MIO2.Tests.Infrastructure;

/// <summary>
/// Application clock for tests: real time plus an adjustable offset. Time keeps
/// moving naturally, and a test can jump forwards or backwards.
/// </summary>
public sealed class TestClock : TimeProvider
{
    private TimeSpan _offset = TimeSpan.Zero;

    public override DateTimeOffset GetUtcNow() => System.GetUtcNow() + _offset;

    public DateTime UtcNow => GetUtcNow().UtcDateTime;

    public void Reset() => _offset = TimeSpan.Zero;

    /// <summary>Moves the clock; dispose the result to return to real time.</summary>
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
