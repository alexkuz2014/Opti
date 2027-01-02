using System.Net;
using System.Text;
using Opti.Workflow.Monitoring;

namespace Opti.Workflow.Reports;

/// <summary>Fixed, bounded projection of the actual live-owner configuration recheck. Caller must supply
/// the exact owner-checked terminal receipt (never reconstruct it from history). No raw identity, journal,
/// file paths, game names, native frames, action authorization or performance profile is retained here.</summary>
public sealed class AdaptiveFeedbackReport
{
    private AdaptiveFeedbackReport(bool accepted, AdaptiveRecheckState? state, AdaptiveRecheckReason? reason,
        DateTimeOffset? before, DateTimeOffset? rechecked, IReadOnlyList<AdaptiveSettingCheck> settings, bool warning)
    {
        ReceiptAccepted=accepted; State=state; Reason=reason; BeforeCollectedUtc=before; RecheckedUtc=rechecked;
        Settings=Array.AsReadOnly(settings.ToArray()); RestorePointWarningReported=warning;
    }
    public bool ReceiptAccepted { get; }
    public AdaptiveRecheckState? State { get; }
    public AdaptiveRecheckReason? Reason { get; }
    public DateTimeOffset? BeforeCollectedUtc { get; }
    public DateTimeOffset? RecheckedUtc { get; }
    public IReadOnlyList<AdaptiveSettingCheck> Settings { get; }
    public bool RestorePointWarningReported { get; }
    public bool RequiresReview => !ReceiptAccepted || State != AdaptiveRecheckState.VerifiedSettingsOnly || RestorePointWarningReported;
    public int ConfirmedWrites => Settings.Count(r=>r.ApplyState==AdaptiveSettingApplyState.ConfirmedWrite);
    public int ConfirmedAtRecheck => Settings.Count(r=>r.ReadbackState==AdaptiveSettingReadbackState.Desired);
    public AdaptivePerformanceTrialState PerformanceTrialState => AdaptivePerformanceTrialState.NativeTargetCaptureUnavailable;
    public bool CanClaimPerformanceEffect => false;
    public bool PerformanceProfileRetained => false;
    public bool CanApplyAutomatically => false;
    public bool CanRollbackAutomatically => false;
    public PersonalTuneMemoryDisposition MemoryDisposition => RequiresReview
        ? PersonalTuneMemoryDisposition.NotRetainedRecheckNeedsReview : PersonalTuneMemoryDisposition.NotRetainedNativeTargetCaptureUnavailable;

    public static AdaptiveFeedbackReport? Capture(AdaptiveRecheckReceipt? receipt)
    {
        if (receipt is null) return null;
        if (!Enum.IsDefined(receipt.State) || !Enum.IsDefined(receipt.Reason) || receipt.CanClaimPerformanceEffect || receipt.CanKeepAutomatically
            || receipt.CanRollbackAutomatically || receipt.PerformanceTrialState!=AdaptivePerformanceTrialState.NativeTargetCaptureUnavailable
            || receipt.BeforeCollectedUtc is not { } before || !PersonalTuneMemoryPolicy.ValidTime(before)
            || receipt.Settings is not { Count:>0 and <=3 } rows
            || rows.Any(row=>!ValidRow(row)) || rows.Select(row=>row.Kind).Distinct().Count()!=rows.Count
            || !StateMatches(receipt, before)) return Unconfirmed();
        // Explicit immutable value copies; never carry a future receipt field into an export by reflection.
        var copy=rows.Select(r=>new AdaptiveSettingCheck(r.Kind,Copy(r.Before),Copy(r.Expected),r.Observed is { } v ? Copy(v) : null,r.ApplyState,r.ReadbackState)).ToArray();
        return new(true,receipt.State,receipt.Reason,before,receipt.RecheckedUtc,copy,receipt.RestorePointWarningReported);
    }

