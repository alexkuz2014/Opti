using Opti.Workflow.Adaptive.EcoQos;
using NativeIdentity = Opti.Tests.WindowsEcoQosHeldPathFixture.FileIdentity;
using Metadata = Opti.Tests.WindowsEcoQosHeldPathFixture.Metadata;

namespace Opti.Tests;

/// <summary>Pure assessment only. Every identity, timestamp, byte and ACL fact is invented;
/// none of these tests call the dormant adapter or emit a native proof marker.</summary>
public sealed class WindowsOwnedEcoQosStableWitnessTests
{
    private static readonly NativeIdentity Root = new(7, 10, 11), Parent = new(7, 12, 13);
    private static readonly WindowsJournalLeaf Self = new(WindowsJournalLeafKind.Self), ParentDot = new(WindowsJournalLeafKind.Parent);
    private sealed class Shape
    {
        internal readonly EcoQosJournalRecord Record = new(1, EcoQosLeaseJournalTests.Intent(), EcoQosJournalPhase.Intent);
        internal readonly List<EcoQosStoredRecord> Rows = [];
        internal readonly List<StableOwnedWitnessRead> Reads = [];
        internal readonly Dictionary<WindowsJournalLeaf, WindowsJournalDirectoryEntry> Before = [], After = [];
        internal bool RootsConfirmed = true;
        internal Shape()
        {
            Both(Self, new(Self, new(Root.Low, Root.High), 0x10, 0, 100, 110, 120));
            Both(ParentDot, new(ParentDot, new(Parent.Low, Parent.High), 0x10, 0, 100, 110, 120));
            Add(Record, new(7, 20, 21));
        }
        internal WindowsJournalLeaf Key => Reads[0].Leaf;
        internal Metadata Held => Reads[0].PublicationMetadata!.Value;
        internal void Both(WindowsJournalLeaf leaf, WindowsJournalDirectoryEntry value) { Before[leaf] = value; After[leaf] = value; }
        internal void Add(EcoQosJournalRecord record, NativeIdentity identity)
        {
            var bytes = EcoQosJournalCodec.Encode(record);
            var held = new Metadata(identity, 0x20, 0, 1, false, false, bytes.Length, 100, 200, 300);
            var leaf = new WindowsJournalLeaf(WindowsJournalLeafKind.Record, record.Slot, record.Phase);
            Both(leaf, new(leaf, new(identity.Low, identity.High), held.Attributes, held.Length, held.Created, held.Written, held.Changed));
            Rows.Add(new(record.Slot, record.Phase, bytes));
            Reads.Add(new(leaf, identity, bytes.ToArray(), held, Points(held), bytes.ToArray(), bytes.ToArray()));
        }
        internal static StableOwnedWitnessPoint[] Points(Metadata held) => [new(held, true), new(held, true), new(held, true), new(held, true)];
        internal void Point(int index, StableOwnedWitnessPoint value)
        {
            var points = Reads[0].Points!.ToArray(); points[index] = value; Reads[0] = Reads[0] with { Points = points };
        }
        internal void ReplaceHeld(Metadata value) => Reads[0] = Reads[0] with { PublicationMetadata = value, Points = Points(value) };
        internal StableOwnedWitnessReceipt Assess(out IReadOnlyDictionary<WindowsJournalLeaf, StableOwnedWitnessSeal>? seals,
            IReadOnlyDictionary<WindowsJournalLeaf, StableOwnedWitnessSeal>? prior = null) =>
            WindowsOwnedEcoQosStableWitness.Assess(RootsConfirmed, Root, Parent, Rows, Before, After, Reads, prior, out seals);
    }
    private static void Refused(StableOwnedWitnessReceipt result, IReadOnlyDictionary<WindowsJournalLeaf, StableOwnedWitnessSeal>? seals,
        StableOwnedWitnessRefusal why, uint? expectedMask = null)
    {
        Assert.Equal(StableOwnedWitnessStatus.Refused, result.Status);
        Assert.Equal(StableOwnedWitnessFreshness.Unknown, result.Freshness);
        Assert.Equal(why, result.Refusal); Assert.Null(result.RecordCount);
        Assert.Null(result.LastWriteMatches); Assert.Null(result.ChangeMatches);
        Assert.Equal(expectedMask, result.ComparisonMask);
        Assert.Null(seals); Assert.False(result.CanPublish); Assert.False(result.NamespaceCrashDurabilityProved);
        Assert.False(StableOwnedChildFixtureAdmission.CanConfirmSyntheticReceipt(result, 1, 0));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public void StableSameHeldBytesMayHaveOnlyCrossViewTimestampFreshnessUnknown(bool writeMatches, bool changeMatches)
    {
        var f = new Shape();
        f.Both(f.Key, f.Before[f.Key] with { LastWriteTime = writeMatches ? f.Held.Written : 199,
            ChangeTime = changeMatches ? f.Held.Changed : 299 });
        var result = f.Assess(out var seals);
        Assert.Equal(StableOwnedWitnessStatus.StableCurrentBytes, result.Status);
        Assert.Equal(writeMatches && changeMatches ? StableOwnedWitnessFreshness.CrossViewMatched :
            StableOwnedWitnessFreshness.CrossViewTimestampFreshnessUnknown, result.Freshness);
        Assert.Equal(StableOwnedWitnessRefusal.None, result.Refusal);
        Assert.Equal(1, result.RecordCount); Assert.Equal(writeMatches, result.LastWriteMatches); Assert.Equal(changeMatches, result.ChangeMatches);
        Assert.Equal((writeMatches ? 0u : 0x0800u) | (changeMatches ? 0u : 0x1000u), result.ComparisonMask);
        Assert.Single(seals!); Assert.False(result.CanPublish); Assert.False(result.NamespaceCrashDurabilityProved);
        // Descriptive freshness accepts both time bits; the separate held-child synthetic
        // authority remains narrowed to the exact observed ChangeTime-only #28 shape.
        Assert.Equal(writeMatches, StableOwnedChildFixtureAdmission.CanConfirmSyntheticReceipt(result, 1, seals!.Count));
        Assert.False(StableOwnedChildFixtureAdmission.CanConfirmSyntheticReceipt(result, 1, 0));
        Assert.False(WindowsOwnedEcoQosStableWitness.NativeObservationEnabled);
        // Exact same observation can be assessed again, never by rebasing a seal.
        Assert.Equal(result, f.Assess(out _, seals));
    }

    [Theory]
    [InlineData("wrong-id", "DirectoryBinding")]
    [InlineData("wrong-size", "DirectoryBinding")]
    [InlineData("wrong-attributes", "DirectoryBinding")]
    [InlineData("wrong-creation", "DirectoryBinding")]
    [InlineData("unknown-list-time", "DirectoryBinding")]
    [InlineData("held-owner-handle", "HeldMetadataUnconfirmed")]
    [InlineData("held-link", "HeldMetadataUnconfirmed")]
    [InlineData("held-reparse", "HeldMetadataUnconfirmed")]
    [InlineData("held-delete", "HeldMetadataUnconfirmed")]
    [InlineData("held-size", "HeldMetadataUnconfirmed")]
    [InlineData("held-unknown-time", "HeldMetadataUnconfirmed")]
    [InlineData("held-time-drift", "HeldMetadataDrift")]
    [InlineData("publication-drift", "HeldMetadataDrift")]
    [InlineData("acl-failed", "AclUnconfirmed")]
    [InlineData("acl-unknown", "AclUnconfirmed")]
    [InlineData("held-point-missing", "HeldMetadataUnconfirmed")]
    [InlineData("first-byte-drift", "ExpectedBytesMismatch")]
    [InlineData("second-byte-drift", "ExpectedBytesMismatch")]
    [InlineData("owned-byte-drift", "ExpectedBytesMismatch")]
    [InlineData("list-time-drift", "DirectoryDrift")]
    [InlineData("dot-time-drift", "DirectoryDrift")]
    [InlineData("extra-record", "RecordSet")]
    [InlineData("roots-unknown", "RootUnconfirmed")]
    public void AnyOtherObservedMismatchOrUnknownRefusesEvenWithEqualCurrentBytes(string kind, string expectedRefusal)
    {
        var f = new Shape(); var listing = f.Before[f.Key]; var held = f.Held;
        switch (kind)
        {
            case "wrong-id": f.Both(f.Key, listing with { FileId = new(80, 81) }); break;
            case "wrong-size": f.Both(f.Key, listing with { Length = listing.Length + 1 }); break;
            case "wrong-attributes": f.Both(f.Key, listing with { Attributes = 0x80 }); break;
            case "wrong-creation": f.Both(f.Key, listing with { CreationTime = 99 }); break;
            case "unknown-list-time": f.Both(f.Key, listing with { ChangeTime = 0 }); break;
            case "held-owner-handle": f.Reads[0] = f.Reads[0] with { OpenedIdentity = new(7, 80, 81) }; break;
            case "held-link": f.ReplaceHeld(held with { Links = 2 }); break;
            case "held-reparse": f.ReplaceHeld(held with { ReparseTag = 1 }); break;
            case "held-delete": f.ReplaceHeld(held with { DeletePending = true }); break;
            case "held-size": f.ReplaceHeld(held with { Length = held.Length - 1 }); break;
            case "held-unknown-time": f.ReplaceHeld(held with { Written = 0 }); break;
            case "held-time-drift": f.Point(2, new(held with { Changed = 301 }, true)); break;
            case "publication-drift": f.Reads[0] = f.Reads[0] with { PublicationMetadata = held with { Written = 199 } }; break;
            case "acl-failed": f.Point(3, new(held, false)); break;
            case "acl-unknown": f.Point(1, new(held, null)); break;
            case "held-point-missing": f.Point(3, new(null, true)); break;
            case "first-byte-drift": f.Reads[0].FirstBytes![0] ^= 1; break;
            case "second-byte-drift": f.Reads[0].SecondBytes![0] ^= 1; break;
            case "owned-byte-drift": f.Reads[0].OwnedBytes[0] ^= 1; break;
            case "list-time-drift": f.After[f.Key] = listing with { LastWriteTime = 199 }; break;
            case "dot-time-drift": f.After[Self] = f.Before[Self] with { ChangeTime = 121 }; break;
            case "extra-record":
                var extra = new WindowsJournalLeaf(WindowsJournalLeafKind.Record, 1, EcoQosJournalPhase.Applied);
                f.Both(extra, listing with { Leaf = extra, FileId = new(90, 91) }); break;
            case "roots-unknown": f.RootsConfirmed = false; break;
            default: throw new InvalidOperationException("Unknown synthetic witness case.");
        }
        uint? expectedMask = kind switch
        {
            "wrong-id" => 0x0080u, "wrong-attributes" => 0x0100u, "wrong-size" => 0x0200u,
            "wrong-creation" => 0x0400u, _ => null
        };
        Refused(f.Assess(out var seals), seals, Enum.Parse<StableOwnedWitnessRefusal>(expectedRefusal), expectedMask);
    }

    [Fact]
    public void IncompleteInventoryOrMixedRecordSnapshotsNeverBecomeEvidence()
    {
        var f = new Shape();
        Refused(WindowsOwnedEcoQosStableWitness.Assess(true, Root, Parent, f.Rows, f.Before, null, f.Reads, null, out var missing),
            missing, StableOwnedWitnessRefusal.InventoryIncomplete);
        f.Add(f.Record with { Phase = EcoQosJournalPhase.Applied }, new(7, 22, 23));
        Assert.Equal(StableOwnedWitnessStatus.StableCurrentBytes, f.Assess(out var both).Status);
        Assert.Equal(2, both!.Count);
        // One listing and read from different file snapshots / logical records must refuse.
        f.Reads[1] = f.Reads[0] with { Leaf = f.Reads[1].Leaf };
        Refused(f.Assess(out var mixed), mixed, StableOwnedWitnessRefusal.ExpectedBytesMismatch);
    }

    [Fact]
    public void AcquiredStableCrossViewRefusalReportsExactCombinedNonTimeAndTimeBits()
    {
        var f = new Shape(); var listed = f.Before[f.Key];
        f.Both(f.Key, listed with { FileId = new(80, 81), Attributes = 0x80,
            Length = listed.Length + 1, CreationTime = 99, LastWriteTime = 199, ChangeTime = 299 });
        Refused(f.Assess(out var seals), seals, StableOwnedWitnessRefusal.DirectoryBinding, 0x1f80u);
    }

    [Theory]
    [InlineData("acl", "AclUnconfirmed")]
    [InlineData("held-drift", "HeldMetadataDrift")]
    [InlineData("listing-drift", "DirectoryDrift")]
    [InlineData("bytes", "ExpectedBytesMismatch")]
    [InlineData("unknown-time", "DirectoryBinding")]
    public void UnconfirmedOrDriftingObservationCannotEmitComparisonMaskEvenWithCrossViewDifference(string kind, string reason)
    {
        var f = new Shape(); var listed = f.Before[f.Key]; var held = f.Held;
        f.Both(f.Key, listed with { FileId = new(80, 81), LastWriteTime = 199 });
        switch (kind)
        {
            case "acl": f.Point(3, new(held, null)); break;
            case "held-drift": f.Point(2, new(held with { Changed = 301 }, true)); break;
            case "listing-drift": f.After[f.Key] = f.After[f.Key] with { ChangeTime = 301 }; break;
            case "bytes": f.Reads[0].SecondBytes![0] ^= 1; break;
            case "unknown-time": f.Both(f.Key, f.Before[f.Key] with { ChangeTime = 0 }); break;
            default: throw new InvalidOperationException("Unknown synthetic witness case.");
        }
        Refused(f.Assess(out var seals), seals, Enum.Parse<StableOwnedWitnessRefusal>(reason));
    }

    [Fact]
    public void MaskIsUnknownIfEvenOneRecordOfTheCompleteSetHasUnverifiedEvidence()
    {
        var f = new Shape();
        f.Add(f.Record with { Phase = EcoQosJournalPhase.Applied }, new(7, 22, 23));
        f.Both(f.Key, f.Before[f.Key] with { FileId = new(80, 81) });
        f.Reads[1].SecondBytes![0] ^= 1;
        Refused(f.Assess(out var seals), seals, StableOwnedWitnessRefusal.ExpectedBytesMismatch);
    }

    [Fact]
    public void PriorSealsCannotBeRebasedOnMetadataCatchupOrNewOwnerBytes()
    {
        var f = new Shape(); var listed = f.Before[f.Key];
        f.Both(f.Key, listed with { ChangeTime = 299 });
        Assert.Equal(StableOwnedWitnessFreshness.CrossViewTimestampFreshnessUnknown, f.Assess(out var prior).Freshness);
        // Even a plausible catch-up to the held ChangeTime changes the sealed directory view.
        f.Both(f.Key, listed);
        Refused(f.Assess(out var catchup, prior), catchup, StableOwnedWitnessRefusal.PriorSealDrift);
        f.Both(f.Key, listed with { ChangeTime = 299 });
        var newHeld = f.Held with { Written = 201, Changed = 301 };
        // Do not let a later caller rebase the publication metadata even if all current readings agree.
        f.ReplaceHeld(newHeld); f.Both(f.Key, listed with { LastWriteTime = 201, ChangeTime = 301 });
        Refused(f.Assess(out var rebased, prior), rebased, StableOwnedWitnessRefusal.PriorSealDrift);
        // Also reject another correctly encoded row with matching current bytes but not the old digest.
        f.ReplaceHeld(newHeld with { Written = 200, Changed = 300 }); f.Both(f.Key, listed with { ChangeTime = 299 });
        var changed = EcoQosJournalCodec.Encode(f.Record with { Intent = EcoQosLeaseJournalTests.Intent() });
        f.Rows[0] = new(1, EcoQosJournalPhase.Intent, changed);
        f.Reads[0] = f.Reads[0] with { OwnedBytes = changed.ToArray(), FirstBytes = changed.ToArray(), SecondBytes = changed.ToArray() };
        Refused(f.Assess(out var newBytes, prior), newBytes, StableOwnedWitnessRefusal.PriorSealDrift);
    }

    [Fact]
    public void AppendKeepsPriorRecordSealsButMissingEarlierRecordRefuses()
    {
        var f = new Shape(); Assert.Equal(StableOwnedWitnessStatus.StableCurrentBytes, f.Assess(out var one).Status);
        f.Add(f.Record with { Phase = EcoQosJournalPhase.Applied }, new(7, 22, 23));
        // An intentional append may change directory-dot timestamps across separate brackets, but
        // both scans within the new bracket must agree and prior record seals must remain exact.
        f.Both(Self, f.Before[Self] with { ChangeTime = 121 });
        Assert.Equal(StableOwnedWitnessStatus.StableCurrentBytes, f.Assess(out var two, one).Status);
        Assert.Equal(2, two!.Count);
        var removed = f.Reads[1].Leaf; f.Rows.RemoveAt(1); f.Reads.RemoveAt(1); f.Before.Remove(removed); f.After.Remove(removed);
        Refused(f.Assess(out var disappeared, two), disappeared, StableOwnedWitnessRefusal.PriorSealDrift);
    }
}
