using Opti.Analysis;
using Opti.Analysis.Collectors;
using Opti.Core.Json;
using Opti.Core.Profile;
using Opti.Native;

namespace Opti.Tests;

public sealed class DiskReliabilityIdentityTests
{
    // Разделяем опрос и привязку, чтобы воспроизвести перекрывающиеся анализы без реальных дисков.
    private static Action<(string? Id, DiskInfo Disk)[]> Snapshot(string json, int code = 0)
    {
        int calls = 0;
        string? command = null;
        TimeSpan? budget = null;
#pragma warning disable CA1416 // Вызывается только перегрузка с фиктивным ProcessResult.
        var snapshot = DiskCollector.ReadReliability((script, timeout) =>
        {
            ++calls;
            command = script;
            budget = timeout;
            return new ProcessResult(code, json, "");
        });
        Assert.Equal(1, calls);
        Assert.Contains("Get-StorageReliabilityCounter", command);
        Assert.Equal(TimeSpan.FromSeconds(30), budget);
        return disks => DiskCollector.ApplyReliability(disks, snapshot);
#pragma warning restore CA1416
    }

    private static DiskInfo Disk(string letter = "C:") =>
        new() { Model = "Same SSD", MediaType = DiskMediaType.Nvme, DriveLetter = letter, HealthStatus = "Healthy" };

    private static void Unknown(DiskInfo disk)
    {
        Assert.Null(disk.WearPercent);
        Assert.Null(disk.TemperatureC);
        Assert.Null(disk.TemperatureMaxC);
    }

    [Fact]
    public void OverlappingSnapshots_DoNotMixTemperaturesOrWear()
    {
        var first = Snapshot("""{"Id":0,"Wear":0,"Temp":41,"TempMax":84}""");
        var second = Snapshot("""{"Id":"0","Wear":101,"Temp":76,"TempMax":72}""");
        var a = Disk();
        var b = Disk();
        first([("0", a)]);
        second([("0", b)]);
        Assert.Equal((0, 41, 84), (a.WearPercent, a.TemperatureC, a.TemperatureMaxC));
        Assert.Equal((101, 76, 72), (b.WearPercent, b.TemperatureC, b.TemperatureMaxC));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RepeatedCounterIdInEitherOrder_CannotMergeReadingsOrBlameAnotherDrive(bool reverse)
    {
        const string one = """{"Id":"0","Wear":100,"Temp":41,"TempMax":84}""";
        const string two = """{"Id":0,"Wear":null,"Temp":99,"TempMax":80}""";
        const string valid = """{"Id":"1","Wear":103,"Temp":88,"TempMax":85}""";
        var a = Disk();
        var b = Disk("D:");
        var data = reverse ? $"[{two},{valid},{one}]" : $"[{one},{valid},{two}]";
        Snapshot(data)([("1", b), ("0", a)]);

        Unknown(a);
        Assert.Equal((103, 88, 85), (b.WearPercent, b.TemperatureC, b.TemperatureMaxC));
        var findings = SystemAnalyzer.FromProfile(new SystemProfile { Disks = { a, b } }).Findings;
        foreach (var id in new[] { "DISK_WEAR_HIGH", "DISK_NVME_HOT" })
        {
            var row = Assert.Single(Assert.Single(findings, f => f.Id == id).Evidence);
            Assert.Contains("D:", row);
            Assert.DoesNotContain("C:", row);
        }
    }

    [Fact]
    public void RepeatedPhysicalId_HasNoReliableMatch_ButWindowsHealthRemainsIndependent()
    {
        var a = Disk();
        var b = Disk("E:");
        b.HealthStatus = "Warning";
        Snapshot("""{"Id":"3","Wear":95,"Temp":99,"TempMax":85}""")([("3", a), ("3", b)]);
        Unknown(a);
        Unknown(b);
        var findings = SystemAnalyzer.FromProfile(new SystemProfile { Disks = { a, b } }).Findings;
        Assert.DoesNotContain(findings, f => f.Id is "DISK_WEAR_HIGH" or "DISK_NVME_HOT");
        var status = Assert.Single(Assert.Single(findings, f => f.Id == "DISK_HEALTH").Evidence);
        Assert.Contains("E:", status);
        Assert.DoesNotContain("Wear", status);
    }

    [Fact]
    public void InvalidFields_AreIndependentOfOtherCountersAndLaterRows()
    {
        var a = Disk();
        var b = Disk("D:");
        var c = Disk("E:");
        Snapshot("""
            [{"Id":"private-A","Wear":3.5,"Temp":42,"TempMax":80},
             {"Id":"private-B","Wear":105,"Temp":9999999999,"TempMax":75},
             null, {"Id":"private-C","Wear":0,"Temp":40,"TempMax":80.5}]
            """)([("private-C", c), ("private-B", b), ("private-A", a)]);
        Assert.Null(a.WearPercent);
        Assert.Equal(42, a.TemperatureC);
        Assert.Equal(80, a.TemperatureMaxC);
        Assert.Equal(105, b.WearPercent);
        Assert.Null(b.TemperatureC);
        Assert.Equal(75, b.TemperatureMaxC);
        Assert.Equal(0, c.WearPercent);
        Assert.Equal(40, c.TemperatureC);
        Assert.Null(c.TemperatureMaxC);
        Assert.DoesNotContain("private-", OptiJson.Serialize(new SystemProfile { Disks = { a, b, c } }));
    }

    [Theory]
    [InlineData("""{"Id":0,"Wear":-1,"Temp":0,"TempMax":255}""", "0")]
    [InlineData("""{"Id":0,"Wear":256,"Temp":120,"TempMax":-1}""", "0")]
    [InlineData("""{"Id":null,"Wear":99}""", "")]
    [InlineData("""{"Id":"  ","Wear":100}""", "  ")]
    [InlineData("""{"Id":true,"Wear":90}""", "True")]
    [InlineData("""{"Id":"1","Id":"0","Wear":100}""", "0")]
    [InlineData("""{"Id":"0","Wear":"99","Temp":"82"}""", "0")]
    [InlineData("""{"Id":"01","Wear":100}""", "1")]
    public void UntrustedFieldsOrIdentity_AreNotEstimates(string data, string id)
    {
        var disk = Disk();
        Snapshot(data)([(id, disk)]);
        Unknown(disk);
    }

    [Theory]
    [InlineData(1, """{"Id":"4","Wear":97,"Temp":85,"TempMax":70}""")]
    [InlineData(0, "not-json")]
    [InlineData(0, "")]
    public void FailedSnapshot_DoesNotCarryOverAnEarlierReading(int exit, string data)
    {
        var disk = Disk();
        Snapshot("""{"Id":"4","Wear":98,"Temp":80,"TempMax":79}""")([("4", disk)]);
        Assert.Equal(98, disk.WearPercent);
        Snapshot(data, exit)([("4", disk)]);
        Unknown(disk);
    }
}
