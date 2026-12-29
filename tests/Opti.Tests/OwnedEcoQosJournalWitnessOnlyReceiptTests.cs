using Counter = Opti.Tests.OwnedEcoQosDiagCounter;
using Fact = Opti.Tests.OwnedEcoQosDiagFact;
using Stage = Opti.Tests.OwnedEcoQosDiagStage;
using Check = Opti.Tests.OwnedEcoQosDiagCheck;

namespace Opti.Tests;

public sealed class OwnedEcoQosJournalWitnessOnlyReceiptTests
{
    // Invented typed receipt/progress ONLY; not Windows acquisition, not a workflow result.
    private static OwnedEcoQosFixtureDiagnostics FixedJournalProgress()
    {
        var d = new OwnedEcoQosFixtureDiagnostics();
        d.Count(Counter.Ancestors, 4); d.Count(Counter.AclQueries, 7);
        d.Fact(Fact.AclOwner, true); d.Fact(Fact.AclPresent, true); d.Fact(Fact.AclProtected, true);
        d.AclAceCount(2); d.Fact(Fact.AclShape, true); d.Count(Counter.RelativeCreates, 2);
        d.Count(Counter.ScanCalls, 4); d.Count(Counter.ScanPages, 2); d.Count(Counter.ScanBytes, 246);
        d.Fact(Fact.ScanEnd, true); d.Fact(Fact.ScanAbi, true); d.Fact(Fact.Ntfs, true);
        return d;
    }
    private static StableOwnedWitnessReceipt Stable(bool write, bool change) => new(StableOwnedWitnessStatus.StableCurrentBytes,
        write && change ? StableOwnedWitnessFreshness.CrossViewMatched : StableOwnedWitnessFreshness.CrossViewTimestampFreshnessUnknown,
        StableOwnedWitnessRefusal.None, 1, write, change)
        { ComparisonMask = (write ? 0u : 0x0800u) | (change ? 0u : 0x1000u) };

    [Fact]
    public void ExplicitGateDeniedHasExactFixedRefusalAndNoObservation()
    {
        var d = new OwnedEcoQosFixtureDiagnostics(); d.Fail(Stage.Gate, Check.Gate);
        var refused = WindowsOwnedEcoQosStableWitness.Refuse(StableOwnedWitnessRefusal.Unavailable);
        Assert.Equal("OPTI_ECOQOS_JOURNAL_WITNESS_ONLY_RECEIPT_V1=gate:denied;outcome:failed;status:Refused;freshness:Unknown;" +
            "refusal:Unavailable;records:u;lastWrite:u;change:u;comparisonMask:u;canPublish:0;namespaceCrashDurability:0;" +
            "diag:Gate.Gate.Check.u.u.u;cleanup:none;progress:0,0,u,u,u,u,u,0,0,0,0,u,u,0,0,0,0,u,u,u,u,u",
            OwnedEcoQosJournalWitnessOnlyReceipt.Format(false, refused, d));
        Assert.False(OwnedEcoQosJournalWitnessOnlyReceipt.IsPositive(false, Stable(true, true), FixedJournalProgress()));
        Assert.Equal("OPTI_ECOQOS_JOURNAL_WITNESS_ONLY_NOT_RUN", OwnedEcoQosJournalWitnessOnlyReceipt.NotRun);
    }

    [Theory]
    [InlineData(true, true, "CrossViewMatched")]
    [InlineData(true, false, "CrossViewTimestampFreshnessUnknown")]
    [InlineData(false, true, "CrossViewTimestampFreshnessUnknown")]
    [InlineData(false, false, "CrossViewTimestampFreshnessUnknown")]
    public void StableCurrentByteObservationMayHaveUnconfirmedCrossViewTimestampFreshnessButNeverAuthority(bool write, bool change, string freshness)
    {
        var d = FixedJournalProgress();
        var result = Stable(write, change);
        Assert.True(OwnedEcoQosJournalWitnessOnlyReceipt.IsPositive(true, result, d));
        Assert.Equal($"OPTI_ECOQOS_JOURNAL_WITNESS_ONLY_RECEIPT_V1=gate:passed;outcome:passed;status:StableCurrentBytes;freshness:{freshness};" +
            $"refusal:None;records:1;lastWrite:{(write ? "1" : "0")};change:{(change ? "1" : "0")};comparisonMask:{result.ComparisonMask:x8};canPublish:0;namespaceCrashDurability:0;" +
            "diag:none;cleanup:none;progress:4,7,1,1,1,2,1,2,4,2,246,1,1,0,0,0,0,u,1,u,u,u",
            OwnedEcoQosJournalWitnessOnlyReceipt.Format(true, result, d));
        Assert.False(result.CanPublish); Assert.False(result.NamespaceCrashDurabilityProved);
    }

