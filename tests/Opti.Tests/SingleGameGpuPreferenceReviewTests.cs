using Opti.Analysis;
using Opti.Analysis.Collectors;
using Opti.Core.Profile;
using Opti.Core.Strategy;
using Opti.Workflow.Monitoring;

namespace Opti.Tests;

public sealed class SingleGameGpuPreferenceReviewTests
{
    private const string Root = @"D:\PRIVATE-FIXTURE-GAME";
    private const string Exe = Root + @"\game.exe";
    private const string Sibling = Root + @"\bin\renderer.exe";
    private sealed class Clock(DateTimeOffset epoch) : TimeProvider
    {
        private long ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => ticks;
        public override DateTimeOffset GetUtcNow() => epoch.AddTicks(ticks);
        internal void Advance(TimeSpan by) => ticks += by.Ticks;
    }
    private sealed class Presence(Func<string, int, GpuPreferencePresence>? read = null) : IGpuPreferencePresenceSource
    {
        internal List<string> Calls { get; } = [];
        public GpuPreferencePresence ReadPresence(string executable)
        {
            Calls.Add(executable);
            return read?.Invoke(executable, Calls.Count) ?? GpuPreferencePresence.Missing;
        }
    }

    private sealed class Fixture
    {
        internal readonly Clock Clock = new(new(2030, 3, 5, 6, 0, 0, TimeSpan.Zero));
        internal readonly GameInfo Game = new()
        {
            Name = "PRIVATE-FIXTURE-GAME", InstallDir = Root, Launcher = GameLauncher.Steam, Executables = [Exe, Sibling],
        };
        internal readonly SystemProfile Profile;
        internal readonly AnalysisResult Analysis;
        internal Fixture()
        {
            Profile = new()
            {
                CollectedAt = Clock.GetUtcNow(), Os = new() { Build = 22621, PendingReboot = false },
                Power = new() { OnAcPower = true }, Device = new() { IsLaptop = true, HasBattery = true },
                Hybrid = new() { IsHybrid = true, InternalDisplayOnIntegrated = true },
                Gpus =
                [
                    new() { Name = "PRIVATE-FIXTURE-IGPU", Vendor = GpuVendor.Intel, IsIntegrated = true,
                        Luid = "0000000000000001", PnpDeviceId = @"PCI\VEN_8086&DEV_1234&SUBSYS_00000001\1", DriverVersion = "31.0.101.1234" },
                    new() { Name = "PRIVATE-FIXTURE-DGPU", Vendor = GpuVendor.Nvidia, DedicatedVramMb = 8192,
                        Luid = "0000000000000002", PnpDeviceId = @"PCI\VEN_10DE&DEV_5678&SUBSYS_00000002\2", DriverVersion = "32.0.15.1234" }
                ],
                Displays = [new() { AdapterName = "PRIVATE-FIXTURE-IGPU", IsInternal = true }],
                Games = [Game, new() { Name = "PRIVATE-FIXTURE-OTHER", InstallDir = @"D:\OTHER", Executables = [@"D:\OTHER\other.exe"] }],
            };
            Analysis = new()
            {
                Profile = Profile, Findings = [], Timings = new[] { "Windows", "Видеокарты и экраны",
                    "Графические настройки Windows", "Игры", "Питание" }
                    .Select(n => new CollectorTiming(n, TimeSpan.FromMilliseconds(20), null)).ToList(),
            };
        }
        internal SingleGameGpuReview Review(Presence? source, string executable = Exe, GameInfo? selected = null,
            UserGoal goal = UserGoal.MaxFps, CancellationToken token = default) =>
            SingleGameGpuPreferenceReview.Evaluate(Analysis, Profile, selected ?? Game, executable, goal, Clock, source, token);
    }

