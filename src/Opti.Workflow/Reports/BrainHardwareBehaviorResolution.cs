using System.Globalization;
using Opti.Core.Profile;
using Opti.Core.Findings;
using Opti.Workflow.Monitoring;

namespace Opti.Workflow.Reports;

/// <summary>Copy-only projection of an explicitly requested hardware snapshot following the exact
/// accepted final system window. Neither simultaneous game measurements, causation nor a fix receipt.</summary>
public sealed class BrainHardwareBehaviorResolution
{
    public enum Quality { Accepted, Partial, Unavailable, BudgetExceeded, ClockUncertain, Rejected }
    private const long MaximumBytes=16L*1024*1024*1024*1024;
    private static readonly CultureInfo Ru=CultureInfo.GetCultureInfo("ru-RU");
    private readonly MonitoringResult _exactFinal;
    private BrainHardwareBehaviorResolution(MonitoringResult final,Quality state,HardwareBehaviorSnapshot? snapshot=null,DateTimeOffset? acceptedUtc=null)
        => (_exactFinal,State,Snapshot,AcceptedUtc)=(final,state,snapshot,acceptedUtc);
    public Quality State { get; }
    public HardwareBehaviorSnapshot? Snapshot { get; }
    public DateTimeOffset? AcceptedUtc { get; }
    public bool Matches(MonitoringResult final)=>ReferenceEquals(_exactFinal,final);
    public bool CanAuthorizeAction=>false;
    public bool CanEstablishCause=>false;
    public bool CanClaimPerformanceEffect=>false;
    public bool HasNativeFrameEvidence=>false;
    public bool SeparateFromMonitoringWindow=>true;

    public static BrainHardwareBehaviorResolution Capture(HardwareBehaviorSnapshot? source,MonitoringResult exactFinal,
        DateTimeOffset requestedUtc,DateTimeOffset completedUtc,bool timedOut=false,bool clockUncertain=false)
    {
        BrainHardwareBehaviorResolution Empty(Quality q)=>new(exactFinal,q);
        static bool Safe(DateTimeOffset t)=>t.UtcDateTime.Year is >=2000 and <=2100;
        if(!Safe(requestedUtc)||!Safe(completedUtc)||!Safe(exactFinal.EndedUtc)||completedUtc<requestedUtc||
            exactFinal.Cancelled||exactFinal.Duration!=MonitoringDuration.Minutes5||exactFinal.Elapsed<TimeSpan.FromMinutes(5)||
            exactFinal.Elapsed>TimeSpan.FromSeconds(305)||requestedUtc<exactFinal.EndedUtc||requestedUtc-exactFinal.EndedUtc>TimeSpan.FromMinutes(2))return Empty(Quality.Rejected);
        var details=DiagnosticDecisionEngine.ValidatedDetails(exactFinal,null,requestedUtc);
        if(!details.LedgerValid||!details.ClockAligned||!details.Metrics.Any(m=>m.ValidSamples>0))return Empty(Quality.Rejected);
        if(clockUncertain)return Empty(Quality.ClockUncertain);
        if(timedOut)return Empty(Quality.BudgetExceeded);
        if(completedUtc-requestedUtc>TimeSpan.FromSeconds(15))return Empty(Quality.Rejected);
        if(source is null)return Empty(Quality.Unavailable);
        if(!Safe(source.StartedUtc)||!Safe(source.EndedUtc)||source.StartedUtc<requestedUtc||source.EndedUtc<source.StartedUtc||
            source.EndedUtc>completedUtc)return Empty(Quality.Rejected);
        HardwareBehaviorSnapshot copy;
        try { if(!TryCopy(source,out copy))return Empty(Quality.Rejected); }
        catch(Exception ex) when(ex is ArgumentException or InvalidOperationException or IndexOutOfRangeException or OverflowException)
        { return Empty(Quality.Rejected); }
        var states=new[]{copy.CpuCoverage,copy.DiskCoverage,copy.MemoryCoverage,copy.PowerCoverage,copy.AcpiCoverage};
        if(states.All(s=>s==HardwareSnapshotCoverage.BudgetElapsed))return new(exactFinal,Quality.BudgetExceeded,copy,completedUtc.ToUniversalTime());
        var state=states.All(s=>s==HardwareSnapshotCoverage.Available)?Quality.Accepted:
            states.Any(HasData)?Quality.Partial:Quality.Unavailable;
        return new(exactFinal,state,copy,completedUtc.ToUniversalTime());
    }

