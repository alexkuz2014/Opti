using Opti.Analysis;
using Opti.Analysis.Collectors;
using Opti.Core.Fixes;
using Opti.Core.Profile;
using Opti.Fixes.Services;
using Opti.Workflow.Sessions;
using Opti.Workflow.Adaptive;

namespace Opti.Workflow.Monitoring;

public enum AdaptiveRecheckState { VerifiedSettingsOnly, SettingsDiffer, ApplyUnconfirmed, RecheckUnavailable, RecheckCancelled, RecheckTimedOut, OwnerOrJournalChanged }
public enum AdaptiveRecheckReason { None, DifferentSetting, UnknownSetting, ApplyReceiptNotConfirmed, ReadbackMarkerUnavailable, MissingOrStaleCollector, Cancelled, TimedOut, OwnerOrJournalChanged }
public enum AdaptiveSettingKind { DisplayRefresh, GameMode, WindowedOptimizations, SingleGameGpuPreference }
public enum AdaptiveGameGpuPreference { Missing, SystemDefault, PowerSaving, HighPerformance }
public enum AdaptiveSettingApplyState { Unconfirmed, ConfirmedWrite, NoWrite }
public enum AdaptiveSettingReadbackState { NotChecked, Desired, Different, Unavailable }
public enum AdaptivePerformanceTrialState { NativeTargetCaptureUnavailable }

/// <summary>Fixed, bounded configuration values only. A null value is unknown, not disabled or zero.</summary>
public sealed record AdaptiveSettingValue(int? RefreshHz = null, bool? GameModeEnabled = null,
    bool? WindowedOptimizationsEnabled = null, bool? VrrOptimizationsEnabled = null,
    AdaptiveGameGpuPreference? GameGpuPreference = null);

public sealed record AdaptiveSettingCheck(AdaptiveSettingKind Kind, AdaptiveSettingValue Before,
    AdaptiveSettingValue Expected, AdaptiveSettingValue? Observed, AdaptiveSettingApplyState ApplyState,
    AdaptiveSettingReadbackState ReadbackState);

/// <summary>One terminal receipt of a real, explicitly approved local setting group. This reports a fresh
/// configuration read, not performance or a measured frame trial, and authorizes no apply/keep/rollback action.</summary>
public sealed class AdaptiveRecheckReceipt
{
    internal AdaptiveRecheckReceipt(AdaptiveRecheckState state, AdaptiveRecheckReason reason,
        DateTimeOffset? beforeCollectedUtc, DateTimeOffset? recheckedUtc,
        IEnumerable<AdaptiveSettingCheck> settings, bool restorePointWarning)
    {
        State = state; Reason = reason; BeforeCollectedUtc = beforeCollectedUtc?.ToUniversalTime();
        RecheckedUtc = recheckedUtc?.ToUniversalTime(); Settings = Array.AsReadOnly(settings.ToArray());
        RestorePointWarningReported = restorePointWarning;
    }
    public AdaptiveRecheckState State { get; }
    public AdaptiveRecheckReason Reason { get; }
    public DateTimeOffset? BeforeCollectedUtc { get; }
    public DateTimeOffset? RecheckedUtc { get; }
    public IReadOnlyList<AdaptiveSettingCheck> Settings { get; }
    public bool RestorePointWarningReported { get; }
    public bool RequiresReview => State != AdaptiveRecheckState.VerifiedSettingsOnly || RestorePointWarningReported;
    public AdaptivePerformanceTrialState PerformanceTrialState => AdaptivePerformanceTrialState.NativeTargetCaptureUnavailable;
    public bool CanClaimPerformanceEffect => false;
    public bool CanKeepAutomatically => false;
    public bool CanRollbackAutomatically => false;
    public string SummaryText => (State switch
    {
        AdaptiveRecheckState.VerifiedSettingsOnly => $"Независимой повторной проверкой подтверждено настроек: {Settings.Count}. Это состояние настроек, не эффект производительности.",
        AdaptiveRecheckState.SettingsDiffer => "Повторная проверка обнаружила отличие от записанного значения. Не повторяйте применение; проверьте историю.",
        AdaptiveRecheckState.ApplyUnconfirmed => "Весь подтверждённый пакет записей не удалось подтвердить. Повторный запуск и проверка эффекта не выполняются; проверьте историю.",
        AdaptiveRecheckState.RecheckCancelled => "Повторная проверка остановлена. Текущее состояние не подтверждено.",
        AdaptiveRecheckState.RecheckTimedOut => "Время повторной проверки истекло. Текущее состояние не подтверждено; автоматического повтора не будет.",
        AdaptiveRecheckState.OwnerOrJournalChanged => "Владелец или записи изменились. Повторная проверка не подтверждена; проверьте историю.",
        _ => "Не удалось независимо подтвердить текущее состояние всех настроек. Повторных изменений не выполнялось.",
    }) + (RestorePointWarningReported ? " Создание точки восстановления не подтверждено." : "") +
        " Подтверждённая запись кадров выбранной цели недоступна; автоматическое сохранение эффекта или откат не выполняются.";
}

