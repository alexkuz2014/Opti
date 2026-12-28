using Opti.Workflow.Adaptive.EcoQos;

namespace Opti.Tests;

public sealed class WindowsOwnedEcoQosFixtureGateTests
{
    private static Dictionary<string, string> ApprovedShape() => new()
    {
        ["OPTI_ECOQOS_OWNED_CHILD_WINDOWS_SMOKE"] = "1",
        ["GITHUB_ACTIONS"] = "true",
        ["RUNNER_OS"] = "Windows",
        ["RUNNER_ARCH"] = "X64",
        ["RUNNER_ENVIRONMENT"] = "github-hosted",
        ["GITHUB_REPOSITORY"] = "alexkuz2014/Opti",
        ["GITHUB_EVENT_NAME"] = "pull_request",
        ["GITHUB_RUN_ATTEMPT"] = "1",
        ["OPTI_ECOQOS_EXPECTED_HEAD_REF"] = WindowsOwnedEcoQosFixtureGate.ProofBranch,
        ["GITHUB_HEAD_REF"] = WindowsOwnedEcoQosFixtureGate.ProofBranch,
        ["OPTI_ECOQOS_EXPECTED_PR_HEAD"] = new string('a', 40),
        ["OPTI_ECOQOS_EXPECTED_PR_BASE"] = new string('b', 40),
        ["OPTI_ECOQOS_EXPECTED_TREE"] = new string('c', 40),
        ["OPTI_ECOQOS_OWNED_CHILD_SHA256"] = new string('d', 64)
    };
    [Fact]
    public void HostedShapeIsExactAndNoSingleMissingFieldIsAccepted()
    {
        var shape = ApprovedShape();
        Assert.True(WindowsOwnedEcoQosFixtureGate.Validate(key => shape.GetValueOrDefault(key)));
        foreach (string key in shape.Keys.ToArray())
        {
            var changed = new Dictionary<string, string>(shape);
            changed.Remove(key);
            Assert.False(WindowsOwnedEcoQosFixtureGate.Validate(k => changed.GetValueOrDefault(k)));
        }
        Assert.False(EcoQosTrialAvailability.ProductAvailable);
    }

    [Fact]
    public void DistinctDiagnosticProofNeverAcceptsPreviousProofBranch()
    {
        Assert.Equal("dots/opti-2.4.0-ecoqos-diagnostic-proof-20261228", WindowsOwnedEcoQosFixtureGate.ProofBranch);
        var shape = ApprovedShape();
        const string previous = "dots/opti-2.4.0-ecoqos-owned-child-proof-20261228";
        shape["OPTI_ECOQOS_EXPECTED_HEAD_REF"] = previous;
        Assert.False(WindowsOwnedEcoQosFixtureGate.Validate(key => shape.GetValueOrDefault(key)));
        shape["GITHUB_HEAD_REF"] = previous;
        Assert.False(WindowsOwnedEcoQosFixtureGate.Validate(key => shape.GetValueOrDefault(key)));
        shape["OPTI_ECOQOS_EXPECTED_HEAD_REF"] = WindowsOwnedEcoQosFixtureGate.ProofBranch;
        Assert.False(WindowsOwnedEcoQosFixtureGate.Validate(key => shape.GetValueOrDefault(key)));
        Assert.False(EcoQosTrialAvailability.ProductAvailable);
    }

    [Theory]
    [InlineData("RUNNER_ENVIRONMENT", "self-hosted")]
    [InlineData("GITHUB_RUN_ATTEMPT", "2")]
    [InlineData("RUNNER_ARCH", "ARM64")]
    [InlineData("GITHUB_REPOSITORY", "other/Opti")]
    [InlineData("GITHUB_EVENT_NAME", "workflow_dispatch")]
    [InlineData("OPTI_ECOQOS_EXPECTED_HEAD_REF", "dots/opti-unrelated")]
    [InlineData("GITHUB_HEAD_REF", "dots/opti-unrelated")]
    [InlineData("OPTI_ECOQOS_EXPECTED_TREE", "not-a-tree")]
    [InlineData("OPTI_ECOQOS_EXPECTED_PR_HEAD", "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaA")]
    [InlineData("OPTI_ECOQOS_EXPECTED_PR_BASE", "0000000000000000000000000000000000000000")]
    [InlineData("OPTI_ECOQOS_OWNED_CHILD_SHA256", "bad")]
    public void RejectsWrongScopeOrMalformedHashes(string field, string value)
    {
        var shape = ApprovedShape(); shape[field] = value;
        Assert.False(WindowsOwnedEcoQosFixtureGate.Validate(key => shape.GetValueOrDefault(key)));
    }
}
