using Opti.Analysis.Collectors;
using Opti.Analysis.Detectors;
using Opti.Core.Profile;

namespace Opti.Tests;

public sealed class ObsCurrentProfileTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("opti-fake-obs-");
    public void Dispose() => _root.Delete(recursive: true);

    private void Write(string name, string text) => File.WriteAllText(Path.Combine(_root.FullName, name), text);

    private string Profile(string directory)
    {
        var dir = Directory.CreateDirectory(Path.Combine(_root.FullName, "basic", "profiles", directory));
        var path = Path.Combine(dir.FullName, "basic.ini");
        File.WriteAllText(path, "[SimpleOutput]\nRecRB=true\nRecRBTime=600");
        return path;
    }

    private (string? File, ObsInfo Obs, bool Warning) Read()
    {
        var path = ObsConfig.FindCurrentProfileIni(_root.FullName);
        var obs = new ObsInfo { Installed = true };
        if (path is not null) ObsConfig.ReadReplayBuffer(File.ReadAllText(path), obs);
        var profile = new SystemProfile { Obs = obs };
        bool warning = new ObsReplayBufferDetector().Detect(new() { Profile = profile }).Any();
        Assert.Empty(profile.CollectorErrors);
        return (path, obs, warning);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("[Basic]\nProfileDir=Live")]
    [InlineData("[Other]\nProfileDir=Archive")]
    public void MissingSelectionNeverAdoptsAnArchivedProfile(string? user)
    {
        if (user is not null) Write("user.ini", user);
        Profile(Path.Combine("Archive", "old"));
        var result = Read();
        Assert.False(result.Warning);
        Assert.Null(result.Obs.ReplayBufferEnabled);
        Assert.Null(result.Obs.ReplayBufferSeconds);
        Assert.Null(result.File);
    }

    [Fact]
    public void EvenOneDirectProfileIsNotEvidenceThatItIsSelected()
    {
        Profile("Archive");
        Assert.Null(ObsConfig.FindCurrentProfileIni(_root.FullName));
    }

    [Theory]
    [InlineData("ProfileDir=Missing")]
    [InlineData("ProfileDir=")]
    [InlineData("ProfileDir")]
    [InlineData("ProfileDir=.")]
    [InlineData("ProfileDir=..")]
    [InlineData("ProfileDir=Live.")]
    [InlineData("ProfileDir=Live:other")]
    [InlineData("ProfileDir=Archive/old")]
    [InlineData(@"ProfileDir=Archive\old")]
    [InlineData("ProfileDir=Live\nprofiledir=Legacy")]
    [InlineData("ProfileDir=Legacy\n[Basic]\nProfileDir=Live")]
    public void InvalidOrStaleExplicitChoiceDoesNotSwitchToLegacy(string selector)
    {
        Profile("Legacy");
        Profile("Live");
        Profile(Path.Combine("Archive", "old"));
        Write("global.ini", "[Basic]\nProfileDir=Legacy");
        Write("user.ini", "[Basic]\n" + selector);
        Assert.Null(ObsConfig.FindCurrentProfileIni(_root.FullName));
    }

    [Fact]
    public void NamedDirectoryMustBeADirectChildEvenWhenAnAbsoluteSelectionExists()
    {
        var other = Path.GetDirectoryName(Profile(Path.Combine("Archive", "old")))!;
        Write("user.ini", "[Basic]\nProfileDir=" + other);
        Assert.Null(ObsConfig.FindCurrentProfileIni(_root.FullName));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AValidExplicitCurrentOrLegacyProfileStillProvidesReplayEvidence(bool current)
    {
        var expected = Profile("Запись 2");
        Profile("Legacy");
        const string selection = "\uFEFF[basic]\r\n;ProfileDir=Ignored\r\nProfileDir = Запись 2\r\n";
        Write("global.ini", current ? "[Basic]\nProfileDir=Legacy" : selection);
        if (current) Write("user.ini", selection);
        var result = Read();
        Assert.Equal(expected, result.File);
        Assert.True(result.Obs.ReplayBufferEnabled);
        Assert.Equal(600, result.Obs.ReplayBufferSeconds);
        Assert.True(result.Warning);
    }

    [Fact]
    public void UnrelatedUserSectionDoesNotOverrideAnExplicitLegacySelection()
    {
        var expected = Profile("Legacy");
        Write("global.ini", "[Basic]\nProfileDir=Legacy");
        Write("user.ini", "[General]\nProfileDir=Other");
        Assert.Equal(expected, ObsConfig.FindCurrentProfileIni(_root.FullName));
    }
}
