using System.Net;
using System.Globalization;
using System.Text;
using Opti.Workflow.Monitoring;

namespace Opti.Workflow.Reports;

/// <summary>One actionable user-choice card from validated evidence, never a diagnosis of a process or automatic fix.</summary>
public sealed record PracticalResolutionCard(string Title,string Observed,string NextTest,string CheckResult,string Tradeoff)
{
    // Optional, explicit Home presentation only; never inferred from an arbitrary title or cut from the detailed text.
    // Omitting it preserves the original card and report semantics. It is not approval/action authority.
    [System.Text.Json.Serialization.JsonIgnore]
    public string? CompactNextStep { get; init; }

    // Optional bounded, typed observation for the brief Home row; never action authority.
    [System.Text.Json.Serialization.JsonIgnore]
    public string? BriefObserved { get; init; }

    // Presentation only; never inferred from title/color and never serialized as action authority.
    [System.Text.Json.Serialization.JsonIgnore]
    public Opti.Core.Findings.Severity? DisplaySeverity { get; init; }
}

/// <summary>Practical guidance for an active game + browser/remote/audio/recording workload. Fixed text,
/// no detection of those applications and no action execution. Source is the existing validated read-only decision.</summary>
public static class PracticalMonitoringResolution
{
    public static IReadOnlyList<PracticalResolutionCard> Project(MonitoringResult observation,ReliabilityResult? reliability=null,bool includeGenericResourceChoices=true, BrainMonitoringReport? brain=null)
    {
        ArgumentNullException.ThrowIfNull(observation);
        return FromDecision(EvaluateSnapshot(observation,reliability),includeGenericResourceChoices, brain?.PersistentPressureFor(observation,reliability));
    }

    // Report input may expose IReadOnlyList with bounded indexed access only; never enumerate untrusted
    // renderer collections through the decision engine, nor manufacture missing rows from means.
    internal static DiagnosticDecisionResult? EvaluateSnapshot(MonitoringResult observation,ReliabilityResult? reliability)
    {
        static T[]? Copy<T>(IReadOnlyList<T>? list,int maximum)
        {
            if(list is null)return null;
            int count=list.Count;
            if(count<0 || count>maximum)return null;
            var copy=new T[count];
            for(int i=0;i<count;i++)copy[i]=list[i];
            return copy;
        }
        try
        {
            var metrics=Copy(observation.Metrics,18);
            if(metrics is null)return null;
            MemoryReadSlotSummary? joint=null;
            if(observation.MemoryReadSlots is { } jointInput && Copy(jointInput.Rows,4) is { Length:4 } jointRows)
                joint=new(jointRows);
            ReliabilityResult? boundedReliability=null;
            if(reliability is not null && Copy(reliability.Sources,Enum.GetValues<ReliabilitySource>().Length) is { } sourceRows)
            {
                var bounded=new List<ReliabilitySourceSummary>(sourceRows.Length);
                foreach(var source in sourceRows)
                {
                    if(source is null) { bounded.Add(null!); continue; }
                    // Preserve source identity/duplicates even when its event collection is malformed.
                    // An oversized sentinel is rejected by the existing decision validator, never treated as zero events.
                    bounded.Add(source with { Events=Copy(source.Events,5) ?? new ReliabilityEventCount[6] });
                }
                boundedReliability=reliability with { Sources=bounded.ToArray() };
            }
            var completed=observation with { Metrics=metrics,MemoryReadSlots=joint };
            return DiagnosticDecisionEngine.Evaluate(new(completed,boundedReliability,null,completed.EndedUtc,DiagnosticDecisionScope.SystemMonitorAll), observation);
        }
        catch(Exception ex) when(ex is ArgumentException or InvalidOperationException or IndexOutOfRangeException or OverflowException)
        { return null; }
    }

