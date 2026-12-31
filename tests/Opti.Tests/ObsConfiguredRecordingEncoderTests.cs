using Opti.Analysis.Collectors;
using Opti.Analysis.Detectors;
using Opti.Core.Findings;
using Opti.Core.Profile;

namespace Opti.Tests;

public sealed class ObsConfiguredRecordingEncoderTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("opti-owned-obs-encoder-");
    public void Dispose() => _root.Delete(recursive: true);
    private const string FindingId = "OBS_RECORDING_X264";
    private const string Simple = "[Output]\nMode=Simple\n[SimpleOutput]\n";
    private const string Advanced = "[Output]\nMode=Advanced\n[AdvOut]\nRecType=Standard\n";
    private void Profile(string dir, string text)
    {
        var path = Directory.CreateDirectory(Path.Combine(_root.FullName, "basic", "profiles", dir));
        File.WriteAllText(Path.Combine(path.FullName, "basic.ini"), text);
    }
    private void Select(string dir, string file = "user.ini")
        => File.WriteAllText(Path.Combine(_root.FullName, file), "[Basic]\nProfileDir=" + dir);
    private ObsInfo Read(bool running = true)
    {
        var obs = new ObsInfo { Installed = true, Running = running };
        ObsConfig.ReadSelectedProfileConfiguration(_root.FullName, obs);
        return obs;
    }
    private static Finding[] Findings(ObsInfo obs) => DetectorCatalog.RunAll(new SystemProfile { Obs = obs })
        .Where(f => f.Id == FindingId).ToArray();

    [Theory]
    [InlineData(Simple + "RecQuality=HQ\nRecEncoder=x264\nStreamEncoder=nvenc", ObsX264RecordingSelection.SimpleDedicated, false)]
    [InlineData(Simple + "RecQuality=Small\nRecEncoder=x264\nStreamEncoder=nvenc", ObsX264RecordingSelection.SimpleDedicated, false)]
    [InlineData(Simple + "RecQuality=Stream\nRecEncoder=nvenc\nStreamEncoder=x264", ObsX264RecordingSelection.SimpleSharedWithStreaming, true)]
    [InlineData(Advanced + "RecEncoder=obs_x264\nEncoder=obs_nvenc_h264_tex", ObsX264RecordingSelection.AdvancedDedicated, false)]
    [InlineData(Advanced + "RecEncoder=none\nEncoder=obs_x264", ObsX264RecordingSelection.AdvancedSharedWithStreaming, true)]
    public void SelectedSavedProfileRunsActualDetectorWithoutClaimingLiveState(string text, ObsX264RecordingSelection expected, bool shared)
    {
        Profile("Active", text + "\nRecRB=true\nRecRBTime=600\n");
        Profile("Unused", Simple + "RecQuality=HQ\nRecEncoder=nvenc");
        Select("Active");
        var path = Path.Combine(_root.FullName, "basic", "profiles", "Active", "basic.ini");
        byte[] before = File.ReadAllBytes(path);
        foreach (bool running in new[] { true, false })
        {
            var obs = Read(running);
            Assert.Equal(expected, obs.ConfiguredX264Recording);
            Assert.True(obs.ReplayBufferEnabled);
            Assert.Equal(600, obs.ReplayBufferSeconds);
            var f = Assert.Single(Findings(obs));
            Assert.Equal(Severity.Advice, f.Severity);
            Assert.Empty(f.FixIds);
            Assert.Contains("не замер активной записи", f.Explanation);
            Assert.Contains("Наличие подходящего аппаратного кодировщика не подтверждено", f.Explanation);
            Assert.Contains("когда все выходы независимо остановлены", string.Join(" ", f.ManualSteps));
            Assert.Contains("Opti ничего не меняет", string.Join(" ", f.ManualSteps));
            Assert.Contains("https://obsproject.com/kb/hardware-encoding", f.Links);
            Assert.Equal(shared, Assert.Single(f.Evidence).Contains("трансляции"));
            string output = string.Join(" ", f.Evidence.Concat(f.ManualSteps));
            Assert.DoesNotContain(_root.FullName, output);
            Assert.DoesNotContain("Active", output);
            if (shared) Assert.Contains("Не меняйте общие настройки во время записи или эфира", output);
        }
        Assert.Equal(before, File.ReadAllBytes(path));
    }

    [Theory]
    [InlineData(Simple + "RecQuality=Stream\nRecEncoder=x264\nStreamEncoder=nvenc")]
    [InlineData(Simple + "RecQuality=HQ\nRecEncoder=nvenc\nStreamEncoder=x264")]
    [InlineData(Simple + "RecQuality=Lossless\nRecEncoder=x264\nStreamEncoder=x264")]
    [InlineData(Simple + "RecQuality=Other\nRecEncoder=x264")]
    [InlineData(Simple + "RecQuality=HQ\nRecEncoder=UnknownEncoder")]
    [InlineData(Simple + "RecQuality=HQ\nrecencoder=x264")]
    [InlineData(Simple + "RecQuality=HQ\nRecEncoder =x264")]
    [InlineData(Simple + "RecQuality=HQ\nRecEncoder= x264")]
    [InlineData(Simple + "RecQuality=HQ\nRecEncoder=x264 ")]
    [InlineData("[output]\nMode=Simple\n[SimpleOutput]\nRecQuality=HQ\nRecEncoder=x264")]
    [InlineData("[Output]\nmode=Simple\n[SimpleOutput]\nRecQuality=HQ\nRecEncoder=x264")]
    [InlineData("[Output]\nMode=Simple\n[simpleoutput]\nRecQuality=HQ\nRecEncoder=x264")]

    [InlineData(Simple + "RecQuality=HQ\nRecEncoder")]
    [InlineData(Simple + "RecQuality=HQ\nRecEncoder=x264\nrecencoder=nvenc")]
    [InlineData(Simple + "RecQuality=HQ\nRecEncoder=x264\n[SimpleOutput]\nRecEncoder=nvenc")]
    [InlineData(Simple + "RecQuality=HQ\nRecEncoder=x264\n[Output ]\nMode=Advanced")]
    [InlineData(Simple + "RecQuality=HQ\nRecEncoder=x264\0")]
    [InlineData(Simple + "RecQuality=HQ\nRecEncoder=x264\n\uFEFF[SimpleOutput]")]
    [InlineData("[SimpleOutput]\nRecQuality=HQ\nRecEncoder=x264")]
    [InlineData("[Output]\nMode=Advanced\n[AdvOut]\nRecEncoder=obs_x264")]
    [InlineData("[Output]\nMode=Advanced\n[AdvOut]\nRecType=FFmpeg\nRecEncoder=obs_x264")]
    [InlineData(Advanced + "RecEncoder=none\nEncoder=obs_nvenc_h264_tex")]
    [InlineData(Advanced + "RecEncoder=none")]
    [InlineData(Advanced + "RecEncoder=obs_nvenc_h264_tex\nEncoder=obs_x264")]
    public void AmbiguousOtherOrUnavailableConfigurationIsNotPositiveEvidence(string text)
    {
        Profile("Active", text); Select("Active");
        var obs = Read();
        Assert.Null(obs.ConfiguredX264Recording);
        Assert.Empty(Findings(obs));
    }

    [Fact]
    public void MissingOrStaleSelectionDoesNotAdoptUnselectedArchiveOrLegacyFallback()
    {
        Profile("Archive", Simple + "RecQuality=HQ\nRecEncoder=x264");
        Assert.Empty(Findings(Read()));
        Select("Archive", "global.ini");
        Assert.Empty(Findings(Read())); // New evidence requires a canonical explicit user.ini choice.
        File.WriteAllText(Path.Combine(_root.FullName, "user.ini"), "[basic]\nProfileDir=Archive");
        Assert.Empty(Findings(Read()));
        File.WriteAllText(Path.Combine(_root.FullName, "user.ini"), "[Basic]\nprofiledir=Archive");
        Assert.Empty(Findings(Read()));
        File.WriteAllText(Path.Combine(_root.FullName, "user.ini"), "[Basic]\nProfileDir = Archive");
        Assert.Empty(Findings(Read()));
        File.WriteAllText(Path.Combine(_root.FullName, "user.ini"), "[Basic]\nOther=1\n[Basic]\nProfileDir=Archive");
        Assert.Empty(Findings(Read()));
        File.WriteAllText(Path.Combine(_root.FullName, "user.ini"), "[Basic ]\nOther=1\n[Basic]\nProfileDir=Archive");
        Assert.Empty(Findings(Read()));
        Select("Missing");
        Assert.Empty(Findings(Read()));
        Select("Archive");
        Assert.Single(Findings(Read()));
    }

    [Fact]
    public void ProfileRereadClearsStaleEvidenceAndUnsupportedEnumCannotTriggerAdvice()
    {
        Profile("Active", Advanced + "RecEncoder=obs_x264");
        Profile("Next", Advanced + "RecEncoder=obs_nvenc_h264_tex");
        Select("Active");
        var obs = Read();
        Assert.Single(Findings(obs));
        Select("Next");
        ObsConfig.ReadSelectedProfileConfiguration(_root.FullName, obs);
        Assert.Null(obs.ConfiguredX264Recording);
        Assert.Empty(Findings(obs));
        obs.ConfiguredX264Recording = (ObsX264RecordingSelection)99;
        Assert.Empty(Findings(obs));
        obs.ConfiguredX264Recording = ObsX264RecordingSelection.SimpleDedicated;
        obs.Installed = false;
        Assert.Empty(Findings(obs));
    }

    [Fact]
    public void BoundedTypedParsingDoesNotCopyUnrelatedProfileValues()
    {
        const string privateValue = "private-token-CANARY";
        var value = ObsConfig.ReadConfiguredX264Recording("\uFEFF" + Simple + "RecQuality=HQ\nRecEncoder=x264\nFilePath=" + privateValue);
        Assert.Equal(ObsX264RecordingSelection.SimpleDedicated, value);
        Assert.Null(ObsConfig.ReadConfiguredX264Recording(Simple + "RecQuality=HQ\nRecEncoder=x264\n" + new string('x', 1_048_576)));
        var f = Assert.Single(Findings(new ObsInfo { Installed = true, ConfiguredX264Recording = value }));
        Assert.DoesNotContain(privateValue, string.Join(" ", f.Evidence.Concat(f.ManualSteps)));
    }
}
