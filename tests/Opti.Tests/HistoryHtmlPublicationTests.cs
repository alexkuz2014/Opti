using Opti.ViewModels;
using Opti.Core.Fixes;
using Opti.Fixes.Journal;
using Opti.Workflow;
using Opti.Workflow.Reports;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class HistoryHtmlPublicationTests : IDisposable
{
    private const string Id = "private-session";
    private const string Old = "previous complete report";
    private const string Note = "запись для локального отчёта";
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("opti-history-html-");
    private readonly ViewModelTests.FakeServices _services;
    private readonly MainViewModel _main;
    private string Reports => _services.ReportsDir;
    private string PathOfReport => Path.Combine(Reports, $"report-{Id}.html");

    public HistoryHtmlPublicationTests()
    {
        _services = new(_dir.FullName, "desktop-rtx", _ => 8);
        _services.Workflow.Store.Save(new TuneSession { Id = Id, Notes = [Note] });
        _main = new MainViewModel(_services);
        _main.Navigate(_main.History);
    }

    public void Dispose() => _dir.Delete(recursive: true);

    private void Open()
    {
        var history = _main.History;
        var row = Assert.Single(history.Sessions);
        Assert.True(history.OpenReportCommand.CanExecute(row));
        history.OpenReportCommand.Execute(row);
    }

    private void AssertPublished()
    {
        Assert.Equal(PathOfReport, Assert.Single(_services.Opened));
        var html = File.ReadAllText(PathOfReport);
        Assert.StartsWith("<!doctype html>", html);
        Assert.Contains(Note, html);
        Assert.DoesNotContain("Сохранённые действия и отметки чтения",html);
        Assert.EndsWith("</html>", html);
        Assert.Empty(_services.Journal.GetAll());
    }

    private void AssertRejected()
    {
        Assert.Empty(_services.Opened);
        Assert.Equal(Palette.Bad, _main.ToastColor);
        Assert.Contains("Не удалось открыть отчёт", _main.Toast);
        Assert.DoesNotContain(Id, _main.Toast);
        Assert.DoesNotContain(_dir.FullName, _main.Toast);
        Assert.Empty(_services.Journal.GetAll());
    }

    [Fact]
    public void BrainHistoryDefaultHtmlHidesExactGpuPathButPreservesJournalOwnership()
    {
        const string privateTarget = @"HKCU\Software\Microsoft\DirectX\UserGpuPreferences|D:\PRIVATE-GAME\game.exe";
        var prior = _services.Workflow.Store.Load(Id)!;
        var s = new TuneSession { Id = "brain-private-session", CreatedAt = prior.CreatedAt, Notes = [Note],
            BrainReviewOnly = true, MonitoringReviewOnly = true };
        _services.Workflow.Store.Save(s);
        _services.Journal.Append(new ChangeRecord { FixId = FixIds.GpuPrefDgpu, SessionId = s.Id,
            Type = ChangeType.Registry, Target = privateTarget, Before = StateValue.Missing,
            Previous = StateValue.Missing, After = StateValue.Str("GpuPreference=2;") });
        _main.History.RefreshCommand.Execute(null);
        var row = Assert.Single(_main.History.Sessions, x => x.Session.Id == s.Id);
        _main.History.OpenReportCommand.Execute(row);
        var html = File.ReadAllText(Path.Combine(Reports, $"report-{s.Id}.html"));
        Assert.Contains("сокращённая версия", html);
        Assert.Contains("Записей об изменениях: 1", html);
        // An in-memory/unsupported marker provider must not mint a persisted-history section.
        Assert.DoesNotContain("Сохранённые действия и отметки чтения",html);
        Assert.DoesNotContain("PRIVATE-GAME", html);
        Assert.DoesNotContain(Note, html);
        Assert.Equal(privateTarget, Assert.Single(_services.Journal.GetAll()).Target);
    }

    [Fact]
    public void BrainHistoryHtmlUsesFreshPairedSqliteMarksAndNeverExposesNamesOfTargetsOrForeignRows()
    {
        const string privateOwner="PRIVATE-HISTORY-OWNER";
        const string privateTarget="PRIVATE-GAME-EXECUTABLE-PATH";
        const string privateClaim="PRIVATE-CUSTOM-FIX-NAME";
        const string privateNote="PRIVATE-COLLECTOR-NOTE";
        string root=Directory.CreateDirectory(Path.Combine(_dir.FullName,"brain-sqlite")).FullName;
        string database=Path.Combine(root,"journal.db");
        static ChangeRecord Row(string owner,string id,string target) => new()
        {
            SessionId=owner,FixId=id,Type=ChangeType.Registry,Target=target,
            Before=StateValue.Missing,Previous=StateValue.Missing,After=StateValue.Str("PRIVATE-VALUE")
        };
        using (var journal=new SqliteChangeJournal(database))
        {
            var host=new ViewModelTests.FakeServices(root,"desktop-rtx",_=>16,journal:journal);
            host.Workflow.Store.Save(new TuneSession { Id=privateOwner,Stage=SessionStage.Applied,AppliedAt=DateTimeOffset.UtcNow,
                BrainReviewOnly=true,MonitoringReviewOnly=true,AppliedFixIds=[FixIds.GameModeOn,FixIds.GpuPrefDgpu,privateClaim],Notes=[privateNote] });
            long first=journal.Append(Row(privateOwner,FixIds.GameModeOn,privateTarget+"-first"));
            var fixture=Assert.Single(journal.GetAll(),r=>r.Id==first);
            // A synthetic exact observed value exercises the persistent marker API, not a native setting test.
            Assert.True(journal.TryMarkVerifiedReadback(fixture,fixture.After));
            journal.MarkRolledBack(first,DateTimeOffset.UtcNow);
            journal.Append(Row(privateOwner,FixIds.GameModeOn,privateTarget+"-second"));
            journal.Append(Row(privateOwner,FixIds.GpuPrefDgpu,privateTarget));
            journal.Append(Row(privateOwner,privateClaim,privateTarget+"-custom"));
            journal.Append(Row("foreign-private-owner",FixIds.GameModeOn,"FOREIGN-PRIVATE-TARGET"));
        }
        using var reopened=new SqliteChangeJournal(database);
        var restored=new ViewModelTests.FakeServices(root,"desktop-rtx",_=>throw new InvalidOperationException("History may not benchmark"),journal:reopened);
        restored.Confirm=(_,_)=>throw new InvalidOperationException("History may not change settings");
        var main=new MainViewModel(restored);
        try
        {
            main.Navigate(main.History);
            var card=Assert.Single(main.History.Sessions,x=>x.Session.Id==privateOwner);
            Assert.Equal(4,card.PendingCount+card.RemovedCount);
            // History report must read the new paired snapshot, not copy facts from this older displayed card.
            reopened.Append(Row(privateOwner,FixIds.DisplayMaxHz,privateTarget+"-new"));
            main.History.OpenReportCommand.Execute(card);
            string report=Path.Combine(restored.ReportsDir,$"report-{privateOwner}.html");
            Assert.Equal(report,Assert.Single(restored.Opened));
            string html=File.ReadAllText(report);
            Assert.Contains("Записей об изменениях: 5",html);
            Assert.Contains("Сохранённые действия и отметки чтения",html);
            Assert.Contains("Сохранённых записей: 5. Снято с учёта: 1",html);
            Assert.Contains("Отметок чтения при применении: 1 из 5. Без отметки (неизвестно): 4",html);
            Assert.Contains("<tr><th>Игровой режим Windows</th><td>2</td><td>1</td><td>1</td><td>1</td><td>да</td></tr>",html);
            Assert.Contains("<tr><th>Предпочтение видеокарты</th><td>1</td><td>0</td><td>0</td><td>1</td><td>да</td></tr>",html);
            Assert.Contains("Без распознанных названий: записей 1, отметок сессии 1",html);
            Assert.Contains("Текущее состояние и эффект не проверены",html);
            foreach(var secret in new[]{privateOwner,privateTarget,privateClaim,privateNote,"PRIVATE-VALUE","FOREIGN-PRIVATE-TARGET"})
                Assert.DoesNotContain(secret,html,StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("<script",html,StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("href=",html,StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Настройки подтверждены",html);
            Assert.All(restored.Map.Values,b=>Assert.Empty(b.Writes));
            Assert.False(restored.Restarted);
            Assert.Equal(6,reopened.GetAll().Count);
            // An unrelated unfinished save no longer qualifies the optional named facts,
            // but the existing selected-owner redacted report can still be generated.
            string unrelatedPending=restored.Workflow.Store.PathOf("other-unfinished")+".tmp";
            File.WriteAllText(unrelatedPending,"synthetic unfinished");
            main.History.OpenReportCommand.Execute(card);
            html=File.ReadAllText(report);
            Assert.Contains("сокращённая версия",html);
            Assert.DoesNotContain("Сохранённые действия и отметки чтения",html);
            Assert.Equal(2,restored.Opened.Count);
            File.Delete(unrelatedPending); // only this fixture's own temporary marker
            // A selected owner with a new unfinished save already fails the existing
            // Current/Load guard: neither publish nor open even a stale report.
            File.WriteAllText(restored.Workflow.Store.PathOf(privateOwner)+".tmp","synthetic selected unfinished");
            main.History.OpenReportCommand.Execute(card);
            Assert.Equal(2,restored.Opened.Count);
            Assert.Equal(html,File.ReadAllText(report));
            Assert.Contains("Не удалось открыть отчёт",main.Toast);
            Assert.All(restored.Map.Values,b=>Assert.Empty(b.Writes));
        }
        finally { main.QuickMonitor.Shutdown(); }
    }

    [Theory]
    [InlineData("collision")]
    [InlineData("wrong-fix")]
    [InlineData("duplicate-child")]
    [InlineData("incomplete")]
    [InlineData("qualified")]
    public void BrainHistoryNamedFactsRequireCompleteUniqueExactDeclaredOwner(string scenario)
    {
        string root=Directory.CreateDirectory(Path.Combine(_dir.FullName,"owner-attribution")).FullName;
        using var journal=new SqliteChangeJournal(Path.Combine(root,"journal.db"));
        var services=new ViewModelTests.FakeServices(root,"desktop-rtx",_=>throw new InvalidOperationException("No benchmark"),journal:journal);
        services.Confirm=(_,_)=>throw new InvalidOperationException("No setting change");
        var owner=new TuneSession { Id="synthetic-brain-owner",BrainReviewOnly=true,MonitoringReviewOnly=true,
            Stage=SessionStage.Applied,AppliedFixIds=[FixIds.GameModeOn],
            AbTests=[new AbTestRecord { FixId=FixIds.GameModeOn }] };
        if(scenario=="duplicate-child") owner.AbTests.Add(new AbTestRecord { FixId=FixIds.GameModeOn });
        services.Workflow.Store.Save(owner);
        var childId=TuneWorkflow.AbSessionId(owner,owner.AbTests[0]);
        long id=journal.Append(new ChangeRecord { SessionId=childId,
            FixId=scenario=="wrong-fix" ? FixIds.GpuPrefDgpu : FixIds.GameModeOn,Type=ChangeType.Registry,
            Target="PRIVATE-CHILD-TARGET",Before=StateValue.Missing,Previous=StateValue.Missing,After=StateValue.DWord(1) });
        var row=Assert.Single(journal.GetAll(),r=>r.Id==id);
        Assert.True(journal.TryMarkVerifiedReadback(row,row.After));
        var main=new MainViewModel(services);
        try
        {
            main.Navigate(main.History);
            var card=Assert.Single(main.History.Sessions,s=>s.Session.Id==owner.Id);
            // Added after the displayed card: report qualification must use fresh complete inventory.
            if(scenario=="collision") services.Workflow.Store.Save(new TuneSession { Id=childId,Stage=SessionStage.Applied });
            if(scenario=="incomplete") File.WriteAllText(services.Workflow.Store.PathOf("broken-owner"),"malformed");
            main.History.OpenReportCommand.Execute(card);
            string html=File.ReadAllText(Assert.Single(services.Opened));
            Assert.Contains("сокращённая версия",html);
            if(scenario=="qualified")
            {
                Assert.Contains("Сохранённые действия и отметки чтения",html);
                Assert.Contains("Отметок чтения при применении: 1 из 1",html);
            }
            else
            {
                Assert.DoesNotContain("Сохранённые действия и отметки чтения",html);
                Assert.DoesNotContain("Отметок чтения при применении:",html);
            }
            Assert.DoesNotContain("PRIVATE-CHILD-TARGET",html);
            Assert.All(services.Map.Values,b=>Assert.Empty(b.Writes));
            Assert.Equal(1,journal.GetAll().Count);
        }
        finally { main.QuickMonitor.Shutdown(); }
    }

    [Fact]
    public void HistoricalProjectionRejectsAnotherOwnerListOrObservedRowChangeAndOrdinaryFullReportIgnoresIt()
    {
        var owner=new TuneSession { Id="synthetic-brain",BrainReviewOnly=true,MonitoringReviewOnly=true,AppliedFixIds=[FixIds.GameModeOn] };
        var row=new ChangeRecord { Id=7,SessionId=owner.Id,FixId=FixIds.GameModeOn,Type=ChangeType.Registry,
            Target="PRIVATE-SYNTHETIC-TARGET",Before=StateValue.Missing,After=StateValue.DWord(1) };
        IReadOnlyList<ChangeRecord> changes=Array.AsReadOnly(new[]{row});
        var projection=Assert.IsType<HistoricalActionReport>(HistoricalActionReport.Capture(owner,
            [new(row,HistoricalReadbackMark.VerifiedAtOriginalWrite)],changes,[owner]));
        string Build(TuneSession session,IReadOnlyList<ChangeRecord> records,bool redacted)=>HtmlReport.Build(new ReportData
            {Session=session,Changes=records,HistoricalActions=projection,RedactPersonalData=redacted});
        Assert.Contains("Сохранённые действия и отметки чтения",Build(owner,changes,true));
        Assert.DoesNotContain("Сохранённые действия и отметки чтения",Build(owner,changes.ToArray(),true));
        Assert.DoesNotContain("Сохранённые действия и отметки чтения",Build(new TuneSession { Id=owner.Id,BrainReviewOnly=true,MonitoringReviewOnly=true },changes,true));
        Assert.DoesNotContain("Сохранённые действия и отметки чтения",Build(owner,changes,false));
        row.RolledBack=true;
        Assert.DoesNotContain("Сохранённые действия и отметки чтения",Build(owner,changes,true));
    }

    [Fact]
    public void FirstOpenPublishesOnlyTheDisclosedFullReport()
    {
        Open();
        AssertPublished();
        Assert.Equal(PathOfReport, Assert.Single(Directory.GetFileSystemEntries(Reports)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReplacementNeverTruncatesAnExistingReaderOrChangesOtherExports(bool shareDelete)
    {
        var share = Directory.CreateDirectory(Path.Combine(Reports, "share"));
        var copy = Path.Combine(share.FullName, "Opti-summary.html");
        File.WriteAllText(copy, "shortened");
        File.WriteAllText(PathOfReport + ".tmp", "other staging file");
        File.WriteAllText(PathOfReport, Old);
        var sharing = shareDelete ? FileShare.ReadWrite | FileShare.Delete : FileShare.ReadWrite;
        using var original = File.Open(PathOfReport, FileMode.Open, FileAccess.Read, sharing);

        Open();

        using var reader = new StreamReader(original);
        Assert.Equal(Old, reader.ReadToEnd());
        Assert.Equal("shortened", File.ReadAllText(copy));
        Assert.Equal("other staging file", File.ReadAllText(PathOfReport + ".tmp"));
        Assert.Equal(3, Directory.GetFileSystemEntries(Reports).Length);
        if (OperatingSystem.IsWindows() && !shareDelete)
        {
            AssertRejected();
            Assert.Equal(Old, File.ReadAllText(PathOfReport));
        }
        else AssertPublished();
    }

    [Fact]
    public void LockedDestinationNeverFallsBackToAnInPlaceWriteOrOpensStaleBytes()
    {
        Directory.CreateDirectory(Reports);
        File.WriteAllText(PathOfReport, Old);

        using (File.Open(PathOfReport, FileMode.Open, FileAccess.Read, FileShare.None)) Open();

        AssertRejected();
        Assert.Equal(Old, File.ReadAllText(PathOfReport));
        Assert.Equal(PathOfReport, Assert.Single(Directory.GetFileSystemEntries(Reports)));
    }

    [Fact]
    public void WritableFolderIsNotPermissionToReplaceAReadOnlyReport()
    {
        Directory.CreateDirectory(Reports);
        File.WriteAllText(PathOfReport, Old);
        var before = File.GetAttributes(PathOfReport);
        File.SetAttributes(PathOfReport, before | FileAttributes.ReadOnly);
        try
        {
            Open();

            AssertRejected();
            Assert.True(File.GetAttributes(PathOfReport).HasFlag(FileAttributes.ReadOnly));
            Assert.Equal(Old, File.ReadAllText(PathOfReport));
            Assert.Equal(PathOfReport, Assert.Single(Directory.GetFileSystemEntries(Reports)));
        }
        finally { File.SetAttributes(PathOfReport, before); }
    }

    [Fact]
    public void DirectoryAtDestinationRemainsUntouchedAndNoStagingFileIsLeft()
    {
        Directory.CreateDirectory(PathOfReport);
        Open();
        AssertRejected();
        Assert.Equal(PathOfReport, Assert.Single(Directory.GetFileSystemEntries(Reports)));
        Assert.Empty(Directory.GetFileSystemEntries(PathOfReport));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LinkedReportOrFolderDoesNotRedirectTheFullExport(bool linkedFolder)
    {
        var sibling = _dir.CreateSubdirectory("fixture").FullName;
        var original = Path.Combine(sibling, Path.GetFileName(PathOfReport));
        File.WriteAllText(original, Old);
        if (linkedFolder) Directory.CreateSymbolicLink(Reports, sibling);
        else
        {
            Directory.CreateDirectory(Reports);
            File.CreateSymbolicLink(PathOfReport, original);
        }

        Open();

        AssertRejected();
        Assert.Equal(Old, File.ReadAllText(original));
        Assert.True(File.GetAttributes(linkedFolder ? Reports : PathOfReport).HasFlag(FileAttributes.ReparsePoint));
        Assert.Single(Directory.GetFileSystemEntries(sibling));
        Assert.Single(Directory.GetFileSystemEntries(Reports));
    }
}