    private static bool HasData(HardwareSnapshotCoverage c)=>c is HardwareSnapshotCoverage.Available or HardwareSnapshotCoverage.Partial;
    private static HardwareSnapshotCoverage Cover(int valid,int total)=>valid==0?HardwareSnapshotCoverage.Unavailable:
        valid==total?HardwareSnapshotCoverage.Available:HardwareSnapshotCoverage.Partial;
    private static bool NullOrRange(long? n,long min,long max)=>n is null||n>=min&&n<=max;
    private static bool NullOrRange(int? n,int min,int max)=>n is null||n>=min&&n<=max;
    private static bool TryCopy(HardwareBehaviorSnapshot s,out HardwareBehaviorSnapshot copy)
    {
        copy=null!;
        var states=new[]{s.CpuCoverage,s.DiskCoverage,s.MemoryCoverage,s.PowerCoverage,s.AcpiCoverage};
        if(states.Any(x=>!Enum.IsDefined(x)))return false;
        IReadOnlyList<HardwareCpuClock>? cpu=null;
        if(s.CpuClocks is { } clocks)
        {
            int count=clocks.Count;if(count is <1 or >8)return false;
            var rows=Enumerable.Range(0,count).Select(i=>clocks[i]).ToArray();
            if(rows.Length!=clocks.Count||rows.Where((x,i)=>x is null||x.Ordinal!=i+1||!NullOrRange(x.ReportedCurrentMhz,1,100_000)||
                !NullOrRange(x.ReportedMaximumMhz,1,100_000)).Any())return false;
            int valid=rows.Sum(r=>(r.ReportedCurrentMhz.HasValue?1:0)+(r.ReportedMaximumMhz.HasValue?1:0));
            if(s.CpuCoverage!=Cover(valid,rows.Length*2))return false;
            if(valid>0)cpu=Array.AsReadOnly(rows.Select(r=>r with {}).ToArray());
        }
        else if(HasData(s.CpuCoverage))return false;

        IReadOnlyList<HardwareDiskBehavior>? disks=null;
        if(s.Disks is { } rawDisks)
        {
            int count=rawDisks.Count;if(count is <1 or >16)return false;
            var rows=Enumerable.Range(0,count).Select(i=>rawDisks[i]).ToArray();if(rows.Length!=rawDisks.Count)return false;
            var output=new List<HardwareDiskBehavior>(rows.Length);
            foreach(var r in rows)
            {
                if(r is null||r.Ordinal!=output.Count+1||r.MediaType is not (DiskMediaType.Unknown or DiskMediaType.Hdd or DiskMediaType.Ssd)||
                    !Enum.IsDefined(r.Bus)||r.Health is { } h&&!Enum.IsDefined(h)||!Enum.IsDefined(r.ReliabilityCoverage)||
                    !NullOrRange(r.TemperatureC,1,119)||!NullOrRange(r.ReportedTemperatureLimitC,1,119)||!NullOrRange(r.WearPercent,0,byte.MaxValue))return false;
                IReadOnlyList<HardwareDiskOperation>? ops=null;
                if(r.OperationalStatus is { } rawOps)
                {
                    int opCount=rawOps.Count;if(opCount is <1 or >16)return false;var values=Enumerable.Range(0,opCount).Select(i=>rawOps[i]).ToArray();
                    if(values.Length!=rawOps.Count||values.Any(x=>!Enum.IsDefined(x)))return false;
                    ops=Array.AsReadOnly(values);
                }
                int valid=(r.TemperatureC.HasValue?1:0)+(r.ReportedTemperatureLimitC.HasValue?1:0)+(r.WearPercent.HasValue?1:0);
                if(valid>0&&r.ReliabilityCoverage!=Cover(valid,3)||valid==0&&HasData(r.ReliabilityCoverage))return false;
                HardwareDiskUncorrectedErrors? errors=null;
                if(r.UncorrectedErrors is { } e)
                {
                    if(!Enum.IsDefined(e.Coverage)||e.Reads==ulong.MaxValue||e.Writes==ulong.MaxValue)return false;
                    int errorCount=(e.Reads.HasValue?1:0)+(e.Writes.HasValue?1:0);
                    if(errorCount>0&&e.Coverage!=Cover(errorCount,2)||errorCount==0&&HasData(e.Coverage))return false;
                    errors=e with {};
                }
                HardwareDiskLatencyMaxima? maxima=null;
                if(r.LatencyMaxima is { } l)
                {
                    if(!Enum.IsDefined(l.Coverage)||l.ReadMs>HardwareDiskLatencyMaxima.MaximumAcceptedMilliseconds||
                        l.WriteMs>HardwareDiskLatencyMaxima.MaximumAcceptedMilliseconds||
                        l.FlushMs>HardwareDiskLatencyMaxima.MaximumAcceptedMilliseconds)return false;
                    int latencyCount=(l.ReadMs.HasValue?1:0)+(l.WriteMs.HasValue?1:0)+(l.FlushMs.HasValue?1:0);
                    if(latencyCount>0&&l.Coverage!=Cover(latencyCount,3)||latencyCount==0&&HasData(l.Coverage))return false;
                    maxima=l with {};
                }
                output.Add(r with {OperationalStatus=ops,UncorrectedErrors=errors,LatencyMaxima=maxima});
            }
            int validRows=output.Count(r=>r.MediaType!=DiskMediaType.Unknown||r.Bus!=HardwareDiskBus.Unknown||r.Health is not null||
                r.OperationalStatus?.Any(x=>x!=HardwareDiskOperation.Unknown)==true||HasData(r.ReliabilityCoverage)||
                r.UncorrectedErrors is { } errors&&HasData(errors.Coverage)||
                r.LatencyMaxima is { } maxima&&HasData(maxima.Coverage));
            bool full=output.All(r=>r.MediaType!=DiskMediaType.Unknown&&r.Bus!=HardwareDiskBus.Unknown&&r.Health is not null&&
                r.OperationalStatus is {Count:>0}&&r.OperationalStatus.All(x=>x!=HardwareDiskOperation.Unknown)&&r.ReliabilityCoverage==HardwareSnapshotCoverage.Available);
            var expected=validRows==0?HardwareSnapshotCoverage.Unavailable:full?HardwareSnapshotCoverage.Available:HardwareSnapshotCoverage.Partial;
            if(s.DiskCoverage!=expected)return false;
            if(validRows>0)disks=output.AsReadOnly();
        }
        else if(HasData(s.DiskCoverage))return false;

        HardwareMemoryBehavior? memory=null;
        if(s.Memory is { } m)
        {
            if(!NullOrRange(m.PhysicalTotalBytes,1,MaximumBytes)||!NullOrRange(m.CommitLimitBytes,1,MaximumBytes)||
                m.PhysicalAvailableBytes is long available&&(m.PhysicalTotalBytes is not long total||available<0||available>total)||
                m.CommitTotalBytes is long used&&(m.CommitLimitBytes is not long limit||used<0||used>limit))return false;
            int valid=new[]{m.PhysicalTotalBytes,m.PhysicalAvailableBytes,m.CommitTotalBytes,m.CommitLimitBytes}.Count(x=>x.HasValue);
            if(s.MemoryCoverage!=Cover(valid,4))return false;
            if(valid>0)memory=m with {};
        }
        else if(HasData(s.MemoryCoverage))return false;

        HardwarePowerBehavior? power=null;
        if(s.Power is { } p)
        {
            if(p.BatteryChargePercent is int charge&&(p.BatteryPresentReported!=true||charge<0||charge>100))return false;
            int valid=(p.OnAcPower.HasValue?1:0)+(p.BatteryPresentReported.HasValue?1:0)+(p.BatteryChargePercent.HasValue?1:0);
            if(s.PowerCoverage!=Cover(valid,p.BatteryPresentReported==false?2:3))return false;
            if(valid>0)power=p with {};
        }
        else if(HasData(s.PowerCoverage))return false;
        if(HasData(s.AcpiCoverage)!=(s.WarmestAcpiZoneC is >0 and <120)||s.WarmestAcpiZoneC.HasValue&&!HasData(s.AcpiCoverage))return false;
        copy=s with {CpuClocks=cpu,Disks=disks,Memory=memory,Power=power};
        return true;
    }

