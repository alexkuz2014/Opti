using System.Net;
using System.Text;
using System.Text.Json;
using Opti.Core.Fixes;
using Opti.Core.Profile;
using Opti.Core.Strategy;
using Opti.Fixes.Backends;
using Opti.Fixes.Catalog;
using Opti.Fixes.Journal;
using Opti.Fixes.Services;
using Opti.Measure.Stats;
using Opti.Workflow;
using Opti.Workflow.Monitoring;
using Opti.Workflow.Reports;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

/// <summary>Invented receipts, synthetic in-memory Apply and deterministic numeric intervals only. Never executes native actions or rollback.</summary>
public sealed class MonitoringPostActionReportTests
{
    private const string Secret = "PRIVATE_SYNTHETIC_RECEIPT_VALUE";
    private const string SessionId = "PRIVATE_SYNTHETIC_SESSION_ID";
    private const string FixA = "PRIVATE_FIX_A", FixB = "PRIVATE_FIX_B", FixC = "PRIVATE_FIX_C", FixD = "PRIVATE_FIX_D", FixE = "PRIVATE_FIX_E";
    private static readonly DateTimeOffset At = new(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);
    private static TuneSession Session(params string[] selected) => new() { Id = SessionId, AppliedAt = At,
        Stage = SessionStage.Applied, SelectedFixIds = [.. selected], MeasureMode = MeasureMode.Synthetic };
    private static ChangeRecord Record(long id, string fix, bool rolled = false, string session = SessionId) => new()
    {
        Id=id, FixId=fix, SessionId=session, Type=ChangeType.Registry, Target=Secret, Before=StateValue.Missing,
        Previous=StateValue.Missing, After=StateValue.Str(Secret), RolledBack=rolled, RolledBackAt=rolled ? At.AddMinutes(2) : null, Timestamp=At,
    };
    private static ApplyReport SimpleApply(TuneSession session)
    {
        session.AppliedFixIds = [FixA];
        var apply = new ApplyReport { SessionId = session.Id };
        apply.Results.Add(new(FixA, FixOutcome.Applied, [Record(1, FixA, session:session.Id)]));
        return apply;
    }
    private static MeasurementRun Run(string source, double ms, int count, DateTimeOffset start) => new()
    {
        Label=Secret, Source=source, StartedAt=start,
        Conditions=new() { ProcessName=Secret, Scenario="SYNTHETIC_TEST_SCENARIO", OnAcPower=true, Width=1280, Height=720,
            RefreshHz=60, DisplayDevice=Secret, RequestedDurationSec=6, WarmupSec=0, PowerScheme=Secret },
        FrameTimesMs=Enumerable.Repeat(ms,count).ToList(),
    };
    private static CompareOutcome Compare(TuneSession session, string source = "Opti.Bench", bool better = true)
    {
        session.Before = [Run(source,10,600,At.AddSeconds(-30)),Run(source,10,600,At.AddSeconds(-15))];
        double after = better ? 8 : 10;
        session.After = [Run(source,after,(int)(6000/after),At.AddSeconds(10)),Run(source,after,(int)(6000/after),At.AddSeconds(25))];
        var compare = new Comparer { BootstrapIterations=10 }.Compare(session.Before,session.After);
        Assert.True(compare.Reliable);
        Assert.Equal(better ? Verdict.Better : Verdict.NoChange, compare.Overall);
        session.Stage = SessionStage.Compared;
        session.Outcome = better ? SessionOutcome.Improved : SessionOutcome.NoEffect;
        return new(compare, better ? Recommendation.Keep : Recommendation.MarkNoEffect, Secret);
    }
    private static MonitoringResult Monitor() => new(MonitoringDuration.Minutes5, At.AddMinutes(-10), At.AddMinutes(-5),
        TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(5), 60, 60, 0, false, []);
    private static string Html(MonitoringPostActionReport report) => WebUtility.HtmlDecode(MonitoringHtmlReport.Build(Monitor(), postAction:report));
    private static void NoPrivateText(MonitoringPostActionReport report)
    {
        var json=JsonSerializer.Serialize(report); var html=Html(report);
        foreach (var secret in new[] { Secret, SessionId, FixA, FixB, FixC, FixD, FixE })
        {
            Assert.DoesNotContain(secret, json); Assert.DoesNotContain(secret, html); Assert.DoesNotContain(secret, report.SummaryText);
        }
        foreach (var field in new[] { "sessionId", "fixId", "target", "frameTimesMs", "beforeRuns", "afterRuns", "commandLine", "error" })
        {
            // BeforeRuns/AfterRuns are safe numeric counts only, never raw arrays.
            if (field is "beforeRuns" or "afterRuns") continue;
            Assert.DoesNotContain("\"" + field + "\"", json, StringComparison.OrdinalIgnoreCase);
        }
        Assert.DoesNotContain("<script", html, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Mixed_actual_receipt_counts_fix_outcomes_compensation_and_explicit_rollback_separately()
    {
        var session=Session(FixA,FixB,FixC,FixD,FixE); session.AppliedFixIds=[FixA];
        var residual=Record(5,FixE); var compensation=new RollbackReport();
        compensation.Restored.Add(Record(6,FixE,true)); compensation.RestoredValues.Add(6,StateValue.Missing);
        compensation.SkippedSupersededBy.Add(Record(7,FixE,true)); compensation.SkippedChangedExternally.Add(residual); compensation.Errors.Add(Secret);
        var report=new ApplyReport { SessionId=SessionId, RestorePointWarning=Secret };
        report.Results.Add(new(FixA,FixOutcome.Applied,[Record(1,FixA),Record(2,FixA)]));
        report.Results.Add(new(FixB,FixOutcome.NothingToChange,[])); report.Results.Add(new(FixC,FixOutcome.Skipped,[]));
        var unknown=Record(4,FixD);
        report.Results.Add(new(FixD,FixOutcome.Unverified,[Record(3,FixD),unknown],Secret){Unverified=[unknown]});
        report.Results.Add(new(FixE,FixOutcome.Failed,[residual],Secret){Compensation=compensation,Unverified=[residual]});
        var later=new RollbackReport(); later.Restored.Add(Record(1,FixA,true)); later.RestoredValues.Add(1,StateValue.Missing);
        later.SkippedSupersededBy.Add(Record(2,FixA,true)); later.SkippedChangedExternally.Add(Record(3,FixD)); later.Errors.Add(Secret);
        var projected=MonitoringPostActionReport.Capture(session,report,later);
        Assert.Equal(ReportReceiptState.Accepted,projected.ApplyState); Assert.Equal(ReportReceiptState.Accepted,projected.RollbackState);
        var a=Assert.IsType<ReportAppliedActions>(projected.Actions);
        Assert.Equal(5,a.ReviewedFixes); Assert.Equal(1,a.ConfirmedAtApplyFixes); Assert.Equal(1,a.NoChangeFixes); Assert.Equal(1,a.SkippedFixes);
        Assert.Equal(1,a.UnverifiedFixes); Assert.Equal(1,a.FailedFixes); Assert.Equal(5,a.ReportedChangeRecords); Assert.Equal(2,a.ConfirmedAtApplyChangeRecords);
        Assert.Equal(2,a.UnverifiedChangeRecords); Assert.Equal(1,a.RemainingRecordsAfterFailure);
        Assert.Equal(1,a.Compensation.AttemptedFixes); Assert.Equal(1,a.Compensation.IncompleteFixes); Assert.Equal(new ReportRollbackCounts(1,1,1,1),a.Compensation.Receipt);
        Assert.Equal(new ReportRollbackCounts(1,1,1,1),projected.Rollback);
        Assert.True(projected.RequiresReview); Assert.Equal(ReportEffectState.UnknownRollback,projected.Effect.State);
        Assert.Null(projected.Effect.Metrics); Assert.True(a.RestorePointWarningReported);
        Assert.Contains("Подтверждено при применении: 1",projected.SummaryText);
        var html=Html(projected); Assert.Contains("Восстановление после ошибки применения",html); Assert.Contains("Отдельный откат",html);
        Assert.Contains("не число отменённых действий",html); NoPrivateText(projected);
        // Subsequent mutations of the real receipt/session cannot alter frozen counts or rendered output.
        var text=projected.SummaryText; report.Results.Clear(); later.Restored.Clear(); session.SelectedFixIds.Clear();
        Assert.Equal(text,projected.SummaryText); Assert.Equal(html,Html(projected));
    }

    [Fact]
    public void Genuine_same_session_comparable_benchmark_receipt_shows_three_key_metrics_not_game_FPS_or_causal_claim()
    {
        var session=Session(FixA);var apply=SimpleApply(session);var compare=Compare(session);
        var report=MonitoringPostActionReport.Capture(session,apply,comparison:compare);
        Assert.Equal(ReportReceiptState.Accepted,report.ApplyState);
        Assert.Equal(ReportEffectState.ComparableBetter,report.Effect.State);Assert.Equal(ReportEffectSource.BenchmarkSceneIntervals,report.Effect.Source);
        Assert.Equal(2,report.Effect.BeforeRuns);Assert.Equal(2,report.Effect.AfterRuns);
        var metrics=Assert.IsAssignableFrom<IReadOnlyList<ReportEffectRow>>(report.Effect.Metrics);
        Assert.Equal(3,metrics.Count); Assert.Equal(new(ReportEffectMetric.AverageIntervalRate,100,125,ReportMetricVerdict.Better),metrics[0]);
        Assert.Equal(new(ReportEffectMetric.P99IntervalMilliseconds,10,8,ReportMetricVerdict.Better),metrics[2]);
        var html=Html(report);Assert.Contains("Opti.Bench: сопоставление интервалов синтетической тестовой сцены, не FPS игры",html);
        Assert.Contains("Сопоставимые показатели отдельной серии",html);Assert.DoesNotContain("Сопоставимое измерение до и после изменений не предоставлено",html);
        NoPrivateText(report);
    }

    [Fact]
    public void Stopped_receipt_withholds_comparison_even_if_session_failure_list_is_empty()
    {
        var session = Session(FixIds.GameModeOn);
        var backend = new InMemoryBackend(ChangeType.Registry);
        var journal = new InMemoryChangeJournal();
        var target = Targets.Reg(@"HKCU\Software\Microsoft\GameBar", "AutoGameModeEnabled");
        backend.Seed(target, StateValue.DWord(0));
        var profile = new SystemProfile();
        profile.Graphics.GameModeEnabled = false;
        var stopped = new ApplyService(new BackendRegistry([backend]), journal, null).Apply(profile,
            [new GameModeOnFix()], UserGoal.Smoothness, sessionId:session.Id, exactReviewedRow: _ => false);
        Assert.True(stopped.StoppedForReview);
        Assert.Equal(FixOutcome.Applied, Assert.Single(stopped.Results).Outcome);
        Assert.Single(backend.Writes);
        session.AppliedFixIds = [FixIds.GameModeOn];
        Assert.Empty(session.FailedFixes); // inconsistent caller/session must not grant a performance claim
        var comparison = Compare(session);
        var projected = MonitoringPostActionReport.Capture(session, stopped.CopyForReportProjection(), comparison:comparison);
        Assert.Equal(ReportReceiptState.Accepted, projected.ApplyState);
        Assert.True(projected.RequiresReview);
        Assert.Equal(ReportEffectState.UnknownChangesNotConfirmed, projected.Effect.State);
        Assert.Null(projected.Effect.Metrics);
        Assert.Contains("Пакет остановлен для проверки", projected.SummaryText);
        var rolled = MonitoringPostActionReport.Capture(session, stopped, rollback:new RollbackReport(), comparison:comparison);
        Assert.Equal(ReportEffectState.UnknownRollback, rolled.Effect.State);
        NoPrivateText(projected);
    }

    [Theory]
    [InlineData("PresentMon",MeasureMode.PresentMon,ReportEffectSource.PresentMonIntervals)]
    [InlineData("ETW",MeasureMode.Game,ReportEffectSource.LegacyEtwPresentIntervals)]
    public void Known_interval_sources_remain_distinct_and_never_claim_displayed_frame_rate(string source, MeasureMode mode, ReportEffectSource expected)
    {
        var session=Session(FixA);session.MeasureMode=mode;var apply=SimpleApply(session);var compare=Compare(session,source);
        var report=MonitoringPostActionReport.Capture(session,apply,comparison:compare);
        Assert.Equal(ReportEffectState.ComparableBetter,report.Effect.State);Assert.Equal(expected,report.Effect.Source);
        var html=Html(report);Assert.Contains(source + ":",html);Assert.Contains("не частота показанных кадров",html.Replace("не подтверждение частоты показанных кадров","не частота показанных кадров"));
        NoPrivateText(report);
    }

    [Fact]
    public void Comparable_no_effect_is_not_improvement_and_missing_compare_is_unknown()
    {
        var session=Session(FixA);var apply=SimpleApply(session);
        var noCompare=MonitoringPostActionReport.Capture(session,apply);
        Assert.Equal(ReportEffectState.UnknownNoComparison,noCompare.Effect.State);Assert.Null(noCompare.Effect.Metrics);
        Assert.Contains("Эффект неизвестен",noCompare.SummaryText);
        var receipt=Compare(session,better:false);var compared=MonitoringPostActionReport.Capture(session,apply,comparison:receipt);
        Assert.Equal(ReportEffectState.ComparableWithinNoise,compared.Effect.State);Assert.All(compared.Effect.Metrics!,r=>Assert.Equal(ReportMetricVerdict.WithinNoise,r.Verdict));
        Assert.Contains("Измеримый эффект не подтверждён",compared.SummaryText);
    }

    [Fact]
    public void Unsafe_or_mismatched_results_never_become_counts_and_no_op_never_proves_effect()
    {
        var session=Session(FixA);var applied=SimpleApply(session);
        var wrongSession=new ApplyReport{SessionId="PRIVATE_OTHER_SESSION"};wrongSession.Results.AddRange(applied.Results);
        Assert.Equal(ReportReceiptState.InvalidOrMismatched,MonitoringPostActionReport.Capture(session,wrongSession).ApplyState);
        var wrongChange=new ApplyReport{SessionId=SessionId};wrongChange.Results.Add(new(FixA,FixOutcome.Applied,[Record(1,FixA,session:"another")]));
        Assert.Null(MonitoringPostActionReport.Capture(session,wrongChange).Actions);
        var duplicate=new ApplyReport{SessionId=SessionId};duplicate.Results.Add(new(FixA,FixOutcome.Applied,[Record(1,FixA),Record(1,FixA)]));
        Assert.Null(MonitoringPostActionReport.Capture(session,duplicate).Actions);
        var wrongOutcome=new ApplyReport{SessionId=SessionId};wrongOutcome.Results.Add(new(FixA,FixOutcome.Applied,[]));
        Assert.Null(MonitoringPostActionReport.Capture(session,wrongOutcome).Actions);
        var noOp=new ApplyReport{SessionId=SessionId};session.AppliedFixIds=[];noOp.Results.Add(new(FixA,FixOutcome.NothingToChange,[]));
        var comparison=Compare(session);
        var noChanges=MonitoringPostActionReport.Capture(session,noOp,comparison:comparison);
        Assert.Equal(ReportReceiptState.Accepted,noChanges.ApplyState);Assert.Equal(ReportEffectState.UnknownChangesNotConfirmed,noChanges.Effect.State);
        Assert.Null(noChanges.Effect.Metrics);
    }

    [Fact]
    public void Pending_reboot_and_rollback_state_stop_comparison_claims_even_if_receipt_was_reliable()
    {
        var session=Session(FixA);var apply=SimpleApply(session);apply.RebootRequired=true;var compare=Compare(session);
        session.Stage=SessionStage.AwaitingReboot;session.RebootRequired=true;
        var pending=MonitoringPostActionReport.Capture(session,apply,comparison:compare);
        Assert.True(pending.AwaitingReboot);Assert.Equal(ReportEffectState.UnknownChangesNotConfirmed,pending.Effect.State);
        session.Stage=SessionStage.Compared;
        var missingPost=MonitoringPostActionReport.Capture(session,apply,comparison:compare);
        Assert.True(missingPost.PostRebootUnconfirmed);Assert.Equal(ReportEffectState.UnknownChangesNotConfirmed,missingPost.Effect.State);
        session.PostReboot=new PostRebootReport{Verified=1,CheckedAt=At.AddSeconds(1)};
        Assert.Equal(ReportEffectState.ComparableBetter,MonitoringPostActionReport.Capture(session,apply,comparison:compare).Effect.State);
        var rollback=new RollbackReport();rollback.Restored.Add(Record(1,FixA,true));rollback.RestoredValues.Add(1,StateValue.Missing);
        session.Outcome=SessionOutcome.RolledBack;
        var rolled=MonitoringPostActionReport.Capture(session,apply,rollback,compare);
        Assert.True(rolled.RollbackRecorded);Assert.Equal(ReportEffectState.UnknownRollback,rolled.Effect.State);
        Assert.Equal(1,rolled.Actions!.ConfirmedAtApplyFixes);Assert.Equal(1,rolled.Rollback!.RestoredTargets);Assert.Null(rolled.Effect.Metrics);
        var wrong=new RollbackReport();wrong.Restored.Add(Record(88,FixA,true,"other"));wrong.RestoredValues.Add(88,StateValue.Missing);
        Assert.Equal(ReportReceiptState.InvalidOrMismatched,MonitoringPostActionReport.Capture(session,apply,wrong).RollbackState);
    }

    [Fact]
    public void Reliable_but_stale_or_ill_formed_comparison_does_not_export_before_after_values()
    {
        var session=Session(FixA);var apply=SimpleApply(session);var comparison=Compare(session);
        // A different same-count synthetic series, still valid duration and conditions; receipt belongs to earlier values.
        session.After=[Run("Opti.Bench",12,500,At.AddSeconds(10)),Run("Opti.Bench",12,500,At.AddSeconds(25))];
        var wrong=MonitoringPostActionReport.Capture(session,apply,comparison:comparison);
        Assert.Equal(ReportEffectState.UnknownNonComparable,wrong.Effect.State);Assert.Null(wrong.Effect.Metrics);
        comparison=Compare(session);comparison.Result.Warnings.Add(Secret);
        Assert.Equal(ReportEffectState.UnknownNonComparable,MonitoringPostActionReport.Capture(session,apply,comparison:comparison).Effect.State);
        comparison=Compare(session);session.After=[Run("Opti.Bench",8,750,At.AddSeconds(-1)),Run("Opti.Bench",8,750,At.AddSeconds(1))];
        Assert.Equal(ReportEffectState.UnknownNonComparable,MonitoringPostActionReport.Capture(session,apply,comparison:comparison).Effect.State);
        comparison=Compare(session);session.Outcome=SessionOutcome.Worse;
        Assert.Equal(ReportEffectState.UnknownNonComparable,MonitoringPostActionReport.Capture(session,apply,comparison:comparison).Effect.State);
        NoPrivateText(wrong);
    }

    [Fact]
    public void Optional_post_action_file_uses_existing_atomic_explicit_path_and_old_counts_do_not_override_it()
    {
        var session=Session(FixA);var apply=SimpleApply(session);var post=MonitoringPostActionReport.Capture(session,apply,comparison:Compare(session));
        string html=MonitoringHtmlReport.Build(Monitor(),postAction:post);
        Assert.InRange(Encoding.UTF8.GetByteCount(html),1,MonitoringHtmlReport.MaximumUtf8Bytes);
        Assert.Equal(html,MonitoringHtmlReport.Build(Monitor(),reviewedActions:new(100,100,0,0,0),postAction:post));
        var dir=Directory.CreateTempSubdirectory("opti-post-action-fixture-");
        try
        {
            Assert.Empty(Directory.GetFileSystemEntries(dir.FullName));
            var path=MonitoringHtmlFile.Save(dir.FullName,Monitor(),postAction:post);
            Assert.Equal(Encoding.UTF8.GetBytes(html),File.ReadAllBytes(path));
            Assert.Equal(path,Assert.Single(Directory.GetFiles(Path.Combine(dir.FullName,"monitoring"))));
        }
        finally { dir.Delete(recursive:true); }
    }

    [Fact]
    public void Readback_storage_uncertainty_is_separate_and_prevents_claiming_comparable_retained_effect()
    {
        var session=Session(FixA);var apply=SimpleApply(session);apply.UnrecordedReadbackCount=1;
        var result=Compare(session);var report=MonitoringPostActionReport.Capture(session,apply,comparison:result);
        Assert.Equal(ReportReceiptState.Accepted,report.ApplyState);
        Assert.Equal(1,report.Actions!.ConfirmedAtApplyFixes);Assert.Equal(1,report.Actions.UnrecordedReadbackCount);
        Assert.Equal(0,report.Actions.FailedFixes);Assert.True(report.RequiresReview);
        Assert.Equal(ReportEffectState.UnknownChangesNotConfirmed,report.Effect.State);
        Assert.Contains("Не повторяйте применение ради отметки",report.SummaryText);
        var html=Html(report);Assert.Contains("отдельная неопределённость записи доказательства",html);
        Assert.DoesNotContain("Сопоставимые показатели отдельной серии",html);
    }

    [Fact]
    public void Actual_worse_comparison_reports_worse_without_triggering_a_rollback_or_rewriting_session()
    {
        var session=Session(FixA);var apply=SimpleApply(session);
        session.Before=[Run("Opti.Bench",8,750,At.AddSeconds(-30)),Run("Opti.Bench",8,750,At.AddSeconds(-15))];
        session.After=[Run("Opti.Bench",10,600,At.AddSeconds(10)),Run("Opti.Bench",10,600,At.AddSeconds(25))];
        var comparison=new Comparer{BootstrapIterations=10}.Compare(session.Before,session.After);
        Assert.Equal(Verdict.Worse,comparison.Overall);session.Stage=SessionStage.Compared;session.Outcome=SessionOutcome.Worse;
        var report=MonitoringPostActionReport.Capture(session,apply,comparison:new CompareOutcome(comparison,Recommendation.SuggestRollback,Secret));
        Assert.Equal(ReportEffectState.ComparableWorse,report.Effect.State);Assert.All(report.Effect.Metrics!,r=>Assert.Equal(ReportMetricVerdict.Worse,r.Verdict));
        Assert.Contains("Проверьте возможность безопасного отката",report.SummaryText);Assert.Null(report.Rollback);
        Assert.Equal(SessionOutcome.Worse,session.Outcome);Assert.Equal(SessionStage.Compared,session.Stage);Assert.Single(session.AppliedFixIds);
        NoPrivateText(report);
    }

    [Fact]
    public void Full_monitor_reliability_browser_and_post_action_report_respects_existing_byte_cap()
    {
        var session=Session(FixA);var apply=SimpleApply(session);var post=MonitoringPostActionReport.Capture(session,apply,comparison:Compare(session));
        var monitor=Monitor() with { Metrics=Enum.GetValues<MonitoringMetric>().Select(m=>m==MonitoringMetric.GpuUtilizationPercent
            ?new MonitoringMetricSummary(m,MonitoringAvailability.Unavailable,0,60,0,0,null,null,null,0)
            :new MonitoringMetricSummary(m,MonitoringAvailability.Available,60,0,0,0,0,20,40,100)).ToArray() };
        var all = new (ReliabilitySource Source,int[] Ids)[]
        {
            (ReliabilitySource.Hardware,[1,17,18,19,20]),(ReliabilitySource.Disk,[7,11,51,153,157]),(ReliabilitySource.StorageController,[129]),
            (ReliabilitySource.FileSystem,[55,98]),(ReliabilitySource.Display,[4101]),(ReliabilitySource.KernelPower,[41]),
            (ReliabilitySource.UnexpectedShutdown,[6008]),(ReliabilitySource.AppCrash,[1000]),(ReliabilitySource.AppHang,[1002]),
            (ReliabilitySource.WindowsErrorReporting,[1001]),(ReliabilitySource.ResourceExhaustion,[2004]), (ReliabilitySource.DnsClient,[1014]),
        };
        var events=new ReliabilityResult(monitor.EndedUtc,monitor.StartedUtc,monitor.EndedUtc,all.Select(r=>new ReliabilitySourceSummary(r.Source,
            ReliabilityQueryState.CompleteRetained,r.Ids.Select(id=>new ReliabilityEventCount(id,1,1,1,monitor.EndedUtc)).ToArray())).ToArray());
        var groups=Enum.GetValues<BrowserMemoryKind>().Where(k=>k!=BrowserMemoryKind.Unknown).Select(k=>new BrowserMemoryGroup(k,1,1,1,
            new(1,ProcessMemorySnapshot.MaximumPerProcessBytes),new(1,ProcessMemorySnapshot.MaximumPerProcessBytes),new(1,ProcessMemorySnapshot.MaximumPerProcessBytes))).ToArray();
        var largest=Enumerable.Repeat(ProcessMemorySnapshot.MaximumPerProcessBytes,5).ToArray();
        var browser=new ProcessMemorySnapshot(At.AddSeconds(1),2000,true,true,false,false,7,7,7,7,7,7,groups,largest,largest);
        Assert.True(browser.IsValid);
        var html=MonitoringHtmlReport.Build(monitor,events,new(10000,10000,10000,10000),browserMemory:browser,postAction:post);
        Assert.InRange(Encoding.UTF8.GetByteCount(html),1,MonitoringHtmlReport.MaximumUtf8Bytes);
        Assert.Contains("browser-memory-title",html);Assert.Contains("metrics-title",html);Assert.Contains("events-title",html);
        Assert.Contains("Измеримый эффект",html);Assert.DoesNotContain(Secret,html);
    }

}
