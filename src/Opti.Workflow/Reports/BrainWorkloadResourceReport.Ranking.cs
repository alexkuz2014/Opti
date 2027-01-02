using Opti.Native;
using Opti.Workflow.Monitoring;

namespace Opti.Workflow.Reports;

public sealed partial class BrainWorkloadResourceReport
{
    // Provisional *choice of which check to show*, not hardware limits, diagnosis or calibrated risk.
    // Never score or compare unlike units. Every candidate and peer must cover the same complete
    // initial cohort for the chosen metric; a different missing metric need not invalidate this one.
    private enum RankMetric { PrivateResident, PrivateCommit, CpuCapacity, TransferBytes }
    private sealed record Ranked(RankMetric Metric, Group First, Group Next, int GroupCount);
    private const double SeparationRatio = 1.25;
    private static double SeparationFloor(RankMetric metric) => metric switch
    {
        RankMetric.CpuCapacity => 1, // percentage point of logical capacity
        RankMetric.TransferBytes => 256 * 1024, // bytes, not a transfer rate
        _ => 64 * 1024 * 1024, // bytes of one specific memory metric
    };

    private static bool CoveredStep(DiagnosticDecisionResult? decision, DiagnosticDecisionStep step,
        params DiagnosticDecisionReason[] reasons) => decision?.NextSteps.Any(s => s.Step == step && s.Evidence.Any(e =>
            (e.Source is DiagnosticEvidenceSource.PassiveMonitoring or DiagnosticEvidenceSource.JointPollingReceipt) &&
            (e.Strength is DiagnosticEvidenceStrength.ObservedCoveredWindow or DiagnosticEvidenceStrength.CoObservedWithinPolls or DiagnosticEvidenceStrength.RepeatedIndependentWindows) &&
            (reasons.Length == 0 || reasons.Contains(e.Reason)))) == true;

    private IEnumerable<RankMetric> RelevantMetrics(DiagnosticDecisionResult? decision)
    {
        if (Scope == ObservationScope.FollowingCoveredPressurePolls && PressureTrigger is { } trigger)
        {
            bool memory = trigger.MemoryPressurePolls >= 2 && MemoryReadEvidence.Pressure(trigger.RamUsedPercent, trigger.CommitUsedPercent);
            if (memory && trigger.RamUsedPercent >= MemoryReadEvidence.PhysicalUsedReviewPercent) yield return RankMetric.PrivateResident;
            if (memory && trigger.CommitUsedPercent >= MemoryReadEvidence.CommitUsedReviewPercent) yield return RankMetric.PrivateCommit;
            if (trigger.CpuPressurePolls >= 2 && trigger.CpuPercent >= 85) yield return RankMetric.CpuCapacity;
            if (memory && trigger.PressureAndPageInputPolls > 0) yield return RankMetric.TransferBytes;
            yield break;
        }
        // If only joint memory pressure is known (not which dimension), each memory metric may be
        // useful to investigate separately. A commit ranking never stands in for physical RAM.
        bool resident = CoveredStep(decision, DiagnosticDecisionStep.CheckMemoryAndCommit, DiagnosticDecisionReason.HighMeanMemoryUsed);
        bool commit = CoveredStep(decision, DiagnosticDecisionStep.CheckMemoryAndCommit, DiagnosticDecisionReason.NearCommitLimit);
        bool joint = !resident && !commit && CoveredStep(decision, DiagnosticDecisionStep.CheckMemoryAndCommit,
            DiagnosticDecisionReason.PressurePageReadsTogether, DiagnosticDecisionReason.PressureWithoutPageReads,
            DiagnosticDecisionReason.ElevatedReadWithPressureAndPageReads);
        if (resident || joint) yield return RankMetric.PrivateResident;
        if (commit || joint) yield return RankMetric.PrivateCommit;
        if (CoveredStep(decision, DiagnosticDecisionStep.CheckCpuAndBackground, DiagnosticDecisionReason.HighMeanCpu, DiagnosticDecisionReason.RepeatedElevatedCpuReadGroups)) yield return RankMetric.CpuCapacity;
        if (CoveredStep(decision, DiagnosticDecisionStep.CheckActiveStorageIo)) yield return RankMetric.TransferBytes;
    }

