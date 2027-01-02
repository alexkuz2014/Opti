using System.Globalization;
using Opti.Native;
using Opti.Workflow.Monitoring;

namespace Opti.Workflow.Reports;

/// <summary>Separate post-window local process follow-up, bound to the exact accepted system window.
/// No process action, causal/FPS/physical disk attribution, raw identity or default exported basename.</summary>
public sealed class BrainIdleProcessResolution
{
    public sealed record CoverageSummary(int InitialCandidates,int Attempted,int Paired,int CpuCovered,int ResidentCovered,int CommitCovered,
        int ReadCovered,int WriteCovered,int TransferCovered,bool EnumerationComplete,bool LimitReached);
    public enum PressureCategory { Cpu, Resident, Commit, Transfer }
    public sealed record PressureCard(PressureCategory Category,PracticalResolutionCard Card);
    private sealed record LocalRow(int Ordinal,string? SafeName,IdleProcessRoleHint Role,IdleProcessPathCategory Path,double PairedMs,
        double? Cpu,long? Resident,long? Commit,long? Read,long? Write,int? CpuRank,int? ResidentRank,int? CommitRank,int? TransferRank)
    {
        public long? Transfers=>Read is long r&&Write is long w?r+w:null;
        public override string ToString()=>"Private selected process evidence";
    }
    private const int MaximumSnapshotEntries=4096,MaximumPairs=128,MaximumRows=12,TopPerMetric=3;
    private const long MaximumBytes=16L*1024*1024*1024*1024;
    private static readonly CultureInfo Ru=CultureInfo.GetCultureInfo("ru-RU");
    private readonly MonitoringResult _exactFinal;
    private readonly ReliabilityResult? _exactReliability;
    private readonly IReadOnlyList<LocalRow> _rows;
    private readonly IReadOnlyList<PressureCategory> _relevant;
    private readonly IReadOnlyList<PressureCategory> _inputIdleRelevant;
    private BrainIdleProcessResolution(MonitoringResult exactFinal,ReliabilityResult? exactReliability,DateTimeOffset started,DateTimeOffset ended,DateTimeOffset accepted,CoverageSummary coverage,
        IReadOnlyList<LocalRow> rows,IReadOnlyList<PressureCategory> relevant,IReadOnlyList<PressureCategory> inputIdleRelevant)
        => (_exactFinal,_exactReliability,StartedUtc,EndedUtc,AcceptedUtc,Coverage,_rows,_relevant,_inputIdleRelevant)=(exactFinal,exactReliability,started,ended,accepted,coverage,rows,relevant,inputIdleRelevant);
    public DateTimeOffset StartedUtc{get;}
    public DateTimeOffset EndedUtc{get;}
    public DateTimeOffset AcceptedUtc{get;}
    public CoverageSummary Coverage{get;}
    public bool SeparateFromSystemWindow=>true;
    public bool CanAuthorizeProcessAction=>false;
    public bool CauseEstablished=>false;
    public bool PhysicalDiskAttribution=>false;
    public bool Matches(MonitoringResult exactFinal)=>ReferenceEquals(_exactFinal,exactFinal);
    internal bool Matches(MonitoringResult exactFinal,ReliabilityResult? exactReliability)=>ReferenceEquals(_exactFinal,exactFinal)&&ReferenceEquals(_exactReliability,exactReliability);

    /// <summary>Anonymous numeric view of the already validated selected cohort only. Ordinal
    /// and ranks are local to this one follow-up; no mapped process identity or role leaves it.</summary>
    internal sealed record AnonymousRow(int Ordinal,double PairedMilliseconds,double? CpuCapacityPercent,
        long? PrivateResidentLastBytes,long? PrivateCommitLastBytes,long? ReadTransferBytes,long? WriteTransferBytes,
        int? CpuRank,int? ResidentRank,int? CommitRank,int? TransferRank);
    internal IReadOnlyList<AnonymousRow> AnonymousRows()=>Array.AsReadOnly(_rows.Select(r=>new AnonymousRow(r.Ordinal,r.PairedMs,
        r.Cpu,r.Resident,r.Commit,r.Read,r.Write,r.CpuRank,r.ResidentRank,r.CommitRank,r.TransferRank)).ToArray());

