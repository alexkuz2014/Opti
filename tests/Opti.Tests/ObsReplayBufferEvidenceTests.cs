using Opti.Analysis.Detectors;
using Opti.Core.Findings;
using Opti.Core.Profile;

namespace Opti.Tests;

public sealed class ObsReplayBufferEvidenceTests
{
    private static IReadOnlyList<Finding> Check(bool installed,bool? configured,bool running,int? seconds,int? mb)
        =>new ObsReplayBufferDetector().Detect(new(){Profile=new SystemProfile {Obs=new ObsInfo
        {
            Installed=installed,Running=running,ReplayBufferEnabled=configured,ReplayBufferSeconds=seconds,ReplayBufferMaxMb=mb
        }}}).ToArray();

    [Theory]
    [InlineData(true,600,512)]
    [InlineData(false,600,512)]
    [InlineData(true,120,4096)]
    [InlineData(false,120,4096)]
    public void LargeConfiguredBoundIsAdviceOnlyRegardlessOfProcessRunning(bool running,int seconds,int mb)
    {
        var f=Assert.Single(Check(true,true,running,seconds,mb));
        Assert.Equal("OBS_REPLAY_BUFFER_BIG",f.Id);Assert.Equal(Severity.Advice,f.Severity);
        Assert.Contains("профиле",f.Title);Assert.Contains("не подтверждение активного буфера",f.Explanation);
        Assert.Contains("фактический объём и влияние на игру неизвестны",f.Explanation);
        var evidence=Assert.Single(f.Evidence);Assert.Contains($"{seconds} с",evidence);Assert.Contains($"{mb} МБ",evidence);Assert.Contains("не замер памяти",evidence);
        string next=string.Join(" ",f.ManualSteps);
        Assert.Contains("проверьте, активен ли",next);Assert.Contains("нужные клипы сохранены и сохранение завершено",next);
        Assert.Contains("при желании остановите только буфер повтора",next);Assert.Contains("Запись и трансляцию не останавливайте",next);
        Assert.Contains("новые повторы не накапливаются",next);Assert.Contains("Возобновите буфер",next);
        Assert.Contains("Opti их не меняет",next);
        Assert.Empty(f.FixIds);Assert.Contains("https://obsproject.com/kb/OBS-Studio-Overview",f.Links);
    }

    [Theory]
    [InlineData(true,false,true,600,4096)]
    [InlineData(true,null,true,600,4096)]
    [InlineData(false,true,true,600,4096)]
    [InlineData(true,true,true,300,2048)]
    [InlineData(true,true,false,null,null)]
    public void DisabledAbsentOrUnqualifiedConfigurationDoesNotOfferAdvice(bool installed,bool? enabled,bool running,int? seconds,int? mb)
        =>Assert.Empty(Check(installed,enabled,running,seconds,mb));

    [Fact]
    public void UnknownLimitIsNotZeroOrMeasuredUse()
    {
        var f=Assert.Single(Check(true,true,true,600,null));
        Assert.Contains("заданный предел ? МБ (не замер памяти)",Assert.Single(f.Evidence));
        Assert.Empty(f.FixIds);
    }
}
