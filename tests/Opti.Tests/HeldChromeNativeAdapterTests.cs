using Opti.Native;

namespace Opti.Tests;

public sealed class HeldChromeNativeAdapterTests
{
    [Fact]
    public void NativeFactoryRemainsHardOff()
    {
        Assert.False(ProcessMemoryNative.NativeHeldChromeApproved);
    }

    [Theory]
    [InlineData(12, 12, 258u, true, 100L, 0L, 258u, 1)]
    [InlineData(12, 12, 258u, true, 100L, -1L, 258u, 1)]
    [InlineData(12, 12, 0u, true, 100L, 120L, 0u, 2)]
    [InlineData(12, 12, 0u, true, 100L, 0L, 0u, 0)]
    [InlineData(12, 12, 0u, true, 100L, 99L, 0u, 0)]
    [InlineData(12, 12, 258u, true, 100L, 120L, 0u, 0)]
    [InlineData(12, 12, 0xffffffffu, true, 100L, 0L, 0xffffffffu, 0)]
    [InlineData(12, 14, 258u, true, 100L, 0L, 258u, 0)]
    [InlineData(12, 12, 258u, false, 100L, 0L, 258u, 0)]
    [InlineData(12, 12, 258u, true, 0L, 0L, 258u, 0)]
    public void WaitAndBirthBracketNeverInventsExitOrLifetime(int expected, int actual, uint before, bool times,
        long born, long exited, uint after, int expectedState)
    {
        var state = (HeldChromeLifeState)expectedState;
        var result = ProcessMemoryNative.DecodeHeldChromeBoundary(expected, actual, before, times, born, exited, after);
        Assert.Equal(state, result.State);
        Assert.Equal(state == HeldChromeLifeState.Unknown ? (ProcessMemoryLifetime?)null : new(actual, born), result.Lifetime);
    }
}
