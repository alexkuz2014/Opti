namespace Opti.Tests;

public sealed class WindowsOwnedEcoQosStableChildFixtureGateTests
{
    private static Dictionary<string, string> ApprovedShape() => new()
    {
        [WindowsOwnedEcoQosStableChildFixtureGate.OptIn] = "1", ["GITHUB_ACTIONS"] = "true",
        ["RUNNER_OS"] = "Windows", ["RUNNER_ARCH"] = "X64", ["RUNNER_ENVIRONMENT"] = "github-hosted",
        ["GITHUB_REPOSITORY"] = "alexkuz2014/Opti", ["GITHUB_REPOSITORY_ID"] = "1449877776",
        ["GITHUB_EVENT_NAME"] = "pull_request", ["GITHUB_RUN_ATTEMPT"] = "1",
        ["GITHUB_HEAD_REF"] = WindowsOwnedEcoQosStableChildFixtureGate.ProofBranch,
        ["OPTI_ECOQOS_STABLE_EXPECTED_HEAD_REF"] = WindowsOwnedEcoQosStableChildFixtureGate.ProofBranch,
        ["OPTI_ECOQOS_STABLE_EXPECTED_PR_HEAD"] = new('a', 40),
        ["OPTI_ECOQOS_STABLE_EXPECTED_PR_BASE"] = new('b', 40),
        ["OPTI_ECOQOS_STABLE_EXPECTED_TREE"] = new('c', 40),
        [WindowsOwnedEcoQosStableChildFixtureGate.ImageSha] = new('d', 64)
    };

    [Fact]
    public void SeparateGateAcceptsTheStructuralShapeButNeverAuthorizesSourceOnlyBuild()
    {
        var shape = ApprovedShape();
        Assert.True(WindowsOwnedEcoQosStableChildFixtureGate.Validate(k => shape.GetValueOrDefault(k)));
        foreach (var key in shape.Keys.ToArray())
        {
            var missing = new Dictionary<string, string>(shape); missing.Remove(key);
            Assert.False(WindowsOwnedEcoQosStableChildFixtureGate.Validate(k => missing.GetValueOrDefault(k)));
        }
        Assert.True(WindowsOwnedEcoQosStableChildFixtureGate.NativeObservationEnabled);
        Assert.False(WindowsOwnedEcoQosStableChildFixtureGate.Authorized);
        Assert.False(WindowsOwnedEcoQosStableChildFixtureGate.TryClaim());
        Assert.False(WindowsOwnedEcoQosFixtureGate.Validate(k => shape.GetValueOrDefault(k)));
        Assert.False(WindowsOwnedEcoQosJournalWitnessGate.Validate(k => shape.GetValueOrDefault(k)));
    }

    [Theory]
    [InlineData("GITHUB_HEAD_REF", "dots/opti-2.4.0-ecoqos-diagnostic-proof-20261228")]
    [InlineData("GITHUB_REPOSITORY_ID", "1449877777")]
    [InlineData("GITHUB_RUN_ATTEMPT", "2")]
    [InlineData("RUNNER_ENVIRONMENT", "self-hosted")]
    [InlineData("OPTI_ECOQOS_STABLE_EXPECTED_TREE", "bad")]
    [InlineData("OPTI_ECOQOS_OWNED_CHILD_WINDOWS_SMOKE", "0")]
    [InlineData("OPTI_ECOQOS_OWNED_CHILD_SHA256", "x")]
    [InlineData("OPTI_ECOQOS_JOURNAL_WITNESS_WINDOWS_SMOKE", "1")]
    public void RejectsWrongOrMixedScopes(string key, string value)
    {
        var shape = ApprovedShape(); shape[key] = value;
        Assert.False(WindowsOwnedEcoQosStableChildFixtureGate.Validate(k => shape.GetValueOrDefault(k)));
    }

    [Theory]
    [InlineData(0u, true, true, true)]
    [InlineData(0x1000u, true, false, true)]
    [InlineData(0x0800u, false, true, false)]
    [InlineData(0x1800u, false, false, false)]
    [InlineData(0x1001u, true, false, false)]
    [InlineData(0u, true, false, false)]
    [InlineData(0x1000u, true, true, false)]
    public void NarrowCurrentLifetimeAdmissionNeverTreatsOtherMismatchesAsAuthority(uint mask, bool write, bool change, bool accepted)
    {
        var receipt = new StableOwnedWitnessReceipt(StableOwnedWitnessStatus.StableCurrentBytes,
            write && change ? StableOwnedWitnessFreshness.CrossViewMatched : StableOwnedWitnessFreshness.CrossViewTimestampFreshnessUnknown,
            StableOwnedWitnessRefusal.None, 1, write, change, mask);
        Assert.Equal(accepted, StableOwnedChildFixtureAdmission.CanConfirmSyntheticReceipt(receipt, 1, 1));
        Assert.False(StableOwnedChildFixtureAdmission.CanConfirmSyntheticReceipt(receipt, 1, 0));
        Assert.False(StableOwnedChildFixtureAdmission.CanConfirmSyntheticReceipt(receipt, 2, 1));
        Assert.False(StableOwnedChildFixtureAdmission.CanConfirmSyntheticReceipt(receipt with { RecordCount = 2 }, 1, 1));
        Assert.False(StableOwnedChildFixtureAdmission.CanConfirmSyntheticReceipt(receipt with { Freshness = StableOwnedWitnessFreshness.Unknown }, 1, 1));
        Assert.False(StableOwnedChildFixtureAdmission.CanConfirmSyntheticReceipt(receipt with { LastWriteMatches = null }, 1, 1));
        Assert.False(StableOwnedChildFixtureAdmission.CanConfirmSyntheticReceipt(receipt with { Status = StableOwnedWitnessStatus.Refused }, 1, 1));
        Assert.False(receipt.CanPublish); Assert.False(receipt.NamespaceCrashDurabilityProved);
    }
}
