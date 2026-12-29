using System.Globalization;
using Xunit.Abstractions;
using Stage = Opti.Tests.OwnedEcoQosDiagStage;
using Check = Opti.Tests.OwnedEcoQosDiagCheck;

namespace Opti.Tests;

/// <summary>One fixed typed receipt; never accepts arbitrary text, paths, IDs, exception messages,
/// raw timestamps, file bytes or hashes. A current held-byte observation cannot publish a journal
/// or demonstrate Windows namespace crash durability.</summary>
internal static class OwnedEcoQosJournalWitnessOnlyReceipt
{
    internal const string Prefix = "OPTI_ECOQOS_JOURNAL_WITNESS_ONLY_RECEIPT_V1=";
    internal const string NotRun = "OPTI_ECOQOS_JOURNAL_WITNESS_ONLY_NOT_RUN";

    private static bool ValidShape(StableOwnedWitnessReceipt value)
    {
        if (!Enum.IsDefined(value.Status) || !Enum.IsDefined(value.Freshness) || !Enum.IsDefined(value.Refusal) ||
            value.CanPublish || value.NamespaceCrashDurabilityProved) return false;
        if (value.Status == StableOwnedWitnessStatus.Refused)
            return value.Freshness == StableOwnedWitnessFreshness.Unknown && value.Refusal != StableOwnedWitnessRefusal.None &&
                value.RecordCount is null && value.LastWriteMatches is null && value.ChangeMatches is null &&
                (value.ComparisonMask is null || value.Refusal == StableOwnedWitnessRefusal.DirectoryBinding &&
                    value.ComparisonMask is { } mask && OwnedEcoQosJournalWitnessComparison.IsFailureMask(mask) && (mask & ~0x1800u) != 0);
        return value.Status == StableOwnedWitnessStatus.StableCurrentBytes && value.Refusal == StableOwnedWitnessRefusal.None &&
            value.RecordCount == 1 && value.LastWriteMatches is { } write && value.ChangeMatches is { } change &&
            value.ComparisonMask == ((write ? 0u : 0x0800u) | (change ? 0u : 0x1000u)) &&
            value.Freshness == (write && change ? StableOwnedWitnessFreshness.CrossViewMatched :
                StableOwnedWitnessFreshness.CrossViewTimestampFreshnessUnknown);
    }

    private static bool JournalOnlyProgress(OwnedEcoQosFixtureDiagnostics diagnostics)
    {
        var p = diagnostics.ProgressToken.Split(',');
        bool Positive(int index) => int.TryParse(p[index], NumberStyles.None, CultureInfo.InvariantCulture, out int n) && n > 0;
        // Exact one root and one fixed stage, actual complete strict inventory and ACL facts,
        // zero process API counters and no child/image/policy receipt. Overflow cannot pass.
        return p.Length == 22 && !p.Contains("over") && Positive(0) && Positive(1) &&
            p[2] == "1" && p[3] == "1" && p[4] == "1" && p[5] == "2" && p[6] == "1" &&
            p[7] == "2" && Positive(8) && Positive(9) && Positive(10) && p[11] == "1" && p[12] == "1" &&
            p[13] == "0" && p[14] == "0" && p[15] == "0" && p[16] == "0" &&
            p[17] == "u" && p[18] == "1" && p[19] == "u" && p[20] == "u" && p[21] == "u";
    }

    internal static bool IsPositive(bool gatePassed, StableOwnedWitnessReceipt value, OwnedEcoQosFixtureDiagnostics diagnostics) =>
        gatePassed && ValidShape(value) && value.Status == StableOwnedWitnessStatus.StableCurrentBytes &&
        diagnostics.FirstFailureToken == "none" && diagnostics.CleanupFailureToken == "none" && JournalOnlyProgress(diagnostics);

    internal static string Format(bool gatePassed, StableOwnedWitnessReceipt value, OwnedEcoQosFixtureDiagnostics diagnostics)
    {
        // A contradictory managed value cannot enter the bounded receipt vocabulary or become
        // a positive witness; preserve first observed fault, never manufacture field evidence.
        if (!gatePassed) value = WindowsOwnedEcoQosStableWitness.Refuse(StableOwnedWitnessRefusal.Unavailable);
        else if (!ValidShape(value))
        {
            diagnostics.Fail(Stage.Journal, Check.JournalWitness);
            value = WindowsOwnedEcoQosStableWitness.Refuse(StableOwnedWitnessRefusal.ObservationFailed);
        }
        string Tri(bool? v) => v is { } b ? b ? "1" : "0" : "u";
        return Prefix +
            $"gate:{(gatePassed ? "passed" : "denied")};outcome:{(IsPositive(gatePassed, value, diagnostics) ? "passed" : "failed")};" +
            $"status:{value.Status};freshness:{value.Freshness};refusal:{value.Refusal};records:{(value.RecordCount == 1 ? "1" : "u")};" +
            $"lastWrite:{Tri(value.LastWriteMatches)};change:{Tri(value.ChangeMatches)};comparisonMask:{value.ComparisonMask?.ToString("x8", CultureInfo.InvariantCulture) ?? "u"};" +
            "canPublish:0;namespaceCrashDurability:0;" +
            $"diag:{diagnostics.FirstFailureToken};cleanup:{diagnostics.CleanupFailureToken};progress:{diagnostics.ProgressToken}";
    }
}

/// <summary>Dedicated future exact selected hosted test only. Ordinary suites are inert; even
/// an explicit environment request is refused while the two reviewed engineering flags are off.
/// There is no workflow for this test here, no child or policy operation, no production activation.</summary>
public sealed class WindowsOwnedEcoQosJournalWitnessNativeTests(ITestOutputHelper output)
{
    [Fact]
    public void ActualHostedWindowsJournalWitnessOnly()
    {
        if (!WindowsOwnedEcoQosJournalWitnessGate.Requested)
        {
            output.WriteLine(OwnedEcoQosJournalWitnessOnlyReceipt.NotRun);
            return;
        }

        var diagnostics = new OwnedEcoQosFixtureDiagnostics();
        if (!OperatingSystem.IsWindows() || !WindowsOwnedEcoQosJournalWitnessGate.Authorized ||
            !WindowsOwnedEcoQosStableWitness.NativeObservationEnabled)
        {
            diagnostics.Fail(Stage.Gate, Check.Gate);
            var denied = WindowsOwnedEcoQosStableWitness.Refuse(StableOwnedWitnessRefusal.Unavailable);
            output.WriteLine(OwnedEcoQosJournalWitnessOnlyReceipt.Format(false, denied, diagnostics));
            Assert.Fail("Owned journal witness is not authorized.");
            return;
        }
        var result = WindowsOwnedEcoQosJournalFixture.RunJournalWitnessOnly(diagnostics);
        output.WriteLine(OwnedEcoQosJournalWitnessOnlyReceipt.Format(true, result, diagnostics));
        Assert.True(OwnedEcoQosJournalWitnessOnlyReceipt.IsPositive(true, result, diagnostics),
            "Owned journal current-byte witness was not confirmed.");
    }
}