    /// <summary>One highest-priority, exact provider-reported storage cue. Never interprets
    /// cumulative errors as new errors or wear as an imminent failure prediction.</summary>
    public PracticalResolutionCard? CompactCard()
    {
        if(Snapshot?.Disks is not { } disks)return null;
        // A provider-reported current critical condition on any drive outranks amber observations.
        // Ties preserve snapshot order; no stable identity or cross-snapshot comparison is implied.
        string? Critical(HardwareDiskBehavior d) => d.Health==HardwareDiskHealth.Unhealthy ? "Windows: нештатное состояние"
            : d.OperationalStatus?.Contains(HardwareDiskOperation.FailedMedia)==true ? "Windows: отказ носителя"
            : d.OperationalStatus?.Contains(HardwareDiskOperation.NonRecoverableError)==true ? "Windows: неустранимая ошибка"
            : d.OperationalStatus?.Contains(HardwareDiskOperation.PredictiveFailure)==true ? "Windows: прогноз отказа"
            : null;
        string? Warning(HardwareDiskBehavior d) => d.Health==HardwareDiskHealth.Warning ? "Windows: предупреждение"
            : d.OperationalStatus?.Contains(HardwareDiskOperation.Error)==true ? "Windows: ошибка"
            : d.OperationalStatus?.Contains(HardwareDiskOperation.LostCommunication)==true ? "Windows: связь потеряна"
            : d.OperationalStatus?.Contains(HardwareDiskOperation.NoContact)==true ? "Windows: нет связи"
            : d.OperationalStatus?.Contains(HardwareDiskOperation.Degraded)==true ? "Windows: снижение функций"
            : null;
        PracticalResolutionCard HealthCard(HardwareDiskBehavior d,string fact,Severity severity) =>
            new("Проверить накопитель",$"Накопитель №{d.Ordinal}: {fact}.",
                "Сначала сохраните важные файлы на другом физическом накопителе или в облаке. Проверьте устройство официальной утилитой производителя.",
                "Это состояние, сообщённое Windows на момент отдельного снимка, а не установленная причина рывков, точный диагноз или дата отказа.",
                "Opti не менял настройки накопителя. До резервной копии не запускайте нагрузочные проверки.")
            {DisplaySeverity=severity,BriefObserved=fact,CompactNextStep="Сначала резервная копия на другом диске или в облаке."};
        foreach(var d in disks)
            if(Critical(d) is { } fact)return HealthCard(d,fact,Severity.Critical);
        foreach(var d in disks)
            if(Warning(d) is { } fact)return HealthCard(d,fact,Severity.Important);
        var errors=disks.FirstOrDefault(d=>d.UncorrectedErrors is { } reportedErrors&&HasData(reportedErrors.Coverage)&&(reportedErrors.Reads is >0||reportedErrors.Writes is >0));
        if(errors is {UncorrectedErrors:{ } e})
            return new("Проверить ошибки накопителя",$"Накопитель №{errors.Ordinal}: накопленные неисправленные ошибки чтения {Counter(e.Reads)}, записи {Counter(e.Writes)}.",
                "Сначала сохраните важные файлы на другом физическом накопителе или в облаке. Сверьте счётчики официальной утилитой производителя.",
                "Счётчики накопленные, а не новые ошибки за игровой сеанс. Устройство между снимками не сопоставлено; причина рывков и отказ не установлены.",
                "Opti не изменял накопитель и не запускал нагрузочные проверки.")
            {DisplaySeverity=Severity.Important,BriefObserved="Накопленные ошибки",CompactNextStep="Проверьте резервную копию и утилиту производителя."};
        // NVMe transport permits wear evidence even if MediaType is unknown, but not a contradictory HDD.
        // WMI Wear is the provider's consumed-endurance estimate; it is not raw NVMe SMART or physical free space.
        var wear=disks.FirstOrDefault(d=>HasData(d.ReliabilityCoverage)&&d.WearPercent>=90&&
            d.MediaType!=DiskMediaType.Hdd&&d.Bus!=HardwareDiskBus.Virtual&&(d.MediaType==DiskMediaType.Ssd||d.Bus==HardwareDiskBus.Nvme));
        if(wear is { } w)
            return new("Проверить износ накопителя",$"Накопитель №{w.Ordinal}: поставщик сообщает износ {w.WearPercent}% (100% — расчётный предел).",
                "Проверьте резервную копию важных файлов и сверяйтесь с официальной утилитой производителя.",
                "Это оценка израсходованного ресурса, а не процент свободного места, подтверждение неисправности или предсказание даты отказа.",
                "Оптимизация и очистка не выполнялись.")
            {DisplaySeverity=Severity.Important,BriefObserved=$"Износ: {w.WearPercent}%",CompactNextStep="Проверьте резервную копию и ресурс в утилите производителя."};
        var hot=disks.FirstOrDefault(d=>HasData(d.ReliabilityCoverage)&&d.TemperatureC is int t&&d.ReportedTemperatureLimitC is int limit&&t>=limit);
        if(hot is { } h)
            return new("Проверить охлаждение накопителя",$"Накопитель №{h.Ordinal}: {h.TemperatureC} °C, сообщённая граница нормальной работы {h.ReportedTemperatureLimitC} °C.",
                "Проверьте охлаждение и повторите измерение в сопоставимых условиях.",
                "Это отдельный снимок, не исторический максимум или доказанный троттлинг.","Настройки и охлаждение Opti не менял.")
            {DisplaySeverity=Severity.Important,BriefObserved=$"{h.TemperatureC} °C",CompactNextStep="Проверьте охлаждение."};
        // Microsoft documents >10 seconds as a potential disk/HBA problem. This is a resettable
        // provider maximum without an occurrence timestamp; do not override existing health cues.
        var slow=disks.FirstOrDefault(d=>d.LatencyMaxima is { } l&&HasData(l.Coverage)&&
            (l.ReadMs>HardwareDiskLatencyMaxima.AdvisoryThresholdMilliseconds||l.WriteMs>HardwareDiskLatencyMaxima.AdvisoryThresholdMilliseconds||
             l.FlushMs>HardwareDiskLatencyMaxima.AdvisoryThresholdMilliseconds));
        if(slow is {LatencyMaxima:{ } m})
            return new("Проверить задержки накопителя",$"Накопитель №{slow.Ordinal}: сообщённые максимумы задержек чтение {Latency(m.ReadMs)}, запись {Latency(m.WriteMs)}, сброс {Latency(m.FlushMs)}.",
                "Проверьте резервную копию и накопитель/контроллер официальными средствами производителя. Если проблема повторяется, проверьте кабель и системные события.",
                "Windows сообщает накопленный, сбрасываемый максимум без времени события. Значение выше 10 секунд может указывать на проблему устройства или контроллера, но не доказывает текущие задержки игры, повторяемость или отказ.",
                "Opti не сбрасывал счётчики, не менял настройки, не запускал нагрузочные проверки.")
            {DisplaySeverity=Severity.Important,BriefObserved="Максимум: "+Latency(Math.Max(Math.Max(m.ReadMs??0,m.WriteMs??0),m.FlushMs??0)),CompactNextStep="Проверьте резервную копию, накопитель и контроллер."};
        return null;
    }
    private static string Latency(ulong? n)=>n is ulong v?v.ToString("0",Ru)+" мс":"нет данных";
    private static string Health(HardwareDiskHealth? value)=>value switch {HardwareDiskHealth.Healthy=>"нормальное состояние",HardwareDiskHealth.Warning=>"предупреждение",HardwareDiskHealth.Unhealthy=>"нештатное состояние",_=>"нет данных"};
    private static string Status(HardwareSnapshotCoverage value)=>value switch {HardwareSnapshotCoverage.Available=>"прочитано",HardwareSnapshotCoverage.Partial=>"частично",HardwareSnapshotCoverage.Failed=>"ошибка чтения",HardwareSnapshotCoverage.LimitReached=>"ограничение объёма",HardwareSnapshotCoverage.BudgetElapsed=>"время чтения истекло",HardwareSnapshotCoverage.Busy=>"источник занят",_=>"данных нет"};
    private static string Operation(HardwareDiskOperation s)=>s switch {HardwareDiskOperation.Ok=>"OK",HardwareDiskOperation.Degraded=>"снижение функциональности",HardwareDiskOperation.PredictiveFailure=>"прогноз отказа",HardwareDiskOperation.Error=>"ошибка",HardwareDiskOperation.NonRecoverableError=>"неустранимая ошибка",HardwareDiskOperation.NoContact=>"нет связи",HardwareDiskOperation.LostCommunication=>"связь потеряна",HardwareDiskOperation.FailedMedia=>"отказ носителя",_=>"неизвестно"};
    private static string Value(int? v,string unit)=>v is int n?$"{n} {unit}":"нет данных";
    private static string Counter(ulong? n)=>n is ulong v?v.ToString("0",Ru):"нет данных";
    private static string Bytes(long? b)=>b is long n?$"{(n/(double)(1L<<30)).ToString("0.##",Ru)} ГиБ":"нет данных";
    public IEnumerable<string> DetailLines(bool includeLatencyMaxima=true)
    {
        if(Snapshot is not { } s){yield return "Отдельный аппаратный снимок не подтверждён; показания неизвестны.";yield break;}
        yield return $"Отдельный аппаратный снимок после системного окна: {s.StartedUtc:dd.MM.yyyy HH:mm:ss}–{s.EndedUtc:HH:mm:ss} UTC. Источники читались последовательно, не в один момент игры.";
        yield return $"CPU, сообщённые скорости SMBIOS/WMI: {Status(s.CpuCoverage)}; это не измеренные покадровые частоты, boost или троттлинг.";
        if(s.CpuClocks is { } clocks)foreach(var c in clocks)yield return $"CPU №{c.Ordinal}: текущая сообщённая {Value(c.ReportedCurrentMhz,"МГц")}; максимальная сообщённая {Value(c.ReportedMaximumMhz,"МГц")}.";
        yield return $"Накопители: {Status(s.DiskCoverage)}. Номера относятся только к этому снимку; состояние и износ не тождественны.";
        if(s.Disks is { } disks)foreach(var d in disks)
        {
            yield return $"Накопитель №{d.Ordinal}: тип {d.MediaType}, шина {d.Bus}, состояние Windows: {Health(d.Health)}; рабочие состояния: {(d.OperationalStatus is { } ops?string.Join(", ",ops.Select(Operation)):"нет данных")}.";
            yield return $"Накопитель №{d.Ordinal}, счётчики надёжности: {Status(d.ReliabilityCoverage)}; температура {Value(d.TemperatureC,"°C")}; сообщённая граница нормальной работы {Value(d.ReportedTemperatureLimitC,"°C")}; износ {Value(d.WearPercent,"%")} (не свободное место).";
            if(d.UncorrectedErrors is { } errors)
                yield return $"Накопитель №{d.Ordinal}, накопленные неисправленные ошибки (сообщены устройством): {Status(errors.Coverage)}; чтение {Counter(errors.Reads)}, запись {Counter(errors.Writes)}. Между снимками устройство не сопоставлено; это не новые ошибки, не причина задержек и не прогноз отказа.";
            if(includeLatencyMaxima&&d.LatencyMaxima is { } l)
                yield return $"Накопитель №{d.Ordinal}, максимумы задержек, сообщённые устройством: {Status(l.Coverage)}; чтение {Latency(l.ReadMs)}, запись {Latency(l.WriteMs)}, сброс {Latency(l.FlushMs)}. Сбрасываемая история, без времени события; не задержки текущего окна.";
        }
        yield return $"ОЗУ и commit: {Status(s.MemoryCoverage)}. Commit — обязательства по памяти, не занятая физическая ОЗУ.";
        if(s.Memory is { } m)yield return $"Физическая ОЗУ: доступно {Bytes(m.PhysicalAvailableBytes)}, всего {Bytes(m.PhysicalTotalBytes)}; commit: {Bytes(m.CommitTotalBytes)} из лимита {Bytes(m.CommitLimitBytes)}. Это отдельный снимок, не доказанная причина фризов.";
        yield return $"Питание: {Status(s.PowerCoverage)}.";
        if(s.Power is { } p)yield return $"Сеть: {(p.OnAcPower==true?"подключена":p.OnAcPower==false?"не подключена":"неизвестно")}; батарея: {(p.BatteryPresentReported==true?"подтверждена":p.BatteryPresentReported==false?"отсутствие подтверждено":"неизвестно")}; заряд {Value(p.BatteryChargePercent,"%")} (не износ).";
        yield return $"Зоны ACPI: {Status(s.AcpiCoverage)}; максимальная из прочитанных валидных зон {(s.WarmestAcpiZoneC is double zone?$"{zone.ToString("0.#",Ru)} °C":"нет данных")}; компонент неизвестен.";
        yield return "Температура пакета CPU, температура/мощность GPU и обороты вентиляторов: источник не подтверждён, данных нет. Изменения настроек и эффект FPS не устанавливались.";
    }
}
