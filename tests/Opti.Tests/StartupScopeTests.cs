using Opti.Core.Fixes;
using Opti.Core.Profile;
using Opti.Fixes.Backends;
using Opti.Fixes.Journal;
using Opti.Fixes.Services;

namespace Opti.Tests;

public sealed class StartupScopeTests
{
    private const string Root = @"HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\";
    private const string Key = Root + @"Run|Player";
    private const string FolderKey = Root + @"StartupFolder|Player.lnk";
    private static readonly StateValue Disabled = new(true, "Binary", "030000001122334455667788");
    private readonly InMemoryChangeJournal _journal = new();
    private readonly InMemoryBackend _registry = new(ChangeType.Registry);
    private BackendRegistry Backends => new([_registry]);
    private StartupService Service => new(Backends, _journal);
    private static StartupItem Item(string key = Key) => new() { Name = "Player", ApprovedKey = key };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BothDirections_AreIdempotentAndRestoreExactPriorBytes(bool initiallyDisabled)
    {
        var original = initiallyDisabled ? Disabled : StateValue.Missing;
        _registry.Seed(Key, original);
        var item = Item();
        void Set(bool on)
        {
            if (on) Service.Enable(item);
            else Service.Disable(item);
        }

        Set(initiallyDisabled);
        Set(initiallyDisabled);
        Assert.Single(_registry.Writes);
        Assert.Equal(StartupService.SessionId, Assert.Single(_journal.GetSessions()).SessionId);
        var change = Assert.Single(_journal.GetAll());
        Assert.Equal(original, change.Previous);
        Assert.StartsWith(initiallyDisabled ? "02" : "03", _registry.Read(Key).Value);

        Set(!initiallyDisabled);
        Set(!initiallyDisabled);
        Assert.Equal(2, _registry.Writes.Count);
        Assert.Equal(original, _registry.Read(Key));
        Assert.True(Assert.Single(_journal.GetAll()).RolledBack);
    }

    [Fact]
    public void DuplicateDisplayNames_DoNotMixFolderAndRunEntries()
    {
        _registry.Seed(Key, Disabled);
        Service.Disable(Item(FolderKey));
        Assert.Equal(FolderKey, Assert.Single(_registry.Writes).Target);
        Service.Enable(Item(FolderKey));
        Assert.Equal(StateValue.Missing, _registry.Read(FolderKey));
        Assert.Equal(Disabled, _registry.Read(Key));
    }

    [Fact]
    public void CollectorFolderShape_MatchesNameLocationAndFullPathWithoutLaunchingAnything()
    {
        var item = Item(FolderKey);
        item.Location = @"C:\Users\fixture\Startup";
        item.Command = item.Location + @"\Other.lnk";
        Assert.Throws<InvalidOperationException>(() => Service.Disable(item));
        Assert.Empty(_registry.Writes);

        item.Command = item.Location + @"\Player.lnk";
        Service.Disable(item);
        Assert.Equal(FolderKey, Assert.Single(_registry.Writes).Target);
        Service.Enable(item);
        Assert.Equal(StateValue.Missing, _registry.Read(FolderKey));
    }

    [Theory]
    [InlineData(@"HKLM\Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run|Player")]
    [InlineData(@"HKCU\Software\Microsoft\Windows\CurrentVersion\Run|Player")]
    [InlineData(Root + @"Other|Player")]
    [InlineData(Root + @"Run|Other")]
    [InlineData(Root + @"Run|")]
    [InlineData(Root + @"Run|Player|Other")]
    [InlineData(Root + @"StartupFolder|Sub\Player.lnk")]
    [InlineData(Root + "Run|Player\0Other")]
    public void UnrelatedOrAmbiguousTargets_AreRejectedWithoutJournalEntries(string key)
    {
        Assert.Throws<InvalidOperationException>(() => Service.Disable(Item(key)));
        Assert.Throws<InvalidOperationException>(() => Service.Enable(Item(key)));
        Assert.Empty(_journal.GetAll());
        Assert.Empty(_journal.GetSessions());
        Assert.Empty(_registry.Writes);
    }

