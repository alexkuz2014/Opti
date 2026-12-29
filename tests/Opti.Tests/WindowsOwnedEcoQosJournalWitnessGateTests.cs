using Opti.Workflow.Adaptive.EcoQos;

namespace Opti.Tests;

public sealed class WindowsOwnedEcoQosJournalWitnessGateTests
{
    private static Dictionary<string, string> ApprovedShape() => new()
    {
        [WindowsOwnedEcoQosJournalWitnessGate.OptIn] = "1",
        ["GITHUB_ACTIONS"] = "true",
        ["RUNNER_OS"] = "Windows",
        ["RUNNER_ARCH"] = "X64",
        ["RUNNER_ENVIRONMENT"] = "github-hosted",
        ["GITHUB_REPOSITORY"] = "alexkuz2014/Opti",
        ["GITHUB_REPOSITORY_ID"] = "1449877776",
        ["GITHUB_EVENT_NAME"] = "pull_request",
        ["GITHUB_RUN_ATTEMPT"] = "1",
        ["GITHUB_HEAD_REF"] = WindowsOwnedEcoQosJournalWitnessGate.ProofBranch,
        [WindowsOwnedEcoQosJournalWitnessGate.ExpectedHeadRef] = WindowsOwnedEcoQosJournalWitnessGate.ProofBranch,
        [WindowsOwnedEcoQosJournalWitnessGate.ExpectedPrHead] = new string('a', 40),
        [WindowsOwnedEcoQosJournalWitnessGate.ExpectedPrBase] = new string('b', 40),
        [WindowsOwnedEcoQosJournalWitnessGate.ExpectedTree] = new string('c', 40)
    };

    [Fact]
    public void CorrectHostedShapeIsPureOnlyAndHardOffEvenWithPerfectInputs()
    {
        var shape = ApprovedShape();
        Assert.True(WindowsOwnedEcoQosJournalWitnessGate.Validate(k => shape.GetValueOrDefault(k)));
        foreach (var key in shape.Keys.ToArray())
        {
            var missing = new Dictionary<string, string>(shape);
            missing.Remove(key);
            Assert.False(WindowsOwnedEcoQosJournalWitnessGate.Validate(k => missing.GetValueOrDefault(k)));
        }
        Assert.False(WindowsOwnedEcoQosJournalWitnessGate.NativeObservationEnabled);
        Assert.False(WindowsOwnedEcoQosJournalWitnessGate.Authorized);
        Assert.False(EcoQosTrialAvailability.ProductAvailable);
        Assert.False(WindowsOwnedEcoQosFixtureGate.Validate(k => shape.GetValueOrDefault(k)));
    }

    [Theory]
    [InlineData("GITHUB_ACTIONS", "false")]
    [InlineData("GITHUB_REPOSITORY", "other/Opti")]
    [InlineData("GITHUB_REPOSITORY_ID", "1449877777")]
    [InlineData("RUNNER_OS", "Linux")]
    [InlineData("RUNNER_ARCH", "ARM64")]
    [InlineData("RUNNER_ENVIRONMENT", "self-hosted")]
    [InlineData("GITHUB_EVENT_NAME", "workflow_dispatch")]
    [InlineData("GITHUB_RUN_ATTEMPT", "2")]
    [InlineData("GITHUB_HEAD_REF", "dots/opti-2.4.0-ecoqos-diagnostic-proof-20261228")]
    [InlineData("OPTI_ECOQOS_JOURNAL_EXPECTED_HEAD_REF", "dots/unrelated")]
    [InlineData("OPTI_ECOQOS_JOURNAL_EXPECTED_PR_HEAD", "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaA")]
    [InlineData("OPTI_ECOQOS_JOURNAL_EXPECTED_PR_BASE", "0000000000000000000000000000000000000000")]
    [InlineData("OPTI_ECOQOS_JOURNAL_EXPECTED_TREE", "bad")]
    [InlineData("OPTI_ECOQOS_OWNED_CHILD_WINDOWS_SMOKE", "1")]
    [InlineData("OPTI_ECOQOS_OWNED_CHILD_WINDOWS_SMOKE", "0")]
    [InlineData("OPTI_ECOQOS_OWNED_CHILD_SHA256", "d")]
    [InlineData("OPTI_ECOQOS_STABLE_OWNED_CHILD_WINDOWS_SMOKE", "1")]
    [InlineData("OPTI_ECOQOS_STABLE_OWNED_CHILD_SHA256", "d")]
    public void RejectsWrongScopeMalformedPinsAndAnyChildOptInOrImage(string key, string value)
    {
        var shape = ApprovedShape(); shape[key] = value;
        Assert.False(WindowsOwnedEcoQosJournalWitnessGate.Validate(k => shape.GetValueOrDefault(k)));
    }

