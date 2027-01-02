using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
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

/// <summary>Opt-in isolated Windows registry qualification. No executable exists or is launched.
/// The bounded adapter calls production backend Read/Write, which now opens the existing
/// GPU key without CreateSubKey. A separate held key provides independent native readback;
/// no shared parent is created/deleted. The two views are not an atomic transaction.
/// This is setting persistence/rollback with a memory journal, not GPU assignment, CAS,
/// crash durability or game performance qualification.</summary>
public sealed class WindowsBrainGpuPreferenceWitnessTests(ITestOutputHelper output)
{
    internal const string Gate = "OPTI_BRAIN_HOSTED_GPU_PREFERENCE_WITNESS";
    private const string Parent = @"Software\Microsoft\DirectX\UserGpuPreferences";
    private const string Desired = "GpuPreference=2;";
    private const string Sibling = "GpuPreference=1;AutoHDREnable=1;";
    private static readonly byte[] Opaque = [0x4f, 0x50, 0x54, 0x49];
    private static readonly byte[] DesiredBytes = Encoding.Unicode.GetBytes(Desired + '\0');
    private static readonly byte[] SiblingBytes = Encoding.Unicode.GetBytes(Sibling + '\0');

    [Fact]
    public void OptInOwnedSyntheticPreferenceActualReadWriteRollback()
    {
        if (Environment.GetEnvironmentVariable(Gate) != "1") return;
        Check(OperatingSystem.IsWindows() && RuntimeInformation.ProcessArchitecture == Architecture.X64,
            "host-platform");
        Check(Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true" &&
            Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") == "github-hosted", "host-identity");
        Check(Environment.GetEnvironmentVariable("OPTI_BRAIN_WINDOWS_FULL") != "1" &&
            Environment.GetEnvironmentVariable("OPTI_MONITORING_WINDOWS_FULL") != "1" &&
            Environment.GetEnvironmentVariable(WindowsBrainHardwareSecurityReadOnlyTests.Gate) != "1", "exclusive-gate");
        RunWindows();
    }

    [SupportedOSPlatform("windows")]
    private void RunWindows()
    {
        using var root = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64);
        RegistryKey? key;
        try { key = root.OpenSubKey(Parent, writable: true); }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            output.WriteLine("OPTI_HOSTED_GPU_PREFERENCE_V2=UNAVAILABLE;parent:unreadable;writes:0");
            return;
        }
        using (key)
        {
            if (key is null)
            {
                output.WriteLine("OPTI_HOSTED_GPU_PREFERENCE_V2=UNAVAILABLE;parent:unavailable;writes:0");
                return; // Never create a shared key, not even on a disposable runner.
            }
            var phase = "preflight";
            string? game = null, sibling = null;
            BoundedWriter? writer = null;
            bool completed = false;
            bool opaqueRejected = false, clean = false;
            try
            {
                var temp = Environment.GetEnvironmentVariable("RUNNER_TEMP");
                Check(!string.IsNullOrWhiteSpace(temp) && Path.IsPathFullyQualified(temp) && Directory.Exists(temp), phase);
                var folder = Path.Combine(Path.GetFullPath(temp!), "OptiGpuWitness-" + Guid.NewGuid().ToString("N"));
                game = Path.Combine(folder, "game.exe"); sibling = Path.Combine(folder, "sibling.exe");
                Check(!Directory.Exists(folder) && !File.Exists(folder) && !File.Exists(game) && !File.Exists(sibling), phase);
                var target = Targets.Reg(GpuPreferenceDgpuFix.Key, game);
                var backend = new WindowsRegistryBackend();
                Check(!Query(key, game).Exists && !Query(key, sibling).Exists &&
                    backend.Read(target) == StateValue.Missing, phase);
                var profile = TestProfiles.Load("laptop-optimus");
                profile.Games = [new GameInfo { Name = "Opti witness", Launcher = GameLauncher.Steam,
                    InstallDir = folder, Executables = [game] }];
                var fix = new GpuPreferenceDgpuFix();
                Check(fix.IsApplicable(profile) && GpuPreferenceDgpuFix.Unassigned(profile).SequenceEqual([game]), phase);
                writer = new BoundedWriter(key, backend, game, target);
                var backends = new BackendRegistry([writer]);
                var journal = new InMemoryChangeJournal();
                var apply = new ApplyService(backends, journal, null);

                phase = "seed-sibling";
                Check(!Query(key, sibling).Exists, phase);
                key.SetValue(sibling, Sibling, RegistryValueKind.String);
                Check(Query(key, sibling).Matches(1, SiblingBytes), phase);
                phase = "seed-opaque";
                Check(!Query(key, game).Exists, phase);
                key.SetValue(game, Opaque, RegistryValueKind.None);
                Check(Query(key, game).Matches(0, Opaque), phase);
                phase = "opaque-read";
                opaqueRejected = RejectsOpaque(backend, target) &&
                    RejectsOpaque(backend, Targets.Reg(GpuPreferenceDgpuFix.Key, game.ToUpperInvariant()));
                Check(opaqueRejected, phase);
                var denied = apply.Apply(profile, [fix], UserGoal.Smoothness, sessionId: "opaque-fixture");
                Check(denied.Results.Count == 1 && (denied.Results[0].Outcome is FixOutcome.Failed or FixOutcome.NothingToChange) &&
                    writer.ApplyWrites == 0 && writer.RollbackWrites == 0 && journal.GetAll().Count == 0 &&
                    Query(key, game).Matches(0, Opaque) && Query(key, sibling).Matches(1, SiblingBytes), phase);
                phase = "retire-opaque";
                // Once removal is attempted, never reacquire deletion authority if the
                // value disappears/reappears or the outcome cannot be established.
                Check(Query(key, game).Matches(0, Opaque) && RemoveExact(key, game, 0, Opaque), phase);
                Check(backend.Read(target) == StateValue.Missing && !Query(key, game).Exists, phase);

                phase = "apply";
                var applied = apply.Apply(profile, [fix], UserGoal.Smoothness, sessionId: "positive-fixture");
                var rows = journal.GetAll();
                Check(applied.Results.Count == 1 && applied.Results[0].Outcome == FixOutcome.Applied &&
                    applied.Results[0].Changes.Count == 1 && applied.Results[0].Unverified.Count == 0 &&
                    !applied.RequiresAutomaticReview && rows.Count == 1 && writer.ApplyWrites == 1 && writer.RollbackWrites == 0, phase);
                var owned = rows[0];
                Check(owned.Id > 0 && owned.Target == target && owned.FixId == fix.Id && owned.Type == ChangeType.Registry &&
                    owned.SessionId == applied.SessionId && owned.Before == StateValue.Missing && owned.Previous == StateValue.Missing &&
                    owned.After == StateValue.Str(Desired) && !owned.RolledBack, phase);
                phase = "readback";
                Check(backend.Read(target) == StateValue.Str(Desired) && Query(key, game).Matches(1, DesiredBytes) &&
                    Query(key, sibling).Matches(1, SiblingBytes), phase);
                phase = "repeat-no-op";
                var repeat = apply.Apply(profile, [fix], UserGoal.Smoothness, sessionId: "repeat-fixture");
                Check(repeat.Results.Count == 1 && repeat.Results[0].Outcome == FixOutcome.NothingToChange &&
                    journal.GetAll().Count == 1 && writer.ApplyWrites == 1 && writer.RollbackWrites == 0 &&
                    Query(key, game).Matches(1, DesiredBytes) && Query(key, sibling).Matches(1, SiblingBytes), phase);
                phase = "rollback";
                var reverted = new RollbackService(backends, journal).RollbackSession(applied.SessionId);
                Check(reverted.Errors.Count == 0 && reverted.Restored.Count == 1 && reverted.Restored[0].Target == target &&
                    writer.RollbackWrites == 1 && journal.GetAll().Count == 1 && journal.GetAll()[0].RolledBack &&
                    backend.Read(target) == StateValue.Missing && !Query(key, game).Exists && Query(key, sibling).Matches(1, SiblingBytes), phase);
                completed = true;
            }
            catch (Exception)
            {
                // No raw exception or path on the hosted receipt. The isolated test has a fixed phase label.
                throw new InvalidOperationException("GPU preference witness failed: " + phase);
            }
            finally
            {
                // Only the fully verified happy path has remaining deletion authority for
                // its sibling. After any failed/uncertain phase, never attempt repair or
                // cleanup: the disposable hosted worker may retain its own fixture. This
                // avoids reacquiring authority after a disappearance/reappearance or drift.
                try
                {
                    clean = completed && game is not null && sibling is not null &&
                        !Query(key, game).Exists && RemoveExact(key, sibling, 1, SiblingBytes) &&
                        !Query(key, game).Exists && !Query(key, sibling).Exists;
                }
                catch (Exception) { clean = false; }
                if (!clean) output.WriteLine("OPTI_HOSTED_GPU_PREFERENCE_V2=FAILED;cleanup:0");
            }
            Check(completed && clean && opaqueRejected, "cleanup");
            output.WriteLine("OPTI_HOSTED_GPU_PREFERENCE_V2=PASS;opaqueRejected:1;applyWrites:1;rollbackWrites:1;journalRows:1;retired:1;siblingUnchanged:1;cleanup:1;productionWriter:1;heldReadback:1;launch:0;cas:0;fps:0;durability:0");
        }
    }

    private static void Check(bool condition, string phase)
    {
        if (!condition) throw new InvalidOperationException("GPU preference witness failed: " + phase);
    }

    [SupportedOSPlatform("windows")]
    private static bool RejectsOpaque(WindowsRegistryBackend backend, string target)
    {
        try { return backend.Read(target).Exists; }
        catch (InvalidDataException) { return true; }
    }

    private readonly record struct Value(bool Exists, uint Type, byte[] Bytes)
    {
        internal bool Matches(uint type, byte[] bytes) => Exists && Type == type && Bytes.AsSpan().SequenceEqual(bytes);
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int RegQueryValueExW(SafeRegistryHandle key, string name, IntPtr reserved,
        out uint type, [Out] byte[]? data, ref uint size);

    [SupportedOSPlatform("windows")]
    private static Value Query(RegistryKey key, string name)
    {
        uint size = 0;
        int result = RegQueryValueExW(key.Handle, name, IntPtr.Zero, out uint type, null, ref size);
        if (result == 2) return new(false, 0, []); // ERROR_FILE_NOT_FOUND only.
        Check(result == 0 && size <= 256, "native-query-size");
        byte[] bytes = new byte[checked((int)size)];
        result = RegQueryValueExW(key.Handle, name, IntPtr.Zero, out uint secondType, bytes, ref size);
        Check(result == 0 && secondType == type && size == bytes.Length, "native-query-bytes");
        return new(true, type, bytes);
    }

    [SupportedOSPlatform("windows")]
    private static bool RemoveExact(RegistryKey key, string name, uint type, byte[] bytes)
    {
        var before = Query(key, name);
        if (!before.Matches(type, bytes)) return false;
        key.DeleteValue(name, throwOnMissingValue: true);
        return !Query(key, name).Exists;
    }

    /// <summary>Exact single target adapter for native qualification. Delegates actual
    /// production Read and Write; an independent held existing key checks the expected
    /// state at the boundary. Neither read/write pair is an atomic CAS.</summary>
    [SupportedOSPlatform("windows")]
    private sealed class BoundedWriter(RegistryKey key, WindowsRegistryBackend backend, string name, string target) : IStateBackend
    {
        public ChangeType Type => ChangeType.Registry;
        internal int ApplyWrites { get; private set; }
        internal int RollbackWrites { get; private set; }
        private bool rollbackAuthority;
        public StateValue Read(string requested)
        {
            Check(requested == target, "read-scope");
            try
            {
                var observed = backend.Read(requested);
                if (rollbackAuthority)
                    Check(observed == StateValue.Str(Desired) && Query(key, name).Matches(1, DesiredBytes), "owned-read-drift");
                return observed;
            }
            catch (Exception)
            {
                rollbackAuthority = false;
                throw;
            }
        }
        public void Write(string requested, StateValue value)
        {
            Check(requested == target, "write-scope");
            if (value == StateValue.Str(Desired))
            {
                Check(ApplyWrites == 0 && RollbackWrites == 0 && !Query(key, name).Exists, "write-preflight");
                ApplyWrites++;
                backend.Write(requested, value);
                Check(Query(key, name).Matches(1, DesiredBytes), "write-readback");
                rollbackAuthority = true;
            }
            else if (value == StateValue.Missing)
            {
                bool admitted = rollbackAuthority && ApplyWrites == 1 && RollbackWrites == 0;
                rollbackAuthority = false; // Retire on entry, even if the native query fails.
                RollbackWrites++;
                Check(admitted && Query(key, name).Matches(1, DesiredBytes), "rollback-preflight");
                backend.Write(requested, value);
                Check(!Query(key, name).Exists, "rollback-readback");
            }
            else throw new InvalidOperationException("GPU preference witness failed: write-value");
        }
    }
}
