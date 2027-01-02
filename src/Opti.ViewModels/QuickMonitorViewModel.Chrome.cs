using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Opti.Workflow.Monitoring;
using Opti.Workflow.Sessions;
using System.Globalization;

namespace Opti.ViewModels;

public sealed partial class QuickMonitorViewModel
{
    private enum ChromeStage { None, Offer, AwaitingChoice, WaitingWindow, Comparison, Dismissed }
    private sealed record ChromeContext(IMonitoringService Service, TimeProvider Clock, TuneSession? Session,
        CancellationTokenSource Lifetime, object Owner, ChromeCooperativeReview Review);
    private readonly record struct ChromeStamp(long Tick,long Frequency,DateTimeOffset Utc);
    private ChromeContext? _chromeContext;
    private ChromeStage _chromeStage;
    private MonitoringResult? _chromeCandidate;
    private ChromeStamp _chromeStamp,_chromeApprovedStamp;

    [ObservableProperty] private string? _chromeCooperativeText;
    public bool HasChromeCooperativeCard => ChromeContextCurrent() && _chromeStage is not (ChromeStage.None or ChromeStage.Dismissed);
    public bool CanConfirmChromeRunning => ChromeContextCurrent() && _chromeStage==ChromeStage.Offer && _chromeCandidate is not null &&
        ChromeWithin(_chromeStamp,TimeSpan.FromMinutes(2),out var now) && now.Utc>=_chromeCandidate.EndedUtc &&
        now.Utc-_chromeCandidate.EndedUtc<=TimeSpan.FromMinutes(2);
    public bool CanConfirmChromeChoice => ChromeContextCurrent() && _chromeStage==ChromeStage.AwaitingChoice &&
        ChromeWithin(_chromeStamp,TimeSpan.FromMinutes(2),out _);

    private bool ChromeContextCurrent() => _chromeContext is { } c && !_shutdown && !HasSteamCooperativeCard && StartupObservationEnabled &&
        ReferenceEquals(_startupLifetime,c.Lifetime) && !c.Lifetime.IsCancellationRequested && _startupHolds==0 &&
        _active is null && !IsTrialActive && main.CanBeginMonitoring() && ReferenceEquals(main.Session,c.Session) &&
        ReferenceEquals(main.Services.SystemMonitoring,c.Service) && ReferenceEquals(main.Services.MonitoringClock,c.Clock);

    private static bool TryChromeStamp(TimeProvider clock,out ChromeStamp stamp)
    {
        stamp=default;
        try
        {
            long hz=clock.TimestampFrequency;var sample=new ChromeStamp(clock.GetTimestamp(),hz,clock.GetUtcNow());
            if(hz<=0 || clock.TimestampFrequency!=hz || sample.Tick<0 || sample.Utc==default || sample.Utc.Offset!=TimeSpan.Zero)return false;
            stamp=sample;return true;
        }
        catch(Exception){return false;}
    }

    private bool ChromeWithin(ChromeStamp from,TimeSpan maximum,out ChromeStamp now)
    {
        now=default;
        if(_chromeContext is not { } c || !TryChromeStamp(c.Clock,out now) || from.Frequency<=0 ||
            now.Frequency!=from.Frequency || now.Tick<from.Tick || now.Utc<from.Utc)return false;
        decimal ticks=((decimal)now.Tick-from.Tick)*TimeSpan.TicksPerSecond/now.Frequency;
        var wall=now.Utc-from.Utc;
        return ticks<=maximum.Ticks && wall<=maximum && Math.Abs(ticks-wall.Ticks)<=TimeSpan.FromSeconds(2).Ticks;
    }

    private void PublishChromeState(ChromeStage stage,string? text)
    {
        _chromeStage=stage;ChromeCooperativeText=text;
        OnPropertyChanged(nameof(HasChromeCooperativeCard));OnPropertyChanged(nameof(CanConfirmChromeRunning));OnPropertyChanged(nameof(CanConfirmChromeChoice));
        ConfirmChromeRunningCommand.NotifyCanExecuteChanged();ConfirmChromeChoiceCommand.NotifyCanExecuteChanged();
    }