    public static bool NeedsFollowup(MonitoringResult exactFinal,ReliabilityResult? reliability,DateTimeOffset now)
    {
        try{return exactFinal is not null&&Relevant(exactFinal,reliability,now).Count>0;}
        catch(Exception ex)when(ex is ArgumentException or InvalidOperationException or IndexOutOfRangeException or OverflowException){return false;}
    }

    public static BrainIdleProcessResolution? Capture(IdleProcessAttributionEvidence? source,MonitoringResult exactFinal,
        DateTimeOffset requestedUtc,DateTimeOffset completedUtc,ReliabilityResult? reliability=null,bool timedOut=false,bool clockUncertain=false)
    {
        try
        {
            if(exactFinal is null||timedOut||clockUncertain||!SafeDate(requestedUtc)||!SafeDate(completedUtc)||requestedUtc<exactFinal.EndedUtc||
                requestedUtc-exactFinal.EndedUtc>TimeSpan.FromMinutes(2)||completedUtc<requestedUtc||completedUtc-requestedUtc>TimeSpan.FromSeconds(9)||
                source is not {State:WorkloadResourceState.Partial or WorkloadResourceState.CompleteInitialCohort,StartedUtc:DateTimeOffset start,EndedUtc:DateTimeOffset end,ElapsedMilliseconds:double elapsed,Coverage:{ } c}||
                !SafeDate(start)||!SafeDate(end)||start<requestedUtc||end<start||end>completedUtc||!Finite(elapsed,0,7000)||Math.Abs((end-start).TotalMilliseconds-elapsed)>1000||
                source.LogicalProcessorCount is <1 or >4096)return null;
            var relevant=Relevant(exactFinal,reliability,completedUtc);if(relevant.Count==0)return null;
            if(c.InitialCandidates is <0 or >MaximumSnapshotEntries||!Within(c.AttemptedHandles,Math.Min(c.InitialCandidates,MaximumPairs))||!Within(c.PairedProcesses,c.AttemptedHandles)||
                !Within(c.CpuCovered,c.PairedProcesses)||!Within(c.PrivateCommitCovered,c.PairedProcesses)||!Within(c.PrivateResidentCovered,c.PairedProcesses)||
                !Within(c.ReadTransferCovered,c.PairedProcesses)||!Within(c.WriteTransferCovered,c.PairedProcesses)||!Within(c.BothTransferCovered,Math.Min(c.ReadTransferCovered,c.WriteTransferCovered))||c.BothTransferCovered<c.ReadTransferCovered+c.WriteTransferCovered-c.PairedProcesses||
                c.PairedProcesses>0&&elapsed<1500||
                c.CpuCovered>0&&source.LogicalProcessorCount is null||c.Outcomes is not {Count:8} outcomes)return null;
            var observed=new Dictionary<WorkloadPairOutcome,int>();
            for(int i=0;i<outcomes.Count;i++)
            {
                var o=outcomes[i];if(o is null||!Enum.IsDefined(o.Outcome)||!Within(o.Processes,c.InitialCandidates)||!observed.TryAdd(o.Outcome,o.Processes))return null;
            }
            if(observed.Values.Sum()!=c.InitialCandidates||observed[WorkloadPairOutcome.Paired]!=c.PairedProcesses||
                observed[WorkloadPairOutcome.LimitSkipped]>0&&!source.LimitReached||
                observed[WorkloadPairOutcome.AmbiguousClass]>0&&source.EnumerationComplete||c.InitialCandidates-c.AttemptedHandles>observed[WorkloadPairOutcome.AmbiguousClass]+observed[WorkloadPairOutcome.LimitSkipped])return null;
            bool complete=source.EnumerationComplete&&!source.LimitReached&&c.AttemptedHandles==c.InitialCandidates&&c.PairedProcesses==c.InitialCandidates&&
                c.CpuCovered==c.InitialCandidates&&c.PrivateCommitCovered==c.InitialCandidates&&c.PrivateResidentCovered==c.InitialCandidates&&c.BothTransferCovered==c.InitialCandidates;
            if((source.State==WorkloadResourceState.CompleteInitialCohort)!=complete||source.Rows is not {Count:<=MaximumRows} rows||rows.Count>c.PairedProcesses)return null;
            var copy=new List<LocalRow>(rows.Count);
            for(int i=0;i<rows.Count;i++)
            {
                var r=rows[i];if(r is null||r.Ordinal!=i+1||!Enum.IsDefined(r.RoleHint)||!Enum.IsDefined(r.PathCategory)||r.SignerCategory!=IdleProcessSignerCategory.Unknown||
                    !Finite(r.PairedMilliseconds,1500,Math.Min(6000,elapsed+1))||r.CpuCapacityPercent is double cpu&&!Finite(cpu,0,100)||
                    !MemoryValid(r.PrivateResident)||!MemoryValid(r.PrivateCommit)||!BytesValid(r.ReadTransferBytes)||!BytesValid(r.WriteTransferBytes)||
                    !RankValid(r.CpuRank,c.CpuCovered,r.CpuCapacityPercent)||!RankValid(r.ResidentRank,c.PrivateResidentCovered,r.PrivateResident?.LastBytes)||
                    !RankValid(r.CommitRank,c.PrivateCommitCovered,r.PrivateCommit?.LastBytes)||
                    !RankValid(r.TransferRank,c.BothTransferCovered,r.ReadTransferBytes is long read&&r.WriteTransferBytes is long write?read+write:null)||
                    r.CpuRank is null&&r.ResidentRank is null&&r.CommitRank is null&&r.TransferRank is null)return null;
                string? name=SafeName(r.LocalSafeBasename);var role=r.RoleHint;var path=r.PathCategory;
                if(name is null||!Compatible(name,role)){name=null;role=IdleProcessRoleHint.Unknown;path=IdleProcessPathCategory.Unknown;}
                copy.Add(new(r.Ordinal,name,role,path,r.PairedMilliseconds,r.CpuCapacityPercent,r.PrivateResident?.LastBytes,r.PrivateCommit?.LastBytes,r.ReadTransferBytes,r.WriteTransferBytes,r.CpuRank,r.ResidentRank,r.CommitRank,r.TransferRank));
            }
            if(copy.Count(r=>r.Cpu.HasValue)>c.CpuCovered||copy.Count(r=>r.Resident.HasValue)>c.PrivateResidentCovered||copy.Count(r=>r.Commit.HasValue)>c.PrivateCommitCovered||
                copy.Count(r=>r.Read.HasValue)>c.ReadTransferCovered||copy.Count(r=>r.Write.HasValue)>c.WriteTransferCovered||copy.Count(r=>r.Transfers.HasValue)>c.BothTransferCovered)return null;
            foreach(var metric in Enum.GetValues<PressureCategory>())
            {
                var ranked=copy.Where(r=>Rank(r,metric).HasValue).OrderBy(r=>Rank(r,metric)).ToArray();
                if(ranked.Length>TopPerMetric)return null;
                for(int i=0;i<ranked.Length;i++)
                    if(Rank(ranked[i],metric)!=i+1||i>0&&Value(ranked[i],metric)>Value(ranked[i-1],metric))return null;
                // Every retained positive observed metric that is higher than the claimed rank-one must be rejected.
                if(ranked.Length>0&&copy.Any(r=>Value(r,metric)>Value(ranked[0],metric)))return null;
                if(ranked.Length<TopPerMetric&&copy.Count(r=>Value(r,metric) is >0)>ranked.Length)return null;
                if(ranked.Length==TopPerMetric&&copy.Any(r=>Rank(r,metric) is null&&Value(r,metric)>Value(ranked[^1],metric)))return null;
            }
            return new(exactFinal,reliability,start.ToUniversalTime(),end.ToUniversalTime(),completedUtc.ToUniversalTime(),new(c.InitialCandidates,c.AttemptedHandles,c.PairedProcesses,c.CpuCovered,c.PrivateResidentCovered,c.PrivateCommitCovered,
                c.ReadTransferCovered,c.WriteTransferCovered,c.BothTransferCovered,source.EnumerationComplete,source.LimitReached),copy.AsReadOnly(),relevant,InputIdleRelevant(exactFinal,completedUtc));
        }
        catch(Exception ex) when(ex is ArgumentException or InvalidOperationException or IndexOutOfRangeException or OverflowException){return null;}
    }

