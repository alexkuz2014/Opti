using Opti.Native;

namespace Opti.Tests;

public sealed class ProcessResourceObservationLeaseTests
{
    [Fact]
    public void SeparateReadRoutesCannotOverlapAndOldDisposeCannotReleaseNewWorker()
    {
        var gate=new ProcessResourceObservationLease();
        var first=Assert.IsAssignableFrom<IDisposable>(gate.TryAcquire());
        Assert.Null(gate.TryAcquire());
        first.Dispose();
        var second=Assert.IsAssignableFrom<IDisposable>(gate.TryAcquire());
        first.Dispose();
        Assert.Null(gate.TryAcquire());
        second.Dispose();
        using var third=Assert.IsAssignableFrom<IDisposable>(gate.TryAcquire());
    }
}