    [Theory]
    [InlineData("DWord", "1")]
    [InlineData("Binary", "03")]
    [InlineData("Binary", "03000000not-a-valid-flag")]
    [InlineData("Binary", "810000000000000000000000")]
    public void UnknownApprovalData_IsNotOverwritten(string kind, string value)
    {
        _registry.Seed(Key, new StateValue(true, kind, value));
        Assert.Throws<InvalidOperationException>(() => Service.Enable(Item()));
        Assert.Throws<InvalidOperationException>(() => Service.Disable(Item()));
        Assert.Empty(_registry.Writes);
        Assert.Empty(_journal.GetAll());
    }

    [Fact]
    public void ExternalEditWithSameDisabledStatus_IsAConflictAndRemainsRetryable()
    {
        Service.Disable(Item());
        var own = _registry.Read(Key);
        _registry.Seed(Key, Disabled);
        var error = Assert.Throws<InvalidOperationException>(() => Service.Enable(Item()));
        Assert.Contains("измен", error.Message);
        Assert.Equal(Disabled, _registry.Read(Key));
        Assert.Single(_registry.Writes);
        Assert.False(Assert.Single(_journal.GetAll()).RolledBack);

        _registry.Seed(Key, own);
        Service.Enable(Item());
        Assert.True(Assert.Single(_journal.GetAll()).RolledBack);
        Assert.Equal(StateValue.Missing, _registry.Read(Key));
    }

    [Fact]
    public void ToggleOverAnOptimization_PreservesThatSessionsEntryForItsOwnRollback()
    {
        var original = new StateValue(true, "Binary", "060000000000000000000000");
        _registry.Seed(Key, original);
        var planned = new ChangeContext(Backends, _journal, "plan", FixIds.StartupDisable, new SystemProfile())
            .Set(ChangeType.Registry, Key, Disabled)!;
        Service.Enable(Item());
        Assert.False(planned.RolledBack);
        var toggle = Assert.Single(_journal.GetAll(), r => r.SessionId == StartupService.SessionId);
        Assert.Equal(planned.Id, toggle.ParentId);
        Assert.StartsWith("02", _registry.Read(Key).Value);

        Service.Disable(Item());
        Assert.True(toggle.RolledBack);
        Assert.False(planned.RolledBack);
        Assert.Equal(Disabled, _registry.Read(Key));
        Assert.Single(new RollbackService(Backends, _journal).RollbackSession("plan").Restored);
        Assert.Equal(original, _registry.Read(Key));
    }

    [Fact]
    public void DifferentFixCannotBeRolledBackByStartupToggle()
    {
        var prior = new ChangeContext(Backends, _journal, "another", "other-fix", new SystemProfile())
            .Set(ChangeType.Registry, Key, Disabled)!;
        Assert.Throws<InvalidOperationException>(() => Service.Enable(Item()));
        Assert.False(prior.RolledBack);
        Assert.Equal(Disabled, _registry.Read(Key));
        Assert.Single(_registry.Writes);
    }