    private static long? TotalTransfers(Group g) =>
        g.ReadIo.Covered == g.InitialCandidates && g.WriteIo.Covered == g.InitialCandidates && g.OtherIo.Covered == g.InitialCandidates &&
        g.ReadIo.TransferBytes is long read && g.WriteIo.TransferBytes is long write && g.OtherIo.TransferBytes is long other
            ? checked(read + write + other) : null;

    private static double? Value(Group g, RankMetric metric) => metric switch
    {
        RankMetric.PrivateResident when g.PrivateResident.Covered == g.InitialCandidates => g.PrivateResident.LastBytes,
        RankMetric.PrivateCommit when g.PrivateCommit.Covered == g.InitialCandidates => g.PrivateCommit.LastBytes,
        RankMetric.CpuCapacity when g.Cpu.Covered == g.InitialCandidates && !g.Cpu.InconsistentAggregate => g.Cpu.CapacityPercent,
        RankMetric.TransferBytes => TotalTransfers(g),
        _ => null,
    };

    private Ranked? Rank(RankMetric metric, out bool comparable)
    {
        comparable = false;
        if (EnumerationComplete != true || LimitReached != false || Groups is null) return null;
        var present = Groups.Where(g => g.InitialCandidates > 0).ToArray();
        if (present.Length < 2 || present.Any(g => g.PairedProcesses != g.InitialCandidates)) return null;
        // CPU is per-pair time-normalized, I/O is not. Both need close observation lengths to
        // support this approximate descriptive ordering; never infer exact simultaneous reads.
        if (metric is RankMetric.CpuCapacity or RankMetric.TransferBytes)
        {
            if (present.Any(g => g.MinimumPairedMilliseconds is null || g.MaximumPairedMilliseconds is null)) return null;
            var lo = present.Min(g => g.MinimumPairedMilliseconds!.Value);
            var hi = present.Max(g => g.MaximumPairedMilliseconds!.Value);
            if (hi - lo > Math.Min(250, lo * 0.1)) return null;
        }
        var values = present.Select(g => (Group: g, Value: Value(g, metric))).ToArray();
        if (values.Any(v => v.Value is null)) return null;
        // Independently estimated staggered CPU shares need not sum to a coherent capacity.
        if (metric == RankMetric.CpuCapacity && values.Sum(v => v.Value!.Value) > 100) return null;
        comparable = true;
        var ordered = values.OrderByDescending(v => v.Value!.Value).ThenBy(v => v.Group.Class).ToArray();
        var first = ordered[0].Value!.Value; var next = ordered[1].Value!.Value;
        if (first - next < SeparationFloor(metric) || first < next * SeparationRatio) return null;
        return new(metric, ordered[0].Group, ordered[1].Group, present.Length);
    }

    private static string MetricLabel(RankMetric metric) => metric switch
    {
        RankMetric.PrivateResident => "частная резидентная RAM",
        RankMetric.PrivateCommit => "private commit (не физическая RAM)",
        RankMetric.CpuCapacity => "приблизительная доля логического времени CPU",
        _ => "I/O: суммарные переданные байты чтения, записи и прочих операций (не диск или сеть отдельно)",
    };

    private static string Reading(Group g, RankMetric metric) => metric switch
    {
        RankMetric.PrivateResident => FormatBytes(g.PrivateResident.LastBytes!.Value),
        RankMetric.PrivateCommit => FormatBytes(g.PrivateCommit.LastBytes!.Value),
        RankMetric.CpuCapacity => "≈ " + g.Cpu.CapacityPercent!.Value.ToString("0.##", Ru) + " %",
        _ => FormatBytes(TotalTransfers(g)!.Value),
    };

