using System.Runtime.InteropServices;

namespace Opti.Tests;

internal static class WindowsOwnedEcoQosFixtureGate
{
    internal const string OptIn = "OPTI_ECOQOS_OWNED_CHILD_WINDOWS_SMOKE";
    internal const string ProofBranch = "dots/opti-2.4.0-ecoqos-diagnostic-proof-20261228";
    internal const string ImageName = "Opti.EcoQos.OwnedIdleChild.exe";
    internal const string ImageSha = "OPTI_ECOQOS_OWNED_CHILD_SHA256";
    internal static bool Requested => Environment.GetEnvironmentVariable(OptIn) == "1";

    // This is an accident-prevention gate. A separately reviewed exact-head hosted PR job,
    // not environment values alone, must independently authorize these test-only operations.
    internal static bool Authorized => OperatingSystem.IsWindows() && RuntimeInformation.ProcessArchitecture == Architecture.X64 &&
        Validate(Environment.GetEnvironmentVariable);
    internal static bool Validate(Func<string, string?> env)
    {
        bool Eq(string key, string value) => string.Equals(env(key), value, StringComparison.Ordinal);
        return Eq(OptIn, "1") && Eq("GITHUB_ACTIONS", "true") && Eq("RUNNER_OS", "Windows") &&
            Eq("RUNNER_ARCH", "X64") && Eq("RUNNER_ENVIRONMENT", "github-hosted") &&
            Eq("GITHUB_REPOSITORY", "alexkuz2014/Opti") && Eq("GITHUB_EVENT_NAME", "pull_request") &&
            Eq("GITHUB_RUN_ATTEMPT", "1") &&
            Eq("OPTI_ECOQOS_EXPECTED_HEAD_REF", ProofBranch) && Eq("GITHUB_HEAD_REF", ProofBranch) &&
            Hex(env("OPTI_ECOQOS_EXPECTED_PR_HEAD"), 40) && Hex(env("OPTI_ECOQOS_EXPECTED_PR_BASE"), 40) &&
            Hex(env("OPTI_ECOQOS_EXPECTED_TREE"), 40) && Hex(env(ImageSha), 64) &&
            string.IsNullOrEmpty(env(WindowsOwnedEcoQosJournalWitnessGate.OptIn)) &&
            string.IsNullOrEmpty(env(WindowsOwnedEcoQosStableChildFixtureGate.OptIn)) &&
            string.IsNullOrEmpty(env(WindowsOwnedEcoQosStableChildFixtureGate.ImageSha)); // never combine separate experiments
    }
    private static bool Hex(string? value, int width) => value is not null && value.Length == width &&
        value.Any(c => c != '0') && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
}
