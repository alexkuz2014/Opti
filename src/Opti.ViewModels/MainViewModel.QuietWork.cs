using Opti.Workflow;
using Opti.Workflow.Monitoring;

namespace Opti.ViewModels;

public sealed partial class MainViewModel
{
    // One UI-owned optional work budget shared by startup security and update metadata.
    // Replacing a clock never discards an occupied budget or its actual provider drain.
    private QuietOwnWorkBudget? _quietOwnBudget;
    internal QuietOwnWorkBudget? TryGetQuietOwnBudget(TimeProvider clock)
    {
        if (_quietOwnBudget is null || (!_quietOwnBudget.UsesClock(clock) && _quietOwnBudget.IsIdle))
            _quietOwnBudget=new(clock);
        return _quietOwnBudget.UsesClock(clock) ? _quietOwnBudget : null;
    }
    internal bool OwnsQuietBudget(QuietOwnWorkBudget budget,TimeProvider clock) =>
        ReferenceEquals(_quietOwnBudget,budget) && budget.UsesClock(clock) &&
        ReferenceEquals(Services.MonitoringClock,clock);

    private bool _startupUpdateAttempted, _quietUpdateStopped;
    private readonly CancellationTokenSource _quietUpdateLifetime=new();
    private CancellationTokenSource? _automaticUpdate;
    private long _updateGeneration;
    internal bool QuietUpdateChecksStopped => _quietUpdateStopped;

    internal void StopQuietUpdateChecks()
    {
        if (_quietUpdateStopped) return;
        _quietUpdateStopped=true;
        ++_updateGeneration;
        try { _quietUpdateLifetime.Cancel(); } catch(AggregateException) { }
    }

    private async Task CheckAutomaticUpdateMetadataOnceAsync()
    {
        // One startup opportunity, not a timer, queue, retry or download.
        if (_startupUpdateAttempted || _quietUpdateStopped) return;
        _startupUpdateAttempted=true;
        if (!Services.HasUpdateChannel || !Services.Settings.CheckForUpdates) return;
        var settings=Services.Settings;
        var owner=Session;
        var version=Services.AppVersion;
        var clock=Services.MonitoringClock;
        var foreground=Services.QuietForegroundSource;
        var generation=++_updateGeneration;
        if (foreground is null)
        {
            SettingsPage.UpdateStatus="Автопроверка обновлений отложена: контекст окна недоступен. Можно проверить вручную.";
            return;
        }
        var budget=TryGetQuietOwnBudget(clock);
        if (budget is null)
        {
            SettingsPage.UpdateStatus="Автопроверка обновлений отложена: предыдущая проверка ещё завершается. Можно проверить вручную.";
            return;
        }
        using var lifetime=CancellationTokenSource.CreateLinkedTokenSource(_quietUpdateLifetime.Token);
        _automaticUpdate=lifetime;
        bool Current()=>!_quietUpdateStopped && _updateGeneration==generation &&
            ReferenceEquals(_automaticUpdate,lifetime) && !lifetime.IsCancellationRequested &&
            ReferenceEquals(Session,owner) && ReferenceEquals(Services.Settings,settings) &&
            settings.CheckForUpdates && Services.HasUpdateChannel &&
            string.Equals(Services.AppVersion,version,StringComparison.Ordinal) &&
            ReferenceEquals(Services.QuietForegroundSource,foreground) && OwnsQuietBudget(budget,clock);
        try
        {
            var result=await budget.RunBackgroundAsync<UpdateInfo>(QuietOwnWorkKind.UpdateMetadata,foreground,
                ct=>Services.CheckForUpdatesAsync(ct),()=>Task.CompletedTask,lifetime.Token,Current);
            if (Current())
            {
                SettingsPage.UpdateStatus=UpdateCheckStatus(result,automatic:true);
                if (Current()) PublishUpdate(result);
            }
            else if (!_quietUpdateStopped && _updateGeneration==generation)
                SettingsPage.UpdateStatus="Автопроверка обновлений не завершена: контекст изменился. Можно проверить вручную.";
        }
        finally { if (ReferenceEquals(_automaticUpdate,lifetime)) _automaticUpdate=null; }
    }

    internal async Task<QuietOwnWorkResult<UpdateInfo>> CheckExplicitUpdateMetadataAsync()
    {
        if (_quietUpdateStopped || !Services.HasUpdateChannel) return new(QuietOwnWorkOutcome.Cancelled,null);
        // User initiation invalidates pending automatic admission. If the automatic
        // actual worker is still draining, refuse overlap rather than retry it.
        var generation=++_updateGeneration;
        try { _automaticUpdate?.Cancel(); } catch(ObjectDisposedException) { } catch(AggregateException) { }
        var owner=Session;
        var version=Services.AppVersion;
        var clock=Services.MonitoringClock;
        var budget=TryGetQuietOwnBudget(clock);
        if (budget is null) return new(QuietOwnWorkOutcome.Busy,null);
        bool Current()=>!_quietUpdateStopped && _updateGeneration==generation &&
            ReferenceEquals(Session,owner) && Services.HasUpdateChannel &&
            string.Equals(Services.AppVersion,version,StringComparison.Ordinal) && OwnsQuietBudget(budget,clock);
        var result=await budget.RunExplicitAsync<UpdateInfo>(QuietOwnWorkKind.UpdateMetadata,
            ct=>Services.CheckForUpdatesAsync(ct),()=>Task.CompletedTask,_quietUpdateLifetime.Token,Current);
        if (!Current()) return new(QuietOwnWorkOutcome.Cancelled,null);
        PublishUpdate(result);
        return result;
    }

    private void PublishUpdate(QuietOwnWorkResult<UpdateInfo> result)
    {
        // Only a completed, accepted metadata result may replace the existing banner.
        // Unavailable/Busy/Cancelled/Failed cannot establish that the earlier offer disappeared.
        if (result.Outcome!=QuietOwnWorkOutcome.Completed || result.Value is not { } update) return;
        if (update.IsNewer)
        {
            UpdateMessage=$"Доступна новая версия {update.LatestVersion}";
            UpdateUrl=update.Url;
        }
        else
        {
            UpdateMessage=null;
            UpdateUrl=null;
        }
    }

    internal static string UpdateCheckStatus(QuietOwnWorkResult<UpdateInfo> result,bool automatic)
    {
        var prefix=automatic ? "Автопроверка обновлений" : "Проверка обновлений";
        return result.Outcome switch
        {
            QuietOwnWorkOutcome.Completed when result.Value is {IsNewer:true} update => $"Доступна версия {update.LatestVersion}.",
            QuietOwnWorkOutcome.Completed when result.Value is not null => "Новых версий Opti не найдено.",
            QuietOwnWorkOutcome.DeferredForegroundGame or QuietOwnWorkOutcome.DeferredCooldown =>
                prefix+" отложена: игра на переднем плане или недавно была активна. Можно проверить вручную.",
            QuietOwnWorkOutcome.DeferredUnknownForeground =>
                prefix+" отложена: контекст окна неизвестен. Можно проверить вручную.",
            QuietOwnWorkOutcome.Busy => prefix+" не началась: предыдущая проверка ещё завершается. Повторите вручную.",
            QuietOwnWorkOutcome.Cancelled => prefix+" не завершена: контекст изменился или проверка отменена.",
            _ => "Не удалось получить список версий Opti с GitHub.",
        };
    }
}