    // These are optional app-owned checks/settings, never inferred app configuration or actions.
    // Official references: https://support.google.com/chrome/answer/12929150
    // https://support.google.com/chrome/answer/1385029 ; https://obsproject.com/kb/hardware-encoding
    // https://obsproject.com/kb/encoding-performance-troubleshooting
    // https://rustdesk.com/docs/en/self-host/client-configuration/advanced-settings/
    // https://help.steampowered.com/en/faqs/view/71AB-698D-57EB-178C
    private static (string Test, string Compare, string Tradeoff) AppCheck(WorkloadResourceClass kind, RankMetric metric)
    {
        bool memory = metric is RankMetric.PrivateResident or RankMetric.PrivateCommit;
        return kind switch
        {
            WorkloadResourceClass.Chrome when memory => (
                "В Chrome откройте диспетчер задач (Shift+Esc), проверьте вкладки по памяти. В «Производительность → Экономия памяти» оставьте рабочие сайты всегда активными; экономьте только на неиспользуемых вкладках.",
                "Те же вкладки и сцена: отдельно частная RAM, private commit, доступная память и ввод страниц.",
                "Неактивные вкладки могут перезагрузиться. Такой выбор не заменяет физическую RAM; не отключайте рабочие сайты."),
            WorkloadResourceClass.Chrome when metric == RankMetric.CpuCapacity => (
                "В диспетчере задач Chrome (Shift+Esc) проверьте CPU вкладок и расширений. Если подтвердится ненужная фоновая работа, отложите только её; активные вкладки оставьте открытыми.",
                "Те же вкладки и сцена: сравните долю CPU, отзывчивость браузера и удалённой сессии.",
                "Сам счётчик группы не показывает вкладку или расширение."),
            WorkloadResourceClass.Chrome => (
                "Проверьте список загрузок Chrome. Если действительно идёт необязательная загрузка, вручную перенесите её на другое время; активные вкладки и работу оставьте.",
                "Сравните суммарные передачи отдельно от системного дискового I/O и задержки сети.",
                "Сумма I/O не устанавливает, что браузер что-либо загружает."),
            WorkloadResourceClass.Obs when metric == RankMetric.CpuCapacity => (
                "В статистике OBS разделите пропуски рендера и кодирования. Если подтверждены пропуски кодирования с программным кодеком, для отдельной пробной записи проверьте поддерживаемый аппаратный кодировщик; при пропусках рендера в отдельной пробе выберите допустимый лимит кадров или уменьшите один параметр игровой графики.",
                "Тот же сценарий с записью: CPU, статистика рендера и кодирования OBS и качество результата.",
                "Кодек, лимит кадров или качество меняются только по вашему выбору в отдельной пробе; текущую запись не останавливаем."),
            WorkloadResourceClass.Obs when memory => (
                "В OBS проверьте ресурсы реально нужной сцены и источников. В отдельной пробной записи с тем же содержимым оцените один заведомо неиспользуемый источник; не отключайте рабочие захваты.",
                "Сохраните сцену, звук и запись; сверяйте выбранную метрику памяти и качество новой записи.",
                "Расходы памяти конкретного источника и экономия пока не измерены."),
            WorkloadResourceClass.Obs => (
                "Проверьте, где сохраняется запись OBS, свободное место и системную очередь накопителя. Если нагрузка записи отдельно подтверждена, для следующей пробной записи выберите подходящий свободный накопитель.",
                "Запись и удалённая работа остаются включёнными: сравните системную задержку/очередь и качество записи.",
                "I/O группы не доказывает запись на диск; текущие файлы не переносим и запись не прерываем."),
            WorkloadResourceClass.RustDesk => (
                "Не разрывайте удалённое соединение. Сначала проверьте отзывчивость и читаемость в RustDesk; только если качество позволяет, вручную сравните сбалансированное качество изображения вместо более высокого в той же сессии.",
                "Повторите интерактивную работу: отклик ввода, читаемость, стабильность соединения и выбранную ресурсную метрику отдельно.",
                "При ухудшении связи или читаемости верните прежнее качество; задержка сети этими счётчиками не измерена."),
            WorkloadResourceClass.Steam when !memory => (
                "Откройте очередь загрузок Steam. Только если идёт ненужное сейчас обновление, вручную отложите его; Steam, игру и остальные рабочие программы оставьте запущенными.",
                "Та же сцена: выбранная метрика группы, системный CPU, очередь/задержка диска и отзывчивость удалённой работы отдельно.",
                "Игра, обязательные загрузки и активные операции не приостанавливаются; наличие необязательной загрузки не установлено."),
            WorkloadResourceClass.Steam => (
                "Не закрывайте Steam или игру. Проверьте, какие окна магазина/библиотеки действительно нужны; сначала повторите измерение с теми же активными окнами. Если накопилась ненужная работа клиента, планируйте её на другое время.",
                "Сравните выбранную метрику памяти и общий запас в той же сцене отдельно от commit/RAM другого типа.",
                "Принадлежность расхода окну и выигрыш от изменений не подтверждены."),
            _ => (
                "Оставьте музыку включённой. В Диспетчере задач сверяйте ресурсы Spotify при том же воспроизведении; если есть рывки звука, отметьте их время. Не меняйте качество и устройство вывода ради этой проверки.",
                "Сравните выбранную метрику и бесперебойность звука при той же игровой сцене и удалённой работе.",
                "Источник расхода и экономия пока не подтверждены; первична непрерывность звука."),
        };
    }

