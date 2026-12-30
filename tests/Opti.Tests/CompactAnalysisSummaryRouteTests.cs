using Opti.Core.Profile;
using Opti.ViewModels;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class CompactAnalysisSummaryRouteTests
{
    [Fact]
    public void ActualAnalysisLoadKeepsFullSummaryAndRejectsRetiredOwnerOrReplacedProfile()
    {
        var fake=new ViewModelTests.FakeServices(Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString("N")),"desktop-rtx",_=>8);
        var p=fake.Profile;p.CollectedAt=new DateTimeOffset(2031,3,4,9,5,0,TimeSpan.Zero);
        p.Os.PendingReboot=false;p.ProblemDevices.Clear();p.Drivers.Clear();p.Gpus.Clear();
        p.Disks=[new DiskInfo{IsSystem=true,DriveLetter="C:",SizeGb=1000,FreeGb=62,AvailableFreeBytes=62_000_000_000L}];
        var owner=new TuneSession {Profile=p};
        var main=new MainViewModel(fake){Session=owner};
        main.Analysis.Load(owner,new());main.Navigate(main.Analysis);
        string compact=Assert.IsType<string>(main.Analysis.CompactAnalysisSummary);
        string original=Assert.IsType<string>(main.Analysis.Summary);
        string simple=Assert.IsType<string>(main.Analysis.SimpleAnalysisSummary);
        Assert.Contains("По доступным данным находок нет.",simple);
        Assert.DoesNotContain("C: свободно 62 ГБ",simple);
        var fact=Assert.IsType<string>(main.Analysis.SimpleAnalysisFact);
        Assert.Equal("C: свободно 62 ГБ (меньше 10%)",fact);
        Assert.Contains("Не все данные доступны.",simple);
        Assert.DoesNotContain("Get-HotFix",simple);
        Assert.Contains("C: свободно 62 ГБ",compact);
        Assert.Contains("Недавние изменения:",original);Assert.Contains("Обслуживание:",original);
        main.Navigate(main.Home);Assert.Null(main.Analysis.CompactAnalysisSummary);Assert.Null(main.Analysis.SimpleAnalysisSummary);Assert.Null(main.Analysis.SimpleAnalysisFact);
        main.Navigate(main.Analysis);Assert.Equal(compact,main.Analysis.CompactAnalysisSummary);Assert.Equal(simple,main.Analysis.SimpleAnalysisSummary);Assert.Equal(fact,main.Analysis.SimpleAnalysisFact);
        Assert.Equal(original,main.Analysis.Summary);
        // Observe an actual owner change even if the original reference later returns.
        main.Session=new TuneSession{Profile=p};Assert.Null(main.Analysis.CompactAnalysisSummary);Assert.Null(main.Analysis.SimpleAnalysisSummary);Assert.Null(main.Analysis.SimpleAnalysisFact);
        main.Session=owner;Assert.Null(main.Analysis.CompactAnalysisSummary);Assert.Null(main.Analysis.SimpleAnalysisSummary);Assert.Null(main.Analysis.SimpleAnalysisFact);
        main.Analysis.Load(owner,new());Assert.Equal(compact,main.Analysis.CompactAnalysisSummary);Assert.Equal(simple,main.Analysis.SimpleAnalysisSummary);Assert.Equal(fact,main.Analysis.SimpleAnalysisFact);
        owner.Profile=new SystemProfile();Assert.Null(main.Analysis.CompactAnalysisSummary);Assert.Null(main.Analysis.SimpleAnalysisSummary);Assert.Null(main.Analysis.SimpleAnalysisFact);
        owner.Profile=p;
        p.Disks=[new DiskInfo{IsSystem=true,DriveLetter="C:",SizeGb=1000,FreeGb=620,AvailableFreeBytes=620_000_000_000L}];
        main.Analysis.Load(owner,new());Assert.NotNull(main.Analysis.SimpleAnalysisSummary);Assert.Null(main.Analysis.SimpleAnalysisFact);
        p.Disks=[new DiskInfo{IsSystem=true,DriveLetter="C:",SizeGb=1000,FreeGb=0,AvailableFreeBytes=null}];
        main.Analysis.Load(owner,new());Assert.NotNull(main.Analysis.SimpleAnalysisSummary);Assert.Null(main.Analysis.SimpleAnalysisFact);
        p.Os.PendingReboot=true;
        main.Analysis.Load(owner,new());
        Assert.Null(main.Analysis.SimpleAnalysisSummary);Assert.Null(main.Analysis.SimpleAnalysisFact);
        Assert.Contains("перезагруз",main.Analysis.Summary!,StringComparison.OrdinalIgnoreCase);
    }
}