    [Theory]
    [InlineData("freshness")]
    [InlineData("records")]
    [InlineData("unknown-enum")]
    [InlineData("missing-match")]
    [InlineData("missing-mask")]
    [InlineData("wrong-mask")]
    [InlineData("unknown-mask")]
    [InlineData("refusal")]
    public void ContradictoryOrUnknownManagedReceiptCannotEmitPositiveOrArbitraryData(string fault)
    {
        var d = FixedJournalProgress(); var value = Stable(true, true);
        switch (fault)
        {
            case "freshness": value = value with { Freshness = StableOwnedWitnessFreshness.CrossViewTimestampFreshnessUnknown }; break;
            case "records": value = value with { RecordCount = 2 }; break;
            case "unknown-enum": value = value with { Status = (StableOwnedWitnessStatus)999 }; break;
            case "missing-match": value = value with { ChangeMatches = null }; break;
            case "missing-mask": value = value with { ComparisonMask = null }; break;
            case "wrong-mask": value = value with { ComparisonMask = 0x0800 }; break;
            case "unknown-mask": value = value with { ComparisonMask = 0x2000 }; break;
            case "refusal": value = value with { Refusal = StableOwnedWitnessRefusal.Unavailable }; break;
        }
        Assert.False(OwnedEcoQosJournalWitnessOnlyReceipt.IsPositive(true, value, d));
        string formatted = OwnedEcoQosJournalWitnessOnlyReceipt.Format(true, value, d);
        Assert.Contains("outcome:failed;status:Refused;freshness:Unknown;refusal:ObservationFailed;records:u;lastWrite:u;change:u;comparisonMask:u;", formatted);
        Assert.Contains("diag:Journal.JournalWitness.Check.u.u.u", formatted);
        Assert.DoesNotContain("999", formatted);
    }

    [Theory]
    [InlineData(0x0001u)]
    [InlineData(0x0400u)]
    [InlineData(0x0880u)]
    [InlineData(0x1FFFu)]
    public void AcquiredBindingRefusalMayCarryOnlyKnownNonTimeMismatchMask(uint mask)
    {
        var d = FixedJournalProgress();
        var value = WindowsOwnedEcoQosStableWitness.Refuse(StableOwnedWitnessRefusal.DirectoryBinding) with { ComparisonMask = mask };
        Assert.False(OwnedEcoQosJournalWitnessOnlyReceipt.IsPositive(true, value, d));
        string formatted = OwnedEcoQosJournalWitnessOnlyReceipt.Format(true, value, d);
        Assert.Contains($"outcome:failed;status:Refused;freshness:Unknown;refusal:DirectoryBinding;records:u;lastWrite:u;change:u;comparisonMask:{mask:x8};", formatted);
        Assert.Contains("diag:none;cleanup:none;", formatted);
    }

    [Theory]
    [InlineData(0u)]
    [InlineData(0x0800u)]
    [InlineData(0x1000u)]
    [InlineData(0x1800u)]
    [InlineData(0x2000u)]
    public void RefusedBindingMaskCannotBeZeroTimestampOnlyOrUnknown(uint mask)
    {
        var d = FixedJournalProgress();
        var value = WindowsOwnedEcoQosStableWitness.Refuse(StableOwnedWitnessRefusal.DirectoryBinding) with { ComparisonMask = mask };
        string formatted = OwnedEcoQosJournalWitnessOnlyReceipt.Format(true, value, d);
        Assert.Contains("refusal:ObservationFailed;records:u;lastWrite:u;change:u;comparisonMask:u;", formatted);
        Assert.Contains("diag:Journal.JournalWitness.Check.u.u.u", formatted);
    }

    [Fact]
    public void UnknownBindingAndOtherRefusalsNeverInventComparisonMask()
    {
        var d = FixedJournalProgress();
        var unknown = WindowsOwnedEcoQosStableWitness.Refuse(StableOwnedWitnessRefusal.DirectoryBinding);
        Assert.Contains("refusal:DirectoryBinding;records:u;lastWrite:u;change:u;comparisonMask:u;",
            OwnedEcoQosJournalWitnessOnlyReceipt.Format(true, unknown, d));
        var unrelated = WindowsOwnedEcoQosStableWitness.Refuse(StableOwnedWitnessRefusal.HeldMetadataDrift) with { ComparisonMask = 1 };
        Assert.Contains("refusal:ObservationFailed;records:u;lastWrite:u;change:u;comparisonMask:u;",
            OwnedEcoQosJournalWitnessOnlyReceipt.Format(true, unrelated, d));
    }

    [Theory]
    [InlineData("untouched")]
    [InlineData("acl")]
    [InlineData("extra-create")]
    [InlineData("native-read")]
    [InlineData("native-apply")]
    [InlineData("native-restore")]
    [InlineData("native-retire")]
    [InlineData("image")]
    [InlineData("child")]
    [InlineData("overflow")]
    [InlineData("diag")]
    [InlineData("cleanup")]
    public void MissingActualJournalOnlyFactsOrAnyChildPolicyOrFaultBlocksSuccess(string fault)
    {
        var d = fault == "untouched" ? new OwnedEcoQosFixtureDiagnostics() : FixedJournalProgress();
        switch (fault)
        {
            case "acl": d.Fact(Fact.AclProtected, false); break;
            case "extra-create": d.Count(Counter.RelativeCreates); break;
            case "native-read": d.Count(Counter.NativeReads); break;
            case "native-apply": d.Count(Counter.NativeApply); break;
            case "native-restore": d.Count(Counter.NativeRestore); break;
            case "native-retire": d.Count(Counter.NativeRetire); break;
            case "image": d.Fact(Fact.ImageDigest, true); break;
            case "child": d.Fact(Fact.ChildCreated, true); break;
            case "overflow": d.Count(Counter.ScanBytes, int.MaxValue); break;
            case "diag": d.Fail(Stage.Journal, Check.FileMetadata); break;
            case "cleanup": using (d.CleanupScope()) d.Fail(Stage.Cleanup, Check.Managed); break;
        }
        var value = Stable(true, true);
        Assert.False(OwnedEcoQosJournalWitnessOnlyReceipt.IsPositive(true, value, d));
        Assert.Contains("outcome:failed", OwnedEcoQosJournalWitnessOnlyReceipt.Format(true, value, d));
    }
}
