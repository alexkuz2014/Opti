using Opti.Analysis.Detectors;
using Opti.Core.Findings;
using Opti.Core.Games;
using Opti.Core.Profile;
using Opti.Workflow.Monitoring;

namespace Opti.Tests;

public sealed class HookBrainEvidenceTests
{
    [Fact]
    public void ActualCatalogReportsHelperNamesNotLoadedDllsAndNeverOffersGlobalChange()
    {
        var detector = DetectorCatalog.All().Single(d => d.Id == "OVERLAY_HEAVY");
        Finding[] Run(params string[] labels)
        {
            var profile = new SystemProfile();
            profile.Background.RunningOverlays = labels.ToList();
            return detector.Detect(new DetectionContext { Profile = profile }).ToArray();
        }
        Assert.Empty(Run());
        Assert.Empty(Run("Steam (оверлей)"));
        Assert.Empty(Run("Steam (оверлей)", "steam (оверлей)"));
        Assert.Empty(Run("Steam (оверлей)", "discord arbitrary"));
        Assert.Empty(Run("Steam (оверлей)", @"C:\private\discord.exe"));
        var finding = Assert.Single(Run("Steam (оверлей)", "Discord (оверлей, если включён)", "unknown"));
        Assert.Equal(Severity.Advice, finding.Severity);
        Assert.Empty(finding.FixIds);
        Assert.Equal(2, finding.Evidence.Count);
        Assert.All(finding.Evidence, e => Assert.StartsWith("Совпадение имени процесса", e));
        Assert.Contains("не подтверждают", finding.Explanation);
        Assert.Contains("загрузку DLL", finding.Explanation);
        Assert.Contains("влияние на FPS", finding.Explanation);
        Assert.Equal(2, finding.Links.Count);
        Assert.Contains("https://help.steampowered.com/en/faqs/view/3978-072C-18DF-FBF9", finding.Links);
        Assert.Contains("https://support.discord.com/hc/en-us/articles/217659737-Game-Overlay-101", finding.Links);
        Assert.Equal(3, finding.ManualSteps.Count);
        Assert.All(finding.ManualSteps.Take(2), s => Assert.Contains("именно в этой игре", s));
        Assert.Empty(Assert.Single(Run("MSI Afterburner (через RTSS)", "RivaTuner Statistics Server")).ManualSteps);
        Assert.Empty(Run(Enumerable.Repeat("Steam (оверлей)", 513).ToArray()));
    }

    [Fact]
    public void ActualGta5TipsTreatHelperNamesAsOptionalPerGameCheckWithoutEchoingImportedText()
    {
        const string prefix = "Совпадения по именам фоновых процессов";
        var profile = new SystemProfile();
        GameTip[] Run(params string[] labels)
        {
            profile.Background.RunningOverlays = labels.ToList();
            return GameProfiles.Gta5Tips(profile).ToArray();
        }
        var original = Run();
        Assert.DoesNotContain(original, t => t.Text.StartsWith(prefix));
        Assert.Equal(original, Run(@"C:\private\discord.exe", "unknown", "Steam arbitrary"));
        var duplicate = Run("Steam (оверлей)", "steam (оверлей)");
        var one = Assert.Single(duplicate, t => t.Text.StartsWith(prefix));
        Assert.Equal(TipImpact.Check, one.Impact);
        Assert.Contains("оверлея: 1.", one.Text);
        Assert.Equal(original, duplicate.Where(t => t != one).ToArray());
        var imported = Run("Steam (оверлей)", "Discord (оверлей, если включён)", @"C:\private\Discord.exe");
        var two = Assert.Single(imported, t => t.Text.StartsWith(prefix));
        Assert.Contains("оверлея: 2.", two.Text);
        Assert.Contains("не подтверждает", two.Text);
        Assert.Contains("загрузку DLL в игру", two.Text);
        Assert.Contains("влияние на FPS", two.Text);
        Assert.Contains("именно в этой игре", two.Text);
        Assert.Contains("Нужные функции записи, голосовой связи и мониторинга оставьте включёнными.", two.Text);
        Assert.DoesNotContain("private", two.Text);
        Assert.DoesNotContain("Discord.exe", two.Text);
        Assert.DoesNotContain("Выключите", two.Text);
        Assert.Equal(original, imported.Where(t => t != two).ToArray());
        Assert.Equal(original, Run(Enumerable.Repeat("Steam (оверлей)", 513).ToArray()));
        profile.Background.RunningOverlays = null!;
        Assert.Equal(original, GameProfiles.Gta5Tips(profile).ToArray());
    }

