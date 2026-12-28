using Opti.Core.Fixes;
using Opti.Core.Strategy;
using Opti.ViewModels;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class ResumeTaskUiReceiptTests
{
    private sealed class RefusedScheduler(ResumeTaskReceipt refusal) : IResumeScheduler, IResumeSchedulerReceipts
    {
        public ResumeTaskReceipt? LastReceipt { get; private set; }
        public int Attempts { get; private set; }
        public void ScheduleOnLogon(string exePath,string arguments)
        {
            Attempts++;
            LastReceipt = refusal;
            throw new ResumeSchedulerException(LastReceipt);
        }
        public void Cancel() => throw new InvalidOperationException("Not part of this test.");
        public bool IsScheduled() => false;
    }

    [Theory]
    [InlineData("denied")]
    [InlineData("disabled")]
    [InlineData("unconfirmed-readback")]
    public async Task ActualHagsEntryDistinguishesWrittenSettingFromUnconfirmedAutoResume(string kind)
    {
        var dir = Directory.CreateTempSubdirectory("opti-resume-ui-");
        try
        {
            var refusal = kind switch
            {
                "denied" => new ResumeTaskReceipt(ResumeTaskOperation.Schedule, ResumeTaskOutcome.PermissionDenied,
                    ResumeTaskPhase.Register, unchecked((int)0x80070005)),
                "disabled" => new ResumeTaskReceipt(ResumeTaskOperation.Schedule, ResumeTaskOutcome.RegistrationUnconfirmed,
                    ResumeTaskPhase.Input),
                _ => new ResumeTaskReceipt(ResumeTaskOperation.Schedule, ResumeTaskOutcome.RegistrationUnconfirmed,
                    ResumeTaskPhase.Readback, unchecked((int)0x80070002)),
            };
            var scheduler = new RefusedScheduler(refusal);
            var host = new ViewModelTests.FakeServices(dir.FullName,"desktop-rtx",_=>8,scheduler:scheduler);
            var main = new MainViewModel(host);
            await main.Home.AnalyzeCommand.ExecuteAsync(null);
            main.Analysis.SkipToStrategyCommand.Execute(null);
            var hags = main.Strategy.AbFixes.Single(f=>f.Id==FixIds.HagsAb);
            await main.Strategy.StartAbCommand.ExecuteAsync(hags);
            var a = Assert.IsType<MeasureViewModel>(main.CurrentPage);
            a.SelectedMode = a.Modes.First(m=>m.Mode==MeasureMode.Synthetic);
            await a.StartCommand.ExecuteAsync(null);
            await a.FinishCommand.ExecuteAsync(null);
            var applied = Assert.IsType<ApplyViewModel>(main.CurrentPage);
            Assert.True(applied.RebootRequired);
            Assert.Equal(1,scheduler.Attempts);
            string notice = Assert.IsType<string>(applied.ResumeScheduleNotice);
            Assert.Contains(kind == "disabled"
                ? "Автоматическое создание задачи продолжения отключено в этой сборке. Существующая запись не проверялась."
                : "Автоматическое продолжение не подтверждено", notice);
            Assert.Equal(kind == "denied", notice.Contains("Планировщик Windows отказал в доступе"));
            Assert.Equal(kind == "disabled", notice.Contains("Существующая запись не проверялась"));
            Assert.Contains("После перезагрузки откройте Opti вручную", notice);
            Assert.Contains("Не применяйте настройки повторно", notice);
            Assert.Equal(refusal, main.Session!.ResumeTaskScheduleReceipt);
            Assert.Equal(AbPhase.AwaitRebootB,Assert.Single(main.Session.AbTests).Phase);
#if DEV
            var receipt=Assert.Single(host.DevResumeReceipts);
            Assert.Equal(refusal.Outcome,receipt.Schedule?.Outcome);
            Assert.Equal(refusal.Phase,receipt.Schedule?.Phase);
            Assert.Equal(refusal.NativeCode,receipt.Schedule?.NativeCode);
            Assert.Null(receipt.Cleanup);
#endif
            // User chooses "later"; pending same owner displays the same status on return.
            // Neither action retries registration, re-applies HAGS, or requests a reboot.
            applied.RebootLaterCommand.Execute(null);
            Assert.Same(main.Home, main.CurrentPage);
            main.Home.ContinueSessionCommand.Execute(null);
            var pending = Assert.IsType<ApplyViewModel>(main.CurrentPage);
            Assert.Equal(notice, pending.ResumeScheduleNotice);
            Assert.Equal(1, scheduler.Attempts);
            Assert.False(host.Restarted);
#if DEV
            Assert.Single(host.DevResumeReceipts);
#endif
        }
        finally { dir.Delete(true); }
    }
}
