using System.Globalization;
using Opti.Analysis;
using Opti.Core.Profile;
using Opti.Core.Strategy;

namespace Opti.Workflow.Monitoring;

internal enum GpuPreferencePresence { Unavailable, Missing, Present }
internal interface IGpuPreferencePresenceSource
{
    // One exact local registry VALUE NAME. Never contents, enumeration, write or process launch.
    GpuPreferencePresence ReadPresence(string executable);
}

public enum SingleGameGpuReviewState
{
    CurrentContextUnverified, SelectionAmbiguous, HybridInventoryUnverified, ComfortOrPowerChoice,
    RecordedSettingPreserved, PresentSettingPreserved, PresenceUnconfirmed, SeparateGraphicsSettingsReview,
}

/// <summary>One selected game's read-only review. No executable, title, raw key/value,
/// adapter identity, process identity or hardware-performance claim can leave this receipt.</summary>
public sealed record SingleGameGpuReview(SingleGameGpuReviewState State, int CheckedFiles = 0)
{
    public bool CanApplyAutomatically => false;
    public bool CanAuthorizeMutation => false;
    public bool HasTargetRenderEvidence => false;
    public bool HasVerifiedAdapterPreferenceOrdering => false;
    public bool EffectMeasured => false;
    // The documented settings URI is only a generic entry, not proof the option is
    // exposed on this device. No route opens it or passes a path in this source slice.
    public string? ManualSettingsPage => State == SingleGameGpuReviewState.SeparateGraphicsSettingsReview
        ? "ms-settings:display-advancedgraphics" : null;
}

/// <summary>Explicit local selection only. This is intentionally not an automatic candidate.
/// Existing inventory is heuristic and lexical paths do not prove file/held process identity.
/// Caller must still own the fresh local analysis; no imported report grants authority.
/// A future production route must bind a live exact session and explicit selection/source
/// lifetime, and cancel further reads immediately if that context changes. This standalone
/// in-call check is not that ownership lease or a hard blocking timeout.
/// Read only the bounded selected game's named values, never all installed games' registry values.</summary>
internal static class SingleGameGpuPreferenceReview
{
    internal const int MaximumGames = 256, MaximumFiles = 16;
    private static readonly TimeSpan ProfileAge = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan ReadBudget = TimeSpan.FromSeconds(7);

    internal static SingleGameGpuReview Evaluate(AnalysisResult analysis, SystemProfile profile,
        GameInfo selected, string executable, UserGoal goal, TimeProvider clock,
        IGpuPreferencePresenceSource? source, CancellationToken token = default)
    {
        if (token.IsCancellationRequested || analysis is null || profile is null || clock is null ||
            !ReferenceEquals(analysis.Profile, profile) || !Fresh(profile.CollectedAt, clock.GetUtcNow()) ||
            profile.CollectorErrors is not { Count: 0 } ||
            profile.Os is not { Build: >= 22000 and <= 100000, PendingReboot: false } ||
            profile.Device is not { IsVirtualMachine: false, FormFactorUnverified: false } ||
            analysis.Timings is not { Count: <= 64 } timings ||
            !new[] { "Windows", "Видеокарты и экраны", "Графические настройки Windows", "Игры", "Питание" }
                .All(name => timings.Where(t => t?.Name == name).Take(2).ToArray() is [var t] &&
                    t.Error is null && t.Elapsed >= TimeSpan.Zero && t.Elapsed <= ProfileAge))
            return new(SingleGameGpuReviewState.CurrentContextUnverified);
        if (!Enum.IsDefined(goal) || goal == UserGoal.QuietCool ||
            profile.Power?.OnAcPower != true || profile.Thermals?.ThrottleObserved == true ||
            profile.Thermals?.ReportedAcpiZoneC() >= ThermalInfo.AcpiReviewC)
            return new(SingleGameGpuReviewState.ComfortOrPowerChoice);
        if (!TrySelect(profile, selected, executable, out var files))
            return new(SingleGameGpuReviewState.SelectionAmbiguous);
        if (!KnownPair(profile)) return new(SingleGameGpuReviewState.HybridInventoryUnverified);
        var inventory = Inventory(profile);
        var collectionTime = profile.CollectedAt;
        string? install = selected.InstallDir;

        // Parsed preference dictionary is a sufficient reason to preserve existing intent,
        // never sufficient to prove absence. Missing/unknown sibling registry values are
        // resolved only by named native presence metadata, without parsing their contents.
        if (selected.ExeGpuPreferences is not { Count: 0 })
            return new(SingleGameGpuReviewState.RecordedSettingPreserved);
        if (source is null) return new(SingleGameGpuReviewState.PresenceUnconfirmed);

        int checkedFiles = 0;
        var stamp = clock.GetTimestamp();
        var utc = clock.GetUtcNow();
        bool Current() => !token.IsCancellationRequested && Fresh(profile.CollectedAt, clock.GetUtcNow()) &&
            clock.GetElapsedTime(stamp, clock.GetTimestamp()) is var elapsed && elapsed >= TimeSpan.Zero && elapsed <= ReadBudget &&
            clock.GetUtcNow() - utc is var wall && wall >= TimeSpan.Zero && wall <= ReadBudget &&
            (wall - elapsed).Duration() <= TimeSpan.FromSeconds(2) &&
            profile.CollectedAt.EqualsExact(collectionTime);
        // Two bounded passes: an existing value at either observation preserves all
        // selected game's files. The observations are NOT an atomic transaction.
        for (int pass = 0; pass < 2; pass++)
            foreach (var file in files)
            {
                if (!Current()) return new(SingleGameGpuReviewState.PresenceUnconfirmed, checkedFiles);
                GpuPreferencePresence presence;
                try { presence = source.ReadPresence(file); }
                catch (Exception) { return new(SingleGameGpuReviewState.PresenceUnconfirmed, checkedFiles); }
                if (!Current()) return new(SingleGameGpuReviewState.PresenceUnconfirmed, checkedFiles);
                if (presence == GpuPreferencePresence.Present)
                    return new(SingleGameGpuReviewState.PresentSettingPreserved, Math.Max(checkedFiles, Array.IndexOf(files, file) + 1));
                if (presence != GpuPreferencePresence.Missing)
                    return new(SingleGameGpuReviewState.PresenceUnconfirmed, checkedFiles);
                if (pass == 0) checkedFiles++;
            }
        // Snapshot could have changed due to reentrant caller/source. No requalification
        // from another selection, no trusted ordering or target render engine inference.
        if (!Current() || !TrySelect(profile, selected, executable, out var currentFiles) ||
            !files.SequenceEqual(currentFiles, StringComparer.Ordinal) || selected.InstallDir != install || !KnownPair(profile) ||
            profile.Os is null || profile.Device is null || !inventory.SameAs(Inventory(profile)) ||
            profile.CollectorErrors is not { Count: 0 } ||
            selected.ExeGpuPreferences is not { Count: 0 })
            return new(SingleGameGpuReviewState.PresenceUnconfirmed, checkedFiles);
        return new(SingleGameGpuReviewState.SeparateGraphicsSettingsReview, checkedFiles);
    }

