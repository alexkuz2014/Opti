using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using Opti.Core.Fixes;
using Opti.Core.Profile;
using Opti.Core.Strategy;
using Opti.Fixes.Backends;
using Opti.Fixes.Catalog;
using Opti.Fixes.Journal;
using Opti.Fixes.Services;
using Xunit.Abstractions;

namespace Opti.Tests;

/// <summary>Separate, expressly enabled, disposable Windows current-user setting witness.
/// No parent creation, priming, game execution, process change, installer or FPS claim.
/// A held key and independently read value are best-effort custody, not atomic CAS.</summary>
public sealed class WindowsBrainGameModeWitnessTests(ITestOutputHelper output)
{
    internal const string Gate = "OPTI_HOSTED_GAMEMODE_WITNESS";
    private const string Parent = @"Software\Microsoft\GameBar";
    private const string Name = "AutoGameModeEnabled";
    private const string Session = "opti-owned-game-mode-witness";
    private static readonly string Target = Targets.Reg("HKCU\\" + Parent, Name);
    private static readonly StateValue Off = StateValue.DWord(0), On = StateValue.DWord(1);

    [Fact]
    public void OptInExactExistingGameModeApplyReadbackRestore()
    {
        if (Environment.GetEnvironmentVariable(Gate) != "1") return;
        Check(OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041) && RuntimeInformation.ProcessArchitecture == Architecture.X64,
            "host-platform");
        Check(Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true" &&
            Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") == "github-hosted" &&
            Environment.GetEnvironmentVariable("RUNNER_OS") == "Windows" &&
            Environment.GetEnvironmentVariable("RUNNER_ARCH") == "X64" &&
            Environment.GetEnvironmentVariable("GITHUB_REPOSITORY_ID") == "1449877776", "host-identity");
        Check(Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>().All(item =>
            item.Key is string key && (!key.StartsWith("OPTI_", StringComparison.OrdinalIgnoreCase) ||
            key.Equals(Gate, StringComparison.OrdinalIgnoreCase) || item.Value as string != "1")), "exclusive-gate");
        RunWindows();
    }

    [SupportedOSPlatform("windows")]
    private void RunWindows()
    {
        RegistryKey? key;
        try
        {
            using var root = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64);
            key = root.OpenSubKey(Parent, writable: true);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            output.WriteLine("OPTI_HOSTED_GAMEMODE_V1=UNAVAILABLE;reason:parent-unreadable;writes:0");
            return;
        }
        catch (Exception)
        {
            output.WriteLine("OPTI_HOSTED_GAMEMODE_V1=FAILED;cleanup:0");
            throw new InvalidOperationException("Game Mode witness failed: open-parent");
        }
        using (key)
        {
            if (key is null)
            {
                output.WriteLine("OPTI_HOSTED_GAMEMODE_V1=UNAVAILABLE;reason:parent-unavailable;writes:0");
                return;
            }
            var backend = new WindowsRegistryBackend();
            if (!PairMatches(key, backend, Off))
            {
                output.WriteLine("OPTI_HOSTED_GAMEMODE_V1=UNAVAILABLE;reason:original-not-confirmed-off;writes:0");
                return; // No priming, value creation, normalizing or retry.
            }
            var journal = new InMemoryChangeJournal();
            var writer = new BoundedWriter(key, backend, journal);
            var backends = new BackendRegistry([writer]);
            var rollback = new RollbackService(backends, journal);
            string phase = "prepare";
            bool appliedExact = false, restoredExact = false, completed = false, cleanup = false, restoreStarted = false;
            try
            {
                var profile = new SystemProfile { CollectedAt = DateTimeOffset.UtcNow,
                    Os = new() { Build = Environment.OSVersion.Version.Build }, Graphics = new() { GameModeEnabled = false } };
                var fix = new GameModeOnFix();
                Check(fix.IsApplicable(profile) && !fix.IsAlreadyApplied(profile) && PairMatches(key, backend, Off), phase);
                phase = "apply";
                var report = new ApplyService(backends, journal, null).Apply(profile, [fix],
                    UserGoal.Smoothness, sessionId: Session, stopAutomaticBatchOnReview: true);
                Check(report.SessionId == Session && report.Results is [var row] && row.FixId == fix.Id &&
                    row.Outcome == FixOutcome.Applied && row.Changes is [var change] && row.Unverified.Count == 0 &&
                    !report.RequiresAutomaticReview && !report.RebootRequired && writer.ApplyAttempts == 1 &&
                    writer.RestoreAttempts == 0 && writer.OwnsActiveChange(change), phase);
                phase = "readback";
                Check(writer.ConfirmOwnedAfter(), phase);
                appliedExact = true;
                phase = "rollback";
                restoreStarted = true;
                restoredExact = RestoreOnce(writer, rollback, journal);
                Check(restoredExact, phase);
                completed = true;
            }
            catch (Exception)
            {
                // No raw exception, host/user identifier or registry contents in the receipt.
                throw new InvalidOperationException("Game Mode witness failed: " + phase);
            }
            finally
            {
                // On an error after a verified write, attempt exact rollback once if
                // (and only if) the unchanged journal and live value still permit it.
                // An uncertain or already attempted rollback never earns a retry.
                try
                {
                    if (!completed && !restoreStarted && writer.MayAttemptRestore)
                    {
                        restoreStarted = true;
                        _ = RestoreOnce(writer, rollback, journal);
                    }
                    cleanup = writer.ApplyAttempts == 0
                        ? writer.RestoreAttempts == 0 && PairMatches(key, backend, Off)
                        : writer.RestoreAttempts == 1 && writer.ConfirmedRestored && writer.ExactRetiredJournal() &&
                            PairMatches(key, backend, Off);
                }
                catch (Exception) { cleanup = false; }
                if (!completed || !cleanup)
                    output.WriteLine("OPTI_HOSTED_GAMEMODE_V1=FAILED;cleanup:" + (cleanup ? "1" : "0"));
            }
            Check(completed && appliedExact && restoredExact && cleanup, "cleanup");
            output.WriteLine("OPTI_HOSTED_GAMEMODE_V1=PASS;original:0;applyWrites:1;readback:1;restoreWrites:1;restored:0;journalRows:1;retired:1;cleanup:1;productionWriter:1;heldReadback:1;cas:0;fps:0;durability:0");
        }
    }

    [SupportedOSPlatform("windows")]
    private static bool RestoreOnce(BoundedWriter writer, RollbackService rollback, InMemoryChangeJournal journal)
    {
        if (!writer.MayAttemptRestore || !writer.ConfirmOwnedAfter()) return false;
        var rows = journal.GetAll();
        if (rows is not [var owned] || !writer.OwnsActiveChange(owned)) return false;
        var result = rollback.RollbackRecords(rows);
        return !result.RequiresReview && result.Errors.Count == 0 && result.SkippedSupersededBy.Count == 0 &&
            result.Restored is [var restored] && restored.Id == owned.Id &&
            result.RestoredValues.Count == 1 && result.RestoredValues.GetValueOrDefault(owned.Id) == Off &&
            writer.RestoreAttempts == 1 && writer.ConfirmedRestored && writer.ExactRetiredJournal();
    }

    private static void Check(bool condition, string phase)
    {
        if (!condition) throw new InvalidOperationException("Game Mode witness failed: " + phase);
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int RegQueryValueExW(SafeRegistryHandle key, string name, IntPtr reserved,
        out uint type, out uint data, ref uint size);

    [SupportedOSPlatform("windows")]
    private static bool HeldMatches(RegistryKey key, StateValue expected)
    {
        uint size = sizeof(uint);
        int result = RegQueryValueExW(key.Handle, Name, IntPtr.Zero, out uint type, out uint data, ref size);
        return result == 0 && type == 4 && size == sizeof(uint) && StateValue.DWord(data) == expected;
    }

    [SupportedOSPlatform("windows")]
    private static bool PairMatches(RegistryKey key, WindowsRegistryBackend backend, StateValue expected)
    {
        // Bracket the production read with the independently held key. A deleted
        // key is not reacquired; equal bytes still cannot exclude an unobserved race.
        try { return HeldMatches(key, expected) && backend.Read(Target) == expected && HeldMatches(key, expected); }
        catch (Exception) { return false; }
    }

    // Immutable copy independent of the memory journal's mutable ChangeRecord objects.
    private sealed record JournalIntent(long Id, DateTimeOffset Timestamp)
    {
        internal bool Matches(ChangeRecord r) => r.Id == Id && r.Timestamp.EqualsExact(Timestamp) &&
            r.SessionId == Session && r.FixId == FixIds.GameModeOn && r.Type == ChangeType.Registry && r.Target == Target &&
            r.ParentId is null && r.Before == Off && r.Previous == Off && r.After == On;
    }

    [SupportedOSPlatform("windows")]
    private sealed class BoundedWriter(RegistryKey key, WindowsRegistryBackend backend, InMemoryChangeJournal journal) : IStateBackend
    {
        private JournalIntent? intent;
        private bool applyConfirmed, retired, custodyLost;
        public ChangeType Type => ChangeType.Registry;
        internal int ApplyAttempts { get; private set; }
        internal int RestoreAttempts { get; private set; }
        internal bool ConfirmedRestored { get; private set; }
        internal bool MayAttemptRestore => !retired && !custodyLost && applyConfirmed && ApplyAttempts == 1 && RestoreAttempts == 0;

        internal bool OwnsActiveChange(ChangeRecord r) => MayAttemptRestore && intent?.Matches(r) == true &&
            !r.RolledBack && r.RolledBackAt is null && journal.GetAll() is [var actual] &&
            intent.Matches(actual) && !actual.RolledBack && actual.RolledBackAt is null;

        internal bool ConfirmOwnedAfter()
        {
            if (!MayAttemptRestore || journal.GetAll() is not [var row] || !OwnsActiveChange(row) ||
                !PairMatches(key, backend, On)) { retired = custodyLost = true; return false; }
            return true;
        }

        internal bool ExactRetiredJournal() => ConfirmedRestored && !custodyLost && journal.GetAll() is [var row] &&
            intent?.Matches(row) == true && row.RolledBack && row.RolledBackAt.HasValue;

        public StateValue Read(string requested)
        {
            Check(requested == Target, "read-scope");
            StateValue expected = ConfirmedRestored || ApplyAttempts == 0 ? Off : On;
            if (custodyLost || retired && !ConfirmedRestored || !PairMatches(key, backend, expected) ||
                expected == On && !ConfirmOwnedAfter())
            {
                retired = custodyLost = true;
                throw new InvalidOperationException("Game Mode witness failed: read-custody");
            }
            return expected;
        }

        public void Write(string requested, StateValue value)
        {
            Check(requested == Target, "write-scope");
            if (value == On)
            {
                // ChangeContext publishes the exact intent before calling this writer.
                Check(!retired && ApplyAttempts == 0 && RestoreAttempts == 0 && journal.GetAll() is [var row] &&
                    row.Id > 0 && !row.RolledBack && row.RolledBackAt is null &&
                    (intent = new JournalIntent(row.Id, row.Timestamp)).Matches(row) && PairMatches(key, backend, Off), "apply-preflight");
                ApplyAttempts++;
                try
                {
                    backend.Write(requested, On); // Actual production existing-key-only writer.
                    Check(PairMatches(key, backend, On), "apply-readback");
                    applyConfirmed = true;
                }
                catch (Exception) { retired = custodyLost = true; throw; }
                return;
            }
            if (value == Off)
            {
                bool admitted = ConfirmOwnedAfter();
                retired = true; // Consume even if the following native write/read fails.
                Check(admitted && RestoreAttempts == 0, "restore-preflight");
                RestoreAttempts++;
                backend.Write(requested, Off);
                Check(PairMatches(key, backend, Off), "restore-readback");
                ConfirmedRestored = true;
                return;
            }
            retired = custodyLost = true;
            throw new InvalidOperationException("Game Mode witness failed: write-value");
        }
    }
}
