using System.Runtime.InteropServices;
using Opti.Core.Stutter;
using Opti.Native;
using Opti.Workflow.Adaptive.EcoQos;

namespace Opti.Tests;

/// <summary>Separate test-only journal witness admission. No child image, process selection,
/// production provider or policy operation. Source-only hard off; a future independently reviewed
/// exact hosted job would need a separate explicit authorization and source change to enable it.
/// Environment shape is accident prevention, not proof of CI identity or authorization.</summary>
internal static class WindowsOwnedEcoQosJournalWitnessGate
{
    internal const string OptIn = "OPTI_ECOQOS_JOURNAL_WITNESS_WINDOWS_SMOKE";
    internal const string ProofBranch = "dots/opti-2.4.0-ecoqos-journal-witness-proof-20261228";
    internal const string ExpectedHeadRef = "OPTI_ECOQOS_JOURNAL_EXPECTED_HEAD_REF";
    internal const string ExpectedPrHead = "OPTI_ECOQOS_JOURNAL_EXPECTED_PR_HEAD";
    internal const string ExpectedPrBase = "OPTI_ECOQOS_JOURNAL_EXPECTED_PR_BASE";
    internal const string ExpectedTree = "OPTI_ECOQOS_JOURNAL_EXPECTED_TREE";
    internal static bool NativeObservationEnabled => false;
    internal static bool Requested => Environment.GetEnvironmentVariable(OptIn) == "1";

    internal static bool Authorized => NativeObservationEnabled && OperatingSystem.IsWindows() &&
        RuntimeInformation.ProcessArchitecture == Architecture.X64 && Validate(Environment.GetEnvironmentVariable);

    internal static bool Validate(Func<string, string?> env)
    {
        bool Eq(string key, string value) => string.Equals(env(key), value, StringComparison.Ordinal);
        return Eq(OptIn, "1") && Eq("GITHUB_ACTIONS", "true") && Eq("RUNNER_OS", "Windows") &&
            Eq("RUNNER_ARCH", "X64") && Eq("RUNNER_ENVIRONMENT", "github-hosted") &&
            Eq("GITHUB_REPOSITORY", "alexkuz2014/Opti") && Eq("GITHUB_REPOSITORY_ID", "1449877776") && Eq("GITHUB_EVENT_NAME", "pull_request") &&
            Eq("GITHUB_RUN_ATTEMPT", "1") && Eq(ExpectedHeadRef, ProofBranch) && Eq("GITHUB_HEAD_REF", ProofBranch) &&
            Hex(env(ExpectedPrHead)) && Hex(env(ExpectedPrBase)) && Hex(env(ExpectedTree)) &&
            // The journal-only experiment does not authorize or receive a child image.
            string.IsNullOrEmpty(env(WindowsOwnedEcoQosFixtureGate.OptIn)) &&
            string.IsNullOrEmpty(env(WindowsOwnedEcoQosFixtureGate.ImageSha)) &&
            string.IsNullOrEmpty(env(WindowsOwnedEcoQosStableChildFixtureGate.OptIn)) &&
            string.IsNullOrEmpty(env(WindowsOwnedEcoQosStableChildFixtureGate.ImageSha));
    }
    private static bool Hex(string? value) => value is { Length: 40 } && value.Any(c => c != '0') &&
        value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
}

/// <summary>Pure once-per-process claim for the journal-only static route. An admitted failed or
/// ambiguous attempt remains consumed. No retry, no reset, no native work or scope decisions.</summary>
internal sealed class OwnedEcoQosJournalWitnessOnce
{
    private int _claimed;
    internal bool TryClaim(bool authorized) => authorized && Interlocked.CompareExchange(ref _claimed, 1, 0) == 0;
}

/// <summary>Exact deterministic invented one-record payload. These are fixture tokens, not
/// observed process, user, boot, account, session or action identities. No actual lookup or action.</summary>
internal static class OwnedEcoQosJournalWitnessFixedRecord
{
    internal static EcoQosStoredRecord Create()
    {
        var started = new DateTimeOffset(2026, 12, 28, 8, 0, 0, TimeSpan.Zero);
        var intent = new EcoQosLeaseIntent(new Guid("00000000-0000-0000-0000-000000000001"),
            new EcoQosOwnerScope(new Guid("00000000-0000-0000-0000-000000000002"),
                new Guid("00000000-0000-0000-0000-000000000003"),
                new Guid("00000000-0000-0000-0000-000000000004"), 7),
            new ReplayProcessIdentity(991011, 123456),
            new EcoQosDurableTarget(BackgroundFocusApp.Paint, 991012, 234567, 7),
            started, started.AddSeconds(1), 1);
        var row = new EcoQosJournalRecord(1, intent, EcoQosJournalPhase.Intent);
        return new(1, EcoQosJournalPhase.Intent, EcoQosJournalCodec.Encode(row));
    }
}