    internal static AdaptiveFeedbackReport Unconfirmed() => new(false,null,null,null,null,[],false);
    private static AdaptiveSettingValue Copy(AdaptiveSettingValue v)=>new(v.RefreshHz,v.GameModeEnabled,v.WindowedOptimizationsEnabled,v.VrrOptimizationsEnabled,v.GameGpuPreference);
    private static bool ValidValue(AdaptiveSettingKind kind,AdaptiveSettingValue? v) => v is not null && (kind switch
    {
        AdaptiveSettingKind.DisplayRefresh => v.RefreshHz is >=2 and <=2000 && v.GameModeEnabled is null && v.WindowedOptimizationsEnabled is null && v.VrrOptimizationsEnabled is null && v.GameGpuPreference is null,
        AdaptiveSettingKind.GameMode => v.RefreshHz is null && v.GameModeEnabled.HasValue && v.WindowedOptimizationsEnabled is null && v.VrrOptimizationsEnabled is null && v.GameGpuPreference is null,
        AdaptiveSettingKind.WindowedOptimizations => v.RefreshHz is null && v.GameModeEnabled is null && v.WindowedOptimizationsEnabled.HasValue && v.VrrOptimizationsEnabled.HasValue && v.GameGpuPreference is null,
        AdaptiveSettingKind.SingleGameGpuPreference => v.RefreshHz is null && v.GameModeEnabled is null && v.WindowedOptimizationsEnabled is null && v.VrrOptimizationsEnabled is null && v.GameGpuPreference is { } gpu && Enum.IsDefined(gpu),
        _ => false,
    });
    private static bool ValidRow(AdaptiveSettingCheck? row)
    {
        if (row is null || !ValidValue(row.Kind,row.Before) || !ValidValue(row.Kind,row.Expected) || row.Before==row.Expected
            || !Enum.IsDefined(row.ApplyState) || !Enum.IsDefined(row.ReadbackState)) return false;
        bool expected=row.Kind switch
        {
            AdaptiveSettingKind.DisplayRefresh => row.Expected.RefreshHz-row.Before.RefreshHz>=2,
            AdaptiveSettingKind.GameMode => row.Before.GameModeEnabled==false && row.Expected.GameModeEnabled==true,
            AdaptiveSettingKind.SingleGameGpuPreference => row.Before.GameGpuPreference==AdaptiveGameGpuPreference.Missing && row.Expected.GameGpuPreference==AdaptiveGameGpuPreference.HighPerformance,
            AdaptiveSettingKind.WindowedOptimizations => row.Expected.WindowedOptimizationsEnabled==true && row.Expected.VrrOptimizationsEnabled==true,
            _=>false,
        };
        return expected && (row.ReadbackState switch
        {
            AdaptiveSettingReadbackState.Desired => row.ApplyState==AdaptiveSettingApplyState.ConfirmedWrite && row.Observed==row.Expected,
            // Different may have equal displayed booleans but an exact backing value differs. Trust the readback category, not equality alone.
            AdaptiveSettingReadbackState.Different => row.ApplyState==AdaptiveSettingApplyState.ConfirmedWrite && (ValidValue(row.Kind,row.Observed) ||
                row.Kind==AdaptiveSettingKind.WindowedOptimizations && row.Observed is null),
            AdaptiveSettingReadbackState.Unavailable => row.ApplyState==AdaptiveSettingApplyState.ConfirmedWrite && row.Observed is null,
            AdaptiveSettingReadbackState.NotChecked => row.Observed is null,
            _=>false,
        });
    }
    private static bool StateMatches(AdaptiveRecheckReceipt r,DateTimeOffset before)
    {
        if(r.RecheckedUtc is { } rechecked)
        {
            if(!PersonalTuneMemoryPolicy.ValidTime(rechecked) || rechecked<=before || r.Settings.Any(x=>x.ReadbackState==AdaptiveSettingReadbackState.NotChecked))return false;
            return r.State switch
            {
                AdaptiveRecheckState.VerifiedSettingsOnly => r.Reason==AdaptiveRecheckReason.None && r.Settings.All(x=>x.ReadbackState==AdaptiveSettingReadbackState.Desired),
                AdaptiveRecheckState.SettingsDiffer => r.Reason==AdaptiveRecheckReason.DifferentSetting && r.Settings.Any(x=>x.ReadbackState==AdaptiveSettingReadbackState.Different),
                AdaptiveRecheckState.RecheckUnavailable => r.Reason==AdaptiveRecheckReason.UnknownSetting && r.Settings.Any(x=>x.ReadbackState==AdaptiveSettingReadbackState.Unavailable)
                    && !r.Settings.Any(x=>x.ReadbackState==AdaptiveSettingReadbackState.Different),
                _=>false,
            };
        }
        if(r.Settings.Any(x=>x.ReadbackState!=AdaptiveSettingReadbackState.NotChecked))return false;
        return (r.State,r.Reason) switch
        {
            (AdaptiveRecheckState.ApplyUnconfirmed,AdaptiveRecheckReason.ApplyReceiptNotConfirmed or AdaptiveRecheckReason.ReadbackMarkerUnavailable)=>true,
            (AdaptiveRecheckState.RecheckUnavailable,AdaptiveRecheckReason.MissingOrStaleCollector)=>true,
            (AdaptiveRecheckState.RecheckCancelled,AdaptiveRecheckReason.Cancelled)=>true,
            (AdaptiveRecheckState.RecheckTimedOut,AdaptiveRecheckReason.TimedOut)=>true,
            (AdaptiveRecheckState.OwnerOrJournalChanged,AdaptiveRecheckReason.OwnerOrJournalChanged)=>true,
            _=>false,
        };
    }

