using System.Runtime.InteropServices;
using Opti.AntiStutterCapture.Experimental;

namespace Opti.AntiStutterCapture.Experimental.Tests;

public sealed class DxgiProviderPlanTests
{
    private static SessionIdentity Owned => new(5, CaptureLifecycle.SessionName, new Guid("11111111-2222-3333-4444-555555555555"));
    private static TargetInstance FixtureTarget => new(2017, 42);

    [Fact]
    public void FilterPacketContainsExactlyOnePidAndPresentStartIdWithoutAnyNativeCall()
    {
        // This verifies the managed x64 packet only, not the native Windows ABI or actual provider.
        if (!Environment.Is64BitProcess || !BitConverter.IsLittleEndian)
        {
            Assert.Throws<ArgumentException>(() => new DxgiProviderFilters(Owned, FixtureTarget));
            return;
        }
        Assert.Equal(16, Marshal.SizeOf<DxgiProviderFilters.FilterDescriptor>());
        Assert.Equal(48, Marshal.SizeOf<DxgiProviderFilters.EnableParameters>());
        Assert.Equal(32, Marshal.OffsetOf<DxgiProviderFilters.EnableParameters>(nameof(DxgiProviderFilters.EnableParameters.EnableFilterDesc)).ToInt32());
        Assert.Equal(40, Marshal.OffsetOf<DxgiProviderFilters.EnableParameters>(nameof(DxgiProviderFilters.EnableParameters.FilterDescCount)).ToInt32());
        using var packet = new DxgiProviderFilters(Owned, FixtureTarget);
        var parameter = Marshal.PtrToStructure<DxgiProviderFilters.EnableParameters>(packet.Parameters);
        Assert.Equal(2u, parameter.Version);
        Assert.Equal(0u, parameter.EnableProperty); // no stacks, SID, process key or provider group
        Assert.Equal(0u, parameter.ControlFlags);
        Assert.Equal(Owned.Id, parameter.SourceId);
        Assert.Equal(2u, parameter.FilterDescCount);
        var pid = Marshal.PtrToStructure<DxgiProviderFilters.FilterDescriptor>(parameter.EnableFilterDesc);
        var id = Marshal.PtrToStructure<DxgiProviderFilters.FilterDescriptor>(parameter.EnableFilterDesc + 16);
        Assert.Equal(0x80000004u, pid.Type);
        Assert.Equal(4u, pid.Size);
        Assert.Equal(FixtureTarget.Pid, Marshal.ReadInt32((nint)pid.Ptr));
        Assert.Equal(0x80000200u, id.Type);
        Assert.Equal(6u, id.Size);
        var bytes = new byte[6]; Marshal.Copy((nint)id.Ptr, bytes, 0, bytes.Length);
        Assert.Equal(new byte[] { 1, 0, 1, 0, 42, 0 }, bytes);
        Assert.Equal(new Guid("CA11C036-0102-4A2D-A6AD-F03CFED5D3C9"), DxgiProviderFilters.Provider);
        Assert.Equal(2000u, DxgiProviderFilters.CallbackTimeoutMs);
        packet.Dispose();
        Assert.Equal((nint)0, packet.Parameters);
    }

    [Fact]
    public void NoActualNativeReaderOrControllerCanBeConstructedForTheFixture()
    {
        Assert.Null(ValidatedNativeReader.TryCreateValidated(Owned, FixtureTarget));
        Assert.Null(NativeOwnedEtwControl.TryCreateValidated());
        Assert.False(NativeOwnedEtwControl.IsAvailable);
    }

    [Theory]
    [InlineData(0, 42)]
    [InlineData(2017, 0)]
    [InlineData(-1, 42)]
    public void MissingTargetLifetimeOrPidCannotCreateEvenTheFilterPacket(int pid, long creation)
    {
        Assert.Throws<ArgumentException>(() => new DxgiProviderFilters(Owned, new(pid, creation)));
    }

    [Fact]
    public void UnknownLeaseCannotCreateTheFilterPacketAndAttemptAcknowledgementIsNotCapture()
    {
        Assert.Throws<ArgumentException>(() => new DxgiProviderFilters(Owned with { Handle = 0 }, FixtureTarget));
        Assert.Throws<ArgumentException>(() => new DxgiProviderFilters(Owned with { Id = Guid.Empty }, FixtureTarget));
        var attempted = new ProviderEnableReceipt(ProviderEnableState.Unconfirmed, true);
        Assert.True(attempted.MayHaveConfiguredProvider);
        Assert.False(attempted.IsNativeCapture);
        Assert.False(new ProviderEnableReceipt(ProviderEnableState.Unavailable, false).MayHaveConfiguredProvider);
    }
}
