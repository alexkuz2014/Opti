using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Opti.Workflow.Monitoring;
using Opti.Workflow.Sessions;
using System.Globalization;

namespace Opti.ViewModels;

public sealed partial class QuickMonitorViewModel
{
    private enum RustDeskStage { None, Offer, AwaitingChoice, WaitingWindow, AwaitingPersistence, Comparison, Dismissed }
    private sealed record RustDeskContext(IMonitoringService Service, TimeProvider Clock, TuneSession? Session,
        CancellationTokenSource Lifetime, object Owner, RustDeskCpuCooperativeReview Review);
    private readonly record struct RustDeskStamp(long Tick,long Frequency,DateTimeOffset Utc);
    private RustDeskContext? _rustDeskContext;
    private RustDeskStage _rustDeskStage;
    private bool _rustDeskChangeWasConfirmed;
    private MonitoringResult? _rustDeskCandidate;
    private RustDeskStamp _rustDeskStamp,_rustDeskApprovedStamp;
    private DateTimeOffset _rustDeskPersistenceEndUtc;
    private const string RustDeskSupport="https://rustdesk.com/docs/en/self-host/client-configuration/advanced-settings/#custom-fps";
    private const string RustDeskReminder="Если управление или читаемость хуже, вручную верните запомненный исходный FPS этой сессии RustDesk.";
    [ObservableProperty] private string? _rustDeskCooperativeText;
    public bool HasRustDeskCooperativeCard=>RustDeskContextCurrent() && _rustDeskStage is not (RustDeskStage.None or RustDeskStage.Dismissed);
    public bool CanConfirmRustDeskRunning=>RustDeskContextCurrent() && _rustDeskStage==RustDeskStage.Offer && _rustDeskCandidate is not null &&
        RustDeskWithin(_rustDeskStamp,TimeSpan.FromMinutes(2),out var now)&&now.Utc>=_rustDeskCandidate.EndedUtc&&now.Utc-_rustDeskCandidate.EndedUtc<=TimeSpan.FromMinutes(2);
    public bool CanConfirmRustDeskChoice=>RustDeskContextCurrent() && _rustDeskStage==RustDeskStage.AwaitingChoice && RustDeskWithin(_rustDeskStamp,TimeSpan.FromMinutes(2),out _);
    public bool CanConfirmRustDeskPersistence
    {
        get
        {
            var context=_rustDeskContext;
            if(context is null || !RustDeskContextCurrent() || _rustDeskStage!=RustDeskStage.AwaitingPersistence ||
                !RustDeskWithin(_rustDeskStamp,TimeSpan.FromMinutes(2),out _) || !ReferenceEquals(_rustDeskContext,context) ||
                !RustDeskWithin(_rustDeskApprovedStamp,TimeSpan.FromMinutes(15),out var now))return false;
            return ReferenceEquals(_rustDeskContext,context) && RustDeskContextCurrent() && _rustDeskStage==RustDeskStage.AwaitingPersistence &&
                _rustDeskPersistenceEndUtc!=default && now.Utc>=_rustDeskPersistenceEndUtc && now.Utc-_rustDeskPersistenceEndUtc<=TimeSpan.FromMinutes(2);
        }
    }
    private bool RustDeskContextCurrent()=>_rustDeskContext is { } c && !_shutdown && !HasSteamCooperativeCard && !HasChromeCooperativeCard && StartupObservationEnabled &&
        ReferenceEquals(_startupLifetime,c.Lifetime) && !c.Lifetime.IsCancellationRequested && _startupHolds==0 && _active is null && !IsTrialActive &&
        main.CanBeginMonitoring() && ReferenceEquals(main.Session,c.Session) && ReferenceEquals(main.Services.SystemMonitoring,c.Service) && ReferenceEquals(main.Services.MonitoringClock,c.Clock);
    private static bool TryRustDeskStamp(TimeProvider clock,out RustDeskStamp stamp)
    {
        stamp=default;
        try
        {
            long hz=clock.TimestampFrequency;var sample=new RustDeskStamp(clock.GetTimestamp(),hz,clock.GetUtcNow());
            if(hz<=0||clock.TimestampFrequency!=hz||sample.Tick<0||sample.Utc==default||sample.Utc.Offset!=TimeSpan.Zero)return false;
            stamp=sample;return true;
        }
        catch(Exception){return false;}
    }
    private bool RustDeskWithin(RustDeskStamp from,TimeSpan maximum,out RustDeskStamp now)
    {
        now=default;
        if(_rustDeskContext is not { } c || !TryRustDeskStamp(c.Clock,out now) || from.Frequency<=0 || now.Frequency!=from.Frequency || now.Tick<from.Tick || now.Utc<from.Utc)return false;
        decimal ticks=((decimal)now.Tick-from.Tick)*TimeSpan.TicksPerSecond/now.Frequency;var wall=now.Utc-from.Utc;
        return ticks<=maximum.Ticks && wall<=maximum && Math.Abs(ticks-wall.Ticks)<=TimeSpan.FromSeconds(2).Ticks;
    }
    private void PublishRustDeskState(RustDeskStage stage,string? text)
    {
        _rustDeskStage=stage;RustDeskCooperativeText=text;
        OnPropertyChanged(nameof(HasRustDeskCooperativeCard));OnPropertyChanged(nameof(CanConfirmRustDeskRunning));OnPropertyChanged(nameof(CanConfirmRustDeskChoice));
        OnPropertyChanged(nameof(CanConfirmRustDeskPersistence));
        ConfirmRustDeskRunningCommand.NotifyCanExecuteChanged();ConfirmRustDeskChoiceCommand.NotifyCanExecuteChanged();
        ConfirmRustDeskPersistenceCommand.NotifyCanExecuteChanged();DeclineRustDeskPersistenceCommand.NotifyCanExecuteChanged();
    }
    private void RetireRustDeskCooperative()
    {
        if(_rustDeskContext is null && _rustDeskStage==RustDeskStage.None)return;
        var reminder=_rustDeskChangeWasConfirmed?CooperativeRestoreKind.RustDeskCap:CooperativeRestoreKind.None;
        _rustDeskContext?.Review.Retire();_rustDeskContext=null;_rustDeskCandidate=null;_rustDeskStamp=default;_rustDeskApprovedStamp=default;_rustDeskPersistenceEndUtc=default;_rustDeskChangeWasConfirmed=false;
        bool changed=RememberCooperativeRestore(reminder);
        PublishRustDeskState(RustDeskStage.None,null);
        if(changed)NotifyCooperativeRestore();
    }
    private void EndRustDeskCooperative(string text,bool justConfirmed=false)
    {
        if(!RustDeskContextCurrent()){RetireRustDeskCooperative();return;}
        bool remind=justConfirmed||_rustDeskStage is RustDeskStage.WaitingWindow or RustDeskStage.AwaitingPersistence;
        _rustDeskContext?.Review.Retire();_rustDeskCandidate=null;_rustDeskPersistenceEndUtc=default;PublishRustDeskState(RustDeskStage.Comparison,remind?text+" "+RustDeskReminder:text);
    }
    private void RefreshRustDeskCooperativeContext()
    {
        if(_rustDeskContext is null)return;
        if(!RustDeskContextCurrent()){RetireRustDeskCooperative();return;}
        if(_rustDeskStage==RustDeskStage.Offer&&!CanConfirmRustDeskRunning)RetireRustDeskCooperative();
        else if(_rustDeskStage==RustDeskStage.AwaitingChoice&&!CanConfirmRustDeskChoice)EndRustDeskCooperative("Подтверждение RustDesk истекло. Opti ничего не менял.");
        else if(_rustDeskStage==RustDeskStage.WaitingWindow&&(!RustDeskWithin(_rustDeskStamp,TimeSpan.FromMinutes(15),out _)||
            !RustDeskWithin(_rustDeskApprovedStamp,TimeSpan.FromMinutes(15),out _)))EndRustDeskCooperative("Сравнение RustDesk не подтверждено: срок наблюдения истёк.");
        else if(_rustDeskStage==RustDeskStage.AwaitingPersistence)
        {
            var context=_rustDeskContext;
            if(!CanConfirmRustDeskPersistence && ReferenceEquals(_rustDeskContext,context) && RustDeskContextCurrent() &&
                _rustDeskStage==RustDeskStage.AwaitingPersistence)
                EndRustDeskCooperative("Сравнение RustDesk не подтверждено: срок подтверждения условий истёк.");
        }
    }
    // Existing accepted ordinary startup callback only, no extra measurement or timer.
    internal void AcceptRustDeskCooperativeWindow(IMonitoringService service,TuneSession? windowOwner,MonitoringResult result)
    {
        RefreshRustDeskCooperativeContext();
        if(_shutdown||HasSteamCooperativeCard||HasChromeCooperativeCard||!StartupObservationEnabled||
            _startupLifetime is not { IsCancellationRequested:false } lifetime||_startupHolds!=0||_active is not null||IsTrialActive||!main.CanBeginMonitoring()||
            !ReferenceEquals(main.Session,windowOwner)||!ReferenceEquals(main.Services.SystemMonitoring,service))return;
        if(_rustDeskContext is null)
        {
            if(HasPendingRustDeskRestore)return; // settle the previous human choice before another RustDesk review
            var owner=new object();var clock=main.Services.MonitoringClock;
            _rustDeskContext=new(service,clock,windowOwner,lifetime,owner,new RustDeskCpuCooperativeReview(service,clock,owner));
        }
        if(!RustDeskContextCurrent()||_rustDeskContext is not { } c)return;
        if(_rustDeskStage==RustDeskStage.WaitingWindow)
        {
            var compared=c.Review.ObserveNext(c.Owner,result);
            if(!ReferenceEquals(_rustDeskContext,c)||!RustDeskContextCurrent()||_rustDeskStage!=RustDeskStage.WaitingWindow)return;
            if(compared is null)return;
            if(!compared.AwaitingPersistence)
            {EndRustDeskCooperative("Сравнение RustDesk не подтверждено: сопоставимых системных показаний нет.");return;}
            bool observedStamped=TryRustDeskStamp(c.Clock,out var observed);
            if(!ReferenceEquals(_rustDeskContext,c)||!RustDeskContextCurrent()||_rustDeskStage!=RustDeskStage.WaitingWindow)return;
            if(!observedStamped||observed.Utc<result.EndedUtc||observed.Utc-result.EndedUtc>TimeSpan.FromMinutes(2))
            {EndRustDeskCooperative("Сравнение RustDesk не подтверждено: время проверки неизвестно.");return;}
            _rustDeskStamp=observed;_rustDeskPersistenceEndUtc=result.EndedUtc;
            PublishRustDeskState(RustDeskStage.AwaitingPersistence,$"{result.StartedUtc.ToLocalTime():HH:mm}–{result.EndedUtc.ToLocalTime():HH:mm} · Та же активная сессия сохраняла сниженный FPS в Custom весь период? Игра и нужные программы работали без изменения сценария? "+RustDeskReminder);return;
        }
        if(_rustDeskStage is not (RustDeskStage.None or RustDeskStage.Offer))return;
        var row=c.Review.Preview(c.Owner,result);
        bool stamped=TryRustDeskStamp(c.Clock,out var stamp);
        if(!ReferenceEquals(_rustDeskContext,c)||!RustDeskContextCurrent())return;
        if(row is null||!stamped){_rustDeskCandidate=null;PublishRustDeskState(RustDeskStage.None,null);return;}
        _rustDeskCandidate=result;_rustDeskStamp=stamp;
        PublishRustDeskState(RustDeskStage.Offer,$"{result.EndedUtc.ToLocalTime():HH:mm} · CPU ПК был высоко загружен. Если в этом окне работала та же активная сессия RustDesk с уже выбранным Custom и ненужной высокой частотой, можно вручную снизить только её FPS.");
    }
    [RelayCommand(CanExecute=nameof(CanConfirmRustDeskRunning))]
    private void ConfirmRustDeskRunning()
    {
        if(!CanConfirmRustDeskRunning||_rustDeskContext is not { } c||_rustDeskCandidate is not { } result){RefreshRustDeskCooperativeContext();return;}
        var guide=c.Review.ConfirmSameCustomPeerAndApprove(c.Owner,result,true);
        bool stamped=TryRustDeskStamp(c.Clock,out var stamp);
        if(!ReferenceEquals(_rustDeskContext,c)||_rustDeskStage!=RustDeskStage.Offer)return;
        if(guide is null||!RustDeskContextCurrent()||!stamped||guide.OfficialSupport.AbsoluteUri!=RustDeskSupport){RetireRustDeskCooperative();return;}
        _rustDeskCandidate=null;_rustDeskStamp=stamp;_rustDeskApprovedStamp=stamp;
        PublishRustDeskState(RustDeskStage.AwaitingChoice,guide.Instructions);
        if(!ReferenceEquals(_rustDeskContext,c)||!RustDeskContextCurrent()||_rustDeskStage!=RustDeskStage.AwaitingChoice)return;
        try{main.Services.OpenPath(guide.OfficialSupport.AbsoluteUri);}
        catch(Exception){if(ReferenceEquals(_rustDeskContext,c)&&RustDeskContextCurrent()&&_rustDeskStage==RustDeskStage.AwaitingChoice)EndRustDeskCooperative("Не удалось открыть инструкцию RustDesk. Opti ничего не менял.");}
    }
    [RelayCommand(CanExecute=nameof(CanConfirmRustDeskChoice))]
    private void ConfirmRustDeskChoice()
    {
        if(!CanConfirmRustDeskChoice||_rustDeskContext is not { } c){RefreshRustDeskCooperativeContext();return;}
        bool confirmed=c.Review.ConfirmOwnChoice(c.Owner,RustDeskFpsChoice.ManuallyLoweredExistingCustomPeerCap,true);
        if(confirmed && ReferenceEquals(_rustDeskContext,c) && _rustDeskStage==RustDeskStage.AwaitingChoice)
            _rustDeskChangeWasConfirmed=true; // hold before the next reentrant clock read
        bool stamped=TryRustDeskStamp(c.Clock,out var stamp);
        if(!ReferenceEquals(_rustDeskContext,c)||_rustDeskStage!=RustDeskStage.AwaitingChoice)return;
        if(!RustDeskContextCurrent()){RetireRustDeskCooperative();return;}
        if(!confirmed||!stamped){EndRustDeskCooperative("Изменение RustDesk не подтверждено. Opti ничего не менял.",justConfirmed:confirmed);return;}
        _rustDeskStamp=stamp;
        PublishRustDeskState(RustDeskStage.WaitingWindow,"По вашей отметке, вы вручную снизили FPS того же активного пира в режиме Custom, остальные настройки и нужные программы не менялись. Opti сравнит следующее подходящее фоновое окно без нового теста. "+RustDeskReminder);
    }
    [RelayCommand(CanExecute=nameof(CanConfirmRustDeskPersistence))]
    private void ConfirmRustDeskPersistence()=>ConfirmRustDeskPersistenceCore(true);
    [RelayCommand(CanExecute=nameof(CanConfirmRustDeskPersistence))]
    private void DeclineRustDeskPersistence()=>ConfirmRustDeskPersistenceCore(false);
    private void ConfirmRustDeskPersistenceCore(bool confirmed)
    {
        var c=_rustDeskContext;
        if(c is null||!CanConfirmRustDeskPersistence||!ReferenceEquals(_rustDeskContext,c)||!RustDeskContextCurrent()||_rustDeskStage!=RustDeskStage.AwaitingPersistence)
        {if(ReferenceEquals(_rustDeskContext,c))RefreshRustDeskCooperativeContext();return;}
        var comparison=c.Review.ConfirmPersistence(c.Owner,confirmed?RustDeskPersistenceObservation.SamePeerCustomCapAndProtectedWorkloadThroughoutWindow:RustDeskPersistenceObservation.Unknown);
        if(!ReferenceEquals(_rustDeskContext,c)||!RustDeskContextCurrent()||_rustDeskStage!=RustDeskStage.AwaitingPersistence)return;
        if(comparison is not {Comparable:true,Before:{ } before,After:{ } after})
        {EndRustDeskCooperative("Сравнение RustDesk не подтверждено: условия всего окна не подтверждены.");return;}
        string N(double v)=>v.ToString("0.#",CultureInfo.GetCultureInfo("ru-RU"));
        EndRustDeskCooperative($"По вашей отметке, условия сохранялись. CPU по ПК: среднее {N(before.MeanCpuPercent)} → {N(after.MeanCpuPercent)} %, опросы ≥85%: {before.HighCpuPolls}/{before.CoveredPolls} → {after.HighCpuPolls}/{after.CoveredPolls}. Сессия, лимит и качество RustDesk не измерялись. Это временное сравнение системы, а не доказанная причина или эффект, загрузка GPU либо прирост FPS игры.");
    }
    [RelayCommand]
    private void DismissRustDeskCooperative()
    {
        if(!HasRustDeskCooperativeCard){RefreshRustDeskCooperativeContext();return;}
        var c=_rustDeskContext;bool remind=_rustDeskStage is RustDeskStage.WaitingWindow or RustDeskStage.AwaitingPersistence;
        _rustDeskContext?.Review.Retire();_rustDeskCandidate=null;_rustDeskPersistenceEndUtc=default;
        var reminder=_rustDeskChangeWasConfirmed?CooperativeRestoreKind.RustDeskCap:CooperativeRestoreKind.None;
        _rustDeskChangeWasConfirmed=false;
        bool changed=RememberCooperativeRestore(reminder);
        PublishRustDeskState(RustDeskStage.Dismissed,null);
        if(changed)NotifyCooperativeRestore();
        if(remind&&ReferenceEquals(_rustDeskContext,c)&&RustDeskContextCurrent()&&_rustDeskStage==RustDeskStage.Dismissed)main.ShowMessage(RustDeskReminder);
    }
}
