using Opti.Core.Fixes;
using Opti.Fixes.Journal;
using Opti.Workflow.Sessions;

namespace Opti.Workflow.Reports;

public sealed record HistoricalNamedAction(string Title,int JournalRows,int RetiredRows,
    int VerifiedAtOriginalWriteRows,bool SavedAppliedClaim);

/// <summary>Bounded projections of exactly paired historical journal rows, no raw
/// values, paths or arbitrary titles. The private binding cannot authorize fixes,
/// establish current setting readback, or substitute a live adaptive receipt.</summary>
public sealed class HistoricalActionReport
{
    private const int MaximumRecords=4096,MaximumClaims=128;
    private readonly TuneSession owner;
    private readonly IReadOnlyList<ChangeRecord> changes;
    private readonly string ownerId;
    private readonly DateTimeOffset ownerCreatedAt;
    private readonly SessionStage ownerStage;
    private readonly string[] claims;
    private readonly string[] abFixIds;
    private readonly RowBinding[] rows;
    private sealed record RowBinding(ChangeRecord Record,long Id,bool Retired,DateTimeOffset? RetiredAt);

    private HistoricalActionReport(TuneSession session,IReadOnlyList<ChangeRecord> exactChanges,
        HistoricalJournalRow[] paired,string[] savedClaims,HistoricalNamedAction[] actions,int unlabelledRows,int unlabelledClaims)
    {
        owner=session;
        ownerId=session.Id;
        ownerCreatedAt=session.CreatedAt;
        ownerStage=session.Stage;
        changes=exactChanges;
        claims=savedClaims;
        abFixIds=session.AbTests.Select(a=>a.FixId).ToArray();
        rows=paired.Select(r=>new RowBinding(r.Record,r.Record.Id,r.Record.RolledBack,r.Record.RolledBackAt)).ToArray();
        Actions=Array.AsReadOnly(actions);
        TotalRows=rows.Length;
        RetiredRows=rows.Count(r=>r.Retired);
        VerifiedAtOriginalWriteRows=paired.Count(r=>r.Readback==HistoricalReadbackMark.VerifiedAtOriginalWrite);
        UnlabelledRows=unlabelledRows;
        UnlabelledClaims=unlabelledClaims;
    }

    public IReadOnlyList<HistoricalNamedAction> Actions { get; }
    public int TotalRows { get; }
    public int RetiredRows { get; }
    public int VerifiedAtOriginalWriteRows { get; }
    public int UnlabelledRows { get; }
    public int UnlabelledClaims { get; }

    // Only the exact selected session's rows, paired in the same journal snapshot.
    // The History caller supplies only the read-only SQLite result (or unknown fallback).
    public static HistoricalActionReport? Capture(TuneSession session,IReadOnlyList<HistoricalJournalRow> paired,
        IReadOnlyList<ChangeRecord> exactChanges,IReadOnlyList<TuneSession> completeSavedOwners)
    {
        if (!session.BrainReviewOnly || !session.MonitoringReviewOnly || session.AutomaticApplyPending ||
            session.AppliedFixIds is not { Count:<=MaximumClaims } saved || !ValidAbList(session) ||
            paired.Count>MaximumRecords || paired.Count!=exactChanges.Count ||
            !UniquelyOwned(session,exactChanges,completeSavedOwners)) return null;
        var ids=new HashSet<long>();
        for(int i=0;i<paired.Count;i++)
        {
            var row=paired[i];
            if(row is null || row.Record is not { } record || !ReferenceEquals(record,exactChanges[i]) ||
                record.Id<=0 || !ids.Add(record.Id) || !TuneWorkflow.OwnsChange(session,record) || !Enum.IsDefined(row.Readback)) return null;
        }
        if(paired.Count==0 && saved.Count==0) return null;
        var claims=new HashSet<string>(saved,StringComparer.Ordinal);
        var groups=paired.Where(r=>SafeTitle(r.Record.FixId) is not null).GroupBy(r=>r.Record.FixId,StringComparer.Ordinal)
            .ToDictionary(g=>g.Key,g=>g.ToArray(),StringComparer.Ordinal);
        var known=groups.Keys.Concat(claims.Where(id=>SafeTitle(id) is not null)).Distinct(StringComparer.Ordinal);
        var facts=known.Select(id=>
        {
            var matches=groups.GetValueOrDefault(id) ?? [];
            return new HistoricalNamedAction(SafeTitle(id)!,matches.Length,matches.Count(r=>r.Record.RolledBack),
                matches.Count(r=>r.Readback==HistoricalReadbackMark.VerifiedAtOriginalWrite),claims.Contains(id));
        }).OrderByDescending(a=>a.JournalRows>0).ThenBy(a=>a.Title,StringComparer.Ordinal).ToArray();
        return new(session,exactChanges,paired.ToArray(),saved.ToArray(),facts,
            paired.Count(r=>SafeTitle(r.Record.FixId) is null),claims.Count(id=>SafeTitle(id) is null));
    }

