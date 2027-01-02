using Opti.Analysis.Collectors;
using Opti.Core.Profile;
using Opti.Native;
using System.Text;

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

    [Fact]
    public void ExplicitAcMaximumReadsOneFixedIndexAndBracketsSchemeAndSource()
    {
        var ac = new Queue<bool?>([true, true]);
        var plans = new Queue<Guid?>([Scheme, Scheme]);
        int reads = 0;
        var result = ActiveProcessorPowerReader.ReadAcMaximum(ac.Dequeue, plans.Dequeue, (scheme, sub, setting, fromAc) =>
        {
            reads++;
            Assert.Equal((Scheme, Subgroup, Max, true), (scheme, sub, setting, fromAc));
            return 0; // A valid configured zero is not an unavailable reading.
        });
        Assert.Equal(new ActiveAcProcessorMaximum(Scheme, 0), result);
        Assert.Equal(1, reads);
        Assert.Empty(ac); Assert.Empty(plans);
    }

    [Theory]
    [InlineData("unknown-ac")]
    [InlineData("battery")]
    [InlineData("scheme-drift")]
    [InlineData("source-drift")]
    [InlineData("unknown-value")]
    [InlineData("out-of-range")]
    public void ExplicitAcMaximumRefusesUnknownDriftWithoutRetryOrFallback(string failure)
    {
        var firstAc = failure == "unknown-ac" ? (bool?)null : failure != "battery";
        var ac = new Queue<bool?>([firstAc, failure != "source-drift"]);
        var plans = new Queue<Guid?>([Scheme, failure == "scheme-drift" ? Other : Scheme]);
        int reads = 0;
        var result = ActiveProcessorPowerReader.ReadAcMaximum(ac.Dequeue, plans.Dequeue, (_, _, _, _) =>
        {
            reads++;
            return failure == "unknown-value" ? null : failure == "out-of-range" ? 101u : 100u;
        });
        Assert.Null(result);
        Assert.Equal(firstAc == true ? 1 : 0, reads);
    }

    // The following tests exercise the exact production combined reader with a portable
    // fixed ABI-shaped fixture. No Windows native call or power setting action is used.
    private static Func<uint, byte[], (uint Code, uint Bytes)> Enumerate(params Guid[] rows) =>
        (index, buffer) =>
        {
            Assert.Equal(16, buffer.Length);
            if (index >= rows.Length) return (259, 16);
            Assert.True(rows[index].TryWriteBytes(buffer));
            return (0, 16);
        };

    private static Func<Guid, byte[]?, (uint Code, uint Bytes)> Name(byte[] bytes) =>
        (scheme, buffer) =>
        {
            Assert.Equal(Scheme, scheme); // only the exact active scheme's name is read
            if (buffer is null) return (0, (uint)bytes.Length);
            Assert.Equal(bytes.Length, buffer.Length);
            bytes.CopyTo(buffer, 0);
            return (0, (uint)bytes.Length);
        };

    [Fact]
    public void CompleteNativeInventoryUsesOneActiveSchemeBracketAndPreservesUnicodeName()
    {
        var active = new Queue<Guid?>([Scheme, Scheme]);
        int settings = 0, enumerations = 0, names = 0;
        var enumerate = Enumerate(Other, Scheme);
        var name = Name(Encoding.Unicode.GetBytes("Схема (личная) ⚡\0"));
        var result = ActiveProcessorPowerReader.ReadWithInventory(active.Dequeue,
            (_, _, _, _) => { settings++; return 65; },
            (index, buffer) => { enumerations++; return enumerate(index, buffer); },
            (id, buffer) => { names++; return name(id, buffer); });

        Assert.Empty(active);
        Assert.Equal(4, settings);
        Assert.Equal(3, enumerations); // two exact GUIDs, explicit end
        Assert.Equal(2, names); // size probe + one bounded read
        Assert.Equal(new ActiveProcessorPowerPlan(Scheme,65,65,65,65), result.Plan);
        var list = Assert.IsType<PowerSchemeInventory>(result.Inventory);
        Assert.Equal(Scheme, list.ActiveScheme);
        Assert.Equal(new[] { Other, Scheme }, list.Schemes);
        Assert.Equal("Схема (личная) ⚡", list.ActiveName);
    }

    [Theory]
    [InlineData("duplicate")]
    [InlineData("empty-guid")]
    [InlineData("missing-active")]
    [InlineData("bad-length")]
    [InlineData("provider-failure")]
    [InlineData("no-terminal")]
    public void PartialOrAmbiguousInventoryCannotGrantSchemeChoice(string mode)
    {
        var active = new Queue<Guid?>([Scheme, Scheme]);
        int calls = 0;
        var result = ActiveProcessorPowerReader.ReadWithInventory(active.Dequeue, (_, _, _, _) => 60,
            (index, buffer) =>
            {
                calls++;
                if (mode == "duplicate") return Enumerate(Scheme, Scheme)(index,buffer);
                if (mode == "empty-guid") return Enumerate(Scheme, Guid.Empty)(index,buffer);
                if (mode == "missing-active") return Enumerate(Other)(index,buffer);
                if (index == 0) return Enumerate(Scheme)(index,buffer);
                if (mode == "bad-length") return (0, 15);
                if (mode == "provider-failure") return (5, 16);
                // Unique rows forever: no terminal result within the bound.
                Assert.True(new Guid((int)index, 0, 0, new byte[8]).TryWriteBytes(buffer));
                return (0,16);
            }, (_, _) => throw new InvalidOperationException("No name read without complete inventory."));
        Assert.Empty(active);
        Assert.Null(result.Inventory);
        Assert.Equal(new ActiveProcessorPowerPlan(Scheme,60,60,60,60),result.Plan);
        Assert.Equal(mode == "no-terminal" ? ActiveProcessorPowerReader.MaximumSchemes + 1 : 2, calls);
    }

    [Theory]
    [InlineData("oversized")]
    [InlineData("odd")]
    [InlineData("missing-terminator")]
    [InlineData("embedded-null")]
    [InlineData("invalid-surrogate")]
    [InlineData("changed-size")]
    [InlineData("name-unavailable")]
    public void NameMayBeUnavailableWithoutErasingCompleteInventory(string mode)
    {
        int calls = 0;
        var result = ActiveProcessorPowerReader.ReadWithInventory(() => Scheme, (_, _, _, _) => 90,
            Enumerate(Scheme, Other), (_, buffer) =>
            {
                calls++;
                return mode switch
                {
                    "oversized" => (0, ActiveProcessorPowerReader.MaximumFriendlyNameBytes + 2u),
                    "odd" => (0, 7),
                    "missing-terminator" => Name(Encoding.Unicode.GetBytes("AB"))(Scheme,buffer),
                    "embedded-null" => Name(Encoding.Unicode.GetBytes("A\0B\0"))(Scheme,buffer),
                    "invalid-surrogate" => Name([0x00,0xd8,0,0])(Scheme,buffer),
                    "changed-size" => buffer is null ? (0u, 4u) : (234u, 6u),
                    _ => (5,0),
                };
            });
        Assert.Equal(new ActiveProcessorPowerPlan(Scheme,90,90,90,90),result.Plan);
        Assert.Equal(new[] { Scheme, Other }, result.Inventory!.Schemes);
        Assert.Null(result.Inventory.ActiveName);
        Assert.Equal(mode is "oversized" or "odd" or "name-unavailable" ? 1 : 2, calls);
    }

    [Fact]
    public void ObservedActiveDriftInvalidatesTheEntireCombinedSnapshotWithoutRetry()
    {
        var active = new Queue<Guid?>([Scheme, Other]);
        int settings = 0;
        var result = ActiveProcessorPowerReader.ReadWithInventory(active.Dequeue,
            (_, _, _, _) => { settings++; return 100; }, Enumerate(Scheme, Other), Name(Encoding.Unicode.GetBytes("A\0")));
        Assert.Equal(default(ActivePowerInventorySnapshot), result);
        Assert.Equal(4, settings);
        Assert.Empty(active);
    }

    [Fact]
    public void UnavailableSchemeSkipsSettingsAndInventory()
    {
        foreach (Guid? id in new Guid?[] { null, Guid.Empty })
            Assert.Equal(default(ActivePowerInventorySnapshot), ActiveProcessorPowerReader.ReadWithInventory(
                () => id, (_,_,_,_) => throw new InvalidOperationException(), (_,_) => throw new InvalidOperationException(),
                (_,_) => throw new InvalidOperationException()));
    }

    // These are the production PowerCollector projection, not the Windows collector's platform call.