    private void RetireChromeCooperative()
    {
        if(_chromeContext is null && _chromeStage==ChromeStage.None)return;
        _chromeContext?.Review.Retire();_chromeContext=null;_chromeCandidate=null;
        _chromeStamp=default;_chromeApprovedStamp=default;PublishChromeState(ChromeStage.None,null);
    }

    private void EndChromeCooperative(string text)
    {
        _chromeContext?.Review.Retire();_chromeCandidate=null;PublishChromeState(ChromeStage.Comparison,text);
    }

    private void RefreshChromeCooperativeContext()
    {
        if(_chromeContext is null)return;
        if(!ChromeContextCurrent() || HasSteamCooperativeCard){RetireChromeCooperative();return;}
        if(_chromeStage==ChromeStage.Offer && !CanConfirmChromeRunning)RetireChromeCooperative();
        else if(_chromeStage==ChromeStage.AwaitingChoice && !CanConfirmChromeChoice)
            EndChromeCooperative("Подтверждение Chrome истекло. Opti ничего не менял.");
        else if(_chromeStage==ChromeStage.WaitingWindow && (!ChromeWithin(_chromeStamp,TimeSpan.FromMinutes(15),out _) ||
            !ChromeWithin(_chromeApprovedStamp,TimeSpan.FromMinutes(15),out _)))
            EndChromeCooperative("Сравнение Chrome не подтверждено: срок наблюдения истёк.");
    }

    // Only the existing acceptance callback calls this in production; no new polls.
    internal void AcceptChromeCooperativeWindow(IMonitoringService service,TuneSession? windowOwner,MonitoringResult result)
    {
        RefreshChromeCooperativeContext();
        if(_shutdown || HasSteamCooperativeCard || !StartupObservationEnabled ||
            _startupLifetime is not { IsCancellationRequested:false } lifetime || _startupHolds!=0 ||
            _active is not null || IsTrialActive || !main.CanBeginMonitoring() ||
            !ReferenceEquals(main.Session,windowOwner) || !ReferenceEquals(main.Services.SystemMonitoring,service))return;
        if(_chromeContext is null)
        {
            var owner=new object();var clock=main.Services.MonitoringClock;
            _chromeContext=new(service,clock,windowOwner,lifetime,owner,new ChromeCooperativeReview(service,clock,owner));
        }
        if(!ChromeContextCurrent() || _chromeContext is not { } c)return;
        if(_chromeStage==ChromeStage.WaitingWindow)
        {
            var comparison=c.Review.ObserveNext(c.Owner,result);
            if(comparison is null)return;
            if(!comparison.Comparable || comparison.Before is not { } before || comparison.After is not { } after)
            {EndChromeCooperative("Сравнение Chrome не подтверждено: нет сопоставимых системных показаний.");return;}
            string N(double value)=>value.ToString("0.#",CultureInfo.GetCultureInfo("ru-RU"));
            string repeated = comparison.Kind==ChromeCooperativeOfferKind.RepeatedPressurePageInput &&
                before.PageBursts is { } b && after.PageBursts is { } a
                ? $"Серии RAM/commit и ввода страниц: {b.QualifiedRuns} → {a.QualifiedRuns}; совместные опросы {b.CoupledPolls}/{b.MeasuredPolls} → {a.CoupledPolls}/{a.MeasuredPolls}. Ввод страниц включает чтение файловых страниц, не только подкачку. " : "";
            EndChromeCooperative(repeated+$"Давление памяти по ПК: {before.PressurePolls}/{before.MeasuredPolls} → {after.PressurePolls}/{after.MeasuredPolls} опросов; минимум доступной RAM {N(before.MinimumAvailableMiB)} → {N(after.MinimumAvailableMiB)} МиБ; средний commit {N(before.AverageCommitPercent)} → {N(after.AverageCommitPercent)} %. Это временное сравнение системы, а не доказанная экономия Chrome, влияние настройки или прирост FPS. Если работа ухудшилась, верните прежний режим вручную.");
            return;
        }
        if(_chromeStage is not (ChromeStage.None or ChromeStage.Offer))return;
        if(c.Review.PreviewOffer(c.Owner,result) is not { } kind || !TryChromeStamp(c.Clock,out _chromeStamp))
        {_chromeCandidate=null;PublishChromeState(ChromeStage.None,null);return;}
        _chromeCandidate=result;
        string signal=kind==ChromeCooperativeOfferKind.RepeatedPressurePageInput
            ? "В фоне повторились отдельные серии давления RAM/commit и ввода страниц. Виновник неизвестен. "
            : "В фоне повторялось давление памяти ПК. ";
        PublishChromeState(ChromeStage.Offer,signal+"Если Chrome работал в этом окне вместе с игрой и необходимыми программами, можно проверить встроенную экономию неиспользуемых вкладок.");
    }

