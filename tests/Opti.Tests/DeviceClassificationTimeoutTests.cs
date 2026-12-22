using Opti.Analysis;
using Opti.Analysis.Collectors;
using Opti.Analysis.Detectors;
using Opti.Core.Fixes;
using Opti.Core.Json;
using Opti.Core.Profile;
using Opti.Core.Strategy;
using Opti.Fixes.Backends;
using Opti.Fixes.Catalog;
using Opti.Fixes.Journal;
using Opti.Fixes.Services;
using Opti.Native;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class DeviceClassificationTimeoutTests
{
    private sealed class FakeCollector(string name, Action<SystemProfile> collect) : ICollector
    {
        public string Name => name;
        public void Collect(SystemProfile p) => collect(p);
    }

    private static readonly ICollector Power = new FakeCollector("AC", p =>
    {
        p.Os.Build = 22631;
        p.Power = new PowerInfo
        {
            OnAcPower = true, ActiveSchemeGuid = PowerSchemes.Balanced,
            AvailableSchemeGuids = [PowerSchemes.Balanced, PowerSchemes.HighPerformance],
            AcMaxProcessorState = 70, AcCoreParkingMinCores = 10,
        };
    });

#pragma warning disable CA1416 // Только подставные функции: без WMI, WinAPI и настроек Windows.
    private static readonly DeviceCollector.FormFactor Desktop = new(1, [3], false, false, true, true);

    private static AnalysisResult Read(Func<DeviceCollector.FormFactor> read, bool biosFailure = false)
    {
        bool markedBeforeRead = false;
        var result = SystemAnalyzer.Collect([new FakeCollector("device", p =>
        {
            DeviceCollector.Classify(p, () =>
            {
                markedBeforeRead = p.Device.FormFactorUnverified;
                return read();
            });
            if (biosFailure) throw new TimeoutException("BIOS");
        }), Power]);
        Assert.True(markedBeforeRead);
        return result;
    }

    private static AnalysisResult Interrupted() => Read(() => throw new TimeoutException("fixture"));

    [Theory]
    [InlineData(true, 128, false, true)]
    [InlineData(false, 128, false, false)]
    [InlineData(true, 255, false, false)]
    [InlineData(true, 129, false, false)]
    [InlineData(true, 0, true, false)]
    [InlineData(true, 1, true, false)]
    public void BatteryFlagUsesOneReadAndOnlyExplicitSuccessConfirmsAbsence(bool ok, int flag, bool battery, bool absent)
    {
        int reads = 0;
        var status = PowerNative.ReadStatus(() =>
        {
            reads++;
            return (ok, 1, (byte)flag, battery ? (byte)70 : (byte)255);
        }, out bool confirmed);
        Assert.Equal(1, reads);
        Assert.Equal(absent, confirmed);
        Assert.Equal(battery, status.HasBattery);
        Assert.Equal(ok ? true : (bool?)null, status.OnAc);
        Assert.Equal(battery ? 70 : (int?)null, status.Percent);
        var result = Read(() => Desktop with { HasBattery = status.HasBattery, NoBatteryConfirmed = confirmed });
        Assert.Equal(absent, Selected(result));
    }

    [Fact]
    public void MissingOrConflictingDesktopSignalsCannotAuthorizeTheSwitch()
    {
        foreach (var data in new[]
        {
            Desktop with { SystemType = null }, Desktop with { SystemType = 0 }, Desktop with { SystemType = 255 },
            Desktop with { Chassis = null }, Desktop with { Chassis = [] }, Desktop with { Chassis = [2] },
            Desktop with { Chassis = [ushort.MaxValue] }, Desktop with { Chassis = [3, 7] },
            Desktop with { Lid = true }, Desktop with { Lid = null }, Desktop with { Unique = false },
            Desktop with { NoBatteryConfirmed = false },
        })
        {
            var result = Read(() => data);
            Assert.True(result.Profile.Device.FormFactorUnverified);
            Assert.False(Selected(result));
            Assert.False(PowerSchemePerfFix.CanCreateUltimate(result.Profile));
        }
    }

    [Fact]
    public void LaterBiosFailureDoesNotInvalidateClassificationAndPortableEvidenceNeverEnablesDesktop()
    {
        var desktop = Read(() => Desktop, biosFailure: true);
        Assert.Contains("BIOS", Assert.Single(desktop.Profile.CollectorErrors));
        Assert.False(desktop.Profile.Device.FormFactorUnverified);
        Assert.True(Selected(desktop));

        foreach (var data in new[] { Desktop with { Chassis = [10] }, Desktop with { SystemType = 2 },
            Desktop with { HasBattery = true }, Desktop with { HasBattery = true, Lid = true, NoBatteryConfirmed = false } })
        {
            var result = Read(() => data, biosFailure: true);
            Assert.False(result.Profile.Device.FormFactorUnverified);
            Assert.True(result.Profile.Device.IsLaptop || result.Profile.Device.HasBattery);
            Assert.False(Selected(result));
        }
    }
#pragma warning restore CA1416

    private static bool Selected(AnalysisResult result) =>
        new StrategyEngine(FixCatalog.All()).Build(result.Profile, result.Findings, UserGoal.MaxFps)
            .Fixes.Any(f => f.Fix.Id == FixIds.PowerSchemePerf && AutoFixPolicy.IsUnattended(f));

    [Fact]
    public void DeviceTimeoutFollowedByValidAcCannotOfferOrSelectDesktopActions()
    {
        var result = Interrupted();
        Assert.Single(result.Profile.CollectorErrors);
        Assert.Equal(2, result.Timings.Count);
        Assert.False(Selected(result));
        var finding = Assert.Single(result.Findings, f => f.Id == "POWER_BATTERY_PLAN");
        Assert.Equal(FixIds.PowerAcTuning, Assert.Single(finding.FixIds));
        Assert.Contains("70 %", Assert.Single(finding.Evidence));

        result.Profile.Power.AcMaxProcessorState = 100;
        Assert.DoesNotContain(SystemAnalyzer.FromProfile(result.Profile).Findings, f => f.Id == "POWER_BATTERY_PLAN");
    }

    [Fact]
    public void SavedIncompleteFormFactorCannotAuthorizeAQueuedOrDirectSwitch()
    {
        var p = Interrupted().Profile;
        var session = new TuneSession { Profile = p, Findings = SystemAnalyzer.Collect([Power]).Findings };
        var restored = OptiJson.Deserialize<TuneSession>(OptiJson.Serialize(session));
        p = Assert.IsType<SystemProfile>(restored.Profile);
        Assert.True(p.Device.FormFactorUnverified);
        var fix = new PowerSchemePerfFix();
        Assert.False(fix.IsApplicable(p));
        Assert.False(PowerSchemePerfFix.CanCreateUltimate(p));
        Assert.False(Selected(new AnalysisResult { Profile = p, Findings = restored.Findings }));
        var backends = ProfileSeeder.CreateEmulation(p, out var map);
        var journal = new InMemoryChangeJournal();
        var report = new ApplyService(backends, journal, null).Apply(p, [fix], UserGoal.MaxFps);
        Assert.Equal(FixOutcome.Failed, Assert.Single(report.Results).Outcome);
        Assert.Empty(map[ChangeType.PowerSetting].Writes);
        Assert.Empty(journal.GetAll());
    }

    [Fact]
    public void AcOnlyTuningKeepsExistingScopeWithoutWritingDesktopCoreParking()
    {
        var p = Interrupted().Profile;
        var backends = ProfileSeeder.CreateEmulation(p, out var map);
        var journal = new InMemoryChangeJournal();
        var report = new ApplyService(backends, journal, null).Apply(p, [new PowerAcTuningFix()], UserGoal.MaxFps);
        Assert.Equal(FixOutcome.Applied, Assert.Single(report.Results).Outcome);
        var power = map[ChangeType.PowerSetting];
        Assert.Equal(Targets.PowerAc(PowerSchemes.Balanced, PowerGuids.SubProcessor, PowerGuids.ProcThrottleMax),
            Assert.Single(power.Writes).Target);
        Assert.Equal(StateValue.Str("10"), power.Read(Targets.PowerAc(PowerSchemes.Balanced, PowerGuids.SubProcessor, PowerGuids.CpMinCores)));
        Assert.Single(journal.GetAll());
    }

    [Fact]
    public void NoMarkerPreservesArchivedProfilesAndUnrelatedErrorsDoNotBlockDesktop()
    {
        var original = SystemAnalyzer.Collect([new FakeCollector("other", _ => throw new TimeoutException()), Power]);
        string saved = OptiJson.Serialize(original.Profile);
        Assert.DoesNotContain("formFactorUnverified", saved);
        Assert.True(Selected(SystemAnalyzer.FromProfile(OptiJson.Deserialize<SystemProfile>(saved))));
        var laptop = TestProfiles.Load("laptop-optimus");
        Assert.False(Selected(SystemAnalyzer.FromProfile(laptop)));
    }
}
