using Opti.Core.Profile;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class StartupCommandSelectionTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void MissingFreshSelectionCannotReusePriorSession(string? fresh)
    {
        var session = new TuneSession();
        session.FixOptions["STARTUP_DISABLE"] = new() { ["items"] = "One" };
        var error = Assert.Throws<ArgumentException>(() => StartupCommandSelection.FromRequest([Item("One")], fresh));
        Assert.Contains("укажите пункты заново", error.Message);
        Assert.Equal("One", session.FixOptions["STARTUP_DISABLE"]["items"]);
    }

    [Fact]
    public void CanonicalDisplayNamesFollowFreshSelectionNotSnapshotOrder()
    {
        var names = StartupCommandSelection.FromRequest([Item("One"), Item("Two"), Item("Three")], "  tWo\nONE  ");
        Assert.Equal(["Two", "One"], names);
    }

    [Theory]
    [InlineData("One\nmissing")]
    [InlineData("One\none")]
    [InlineData("One\nDisabled")]
    [InlineData("One\nMachine")]
    [InlineData("One\nDuplicate")]
    [InlineData("One\nOtherKeyName")]
    [InlineData("One\nBad\u001bName")]
    public void InvalidMixedSelectionNeverReturnsAPartialPlan(string input)
    {
        StartupItem[] rows =
        [
            Item("One"), Item("Disabled", enabled: false), Item("Machine", root: "HKLM"),
            Item("Duplicate", suffix: "A"), Item("duplicate", suffix: "B"),
            Item("OtherKeyName", target: "Alias"), Item("NotTheSameName", target: "Alias"), Item("Bad\u001bName"),
        ];
        var error = Assert.Throws<ArgumentException>(() => StartupCommandSelection.FromRequest(rows, input));
        Assert.DoesNotContain(input, error.Message);
        Assert.Contains("ничего не применено", error.Message);
    }

    private static StartupItem Item(string name, bool enabled = true, string root = "HKCU",
        string? target = null, string suffix = "") => new()
    {
        Name = name, Enabled = enabled, Command = "fixture.exe",
        ApprovedKey = $@"{root}\Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run|{target ?? name}{suffix}",
    };
}