    [RelayCommand(CanExecute=nameof(CanConfirmChromeRunning))]
    private void ConfirmChromeRunning()
    {
        if(!CanConfirmChromeRunning || _chromeContext is not { } c || _chromeCandidate is not { } result)
        {RefreshChromeCooperativeContext();return;}
        var guide=c.Review.ConfirmChromeAndApprove(c.Owner,result,true);
        _chromeCandidate=null;
        if(guide is null || !ChromeContextCurrent() || !TryChromeStamp(c.Clock,out _chromeStamp) ||
            guide.OfficialSupport.AbsoluteUri!="https://support.google.com/chrome/answer/12929150")
        {RetireChromeCooperative();return;}
        _chromeApprovedStamp=_chromeStamp;
        PublishChromeState(ChromeStage.AwaitingChoice,guide.Instructions);
        if(!ReferenceEquals(_chromeContext,c) || !ChromeContextCurrent() || _chromeStage!=ChromeStage.AwaitingChoice || HasSteamCooperativeCard)
        {if(ReferenceEquals(_chromeContext,c))RetireChromeCooperative();return;}
        try{main.Services.OpenPath(guide.OfficialSupport.AbsoluteUri);}
        catch(Exception)
        {if(ReferenceEquals(_chromeContext,c)&&ChromeContextCurrent()&&_chromeStage==ChromeStage.AwaitingChoice)EndChromeCooperative("Не удалось открыть инструкцию Chrome. Opti ничего не менял.");}
    }

    [RelayCommand(CanExecute=nameof(CanConfirmChromeChoice))]
    private void ConfirmChromeChoice()
    {
        if(!CanConfirmChromeChoice || _chromeContext is not { } c){RefreshChromeCooperativeContext();return;}
        if(!c.Review.ConfirmOwnChoice(c.Owner,ChromeCooperativeChoice.OwnMemorySaverChangeWithProtectedSites,true) ||
            !TryChromeStamp(c.Clock,out _chromeStamp))
        {EndChromeCooperative("Изменение Chrome не подтверждено. Opti ничего не менял.");return;}
        PublishChromeState(ChromeStage.WaitingWindow,"По вашей отметке, вы самостоятельно изменили экономию памяти Chrome, рабочие сайты защищены, тот же сценарий и нужные программы продолжаются. Opti сравнит следующее подходящее фоновое окно без дополнительного теста.");
    }

    [RelayCommand]
    private void DismissChromeCooperative()
    {
        if(!HasChromeCooperativeCard){RefreshChromeCooperativeContext();return;}
        _chromeContext?.Review.Retire();_chromeCandidate=null;PublishChromeState(ChromeStage.Dismissed,null);
    }
}
