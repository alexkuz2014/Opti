using Opti.Core.Fixes;

namespace Opti.Core.Strategy;

/// <summary>Shared safety boundary for candidates in GUI and CLI automatic plans.</summary>
public static class AutoFixPolicy
{
    public static bool IsCandidate(PlannedFix candidate) =>
        !candidate.ApplySeparately &&
        !candidate.Fix.NeedsUserChoice &&
        !candidate.Fix.TouchesBcd &&
        candidate.Fix.Risk != RiskLevel.Risky &&
        candidate.Fix.Id != FixIds.RegistrySecurityDefaults &&
        candidate.Fix.Evidence != EvidenceLevel.Hypothesis;

    public static bool IsUnattended(PlannedFix candidate) =>
        IsCandidate(candidate) && candidate.Selected && candidate.Fix.Risk == RiskLevel.Safe &&
        !candidate.Fix.RequiresReboot && candidate.Fix.Evidence is EvidenceLevel.Solid or EvidenceLevel.Varies &&
        // Новое исправление с уровнем Safe не получает разрешение на фоновое
        // применение по умолчанию. Только проверенные действия с журналом отката.
        candidate.Fix.Id is FixIds.DisplayMaxHz or FixIds.GpuPrefDgpu or FixIds.WindowedOptimizations
            or FixIds.GameModeOn or FixIds.PowerSchemePerf or FixIds.PowerAcTuning;
}