    private static IReadOnlyList<PressureCategory> Relevant(MonitoringResult w,ReliabilityResult? reliability,DateTimeOffset now)
    {
        if(w.Cancelled||w.Duration!=MonitoringDuration.Minutes5||!SafeDate(w.StartedUtc)||!SafeDate(w.EndedUtc)||!SafeDate(now)||
            w.EndedUtc>now||now-w.EndedUtc>TimeSpan.FromMinutes(5)||w.Elapsed<TimeSpan.FromMinutes(5)||w.Elapsed>TimeSpan.FromSeconds(305)||w.Metrics is not {Count:<=18})return [];
        var validated=DiagnosticDecisionEngine.ValidatedDetails(w,null,now);if(!validated.LedgerValid||!validated.ClockAligned)return [];
        var decision=PracticalMonitoringResolution.EvaluateSnapshot(w,reliability);
        if(decision is null||decision.StabilityStop||decision.NextSteps.Any(s=>s.Priority==DiagnosticStepPriority.StabilityFirst))return [];
        bool Covered(DiagnosticDecisionStep step,params DiagnosticDecisionReason[] reasons)=>decision.NextSteps.Any(s=>s.Step==step&&s.Evidence.Any(e=>
            e.FromUtc==w.StartedUtc&&e.ToUtc==w.EndedUtc&&e.CoverageKind==DiagnosticCoverageKind.MonitoringSlots&&
            (e.Source is DiagnosticEvidenceSource.PassiveMonitoring or DiagnosticEvidenceSource.JointPollingReceipt)&&
            (e.Strength is DiagnosticEvidenceStrength.ObservedCoveredWindow or DiagnosticEvidenceStrength.CoObservedWithinPolls or DiagnosticEvidenceStrength.RepeatedIndependentWindows)&&
            reasons.Contains(e.Reason)));
        var metrics=new List<PressureCategory>(4);
        bool physical=Covered(DiagnosticDecisionStep.CheckMemoryAndCommit,DiagnosticDecisionReason.HighMeanMemoryUsed);
        bool commit=Covered(DiagnosticDecisionStep.CheckMemoryAndCommit,DiagnosticDecisionReason.NearCommitLimit);
        bool joint=!physical&&!commit&&Covered(DiagnosticDecisionStep.CheckMemoryAndCommit,DiagnosticDecisionReason.PressurePageReadsTogether,DiagnosticDecisionReason.PressureWithoutPageReads,DiagnosticDecisionReason.ElevatedReadWithPressureAndPageReads);
        if(physical||joint)metrics.Add(PressureCategory.Resident);if(commit||joint)metrics.Add(PressureCategory.Commit);
        if(Covered(DiagnosticDecisionStep.CheckCpuAndBackground,DiagnosticDecisionReason.HighMeanCpu))metrics.Add(PressureCategory.Cpu);
        if(Covered(DiagnosticDecisionStep.CheckActiveStorageIo,DiagnosticDecisionReason.ActiveDiskQueue,DiagnosticDecisionReason.ActiveDiskLatency,DiagnosticDecisionReason.ElevatedReadWithPressureAndPageReads,DiagnosticDecisionReason.ElevatedReadWithoutPressureOrPageReads,DiagnosticDecisionReason.ElevatedReadWithOtherMemorySignals))metrics.Add(PressureCategory.Transfer);
        // Sustained, qualified final-window signals while Windows reports no recent local input
        // have their own justified review threshold (CPU >=40%, not the ordinary 85% mean).
        // Idle input is not proof of no foreground/remote work. No earlier receipts or guessed idle flags.
        foreach(var metric in InputIdleRelevant(w,now))if(!metrics.Contains(metric))metrics.Add(metric);
        return metrics.AsReadOnly();
    }