    [Fact]
    public void ChildProofGateRetainsPreviousExactShapeButRejectsCombinedJournalOptIn()
    {
        var child = ApprovedShape();
        child.Remove(WindowsOwnedEcoQosJournalWitnessGate.OptIn);
        child.Remove(WindowsOwnedEcoQosJournalWitnessGate.ExpectedHeadRef);
        child.Remove(WindowsOwnedEcoQosJournalWitnessGate.ExpectedPrHead);
        child.Remove(WindowsOwnedEcoQosJournalWitnessGate.ExpectedPrBase);
        child.Remove(WindowsOwnedEcoQosJournalWitnessGate.ExpectedTree);
        child.Remove("GITHUB_REPOSITORY_ID"); // old gate's previous shape remains sufficient
        child["GITHUB_HEAD_REF"] = WindowsOwnedEcoQosFixtureGate.ProofBranch;
        child[WindowsOwnedEcoQosFixtureGate.OptIn] = "1";
        child[WindowsOwnedEcoQosFixtureGate.ImageSha] = new string('d', 64);
        child["OPTI_ECOQOS_EXPECTED_HEAD_REF"] = WindowsOwnedEcoQosFixtureGate.ProofBranch;
        child["OPTI_ECOQOS_EXPECTED_PR_HEAD"] = new string('a', 40);
        child["OPTI_ECOQOS_EXPECTED_PR_BASE"] = new string('b', 40);
        child["OPTI_ECOQOS_EXPECTED_TREE"] = new string('c', 40);
        Assert.True(WindowsOwnedEcoQosFixtureGate.Validate(k => child.GetValueOrDefault(k)));
        child[WindowsOwnedEcoQosJournalWitnessGate.OptIn] = "1";
        Assert.False(WindowsOwnedEcoQosFixtureGate.Validate(k => child.GetValueOrDefault(k)));
        child[WindowsOwnedEcoQosJournalWitnessGate.OptIn] = "0";
        Assert.False(WindowsOwnedEcoQosFixtureGate.Validate(k => child.GetValueOrDefault(k)));
        child.Remove(WindowsOwnedEcoQosJournalWitnessGate.OptIn);
        child[WindowsOwnedEcoQosStableChildFixtureGate.OptIn] = "1";
        Assert.False(WindowsOwnedEcoQosFixtureGate.Validate(k => child.GetValueOrDefault(k)));
        child.Remove(WindowsOwnedEcoQosStableChildFixtureGate.OptIn);
        child[WindowsOwnedEcoQosStableChildFixtureGate.ImageSha] = "d";
        Assert.False(WindowsOwnedEcoQosFixtureGate.Validate(k => child.GetValueOrDefault(k)));
    }

    [Fact]
    public void OnlyOneAdmittedAttemptEvenWhenTheFirstFailsOrIsAmbiguous()
    {
        var once = new OwnedEcoQosJournalWitnessOnce();
        Assert.False(once.TryClaim(false)); // unauthorized is never an attempted native operation
        Assert.True(once.TryClaim(true));
        Assert.False(once.TryClaim(true));
        Assert.False(once.TryClaim(false));
        Assert.False(once.TryClaim(true)); // no reset/retry after any result
    }

    [Fact]
    public async Task ConcurrentSyntheticClaimsAdmitAtMostOneAttempt()
    {
        var once = new OwnedEcoQosJournalWitnessOnce();
        var results = await Task.WhenAll(Enumerable.Range(0, 32).Select(_ => Task.Run(() => once.TryClaim(true))));
        Assert.Equal(1, results.Count(result => result));
    }

    [Fact]
    public void FixedPayloadIsOneCanonicalIntentAndNotAPublishedOrMutableAuthority()
    {
        var first = OwnedEcoQosJournalWitnessFixedRecord.Create();
        var second = OwnedEcoQosJournalWitnessFixedRecord.Create();
        Assert.Equal(1, first.Slot);
        Assert.Equal(EcoQosJournalPhase.Intent, first.Phase);
        Assert.Equal(EcoQosJournalCodec.RecordBytes, first.Bytes.Length);
        Assert.Equal(first.Bytes, second.Bytes);
        Assert.NotSame(first.Bytes, second.Bytes);
        var decoded = Assert.IsType<EcoQosJournalRecord>(EcoQosJournalCodec.Decode(first.Bytes));
        Assert.Equal(1, decoded.Slot);
        Assert.Equal(EcoQosJournalPhase.Intent, decoded.Phase);
        Assert.Equal(EcoQosRetirement.None, decoded.Retirement);
        Assert.True(decoded.IsValid);
        first.Bytes[0] ^= 0xFF;
        Assert.Null(EcoQosJournalCodec.Decode(first.Bytes));
        Assert.Equal(second.Bytes, OwnedEcoQosJournalWitnessFixedRecord.Create().Bytes);
        Assert.False(EcoQosTrialAvailability.ProductAvailable);
    }
}
