using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;
using Opti.Workflow.Adaptive.EcoQos;
using Metadata = Opti.Tests.WindowsEcoQosHeldPathFixture.Metadata;
using Stage = Opti.Tests.OwnedEcoQosDiagStage;
using Check = Opti.Tests.OwnedEcoQosDiagCheck;
using Kind = Opti.Tests.OwnedEcoQosDiagKind;

namespace Opti.Tests;

// Isolated, private physical-byte witness only. The previous trial factory and its exact
// VerifyActual path remain unchanged. No journal port/fixture escapes; no synthetic journal
// authority is created or published by this route. The two independent native gates are off.
internal sealed partial class WindowsOwnedEcoQosJournalFixture
{
    private static readonly OwnedEcoQosJournalWitnessOnce JournalWitnessOnlyAttempt = new();

    [SupportedOSPlatform("windows")]
    internal static StableOwnedWitnessReceipt RunJournalWitnessOnly(OwnedEcoQosFixtureDiagnostics? diagnostics = null)
    {
        var diag = diagnostics ?? new();
        // This is the only future native entry. A refused, failed or ambiguous admitted
        // physical attempt cannot be repeated within this process.
        if (!JournalWitnessOnlyAttempt.TryClaim(WindowsOwnedEcoQosJournalWitnessGate.Authorized &&
            WindowsOwnedEcoQosStableWitness.NativeObservationEnabled))
        {
            diag.Fail(Stage.Gate, Check.Gate);
            return WindowsOwnedEcoQosStableWitness.Refuse(StableOwnedWitnessRefusal.Unavailable);
        }

        WindowsOwnedEcoQosJournalFixture? fixture = null;
        var receipt = WindowsOwnedEcoQosStableWitness.Refuse(StableOwnedWitnessRefusal.ObservationFailed);
        try
        {
            fixture = CreateJournalWitnessPrivateRoot(diag);
            receipt = fixture.WriteOneFixedWitnessAndAssess();
        }
        catch (Exception ex) when (OrdinaryFailure(ex))
        { diag.Fail(Stage.Journal, Check.Managed, Kind.Managed); }
        finally
        {
            using var cleanup = diag.CleanupScope();
            try { fixture?.Dispose(); } // only close own held objects, leave disposable runner files
            catch (Exception ex) when (OrdinaryFailure(ex))
            {
                diag.Fail(Stage.Cleanup, Check.Managed, Kind.Managed);
                receipt = WindowsOwnedEcoQosStableWitness.Refuse(StableOwnedWitnessRefusal.ObservationFailed);
            }
        }
        return receipt;
    }

    // Private physical root creation, using the existing restricted relative create and
    // exact current-owner DACL checks. No generic journal read, append or memory authority.
    [SupportedOSPlatform("windows")]
    private static WindowsOwnedEcoQosJournalFixture CreateJournalWitnessPrivateRoot(OwnedEcoQosFixtureDiagnostics diag)
    {
        if (!WindowsOwnedEcoQosJournalWitnessGate.Authorized || !WindowsOwnedEcoQosStableWitness.NativeObservationEnabled)
            throw diag.CheckError(Stage.Gate, Check.Gate);
        WindowsEcoQosHeldPathFixture? anchor = null;
        SafeFileHandle? directory = null;
        WindowsOwnedEcoQosJournalFixture? result = null;
        try
        {
            anchor = WindowsEcoQosHeldPathFixture.OpenJournalWitnessRunnerTemp(diag);
            using var identity = WindowsIdentity.GetCurrent();
            SecurityIdentifier owner = identity.User ?? throw diag.CheckError(Stage.Journal, Check.JournalOwner);
            string name = "Opti.EcoQos.witness-" + Guid.NewGuid().ToString("N");
            anchor.Verify();
            directory = CreateRelative(anchor.DirectoryHandle, name, owner, isDirectory: true, diag);
            var meta = WindowsEcoQosHeldPathFixture.Inspect(directory, Path.Combine(anchor.DirectoryPath, name), diag, Stage.Journal);
            if (!meta.Ordinary || !meta.Directory || meta.Identity.Volume != anchor.DirectoryIdentity.Volume ||
                meta.Identity == anchor.DirectoryIdentity)
                throw diag.CheckError(Stage.Journal, Check.RootMetadata);
            if (!PrivateSecurity(directory, owner, true, diag)) throw new IOException("Fixture root custody unavailable.");
            result = new(anchor, directory, meta.Identity, name, owner, diag);
            anchor = null; directory = null;
            result.VerifyRoot();
            if (result.Inventory() is not { Count: <= 2 } inventory ||
                inventory.Values.Any(e => e.Leaf.Kind == WindowsJournalLeafKind.Record))
                throw diag.CheckError(Stage.Journal, Check.EmptyJournal);
            result.VerifyRoot();
            return result;
        }
        catch { diag.Fail(Stage.Journal, Check.Managed, Kind.Managed); result?.Dispose(); throw; }
        finally
        {
            using var cleanup = diag.CleanupScope();
            try { directory?.Dispose(); anchor?.Dispose(); }
            catch (Exception ex) when (OrdinaryFailure(ex)) { diag.Fail(Stage.Cleanup, Check.Managed, Kind.Managed); throw; }
        }
    }

