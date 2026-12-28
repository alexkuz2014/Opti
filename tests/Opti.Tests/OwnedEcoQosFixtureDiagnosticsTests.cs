using System.Runtime.InteropServices;
using Opti.Workflow.Adaptive.EcoQos;
using Stage = Opti.Tests.OwnedEcoQosDiagStage;
using Check = Opti.Tests.OwnedEcoQosDiagCheck;
using Kind = Opti.Tests.OwnedEcoQosDiagKind;
using Counter = Opti.Tests.OwnedEcoQosDiagCounter;
using Fact = Opti.Tests.OwnedEcoQosDiagFact;

namespace Opti.Tests;

public sealed class OwnedEcoQosFixtureDiagnosticsTests
{
    [Fact]
    public void SeparateDefaultSinksDoNotInventFaultsCountsFactsOrNativeEvidence()
    {
        var journal = new OwnedEcoQosFixtureDiagnostics();
        var child = new OwnedEcoQosFixtureDiagnostics();
        Assert.Equal("none", journal.FirstFailureToken);
        Assert.Equal("none", journal.CleanupFailureToken);
        Assert.Equal("0,0,u,u,u,u,u,0,0,0,0,u,u,0,0,0,0,u,u,u,u,u", journal.ProgressToken);
        journal.Fail(Stage.Journal, Check.RelativeCreate, Kind.NtStatus, 0xC0000022);
        Assert.Equal("Journal.RelativeCreate.NtStatus.c0000022.u.u", journal.FirstFailureToken);
        Assert.Equal("none", child.FirstFailureToken);
        Assert.Equal("none", child.CleanupFailureToken);
        Assert.False(EcoQosTrialAvailability.ProductAvailable);
    }

    [Fact]
    public void ActualFirstFaultIsStickyAndCleanupHasSeparateFaultFactsAndTuple()
    {
        var d = new OwnedEcoQosFixtureDiagnostics();
        d.Fact(Fact.AclOwner, false);
        d.Fact(Fact.AclPresent, true);
        d.AclAceCount(2);
        d.Power(EcoQosPowerTuple.Applied);
        Assert.False(d.Fail(Stage.Acl, Check.AclOwner));
        Assert.False(d.Fail(Stage.Directory, Check.DirectoryIo, Kind.NtStatus, 0, 0, 0));
        using (d.CleanupScope())
        {
            d.Fact(Fact.AclOwner, true);
            d.AclAceCount(3);
            d.Power(EcoQosPowerTuple.Original);
            d.Count(Counter.NativeRetire);
            using (d.CleanupScope()) d.Fail(Stage.Cleanup, Check.Terminate, Kind.Win32, 5);
            d.Fail(Stage.Cleanup, Check.ExitWait, Kind.Wait, 258);
        }
        d.Fail(Stage.Image, Check.ImageDigest);
        Assert.Equal("Acl.AclOwner.Check.u.u.u", d.FirstFailureToken);
        Assert.Equal("Cleanup.Terminate.Win32.00000005.u.u", d.CleanupFailureToken);
        var tokens = d.ProgressToken.Split(',');
        Assert.Equal(22, tokens.Length);
        Assert.Equal("0", tokens[2]); Assert.Equal("1", tokens[3]); Assert.Equal("2", tokens[5]);
        Assert.Equal("1", tokens[16]);
        Assert.Equal("00000001-00000001-00000001", tokens[21]);
    }

    [Fact]
    public void CleanupOnlyDoesNotManufacturePrimaryFailure()
    {
        var d = new OwnedEcoQosFixtureDiagnostics();
        using (d.CleanupScope()) d.Fail(Stage.Cleanup, Check.ExitCode);
        Assert.Equal("none", d.FirstFailureToken);
        Assert.Equal("Cleanup.ExitCode.Check.u.u.u", d.CleanupFailureToken);
        d.Fail(Stage.Child, Check.ChildLifetime);
        Assert.Equal("Child.ChildLifetime.Check.u.u.u", d.FirstFailureToken);
    }

    [Fact]
    public void ExactNtStatusAndSuccessIoFieldsRemainSeparateAndBounded()
    {
        var failed = new OwnedEcoQosFixtureDiagnostics();
        failed.Fail(Stage.Directory, Check.DirectoryQuery, Kind.NtStatus, 0xC000000D);
        Assert.Equal("Directory.DirectoryQuery.NtStatus.c000000d.u.u", failed.FirstFailureToken);
        var empty = new OwnedEcoQosFixtureDiagnostics();
        empty.Fail(Stage.Directory, Check.DirectoryIo, Kind.NtStatus, 0, 0, 0);
        Assert.Equal("Directory.DirectoryIo.NtStatus.00000000.00000000.0", empty.FirstFailureToken);
        var over = new OwnedEcoQosFixtureDiagnostics();
        over.Fail(Stage.Directory, Check.DirectoryExtent, Kind.NtStatus, 0, 0, ulong.MaxValue);
        Assert.Equal("Directory.DirectoryExtent.NtStatus.00000000.00000000.over", over.FirstFailureToken);
        var end = new OwnedEcoQosFixtureDiagnostics();
        end.Fail(Stage.Directory, Check.DirectoryAbi, Kind.NtStatus, 0x80000006);
        Assert.Equal("Directory.DirectoryAbi.NtStatus.80000006.u.u", end.FirstFailureToken);
    }

