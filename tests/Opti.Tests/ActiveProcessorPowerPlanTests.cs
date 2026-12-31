using Opti.Analysis.Collectors;
using Opti.Core.Profile;
using Opti.Native;

namespace Opti.Tests;

public sealed class ActiveProcessorPowerPlanTests
{
    private static readonly Guid Scheme = new("381b4222-f694-41f0-9685-ff5bb260df2e");
    private static readonly Guid Other = new("8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c");
    private static readonly Guid Subgroup = new("54533251-82be-4824-96c1-47b60b740d00");
    private static readonly Guid Max = new("bc5038f7-23e0-4960-96da-33abaf5935ec");
    private static readonly Guid Parking = new("0cc5b647-c1df-4637-891a-dec35c318583");

    [Fact]
    public void FixedSettingsReadBothSourcesForOneSchemeAndKeepExactPercentages()
    {
        var calls = new List<(Guid Scheme, Guid Sub, Guid Setting, bool Ac)>();
        var sequence = new Queue<Guid?>([Scheme, Scheme]);
        var result = ActiveProcessorPowerReader.Read(sequence.Dequeue, (scheme, sub, setting, ac) =>
        {
            calls.Add((scheme, sub, setting, ac));
            return (setting == Max, ac) switch { (true, true) => 100, (true, false) => 60, (false, true) => 10, _ => 0 };
        });
        Assert.Empty(sequence);
        Assert.Equal(new[] { (Scheme, Subgroup, Max, true), (Scheme, Subgroup, Max, false),
            (Scheme, Subgroup, Parking, true), (Scheme, Subgroup, Parking, false) }, calls);
        Assert.Equal(new ActiveProcessorPowerPlan(Scheme, 100, 60, 10, 0), result);
    }

    [Fact]
    public void NativeUnknownAndOutOfRangeAreIndependentAndNotZero()
    {
        var sequence = new Queue<Guid?>([Scheme, Scheme]);
        var indexes = new Queue<uint?>([null, 101, 0, uint.MaxValue]);
        var result = ActiveProcessorPowerReader.Read(sequence.Dequeue, (_, _, _, _) => indexes.Dequeue());
        Assert.Equal(new ActiveProcessorPowerPlan(Scheme, null, null, 0, null), result);
        Assert.Empty(indexes);
    }

    [Fact]
    public void UnknownOrEmptyInitialSchemeDoesNotReadAnySetting()
    {
        foreach (var first in new Guid?[] { null, Guid.Empty })
        {
            int reads = 0;
            var result = ActiveProcessorPowerReader.Read(() => { reads++; return first; },
                (_, _, _, _) => throw new InvalidOperationException("Setting read without scheme"));
            Assert.Equal(default(ActiveProcessorPowerPlan), result);
            Assert.Equal(1, reads);
        }
    }

    [Fact]
    public void FinalUnknownEmptyOrDifferentPlanDiscardsEntireSnapshotWithoutRetry()
    {
        foreach (var last in new Guid?[] { null, Guid.Empty, Other })
        {
            var sequence = new Queue<Guid?>([Scheme, last]);
            int reads = 0;
            var result = ActiveProcessorPowerReader.Read(sequence.Dequeue, (_, _, _, _) => { reads++; return 100; });
            Assert.Equal(default(ActiveProcessorPowerPlan), result);
            Assert.Equal(4, reads);
            Assert.Empty(sequence);
        }
    }

    // The following tests call the pure managed projection only, not the Windows collector.
#pragma warning disable CA1416
    [Fact]
    public void CollectorUsesNativeIdentityAndSettingsWithOnlyExactAdvisoryListName()
    {
        var profile = new SystemProfile();
        PowerCollector.ApplyActivePlan(profile.Power, new(Scheme, 100, 65, 50, 0),
            $"Power Scheme GUID: {Other}  (Other) *\nPower Scheme GUID: {Scheme.ToString().ToUpperInvariant()}  (Balanced)");
        Assert.Equal(Scheme.ToString(), profile.Power.ActiveSchemeGuid);
        Assert.Equal("Balanced", profile.Power.ActiveSchemeName);
        Assert.Equal(new[] { Other.ToString(), Scheme.ToString() }, profile.Power.AvailableSchemeGuids);
        Assert.Equal(100, profile.Power.AcMaxProcessorState);
        Assert.Equal(65, profile.Power.DcMaxProcessorState);
        Assert.Equal(50, profile.Power.AcCoreParkingMinCores);
        Assert.Equal(0, profile.Power.DcCoreParkingMinCores);
        PowerCollector.ApplyActivePlan(profile.Power, new(Scheme, null, 40, 0, null), null);
        Assert.Equal(Scheme.ToString(), profile.Power.ActiveSchemeGuid);
        Assert.Null(profile.Power.ActiveSchemeName);
        Assert.Empty(profile.Power.AvailableSchemeGuids);
        Assert.Null(profile.Power.AcMaxProcessorState);
        Assert.Equal(40, profile.Power.DcMaxProcessorState);
        Assert.Equal(0, profile.Power.AcCoreParkingMinCores);
        Assert.Null(profile.Power.DcCoreParkingMinCores);
    }

    [Fact]
    public void AdvisoryListCannotRestoreUnknownSchemeOrValuesAndDuplicateNameIsUnknown()
    {
        var power = new PowerInfo();
        PowerCollector.ApplyActivePlan(power, new(Scheme, 100, 40, 30, 0), $"{Scheme} (A)\n{Scheme} (B)");
        Assert.Null(power.ActiveSchemeName);
        Assert.Single(power.AvailableSchemeGuids);
        PowerCollector.ApplyActivePlan(power, default, $"{Scheme} (A) *\n{Other} (B)");
        Assert.Null(power.ActiveSchemeGuid);
        Assert.Null(power.ActiveSchemeName);
        Assert.Null(power.AcMaxProcessorState);
        Assert.Null(power.DcMaxProcessorState);
        Assert.Null(power.AcCoreParkingMinCores);
        Assert.Null(power.DcCoreParkingMinCores);
        Assert.Equal(2, power.AvailableSchemeGuids.Count);
    }
#pragma warning restore CA1416
}
