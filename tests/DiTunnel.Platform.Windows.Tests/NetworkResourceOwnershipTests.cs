namespace DiTunnel.Platform.Windows.Tests;

public sealed class NetworkResourceOwnershipTests
{
    [Fact]
    public void ExitedBrokerThenDeclinedElevationLeavesNoDisposedBrokerForRetry()
    {
        var old = new FakeResource();
        FakeResource? broker = old;
        NetworkResourceOwnership.Release(ref broker);
        Assert.Throws<OperationCanceledException>(() => broker = DeclinedElevation());
        Assert.Null(broker);
        Assert.Equal(1, old.DisposeCount);

        var next = new FakeResource();
        broker = next;
        NetworkResourceOwnership.Release(ref broker);
        Assert.Null(broker);
        Assert.Equal(1, next.DisposeCount);
    }

    [Fact]
    public void ObsoleteReaderOrWriterCannotDisposeReplacementPipeOrDisposeTwice()
    {
        var old = new FakeResource();
        FakeResource? pipe = old;
        NetworkResourceOwnership.Release(ref pipe, old);
        var next = new FakeResource();
        pipe = next;
        NetworkResourceOwnership.Release(ref pipe, old);
        Assert.Same(next, pipe);
        Assert.Equal(1, old.DisposeCount);
        Assert.Equal(0, next.DisposeCount);
        NetworkResourceOwnership.Release(ref pipe);
        NetworkResourceOwnership.Release(ref pipe, next);
        Assert.Equal(1, next.DisposeCount);
    }

    private static FakeResource DeclinedElevation() => throw new OperationCanceledException();

    private sealed class FakeResource : IDisposable
    {
        public int DisposeCount { get; private set; }
        public void Dispose() => DisposeCount++;
    }
}
