using Opti.Core.Findings;
using Opti.Core.Profile;
using Opti.ViewModels;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class CompactAnalysisSummaryTests
{
    private static SystemProfile Profile(long? freeBytes=62_000_000_000L,double freeGb=62)
    {
        var p=new SystemProfile
        {
            CollectedAt=new DateTimeOffset(2031,3,4,9,5,0,TimeSpan.Zero),
            Disks=[new DiskInfo{IsSystem=true,DriveLetter="C:",SizeGb=1000,FreeGb=freeGb,AvailableFreeBytes=freeBytes}],
        };
        return p;
    }
    private static TuneSession Session(SystemProfile p) => new() { Profile=p };
    // Exercise the exact internal production projection without changing its visibility.
    private static string? Build(TuneSession session, int errorCount)
    {
        var projection=typeof(AnalysisViewModel).Assembly.GetType("Opti.ViewModels.CompactAnalysisSummaryProjection",throwOnError:true)!;
        var method=projection.GetMethod("Build",System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Static,
            binder:null,types:[typeof(TuneSession),typeof(int)],modifiers:null);
        Assert.NotNull(method);
        return (string?)method.Invoke(null,[session,errorCount]);
    }

    [Fact]
    public void ActualTypedPartialCoverageAndLowVolumeShowFactsNoRawText()
    {
        var p=Profile();p.CollectorErrors.Add("private-collector-error-fixture");
        var s=Session(p);
        s.Findings.Add(new Finding{Id="BG_CPU_HOG",Severity=Severity.Critical,IsHardwareLimitation=true,Title="raw-finding-fixture",Explanation="raw-explanation-fixture"});
        var compact=Assert.IsType<string>(Build(s,1));
        Assert.Contains("Проверка неполная. Найдено: 1, критично: 1, ограничений оборудования: 1.",compact);
        Assert.Contains("Не все данные доступны: устройства, автозагрузка",compact);
        Assert.Contains("дата Get-HotFix",compact);
        Assert.Contains("C: свободно 62 ГБ (меньше 10%)",compact);
        Assert.Contains("связь с игрой не доказана. Влияние фона на FPS не измерено",compact);
        Assert.DoesNotContain("private-collector-error-fixture",compact);
        Assert.DoesNotContain("raw-finding-fixture",compact);
    }
    [Fact]
    public void LegacyUnknownSpaceNotZeroAndNoFindingsNotAllClear()
    {
        var s=Session(Profile(null,0));var compact=Assert.IsType<string>(Build(s,2));
        Assert.Contains("Проверка неполная. По доступным данным находок нет.",compact);
        Assert.Contains("Свободное место на диске Windows неизвестно",compact);
        Assert.DoesNotContain("свободно 0 ГБ",compact);Assert.Contains("FPS не измерено",compact);
    }
    [Theory]
    [InlineData("zero")]
    [InlineData("restart")]
    [InlineData("basic")]
    [InlineData("missing-driver")]
    [InlineData("other-device")]
    [InlineData("multiple")]
    public void PositiveSetupAndStorageSafetyKeepsOriginalFullSummary(string cause)
    {
        var p=cause=="zero"?Profile(0,0):Profile();
        if(cause is "restart" or "multiple")p.Os.PendingReboot=true;
        if(cause is "basic" or "multiple")p.Gpus.Add(new GpuInfo{UsingBasicDriver=true,Name="fixture-display"});
        if(cause is "missing-driver" or "multiple")p.ProblemDevices.Add(new ProblemDevice{ErrorCode=28,DeviceClass="Net"});
        if(cause is "other-device" or "multiple")p.ProblemDevices.Add(new ProblemDevice{ErrorCode=43});
        Assert.Null(Build(Session(p),0));
    }
    [Fact]
    public void NoCurrentOrMalformedSnapshotCannotCreateCompactOverview()
    {
        Assert.Null(Build(new TuneSession(),0));
        Assert.Null(Build(Session(new SystemProfile{CollectedAt=default}),0));
        Assert.Null(Build(Session(Profile()),-1));
    }
}
