using Opti.Analysis.Detectors;
using Opti.Core.Profile;
using Opti.Fixes.Catalog;

namespace Opti.Workflow.Cleanup;

/// <summary>Только уже измеренная категория. Здесь нет пути, команды очистки или флага текущего выбора.</summary>
public sealed record MaintenanceCategory(string Title, long Bytes, int Files, bool Manual, bool Optional);

public sealed record MaintenanceVolume(string Letter, double SizeGb, double FreeGb)
{
    // Тот же ориентир, что в DiskFullDetector. Не требование Windows и не прогноз ускорения.
    public bool BelowGuide => FreeGb / SizeGb < 0.1;
    public double GapGb => BelowGuide ? Math.Max(0, SizeGb / 10 - FreeGb) : 0;
}

public sealed record MaintenanceStartup(int Observed, int Enabled, int UserCandidates,
    int HighImpact, int UnknownImpact, bool Partial)
{
    // Порог для проверки, а не утверждение, что программы замедляют вход.
    public bool WorthReview => Enabled > StartupHeavyDetector.MaxItems || HighImpact >= 3;
}

public enum MaintenancePriority { WindowsSpace, Startup, ReviewSizes, NeedAnalysis, NoPriority }

/// <summary>
/// Оценка по снимку анализа и уже полученным размерам. Не опрашивает ПК и ничего не выбирает.
/// Категории могут пересекаться и лежать на разных томах, поэтому не вычитаем их из дефицита места.
/// </summary>
public sealed record MaintenanceAssessment(
    DateTimeOffset? AnalyzedAt, MaintenanceVolume? WindowsVolume, MaintenanceStartup? Startup,
    MaintenanceCategory? LargestStandard, MaintenanceCategory? LargestOptional, MaintenanceCategory? LargestManual)
{
    public MaintenancePriority Priority => WindowsVolume?.BelowGuide == true ? MaintenancePriority.WindowsSpace
        : Startup?.WorthReview == true ? MaintenancePriority.Startup
        : LargestStandard is not null || LargestOptional is not null || LargestManual is not null ? MaintenancePriority.ReviewSizes
        : WindowsVolume is null || Startup is null || Startup.Partial ? MaintenancePriority.NeedAnalysis
        : MaintenancePriority.NoPriority;

    public static MaintenanceAssessment Assess(SystemProfile? profile, IEnumerable<MaintenanceCategory>? measured = null)
    {
        MaintenanceVolume? volume = null;
        if (profile?.Disks is { } disks && disks.All(d => d is { DriveLetters: not null, Volumes: not null }
                && d.Volumes.All(v => v is not null)) && VolumeSpace.SystemReading(profile) is { } reading)
            volume = new(reading.Letter, reading.SizeGb, reading.FreeGb);

        var rows = measured?.Where(c => c is { Bytes: > 0, Files: >= 0 } && !string.IsNullOrWhiteSpace(c.Title)).ToArray() ?? [];
        return new(profile is not null && profile.CollectedAt != default ? profile.CollectedAt : null, volume, Inventory(profile),
            rows.Where(c => !c.Manual && !c.Optional).MaxBy(c => c.Bytes),
            rows.Where(c => !c.Manual && c.Optional).MaxBy(c => c.Bytes),
            rows.Where(c => c.Manual).MaxBy(c => c.Bytes));
    }

    private static MaintenanceStartup? Inventory(SystemProfile? profile)
    {
        if (profile?.Background?.StartupItems is not { Count: > 0 } source) return null;
        var entries = source.Where(i => i is not null && !string.IsNullOrWhiteSpace(i.Name)
            && !i.Name.Any(char.IsControl)).ToArray();
        if (entries.Length == 0) return null;
        var enabled = entries.Where(i => i.Enabled).ToArray();
        bool partial = entries.Length != source.Count || profile.CollectorErrors is null ||
            profile.CollectorErrors.Any(e => e?.StartsWith("Автозагрузка:", StringComparison.OrdinalIgnoreCase) == true ||
                e?.StartsWith("Фоновые программы:", StringComparison.OrdinalIgnoreCase) == true);
        // Проверяем неоднозначные имена и ключи вместе с выключенными строками, как при выборе исправления.
        int candidates = StartupDisableFix.SelectableStartupItems(source.Where(i => i is not null))
            .Count(i => !i.Name.Any(char.IsControl));
        return new(entries.Length, enabled.Length, candidates, enabled.Count(i => i.Impact == StartupImpact.High),
            enabled.Count(i => i.Impact == StartupImpact.Unknown || !Enum.IsDefined(i.Impact)), partial);
    }
}
