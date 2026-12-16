namespace Faber.Tests;

internal sealed class TestClock : TimeProvider
{
    private long seconds;

    public override long TimestampFrequency => 1;
    public override long GetTimestamp() => Interlocked.Read(ref seconds);
    internal void Advance(int count) => Interlocked.Add(ref seconds, count);
}