    internal static IReadOnlyList<PracticalResolutionCard> FromDecision(DiagnosticDecisionResult? decision,bool includeGenericResourceChoices=true, BrainPersistentPressure? persistentPressure=null)
    {
        if(decision is null)return [];
        // Missing coverage, import classifier and synthetic material cannot masquerade as an observed bottleneck.
        static bool Covered(DiagnosticDecisionEvidence e)=>e.Source is DiagnosticEvidenceSource.PassiveMonitoring or DiagnosticEvidenceSource.JointPollingReceipt
            && e.Strength is DiagnosticEvidenceStrength.ObservedCoveredWindow or DiagnosticEvidenceStrength.RepeatedIndependentWindows or DiagnosticEvidenceStrength.CoObservedWithinPolls;
        static bool Event(DiagnosticDecisionEvidence e)=>e.Source==DiagnosticEvidenceSource.RetainedWindowsEvents
            && e.Strength==DiagnosticEvidenceStrength.TemporalEventClue;
        var result=new List<PracticalResolutionCard>();var seen=new HashSet<DiagnosticDecisionStep>();
        foreach(var step in decision.NextSteps)
        {
            if(result.Count>=4)break;
            if(!seen.Add(step.Step) || decision.StabilityStop && step.Step!=DiagnosticDecisionStep.ReviewStabilityFirst)continue;
            // An accepted class-counter choice is more specific (or reports why no choice is justified).
            // Avoid competing generic Chrome/OBS/storage suggestions in that same workload context.
            if(!includeGenericResourceChoices && step.Step is (DiagnosticDecisionStep.CheckMemoryAndCommit or
                DiagnosticDecisionStep.CheckCpuAndBackground or DiagnosticDecisionStep.CheckActiveStorageIo))continue;
            var evidence=step.Evidence;
            bool Reason(params DiagnosticDecisionReason[] reasons)=>evidence.Any(e=>Covered(e)&&reasons.Contains(e.Reason));
            bool cpuIrqTogether=evidence.Any(e=>e.Reason==DiagnosticDecisionReason.InterruptHighWithHighCpuPolls&&JointInterruptReading(e));
            bool cpuIrqSeparate=evidence.Any(e=>e.Reason==DiagnosticDecisionReason.InterruptHighWithLowCpuPolls&&JointInterruptReading(e));
            // These fixed suggestions are user choices, not detected OBS/Chrome settings. Official guidance:
            // https://support.google.com/chrome/answer/12929150
            // https://obsproject.com/kb/hardware-encoding
            // https://obsproject.com/kb/encoding-performance-troubleshooting
            PracticalResolutionCard? card=step.Step switch
            {
                DiagnosticDecisionStep.ReviewStabilityFirst when evidence.Any(Event)=>new("Сначала стабильность",
                    "В доступных событиях Windows есть основание проверить стабильность; причина не установлена.",
                    "Сверьте время события с моментом рывка. Сначала проверьте состояние накопителя, питания или драйвера по соответствующему событию и официальной диагностике.",
                    "Повторите тот же участок с рабочими приложениями после выяснения причины.","Не выполняйте пакет настроек ради исчезновения записи; удалённое подключение, звук и запись не отключаются."),
                DiagnosticDecisionStep.CheckMemoryAndCommit when Reason(DiagnosticDecisionReason.HighMeanMemoryUsed,DiagnosticDecisionReason.NearCommitLimit,DiagnosticDecisionReason.RecordedPagesInput,
                    DiagnosticDecisionReason.PressurePageReadsTogether,DiagnosticDecisionReason.PressureWithoutPageReads,DiagnosticDecisionReason.PageReadsWithoutHighPressure,DiagnosticDecisionReason.ElevatedReadWithPressureAndPageReads)=>new("Память при работающем браузере",
                    "В подтверждённых опросах есть сигналы занятости памяти или чтения страниц. Это не доказанная подкачка конкретной программы.",
                    "В Chrome проверьте «Настройки → Производительность → Экономия памяти». По своему выбору освободите только неиспользуемые вкладки; рабочие сайты добавьте в список всегда активных. Оставьте удалённую работу, музыку и запись включёнными.",
                    "Повторите тот же участок; смотрите минимум доступной памяти, commit и страницы ввода в память отдельно.",
                    "Вкладки могут перезагружаться. Если при всех необходимых приложениях запас стабильно исчерпан даже после экономии неактивных вкладок, нужна дополнительная физическая RAM или меньший объём работы. Opti не создаёт физическую память; объём апгрейда без замера не назначается."),
                DiagnosticDecisionStep.CheckCpuAndBackground when Reason(DiagnosticDecisionReason.HighMeanCpu,DiagnosticDecisionReason.RepeatedElevatedCpuReadGroups)=>new("Игра и запись: нагрузка CPU",
                    Reason(DiagnosticDecisionReason.RepeatedElevatedCpuReadGroups)
                        ? "Высокие общесистемные показания CPU повторились в группах с подтверждённым снижением между ними, хотя среднее за окно ниже порога. Длительность нагрузки, нужный процесс и причина рывка не определены."
                        : "При достаточном покрытии замечена высокая средняя занятость CPU. Нужный процесс и причина рывка не определены.",
                    "Не закрывайте браузер, удалённую работу или звук. Если используете OBS, откройте его статистику: при задержке кодирования и программном кодеке рассмотрите поддерживаемый аппаратный кодек; проверьте качество отдельной пробной записью. При задержке рендера оставьте захвату запас GPU через выбранный лимит кадров или качество графики.",
                    "Повторите ту же сцену с записью; сравните CPU и счётчики пропущенных кадров рендера и кодирования в OBS, отдельно от FPS игры.",
                    "Аппаратное кодирование зависит от оборудования, а качество при том же битрейте может измениться. Снижение лимита кадров/разрешения — выбор пользователя; Opti не меняет OBS и не понижает приоритет рабочих программ."),
                DiagnosticDecisionStep.CheckActiveStorageIo when Reason(DiagnosticDecisionReason.ActiveDiskQueue,DiagnosticDecisionReason.ActiveDiskLatency,
                    DiagnosticDecisionReason.ElevatedReadWithPressureAndPageReads,DiagnosticDecisionReason.ElevatedReadWithoutPressureOrPageReads,DiagnosticDecisionReason.ElevatedReadWithOtherMemorySignals)=>new("Активный ввод-вывод и запись",
                    "В покрытых опросах заметны очередь или задержка активного ввода-вывода. Конкретный диск или виновник не определены.",
                    "В той же сцене проверьте, на какой накопитель идёт запись, свободное место и операции чтения/записи. Если подтверждён накопитель записи, выберите достаточный свободный и более быстрый локальный накопитель только для следующей пробной записи.",
                    "Сравните IOPS, задержку операций и очередь при работающей записи; не отключайте удалённую сессию или музыку.",
                    "Перенос места записи и снижение качества — отдельный выбор. Существующие записи не перемещаются и не удаляются."),
                DiagnosticDecisionStep.MeasureInterruptDurations when Reason(DiagnosticDecisionReason.HighMeanInterruptCpuShare, DiagnosticDecisionReason.RepeatedElevatedInterruptCpuShare)=>new("Прерывания и звук",
                    "Покрытые счётчики показывают долю CPU на прерывания, но не длительность отдельного прерывания." +
                    (Reason(DiagnosticDecisionReason.RepeatedElevatedInterruptCpuShare) ? " Повышенные показания повторились в группах, между которыми был подтверждённый более низкий опрос." : "") +
                    (cpuIrqTogether && cpuIrqSeparate ? " Повышенные DPC/ISR отмечены в одних опросах как при высоком, так и при более низком CPU." :
                        cpuIrqTogether ? " Высокий CPU и повышенные DPC/ISR отмечены в одних опросах." :
                        cpuIrqSeparate ? " Повышенные DPC/ISR отмечены и в опросах при CPU ниже порога высокой нагрузки." : ""),
                    cpuIrqTogether || cpuIrqSeparate
                        ? "Сначала сверяйте время сбоя звука, ввода или удалённой сессии и официальный драйвер соответствующего устройства, отдельно от проверки CPU приложений. Не отключайте звук, сеть и рабочие устройства ради теста."
                        : "Отметьте момент сбоя звука/ввода или удалённой сессии, проверьте официальные драйверы соответствующего устройства. Не отключайте звук, сеть и рабочие устройства ради теста.",
                    "Повторите сцену в тех же условиях; длительность DPC/ISR и конкретный источник требуют отдельного подтверждённого измерения.",
                    "Нет доказательства виновного драйвера; Opti не меняет драйверы по этому измерению."),
                DiagnosticDecisionStep.ReviewDisplayReset when evidence.Any(Event)=>new("Сбой отображения и запись",
                    "В доступном журнале есть относящийся к отображению сигнал, не доказанная причина игры.",
                    "Сверьте время сбоев с OBS и игрой, проверьте версию графического драйвера по официальным источникам. Для пробы уменьшите только один параметр качества графики или частоты записи, если согласны.",
                    "Сравните повтор той же сцены и ошибки рендера OBS; не принимайте событие за измерение FPS.","Качество/частота записи остаются выбором пользователя; нет автоматической установки драйверов."),
                DiagnosticDecisionStep.ReviewDnsClientEvents when evidence.FirstOrDefault(e=>Event(e)&&
                    e.Reason==DiagnosticDecisionReason.DnsClientEventClue&&e.EventSource==ReliabilitySource.DnsClient&&e.EventId==1014&&
                    e.RetainedRecordCount is >=2 and <=WindowsReliabilityEvidence.MaximumRecordsPerSource&&
                    e.EventSourceCoverage is ReliabilityQueryState.CompleteRetained or ReliabilityQueryState.PartialLimit) is { } dns
                    =>new("DNS: повторные записи Windows",
                        $"В этом наблюдении найдено {dns.RetainedRecordCount} записей DNS Client 1014." +
                        (dns.EventSourceCoverage==ReliabilityQueryState.PartialLimit?" Выборка неполная.":""),
                        "Если в это время были сбои подключения, проверьте текущий адаптер и согласованные настройки DNS с администратором или провайдером.",
                        "Это совпадение по времени, не доказательство сбоев конкретного сервера, игры или WAN. Пинг и потери не измерялись этим чтением.",
                        "Это чтение не отправляет внешних запросов и не меняет DNS, VPN, прокси или маршруты.")
                    {BriefObserved=$"DNS 1014: {dns.RetainedRecordCount} записей"},
                _=>null,
            };
            if(card is not null)
            {
                var details=evidence.Where(Covered).OrderByDescending(JointInterruptReading).Select(Reading).Where(x=>x is not null).Distinct().Take(2).ToArray();
                if(details.Length>0)card=card with { Observed=card.Observed+" Показания: "+string.Join("; ",details)+"." };
                // Only already qualified typed steps get a short, conditional next step.
                card=card with { CompactNextStep=step.Step switch
                {
                    DiagnosticDecisionStep.ReviewStabilityFirst=>"Проверьте журнал и оборудование до изменения настроек.",
                    DiagnosticDecisionStep.CheckMemoryAndCommit=>"Если используете Chrome: экономия памяти только для неактивных вкладок.",
                    DiagnosticDecisionStep.CheckCpuAndBackground=>"Если работает OBS: откройте статистику рендера и кодирования.",
                    DiagnosticDecisionStep.CheckActiveStorageIo=>"При той же нагрузке проверьте накопитель записи и свободное место.",
                    DiagnosticDecisionStep.MeasureInterruptDurations=>cpuIrqTogether || cpuIrqSeparate
                        ? "Сверьте сбой звука/ввода и драйвер отдельно от нагрузки приложений."
                        : "Отметьте время сбоя; проверьте официальные драйверы устройства.",
                    DiagnosticDecisionStep.ReviewDisplayReset=>"Сверьте время сбоя и проверьте официальный драйвер.",
                    DiagnosticDecisionStep.ReviewDnsClientEvents=>"Сверьте время сбоя подключения и настройки DNS.",
                    _=>null,
                }};
                if(step.Step==DiagnosticDecisionStep.CheckCpuAndBackground && Reason(DiagnosticDecisionReason.RepeatedElevatedCpuReadGroups))
                    card=card with { BriefObserved="CPU: повторные высокие показания" };
                if(step.Step==DiagnosticDecisionStep.MeasureInterruptDurations && (cpuIrqTogether || cpuIrqSeparate))
                    card=card with { BriefObserved=cpuIrqTogether && cpuIrqSeparate ? "DPC/ISR: разные уровни CPU" :
                        cpuIrqTogether ? "CPU и DPC/ISR: совместные опросы" : "DPC/ISR и более низкий CPU" };
                result.Add(!decision.StabilityStop && persistentPressure is not null ? persistentPressure.Enrich(step.Step,card) : card);
            }
        }
        return Array.AsReadOnly(result.ToArray());
    }