    [Fact]
    public void HeldEvidenceSeparatesHelperCandidateVerifiedAndUnknown()
    {
        var lease = new object();
        var target = new HeldTarget(lease, 100, true, true);
        var snapshot = new ModuleSnapshot(target, target, ModuleCoverage.Complete, 0, 100, 1000, []);
        OverlayObservation E(ModuleSnapshot? a, bool helper = true) => HookEvidence.Evaluate(helper, OverlayVendor.Steam, a);
        Assert.Equal(ModuleCoverage.Unavailable, E(null).Coverage);
        Assert.True(E(null).HelperNameObserved);
        Assert.Equal(ModuleCoverage.Complete, E(snapshot).Coverage);
        Assert.False(E(snapshot).VerifiedModuleObserved);
        Assert.Equal(ModuleCoverage.Partial, E(snapshot with { Coverage = ModuleCoverage.Partial }).Coverage);
        var candidate = snapshot with { Modules = [new(OverlayVendor.Steam, ModuleIdentity.KnownBasenameCandidate)] };
        Assert.True(E(candidate).BasenameCandidateObserved);
        Assert.False(E(candidate).VerifiedModuleObserved);
        var verified = snapshot with { Modules = [new(OverlayVendor.Steam, ModuleIdentity.VerifiedVendorModule)] };
        Assert.True(E(verified, false).VerifiedModuleObserved);
        Assert.False(E(verified, false).HelperNameObserved);
        Assert.True(E(verified with { Coverage = ModuleCoverage.Partial }).VerifiedModuleObserved);
        Assert.False(E(verified).InvocationProven);
        Assert.False(E(verified).FrametimeImpactProven);
        Assert.Equal(ModuleCoverage.Unavailable, E(verified with { After = target with { Lease = new object() } }).Coverage);
        Assert.Equal(ModuleCoverage.Unavailable, E(verified with { After = target with { CreationTime = 101 } }).Coverage);
        Assert.Equal(ModuleCoverage.Unavailable, E(verified with { After = target with { Live = false } }).Coverage);
        Assert.Equal(ModuleCoverage.Unavailable, E(verified with { After = target with { SameHeldHandle = false } }).Coverage);
        Assert.Equal(ModuleCoverage.Unavailable, E(verified with { Ended = 1001 }).Coverage);
        Assert.Equal(ModuleCoverage.Unavailable, E(verified with { Modules = new ModuleFact[2049] }).Coverage);
        Assert.False(E(verified with { Modules = [new(OverlayVendor.Discord, ModuleIdentity.VerifiedVendorModule)] }).VerifiedModuleObserved);
        Assert.False(E(verified with { Modules = [new(OverlayVendor.Steam, ModuleIdentity.Unknown)] }).VerifiedModuleObserved);
    }

