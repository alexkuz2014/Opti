using Opti.Core.Json;
using Opti.Core.Profile;
using Opti.Core.Strategy;
using Opti.ViewModels;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

/// <summary>Только подпись уже собранного профиля. Нет запросов к устройствам, запуска замеров и записи сессии.</summary>
public sealed class AnalysisDeviceEvidenceTests
{
    private static AnalysisViewModel Read(SystemProfile profile)
    {
        var services = new ViewModelTests.FakeServices(
            Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")), "desktop-rtx", _ => 8);
        var session = new TuneSession { Profile = profile, Goal = UserGoal.LowLatency };
        var before = OptiJson.Serialize(session);
        var deviceClass = services.Workflow.BuildPlan(session).Device;
        var page = new MainViewModel(services).Analysis;
        page.Load(session, []);

        Assert.StartsWith($"{profile.CollectedAt.LocalDateTime:dd.MM.yyyy HH:mm} · {session.Goal.Ru()} · ", page.DeviceText);
        Assert.Equal(before, OptiJson.Serialize(session));
        Assert.Equal(deviceClass, services.Workflow.BuildPlan(session).Device);
        Assert.Empty(services.Journal.GetAll());
        Assert.Empty(services.Opened);
        return page;
    }

    [Fact]
    public void DiscreteOnlyLaptopKeepsItsDesktopPolicyWithoutBeingReportedAsADesktop()
    {
        var p = TestProfiles.Load("laptop-optimus");
        p.Gpus = [new GpuInfo { Vendor = GpuVendor.Nvidia, Name = "private-gpu", PnpDeviceId = "private-id" }];
        p.Device.Model = "private-model";
        p.Cpu.Cores = 2;
        Assert.Equal(DeviceClass.DesktopDgpu, DeviceClassification.From(p).Class);

        var text = Read(p).DeviceText;
        Assert.EndsWith("Портативный ПК · GPU в снимке: 1", text);
        Assert.DoesNotContain("Настольный", text);
        Assert.DoesNotContain("слабая", text);
        Assert.DoesNotContain("private-", text);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"isLaptop":false,"hasBattery":false}""")]
    [InlineData("""{"formFactorUnverified":false,"model":"Desktop"}""")]
    [InlineData("""{"formFactorUnverified":true}""")]
    [InlineData("""{"formFactorUnverified":true,"isLaptop":true}""")]
    [InlineData("""{"hasBattery":true}""")]
    [InlineData("""{"isVirtualMachine":true,"isLaptop":true}""")]
    public void MissingLegacyOrConflictingEvidenceCannotEstablishAChassis(string deviceJson)
    {
        var p = new SystemProfile { Device = OptiJson.Deserialize<DeviceInfo>(deviceJson) };
        var page = Read(p);
        Assert.EndsWith("Тип ПК не подтверждён · GPU: нет данных", page.DeviceText);
        Assert.Contains(page.Errors, error => error.StartsWith("Графика:"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EmptyOrSoftwareOnlyInventoryDoesNotProveIntegratedGraphics(bool software)
    {
        var p = new SystemProfile { Device = { IsLaptop = true } };
        if (software) p.Gpus.Add(new GpuInfo { Name = "software", IsSoftware = true });
        var text = Read(p).DeviceText;
        Assert.EndsWith("Портативный ПК · GPU: нет данных", text);
        Assert.DoesNotContain("встроенной", text);
    }

    [Fact]
    public void CountsOnlyRecordedNonSoftwareAdaptersNotAnInferredGraphicsMode()
    {
        var p = new SystemProfile
        {
            Device = { IsLaptop = true },
            Gpus =
            {
                new GpuInfo { Name = "iGPU", IsIntegrated = true },
                new GpuInfo { Name = "basic display", UsingBasicDriver = true },
                new GpuInfo { Name = "software", IsSoftware = true }
            },
            Hybrid = { HasMux = true }
        };
        var text = Read(p).DeviceText;
        Assert.EndsWith("Портативный ПК · GPU в снимке: 2", text);
        Assert.DoesNotContain("MUX", text);
        Assert.DoesNotContain("гибрид", text);
    }
}