    [SupportedOSPlatform("windows")]
    private StableOwnedWitnessReceipt WriteOneFixedWitnessAndAssess()
    {
        lock (_sync)
        {
            if (_closed || _poisoned || _files.Count != 0 ||
                !WindowsOwnedEcoQosJournalWitnessGate.Authorized || !WindowsOwnedEcoQosStableWitness.NativeObservationEnabled)
            {
                _diag.Fail(Stage.Gate, Check.Gate);
                return WindowsOwnedEcoQosStableWitness.Refuse(StableOwnedWitnessRefusal.Unavailable);
            }
            // No caller-provided record, path, target, phase or setting.
            var row = OwnedEcoQosJournalWitnessFixedRecord.Create();
            const int slot = 1;
            const EcoQosJournalPhase phase = EcoQosJournalPhase.Intent;
            if (row.Slot != slot || row.Phase != phase || row.Bytes.Length != EcoQosJournalCodec.RecordBytes ||
                EcoQosJournalCodec.Decode(row.Bytes) is not { Slot: slot, Phase: phase, Retirement: EcoQosRetirement.None })
                throw _diag.CheckError(Stage.Journal, Check.JournalPolicy);

            SafeFileHandle? file = null;
            FileStream? stream = null;
            try
            {
                VerifyRoot();
                // Recheck the complete empty physical inventory immediately before the sole
                // fixed stage creation; never use the in-memory journal to authorize it.
                if (Inventory() is not { Count: <= 2 } inventory ||
                    inventory.Values.Any(e => e.Leaf.Kind == WindowsJournalLeafKind.Record))
                    throw _diag.CheckError(Stage.Journal, Check.EmptyJournal);
                VerifyRoot();
                byte[] bytes = row.Bytes.ToArray();
                string leaf = EcoQosLeaseJournal.Leaf(slot, phase), stage = leaf + ".pending";
                file = CreateRelative(_directory, stage, _owner, isDirectory: false, _diag);
                var before = WindowsEcoQosHeldPathFixture.Inspect(file, Path.Combine(RootPath, stage), _diag, Stage.Journal);
                if (!ValidRecord(before, 0)) throw _diag.CheckError(Stage.Journal, Check.FileMetadata);
                if (!PrivateSecurity(file, _owner, false, _diag)) throw new IOException("Fixture file custody unavailable.");
                VerifyRoot();
                stream = new FileStream(file, FileAccess.ReadWrite, bufferSize: 1, isAsync: false); file = null;
                try { stream.Write(bytes); }
                catch (Exception ex) when (OrdinaryFailure(ex)) { _diag.Fail(Stage.Journal, Check.FileWrite, Kind.Managed); throw; }
                try { stream.Flush(flushToDisk: true); }
                catch (Exception ex) when (OrdinaryFailure(ex)) { _diag.Fail(Stage.Journal, Check.FileFlush, Kind.Managed); throw; }
                var actual = WindowsEcoQosHeldPathFixture.Inspect(stream.SafeFileHandle, Path.Combine(RootPath, stage), _diag, Stage.Journal);
                if (!ValidRecord(actual, bytes.Length) || actual.Identity != before.Identity)
                    throw _diag.CheckError(Stage.Journal, Check.FileMetadata);
                if (!PrivateSecurity(stream.SafeFileHandle, _owner, false, _diag))
                    throw new IOException("Fixture staging identity unavailable.");
                VerifyRoot();
                var rename = WindowsJournalDirectoryAbi.BuildNoReplaceRenameBuffer(slot, phase) ??
                    throw _diag.CheckError(Stage.Journal, Check.FileRename);
                // Same previously reviewed class-10 ABI; no replacement, other destination
                // or operation. This is physical publication only, not a durable record.
                int status = NtSetInformationFile(stream.SafeFileHandle, out var io, rename, (uint)rename.Length, 10);
                if (status != 0)
                { _diag.Fail(Stage.Journal, Check.FileRename, Kind.NtStatus, unchecked((uint)status)); throw new IOException("Fixture publication unavailable."); }
                if (io.Status != 0)
                { _diag.Fail(Stage.Journal, Check.FileRenameIo, Kind.NtStatus, 0, unchecked((uint)io.Status.ToInt64()), (ulong)io.Information); throw new IOException("Fixture publication unavailable."); }
                var published = WindowsEcoQosHeldPathFixture.Inspect(stream.SafeFileHandle, Path.Combine(RootPath, leaf), _diag, Stage.Journal);
                if (!ValidRecord(published, bytes.Length) || published.Identity != before.Identity)
                    throw _diag.CheckError(Stage.Journal, Check.FileMetadata);
                if (!PrivateSecurity(stream.SafeFileHandle, _owner, false, _diag))
                    throw new IOException("Fixture publication identity unavailable.");
                byte[] read = new byte[bytes.Length];
                WindowsEcoQosHeldPathFixture.ReadExact(stream.SafeFileHandle, read, _diag, Stage.Journal, Check.FileRead);
                if (!CryptographicOperations.FixedTimeEquals(read, bytes))
                    throw _diag.CheckError(Stage.Journal, Check.FileReadback);
                _files.Add(phase, new(stream, published.Identity, bytes)); stream = null;
                var key = new WindowsJournalLeaf(WindowsJournalLeafKind.Record, slot, phase);
                // The exact post-rename held metadata is the publication anchor; no later
                // rebase, no generic journal read/write, no coordinator, no process authority.
                return AssessOwnedStableWitness([row], new Dictionary<WindowsJournalLeaf, Metadata> { [key] = published });
            }
            catch (Exception ex) when (OrdinaryFailure(ex))
            {
                _poisoned = true;
                _diag.Fail(Stage.Journal, Check.Managed, Kind.Managed);
                return WindowsOwnedEcoQosStableWitness.Refuse(StableOwnedWitnessRefusal.ObservationFailed);
            }
            finally
            {
                using var cleanup = _diag.CleanupScope();
                try { stream?.Dispose(); file?.Dispose(); }
                catch (Exception ex) when (OrdinaryFailure(ex)) { _diag.Fail(Stage.Cleanup, Check.Managed, Kind.Managed); throw; }
            }
        }
    }
}