    public string Headline => !ReceiptAccepted ? "Повторная проверка не подтверждена" : State switch
    {
        AdaptiveRecheckState.VerifiedSettingsOnly => "Настройки повторно проверены",
        AdaptiveRecheckState.SettingsDiffer => "Обнаружено отличие настроек",
        AdaptiveRecheckState.ApplyUnconfirmed => "Применение не подтверждено полностью",
        AdaptiveRecheckState.RecheckCancelled => "Повторная проверка остановлена",
        AdaptiveRecheckState.RecheckTimedOut => "Время повторной проверки истекло",
        AdaptiveRecheckState.OwnerOrJournalChanged => "Состояние сессии изменилось",
        _ => "Повторная проверка не завершена полностью",
    };
    public string ActionText => ReceiptAccepted ? $"Подтверждённых записей настройки: {ConfirmedWrites} из {Settings.Count}. Повторным чтением подтверждено: {ConfirmedAtRecheck}."
        + (RestorePointWarningReported ? " Создание точки восстановления не подтверждено." : "")
        : "Достоверного отчёта о повторном чтении нет.";
    public string EffectText => "Эффект повторной проверки неизвестен: подтверждённая запись кадров выбранной цели недоступна. Настройки не доказывают прирост FPS.";
    public string MemoryText => MemoryDisposition==PersonalTuneMemoryDisposition.NotRetainedRecheckNeedsReview
        ? "Память оптимизации: профиль производительности не сохранён — нужна проверка результата и сопоставимый замер."
        : "Память оптимизации: профиль производительности не сохранён — проверены настройки, а не сопоставимые кадры игры.";
    public string NextStep => RequiresReview ? "Проверьте записи в «Истории». Повторных изменений или автоматического отката нет."
        : "Настройки подтверждены на момент проверки. " + (Settings.Any(r=>r.Kind==AdaptiveSettingKind.SingleGameGpuPreference)
            ? "Для предпочтения GPU перезапустите игру вручную, если она была открыта. " : "") + "Повторите тот же игровой участок с браузером, удалённым подключением, звуком и записью, не закрывая их. Сравните системные показатели и статистику записи; это не подтверждает FPS. Автоматического применения или отката нет.";
    public string SummaryText => $"{Headline}. {ActionText} {EffectText} {MemoryText}";