    [Fact]
    public void ExactSelectionReadsOnlyNamedSiblingPresenceAndReturnsManualReviewNotAuthority()
    {
        var f = new Fixture(); var source = new Presence();
        var result = f.Review(source);
        Assert.Equal(SingleGameGpuReviewState.SeparateGraphicsSettingsReview, result.State);
        Assert.Equal(2, result.CheckedFiles);
        Assert.Equal(new[] { Exe, Sibling, Exe, Sibling }, source.Calls);
        Assert.Equal("ms-settings:display-advancedgraphics", result.ManualSettingsPage);
        Assert.False(result.CanApplyAutomatically);
        Assert.False(result.CanAuthorizeMutation);
        Assert.False(result.HasTargetRenderEvidence);
        Assert.False(result.HasVerifiedAdapterPreferenceOrdering);
        Assert.False(result.EffectMeasured);
        Assert.DoesNotContain("PRIVATE-FIXTURE", System.Text.Json.JsonSerializer.Serialize(result));
        Assert.DoesNotContain("PRIVATE-FIXTURE", result.ToString());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(99)]
    public void AnyRecordedPreferencePreservesUserIntentWithoutLiveRead(int preference)
    {
        var f = new Fixture(); var source = new Presence();
        f.Game.ExeGpuPreferences[Sibling] = preference;
        Assert.Equal(SingleGameGpuReviewState.RecordedSettingPreserved, f.Review(source).State);
        Assert.Empty(source.Calls);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void AnyRawNamedValueEvenOnSiblingOrSecondPassPreservesEntireGame(int at)
    {
        var f = new Fixture();
        var source = new Presence((_, n) => n == at ? GpuPreferencePresence.Present : GpuPreferencePresence.Missing);
        var result = f.Review(source);
        Assert.Equal(SingleGameGpuReviewState.PresentSettingPreserved, result.State);
        Assert.Null(result.ManualSettingsPage);
        Assert.Equal(at, source.Calls.Count);
        Assert.False(result.CanAuthorizeMutation);
    }

    [Fact]
    public void MissingMetadataSourceTimeoutAndUnknownNeverMeanAbsent()
    {
        var f = new Fixture();
        Assert.Equal(SingleGameGpuReviewState.PresenceUnconfirmed, f.Review(null).State);
        var unknown = new Presence((_, _) => GpuPreferencePresence.Unavailable);
        Assert.Equal(SingleGameGpuReviewState.PresenceUnconfirmed, f.Review(unknown).State);
        Assert.Single(unknown.Calls);
        var overdue = new Presence((_, _) => { f.Clock.Advance(TimeSpan.FromSeconds(8)); return GpuPreferencePresence.Missing; });
        Assert.Equal(SingleGameGpuReviewState.PresenceUnconfirmed, f.Review(overdue).State);
        Assert.Single(overdue.Calls);
    }

    [Theory]
    [InlineData("foreign")]
    [InlineData("not-executable")]
    [InlineData("duplicate")]
    [InlineData("shared")]
    [InlineData("bad-root")]
    [InlineData("traversal")]
    [InlineData("reserved")]
    [InlineData("reserved-spaced-con")]
    [InlineData("reserved-spaced-nul")]
    [InlineData("other-invalid")]
    public void AmbiguousSelectionAndUnsafeLexicalNamesDoNotReadRegistry(string issue)
    {
        var f = new Fixture(); var source = new Presence();
        string exe = Exe; GameInfo game = f.Game;
        switch (issue)
        {
            case "foreign": game = new() { InstallDir = Root, Executables = [Exe] }; break;
            case "not-executable": exe = Root + @"\game.txt"; break;
            case "duplicate": f.Game.Executables.Add(Exe.ToUpperInvariant()); break;
            case "shared": f.Profile.Games[1].Executables.Add(Exe); break;
            case "bad-root": f.Game.InstallDir = Root + @"\.."; break;
            case "traversal": f.Game.Executables[1] = Root + @"\..\elsewhere.exe"; break;
            case "reserved": f.Game.Executables[1] = Root + @"\CON.exe"; break;
            case "reserved-spaced-con": f.Game.Executables[1] = Root + @"\CON .exe"; break;
            case "reserved-spaced-nul": f.Game.Executables[1] = Root + @"\NUL .exe"; break;
            case "other-invalid": f.Profile.Games[1].Executables[0] = "relative.exe"; break;
        }
        Assert.Equal(SingleGameGpuReviewState.SelectionAmbiguous, f.Review(source, exe, game).State);
        Assert.Empty(source.Calls);
    }

    [Theory]
    [InlineData("duplicate-luid")]
    [InlineData("vendor-mismatch")]
    [InlineData("driver-unknown")]
    [InlineData("basic")]
    [InlineData("display")]
    [InlineData("unknown-hybrid")]
    public void HybridPairRequiresDistinctIdentitiesAndConsistentReportedInventory(string issue)
    {
        var f = new Fixture(); var source = new Presence();
        var g = f.Profile.Gpus[1];
        switch (issue)
        {
            case "duplicate-luid": g.Luid = f.Profile.Gpus[0].Luid; break;
            case "vendor-mismatch": g.Vendor = GpuVendor.Amd; break;
            case "driver-unknown": g.DriverVersion = null; break;
            case "basic": g.UsingBasicDriver = true; break;
            case "display": f.Profile.Displays[0].AdapterName = "unknown"; break;
            case "unknown-hybrid": f.Profile.Hybrid.IsHybrid = false; break;
        }
        Assert.Equal(SingleGameGpuReviewState.HybridInventoryUnverified, f.Review(source).State);
        Assert.Empty(source.Calls);
    }

    [Fact]
    public void StaleContextPowerChoiceOrChangedSelectionRefuse()
    {
        var f = new Fixture(); var source = new Presence();
        Assert.Equal(SingleGameGpuReviewState.ComfortOrPowerChoice, f.Review(source, goal: UserGoal.QuietCool).State);
        f.Profile.Power.OnAcPower = false;
        Assert.Equal(SingleGameGpuReviewState.ComfortOrPowerChoice, f.Review(source).State);
        f.Profile.Power.OnAcPower = true;
        Assert.Empty(source.Calls);
        var changed = new Presence((_, n) => { if (n == 4) f.Game.Executables.Remove(Sibling); return GpuPreferencePresence.Missing; });
        Assert.Equal(SingleGameGpuReviewState.PresenceUnconfirmed, f.Review(changed).State);
        f.Clock.Advance(TimeSpan.FromMinutes(3));
        Assert.Equal(SingleGameGpuReviewState.CurrentContextUnverified, f.Review(source).State);
    }

    [Fact]
    public void ValidButChangedAdapterIdentityCannotReuseTheOriginalReview()
    {
        var f = new Fixture();
        var changed = new Presence((_, n) =>
        {
            if (n == 4) f.Profile.Gpus[1].Luid = "0000000000000003";
            return GpuPreferencePresence.Missing;
        });
        Assert.Equal(SingleGameGpuReviewState.PresenceUnconfirmed, f.Review(changed).State);
    }

    [Theory]
    [InlineData(0, 2)]
    [InlineData(2, 1)]
    [InlineData(5, 0)]
    [InlineData(234, 0)]
    [InlineData(1018, 0)]
    public void NativeStatusMappingRequiresExplicitNotFound(int status, int expected)
    {
        Assert.Equal((GpuPreferencePresence)expected, GpuPreferencePresenceStatus.FromQueryStatus(status));
        Assert.Equal(status == 2 ? GpuPreferencePresence.Missing : GpuPreferencePresence.Unavailable,
            GpuPreferencePresenceStatus.FromOpenFailure(status));
    }
}
