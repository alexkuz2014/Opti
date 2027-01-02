using Opti.Native;

namespace Opti.Tests;

public sealed class ObsKnownProcessGuardTests
{
    private sealed class ProcessHandle(bool fail = false) : IDisposable
    {
        public int Disposals { get; private set; }
        public void Dispose()
        {
            Disposals++;
            if (fail) throw new InvalidOperationException("Synthetic disposal failure");
        }
    }

    [Fact]
    public void NoKnownNameObservedRequiresBothSuccessfulEmptyQueries()
    {
        var queried = new List<string>();
        var status = ObsKnownProcessGuard.Probe(name => { queried.Add(name); return []; });
        Assert.Equal(new[] { "obs64", "obs32" }, queried);
        Assert.Equal(ObsKnownProcessGuard.Presence.NoKnownNameObserved, status);
    }

    [Theory]
    [InlineData("obs64")]
    [InlineData("obs32")]
    public void KnownNameMatchesDisposeEveryHandleAndVeto(string selected)
    {
        var a = new ProcessHandle(); var b = new ProcessHandle();
        var status = ObsKnownProcessGuard.Probe(name => name == selected ? [a, b] : []);
        Assert.Equal(ObsKnownProcessGuard.Presence.KnownNameObserved, status);
        Assert.Equal(1, a.Disposals);
        Assert.Equal(1, b.Disposals);
    }

    [Theory]
    [InlineData("obs64")]
    [InlineData("obs32")]
    public void UnknownWhenEitherEnumerationFails(string failed)
    {
        var result = ObsKnownProcessGuard.Probe(name =>
            name == failed ? throw new InvalidOperationException("Synthetic enumeration failure") : []);
        Assert.Equal(ObsKnownProcessGuard.Presence.Unknown, result);
    }

    [Fact]
    public void UnknownOnDisposalFailureButStillDisposesRemainingHandles()
    {
        var a = new ProcessHandle(fail: true); var b = new ProcessHandle();
        var status = ObsKnownProcessGuard.Probe(_ => [a, b]);
        Assert.Equal(ObsKnownProcessGuard.Presence.Unknown, status);
        Assert.Equal(1, a.Disposals);
        Assert.Equal(1, b.Disposals);
    }
}