#pragma warning disable CA1416
    [Fact]
    public void CollectorProjectionUsesExactNativeIdentityAndSettingsWithOnlyQualifiedInventory()
    {
        var profile = new SystemProfile();
        var result = ActiveProcessorPowerReader.ReadWithInventory(() => Scheme,
            (_, _, setting, ac) => (setting == Max,ac) switch { (true,true) => 100, (true,false) => 65, (false,true) => 50, _ => 0 },
            Enumerate(Other, Scheme), Name(Encoding.Unicode.GetBytes("Balanced\0")));
        PowerCollector.ApplyActivePlan(profile.Power, result.Plan, result.Inventory);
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
    public void InventoryCannotRestoreUnknownSchemeOrCrossObservedPlan()
    {
        var inventory = new PowerSchemeInventory(Scheme, [Scheme, Other], "A");
        var power = new PowerInfo();
        PowerCollector.ApplyActivePlan(power, default, inventory);
        Assert.Null(power.ActiveSchemeGuid);
        Assert.Null(power.ActiveSchemeName);
        Assert.Null(power.AcMaxProcessorState);
        Assert.Empty(power.AvailableSchemeGuids);
        PowerCollector.ApplyActivePlan(power, new(Other,100,95,10,0), inventory);
        Assert.Equal(Other.ToString(),power.ActiveSchemeGuid);
        Assert.Equal(100,power.AcMaxProcessorState);
        Assert.Empty(power.AvailableSchemeGuids);
        Assert.Null(power.ActiveSchemeName);
    }
#pragma warning restore CA1416
}