    private static IReadOnlyList<PressureCategory> InputIdleRelevant(MonitoringResult w,DateTimeOffset now)
    {
        var idle=IdleHardwareTrendEvidence.Assess(w,now);var metrics=new List<PressureCategory>(3);
        if(idle.HasSustainedIdleCommitPressure)metrics.Add(PressureCategory.Commit);
        if(idle.HasSustainedIdleHighCpu)metrics.Add(PressureCategory.Cpu);
        if(idle.HasSustainedIdleDiskPressure)metrics.Add(PressureCategory.Transfer);
        return metrics.AsReadOnly();
    }

    /// <summary>Default redacted cards suitable for ordinary reports; only the explicit local view should pass true.
    /// A returned local card must not be copied to DEV/HTML or shared files without reprojecting redacted.</summary>
    public IReadOnlyList<PracticalResolutionCard> Cards(bool includeLocalNames=false)=>Array.AsReadOnly(CategorizedCards(includeLocalNames).Select(c=>c.Card).ToArray());

    public IReadOnlyList<PressureCard> CategorizedCards(bool includeLocalNames=false)
    {
        var cards=new List<PressureCard>(_relevant.Count);
        foreach(var metric in _relevant)
        {
            int covered=metric switch{PressureCategory.Cpu=>Coverage.CpuCovered,PressureCategory.Resident=>Coverage.ResidentCovered,PressureCategory.Commit=>Coverage.CommitCovered,_=>Coverage.TransferCovered};
            string context=$"Отдельный замер после системного окна ({EndedUtc:HH:mm:ss} UTC): {covered}/{Coverage.InitialCandidates} найденных процессов по этой метрике, сопоставленные пары в целом {Coverage.Paired}/{Coverage.InitialCandidates}.";
            if(!Coverage.EnumerationComplete||Coverage.LimitReached)context+=" Список или обход ограничен.";
            if(_inputIdleRelevant.Contains(metric))context+=" В системном окне устойчивый сигнал при отсутствии недавнего локального ввода Windows; это не подтверждает простой приложений.";
            var row=_rows.SingleOrDefault(r=>Rank(r,metric)==1);
            if(row is null)
            {
                string missing=covered==0?"Нет подтверждённых показаний по процессам; это не нули.":"В покрытой выборке нет выделенного положительного значения; это не отсутствие нагрузки во всей системе.";
                cards.Add(new(metric,new(Title(metric),missing+" "+context,GenericCheck(metric),Compare(metric),"Не завершайте приложения по отсутствующим данным. Причина рывка и FPS не измерены.")));
                continue;
            }
            string name=includeLocalNames&&row.SafeName is { } local?$"{local} (совпадение имени)":"один из наблюдаемых процессов";
            string reading=metric switch
            {
                PressureCategory.Cpu=>"≈ "+row.Cpu!.Value.ToString("0.##",Ru)+"% логического времени CPU",
                PressureCategory.Resident=>Bytes(row.Resident!.Value)+" частной резидентной RAM",
                PressureCategory.Commit=>Bytes(row.Commit!.Value)+" private commit (не физическая RAM)",
                _=>$"чтение {Bytes(row.Read!.Value)}, запись {Bytes(row.Write!.Value)} за отдельный интервал (переданные байты, не конкретный SSD)",
            };
            string observed=$"Наибольшее измеренное значение среди покрытой выборки: {name}, {reading}; интервал ≈ {row.PairedMs/1000:0.0} с. {context}";
            if(metric==PressureCategory.Transfer)observed+=" Интервалы процессов могут различаться; это порядок объёма передачи, не скорости или дискового устройства.";
            string next=includeLocalNames?RoleCheck(row,metric):GenericCheck(metric);
            string caveat=includeLocalNames?RoleCaveat(row):"Не завершайте рабочие приложения, звук, запись, удалённое соединение или защиту по этому счётчику.";
            cards.Add(new(metric,new(Title(metric),observed,next,Compare(metric),caveat+" Это отдельная выборка, не доказанная причина рывка, не измерение FPS и не разрешение на действие.")
                { CompactNextStep=includeLocalNames?CompactRoleCheck(row,metric):CompactGenericCheck(metric) }));
        }
        return cards.AsReadOnly();
    }