    public static string SettingTitle(AdaptiveSettingKind kind)=>kind switch
    {
        AdaptiveSettingKind.DisplayRefresh=>"Частота обновления экрана", AdaptiveSettingKind.GameMode=>"Игровой режим Windows",
        AdaptiveSettingKind.WindowedOptimizations=>"Оптимизация оконных игр и VRR", AdaptiveSettingKind.SingleGameGpuPreference=>"Предпочтение GPU для одной игры", _=>"Настройка не определена",
    };
    public static string SettingText(AdaptiveSettingKind kind,AdaptiveSettingValue? value)
    {
        if(!ValidValue(kind,value))return "Неизвестно";
        string OnOff(bool? state)=>state==true?"Вкл.":"Выкл.";
        return kind switch
        {
            AdaptiveSettingKind.DisplayRefresh=>$"{value!.RefreshHz} Гц", AdaptiveSettingKind.GameMode=>OnOff(value!.GameModeEnabled),
            AdaptiveSettingKind.SingleGameGpuPreference => value!.GameGpuPreference switch
            {
                AdaptiveGameGpuPreference.Missing=>"Нет явного выбора",
                AdaptiveGameGpuPreference.SystemDefault=>"Выбор Windows",
                AdaptiveGameGpuPreference.PowerSaving=>"Энергосбережение",
                _=>"Высокая производительность",
            },
            _=>$"Окна: {OnOff(value!.WindowedOptimizationsEnabled)}; VRR: {OnOff(value.VrrOptimizationsEnabled)}",
        };
    }
    public static string ReadbackText(AdaptiveSettingReadbackState state)=>state switch
    {
        AdaptiveSettingReadbackState.Desired=>"Подтверждено", AdaptiveSettingReadbackState.Different=>"Обнаружено отличие",
        AdaptiveSettingReadbackState.Unavailable=>"Недоступно", _=>"Не проверено",
    };

    public string SettingsText=>string.Join("\n",Settings.Select(r=>$"{SettingTitle(r.Kind)}: {SettingText(r.Kind,r.Before)} → {SettingText(r.Kind,r.Expected)}. Повторно: {SettingText(r.Kind,r.Observed)} ({ReadbackText(r.ReadbackState)})."));
}

/// <summary>Same fixed, encoded feedback in both existing local HTML report formats.</summary>
internal static class AdaptiveFeedbackHtml
{
    internal static void Append(StringBuilder html,AdaptiveFeedbackReport report)
    {
        static string E(string text)=>WebUtility.HtmlEncode(text);
        html.Append("<section><h2>Повторная проверка настроек</h2><p><strong>").Append(E(report.Headline)).Append("</strong></p><p>")
            .Append(E(report.ActionText)).Append("</p><p>").Append(E(report.EffectText)).Append("</p><p>").Append(E(report.MemoryText)).Append("</p>");
        if(report.Settings.Count>0)
        {
            html.Append("<details><summary>Показания по настройкам</summary><ul>");
            foreach(var row in report.Settings) html.Append("<li>").Append(E(AdaptiveFeedbackReport.SettingTitle(row.Kind))).Append(": ")
                .Append(E(AdaptiveFeedbackReport.SettingText(row.Kind,row.Before))).Append(" → ").Append(E(AdaptiveFeedbackReport.SettingText(row.Kind,row.Expected)))
                .Append("; повторное чтение: ").Append(E(AdaptiveFeedbackReport.SettingText(row.Kind,row.Observed))).Append(" (")
                .Append(E(AdaptiveFeedbackReport.ReadbackText(row.ReadbackState))).Append(").</li>");
            html.Append("</ul></details>");
        }
        html.Append("<p>").Append(E(report.NextStep)).Append("</p></section>");
    }
}