/// <summary>Opaque, single-use, in-process snapshot created only after the actual explicit review.
/// Never persisted or serialized; target names and journal values are not in the public receipt.</summary>
public sealed class AdaptiveSettingApproval
{
    internal AdaptiveSettingApproval(TuneSession owner, DateTimeOffset approvedAtUtc,
        DateTimeOffset beforeCollectedUtc, IReadOnlyList<AdaptiveApprovedSetting> settings,
        IReadOnlyList<AdaptiveDisplayIdentity> displayTopology)
    {
        Owner = owner; OwnerId = owner.Id; CreatedAt = owner.CreatedAt;
        OriginalProfile = owner.Profile!; ApprovedAtUtc = approvedAtUtc; BeforeCollectedUtc = beforeCollectedUtc;
        Settings = settings; DisplayTopology = displayTopology;
        BrainDispatchDigest = owner.BrainReviewOnly ? DispatchDigest(owner) : null;
    }
    internal byte[]? BrainDispatchDigest { get; }
    internal static byte[] DispatchDigest(TuneSession owner) =>
        System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
            Opti.Core.Json.OptiJson.Serialize(new { owner.Id, owner.CreatedAt, owner.Goal, owner.MonitoringReviewOnly,
                owner.BrainReviewOnly, owner.Profile, owner.Findings, owner.FixOptions })));
    internal TuneSession Owner { get; }
    internal string OwnerId { get; }
    internal DateTimeOffset CreatedAt { get; }
    internal SystemProfile OriginalProfile { get; }
    internal DateTimeOffset ApprovedAtUtc { get; }
    internal DateTimeOffset BeforeCollectedUtc { get; }
    internal IReadOnlyList<AdaptiveApprovedSetting> Settings { get; }
    internal IReadOnlyList<AdaptiveDisplayIdentity> DisplayTopology { get; }
    private int _brainDispatched;
    internal bool TryBeginBrainDispatch() => Interlocked.Exchange(ref _brainDispatched, 1) == 0;
    private int _consumed;
    internal bool TryConsume() => Interlocked.Exchange(ref _consumed, 1) == 0;
}

internal sealed record AdaptiveDisplayIdentity(string Device, int Width, int Height, int MaxHz, int ModeBitsPerPixel,
    string? Adapter, string? FriendlyName, bool? IsInternal);
internal sealed record AdaptiveApprovedSetting(AdaptiveSettingKind Kind, string FixId, ChangeType Type,
    string Target, AdaptiveSettingValue Before, AdaptiveSettingValue Expected, string Collector,
    string? Display = null, string? GamePath = null);

internal static class AdaptiveSettingRecheck
{
    internal static readonly TimeSpan ReadBudget = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan ProfileAge = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan ClockTolerance = TimeSpan.FromSeconds(5);
    internal static bool SafeDate(DateTimeOffset date) => date != default && date.UtcDateTime.Year is >= 2000 and <= 2100;
    internal static bool Fresh(DateTimeOffset observed, DateTimeOffset now) =>
        SafeDate(observed) && SafeDate(now) && observed <= now && now - observed <= ProfileAge;

    internal static bool KnownHz(int n) => n is >= 2 and <= 2000;
    internal static bool CollectorOk(AnalysisResult analysis, string name)
    {
        if (analysis.Timings is null || analysis.Timings.Count > 64 || analysis.Profile.CollectorErrors is not { Count: 0 }) return false;
        var rows = analysis.Timings.Where(t => t is not null && t.Name == name).Take(2).ToArray();
        return rows is [CollectorTiming { Error: null } timing] && timing.Elapsed >= TimeSpan.Zero && timing.Elapsed <= ReadBudget;
    }

    internal static IReadOnlyList<AdaptiveDisplayIdentity>? Topology(SystemProfile profile)
    {
        if (profile.Displays is not { Count: > 0 and <= 16 } displays ||
            displays.Any(d => d is null || string.IsNullOrWhiteSpace(d.DeviceName) || d.DeviceName.Length > 512 ||
                d.DeviceName.Contains('|') || d.DeviceName.Any(char.IsControl) || !d.HasLocalCompatibleRefreshObservation) ||
            displays.Select(d => d.DeviceName).Distinct(StringComparer.OrdinalIgnoreCase).Count() != displays.Count) return null;
        return Array.AsReadOnly(displays.Select(d => new AdaptiveDisplayIdentity(d.DeviceName.ToUpperInvariant(), d.Width, d.Height,
            d.CompatibleRefreshMaximumHz!.Value, d.CompatibleRefreshModeBitsPerPixel!.Value, d.AdapterName, d.FriendlyName, d.IsInternal)).OrderBy(d => d.Device, StringComparer.Ordinal).ToArray());
    }