    internal bool Matches(TuneSession session,IReadOnlyList<ChangeRecord> exactChanges)
    {
        if (!ReferenceEquals(owner,session) || !ReferenceEquals(changes,exactChanges) ||
            !session.BrainReviewOnly || !session.MonitoringReviewOnly || session.AutomaticApplyPending ||
            session.Id!=ownerId || !session.CreatedAt.EqualsExact(ownerCreatedAt) || session.Stage!=ownerStage ||
            session.AppliedFixIds is not { Count:<=MaximumClaims } currentClaims || !claims.SequenceEqual(currentClaims,StringComparer.Ordinal) ||
            !ValidAbList(session) || !abFixIds.SequenceEqual(session.AbTests.Select(a=>a.FixId),StringComparer.Ordinal) ||
            rows.Length!=exactChanges.Count) return false;
        for(int i=0;i<rows.Length;i++)
        {
            var saved=rows[i];var current=exactChanges[i];
            if(!ReferenceEquals(saved.Record,current) || current.Id!=saved.Id || current.RolledBack!=saved.Retired ||
                !SameTimestamp(current.RolledBackAt,saved.RetiredAt) || !TuneWorkflow.OwnsChange(session,current)) return false;
        }
        return true;
    }

    // A row id can name a different saved session or a declared A/B child.
    // Count *all* claims before trusting the selected owner's marker. A child
    // declaration is never evidence for a row of a different fix, nor is a
    // coinciding direct owner id evidence of which declaration produced it.
    private static bool UniquelyOwned(TuneSession selected,IReadOnlyList<ChangeRecord> records,
        IReadOnlyList<TuneSession> owners)
    {
        if(owners.Count==0 || owners.Any(o=>o is null || !ValidAbList(o)) ||
            owners.Select(o=>o.Id).Distinct(StringComparer.Ordinal).Count()!=owners.Count) return false;
        var saved=owners.SingleOrDefault(o=>string.Equals(o.Id,selected.Id,StringComparison.Ordinal));
        if(saved is null || !saved.CreatedAt.EqualsExact(selected.CreatedAt) ||
            !saved.AbTests.Select(a=>a.FixId).SequenceEqual(selected.AbTests.Select(a=>a.FixId),StringComparer.Ordinal)) return false;
        foreach(var row in records)
        {
            if(row is null) return false;
            var matching=owners.Where(o=>TuneWorkflow.OwnsChange(o,row)).ToArray();
            if(matching.Length!=1 || !ReferenceEquals(matching[0],saved)) return false;
            var children=saved.AbTests.Where(a=>string.Equals(TuneWorkflow.AbSessionId(saved,a),row.SessionId,StringComparison.Ordinal)).ToArray();
            if(string.Equals(row.SessionId,saved.Id,StringComparison.Ordinal))
            {
                if(children.Length!=0) return false;
            }
            else if(children.Length!=1 || !string.Equals(children[0].FixId,row.FixId,StringComparison.Ordinal)) return false;
        }
        return true;
    }

    private static bool ValidAbList(TuneSession session) => session.AbTests is { Count:<=MaximumClaims } tests &&
        tests.All(a=>a is not null && !string.IsNullOrWhiteSpace(a.FixId) && Enum.IsDefined(a.Phase)) &&
        tests.Select(a=>a.FixId).Distinct(StringComparer.Ordinal).Count()==tests.Count;
    private static bool SameTimestamp(DateTimeOffset? left,DateTimeOffset? right) => left.HasValue==right.HasValue &&
        (!left.HasValue || left.Value.EqualsExact(right.GetValueOrDefault()));

    // Fixed labels only, not a restoration of an arbitrary catalog title/id. A
    // historical GPU preference cannot establish the single-executable live scope.
    private static string? SafeTitle(string? id)=>id switch
    {
        FixIds.DisplayMaxHz=>"Частота обновления экрана",
        FixIds.GpuPrefDgpu=>"Предпочтение видеокарты",
        FixIds.WindowedOptimizations=>"Оптимизация оконных игр и VRR",
        FixIds.GameModeOn=>"Игровой режим Windows",
        FixIds.GameDvrOff=>"Запись Game Bar",
        FixIds.MpoReset=>"Настройка MPO",
        FixIds.HagsAb=>"Планирование графики HAGS",
        FixIds.PowerSchemePerf=>"Схема питания",
        FixIds.PowerAcTuning=>"Питание от сети",
        FixIds.PowerThrottlingOff=>"Power Throttling",
        FixIds.BcdTimersReset=>"Таймеры загрузки",
        FixIds.TimerResGlobal=>"Разрешение таймера",
        FixIds.ObsGameCapture=>"Источник захвата OBS",
        FixIds.ObsNoAdmin=>"Флаг совместимости OBS",
        FixIds.StartupDisable=>"Автозагрузка",
        FixIds.NetAdapterPowerOff=>"Энергосбережение сетевого адаптера",
        FixIds.MouseAccelOff=>"Ускорение мыши",
        FixIds.AccessibilityHotkeysOff=>"Горячие клавиши специальных возможностей",
        FixIds.PageFileAuto=>"Настройка файла подкачки",
        FixIds.RegistryPerfDefaults=>"Параметры реестра производительности",
        FixIds.RegistrySecurityDefaults=>"Параметры реестра защиты",
        FixIds.NetNagleOff=>"Алгоритм Нейгла",
        FixIds.NetEeeOff=>"Энергосбережение Ethernet EEE",
        FixIds.TrimOn=>"TRIM",
        FixIds.BcdBootLimitsReset=>"Ограничения загрузки",
        FixIds.NetRssOn=>"RSS",
        _=>null
    };
}