    [Fact]
    public void AccessDeniedBeforeWrite_CannotBeMistakenForAMissingFlag()
    {
        var backend = new FaultBackend { Deny = true };
        var service = new StartupService(new BackendRegistry([backend]), _journal);
        Assert.Throws<UnauthorizedAccessException>(() => service.Disable(Item()));
        Assert.Empty(_journal.GetSessions());
        Assert.Empty(_journal.GetAll());
        Assert.Equal(0, backend.Writes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UnconfirmedWrite_DoesNotClaimSuccessOrDiscardEvidence(bool enable)
    {
        var backend = new FaultBackend { Current = enable ? Disabled : StateValue.Missing, Ignore = true };
        var service = new StartupService(new BackendRegistry([backend]), _journal);
        var error = Assert.Throws<InvalidOperationException>(() =>
        {
            if (enable) service.Enable(Item());
            else service.Disable(Item());
        });
        Assert.Contains("подтверд", error.Message);
        Assert.Equal(1, backend.Writes);
        Assert.False(Assert.Single(_journal.GetAll()).RolledBack);
    }

    [Fact]
    public void ChangeBetweenInitialReadAndWrite_IsNeverOverwritten()
    {
        var backend = new FaultBackend { ChangedAtRead = 2 };
        var service = new StartupService(new BackendRegistry([backend]), _journal);
        Assert.Throws<ChangeAbortedException>(() => service.Disable(Item()));
        Assert.Equal(Disabled, backend.Current);
        Assert.Equal(0, backend.Writes);
    }

    [Fact]
    public void ReopeningProductionJournal_PreservesTheExactOriginalFlag()
    {
        var dir = Directory.CreateTempSubdirectory("opti-startup-");
        try
        {
            var path = Path.Combine(dir.FullName, "journal.db");
            var original = new StateValue(true, "Binary", "07000000AABBCCDDEEFF0011");
            _registry.Seed(Key, original);
            using (var first = new SqliteChangeJournal(path))
                new StartupService(Backends, first).Enable(Item());
            using (var reopened = new SqliteChangeJournal(path))
            {
                new StartupService(Backends, reopened).Disable(Item());
                var row = Assert.Single(reopened.GetAll());
                Assert.True(row.RolledBack);
                Assert.Equal(original, row.Previous);
                Assert.Equal(original, _registry.Read(Key));
            }
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void RaceDuringUndo_SkippedRecordIsNotReportedAsEnabled()
    {
        var earlier = new StateValue(true, "Binary", "030000000000000000000000");
        var backend = new FaultBackend { Current = earlier, ChangedAtRead = 2 };
        var service = new StartupService(new BackendRegistry([backend]), _journal);
        _journal.Append(new ChangeRecord
        {
            SessionId = StartupService.SessionId, FixId = FixIds.StartupDisable,
            Type = ChangeType.Registry, Target = Key, Before = StateValue.Missing,
            Previous = StateValue.Missing, After = earlier,
        });

        var error = Assert.Throws<InvalidOperationException>(() => service.Enable(Item()));
        Assert.Contains("измен", error.Message);
        Assert.Equal(Disabled, backend.Current);
        Assert.Equal(0, backend.Writes);
        Assert.False(Assert.Single(_journal.GetAll()).RolledBack);
    }

    [Fact]
    public void ReadbackDeniedAfterARealWrite_ReportsUncertaintyAndRetainsUndo()
    {
        var backend = new FaultBackend { DenyAfterWrite = true };
        var service = new StartupService(new BackendRegistry([backend]), _journal);
        var error = Assert.Throws<InvalidOperationException>(() => service.Disable(Item()));
        Assert.Contains("подтверд", error.Message);
        Assert.False(Assert.Single(_journal.GetAll()).RolledBack);
        Assert.Equal(1, backend.Writes);
        backend.DenyAfterWrite = false;
        service.Enable(Item());
        Assert.Equal(StateValue.Missing, backend.Current);
        Assert.True(Assert.Single(_journal.GetAll()).RolledBack);
    }

    private sealed class FaultBackend : IStateBackend
    {
        public ChangeType Type => ChangeType.Registry;
        public StateValue Current { get; set; } = StateValue.Missing;
        public bool Deny { get; init; }
        public bool DenyAfterWrite { get; set; }
        public bool Ignore { get; init; }
        public int ChangedAtRead { get; init; }
        public int Writes { get; private set; }
        private int _reads;
        public StateValue Read(string target)
        {
            if (Deny || DenyAfterWrite && Writes > 0) throw new UnauthorizedAccessException("fixture-read");
            if (++_reads == ChangedAtRead) Current = Disabled;
            return Current;
        }
        public void Write(string target, StateValue value)
        {
            Writes++;
            if (!Ignore) Current = value;
        }
    }
}
