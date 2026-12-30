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
        Assert.Contains("C: свободно 62 ГБ",compact);
        Assert.Contains("Недавние изменения:",original);Assert.Contains("Обслуживание:",original);
        main.Navigate(main.Home);Assert.Null(main.Analysis.CompactAnalysisSummary);
        main.Navigate(main.Analysis);Assert.Equal(compact,main.Analysis.CompactAnalysisSummary);
        Assert.Equal(original,main.Analysis.Summary);
        // Observe an actual owner change even if the original reference later returns.
        main.Session=new TuneSession{Profile=p};Assert.Null(main.Analysis.CompactAnalysisSummary);
        main.Session=owner;Assert.Null(main.Analysis.CompactAnalysisSummary);
        main.Analysis.Load(owner,new());Assert.Equal(compact,main.Analysis.CompactAnalysisSummary);
        owner.Profile=new SystemProfile();Assert.Null(main.Analysis.CompactAnalysisSummary);
    }
}
