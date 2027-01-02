using Opti.Analysis;
using Opti.Core.Fixes;
using Opti.Core.Strategy;
using Opti.Fixes.Backends;
using Opti.Fixes.Catalog;
using Opti.Fixes.Journal;
using Opti.Fixes.Services;
using Opti.ViewModels;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class HistoryHistoricalReadbackFactsTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("opti-history-receipt-facts-").FullName;
    public void Dispose()=>Directory.Delete(root,true);
    private const string PrivateMarker="PRIVATE-PATH-AND-CUSTOM-FIX-CANARY";
    private sealed class NoSettingAccess : IBackendRegistry
    {
        public int Accesses { get; private set; }
        public IStateBackend Get(ChangeType type)
        {
            Accesses++;
            throw new InvalidOperationException("History may not read or write settings.");
        }
    }

    [Fact]
    public void ReopenedSqliteHistoryShowsOnlyHistoricalKnownFactsWithoutSettingAccess()
    {
        string database=Path.Combine(root,"history.db");
        string gameMode=Targets.Reg(@"HKCU\Software\Microsoft\GameBar","AutoGameModeEnabled");
        string appliedId;
        using (var journal=new SqliteChangeJournal(database))
        {
            var host=new ViewModelTests.FakeServices(root,"desktop-rtx",_=>16,journal:journal);
            host.Profile.Os.Build=22621;
            host.Profile.Graphics.GameModeEnabled=false;
            host.Map[ChangeType.Registry].Seed(gameMode,StateValue.DWord(0));
            var applied=host.Workflow.StartSession(SystemAnalyzer.FromProfile(host.Profile),UserGoal.Smoothness);
            appliedId=applied.Id;
            var result=host.Workflow.Apply(applied,[new GameModeOnFix()]);
            Assert.Equal(FixOutcome.Applied,Assert.Single(result.Results).Outcome);
            var verified=Assert.Single(journal.GetAll());
            Assert.Equal<ChangeReadbackEvidence?>(ChangeReadbackEvidence.Verified,journal.GetReadbackEvidence(verified));
            // An unverified later fixture layer and a retired earlier layer do not
            // erase the earlier persisted marker or prove current settings.
            var later=new TuneSession { Id="later", Stage=SessionStage.Applied, AppliedAt=DateTimeOffset.UtcNow };
            host.Workflow.Store.Save(later);
            new ChangeContext(host.Workflow.BackendsForRollback,journal,later.Id,FixIds.GameModeOn,host.Profile)
                .Set(ChangeType.Registry,gameMode,StateValue.DWord(0));
            journal.MarkRolledBack(verified.Id,DateTimeOffset.UtcNow);
            journal.Append(new ChangeRecord { SessionId=later.Id,FixId=PrivateMarker,Type=ChangeType.Registry,
                Target=PrivateMarker,Before=StateValue.Missing,After=StateValue.Str(PrivateMarker),Previous=StateValue.Missing });
            var claims=new TuneSession { Id="claim-only",Stage=SessionStage.Applied,AppliedAt=DateTimeOffset.UtcNow,
                MonitoringReviewOnly=true,BrainReviewOnly=true,AppliedFixIds=[FixIds.GpuPrefDgpu],SelectedFixIds=[FixIds.GpuPrefDgpu] };
            host.Workflow.Store.Save(claims);
            var unfinished=new TuneSession { Id="unfinished",Stage=SessionStage.Applied,AppliedAt=DateTimeOffset.UtcNow,
                AppliedFixIds=[FixIds.GameModeOn] };
            host.Workflow.Store.Save(unfinished);
            File.WriteAllText(host.Workflow.Store.PathOf(unfinished.Id)+".tmp","synthetic unfinished fixture");
        }
        using var reopened=new SqliteChangeJournal(database);
        var guard=new NoSettingAccess();
        var restored=new ViewModelTests.FakeServices(root,"desktop-rtx",_=>throw new InvalidOperationException("History may not benchmark"),
            workflowBackends:guard,journal:reopened);
        restored.Confirm=(_,_)=>throw new InvalidOperationException("History view may not request a setting change");
        var main=new MainViewModel(restored);
        try
        {
            main.Navigate(main.History);
            Assert.Equal(0,guard.Accesses);
            Assert.Equal(4,main.History.Sessions.Count);
            var old=Assert.Single(main.History.Sessions,x=>x.Session.Id==appliedId);
            var fact=Assert.Single(old.HistoricalActions);
            Assert.Equal(new GameModeOnFix().Title,fact.Title);
            Assert.Equal(1,fact.JournalRows);
            Assert.Equal(1,fact.RetiredRows);
            Assert.Equal(1,fact.VerifiedAtOriginalWriteRows);
            Assert.True(fact.SavedAppliedClaim);
            Assert.Contains("1 из 1",old.HistoricalReadbackText);
            Assert.Contains("Текущее состояние и эффект не проверены",old.HistoricalReadbackText);
            Assert.False(old.CanRollback);
            var later=Assert.Single(main.History.Sessions,x=>x.Session.Id=="later");
            Assert.Equal(1,Assert.Single(later.HistoricalActions).JournalRows);
            Assert.Equal(0,later.HistoricalVerifiedAtOriginalWriteRows);
            Assert.Equal(1,later.HistoricalUnlabelledRows);
            Assert.Contains("без отметки (неизвестно): 2",later.HistoricalReadbackText);
            Assert.DoesNotContain(PrivateMarker,later.HistoricalActionsText);
            Assert.DoesNotContain(PrivateMarker,later.HistoricalReadbackText);
            Assert.True(later.CanRollback);
            var claim=Assert.Single(main.History.Sessions,x=>x.Session.Id=="claim-only");
            var claimed=Assert.Single(claim.HistoricalActions);
            Assert.Equal("Предпочтение видеокарты",claimed.Title);
            Assert.Equal(0,claimed.JournalRows);
            Assert.True(claimed.SavedAppliedClaim);
            Assert.Contains("записей журнала нет",claim.HistoricalActionsText);
            Assert.Contains("повторное чтение неизвестно",claim.HistoricalReadbackText);
            var pending=Assert.Single(main.History.Sessions,x=>x.Session.Id=="unfinished");
            Assert.True(pending.IsUnresolved);
            Assert.Empty(pending.HistoricalActions);
            Assert.Null(pending.HistoricalActionsText);
            Assert.Null(pending.HistoricalReadbackText);
            Assert.False(pending.CanRollback);
            Assert.All(restored.Map.Values,b=>Assert.Empty(b.Writes));
            Assert.False(restored.Restarted);
            Assert.Empty(restored.Opened);
            Assert.Equal(3,reopened.GetAll().Count);
            Assert.Equal(2,main.History.PendingCount);
        }
        finally { main.QuickMonitor.Shutdown(); }
    }

    [Fact]
    public void JournalWithoutHistoricalMarkerKeepsLegacyEvidenceUnknownAndNamesOnlyKnownFixes()
    {
        var session=new TuneSession { Id="fallback",Stage=SessionStage.Applied,AppliedFixIds=[FixIds.GameModeOn] };
        var item=SessionItem.From(session,[new ChangeRecord { Id=1,SessionId=session.Id,FixId=FixIds.GameModeOn,
            Type=ChangeType.Registry,Target=PrivateMarker,Before=StateValue.Missing,After=StateValue.DWord(1) }]);
        Assert.Equal(0,item.HistoricalVerifiedAtOriginalWriteRows);
        Assert.True(Assert.Single(item.HistoricalActions).SavedAppliedClaim);
        Assert.Contains("без отметки (неизвестно): 1",item.HistoricalReadbackText);
        Assert.DoesNotContain(PrivateMarker,item.HistoricalActionsText);
        Assert.DoesNotContain("подтверждено",item.HistoricalReadbackText);
    }
}