    [Fact]
    public void UnknownEnumsImpossibleCodeShapesAndUndocumentedFailureIoAreRejected()
    {
        var d = new OwnedEcoQosFixtureDiagnostics();
        Assert.Throws<ArgumentException>(() => d.Fail((Stage)999, Check.Gate));
        Assert.Throws<ArgumentException>(() => d.Fail(Stage.Gate, (Check)999));
        Assert.Throws<ArgumentException>(() => d.Fail(Stage.Gate, Check.Gate, (Kind)999));
        Assert.Throws<ArgumentException>(() => d.Fail(Stage.Gate, Check.Gate, Kind.Check, 1));
        Assert.Throws<ArgumentException>(() => d.Fail(Stage.Gate, Check.Gate, Kind.Managed, 1));
        Assert.Throws<ArgumentException>(() => d.Fail(Stage.Child, Check.PowerRead, Kind.Win32));
        Assert.Throws<ArgumentException>(() => d.Fail(Stage.Child, Check.PowerRead, Kind.Win32, 5, 0, 0));
        Assert.Throws<ArgumentException>(() => d.Fail(Stage.Directory, Check.DirectoryQuery, Kind.NtStatus, 0xC000000D, 0, 0));
        Assert.Equal("none", d.FirstFailureToken);
    }

    [Fact]
    public void CountersNeverPretendAnOutOfRangeAttemptCountIsAValidSingleAttempt()
    {
        var d = new OwnedEcoQosFixtureDiagnostics();
        d.Count(Counter.NativeApply);
        Assert.Equal("1", d.ProgressToken.Split(',')[14]);
        d.Count(Counter.NativeApply);
        d.Count(Counter.RelativeCreates, 6);
        d.Count(Counter.ScanBytes, int.MaxValue);
        d.Count(Counter.ScanBytes, int.MaxValue);
        d.Count(Counter.NativeReads, 4097);
        d.AclAceCount(100);
        var tokens = d.ProgressToken.Split(',');
        Assert.Equal("over", tokens[14]); Assert.Equal("over", tokens[7]); Assert.Equal("over", tokens[10]);
        Assert.Equal("over", tokens[13]); Assert.Equal("over", tokens[5]);
        Assert.Equal("0", tokens[15]); Assert.Equal("0", tokens[16]);
        Assert.Throws<ArgumentOutOfRangeException>(() => d.Count(Counter.ScanCalls, -1));
    }

    [Fact]
    public void ManagedCachedWin32StatusIsCapturedOnlyOnFailure()
    {
        var d = new OwnedEcoQosFixtureDiagnostics();
        Marshal.SetLastPInvokeError(122); // managed synthetic cached error, no native call
        Assert.True(d.Win32(true, Stage.Child, Check.AttributeSize));
        Assert.Equal("none", d.FirstFailureToken);
        Marshal.SetLastPInvokeError(5);
        Assert.False(d.Win32(false, Stage.Child, Check.JobCreate));
        Marshal.SetLastPInvokeError(87);
        Assert.Equal("Child.JobCreate.Win32.00000005.u.u", d.FirstFailureToken);
        Assert.Equal("none", d.CleanupFailureToken);
    }

    [Fact]
    public void ProgressIsClosedFixedOrderInvariantAndContainsOnlyActualTupleValues()
    {
        var d = new OwnedEcoQosFixtureDiagnostics();
        d.Count(Counter.Ancestors, 3); d.Count(Counter.AclQueries, 7);
        d.Fact(Fact.AclOwner, true); d.Fact(Fact.AclPresent, true); d.Fact(Fact.AclProtected, false); d.AclAceCount(4); d.Fact(Fact.AclShape, false);
        d.Count(Counter.RelativeCreates, 1); d.Count(Counter.ScanCalls, 2); d.Count(Counter.ScanPages, 1); d.Count(Counter.ScanBytes, 88);
        d.Fact(Fact.ScanEnd, true); d.Fact(Fact.ScanAbi, false);
        d.Count(Counter.NativeReads, 9); d.Count(Counter.NativeApply); d.Count(Counter.NativeRestore);
        d.Fact(Fact.ImageDigest, true); d.Fact(Fact.Ntfs, true); d.Fact(Fact.ChildCreated, true); d.Fact(Fact.ChildIdentity, false);
        d.Power(new(1, 4, 0));
        Assert.Equal("3,7,1,1,0,4,0,1,2,1,88,1,0,9,1,1,0,1,1,1,0,00000001-00000004-00000000", d.ProgressToken);
        Assert.All(d.ProgressToken, c => Assert.True(char.IsAsciiDigit(c) || c is ',' or '-' or 'u' or >= 'a' and <= 'f'));
    }
}