    [Fact]
    public void NativeQualificationHardOffAndPortableFixtureRejectsIncompleteIdentityAndTiming()
    {
        Assert.False(OwnModuleInventoryWitness.NativeQualificationEnabled);
        var disabled = OwnModuleInventoryWitness.ReadOwnFixture(CancellationToken.None);
        Assert.Equal(OwnModuleCoverage.Unavailable, disabled.Coverage);
        Assert.False(disabled.NativeAttempted);
        Assert.False(disabled.Kernel32BasenameObserved);
        Assert.Equal(0, disabled.ObservedCount);
        var lease = new object();
        var held = new OwnModuleIdentity(lease, 100, true);
        (bool, uint, nint[]) Good() => (true, 16, [1, 2]);
        OwnModuleReceipt Run(Func<(bool, uint, nint[])>? list = null, Func<OwnModuleIdentity>? identity = null,
            Func<nint, OwnModuleName>? name = null, Func<long>? clock = null, int width = 8, CancellationToken token = default)
        {
            long t = 0;
            return OwnModuleInventoryWitness.ObserveFixture(identity ?? (() => held), list ?? Good,
                name ?? (h => h == 1 ? OwnModuleName.Kernel32Fixture : OwnModuleName.Other),
                clock ?? (() => ++t), 1000, width, token);
        }
        var stable = Run();
        Assert.Equal(OwnModuleCoverage.StableObserved, stable.Coverage);
        Assert.True(stable.Kernel32BasenameObserved);
        Assert.Equal(2, stable.ObservedCount);
        Assert.False(stable.NativeAttempted);
        Assert.False(stable.VendorVerified);
        Assert.False(stable.InvocationProven);
        Assert.False(stable.FrametimeImpactProven);
        // Changes in array ordering alone do not invalidate the observed set.
        int reads = 0;
        Assert.Equal(OwnModuleCoverage.StableObserved, Run(() => ++reads == 1 ? Good() : (true, 16, [2, 1])).Coverage);
        Assert.Equal(OwnModuleCoverage.Unavailable, Run(() => (false, 0, [])).Coverage);
        Assert.Equal(OwnModuleCoverage.Partial, Run(() => (true, 0, [])).Coverage);
        Assert.Equal(OwnModuleCoverage.Partial, Run(() => (true, 15, [1, 2])).Coverage);
        Assert.Equal(OwnModuleCoverage.Partial, Run(() => (true, 24, [1, 2])).Coverage);
        Assert.Equal(OwnModuleCoverage.Partial, Run(() => (true, 16, [1, 1])).Coverage);
        Assert.Equal(OwnModuleCoverage.Partial, Run(() => (true, 16, [1, 0])).Coverage);
        Assert.Equal(OwnModuleCoverage.Partial, Run(() => (true, 4104, new nint[513])).Coverage);
        reads = 0;
        var changed = Run(() => ++reads == 1 ? Good() : (true, 16, [1, 3]));
        Assert.Equal(OwnModuleCoverage.Partial, changed.Coverage);
        Assert.False(changed.Kernel32BasenameObserved);
        Assert.Equal(0, changed.ObservedCount);
        int names = 0;
        Assert.Equal(OwnModuleCoverage.Partial, Run(name: _ => ++names <= 2 ? OwnModuleName.Kernel32Fixture : OwnModuleName.Other).Coverage);
        Assert.Equal(OwnModuleCoverage.Partial, Run(name: _ => OwnModuleName.Unknown).Coverage);
        Assert.Equal(OwnModuleCoverage.Partial, Run(name: _ => (OwnModuleName)99).Coverage);
        int identities = 0;
        Assert.Equal(OwnModuleCoverage.Unavailable, Run(identity: () => ++identities == 1 ? held : held with { Lease = new() }).Coverage);
        identities = 0;
        Assert.Equal(OwnModuleCoverage.Unavailable, Run(identity: () => ++identities == 1 ? held : held with { CreationTime = 101 }).Coverage);
        Assert.Equal(OwnModuleCoverage.Unavailable, Run(identity: () => held with { SameLiveOwnHandle = false }).Coverage);
        Assert.Equal(OwnModuleCoverage.Unavailable, Run(width: 4).Coverage);
        long time = 0;
        Assert.Equal(OwnModuleCoverage.Unavailable, Run(clock: () => time += 500).Coverage);
        time = 10;
        Assert.Equal(OwnModuleCoverage.Unavailable, Run(clock: () => --time).Coverage);
        Assert.Equal(OwnModuleCoverage.Unavailable, Run(list: () => throw new InvalidOperationException()).Coverage);
        using var cts = new CancellationTokenSource();
        int calls = 0;
        var cancelled = Run(() => { calls++; cts.Cancel(); return Good(); }, token: cts.Token);
        Assert.Equal(OwnModuleCoverage.Unavailable, cancelled.Coverage);
        Assert.Equal(1, calls);
        Assert.False(cancelled.NativeAttempted);
        calls = 0;
        Assert.Equal(OwnModuleCoverage.Unavailable, Run(() => { calls++; return Good(); }, token: cts.Token).Coverage);
        Assert.Equal(0, calls);
    }
}