    internal static AdaptiveSettingValue? Observed(AdaptiveSettingApproval approval, AdaptiveApprovedSetting setting, AnalysisResult fresh)
    {
        if (!CollectorOk(fresh, setting.Collector)) return null;
        var p = fresh.Profile;
        switch (setting.Kind)
        {
            case AdaptiveSettingKind.DisplayRefresh:
                // The logical display and mode must still match. No inference of physical monitor identity from its friendly name.
                if (Topology(p) is not { } topology || !topology.SequenceEqual(approval.DisplayTopology)) return null;
                var display = p.Displays.SingleOrDefault(d => string.Equals(d.DeviceName, setting.Display, StringComparison.OrdinalIgnoreCase));
                return display is { } d && KnownHz(d.CurrentHz) ? new(RefreshHz: d.CurrentHz) : null;
            case AdaptiveSettingKind.GameMode:
                return p.Graphics?.GameModeEnabled is bool mode ? new(GameModeEnabled: mode) : null;
            case AdaptiveSettingKind.SingleGameGpuPreference:
                if (!CollectorOk(fresh, "Видеокарты и экраны") || !CollectorOk(fresh, "Windows") ||
                    setting.GamePath is not { } approvedPath ||
                    BrainGpuPreferenceTarget.ReviewPath(p, approval.Owner.Goal, approvedPath) is not { } target ||
                    !string.Equals(target, approvedPath, StringComparison.Ordinal)) return null;
                var values = p.Games.Single(g => g.Executables is [var exe] &&
                    string.Equals(exe, target, StringComparison.Ordinal)).ExeGpuPreferences;
                if (values.Count == 0) return new(GameGpuPreference: AdaptiveGameGpuPreference.Missing);
                return values.Values.Single() switch
                {
                    0 => new(GameGpuPreference: AdaptiveGameGpuPreference.SystemDefault),
                    1 => new(GameGpuPreference: AdaptiveGameGpuPreference.PowerSaving),
                    2 => new(GameGpuPreference: AdaptiveGameGpuPreference.HighPerformance),
                    _ => null,
                };
            case AdaptiveSettingKind.WindowedOptimizations:
                return CollectorOk(fresh, "Windows") && p.Os.IsWindows11 &&
                    p.Graphics is { WindowedOptimizationsEnabled: bool windowed, VrrOptimizationsEnabled: bool vrr }
                    ? new(WindowedOptimizationsEnabled: windowed, VrrOptimizationsEnabled: vrr) : null;
            default: return null;
        }
    }

    // The collector treats a missing Game Mode registry value as the Windows default (enabled).
    // For independent confirmation require the exact actual explicit value, not that fallback.
    internal static bool ExplicitObservedMatches(AdaptiveApprovedSetting setting, AdaptiveSettingValue observed, StateValue current) =>
        setting.Kind switch
        {
            AdaptiveSettingKind.DisplayRefresh => observed.RefreshHz is int hz &&
                current == StateValue.Str(hz.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            AdaptiveSettingKind.GameMode => observed.GameModeEnabled is bool mode && current == StateValue.DWord(mode ? 1u : 0u),
            AdaptiveSettingKind.SingleGameGpuPreference => observed.GameGpuPreference switch
            {
                AdaptiveGameGpuPreference.Missing => current == StateValue.Missing,
                AdaptiveGameGpuPreference.SystemDefault => current == StateValue.Str("GpuPreference=0;"),
                AdaptiveGameGpuPreference.PowerSaving => current == StateValue.Str("GpuPreference=1;"),
                AdaptiveGameGpuPreference.HighPerformance => current == StateValue.Str("GpuPreference=2;"),
                _ => false,
            },
            AdaptiveSettingKind.WindowedOptimizations => current is { Exists: true, Kind: "String", Value.Length: > 0 and <= 65536 },
            _ => false,
        };

    internal static bool WithinReadWindow(AdaptiveSettingApproval approval, AnalysisResult? fresh, DateTimeOffset applied,
        DateTimeOffset start, DateTimeOffset end, TimeSpan elapsed) =>
        fresh?.Profile is { } p && !ReferenceEquals(p, approval.OriginalProfile) && SafeDate(applied) && SafeDate(start) && SafeDate(end) &&
        applied <= start && start <= end && elapsed >= TimeSpan.Zero && elapsed <= ReadBudget &&
        (end - start - elapsed).Duration() <= ClockTolerance && SafeDate(p.CollectedAt) &&
        p.CollectedAt >= start && p.CollectedAt <= end && p.CollectedAt > approval.BeforeCollectedUtc;
}