    private static string Title(PressureCategory metric)=>metric switch{PressureCategory.Cpu=>"Процессы: CPU",PressureCategory.Resident=>"Процессы: частная RAM",PressureCategory.Commit=>"Процессы: private commit",_=>"Процессы: переданные байты"};
    private static string GenericCheck(PressureCategory metric)=>metric switch
    {
        PressureCategory.Cpu=>"В Диспетчере задач отсортируйте процессы по CPU в момент той же нагрузки. Сверьте, действительно ли этот процесс нужен для текущей работы.",
        PressureCategory.Resident=>"В Диспетчере задач проверьте доступную RAM и частную рабочую память процессов; не складывайте общие рабочие наборы.",
        PressureCategory.Commit=>"В Диспетчере задач проверьте «Выделено» и размер выделенной памяти процессов; сравните с физической RAM отдельно.",
        _=>"В Мониторе ресурсов отдельно проверьте активные дисковые операции и накопитель при той же нагрузке; счётчик передачи процесса не определяет диск или сеть.",
    };
    private static string CompactGenericCheck(PressureCategory metric)=>metric switch
    {
        PressureCategory.Cpu=>"При той же нагрузке проверьте ЦП процессов в Диспетчере задач.",
        PressureCategory.Resident=>"Проверьте доступную ОЗУ и частную рабочую память процессов.",
        PressureCategory.Commit=>"Проверьте выделенную память отдельно от ОЗУ в Диспетчере задач.",
        _=>"Монитор ресурсов → Диск: проверьте активные операции при той же нагрузке.",
    };
    private static string CompactRoleCheck(LocalRow row,PressureCategory metric)=>row.Role switch
    {
        IdleProcessRoleHint.ChromeNameMatch when metric is PressureCategory.Resident or PressureCategory.Commit or PressureCategory.Cpu=>"Если это Chrome: Shift+Esc; проверьте вкладки, рабочие оставьте активными.",
        IdleProcessRoleHint.RustDeskNameMatch=>"Если это RustDesk: проверьте связь, не разрывая текущий сеанс.",
        IdleProcessRoleHint.ObsNameMatch=>"Если это OBS: откройте статистику; запись и звук не прерывайте.",
        IdleProcessRoleHint.SteamNameMatch when metric==PressureCategory.Transfer=>"Если это Steam: проверьте очередь загрузок, не закрывая игру.",
        IdleProcessRoleHint.SpotifyNameMatch=>"Если это Spotify: проверьте звук, музыку оставьте включённой.",
        IdleProcessRoleHint.WindowsMaintenanceNameMatch or IdleProcessRoleHint.WindowsSecurityNameMatch=>"Проверьте статус в Windows; не выключайте защиту и обновления.",
        _=>CompactGenericCheck(metric),
    };
    private static string Compare(PressureCategory metric)=>metric switch
    {
        PressureCategory.Cpu=>"Повторите тот же участок с рабочими программами; сравните долю CPU и отзывчивость.",
        PressureCategory.Resident=>"Сравните частную RAM и минимум доступной памяти отдельно от commit.",
        PressureCategory.Commit=>"Сравните private commit, общий лимит обязательств и физическую RAM отдельно.",
        _=>"Сравните отдельно системную очередь/задержку накопителя и переданные байты при том же сценарии.",
    };
    private static string RoleCheck(LocalRow row,PressureCategory metric)=>row.Role switch
    {
        IdleProcessRoleHint.ChromeNameMatch when metric is PressureCategory.Resident or PressureCategory.Commit or PressureCategory.Cpu=>"Если это действительно Chrome, откройте его диспетчер задач (Shift+Esc), сверяйте нужные вкладки и расширения. Рабочие вкладки оставьте активными.",
        IdleProcessRoleHint.RustDeskNameMatch=>"Если это ваш RustDesk, проверьте читаемость, качество связи и отзывчивость, не разрывая текущую удалённую сессию.",
        IdleProcessRoleHint.ObsNameMatch=>"Если это ваш OBS, проверьте статистику рендера/кодирования и текущие источники. Запись и звук не прерывайте.",
        IdleProcessRoleHint.SteamNameMatch when metric==PressureCategory.Transfer=>"Если это Steam, откройте его очередь загрузок; проверьте наличие необязательных обновлений, не закрывая игру.",
        IdleProcessRoleHint.SpotifyNameMatch=>"Если это Spotify, проверьте работу воспроизведения при той же сцене; музыку оставьте включённой.",
        IdleProcessRoleHint.WindowsMaintenanceNameMatch or IdleProcessRoleHint.WindowsSecurityNameMatch=>"Название похоже на компонент Windows. Проверьте текущий статус в штатных параметрах Windows; имя не подтверждает издателя или назначение.",
        _=>GenericCheck(metric),
    };
    private static string RoleCaveat(LocalRow row)=>row.Role switch
    {
        IdleProcessRoleHint.WindowsMaintenanceNameMatch or IdleProcessRoleHint.WindowsSecurityNameMatch=>"Не отключайте службу, защиту, сканирование или обновления из-за совпадения имени. Подпись и подлинность не установлены.",
        IdleProcessRoleHint.RustDeskNameMatch or IdleProcessRoleHint.ObsNameMatch or IdleProcessRoleHint.SpotifyNameMatch=>"Не отключайте удалённое соединение, запись или музыку. Имя не подтверждает назначение процесса.",
        _=>"Не завершайте процесс только по имени, расположению файла или этой метрике; издатель и подлинность не проверялись.",
    };
    private static string Bytes(long bytes)=> (bytes/(1024d*1024d)).ToString("0.##",Ru)+" МиБ";
    private static int? Rank(LocalRow r,PressureCategory m)=>m switch{PressureCategory.Cpu=>r.CpuRank,PressureCategory.Resident=>r.ResidentRank,PressureCategory.Commit=>r.CommitRank,_=>r.TransferRank};
    private static double? Value(LocalRow r,PressureCategory m)=>m switch{PressureCategory.Cpu=>r.Cpu,PressureCategory.Resident=>r.Resident,PressureCategory.Commit=>r.Commit,_=>r.Transfers};
    private static bool RankValid(int? rank,int coverage,double? value)=>rank is null||rank is >=1 and <=TopPerMetric&&rank<=coverage&&value is >0;
    private static bool Within(int value,int upper)=>value>=0&&value<=upper;
    private static bool BytesValid(long? value)=>value is null or >=0 and <=MaximumBytes;
    private static bool MemoryValid(IdleProcessMemoryPair? value)=>value is null||BytesValid(value.FirstBytes)&&BytesValid(value.LastBytes);
    private static bool Finite(double value,double low,double high)=>double.IsFinite(value)&&value>=low&&value<=high;
    private static bool SafeDate(DateTimeOffset t)=>t.UtcDateTime.Year is >=2000 and <=2100;
    private static string? SafeName(string? name)=>name is {Length:>=5 and <=64}&&name.EndsWith(".exe",StringComparison.OrdinalIgnoreCase)&&char.IsAsciiLetterOrDigit(name[0])&&!name.Contains("..",StringComparison.Ordinal)&&name.All(c=>char.IsAsciiLetterOrDigit(c)||c is '.' or '-' or '_')?name:null;
    private static bool Compatible(string name,IdleProcessRoleHint role)
    {
        bool Is(params string[] values)=>values.Contains(name,StringComparer.OrdinalIgnoreCase);
        return role switch
        {
            IdleProcessRoleHint.Unknown=>true,IdleProcessRoleHint.ChromeNameMatch=>Is("chrome.exe"),IdleProcessRoleHint.RustDeskNameMatch=>Is("rustdesk.exe"),
            IdleProcessRoleHint.ObsNameMatch=>Is("obs64.exe","obs32.exe"),IdleProcessRoleHint.SteamNameMatch=>Is("steam.exe","steamwebhelper.exe"),IdleProcessRoleHint.SpotifyNameMatch=>Is("spotify.exe"),
            IdleProcessRoleHint.WindowsMaintenanceNameMatch=>Is("tiworker.exe","trustedinstaller.exe","mousocoreworker.exe","usoclient.exe","wuauclt.exe","dism.exe"),
            IdleProcessRoleHint.WindowsSecurityNameMatch=>Is("msmpeng.exe","nissrv.exe","securityhealthservice.exe","smartscreen.exe","mpcmdrun.exe"),_=>false,
        };
    }
}
