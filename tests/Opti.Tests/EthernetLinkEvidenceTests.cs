using Opti.Analysis;
using Opti.Core.Findings;
using Opti.Core.Profile;

namespace Opti.Tests;

public sealed class EthernetLinkEvidenceTests
{
    private static NetAdapterInfo Row(string name = "Private-LAN", long? speed = 100,
        NetAdapterKind kind = NetAdapterKind.Ethernet, bool up = true) => new()
    {
        Name = name, IsUp = up, Kind = kind, LinkSpeedMbps = speed,
        Description = "Private-Gigabit", InterfaceGuid = "Private-ID",
    };

    private static Finding? Review(params NetAdapterInfo[] adapters)
    {
        var p = new SystemProfile { Network = adapters.ToList() };
        var f = SystemAnalyzer.FromProfile(p).Findings.SingleOrDefault(row => row.Id == "NET_LINK_SLOW");
        Assert.DoesNotContain(p.CollectorErrors, error => error.Contains("NET_LINK_SLOW"));
        if (f is null) return null;
        Assert.Equal(Severity.Advice, f.Severity);
        Assert.False(f.IsHardwareLimitation);
        Assert.Empty(f.FixIds);
        Assert.Empty(f.ManualSteps);
        Assert.Empty(f.Links);
        Assert.Contains("не замер скорости интернета", f.Explanation);
        Assert.Contains("не показывает, через какой адаптер", f.Explanation);
        string text = string.Join(" ", f.Evidence.Append(f.Title).Append(f.Explanation));
        foreach (string term in new[] { "Private-", "Гбит/с", "кабель", "неисправ", "понижен", "потери", "пинг" })
            Assert.DoesNotContain(term, text, StringComparison.OrdinalIgnoreCase);
        return f;
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Private-Fast Ethernet")]
    [InlineData("Private-10GbE")]
    [InlineData("Private-I219")]
    public void ReportedReceiveSpeed_DoesNotDependOnMarketingOrAdapterNames(string? description)
    {
        var adapter = Row();
        adapter.Description = description;
        var f = Assert.IsType<Finding>(Review(adapter));
        Assert.Contains("приём (ReceiveLinkSpeed): 100 Мбит/с", Assert.Single(f.Evidence));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0L)]
    [InlineData(-1L)]
    [InlineData(101L)]
    [InlineData(1000L)]
    [InlineData(long.MaxValue)]
    public void MissingInvalidOrAboveThresholdRates_AreNotCandidates(long? speed) =>
        Assert.Null(Review(Row(speed: speed)));

    [Theory]
    [InlineData(NetAdapterKind.Unknown, true)]
    [InlineData(NetAdapterKind.WiFi, true)]
    [InlineData(NetAdapterKind.Other, true)]
    [InlineData(NetAdapterKind.Ethernet, false)]
    public void OnlyActiveEthernetRowsAreEvidence(NetAdapterKind kind, bool up) =>
        Assert.Null(Review(Row(kind: kind, up: up)));

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("Private-\nLAN")]
    public void InvalidIdentity_IsNotReplacedWithProductGuess(string name) => Assert.Null(Review(Row(name)));

    [Theory]
    [InlineData(NetAdapterKind.Ethernet)]
    [InlineData(NetAdapterKind.WiFi)]
    public void DuplicateActiveNames_AreAmbiguousBeforeRateAndMediaFilters(NetAdapterKind second)
    {
        var duplicate = Row(" PRIVATE-lan ", 1000, second);
        Assert.Null(Review(Row(), duplicate));
        var f = Assert.IsType<Finding>(Review(Row(), duplicate, Row("Private-USB", 10)));
        Assert.Contains("№3", Assert.Single(f.Evidence));
    }

    [Fact]
    public void MixedAdapters_ReportSeparateSnapshotRowsWithoutSelectingARoute()
    {
        var f = Assert.IsType<Finding>(Review(Row("Private-WiFi", 10, NetAdapterKind.WiFi), Row(),
            Row("Private-USB", 10), Row("Private-LAN", 1000, up: false)));
        Assert.Equal(2, f.Evidence.Count);
        Assert.Contains(f.Evidence, e => e.Contains("№2") && e.Contains("100 Мбит/с"));
        Assert.Contains(f.Evidence, e => e.Contains("№3") && e.Contains("10 Мбит/с"));
    }
}