    private static bool JointInterruptReading(DiagnosticDecisionEvidence e) =>
        e.Reason is DiagnosticDecisionReason.InterruptHighWithHighCpuPolls or DiagnosticDecisionReason.InterruptHighWithLowCpuPolls &&
        e.Source==DiagnosticEvidenceSource.JointPollingReceipt && e.Strength==DiagnosticEvidenceStrength.CoObservedWithinPolls &&
        e.CoverageKind==DiagnosticCoverageKind.MonitoringSlots && e.Metric is MonitoringMetric.DpcPercent or MonitoringMetric.InterruptPercent &&
        e.Expected is >=12 and <=720 && e.Covered is int covered && covered<=e.Expected && covered*100>=e.Expected*80 &&
        e.PatternSlots is >=3 && e.PatternSlots<=covered && e.WindowAverage is null &&
        e.WindowMaximum is double peak && double.IsFinite(peak) && peak>=InterruptTimeEvidence.ReviewPercent && peak<=100;

    private static string? Reading(DiagnosticDecisionEvidence e)
    {
        if(JointInterruptReading(e))
            return $"{InterruptTimeEvidence.Label(e.Metric!.Value)} ≥10% CPU и CPU {(e.Reason==DiagnosticDecisionReason.InterruptHighWithHighCpuPolls ? "≥85%" : "<70%")} в {e.PatternSlots}/{e.Covered} совместных опросах (охват {e.Covered}/{e.Expected})";
        if (e.Reason == DiagnosticDecisionReason.RepeatedElevatedCpuReadGroups &&
            e.CoverageKind == DiagnosticCoverageKind.MonitoringSlots && e.Metric == MonitoringMetric.CpuPercent &&
            e.Expected is >= 12 and <= 720 && e.Covered is { } cpuCovered && cpuCovered <= e.Expected &&
            cpuCovered * 100 >= e.Expected * 80 && e.PatternSlots is >= 3 && e.PatternSlots <= cpuCovered &&
            e.WindowMaximum is double cpuPeak && double.IsFinite(cpuPeak) && cpuPeak is >= InterruptTimeEvidence.CpuReviewPercent and <= 100)
            return $"CPU: ≥85% в {e.PatternSlots}/{cpuCovered} подтверждённых опросах, максимум {cpuPeak.ToString("0.##",CultureInfo.GetCultureInfo("ru-RU"))}%, охват {cpuCovered}/{e.Expected}";
        if (e.Reason == DiagnosticDecisionReason.RepeatedElevatedInterruptCpuShare &&
            e.CoverageKind == DiagnosticCoverageKind.MonitoringSlots &&
            e.Metric is MonitoringMetric.DpcPercent or MonitoringMetric.InterruptPercent &&
            e.Expected is >= 12 and <= 720 && e.Covered is { } coveredBurst && coveredBurst <= e.Expected &&
            coveredBurst * 100 >= e.Expected * 80 && e.PatternSlots is >= 3 && e.PatternSlots <= coveredBurst &&
            e.WindowMaximum is double peak && double.IsFinite(peak) && peak is >= 10 and <= 100)
            return $"{InterruptTimeEvidence.Label(e.Metric.Value)}: ≥10% CPU в {e.PatternSlots}/{coveredBurst} подтверждённых опросах, максимум {peak.ToString("0.##",CultureInfo.GetCultureInfo("ru-RU"))}%, охват {coveredBurst}/{e.Expected}";
        if(e.CoverageKind!=DiagnosticCoverageKind.MonitoringSlots || e.Covered is not int covered || e.Expected is not int expected
            || covered<=0 || expected is <1 or >720 || covered>expected || e.WindowAverage is not double value
            || !double.IsFinite(value) || value<0 || value>1e12)return null;
        var label=e.Metric switch
        {
            MonitoringMetric.CpuPercent=>("CPU","%"), MonitoringMetric.MemoryUsedPercent=>("RAM","%"),
            MonitoringMetric.CommitUsedPercent=>("Commit","%"), MonitoringMetric.MemoryPagesInputPerSecond=>("Ввод страниц","стр./с"),
            MonitoringMetric.DiskQueueLength=>("Очередь диска","операций"),
            MonitoringMetric.DiskAverageReadLatencyMilliseconds=>("Чтение","мс"), MonitoringMetric.DiskAverageWriteLatencyMilliseconds=>("Запись","мс"),
            MonitoringMetric.DpcPercent=>("DPC","% CPU"), MonitoringMetric.InterruptPercent=>("ISR","% CPU"), _=>("",""),
        };
        if(label.Item1.Length==0)return null;
        return $"{label.Item1}: среднее {value.ToString("0.##",CultureInfo.GetCultureInfo("ru-RU"))} {label.Item2}, опросов {covered}/{expected}";
    }

    internal static void AppendHtml(StringBuilder html,IReadOnlyList<PracticalResolutionCard> cards,bool workloadChoiceShown=false)
    {
        static string E(string text)=>WebUtility.HtmlEncode(text);
        if(cards.Count==0 && workloadChoiceShown)return;
        html.Append("<section><h2>Что можно проверить, не закрывая рабочие приложения</h2>");
        if(cards.Count==0)html.Append("<p>По доступным покрытым данным нет основания выбрать конкретное ресурсное исправление. Повторите тот же участок с нужными приложениями, звуком, удалённым подключением и записью; отметьте момент рывка. Сравните системные показатели, не выдавая их за FPS.</p>");
        foreach(var card in cards)html.Append("<h3>").Append(E(card.Title)).Append("</h3><p>").Append(E(card.Observed)).Append("</p><p><strong>Следующая проверка:</strong> ")
            .Append(E(card.NextTest)).Append("</p><p><strong>Что сравнить:</strong> ").Append(E(card.CheckResult)).Append("</p><p><strong>Граница:</strong> ").Append(E(card.Tradeoff)).Append("</p>");
        html.Append("</section>");
    }
}
