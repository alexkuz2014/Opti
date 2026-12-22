using Opti.Measure.Stats;
using Opti.ViewModels;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class BaselineModeLabelTests
{
    [Theory]
    [InlineData(MeasureMode.PresentMon, "запись PresentMon")]
    [InlineData((MeasureMode)71, "исходный режим неизвестен")]
    public void UnsupportedBaselineKeepsItsOwnIdentityWithoutEnablingLiveCapture(MeasureMode mode, string label)
    {
        var scratch = Directory.CreateTempSubdirectory("opti-baseline-mode-label-");
        try
        {
            var services = new ViewModelTests.FakeServices(scratch.FullName, "desktop-rtx", _ => 8);
            var main = new MainViewModel(services) { Session = new TuneSession
            {
                Profile = services.Profile, Stage = SessionStage.Applied, MeasureMode = mode,
                Before = [new MeasurementRun { Label = "baseline", Source = "archive CSV", FrameTimesMs = [16.7, 17.1] }],
            }};
            var page = MeasureViewModel.ForAfter(main);
            Assert.Contains(label, page.BaselineText);
            Assert.Contains("archive CSV", page.BaselineText);
            Assert.DoesNotContain("3D-тест", page.BaselineText);
            Assert.False(page.SelectedMode.Available);
            Assert.False(page.StartCommand.CanExecute(null));
            Assert.Empty(services.Opened);
        }
        finally { scratch.Delete(true); }
    }
}