    public PracticalResolutionCard? CompactCard(DiagnosticDecisionResult? decision)
    {
        bool pressure = Scope == ObservationScope.FollowingCoveredPressurePolls && PressureTrigger is not null;
        if (Groups is null || decision?.StabilityStop == true || !pressure && !NeedsFollowup(decision)) return null;
        string context = pressure ? "Отдельно после повторных системных показаний (не тот же опрос)" : "Отдельно после системного окна";
        const string title = "Ресурсы приложений: отдельный замер";
        bool comparable = false, missing = false;
        // Priority follows the relevant system signal in fixed order; no combined CPU/RAM/I/O score.
        foreach (var metric in RelevantMetrics(decision))
        {
            var ranked = Rank(metric, out bool valid);
            comparable |= valid; missing |= !valid;
            if (ranked is not { } r) continue;
            var a = AppCheck(r.First.Class, metric);
            string observed = $"По метрике «{MetricLabel(metric)}» среди {r.GroupCount} найденных групп (не всех процессов) с полным покрытием именно этой метрики большее значение у {Label(r.First.Class)}: {Reading(r.First, metric)}{Coverage(r.First.PairedProcesses, r.First.InitialCandidates)}; ближайшая группа {Label(r.Next.Class)}: {Reading(r.Next, metric)}{Coverage(r.Next.PairedProcesses, r.Next.InitialCandidates)}. {context}, {EndedUtc:HH:mm:ss} UTC.";
            return new(title, observed, a.Test, a.Compare,
                a.Tradeoff + " Это порядок следующей проверки, не доказанная причина рывка или FPS. Оставьте игру, рабочие вкладки, удалённую сессию, запись и звук включёнными. Opti не закрывает приложения и не меняет их параметры.");
        }
        string why = EnumerationComplete != true || LimitReached != false ? "Первоначальный список неполон." :
            Groups.Count(g => g.InitialCandidates > 0) < 2 ? "Нет второй обнаруженной группы для сопоставления." :
            missing ? "По части нужных метрик недостаточно покрытия всех найденных процессов или интервалы несопоставимы; подтверждённое различие не выделено." :
            comparable ? "По сопоставимым нужным метрикам нет отчётливого различия между группами." :
            "Системные показания не выделяют подходящую метрику для сравнения групп.";
        return new(title, $"{why} {context}, {EndedUtc:HH:mm:ss} UTC. Нельзя выбрать приложение по имени или отсутствующим данным.",
            "Повторите тот же участок с нужными активными приложениями; откройте подробности покрытия. Не меняйте приложения только из-за неполного замера.",
            "Сравните те же покрытые метрики отдельных групп и системные счётчики; RAM, commit, CPU и I/O не складываются.",
            "Причина рывка и FPS не установлены. Opti не закрывает приложения и не меняет их параметры.");
    }
}
