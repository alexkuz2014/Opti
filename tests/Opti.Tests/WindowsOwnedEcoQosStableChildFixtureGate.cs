using System.Runtime.InteropServices;

namespace Opti.Tests;

/// <summary>Source-only separate owned-child engineering fixture. No activation or permission to
/// run follows from this gate. A future exact reviewed hosted job must bind the source and image.
/// The original child proof and journal-only observation remain separately gated.</summary>
internal static class WindowsOwnedEcoQosStableChildFixtureGate
{
    internal const string OptIn = "OPTI_ECOQOS_STABLE_OWNED_CHILD_WINDOWS_SMOKE";
    internal const string ProofBranch = "dots/opti-2.4.0-ecoqos-stable-owned-child-proof-20261229";
    internal const string ImageSha = "OPTI_ECOQOS_STABLE_OWNED_CHILD_SHA256";
    private static readonly OwnedEcoQosJournalWitnessOnce Attempt = new();
    internal static bool NativeObservationEnabled => true;
    internal static bool TryClaim() => Attempt.TryClaim(Authorized);
    internal static bool Requested => Environment.GetEnvironmentVariable(OptIn) == "1";
    internal static bool Authorized => NativeObservationEnabled && OperatingSystem.IsWindows() &&
        RuntimeInformation.ProcessArchitecture == Architecture.X64 && Validate(Environment.GetEnvironmentVariable);
    internal static bool Validate(Func<string, string?> env)
    {
        bool Eq(string key, string value) => string.Equals(env(key), value, StringComparison.Ordinal);
        return Eq(OptIn, "1") && Eq("GITHUB_ACTIONS", "true") && Eq("RUNNER_OS", "Windows") &&
            Eq("RUNNER_ARCH", "X64") && Eq("RUNNER_ENVIRONMENT", "github-hosted") &&
            Eq("GITHUB_REPOSITORY", "alexkuz2014/Opti") && Eq("GITHUB_REPOSITORY_ID", "1449877776") &&
            Eq("GITHUB_EVENT_NAME", "pull_request") && Eq("GITHUB_RUN_ATTEMPT", "1") &&
            Eq("OPTI_ECOQOS_STABLE_EXPECTED_HEAD_REF", ProofBranch) && Eq("GITHUB_HEAD_REF", ProofBranch) &&
            Hex(env("OPTI_ECOQOS_STABLE_EXPECTED_PR_HEAD"), 40) && Hex(env("OPTI_ECOQOS_STABLE_EXPECTED_PR_BASE"), 40) &&
            Hex(env("OPTI_ECOQOS_STABLE_EXPECTED_TREE"), 40) && Hex(env(ImageSha), 64) &&
            string.IsNullOrEmpty(env(WindowsOwnedEcoQosFixtureGate.OptIn)) &&
            string.IsNullOrEmpty(env(WindowsOwnedEcoQosFixtureGate.ImageSha)) &&
            string.IsNullOrEmpty(env(WindowsOwnedEcoQosJournalWitnessGate.OptIn));
    }
    private static bool Hex(string? value, int width) => value is not null && value.Length == width && value.Any(c => c != '0') &&
        value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
}

/// <summary>The only authority granted is the synthetic memory fixture's current held-lifetime
/// admission. #28 observed a stable ChangeTime-only cross-view discrepancy, not a LastWrite
/// discrepancy. Retain the strict LastWrite comparison for this narrower authority; never let
/// the descriptive journal-only witness grant publication or namespace crash durability.</summary>
internal static class StableOwnedChildFixtureAdmission
{
    internal static bool CanConfirmSyntheticReceipt(StableOwnedWitnessReceipt receipt, int expectedRecords, int sealedRecords) =>
        expectedRecords is >= 1 and <= 4 && sealedRecords == expectedRecords && receipt.RecordCount == expectedRecords &&
        receipt.Status == StableOwnedWitnessStatus.StableCurrentBytes && receipt.Refusal == StableOwnedWitnessRefusal.None &&
        !receipt.CanPublish && !receipt.NamespaceCrashDurabilityProved && receipt.LastWriteMatches == true &&
        (receipt.ComparisonMask == 0 && receipt.ChangeMatches == true && receipt.Freshness == StableOwnedWitnessFreshness.CrossViewMatched ||
         receipt.ComparisonMask == 0x1000 && receipt.ChangeMatches == false && receipt.Freshness == StableOwnedWitnessFreshness.CrossViewTimestampFreshnessUnknown);
}