    private static bool Fresh(DateTimeOffset captured, DateTimeOffset now) =>
        captured.UtcDateTime.Year is >= 2000 and <= 2100 && now.UtcDateTime.Year is >= 2000 and <= 2100 &&
        captured <= now && now - captured <= ProfileAge;

    private static bool TrySelect(SystemProfile profile, GameInfo selected, string executable, out string[] files)
    {
        files = [];
        if (selected is null || profile.Games is not { Count: > 0 and <= MaximumGames } games ||
            games.Count(g => ReferenceEquals(g, selected)) != 1 || !LexicalAbsolute(selected.InstallDir, false) ||
            selected.Executables is not { Count: > 0 and <= MaximumFiles } names) return false;
        string root = selected.InstallDir!;
        if (!LexicalAbsolute(executable, true) ||
            names.Count(n => string.Equals(n, executable, StringComparison.OrdinalIgnoreCase)) != 1 ||
            names.Distinct(StringComparer.OrdinalIgnoreCase).Count() != names.Count ||
            names.Any(n => !LexicalAbsolute(n, true) || !n.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase)))
            return false;
        // Only enumerate bounded local inventory for alias/ambiguous ownership refusal.
        // Never query other games' settings. Lexical identity cannot attest reparse points,
        // hardlinks or a running game; no actual file handle is acquired here.
        foreach (var other in games)
        {
            if (ReferenceEquals(other, selected)) continue;
            if (other is null || other.Executables is not { Count: > 0 and <= MaximumFiles } otherFiles ||
                !LexicalAbsolute(other.InstallDir, false) || otherFiles.Any(n => !LexicalAbsolute(n, true))) return false;
            string otherRoot = other.InstallDir!;
            if (string.Equals(root, otherRoot, StringComparison.OrdinalIgnoreCase) ||
                root.StartsWith(otherRoot + "\\", StringComparison.OrdinalIgnoreCase) ||
                otherRoot.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase) ||
                otherFiles.Any(n => names.Contains(n, StringComparer.OrdinalIgnoreCase))) return false;
        }
        files = names.ToArray();
        return true;
    }

    internal static bool LexicalAbsolute(string? path, bool exe)
    {
        if (path is not { Length: >= 4 and <= 260 } || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] != '\\' ||
            (exe && !path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))) return false;
        return path[3..].Split('\\').All(part => part.Length > 0 && !part.EndsWith('.') && !part.EndsWith(' ') &&
            !part.Any(c => char.IsControl(c) || c is '/' or ':' or '*' or '?' or '"' or '<' or '>' or '|') &&
            !Reserved(part.Split('.')[0].TrimEnd(' '))) && (!exe || path[(path.LastIndexOf('\\') + 1)..].Length > 4);
    }

    private static bool Reserved(string part)
    {
        string p = part.ToUpperInvariant();
        return p is "CON" or "NUL" or "AUX" or "PRN" or "CONIN$" or "CONOUT$" ||
            p.Length == 4 && (p.StartsWith("COM", StringComparison.Ordinal) || p.StartsWith("LPT", StringComparison.Ordinal)) &&
            (p[3] is >= '1' and <= '9' or '¹' or '²' or '³');
    }

    // Detached private in-call comparison only. No raw identity is exposed or persisted.
    private sealed record AdapterSnapshot(string Name, string? Luid, string? Pnp, string? Driver,
        GpuVendor Vendor, bool Integrated, long DedicatedMiB);
    private sealed record DisplaySnapshot(string Name, string? Adapter, bool? Internal);
    private sealed record InventorySnapshot(AdapterSnapshot[] Adapters, DisplaySnapshot[] Displays,
        bool? InternalOnIntegrated, bool? Ac, bool? Throttled, double? AcpiC, int Build, bool? PendingReboot,
        bool VirtualMachine, bool FormFactorUnverified)
    {
        internal bool SameAs(InventorySnapshot other) => Adapters.SequenceEqual(other.Adapters) &&
            Displays.SequenceEqual(other.Displays) && InternalOnIntegrated == other.InternalOnIntegrated &&
            Ac == other.Ac && Throttled == other.Throttled && AcpiC == other.AcpiC && Build == other.Build &&
            PendingReboot == other.PendingReboot && VirtualMachine == other.VirtualMachine &&
            FormFactorUnverified == other.FormFactorUnverified;
    }
    private static InventorySnapshot Inventory(SystemProfile p) => new(
        p.Gpus.Select(g => new AdapterSnapshot(g.Name, g.Luid, g.PnpDeviceId, g.DriverVersion, g.Vendor,
            g.IsIntegrated, g.DedicatedVramMb)).ToArray(),
        p.Displays.Select(d => new DisplaySnapshot(d.DeviceName, d.AdapterName, d.IsInternal)).ToArray(),
        p.Hybrid.InternalDisplayOnIntegrated, p.Power?.OnAcPower, p.Thermals?.ThrottleObserved,
        p.Thermals?.ReportedAcpiZoneC(), p.Os.Build, p.Os.PendingReboot, p.Device.IsVirtualMachine, p.Device.FormFactorUnverified);

    private static bool KnownPair(SystemProfile p)
    {
        if (p.Hybrid?.IsHybrid != true || p.Gpus is not { Count: 2 } gpus ||
            gpus.Any(g => !KnownAdapter(g)) || gpus.Count(g => g.IsIntegrated) != 1 ||
            gpus.Select(g => g.Luid).Distinct(StringComparer.OrdinalIgnoreCase).Count() != 2 ||
            gpus.Select(g => g.PnpDeviceId).Distinct(StringComparer.OrdinalIgnoreCase).Count() != 2 ||
            gpus.Select(g => g.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != 2 ||
            gpus.Single(g => !g.IsIntegrated).DedicatedVramMb is not (> 0 and <= 16_777_216) ||
            p.Displays is not { Count: > 0 and <= 16 } screens) return false;
        if (screens.Any(d => d is null || !gpus.Any(g => string.Equals(g.Name, d.AdapterName, StringComparison.OrdinalIgnoreCase))))
            return false;
        var integrated = gpus.Single(g => g.IsIntegrated);
        return screens.All(d => d.IsInternal != true || p.Hybrid.InternalDisplayOnIntegrated is bool expected &&
            expected == string.Equals(d.AdapterName, integrated.Name, StringComparison.OrdinalIgnoreCase));
    }

    private static bool KnownAdapter(GpuInfo? g)
    {
        if (g is null || g.IsSoftware || g.UsingBasicDriver || string.IsNullOrWhiteSpace(g.Name) || g.Name.Length > 256 ||
            g.Luid is not { Length: 16 } luid || !ulong.TryParse(luid, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out ulong value) ||
            value == 0 || g.PnpDeviceId is not { Length: > 17 and <= 512 } pnp ||
            g.DriverVersion is not { Length: > 0 and <= 80 } driver || !Version.TryParse(driver, out _) ||
            pnp.Any(char.IsControl)) return false;
        string vendor = g.Vendor switch { GpuVendor.Intel => "8086", GpuVendor.Nvidia => "10DE", GpuVendor.Amd => "1002", _ => "" };
        return vendor.Length == 4 && pnp.StartsWith("PCI\\VEN_" + vendor + "&DEV_", StringComparison.OrdinalIgnoreCase) &&
            pnp.Length > 21 && (pnp[21] is '&' or '\\') && ushort.TryParse(pnp.AsSpan(17, 4), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out ushort device) && device != 0;
    }
}
